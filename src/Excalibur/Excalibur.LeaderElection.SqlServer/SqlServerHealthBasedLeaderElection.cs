// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Transactions;
using System.Text.RegularExpressions;

using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.Diagnostics;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.LeaderElection.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IHealthBasedLeaderElection"/> that extends
/// the standard leader election with health-aware candidate tracking.
/// </summary>
/// <remarks>
/// <para>
/// This implementation wraps <see cref="SqlServerLeaderElection"/> for the core lock
/// mechanism and adds a separate SQL Server table for storing candidate health data.
/// Health records are stored with timestamps and automatically cleaned up based on expiration.
/// </para>
/// <para>
/// When a leader reports unhealthy status and <c>StepDownWhenUnhealthy</c> is enabled,
/// the leader will voluntarily release the lock, allowing a healthy candidate to take over.
/// The candidate competes again at its next healthy report.
/// </para>
/// </remarks>
public sealed partial class SqlServerHealthBasedLeaderElection : IHealthBasedLeaderElection, IFencingTokenFloor, IAsyncDisposable
{
	private static readonly LeaderElectionJsonContext JsonContext = LeaderElectionJsonContext.Default;

	[GeneratedRegex(@"^[a-zA-Z0-9_]+$")]
	private static partial Regex SafeIdentifierRegex();

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "HealthElectionLifetime owns the inner DisposeAsync delegate and joins its memoized result before completing wrapper disposal.")]
	private readonly ILeaderElection _inner;
    private readonly IHealthElectionStore? _store;
	private readonly string _connectionString;
	private readonly SqlServerHealthBasedLeaderElectionOptions _healthOptions;
	private readonly ILogger<SqlServerHealthBasedLeaderElection> _logger;
	private readonly Lock _lifetimeGate = new();
    private HealthElectionLifetime? _lifetime;
    private int _metadataWriteAttempted;
    private HealthElectionLifetime Lifetime
    {
        get
        {
            lock (_lifetimeGate)
            {
                return _lifetime ??= new HealthElectionLifetime(StartCoreAsync, StopInnerAsync,
                    _inner.DisposeAsync, RemoveOwnedHealthAsync, _ddlGate.Dispose,
                    beforeStart: () => LeaderElectionNotifications.ThrowIfNotificationReentrant(_inner.NotificationsCompleted));
            }
        }
    }

    private async Task RemoveOwnedHealthAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _metadataWriteAttempted) == 0) { return; }
        await RemoveHealthRecordAsync(CandidateId, token).ConfigureAwait(false);
        Volatile.Write(ref _metadataWriteAttempted, 0);
    }

    // Set when an unhealthy report stopped the inner elector; a host stop ends the suspension with the candidacy.
    private volatile bool _suspendedForHealth;

    private Task StopInnerAsync(CancellationToken token)
    {
        _suspendedForHealth = false;
        return _inner.StopAsync(token);
    }

    private async Task StartCoreAsync(CancellationToken token)
    {
        if (_healthOptions.AutoCreateTable)
        { await Lifetime.NativeAsync(EnsureTableCreatedAsync, token).ConfigureAwait(false); }
        token.ThrowIfCancellationRequested();
        await _inner.StartAsync(token).ConfigureAwait(false);
    }
	private bool _tableCreated;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "HealthElectionLifetime invokes the gate Dispose delegate after all admitted DDL and health work has drained, including failure paths.")]
    private readonly SemaphoreSlim _ddlGate = new(1, 1);

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerHealthBasedLeaderElection"/> class.
	/// </summary>
	/// <param name="electionOptions">The leader election options.</param>
	/// <param name="healthOptions">
	/// The health-based leader election options, carrying the connection string and lock resource.
	/// </param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="innerLogger">The logger for the inner leader election.</param>
	/// <param name="failureClassifier">
	/// An optional <see cref="IMessageFailureClassifier"/> forwarded to the inner
	/// <see cref="SqlServerLeaderElection"/> for accelerated self-demotion on definitively-permanent
	/// renewal faults. Defaults to <see langword="null"/> (grace-only behavior).
	/// </param>
	/// <param name="fencingTokenProvider">
	/// An optional <see cref="IFencingTokenIssuer"/> forwarded to the inner
	/// <see cref="SqlServerLeaderElection"/> for fail-closed fencing-token issuance on acquisition. Defaults to
	/// <see langword="null"/> (no fencing).
	/// </param>
	public SqlServerHealthBasedLeaderElection(
		IOptions<LeaderElectionOptions> electionOptions,
		IOptions<SqlServerHealthBasedLeaderElectionOptions> healthOptions,
		ILogger<SqlServerHealthBasedLeaderElection> logger,
		ILogger<SqlServerLeaderElection> innerLogger,
		IMessageFailureClassifier? failureClassifier = null,
		IFencingTokenIssuer? fencingTokenProvider = null)
	{
		ArgumentNullException.ThrowIfNull(electionOptions);
		ArgumentNullException.ThrowIfNull(healthOptions);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(innerLogger);

		_healthOptions = Snapshot(healthOptions.Value);
		ArgumentException.ThrowIfNullOrWhiteSpace(_healthOptions.ConnectionString);
		ArgumentException.ThrowIfNullOrWhiteSpace(_healthOptions.LockResource);

		_connectionString = _healthOptions.ConnectionString;
		_logger = logger;

		ValidateIdentifier(_healthOptions.SchemaName, nameof(_healthOptions.SchemaName));
		ValidateIdentifier(_healthOptions.TableName, nameof(_healthOptions.TableName));

		_inner = new SqlServerLeaderElection(
			_healthOptions.ConnectionString, _healthOptions.LockResource, electionOptions, innerLogger, failureClassifier, fencingTokenProvider);
	}

    internal SqlServerHealthBasedLeaderElection(IOptions<SqlServerHealthBasedLeaderElectionOptions> healthOptions,
        ILogger<SqlServerHealthBasedLeaderElection> logger, ILeaderElection inner, IHealthElectionStore store)
    {
        _healthOptions = Snapshot(healthOptions.Value);
        _connectionString = _healthOptions.ConnectionString;
        _logger = logger; _inner = inner; _store = store;
        ValidateIdentifier(_healthOptions.SchemaName, nameof(_healthOptions.SchemaName));
        ValidateIdentifier(_healthOptions.TableName, nameof(_healthOptions.TableName));
    }

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionEventArgs>? BecameLeader
	{
		add => _inner.BecameLeader += value;
		remove => _inner.BecameLeader -= value;
	}

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionEventArgs>? LostLeadership
	{
		add => _inner.LostLeadership += value;
		remove => _inner.LostLeadership -= value;
	}

	/// <inheritdoc/>
	public event EventHandler<LeaderChangedEventArgs>? LeaderChanged
	{
		add => _inner.LeaderChanged += value;
		remove => _inner.LeaderChanged -= value;
	}

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionAcquisitionFailedEventArgs>? AcquisitionFailed
	{
		add => _inner.AcquisitionFailed += value;
		remove => _inner.AcquisitionFailed -= value;
	}

	/// <inheritdoc/>
	public string CandidateId => _inner.CandidateId;

	/// <inheritdoc/>
	public Task NotificationsCompleted => _inner.NotificationsCompleted;

	/// <inheritdoc/>
	public bool IsLeader => _inner.IsLeader;

	/// <inheritdoc/>
	public Leadership? CurrentLeadership => _inner.CurrentLeadership;

	/// <inheritdoc/>
	public string? CurrentLeaderId => _inner.CurrentLeaderId;

	/// <inheritdoc/>
	public async Task StartAsync(CancellationToken cancellationToken)
    {
        await Lifetime.StartAsync(cancellationToken).ConfigureAwait(false);
        LogStarted(CandidateId);
    }

	/// <inheritdoc />
	ValueTask<bool> IFencingTokenFloor.AdvanceFencingTokenAsync(long observedHighWater, CancellationToken cancellationToken) =>
		_inner is IFencingTokenFloor floor ? floor.AdvanceFencingTokenAsync(observedHighWater, cancellationToken) : ValueTask.FromResult(false);

	/// <inheritdoc/>
	public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Lifetime.StopAsync(cancellationToken).ConfigureAwait(false);
        LogStopped(CandidateId);
    }

	/// <inheritdoc/>
	public async Task<HealthUpdateOutcome> UpdateHealthAsync(bool isHealthy, IReadOnlyDictionary<string, string>? metadata, CancellationToken cancellationToken)
    {
        var copy = metadata is null ? null : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        var metadataJson = copy is null ? "{}" : JsonSerializer.Serialize(copy, JsonContext.IDictionaryStringString);
        var steppedDown = false;
        var resumed = false;
        await Lifetime.MutateAsync(ct =>
        {
            Interlocked.Exchange(ref _metadataWriteAttempted, 1);
            return UpsertHealthRecordAsync(CandidateId, isHealthy, metadataJson, ct);
        }, async () =>
        {
            // Remains owned until this authority effect settles: an old update cannot stop a new run.
            if (!isHealthy && _healthOptions.StepDownWhenUnhealthy && _inner.IsLeader)
            {
                try { await _inner.StopAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (ObjectDisposedException) when (Lifetime.DisposalRequested) { }
                // The candidacy is suspended, not ended: the next healthy report resumes it.
                _suspendedForHealth = true;
                steppedDown = true;
            }
            else if (isHealthy && _suspendedForHealth)
            {
                // Cleared BEFORE the start. Health reports are not serialised against each other, so a step-down
                // can land while this start is still in flight; clearing afterwards would erase it and strand
                // the candidate. A host stop clears it too (StopInnerAsync), and the lifetime stops the inner
                // elector again after joining this effect, so a resume racing a stop cannot outlive the stop.
                _suspendedForHealth = false;
                try
                {
                    await _inner.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    resumed = true;
                }
                catch (ObjectDisposedException) when (Lifetime.DisposalRequested) { }
                catch
                {
                    // Still suspended, so the next healthy report tries again. The failed start is stopped
                    // first: the inner elector refuses a new start until its previous run has settled.
                    _suspendedForHealth = true;
                    try { await _inner.StopAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (ObjectDisposedException) when (Lifetime.DisposalRequested) { }
                    throw;
                }
            }
        }, cancellationToken).ConfigureAwait(false);
        LogHealthUpdated(CandidateId, isHealthy);
        if (steppedDown) { LogSteppingDown(CandidateId); }
        if (resumed) { LogStarted(CandidateId); }
        // Always Applied when it returns. The health row is keyed by candidate, not by leadership, so a
        // follower can publish and there is no NotLeader case; and the lifetime either runs the write or
        // throws -- it has no silent-skip path -- so a refusal cannot arrive here disguised as success.
        //
        // This DOES diverge from the in-memory provider, deliberately and visibly: a candidate that never
        // started still gets a row here (observable through GetCandidateHealthAsync), where in-memory has
        // nowhere to put one and reports NotParticipating. Both answers are true of what the call DID,
        // which is what the outcome reports. The conformance arms are where that difference belongs, so it
        // is recorded rather than smoothed over by picking one answer for both.
        return HealthUpdateOutcome.Applied;
    }

	/// <inheritdoc/>
	public Task<IEnumerable<CandidateHealth>> GetCandidateHealthAsync(CancellationToken cancellationToken) =>
        Lifetime.ReadAsync(GetCandidateHealthCoreAsync, cancellationToken);

    private async Task<IEnumerable<CandidateHealth>> GetCandidateHealthCoreAsync(CancellationToken cancellationToken)
	{
        if (_store is not null) { return await _store.ReadAsync(cancellationToken).ConfigureAwait(false); }

		var results = new List<CandidateHealth>();
		var qualifiedTableName = $"[{_healthOptions.SchemaName}].[{_healthOptions.TableName}]";
		// The expiry threshold is computed BY THE DATABASE, from the same clock that writes LastUpdated
		// (SYSDATETIMEOFFSET(), and the column DEFAULT). Computing it here from the application clock
		// compared a DB-written timestamp against an app-computed one: any skew between the two hosts read
		// a live candidate as expired or a dead one as healthy. One clock makes that unexpressible.

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Schema and table names are validated by SafeIdentifierRegex at construction time
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
		await using var command = new SqlCommand(
			$"SELECT CandidateId, IsHealthy, HealthScore, LastUpdated, IsLeader, MetadataJson FROM {qualifiedTableName} WHERE LastUpdated >= DATEADD(second, -@ExpirationSeconds, SYSDATETIMEOFFSET())",
			connection)
		{
			CommandTimeout = _healthOptions.CommandTimeoutSeconds
		};
#pragma warning restore CA2100

		_ = command.Parameters.AddWithValue("@ExpirationSeconds", _healthOptions.HealthExpirationSeconds);

		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			var metadataJson = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? "{}" : reader.GetString(5);
			var metadataDict = JsonSerializer.Deserialize(metadataJson, JsonContext.DictionaryStringString)
				?? new Dictionary<string, string>(StringComparer.Ordinal);

			results.Add(new CandidateHealth
			{
				CandidateId = reader.GetString(0),
				IsHealthy = reader.GetBoolean(1),
				HealthScore = reader.GetDouble(2),
				LastUpdated = reader.GetDateTimeOffset(3),
				IsLeader = reader.GetBoolean(4),
				Metadata = metadataDict,
			});
		}

		return results;
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync() => Lifetime.DisposeAsync();

    private async Task EnsureTableCreatedAsync(CancellationToken cancellationToken)
    {
        await _ddlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tableCreated) { return; }
            using var infrastructure = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
            await CreateTableCoreAsync(cancellationToken).ConfigureAwait(false);
            // Publication follows command and connection disposal, in the autonomous scope.
            _tableCreated = true;
        }
        finally { _ddlGate.Release(); }
    }

    private async Task CreateTableCoreAsync(CancellationToken cancellationToken)
    {
        if (_store is not null) { await _store.CreateAsync(cancellationToken).ConfigureAwait(false); return; }
		var qualifiedTableName = $"[{_healthOptions.SchemaName}].[{_healthOptions.TableName}]";

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
IF NOT EXISTS (SELECT * FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE s.name = @SchemaName AND t.name = @TableName)
BEGIN
    IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = @SchemaName)
    BEGIN
        EXEC('CREATE SCHEMA [{_healthOptions.SchemaName}]');
    END;

    CREATE TABLE {qualifiedTableName} (
        CandidateId NVARCHAR(256) NOT NULL PRIMARY KEY,
        IsHealthy BIT NOT NULL DEFAULT 1,
        HealthScore FLOAT NOT NULL DEFAULT 1.0,
        LastUpdated DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
        IsLeader BIT NOT NULL DEFAULT 0,
        MetadataJson NVARCHAR(MAX) NULL
    );
END;";

		// Schema and table names are validated by SafeIdentifierRegex at construction time
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
		await using var command = new SqlCommand(sql, connection)
		{
			CommandTimeout = _healthOptions.CommandTimeoutSeconds
		};
#pragma warning restore CA2100

		_ = command.Parameters.AddWithValue("@SchemaName", _healthOptions.SchemaName);
		_ = command.Parameters.AddWithValue("@TableName", _healthOptions.TableName);

		_ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

    }

	private async Task UpsertHealthRecordAsync(string candidateId, bool isHealthy, string metadataJson, CancellationToken cancellationToken)
	{
        if (_store is not null) { await _store.UpsertAsync(candidateId, isHealthy, metadataJson, _inner.IsLeader, cancellationToken).ConfigureAwait(false); return; }
		var qualifiedTableName = $"[{_healthOptions.SchemaName}].[{_healthOptions.TableName}]";

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
MERGE {qualifiedTableName} WITH (UPDLOCK, HOLDLOCK) AS target
USING (VALUES (@CandidateId, @IsHealthy, @HealthScore, SYSDATETIMEOFFSET(), @IsLeader, @MetadataJson))
    AS source (CandidateId, IsHealthy, HealthScore, LastUpdated, IsLeader, MetadataJson)
    ON target.CandidateId = source.CandidateId
WHEN MATCHED THEN
    UPDATE SET IsHealthy = source.IsHealthy, HealthScore = source.HealthScore, LastUpdated = source.LastUpdated, IsLeader = source.IsLeader, MetadataJson = source.MetadataJson
WHEN NOT MATCHED THEN
    INSERT (CandidateId, IsHealthy, HealthScore, LastUpdated, IsLeader, MetadataJson)
    VALUES (source.CandidateId, source.IsHealthy, source.HealthScore, source.LastUpdated, source.IsLeader, source.MetadataJson);";

		// Schema and table names are validated by SafeIdentifierRegex at construction time
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
		await using var command = new SqlCommand(sql, connection)
		{
			CommandTimeout = _healthOptions.CommandTimeoutSeconds
		};
#pragma warning restore CA2100

		_ = command.Parameters.AddWithValue("@CandidateId", candidateId);
		_ = command.Parameters.AddWithValue("@IsHealthy", isHealthy);
		_ = command.Parameters.AddWithValue("@HealthScore", isHealthy ? 1.0 : 0.0);
		_ = command.Parameters.AddWithValue("@IsLeader", _inner.IsLeader);
		_ = command.Parameters.AddWithValue("@MetadataJson", metadataJson);

		_ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

	private async Task RemoveHealthRecordAsync(string candidateId, CancellationToken cancellationToken)
	{
        if (_store is not null) { await _store.RemoveAsync(candidateId, cancellationToken).ConfigureAwait(false); return; }
		var qualifiedTableName = $"[{_healthOptions.SchemaName}].[{_healthOptions.TableName}]";

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Schema and table names are validated by SafeIdentifierRegex at construction time
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
		await using var command = new SqlCommand(
			$"DELETE FROM {qualifiedTableName} WHERE CandidateId = @CandidateId",
			connection)
		{
			CommandTimeout = _healthOptions.CommandTimeoutSeconds
		};
#pragma warning restore CA2100

		_ = command.Parameters.AddWithValue("@CandidateId", candidateId);
		_ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

    private static SqlServerHealthBasedLeaderElectionOptions Snapshot(SqlServerHealthBasedLeaderElectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var snapshot = new SqlServerHealthBasedLeaderElectionOptions
        {
            ConnectionString = options.ConnectionString, LockResource = options.LockResource,
            SchemaName = options.SchemaName, TableName = options.TableName,
            AutoCreateTable = options.AutoCreateTable, StepDownWhenUnhealthy = options.StepDownWhenUnhealthy,
            HealthExpirationSeconds = options.HealthExpirationSeconds, CommandTimeoutSeconds = options.CommandTimeoutSeconds
        };
        var validation = new SqlServerHealthBasedLeaderElectionOptionsValidator().Validate(null, snapshot);
        if (validation.Failed) { throw new OptionsValidationException(Options.DefaultName, typeof(SqlServerHealthBasedLeaderElectionOptions), validation.Failures); }
        return snapshot;
    }

	private static void ValidateIdentifier(string value, string parameterName)
	{
		if (!SafeIdentifierRegex().IsMatch(value))
		{
			throw new ArgumentException($"Invalid SQL identifier: '{value}'. Only alphanumeric characters and underscores are allowed.", parameterName);
		}
	}

	[LoggerMessage(LeaderElectionEventId.SqlServerStarting + 100, LogLevel.Information,
		"Starting health-based leader election for candidate {CandidateId}")]
	private partial void LogStarted(string candidateId);

	[LoggerMessage(LeaderElectionEventId.SqlServerStopping + 100, LogLevel.Information,
		"Stopping health-based leader election for candidate {CandidateId}")]
	private partial void LogStopped(string candidateId);

	[LoggerMessage(LeaderElectionEventId.SqlServerBecameLeader + 100, LogLevel.Debug,
		"Updated health for candidate {CandidateId}: {IsHealthy}")]
	private partial void LogHealthUpdated(string candidateId, bool isHealthy);

	[LoggerMessage(LeaderElectionEventId.SqlServerLostLeadership + 100, LogLevel.Warning,
		"Leader {CandidateId} stepping down due to unhealthy status")]
	private partial void LogSteppingDown(string candidateId);

	[LoggerMessage(LeaderElectionEventId.SqlServerLockReleaseError + 100, LogLevel.Warning,
		"Error removing health record for candidate {CandidateId}")]
	private partial void LogHealthRemovalError(Exception ex, string candidateId);
}
