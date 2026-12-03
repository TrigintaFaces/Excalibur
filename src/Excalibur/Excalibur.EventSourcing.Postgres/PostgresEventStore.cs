// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Excalibur.Data;
using Excalibur.Data.Observability;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Observability;
using Excalibur.EventSourcing.Postgres.Requests;
using Excalibur.EventSourcing.Sharding;

using Microsoft.Extensions.Logging;

using Npgsql;

namespace Excalibur.EventSourcing.Postgres;

/// <summary>
/// Postgres implementation of <see cref="IEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Provides atomic event appends with optimistic concurrency control.
/// Uses database transactions to ensure consistency.
/// Appends require a store-owned local transaction and reject an ambient
/// <see cref="System.Transactions.TransactionScope"/> before database access. Use
/// <see cref="AppendWithOutboxStagingAsync"/> to enlist outbox writes in the store-owned transaction.
/// </para>
/// <para>
/// This class supports two constructor patterns:
/// <list type="bullet">
/// <item><description>Simple: Connection string for most users</description></item>
/// <item><description>Advanced: NpgsqlDataSource for multi-database, pooling, or IDb integration</description></item>
/// </list>
/// </para>
/// <para>
/// Events arrive already serialized as <see cref="EventData"/>, and their payload and metadata bytes are
/// stored exactly as given.
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling", Justification = "The event transaction owner implements the append, erasure, archive and transactional projection capabilities together; payload history reading is delegated to PostgresTransactionalHistory.")]
public sealed partial class PostgresEventStore : IEventStore, IEventStoreErasure, IEventStoreArchive, IEventStoreVersionProbe, ITransactionalEventStore, ITransactionalProjectionEventStore
{
	private readonly NpgsqlDataSource _dataSource;
	private readonly PostgresEventStoreCapabilities _capabilities;
	private readonly ILogger<PostgresEventStore> _logger;
    private sealed record CapturedAppend(EventData[] Events, string[] EventIds, TenantScope Scope, int Kind);

    private static CapturedAppend CaptureAppend(IEnumerable<EventData> events, TenantScope scope, int kind, long expectedVersion)
    {
        var snapshot = events.ToArray();
        var ids = snapshot.Select(static item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            return item.EventId;
        }).ToArray();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (!unique.Add(id)) { throw new ArgumentException("An append requires distinct event identifiers.", nameof(events)); }
        }
        _ = checked(expectedVersion + snapshot.Length);
        return new CapturedAppend(snapshot, ids, scope, kind);
    }

    private async Task<CommittedAppendOutcome?> ReadCommittedAppendOutcomeAsync(NpgsqlConnection connection,
        string aggregateId, string aggregateType, CapturedAppend captured, long expectedVersion, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.ResolveAsync(new GetCommittedAppendOutcomeRequest(captured.EventIds,
                captured.Scope, cancellationToken, _schema, _table, aggregateId, aggregateType, expectedVersion, captured.Kind)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is NpgsqlException or OperationFailedException)
        {
            return null;
        }
    }

    private async Task<bool> HasOwnedIdentityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CapturedAppend captured, CancellationToken token)
    {
        var table = PgTableName.Format(_schema, _table);
#pragma warning disable CA2100 // Validated identifier; all values explicitly bound.
        await using var command = new NpgsqlCommand($"SELECT EXISTS(SELECT 1 FROM {table} WHERE tenant_id = @tenant AND event_id = ANY(@ids))", connection, transaction);
#pragma warning restore CA2100
        _ = command.Parameters.AddWithValue("tenant", KeyedTenantPartition.FromScope(captured.Scope).TenantId);
        _ = command.Parameters.AddWithValue("ids", captured.EventIds);
        return (bool)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
    }

	private readonly string _schema;
	private readonly string _table;

	/// <summary>
	/// The position counter table that orders this store's global stream. Named after the events table so
	/// that two event stores sharing a schema each get their own counter rather than silently sharing one
	/// sequence, which would interleave two unrelated streams into one position space.
	/// </summary>
	private readonly string _positionTable;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);


	/// <summary>
	/// Clock used to evaluate age-based archive policy. Injectable so a conformance test can drive
	/// <see cref="ArchivePolicy.MaxAge"/> deterministically instead of racing wall-clock time; internal
	/// because the production path always uses the system clock.
	/// </summary>
	internal TimeProvider TimeProvider
	{
		get => _capabilities.ArchiveTimeProvider;
		init => _capabilities.ArchiveTimeProvider = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresEventStore"/> class.
	/// </summary>
	/// <param name="connectionString">The Postgres connection string.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">The ambient tenant context. Required: this store resolves the tenant partition it reads and writes from here.</param>
	/// <remarks>
	/// This is the simple constructor for most users.
	/// Use <see cref="PostgresEventStore(NpgsqlDataSource, ILogger{PostgresEventStore}, ITenantContext, string, string)"/>
	/// for advanced scenarios like multi-database setups or custom connection pooling.
	/// </remarks>
	public PostgresEventStore(string connectionString, ILogger<PostgresEventStore> logger, ITenantContext tenantContext)
		: this(CreateDataSource(connectionString), logger, tenantContext, schema: "public", table: "events")
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresEventStore"/> class with an NpgsqlDataSource.
	/// </summary>
	/// <param name="dataSource">
	/// An <see cref="NpgsqlDataSource"/> that manages connection pooling.
	/// Using NpgsqlDataSource is the recommended pattern per Npgsql documentation.
	/// </param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="schema">The schema name for the event store table. Default: "public".</param>
	/// <param name="table">The event store table name. Default: "events".</param>
	/// <remarks>
	/// <para>
	/// This is the advanced constructor for scenarios that need custom connection management:
	/// </para>
	/// <list type="bullet">
	/// <item><description>Multi-database setups with marker interfaces (e.g., IDomainDb, IEventStoreDb)</description></item>
	/// <item><description>Custom connection pooling</description></item>
	/// <item><description>Integration with <see cref="IDb"/> abstraction</description></item>
	/// </list>
	/// </remarks>
	public PostgresEventStore(
		NpgsqlDataSource dataSource,
		ILogger<PostgresEventStore> logger,
		ITenantContext tenantContext,
		string schema = "public",
		string table = "events")
		: this(dataSource, logger, tenantContext, schema, table,
			new PostgresEventStoreCapabilities(dataSource, schema, table, tenantContext))
	{
	}

	internal PostgresEventStore(
		NpgsqlDataSource dataSource,
		ILogger<PostgresEventStore> logger,
		ITenantContext tenantContext,
		string schema,
		string table,
		PostgresEventStoreCapabilities capabilities)
	{
		_dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
		_capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_schema = schema;
		_table = table;
		_positionTable = table + "_position";
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
	}

	/// <summary>Resolves an optional capability using this store's connection source and tenant boundary.</summary>
	/// <param name="serviceType">The requested capability type.</param>
	/// <returns>The supported capability, or null when unavailable.</returns>
	/// <remarks>
	/// Authoritative rechecks own a separate connection from this store's data source, suppress ambient
	/// transactions and reject replica observations. The configured source must route to the same logical
	/// event store and must not serve cached query results. Authorization is checked on every invocation.
	/// Resolve through the final decorated store so decorators can mediate or deny this capability.
	/// </remarks>
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		return _capabilities.GetService(serviceType) ?? (serviceType.IsInstanceOfType(this) ? this : null);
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
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType, fromVersion);

		try
		{
			await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

			var loadedEvents = await connection.ResolveAsync(
					new LoadEventsRequest(aggregateId, aggregateType, fromVersion, CurrentTenantScope, cancellationToken, _schema, _table))
				.ConfigureAwait(false);

			_ = (activity?.SetTag(EventSourcingTags.EventCount, loadedEvents.Count));
			activity.SetOperationResult(EventSourcingTagValues.Success);
			return loadedEvents;
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			activity.RecordException(ex);
			throw;
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Postgres,
				"load",
				result,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
	public ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken) =>
		AppendCommitBoundary.ExecuteAsync(state => AppendCoreAsync(
			aggregateId, aggregateType, events, expectedVersion, state, cancellationToken));

	private async ValueTask<AppendResult> AppendCoreAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		AppendCommitBoundary state,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		var captured = CaptureAppend(events, CurrentTenantScope, 0, expectedVersion);
        IReadOnlyCollection<EventData> eventList = captured.Events;

		if (eventList.Count == 0)
		{
			RecordAppendTelemetry(result, stopwatch.Elapsed);
			return AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null);
		}

		using var activity = EventSourcingActivitySource.StartAppendActivity(
			aggregateId, aggregateType, eventList.Count, expectedVersion);

		try
		{
			var appendResult = await ExecuteAppendTransactionAsync(
					aggregateId, aggregateType, eventList, expectedVersion, activity, state, captured, cancellationToken)
				.ConfigureAwait(false);

			if (appendResult.IsConcurrencyConflict)
			{
				result = WriteStoreTelemetry.Results.Conflict;
			}

			return appendResult;
		}
		// NARROW BY DESIGN, and an ALLOW-LIST rather than an exclusion list. These are the two shapes a
		// store fault reaches this method in: the driver's own exception, and the data-request seam's
		// wrapper around it -- a closed set, because those are the only two layers between here and the
		// database. An exclusion list would instead enumerate what must escape, which is wrong by default
		// the first time something new appears and silently converts the newcomer into an ordinary append
		// failure. That is how a cancelled append came to be reported as a store fault and retried inside
		// a cancelled scope. Everything else -- cancellation, an event type the configured resolver does
		// not declare, a programming error -- propagates. A returned failure establishes rejection;
		// whether another attempt is useful is a separate policy. After commit dispatch, the outer
		// boundary handles uncertainty and this pre-dispatch classification must not run.
		catch (Exception ex) when (!state.Dispatched && (ex is NpgsqlException or OperationFailedException))
		{
			// Nothing was written: the append's transaction and connection are scoped to the method that
			// raised, so both are disposed -- and an uncommitted transaction rolled back -- while the
			// exception unwinds, before this body runs. The only question left is whether this append lost
			// its version precondition to another writer, which is a concurrency conflict, or failed for its
			// own reasons, which is not.
			var currentVersion = await ReadCurrentVersionAfterFailedAppendAsync(
				aggregateId, aggregateType, captured.Scope, cancellationToken).ConfigureAwait(false);

			if (IsLostRace(ex, currentVersion, expectedVersion))
			{
				result = WriteStoreTelemetry.Results.Conflict;
				activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);

				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			result = WriteStoreTelemetry.Results.Failure;
			LogAppendFailure(ex, aggregateId, aggregateType, eventList);
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			return AppendResult.CreateFailure(DescribeAppendFailure(ex));
		}
		finally
		{
			RecordAppendTelemetry(state.Dispatched && state.Acknowledged is null ? "unknown" : result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// The store owns ONE connection and ONE transaction for the whole unit of work, so a
	/// callback must use that transaction for all staging writes and must not commit, roll back,
	/// dispose or retain it for background use. Independent writes cannot be made atomic by this API.
	/// </para>
	/// <para>
	/// <b>Staging runs BEFORE the events are appended.</b> The global position is allocated from a
	/// counter row whose lock is held until COMMIT, and staging costs one round trip per integration
	/// event; performing it after the allocation would place all of those round trips inside the window
	/// in which every other appender is blocked. The ordering is a throughput property, not a
	/// correctness one â€” atomicity is identical either way â€” and it is only available because the
	/// callback receives the transaction and nothing else.
	/// </para>
	/// </remarks>
	public ValueTask<AppendResult> AppendWithOutboxStagingAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
		CancellationToken cancellationToken) =>
		AppendCommitBoundary.ExecuteAsync(state => AppendWithOutboxStagingCoreAsync(
			aggregateId, aggregateType, events, expectedVersion, stageOutbox, state, cancellationToken));

	private async ValueTask<AppendResult> AppendWithOutboxStagingCoreAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
		AppendCommitBoundary state,
		CancellationToken cancellationToken, int appendKind = 1, TenantScope? capturedScope = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		ArgumentNullException.ThrowIfNull(stageOutbox);

		var captured = CaptureAppend(events, capturedScope ?? CurrentTenantScope, appendKind, expectedVersion);
        IReadOnlyCollection<EventData> eventList = captured.Events;
		if (eventList.Count == 0)
		{
			return AppendResult.CreateSuccess(expectedVersion, null, null);
		}

		try
		{
			await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			await using var transaction = await connection.BeginTransactionAsync(
					IsolationLevel.ReadCommitted, cancellationToken)
				.ConfigureAwait(false);

			try
			{
				var currentVersion = await connection.ResolveAsync(
						new GetCurrentVersionRequest(aggregateId, aggregateType, transaction, captured.Scope, cancellationToken, _schema, _table))
					.ConfigureAwait(false);

				if (currentVersion != expectedVersion)
				{
					// Roll back immediately. Nothing must be staged when the append is rejected, so the
					// callback is not invoked at all on this path.
					await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

					// ASK WHETHER OUR OWN EVENTS LANDED, BEFORE CLASSIFYING ANYTHING. A retry of an append whose
					// acknowledgement was lost arrives HERE: its own committed write is what moved the version, so any
					// read-back further down cannot help -- nothing throws on this path.
					var committedOnRetry = await ReadCommittedAppendOutcomeAsync(connection, aggregateId, aggregateType, captured, expectedVersion, cancellationToken)
						.ConfigureAwait(false);

					if (committedOnRetry is { CommittedCount: > 0 } retryLanded && retryLanded.LastVersion is { } retryVersion)
					{
						// RECOGNISED, not written by this call. Reporting plain success here would be true
						// about the append and silently false about the call: these rows are durable, but
						// they are a prior attempt's, and anything may have happened to them since â€” an
						// erasure included.
						return AppendResult.CreateAlreadyCommitted(
							retryVersion, retryLanded.FirstPosition, retryLanded.LastPosition);
					}

					return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
				}

                if (await HasOwnedIdentityAsync(connection, transaction, captured, cancellationToken).ConfigureAwait(false))
                {
                    return AppendResult.CreateFailure("An event identifier already belongs to a committed append in this tenant.");
                }
                await stageOutbox(transaction, cancellationToken).ConfigureAwait(false);

				var appended = await InsertEventsAsync(
						connection, transaction, aggregateId, aggregateType, eventList, currentVersion, captured, cancellationToken)
					.ConfigureAwait(false);

				state.MarkDispatched();
				await CommitTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
				state.MarkAcknowledged(appended);

				_logger.LogDebug(
					"Appended {Count} events and staged outbox for {AggregateType}/{AggregateId} at version {Version}",
					eventList.Count, aggregateType, aggregateId, appended.NextExpectedVersion);

				return appended;
			}
			catch
			{
				await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
				throw;
			}
		}
		catch (Exception ex) when (!state.Dispatched && (ex is NpgsqlException or OperationFailedException))
		{
			var currentVersion = await ReadCurrentVersionAfterFailedAppendAsync(
				aggregateId, aggregateType, captured.Scope, cancellationToken).ConfigureAwait(false);

			if (IsLostRace(ex, currentVersion, expectedVersion))
			{
				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			LogAppendFailure(ex, aggregateId, aggregateType, eventList);
			return AppendResult.CreateFailure(DescribeAppendFailure(ex));
		}
	}

	/// <summary>Rolls back without letting a rollback failure mask the original fault.</summary>
	private static async Task RollbackQuietlyAsync(Npgsql.NpgsqlTransaction transaction)
	{
		try
		{
			await transaction.RollbackAsync().ConfigureAwait(false);
		}
		catch
		{
			// The original fault is the one the caller needs; a rollback failure on an already-completed
			// or broken transaction must not replace it.
		}
	}

	private async ValueTask<AppendResult> ExecuteAppendTransactionAsync(
		string aggregateId,
		string aggregateType,
		IReadOnlyCollection<EventData> eventList,
		long expectedVersion,
		System.Diagnostics.Activity? activity,
		AppendCommitBoundary state,
		CapturedAppend captured, CancellationToken cancellationToken)
	{
		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		// Use ReadCommitted: the UNIQUE constraint (aggregate_id, aggregate_type, version, tenant_id)
		// provides the real concurrency protection. Serializable causes false-positive
		// serialization failures under concurrent load to different aggregates.
		await using var transaction = await connection.BeginTransactionAsync(
				IsolationLevel.ReadCommitted, cancellationToken)
			.ConfigureAwait(false);

		// Check current version using IDataRequest
		var currentVersion = await connection.ResolveAsync(
				new GetCurrentVersionRequest(aggregateId, aggregateType, transaction, captured.Scope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);

		if (currentVersion != expectedVersion)
		{
			// ASK WHETHER OUR OWN EVENTS LANDED, BEFORE CLASSIFYING ANYTHING. A retry of an append whose
			// acknowledgement was lost arrives HERE: its own committed write is what moved the version, so any
			// read-back further down cannot help -- nothing throws on this path.
			var committedOnRetry = await ReadCommittedAppendOutcomeAsync(connection, aggregateId, aggregateType, captured, expectedVersion, cancellationToken)
				.ConfigureAwait(false);

			if (committedOnRetry is { CommittedCount: > 0 } retryLanded && retryLanded.LastVersion is { } retryVersion)
			{
				activity.SetOperationResult(EventSourcingTagValues.Success);

				// RECOGNISED, not written by this call â€” see the staging overload's pre-check branch.
				return AppendResult.CreateAlreadyCommitted(
					retryVersion, retryLanded.FirstPosition, retryLanded.LastPosition);
			}

			activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
			return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
		}

        if (await HasOwnedIdentityAsync(connection, transaction, captured, cancellationToken).ConfigureAwait(false))
        {
            return AppendResult.CreateFailure("An event identifier already belongs to a committed append in this tenant.");
        }

		var appended = await InsertEventsAsync(
				connection, transaction, aggregateId, aggregateType, eventList, currentVersion, captured, cancellationToken)
			.ConfigureAwait(false);

		state.MarkDispatched();
		await CommitTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
		state.MarkAcknowledged(appended);

		_logger.LogDebug("Appended {Count} events to {AggregateType}/{AggregateId} at version {Version}",
			eventList.Count, aggregateType, aggregateId, appended.NextExpectedVersion);

		_ = (activity?.SetTag(EventSourcingTags.Version, appended.NextExpectedVersion));
		activity.SetOperationResult(EventSourcingTagValues.Success);
		return appended;
	}

	/// <summary>Flattens an exception chain into one diagnostic message.</summary>
	/// <param name="ex">The exception to describe.</param>
	/// <returns>The joined message chain.</returns>
	/// <remarks>
	/// A member rather than its own type on purpose. It used to sit on AppendCommitBoundary, which has
	/// moved to the shared abstractions and is public surface there -- carrying an exception-message
	/// formatter on it would export a utility nobody asked for. Giving it a type of its own here instead
	/// took this class one past the CA1506 coupling limit, measured: zero occurrences at HEAD, one after.
	/// A private helper on the only class that uses it costs no coupling and needs no suppression.
	/// </remarks>
	internal static string DescribeAppendFailure(Exception ex)
	{
		ArgumentNullException.ThrowIfNull(ex);

		// Plain concatenation rather than a StringBuilder, and the reason is measurable rather than
		// stylistic: referencing StringBuilder from this class takes it past the CA1506 coupling limit.
		// The original code carried a "performance optimization" note for the builder while its own next
		// sentence said chains are one to three levels deep, which is where concatenation wins anyway.
		var message = ex.Message;
		for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
		{
			message += " -> " + inner.Message;
		}

		return message;
	}

	// Internal fault-injection boundary: tests can lose the acknowledgement around a real commit.
	internal Func<NpgsqlTransaction, CancellationToken, Task> CommitTransactionAsync { get; init; } =
		static (transaction, token) => transaction.CommitAsync(token);


    // Only the canonical stream constraint proves a lost version precondition if the reread fails.
    // Identity and position uniqueness failures are definite rejection, not proof of a stream race.
    private bool IsStreamUniqueViolation(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException error && error.SqlState == PostgresErrorCodes.UniqueViolation
                && error.ConstraintName == "uq_events_aggregate_version_tenant"
                && error.SchemaName == _schema && error.TableName == _table)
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
	/// <param name="currentVersion"> The stream's version re-read after rollback, or <see langword="null"/> if it could not be read. </param>
	/// <param name="expectedVersion"> The version the append required the stream to be at. </param>
	/// <returns> <see langword="true"/> when the append is a concurrency conflict; otherwise <see langword="false"/>. </returns>
    /// <remarks>
    /// A successful fresh read proves whether the stream version precondition changed. If that read
    /// fails, only the named canonical stream constraint on this table proves a conflict. Other unique
    /// constraints (including tenant event identity and global position) cannot establish that fact.
    /// </remarks>
	private bool IsLostRace(Exception ex, long? currentVersion, long expectedVersion) =>
		currentVersion is { } version
			? version != expectedVersion
			: IsStreamUniqueViolation(ex);

	/// <inheritdoc />
	/// <remarks>
	/// Reuses the same indexed <c>MAX(version)</c> read the append path uses to resolve a concurrency
	/// conflict, which already returns <c>-1</c> for a stream with no events -- the value this capability
	/// is specified to return.
	/// </remarks>
	public async ValueTask<long> GetMaxVersionAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);

		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ResolveAsync(
				new GetCurrentVersionRequest(
					aggregateId, aggregateType, transaction: null, CurrentTenantScope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Re-reads the stream's committed version on a fresh connection after an append failed.
	/// </summary>
	/// <param name="aggregateId"> The aggregate whose append failed. </param>
    /// <param name="scope">The tenant scope captured before the append.</param>
	/// <param name="aggregateType"> The aggregate type whose append failed. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> The current persisted version, or <see langword="null"/> if it cannot be read. </returns>
	/// <remarks>
	/// <para>
	/// A fresh connection is required: the appending connection is scoped to the method that raised and
	/// has already been disposed, and reading through it before that point would have returned this
	/// writer's own uncommitted state. Runs only on the failure path, so it costs a round trip precisely
	/// when the caller has to reload anyway. Reporting the winner's version rather than echoing the
	/// expected one back is what makes the conflict actionable.
	/// </para>
	/// <para>
	/// Returns <see langword="null"/> rather than a substitute when the read fails, because the caller
	/// uses this value to decide whether the stream moved. Supplying the expected version there would
	/// read as "the stream did not move" and the classifier would conclude "no conflict" from a
	/// measurement that never happened; supplying an estimate would read as "the stream moved" and
	/// conclude the opposite from the same non-measurement.
	/// </para>
	/// <para>
	/// The seam's wrapper is caught alongside the driver exception because this read goes through the
	/// data-request seam, which wraps whatever the driver raised. Catching the driver type alone would
	/// leave the wrapper to escape the failure path entirely and replace an append's own diagnosis with
	/// the re-read's.
	/// </para>
	/// </remarks>
	private async Task<long?> ReadCurrentVersionAfterFailedAppendAsync(
		string aggregateId,
		string aggregateType,
        TenantScope scope,
		CancellationToken cancellationToken)
	{
		try
		{
			await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			return await connection.ResolveAsync(
					new GetCurrentVersionRequest(
						aggregateId, aggregateType, transaction: null, scope, cancellationToken, _schema, _table))
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is NpgsqlException or OperationFailedException)
		{
			_logger.LogDebug(ex,
				"Could not re-read current version after a failed append for {AggregateType}/{AggregateId}",
				aggregateType, aggregateId);
			return null;
		}
	}

	private async ValueTask<AppendResult> InsertEventsAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction transaction,
		string aggregateId,
		string aggregateType,
		IReadOnlyCollection<EventData> eventList,
		long currentVersion,
        CapturedAppend captured,
		CancellationToken cancellationToken)
	{
		var version = currentVersion;
        var eventIndex = 0;

		// Build all event rows up front (assigning sequential versions), then insert them with one
		// multi-row INSERT ... RETURNING per chunk inside the caller's transaction â€” replacing the former
		// per-event round-trip loop. The whole append remains atomic (single transaction), now with far
		// fewer round-trips.
		var rows = new List<EventInsertRow>(eventList.Count);
		foreach (var @event in eventList)
		{
			version++;
			rows.Add(new EventInsertRow(
				captured.EventIds[eventIndex++],
				aggregateId,
				aggregateType,
				@event.EventType,
				EventDataBytes.Of(@event.Data),
				EventDataBytes.Of(@event.Metadata),
				version,
				@event.OccurredAt));
		}

		// Reserve this append's block of global positions. Deliberately the LAST thing done before the
		// rows are written: this takes the counter row's lock, which blocks every other appender until this
		// transaction commits. Everything above (serialization, metadata) runs outside that window on
		// purpose -- correctness does not depend on the window being short, but the store's sustained
		// append throughput is exactly one append per commit through it.
		// ...and the allocation travels WITH the first insert, in one statement, rather than as a round
		// trip of its own. The counter's lock is held from that UPDATE until COMMIT, so a round trip
		// issued between them is paid by every blocked appender rather than only by this one.
		var firstChunkSize = Math.Min(InsertEventsBatchRequest.MaxEventsPerStatement, rows.Count);
		var firstPosition = await connection.ResolveAsync(
				new AllocateAndInsertEventsRequest(
					rows.GetRange(0, firstChunkSize),
					rows.Count,
					transaction,
					captured.Scope,
					cancellationToken,
					_schema,
					_table,
					_positionTable, captured.Kind))
			.ConfigureAwait(false);

		// Any REMAINING chunks â€” only for an append larger than one statement â€” are written with positions
		// derived from the block already reserved above, so the counter row is taken exactly once per
		// append no matter how many statements the append needs.
		//
		// The block is contiguous and ordered by version, so position i belongs to the i-th event. There is
		// nothing to match up afterwards: the previous implementation had to correlate RETURNING rows back
		// to events by version because a sequence chose the numbers and RETURNING row order is not
		// guaranteed. Choosing them here removes that whole correspondence problem.
		for (var offset = firstChunkSize; offset < rows.Count; offset += InsertEventsBatchRequest.MaxEventsPerStatement)
		{
			var count = Math.Min(InsertEventsBatchRequest.MaxEventsPerStatement, rows.Count - offset);
			var chunk = rows.GetRange(offset, count);

			for (var i = 0; i < chunk.Count; i++)
			{
				chunk[i] = chunk[i] with { Position = firstPosition + offset + i };
			}

			_ = await connection.ResolveAsync(
					new InsertEventsBatchRequest(chunk, transaction, captured.Scope, cancellationToken, _schema, _table, firstPosition, rows.Count, captured.Kind))
				.ConfigureAwait(false);
		}

		// The block reserved above is contiguous and ordered by version -- see AllocateAndInsertEventsRequest,
		// which reserves it in one statement under the counter row's lock and documents that it must never
		// become a sequence. So the last event sits at firstPosition + rows.Count - 1, and this is reported
		// from HERE, where the range is assigned, rather than derived by a caller who would have to assume
		// the contiguity this function guarantees.
		return AppendResult.CreateSuccess(version, firstPosition, firstPosition + rows.Count - 1);
	}

	private static void RecordAppendTelemetry(string result, TimeSpan elapsed)
	{
		WriteStoreTelemetry.RecordOperation(
			WriteStoreTelemetry.Stores.EventStore,
			WriteStoreTelemetry.Providers.Postgres,
			"append",
			result,
			elapsed);
	}

	private void LogAppendFailure(
		Exception ex,
		string aggregateId,
		string aggregateType,
		IReadOnlyCollection<EventData> eventList)
	{
		var messageId = eventList.Count == 0 ? null : eventList.First().EventId;

		using var scope = WriteStoreTelemetry.BeginLogScope(
			_logger,
			WriteStoreTelemetry.Stores.EventStore,
			WriteStoreTelemetry.Providers.Postgres,
			"append",
			messageId,
			correlationId: null);
		_logger.LogError(ex, "Failed to append events to {AggregateType}/{AggregateId}", aggregateType, aggregateId);
	}

	private static NpgsqlDataSource CreateDataSource(string connectionString)
	{
		ArgumentNullException.ThrowIfNull(connectionString);
		return NpgsqlDataSource.Create(connectionString);
	}


	/// <inheritdoc/>
	public async Task<int> EraseEventsAsync(
		string aggregateId,
		string aggregateType,
		Guid erasureRequestId,
		CancellationToken cancellationToken)
	{
		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new Requests.EraseEventsRequest(aggregateId, aggregateType, erasureRequestId, CurrentTenantScope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task<bool> IsErasedAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new Requests.IsErasedRequest(aggregateId, aggregateType, CurrentTenantScope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}


	/// <inheritdoc />
	/// <remarks>
	/// Discovery is intentionally cross-tenant: the archive service makes one pass over every tenant, so a
	/// tenant-scoped enumeration would stall archival for all but one. The tenant is projected onto each
	/// candidate instead, and the destructive leg below consumes it explicitly.
	/// </remarks>
	public async Task<IReadOnlyList<ArchiveCandidate>> GetArchiveCandidatesAsync(
		ArchivePolicy policy,
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(policy);

		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new Requests.GetArchiveCandidatesRequest(
				policy, batchSize, TimeProvider.GetUtcNow(), cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// The tenant term is taken from the caller, never from ambient context. This runs under the archive
	/// service's all-tenant pass, where no ambient tenant exists; resolving one here would delete under an
	/// arbitrary term while the cold write was confirmed under another.
	/// </remarks>
	public async Task<int> TombstoneArchivedEventsUpToVersionAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		long toVersion,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);

		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new Requests.TombstoneArchivedEventsRequest(
				tenant, aggregateId, aggregateType, toVersion, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}
}
