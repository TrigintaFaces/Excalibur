// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.Data;
using Excalibur.Data.Observability;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Observability;
using Excalibur.EventSourcing.Oracle.Requests;
using Excalibur.EventSourcing.Sharding;

using Microsoft.Extensions.Logging;

using global::Oracle.ManagedDataAccess.Client;

namespace Excalibur.EventSourcing.Oracle;

/// <summary>
/// Oracle Database implementation of <see cref="IEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Provides atomic event appends with optimistic concurrency control. Because Oracle has no rowversion,
/// concurrency is enforced by reading the current stream version and comparing it inside a
/// <see cref="IsolationLevel.ReadCommitted"/> transaction before the append; a mismatch yields
/// <see cref="AppendResult.CreateConcurrencyConflict(long, long?)"/> directly. The pre-check narrows the race
/// window but is not itself atomic under ReadCommitted, so the shipped <c>UNIQUE(AGGREGATEID,
/// AGGREGATETYPE, VERSION, TENANTID)</c> constraint (per aggregate stream) is the actual backstop: a loser
/// that slips past the pre-check hits ORA-00001 on INSERT; a fresh stream-version read lets
/// <see cref="IsLostRace"/> classify the result as the same <see cref="AppendResult.CreateConcurrencyConflict(long, long?)"/>.
/// Converges Oracle onto the same ReadCommitted + UNIQUE-constraint pattern Postgres and SQL Server already
/// use, retiring the SERIALIZABLE isolation and its ORA-08177 bounded-retry loop this store carried
/// previously — atomicity of a multi-row append comes from the transaction boundary, not the isolation
/// level, so neither depended on SERIALIZABLE in the first place.
/// </para>
/// <para>
/// Events arrive already serialized as <see cref="EventData"/>, and their payload and metadata bytes are
/// stored exactly as given.
/// </para>
/// </remarks>
public sealed partial class OracleEventStore : IEventStore, IEventStoreErasure, ITransactionalEventStore, ITransactionalProjectionEventStore
{
	private readonly Func<OracleConnection> _connectionFactory;
	private readonly ILogger<OracleEventStore> _logger;
	private readonly string _schema;
	private readonly string _table;

    private sealed record CapturedAppend(IReadOnlyList<EventData> Events, string[] EventIds, TenantScope Scope, short Kind);

    private CapturedAppend CaptureAppend(string aggregateId, string aggregateType, IEnumerable<EventData> events,
        long expectedVersion, short kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentNullException.ThrowIfNull(events);
        var scope = CurrentTenantScope;
        var captured = events.ToArray();
        var ids = new string[captured.Length];
        var uniqueIds = captured.Length > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < captured.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(captured[i]);
            ids[i] = captured[i].EventId;
            ArgumentException.ThrowIfNullOrWhiteSpace(ids[i]);
            if (uniqueIds is not null && !uniqueIds.Add(ids[i]))
            {
                throw new ArgumentException("An append batch must contain distinct event identifiers.", nameof(events));
            }
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -1);
        _ = checked(expectedVersion + captured.Length);
        return new(captured, ids, scope, kind);
    }

    private async Task<CommittedAppendOutcome?> ReadCommittedAppendOutcomeAsync(
        OracleConnection connection, string aggregateId, string aggregateType, CapturedAppend append,
        long expectedVersion, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.ResolveAsync(new GetCommittedAppendOutcomeRequest(aggregateId, aggregateType,
                append.EventIds, expectedVersion, append.Kind, append.Scope, cancellationToken, _schema, _table)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OracleException or OperationFailedException)
        {
            return null;
        }
    }

	/// <summary>
	/// The position counter table that orders this store's global stream. Named after the events table so
	/// that two event stores sharing a schema each get their own counter rather than silently sharing one
	/// position space, which would interleave two unrelated streams.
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
	/// Initializes a new instance of the <see cref="OracleEventStore"/> class.
	/// </summary>
	/// <param name="connectionString">The Oracle connection string.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">The ambient tenant context. Required: this store resolves the tenant partition it reads and writes from here.</param>
	public OracleEventStore(string connectionString, ILogger<OracleEventStore> logger, ITenantContext tenantContext)
		: this(CreateConnectionFactory(connectionString), logger, schema: "EXCALIBUR", table: "EVENTSTOREEVENTS", tenantContext: tenantContext)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OracleEventStore"/> class with a connection factory.
	/// </summary>
	/// <param name="connectionFactory">A factory that creates <see cref="OracleConnection"/> instances.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="schema">The schema name for the event store table. Default: "EXCALIBUR".</param>
	/// <param name="table">The event store table name. Default: "EVENTSTOREEVENTS".</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public OracleEventStore(
		Func<OracleConnection> connectionFactory,
		ILogger<OracleEventStore> logger,
		ITenantContext tenantContext,
		string schema = "EXCALIBUR",
		string table = "EVENTSTOREEVENTS")
	{
		_connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_schema = schema;
		_table = table;
		_positionTable = table + "POSITION";
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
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
			await using var connection = _connectionFactory();
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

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
				WriteStoreTelemetry.Providers.Oracle,
				"load",
				result,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		var append = CaptureAppend(aggregateId, aggregateType, events, expectedVersion, 0);
        var eventList = append.Events;

		if (eventList.Count == 0)
		{
			RecordAppendTelemetry(result, stopwatch.Elapsed);
			return AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null);
		}

		// The boundary must ENCLOSE the handler below, not sit inside it: its Unknown arm only fires for
		// a fault that ESCAPES, and what lets a post-dispatch fault escape is the !state.Dispatched filter.
		return await AppendCommitBoundary.ExecuteAsync(
				state => AppendCoreAsync(state, aggregateId, aggregateType, append, expectedVersion, cancellationToken))
			.ConfigureAwait(false);
	}

	/// <summary>Appends inside a commit boundary, which owns the post-dispatch outcome.</summary>
	private async ValueTask<AppendResult> AppendCoreAsync(
		AppendCommitBoundary state,
		string aggregateId,
		string aggregateType,
		CapturedAppend append,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
        var eventList = append.Events;
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		using var activity = EventSourcingActivitySource.StartAppendActivity(
			aggregateId, aggregateType, eventList.Count, expectedVersion);

		try
		{
			var appendResult = await ExecuteAppendTransactionAsync(
					state, aggregateId, aggregateType, append, expectedVersion, activity, cancellationToken)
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
		// not declare, a programming error -- propagates, because a returned failure means "this could
		// succeed if you try again" and none of those can.
		// !state.Dispatched IS THE EVIDENCE, and it replaces an argument below that does not hold. The
		// dispose-and-rollback it describes is real; the CONCLUSION assumed the transaction was still
		// UNCOMMITTED. If the commit reached the server and its acknowledgement was lost, the rollback
		// does nothing because there is nothing left to roll back, and the events are durable. Scoping
		// proves the cleanup ran, never that the commit did not. Reached with no commit dispatched, the
		// claim holds and the conflict-or-failure question below is the only one left; reached after a
		// commit was sent, this handler is skipped and the boundary answers Unknown.
		catch (Exception ex) when (!state.Dispatched && (ex is OracleException or OperationFailedException))
		{
			// SUPERSEDED in its conclusion, kept for its mechanism: the append's transaction and connection are scoped to the method that
			// raised, so both are disposed -- and an uncommitted transaction rolled back -- while the
			// exception unwinds, before this body runs. The only question left is whether this append lost
			// its version precondition to another writer, which is a concurrency conflict, or failed for its
			// own reasons, which is not.
			var currentVersion = await ReadCurrentVersionAfterFailedAppendAsync(
				aggregateId, aggregateType, append.Scope, cancellationToken).ConfigureAwait(false);

			if (IsLostRace(currentVersion, expectedVersion))
			{
				result = WriteStoreTelemetry.Results.Conflict;
				activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);

				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			result = WriteStoreTelemetry.Results.Failure;
			LogAppendFailure(ex, aggregateId, aggregateType);
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			return AppendResult.CreateFailure(GetFullExceptionMessage(ex));
		}
		finally
		{
			RecordAppendTelemetry(result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<AppendResult> AppendWithOutboxStagingAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
		CancellationToken cancellationToken)
	{
        ArgumentNullException.ThrowIfNull(stageOutbox);
        var append = CaptureAppend(aggregateId, aggregateType, events, expectedVersion, 1);
        return await AppendWithCapturedOutboxAsync(aggregateId, aggregateType, append, expectedVersion, stageOutbox, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AppendResult> AppendWithCapturedOutboxAsync(string aggregateId, string aggregateType,
        CapturedAppend append, long expectedVersion, Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
        CancellationToken cancellationToken)
    {
        var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		var eventList = append.Events;

		if (eventList.Count == 0)
		{
			RecordAppendTelemetry(result, stopwatch.Elapsed);
			return AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null);
		}

		using var activity = EventSourcingActivitySource.StartAppendActivity(
			aggregateId, aggregateType, eventList.Count, expectedVersion);

		try
		{
			var appendResult = await AppendCommitBoundary.ExecuteAsync(state => ExecuteAppendWithOutboxTransactionAsync(
					aggregateId, aggregateType, append, expectedVersion, stageOutbox, activity, state, cancellationToken))
				.ConfigureAwait(false);

			if (appendResult.IsConcurrencyConflict)
			{
				result = WriteStoreTelemetry.Results.Conflict;
			}

			return appendResult;
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			LogAppendFailure(ex, aggregateId, aggregateType);
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			throw;
		}
		finally
		{
			RecordAppendTelemetry(result, stopwatch.Elapsed);
		}
	}

	private async ValueTask<AppendResult> ExecuteAppendWithOutboxTransactionAsync(
		string aggregateId,
		string aggregateType,
		CapturedAppend append,
		long expectedVersion,
		Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
		System.Diagnostics.Activity? activity,
        AppendCommitBoundary state,
		CancellationToken cancellationToken)
	{
        var eventList = append.Events;
		// The store owns ONE connection and ONE transaction for the whole unit of work; the append and the
		// outbox staging both run on this same connection/transaction, so a two-connection split is
		// structurally impossible.
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync(
				IsolationLevel.ReadCommitted, cancellationToken)
			.ConfigureAwait(false);

		try
		{
			var currentVersion = await connection.ResolveAsync(
					new GetCurrentVersionRequest(aggregateId, aggregateType, transaction, append.Scope, cancellationToken, _schema, _table))
				.ConfigureAwait(false);

			if (currentVersion != expectedVersion)
			{
				await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

				// ASK WHETHER OUR OWN EVENTS LANDED, BEFORE CLASSIFYING ANYTHING. A retry of an append whose
				// acknowledgement was lost arrives HERE: its own committed write is what moved the version.
				var committedOnRetry = await ReadCommittedAppendOutcomeAsync(connection, aggregateId, aggregateType, append, expectedVersion, cancellationToken)
					.ConfigureAwait(false);

				if (committedOnRetry is null)
                {
                    return AppendResult.CreateUnknown("The original append could not be reconciled because its witness read failed.");
                }

                if (committedOnRetry is { CommittedCount: > 0 } retryLanded && retryLanded.LastVersion is { } retryVersion)
				{
					activity.SetOperationResult(EventSourcingTagValues.Success);

					// RECOGNISED, not written by this call. Reporting plain success here would be true about
					// the append and silently false about the call: these rows are durable, but they are a
					// prior attempt's, and anything may have happened to them since — an erasure included.
					return AppendResult.CreateAlreadyCommitted(retryVersion, retryLanded.FirstPosition, retryLanded.LastPosition);
				}

				activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			// Stage outbox messages on the SAME connection + SAME transaction, BEFORE the append.
			//
			// Staging is one round trip PER integration event, and the append allocates the global
			// position from the counter row whose exclusive lock is then held until COMMIT. Staging after
			// the append put every one of those round trips inside the window in which all other appends
			// are blocked on that row. The ordering is a throughput property, not a correctness one.
			//
			// Legal only because the callback receives the transaction and nothing else -- it cannot
			// observe the position or version, which are assigned inside InsertEventsAsync below. A
			// callback that needed either would force this back inside the lock.
			//
			// Atomicity is unchanged, and nothing is staged when the append is rejected because the
			// version-conflict branch above returns before reaching this line.
			await stageOutbox(transaction, cancellationToken).ConfigureAwait(false);

			var appended = await InsertEventsAsync(
					connection, transaction, aggregateId, aggregateType, append, currentVersion, cancellationToken)
				.ConfigureAwait(false);

			state.MarkDispatched();
            await CommitTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            state.MarkAcknowledged(appended);

			_logger.LogDebug(
				"Appended {Count} events and staged outbox for {AggregateType}/{AggregateId} at version {Version}",
				eventList.Count, aggregateType, aggregateId, appended.NextExpectedVersion);

			_ = (activity?.SetTag(EventSourcingTags.Version, appended.NextExpectedVersion));
			activity.SetOperationResult(EventSourcingTagValues.Success);
			return appended;
		}
		// This handler runs inside the transaction lifetime and attempts rollback before a fresh read.
        // Unlike the plain append outer handler, transaction disposal has not happened yet.
		// Mirrors ExecuteAppendTransactionAsync's classification (surfaced through AppendAsync's
		// outer catch) and SqlServerEventStore.ExecuteAppendWithOutboxTransactionAsync. Before this, EVERY
		// exception here -- including a genuine concurrent race lost past the pre-check above -- rethrew
		// raw, so AppendWithOutboxStagingAsync could never report CreateConcurrencyConflict the way the
		// plain append does; a caller expecting the same contract on both paths got an unclassified
		// OracleException instead. A non-race failure still rethrows raw (deliberately, unchanged): the
		// transactional path surfaces the real failure to the caller rather than converting it to
		// AppendResult.CreateFailure, so the repository sees the original exception.
		catch (Exception ex) when (!state.Dispatched && ex is OracleException or OperationFailedException)
		{
			try
			{
				await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			}
			catch
			{
				// A rollback failure must not mask the original exception.
			}

			var currentVersion = await ReadCurrentVersionAfterFailedAppendAsync(
				aggregateId, aggregateType, append.Scope, cancellationToken).ConfigureAwait(false);

			if (IsLostRace(currentVersion, expectedVersion))
			{
				activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
				return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
			}

			throw;
		}
		catch
		{
			try
			{
				await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
			}
			catch
			{
				// A rollback failure must not mask the original exception.
			}

			throw;
		}
	}

	// Internal fault-injection boundary, mirroring the Postgres and SQL Server seams: a test can lose
	// the acknowledgement around a REAL commit, which is the only way to reach the post-dispatch arm.
	internal Func<OracleTransaction, CancellationToken, Task> CommitTransactionAsync { get; init; } =
		static (transaction, token) => transaction.CommitAsync(token);

	private async ValueTask<AppendResult> ExecuteAppendTransactionAsync(
		AppendCommitBoundary state,
		string aggregateId,
		string aggregateType,
		CapturedAppend append,
		long expectedVersion,
		System.Diagnostics.Activity? activity,
		CancellationToken cancellationToken)
	{
        var eventList = append.Events;
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync(
				IsolationLevel.ReadCommitted, cancellationToken)
			.ConfigureAwait(false);

		var currentVersion = await connection.ResolveAsync(
				new GetCurrentVersionRequest(aggregateId, aggregateType, transaction, append.Scope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);

		if (currentVersion != expectedVersion)
		{
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

			// ASK WHETHER OUR OWN EVENTS LANDED, BEFORE CLASSIFYING ANYTHING. A retry of an append whose
			// acknowledgement was lost arrives HERE: its own committed write is what moved the version.
			var committedOnRetry = await ReadCommittedAppendOutcomeAsync(connection, aggregateId, aggregateType, append, expectedVersion, cancellationToken)
				.ConfigureAwait(false);

			if (committedOnRetry is null)
                {
                    return AppendResult.CreateUnknown("The original append could not be reconciled because its witness read failed.");
                }

                if (committedOnRetry is { CommittedCount: > 0 } retryLanded && retryLanded.LastVersion is { } retryVersion)
			{
				activity.SetOperationResult(EventSourcingTagValues.Success);

				// RECOGNISED, not written by this call — see the staging overload's pre-check branch.
				return AppendResult.CreateAlreadyCommitted(retryVersion, retryLanded.FirstPosition, retryLanded.LastPosition);
			}

			activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
			return AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion);
		}

		var appended = await InsertEventsAsync(
				connection, transaction, aggregateId, aggregateType, append, currentVersion, cancellationToken)
			.ConfigureAwait(false);

		// Marked BEFORE the commit is sent, because from here on no fault can establish non-commit.
		state.MarkDispatched();
		await CommitTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
		state.MarkAcknowledged(appended);

		_logger.LogDebug("Appended {Count} events to {AggregateType}/{AggregateId} at version {Version}",
			eventList.Count, aggregateType, aggregateId, appended.NextExpectedVersion);

		_ = (activity?.SetTag(EventSourcingTags.Version, appended.NextExpectedVersion));
		activity.SetOperationResult(EventSourcingTagValues.Success);
		return appended;
	}


    /// <summary>Uses a measured stream version to classify a pre-commit failure.</summary>
    /// <remarks>An unavailable reread is not evidence of a version conflict. Error numbers alone do not identify the violated constraint.</remarks>
    private static bool IsLostRace(long? currentVersion, long expectedVersion) =>
        currentVersion is { } version && version != expectedVersion;

	/// <summary>
	/// Re-reads the stream's committed version on a fresh connection after an append failed.
	/// </summary>
	/// <param name="aggregateId"> The aggregate whose append failed. </param>
	/// <param name="aggregateType"> The aggregate type whose append failed. </param>
    /// <param name="scope">The captured tenant scope of the failed append.</param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> The current persisted version, or <see langword="null"/> if it cannot be read. </returns>
	/// <remarks>
	/// <para>
	/// A fresh connection is required: the appending connection is scoped to the method that raised and has
	/// already been disposed, and reading through it before that point would have returned this writer's own
	/// uncommitted state. Runs only on the failure path, so it costs a round trip precisely when the caller
	/// has to reload anyway. Reporting the winner's version rather than echoing the expected one back is
	/// what makes the conflict actionable.
	/// </para>
	/// <para>
	/// Returns <see langword="null"/> rather than a substitute when the read fails, because the caller uses
	/// this value to decide whether the stream moved. Supplying the expected version there would read as
	/// "the stream did not move" and the classifier would conclude "no conflict" from a measurement that
	/// never happened; supplying an estimate would read as "the stream moved" and conclude the opposite from
	/// the same non-measurement.
	/// </para>
	/// <para>
	/// The seam's wrapper is caught alongside the driver exception because this read goes through the
	/// data-request seam, which wraps whatever the driver raised. Catching the driver type alone would leave
	/// the wrapper to escape the failure path entirely and replace an append's own diagnosis with the
	/// re-read's.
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
			await using var connection = _connectionFactory();
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

			return await connection.ResolveAsync(
					new GetCurrentVersionRequest(
						aggregateId, aggregateType, transaction: null, scope, cancellationToken, _schema, _table))
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is OracleException or OperationFailedException)
		{
			_logger.LogDebug(ex,
				"Could not re-read current version after a failed append for {AggregateType}/{AggregateId}",
				aggregateType, aggregateId);
			return null;
		}
	}

	private async ValueTask<AppendResult> InsertEventsAsync(
		OracleConnection connection,
		OracleTransaction transaction,
		string aggregateId,
		string aggregateType,
		CapturedAppend append,
		long currentVersion,
		CancellationToken cancellationToken)
	{
        var eventList = append.Events;
		var version = currentVersion;

		var rows = new List<EventInsertRow>(eventList.Count);
		foreach (var @event in eventList)
		{
			version++;
			rows.Add(new EventInsertRow(
				append.EventIds[rows.Count],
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
		var firstPosition = await connection.ResolveAsync(
				new AllocateGlobalPositionsRequest(rows.Count, transaction, cancellationToken, _schema, _positionTable))
			.ConfigureAwait(false);

		// The block is contiguous and ordered by version, so position i belongs to the i-th event. There is
		// nothing to match up afterwards: the previous implementation had to correlate the RETURNING output
		// array back to input rows by index because an identity column chose the numbers.
		for (var i = 0; i < rows.Count; i++)
		{
			rows[i] = rows[i] with { Position = checked(firstPosition + i), BatchFirstPosition = firstPosition, BatchEventCount = rows.Count, AppendKind = append.Kind };
		}

		for (var offset = 0; offset < rows.Count; offset += InsertEventsBatchRequest.MaxEventsPerStatement)
		{
			var count = Math.Min(InsertEventsBatchRequest.MaxEventsPerStatement, rows.Count - offset);
			var chunk = rows.GetRange(offset, count);

			_ = await connection.ResolveAsync(
					new InsertEventsBatchRequest(chunk, transaction, append.Scope, cancellationToken, _schema, _table))
				.ConfigureAwait(false);
		}

		// The block reserved above is contiguous and ordered by version -- this method assigns every
		// position from it directly -- so the last event sits at firstPosition + rows.Count - 1. Reported
		// from HERE, where the range is assigned, rather than derived by a caller who would have to
		// assume the contiguity this method guarantees.
		return AppendResult.CreateSuccess(version, firstPosition, firstPosition + rows.Count - 1);
	}

	private static void RecordAppendTelemetry(string result, TimeSpan elapsed)
	{
		WriteStoreTelemetry.RecordOperation(
			WriteStoreTelemetry.Stores.EventStore,
			WriteStoreTelemetry.Providers.Oracle,
			"append",
			result,
			elapsed);
	}

	private void LogAppendFailure(Exception ex, string aggregateId, string aggregateType)
	{
		_logger.LogError(ex, "Failed to append events to {AggregateType}/{AggregateId}", aggregateType, aggregateId);
	}

	private static Func<OracleConnection> CreateConnectionFactory(string connectionString)
	{
		ArgumentNullException.ThrowIfNull(connectionString);
		return () => new OracleConnection(connectionString);
	}

	private static string GetFullExceptionMessage(Exception ex)
	{
		var current = ex;
		if (current.InnerException == null)
		{
			return current.Message;
		}

		var sb = new System.Text.StringBuilder(current.Message);
		current = current.InnerException;
		while (current != null)
		{
			_ = sb.Append(" -> ");
			_ = sb.Append(current.Message);
			current = current.InnerException;
		}

		return sb.ToString();
	}

	/// <inheritdoc/>
	public async Task<int> EraseEventsAsync(
		string aggregateId,
		string aggregateType,
		Guid erasureRequestId,
		CancellationToken cancellationToken)
	{
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new EraseEventsRequest(aggregateId, aggregateType, erasureRequestId, CurrentTenantScope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task<bool> IsErasedAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		return await connection.ResolveAsync(
			new IsErasedRequest(aggregateId, aggregateType, CurrentTenantScope, cancellationToken, _schema, _table))
			.ConfigureAwait(false);
	}
}
