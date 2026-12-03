// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;


using Excalibur.Data.Validation;
using Excalibur.Dispatch;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Sqlite;

/// <summary>
/// SQLite implementation of <see cref="IEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Lightweight event store for local development, testing, and embedded scenarios.
/// Auto-creates tables on first use. Zero Docker dependency.
/// </para>
/// <para>
/// SQLite uses WAL mode for concurrent read access while writing.
/// Concurrency is enforced via UNIQUE(AggregateId, AggregateType, Version, TenantId).
/// </para>
/// <para>
/// Every stream is scoped to a tenant, matching every other <see cref="IEventStore"/> provider in this
/// framework. The tenant participates in stream IDENTITY, not merely in read filters: two tenants may
/// independently own a stream at the same natural aggregate id, and a duplicate append is rejected only
/// within the writer's own tenant.
/// </para>
/// </remarks>
public sealed partial class SqliteEventStore : IEventStore, ITransactionalProjectionEventStore
{
	private readonly string _connectionString;
	private readonly string _table;
	private readonly ILogger<SqliteEventStore> _logger;
	private readonly ITenantContext _tenantContext;

	// The DEPLOYMENT MODE (TenantContextOptions.RequireTenant, set by AddMultiTenancy()) -- NOT "is a
	// context present", which is now always true. Only a single-tenant deployment may have its legacy
	// untenanted rows converged onto the single-tenant identity; doing that in a multi-tenant deployment
	// would move that host's genuinely-untenanted system rows into the default tenant's partition. Mirrors
	// SqliteSnapshotStore's identical field, for the identical reason.
	private readonly bool _requireTenant;

	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);

	/// <summary>
	/// Initializes a new instance of the <see cref="SqliteEventStore"/> class.
	/// </summary>
	/// <param name="connectionString">The SQLite connection string (e.g., "Data Source=events.db").</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions streams by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="table">The event store table name. Default: "Events".</param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options; its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) selects the deployment mode for the startup schema handshake, which decides
	/// whether legacy untenanted rows may be converged onto the single-tenant identity.
	/// </param>
	public SqliteEventStore(
		string connectionString,
		ILogger<SqliteEventStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions,
		string table = "Events")
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(tenantContext);
		// The table name is interpolated directly into DDL and statement text (never parameterized -- SQL
		// does not allow a parameterized identifier), so it must be allowlist-validated before it can reach
		// SqliteTableInitializer or any query this store issues. Matches the outbox providers' fix for the
		// identical hazard on their own table-name inputs.
		SqlIdentifierValidator.ThrowIfInvalid(table, nameof(table));

		_connectionString = connectionString;
		_logger = logger;
		_table = table;
		_tenantContext = tenantContext;
		ArgumentNullException.ThrowIfNull(tenantContextOptions);
		_requireTenant = tenantContextOptions.Value.RequireTenant;
	}

	/// <inheritdoc/>
	public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		return await LoadAsync(aggregateId, aggregateType, -1, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		await using var connection = CreateConnection();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		await SqliteTableInitializer.EnsureEventsTableAsync(connection, _table, _requireTenant, cancellationToken)
			.ConfigureAwait(false);

		var scope = CurrentTenantScope;
		// UNCONDITIONAL, matching SqliteSnapshotStore's identical reasoning: the write stores every row
		// under a tenant term (the resolved tenant, or the reserved untenanted sentinel), so an UNSCOPED
		// read must filter too -- a conditional predicate would match ANY tenant's stream for this
		// aggregate. Read and write must agree on the key; here that means both are unconditional.
		var sql = $"""
			SELECT EventId, AggregateId, AggregateType, EventType,
			       EventData, Metadata, Version, Timestamp, GlobalPosition
			FROM [{_table}]
			WHERE AggregateId = @AggregateId AND AggregateType = @AggregateType AND TenantId = @TenantId AND Version > @FromVersion
			ORDER BY Version ASC
			""";

		var rows = await SqliteCommands.QueryAsync(connection, ReadEventRow,
				sql,
				[("AggregateId", aggregateId), ("AggregateType", aggregateType), ("TenantId", KeyedTenantPartition.FromScope(scope).TenantId), ("FromVersion", fromVersion)],
				cancellationToken: cancellationToken).ConfigureAwait(false);

		return rows.Select(r => new StoredEvent(
			r.EventId,
			r.AggregateId,
			r.AggregateType,
			r.EventType,
			r.EventData,
			r.Metadata,
			r.Version,
			DateTimeOffset.Parse(r.Timestamp)) { GlobalPosition = r.GlobalPosition }).ToList();
	}

	/// <inheritdoc/>
	public ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken) =>
        AppendCommitBoundary.ExecuteAsync(state =>
            AppendCoreAsync(aggregateId, aggregateType, events, expectedVersion, null, state, cancellationToken));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "One append transaction owns concurrency, optional projection writes, position allocation and commit certainty; history mapping is delegated.")]
    private async ValueTask<AppendResult> AppendCoreAsync(string aggregateId, string aggregateType,
        IEnumerable<EventData> events, long expectedVersion,
        Func<ProjectionTransaction, CancellationToken, ValueTask>? apply, AppendCommitBoundary? boundary,
        CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		var tenantId = KeyedTenantPartition.FromScope(CurrentTenantScope).TenantId;
        var eventList = events.Select(static item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            return (Event: item, EventId: item.EventId, EventType: item.EventType);
        }).ToArray();
        var uniqueIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var captured in eventList)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(captured.EventId);
            if (!uniqueIds.Add(captured.EventId))
            {
                throw new ArgumentException("An append must contain distinct event identifiers.", nameof(events));
            }
        }
        var lastVersion = checked(expectedVersion + eventList.Length);
        var appendKind = apply is null ? 0 : 1;

		if (eventList.Length == 0)
		{
			// No events appended, so there is no first-event position. Report null — the canonical
			// "no position" sentinel shared by InMemory/SqlServer/Postgres — never a real position like 0.
			return AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null);
		}

		await using var connection = CreateConnection();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		await SqliteTableInitializer.EnsureEventsTableAsync(connection, _table, _requireTenant, cancellationToken)
			.ConfigureAwait(false);

		// Enable WAL mode for better concurrent access
		await SqliteCommands.ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken: cancellationToken).ConfigureAwait(false);

		// Every append holds the writer reservation before checking identity ownership or history.
#pragma warning disable CA1849 // The explicit nondeferred SQLite transaction overload has no asynchronous equivalent.
        await using var transaction = connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849

		try
		{
			// Check current version, scoped to this writer's tenant. UNCONDITIONAL for the same reason as
			// the read path: the version probe and the UNIQUE key it protects must agree on what identifies
			// a stream, or the probe and the constraint disagree exactly the way that produced the
			// non-converging conflict this fix closes (see the DDL's own remarks).
			var currentVersion = await SqliteCommands.ScalarAsync(connection,
					$"SELECT MAX(Version) FROM [{_table}] WHERE AggregateId = @AggregateId AND AggregateType = @AggregateType AND TenantId = @TenantId",
					[("AggregateId", aggregateId), ("AggregateType", aggregateType), ("TenantId", tenantId)],
					transaction,
					cancellationToken: cancellationToken).ConfigureAwait(false) ?? -1;

			if (currentVersion != expectedVersion)
			{
				var committedRetry = await FindCommittedBatchAsync(connection, transaction,
                    aggregateId, aggregateType, tenantId, eventList.Select(static e => e.EventId).ToArray(),
                    expectedVersion, lastVersion, appendKind, cancellationToken).ConfigureAwait(false);
                if (committedRetry is not null)
                {
                    return committedRetry;
                }

				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

            // Check identity ownership while holding SQLite's writer reservation, before any callback.
            // Chunking bounds parameter count independently of the caller's append size.
            foreach (var ids in eventList.Select(static e => e.EventId).Chunk(200))
            {
                var parameters = new (string Name, object? Value)[ids.Length + 1];
                parameters[0] = ("TenantId", tenantId);
                var placeholders = new string[ids.Length];
                for (var index = 0; index < ids.Length; index++)
                {
                    placeholders[index] = "@Id" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    parameters[index + 1] = (placeholders[index], ids[index]);
                }
                var overlap = await SqliteCommands.ScalarAsync(connection,
                    $"SELECT EXISTS(SELECT 1 FROM [{_table}] WHERE TenantId = @TenantId AND EventId IN ({string.Join(",", placeholders)}));",
                    parameters, transaction, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (overlap != 0)
                {
                    return AppendResult.CreateFailure("An event identifier already belongs to a committed append in this tenant. Retry with the original batch and expected version.");
                }
            }

            if (apply is not null)
            {
                var history = await ReadTransactionalHistoryAsync(connection, transaction, aggregateId, aggregateType, tenantId, cancellationToken)
                    .ConfigureAwait(false);
                await apply(new ProjectionTransaction(transaction, history, tenantId, "[" + _table + "]"), cancellationToken).ConfigureAwait(false);
            }

			var version = currentVersion;

			// Reserve this append's block of global positions from the counter row, inside this
			// transaction. The increment rolls back with the transaction, so an aborted append burns no
			// position and the committed stream stays a contiguous prefix with no holes for a subscriber
			// to stall on. last_insert_rowid() cannot provide that: a rolled-back insert still consumes
			// its rowid when the column is AUTOINCREMENT, and reuses one when it is not.
			var allocated = await SqliteCommands.ScalarAsync(connection,
					$"UPDATE [{_table}_Position] SET Value = Value + @Count WHERE Id = 1 AND Value >= 0 AND Value <= @MaxBeforeAllocation RETURNING Value - @Count + 1;",
					[("Count", eventList.Length), ("MaxBeforeAllocation", long.MaxValue - eventList.Length)],
					transaction,
					cancellationToken: cancellationToken).ConfigureAwait(false);

			// A null here means the UPDATE matched no row, so the counter row is missing -- an unrun
			// schema script. It THROWS rather than returning a failed result, which is deliberate and
			// deliberately unlike SQL Server, where the same fault arrives as an exception inside the
			// allocation batch and is converted to a failed result at the append boundary.
			//
			// This store's stated rule is that a failed result means "this could succeed if you try
			// again", and an unrun schema script cannot. The same rule is what makes an append breaching
			// its own constraint throw here rather than reporting a conflict. Whether the other providers
			// should match SQLite or SQLite should match them is a contract decision across all five and
			// the public interface, not something to settle per-provider; until it is ruled, this stays
			// consistent with the rest of THIS provider.
			//
			// Inserting the counter row lazily is not the alternative: it would race other appenders and
			// hand out duplicate positions.
			var firstPosition = allocated
				?? throw new InvalidOperationException(
					$"The global position counter row is missing, invalid or exhausted in [{_table}_Position]. The event store "
					+ "cannot allocate stream positions without it. Run the event store schema script "
					+ "against this database; it creates the counter table and seeds the single row it "
					+ "requires.");

			var nextPosition = firstPosition;

			foreach (var captured in eventList)
			{
                var @event = captured.Event;
                var eventTypeName = captured.EventType;
				version++;
				var eventData = EventDataBytes.Of(@event.Data);
				var metadata = EventDataBytes.Of(@event.Metadata);

				var sql = $"""
					INSERT INTO [{_table}] (BatchFirstPosition, BatchEventCount, AppendKind, GlobalPosition, EventId, AggregateId, AggregateType, EventType, EventData, Metadata, Version, Timestamp, TenantId)
					VALUES (@BatchFirstPosition, @BatchEventCount, @AppendKind, @GlobalPosition, @EventId, @AggregateId, @AggregateType, @EventType, @EventData, @Metadata, @Version, @Timestamp, @TenantId);
					""";

				var position = nextPosition++;

				_ = await SqliteCommands.ExecuteAsync(connection,
						sql,
						[("BatchFirstPosition", firstPosition), ("BatchEventCount", eventList.Length), ("AppendKind", appendKind), ("GlobalPosition", position), ("EventId", captured.EventId), ("AggregateId", aggregateId), ("AggregateType", aggregateType), ("EventType", eventTypeName), ("EventData", eventData), ("Metadata", metadata), ("Version", version), ("Timestamp", @event.OccurredAt.ToString("O")), ("TenantId", tenantId)],
						transaction,
						cancellationToken: cancellationToken).ConfigureAwait(false);

			}

            var committed = AppendResult.CreateSuccess(version, firstPosition, firstPosition + eventList.Length - 1);
            boundary?.MarkDispatched();
            await CommitTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            boundary?.MarkAcknowledged(committed);

			_logger.LogDebug(
				"Appended {Count} events to {AggregateType}/{AggregateId} at version {Version}",
				eventList.Length, aggregateType, aggregateId, version);

			// The counter hands out one contiguous run per append -- nextPosition walks it above -- so the
			// last event sits at firstPosition + eventList.Length - 1.
			return AppendResult.CreateSuccess(version, firstPosition, firstPosition + eventList.Length - 1);
		}
		catch (SqliteException ex) when (boundary?.Dispatched != true && ex.SqliteErrorCode == SqliteConstraintErrorCode)
		{
			// Nothing was written -- the transaction never committed, so a connection that is not this one
			// sees none of it. The only question left is whether this append lost its version precondition
			// to another writer, which is a concurrency conflict, or breached a constraint of its own,
			// which is not.
			var currentVersion = await ReadActualVersionOnFreshConnectionAsync(aggregateId, aggregateType, tenantId, cancellationToken)
				.ConfigureAwait(false);

			if (IsLostRace(ex, currentVersion, expectedVersion))
			{
				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			throw;
		}
	}

    private async ValueTask<AppendResult?> FindCommittedBatchAsync(SqliteConnection connection,
        System.Data.Common.DbTransaction transaction, string aggregateId, string aggregateType, string tenantId,
        string[] eventIds, long expectedVersion, long lastVersion, int appendKind, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
#pragma warning disable CA2100 // Constructor validates the table identifier; all data values are parameters.
        command.CommandText = $"""
            SELECT EventId, Version, GlobalPosition, BatchFirstPosition, BatchEventCount, AppendKind
            FROM [{_table}]
            WHERE AggregateId = @AggregateId AND AggregateType = @AggregateType AND TenantId = @TenantId
              AND Version > @ExpectedVersion AND Version <= @LastVersion
            ORDER BY Version;
            """;
#pragma warning restore CA2100
        _ = command.Parameters.AddWithValue("@AggregateId", aggregateId);
        _ = command.Parameters.AddWithValue("@AggregateType", aggregateType);
        _ = command.Parameters.AddWithValue("@TenantId", tenantId);
        _ = command.Parameters.AddWithValue("@ExpectedVersion", expectedVersion);
        _ = command.Parameters.AddWithValue("@LastVersion", lastVersion);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var index = 0;
        long firstPosition = 0;
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (index >= eventIds.Length || await reader.IsDBNullAsync(3, token).ConfigureAwait(false)
                || await reader.IsDBNullAsync(4, token).ConfigureAwait(false)
                || await reader.IsDBNullAsync(5, token).ConfigureAwait(false))
            {
                return null;
            }
            var position = reader.GetInt64(2);
            if (index == 0)
            {
                firstPosition = position;
            }
            if (!string.Equals(reader.GetString(0), eventIds[index], StringComparison.Ordinal)
                || reader.GetInt64(1) != checked(expectedVersion + index + 1)
                || position != checked(firstPosition + index)
                || firstPosition <= 0 || reader.GetInt64(3) != firstPosition
                || reader.GetInt64(4) != eventIds.Length || reader.GetInt64(5) != appendKind)
            {
                return null;
            }
            index++;
        }
        return index == eventIds.Length
            ? AppendResult.CreateAlreadyCommitted(lastVersion, firstPosition, checked(firstPosition + index - 1))
            : null;
    }

	/// <summary>
	/// The primary SQLite result code for a constraint violation, <c>SQLITE_CONSTRAINT</c>.
	/// </summary>
	/// <remarks>
	/// A PRIMARY code, shared by every kind of constraint. Which constraint was breached is carried in the
	/// EXTENDED code, and the two must not be confused: see <see cref="IsStreamUniqueViolation"/>.
	/// </remarks>
	private const int SqliteConstraintErrorCode = 19;

	/// <summary>
	/// The extended SQLite result code for a uniqueness collision, <c>SQLITE_CONSTRAINT_UNIQUE</c>.
	/// </summary>
	private const int SqliteConstraintUniqueErrorCode = 2067;

	/// <summary>
	/// The extended SQLite result code for a primary-key collision, <c>SQLITE_CONSTRAINT_PRIMARYKEY</c>.
	/// </summary>
	private const int SqliteConstraintPrimaryKeyErrorCode = 1555;

	/// <summary>
	/// Determines whether the exception is the stream uniqueness violation used for optimistic concurrency,
	/// rather than any other constraint on the events table.
	/// </summary>
	/// <param name="ex"> The exception to classify. </param>
	/// <returns> <see langword="true"/> when the error is a uniqueness collision. </returns>
	/// <remarks>
	/// <para>
	/// The distinction is between SQLite's primary and extended result codes, and it is load-bearing.
	/// <c>SQLITE_CONSTRAINT</c> is the primary code for EVERY constraint the table declares -- and this one
	/// declares eight NOT NULL columns as well as the UNIQUE stream key. Reading only the primary code
	/// therefore classifies a NOT NULL breach, a CHECK breach or a foreign-key breach as a lost race, and a
	/// caller whose retry policy keys on the conflict flag then reloads and re-attempts a write that cannot
	/// ever succeed, for as many attempts as its policy allows. The extended code names which constraint
	/// was breached, and only a uniqueness collision proves that another writer claimed this version.
	/// </para>
	/// <para>
	/// Both uniqueness codes are accepted because the same logical collision is reported under either
	/// depending on how the uniqueness was declared. The inner-exception chain is walked so that a driver
	/// error arriving wrapped is classified by what it is rather than by what wrapped it.
	/// </para>
	/// </remarks>
	private static bool IsStreamUniqueViolation(Exception? ex)
	{
		for (var current = ex; current is not null; current = current.InnerException)
		{
			if (current is SqliteException sqliteException
				&& sqliteException.SqliteExtendedErrorCode
					is SqliteConstraintUniqueErrorCode or SqliteConstraintPrimaryKeyErrorCode)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Determines whether a failed append lost an optimistic-concurrency race, rather than failing on its
	/// own account.
	/// </summary>
	/// <param name="ex"> The exception that ended the append. </param>
	/// <param name="currentVersion"> The stream's committed version re-read on a fresh connection, or <see langword="null"/> if it could not be read. </param>
	/// <param name="expectedVersion"> The version the append required the stream to be at. </param>
	/// <returns> <see langword="true"/> when the append is a concurrency conflict; otherwise <see langword="false"/>. </returns>
	/// <remarks>
	/// <para>
	/// A uniqueness collision on the stream key is a proof of conflict from the error alone, and it stands
	/// even when the follow-up read cannot be performed -- so it is the first branch. Without it, a lost
	/// race whose re-read also failed would be demoted to an ordinary failure.
	/// </para>
	/// <para>
	/// Behind it stands the structural test, which asks the question the error code only approximates: the
	/// append committed nothing, so if the stream is no longer at the version it required, the precondition
	/// was lost to another writer whatever constraint surfaced. It cannot over-report -- a stream still
	/// sitting at the expected version proves nothing else claimed it, so the breach is the append's own
	/// and is raised as one rather than dressed as a conflict the caller would pointlessly retry.
	/// </para>
	/// <para>
	/// A re-read that failed reports no value rather than an estimate, because this decision is what the
	/// value feeds: an estimate would read as "the stream moved" and manufacture a conflict out of a
	/// measurement that never happened, and the expected version would read as "it did not" and deny one
	/// on the same non-evidence.
	/// </para>
	/// </remarks>
	private static bool IsLostRace(Exception ex, long? currentVersion, long expectedVersion) =>
		IsStreamUniqueViolation(ex) || (currentVersion is { } version && version != expectedVersion);

	/// <summary>
	/// Reads the actual committed <c>MAX(Version)</c> for an aggregate <b>within this store's current
	/// tenant scope</b> on a FRESH connection, used to populate the concurrency-conflict result after a
	/// UNIQUE-constraint violation during append.
	/// </summary>
	/// <remarks>
	/// A fresh connection is required — NOT the appending connection: that connection holds a pending, failed
	/// transaction, so reusing it without that transaction throws <see cref="InvalidOperationException"/>
	/// ("transaction required"), and reading WITH it would return this writer's own uncommitted state. A separate
	/// connection reads the version the winning writer committed. Scoped to <see cref="CurrentTenantScope"/> so a
	/// conflict re-read never crosses into another tenant's stream — the constraint that produced the conflict is
	/// itself tenant-scoped, and the re-read must agree. Any non-cancellation re-read failure returns
	/// <see langword="null"/> (the caller then supplies a fallback) so a concurrency conflict is never turned into an
	/// escaped exception — the exact version is not load-bearing (classification drives the repository retry);
	/// cancellation propagates.
	/// Extracted as <see langword="internal"/> for direct, deterministic unit testing of the conflict re-read.
	/// </remarks>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>
	/// The committed <c>MAX(Version)</c> for the aggregate within this store's tenant scope (<c>-1</c> when it has
	/// no events), or <see langword="null"/> if the fresh-connection re-read itself failed (a non-cancellation
	/// error) — callers supply a fallback in that case.
	/// </returns>
	internal ValueTask<long?> ReadActualVersionOnFreshConnectionAsync(
        string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
        ReadActualVersionOnFreshConnectionAsync(aggregateId, aggregateType,
            KeyedTenantPartition.FromScope(CurrentTenantScope).TenantId, cancellationToken);

    private async ValueTask<long?> ReadActualVersionOnFreshConnectionAsync(
        string aggregateId, string aggregateType, string tenantId, CancellationToken cancellationToken)
	{
		try
		{
			await using var conflictConnection = CreateConnection();
			await conflictConnection.OpenAsync(cancellationToken).ConfigureAwait(false);

			return await SqliteCommands.ScalarAsync(conflictConnection,
					$"SELECT MAX(Version) FROM [{_table}] WHERE AggregateId = @AggregateId AND AggregateType = @AggregateType AND TenantId = @TenantId",
					[("AggregateId", aggregateId), ("AggregateType", aggregateType), ("TenantId", tenantId)],
					cancellationToken: cancellationToken).ConfigureAwait(false) ?? -1;
		}
		catch (Exception reReadEx) when (reReadEx is not OperationCanceledException)
		{
			_logger.LogDebug(reReadEx,
				"Could not re-read current version after constraint violation for {AggregateType}/{AggregateId}",
				aggregateType, aggregateId);
			return null;
		}
	}

	private SqliteConnection CreateConnection() => new(_connectionString);

    private static StoredEventRow ReadEventRow(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
        row.IsDBNull(4) ? null : (byte[])row.GetValue(4),
        row.IsDBNull(5) ? null : (byte[])row.GetValue(5), row.GetInt64(6), row.GetString(7), row.GetInt64(8));

	private sealed record StoredEventRow(
		string EventId,
		string AggregateId,
		string AggregateType,
		string EventType,
		byte[]? EventData,
		byte[]? Metadata,
		long Version,
		string Timestamp,
		long GlobalPosition);
}
