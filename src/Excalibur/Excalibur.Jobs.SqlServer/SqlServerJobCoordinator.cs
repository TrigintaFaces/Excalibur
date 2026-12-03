// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Dapper;

using Excalibur.Jobs.Coordination;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Jobs.SqlServer;

/// <summary>
/// SQL Server-based implementation of <see cref="IJobLockProvider"/>, <see cref="IJobRegistry"/>,
/// and <see cref="IJobDistributor"/> for distributed job coordination.
/// Uses Dapper for all data access operations.
/// </summary>
/// <remarks>
/// <para>
/// <b>Tenancy: these tables have no tenant dimension, and that is a decision rather than an omission.</b>
/// Every statement this type emits addresses process-coordination state -- which host holds a named job
/// lock, which processing instances are alive, which instance a unit of work was handed to, and whether
/// it finished. None of it is a tenant's data. A job lock is mutual exclusion between HOSTS: two hosts
/// contending for one job key must see each other regardless of which tenants either is serving, so
/// partitioning the lock table by tenant would not isolate anything, it would let two hosts hold the same
/// lock. The instance registry and its heartbeats describe the deployment, and the queue and completion
/// rows name an instance and a job key.
/// </para>
/// <para>
/// The job PAYLOAD is a different question and is the caller's, not this table's: the coordinator carries
/// it as an opaque string and never interprets it. A job whose work is tenant-scoped establishes that
/// scope in the handler, from its own payload, against a store that is tenant-confined -- it does not
/// inherit a scope from the coordination row that scheduled it.
/// </para>
/// <para>
/// <b>The election has named consequences, stated here rather than left implicit.</b> The split is
/// per TABLE, not per package: <c>Locks</c> and <c>Instances</c> are the global-infrastructure election
/// above; <c>Queue</c> and <c>Completions</c> carry the caller's payload but are dispatch-internal, with no
/// consumer-facing read path today -- that is a live, re-checkable fact, not a permanent exemption.
/// </para>
/// <list type="number">
/// <item><description>
/// <c>Locks.JobKey</c> is caller-supplied and is the whole primary key, so two hosts using the same
/// job-key string contend for one lock regardless of tenant. In a shared deployment one tenant's
/// scheduled job can therefore BLOCK another tenant's identically-named job indefinitely -- a denial
/// shape, invisible to the loser, who simply never acquires.
/// </description></item>
/// <item><description>
/// <see cref="GetActiveInstancesAsync"/> returns every host in the deployment to any caller; the returned
/// <see cref="Excalibur.Jobs.Coordination.JobInstanceInfo"/> carries no tenant field because an instance
/// is a machine identity (<c>Environment.MachineName + "_" + Environment.ProcessId</c>), not a tenant one.
/// </description></item>
/// <item><description>
/// Instance unregistration and the stale-instance sweep act on instance identity and heartbeat age alone,
/// with no further scope -- correct for a registry of hosts, not of tenants.
/// </description></item>
/// </list>
/// <para>
/// Recorded here because absence is not self-documenting: a reader who greps this package for a tenant
/// term and finds none cannot tell a considered decision from a forgotten one, and adding a term to make
/// the grep uniform is how a coordination table stops coordinating.
/// </para>
/// </remarks>
public sealed partial class SqlServerJobCoordinator : IJobLockProvider, IJobRegistry, IJobDistributor
{
	private readonly Func<SqlConnection> _connectionFactory;
	private readonly SqlServerJobCoordinatorOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger<SqlServerJobCoordinator> _logger;
	private readonly string _schema;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerJobCoordinator"/> class.
	/// </summary>
	/// <param name="options">The coordinator configuration options.</param>
	/// <param name="timeProvider">The time provider used for lock-expiry and liveness decisions.</param>
	/// <param name="logger">The logger instance.</param>
	public SqlServerJobCoordinator(
		IOptions<SqlServerJobCoordinatorOptions> options,
		TimeProvider timeProvider,
		ILogger<SqlServerJobCoordinator> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		_options = options.Value;
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_schema = _options.SchemaName;
		_connectionFactory = () => new SqlConnection(_options.ConnectionString);
	}

	/// <inheritdoc />
	public async Task<IDistributedJobLock?> TryAcquireLockAsync(
		string jobKey,
		TimeSpan lockDuration,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);

		var instanceId = Environment.MachineName + "_" + Environment.ProcessId;
		var now = _timeProvider.GetUtcNow();
		var expiresAt = now.Add(lockDuration);

		// Attempt to insert the lock row; if it already exists and hasn't expired, skip.
		// If an expired row exists for the same key, delete it first.
		var cleanupSql = $"""
			DELETE FROM [{_schema}].[Locks]
			WHERE [JobKey] = @JobKey AND [ExpiresAt] < @Now
			""";

		var insertSql = $"""
			INSERT INTO [{_schema}].[Locks] ([JobKey], [InstanceId], [AcquiredAt], [ExpiresAt])
			SELECT @JobKey, @InstanceId, @AcquiredAt, @ExpiresAt
			WHERE NOT EXISTS (
				SELECT 1 FROM [{_schema}].[Locks] WHERE [JobKey] = @JobKey
			)
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Clean up expired locks first
		_ = await connection.ExecuteAsync(cleanupSql, new { JobKey = jobKey, Now = now }).ConfigureAwait(false);

		// Attempt to acquire
		var rowsAffected = await connection.ExecuteAsync(
			insertSql,
			new { JobKey = jobKey, InstanceId = instanceId, AcquiredAt = now, ExpiresAt = expiresAt }).ConfigureAwait(false);

		if (rowsAffected > 0)
		{
			LogLockAcquired(jobKey, instanceId);
			return new SqlServerDistributedJobLock(
				_connectionFactory, _schema, jobKey, instanceId, now, expiresAt, _timeProvider, _logger);
		}

		LogLockAcquisitionFailed(jobKey, instanceId);
		return null;
	}

	/// <inheritdoc />
	public async Task RegisterInstanceAsync(
		string instanceId,
		JobInstanceInfo instanceInfo,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
		ArgumentNullException.ThrowIfNull(instanceInfo);

		var data = JsonSerializer.Serialize(instanceInfo, SqlServerJobCoordinatorSerializerContext.Default.JobInstanceInfo);

		var sql = $"""
			MERGE [{_schema}].[Instances] WITH (UPDLOCK, HOLDLOCK) AS target
			USING (SELECT @InstanceId AS InstanceId) AS source
			ON target.[InstanceId] = source.InstanceId
			WHEN MATCHED THEN
				UPDATE SET [HostName] = @HostName, [Data] = @Data, [HeartbeatAt] = @HeartbeatAt
			WHEN NOT MATCHED THEN
				INSERT ([InstanceId], [HostName], [Data], [HeartbeatAt], [RegisteredAt])
				VALUES (@InstanceId, @HostName, @Data, @HeartbeatAt, @RegisteredAt);
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(sql, new
		{
			InstanceId = instanceId,
			instanceInfo.HostName,
			Data = data,
			HeartbeatAt = _timeProvider.GetUtcNow(),
			RegisteredAt = _timeProvider.GetUtcNow()
		}).ConfigureAwait(false);

		LogInstanceRegistered(instanceId, instanceInfo.HostName);
	}

	/// <inheritdoc />
	public async Task UnregisterInstanceAsync(string instanceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

		var sql = $"""
			DELETE FROM [{_schema}].[Instances]
			WHERE [InstanceId] = @InstanceId
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(sql, new { InstanceId = instanceId }).ConfigureAwait(false);

		LogInstanceUnregistered(instanceId);
	}

	/// <inheritdoc />
	public async Task<IEnumerable<JobInstanceInfo>> GetActiveInstancesAsync(CancellationToken cancellationToken)
	{
		var heartbeatCutoff = _timeProvider.GetUtcNow() - _options.InstanceTtl;

		// Clean up stale instances and return active ones
		var cleanupSql = $"""
			DELETE FROM [{_schema}].[Instances]
			WHERE [HeartbeatAt] < @HeartbeatCutoff
			""";

		var selectSql = $"""
			SELECT [Data]
			FROM [{_schema}].[Instances]
			WHERE [HeartbeatAt] >= @HeartbeatCutoff
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(cleanupSql, new { HeartbeatCutoff = heartbeatCutoff }).ConfigureAwait(false);

		var rows = await connection.QueryAsync<string>(selectSql, new { HeartbeatCutoff = heartbeatCutoff }).ConfigureAwait(false);

		var instances = new List<JobInstanceInfo>();
		foreach (var row in rows)
		{
			try
			{
				var info = JsonSerializer.Deserialize(row, SqlServerJobCoordinatorSerializerContext.Default.JobInstanceInfo);
				if (info is not null)
				{
					instances.Add(info);
				}
			}
			catch (JsonException ex)
			{
				LogInstanceDeserializationFailed(ex);
			}
		}

		return instances;
	}

	/// <inheritdoc />
	[RequiresUnreferencedCode("Serializing job data of unknown type requires type metadata that may be removed during trimming")]
	[RequiresDynamicCode("Serializing job data of unknown type may require runtime code generation")]
	public async Task<string?> DistributeJobAsync(
		string jobKey,
		object jobData,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);

		var activeInstances = await GetActiveInstancesAsync(cancellationToken).ConfigureAwait(false);
		var availableInstance = activeInstances
			.Where(i => i.IsHealthy(TimeSpan.FromMinutes(2), _timeProvider) &&
				i.ActiveJobCount < i.Capabilities.MaxConcurrentJobs)
			.OrderBy(static i => i.ActiveJobCount)
			.ThenByDescending(static i => i.Capabilities.Priority)
			.FirstOrDefault();

		if (availableInstance is null)
		{
			LogNoInstanceAvailable(jobKey);
			return null;
		}

		var serializedData = SerializePayload(jobData);

		var sql = $"""
			INSERT INTO [{_schema}].[Queue] ([JobKey], [AssignedInstance], [JobData], [CreatedAt], [Status])
			VALUES (@JobKey, @AssignedInstance, @JobData, @CreatedAt, 0)
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(sql, new
		{
			JobKey = jobKey,
			AssignedInstance = availableInstance.InstanceId,
			JobData = serializedData,
			CreatedAt = _timeProvider.GetUtcNow()
		}).ConfigureAwait(false);

		LogJobDistributed(jobKey, availableInstance.InstanceId);
		return availableInstance.InstanceId;
	}

	/// <inheritdoc />
	[RequiresUnreferencedCode("Serializing result data of unknown type requires type metadata that may be removed during trimming")]
	[RequiresDynamicCode("Serializing result data of unknown type may require runtime code generation")]
	public async Task ReportJobCompletionAsync(
		string jobKey,
		string instanceId,
		bool success,
		object? result,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);
		ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

		string? resultData = null;
		if (result is not null)
		{
			resultData = SerializePayload(result);
		}

		// Expired completions are swept here, on the write that grows the table, the same way stale instances
		// are swept when instances are read. The shipped schema indexes CompletedAt for this range delete.
		var cleanupSql = $"""
			DELETE FROM [{_schema}].[Completions]
			WHERE [CompletedAt] < @RetentionCutoff
			""";

		var sql = $"""
			INSERT INTO [{_schema}].[Completions] ([JobKey], [InstanceId], [Success], [ResultData], [CompletedAt])
			VALUES (@JobKey, @InstanceId, @Success, @ResultData, @CompletedAt)
			""";

		var now = _timeProvider.GetUtcNow();

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(cleanupSql, new { RetentionCutoff = now - _options.CompletionRetention })
			.ConfigureAwait(false);

		_ = await connection.ExecuteAsync(sql, new
		{
			JobKey = jobKey,
			InstanceId = instanceId,
			Success = success,
			ResultData = resultData,
			CompletedAt = now
		}).ConfigureAwait(false);

		LogJobCompletionReported(jobKey, instanceId, success ? "Success" : "Failed");
	}

	[LoggerMessage(147420, LogLevel.Debug,
		"Acquired SQL Server distributed lock for job {JobKey} by instance {InstanceId}")]
	private partial void LogLockAcquired(string jobKey, string instanceId);

	[LoggerMessage(147421, LogLevel.Debug,
		"Failed to acquire SQL Server distributed lock for job {JobKey} by instance {InstanceId}")]
	private partial void LogLockAcquisitionFailed(string jobKey, string instanceId);

	[LoggerMessage(147422, LogLevel.Information,
		"Registered job processing instance {InstanceId} on host {HostName}")]
	private partial void LogInstanceRegistered(string instanceId, string hostName);

	[LoggerMessage(147423, LogLevel.Information,
		"Unregistered job processing instance {InstanceId}")]
	private partial void LogInstanceUnregistered(string instanceId);

	[LoggerMessage(147424, LogLevel.Warning,
		"Failed to deserialize instance info from SQL Server")]
	private partial void LogInstanceDeserializationFailed(Exception exception);

	[LoggerMessage(147425, LogLevel.Debug,
		"Distributed job {JobKey} to instance {InstanceId}")]
	private partial void LogJobDistributed(string jobKey, string instanceId);

	[LoggerMessage(147426, LogLevel.Warning,
		"No available instances found to process job {JobKey}")]
	private partial void LogNoInstanceAvailable(string jobKey);

	[LoggerMessage(147427, LogLevel.Debug,
		"Reported completion for job {JobKey} by instance {InstanceId}: {Status}")]
	private partial void LogJobCompletionReported(string jobKey, string instanceId, string status);

	/// <summary>
	/// Serializes an arbitrary job payload to the JSON text stored in the coordination tables.
	/// </summary>
	/// <param name="value">The payload to serialize.</param>
	/// <returns>The JSON representation of <paramref name="value"/>.</returns>
	[RequiresUnreferencedCode("Serializing a payload of unknown type requires type metadata that may be removed during trimming")]
	[RequiresDynamicCode("Serializing a payload of unknown type may require runtime code generation")]
	internal static string SerializePayload(object value) =>
		JsonSerializer.Serialize(value, value.GetType());
}
