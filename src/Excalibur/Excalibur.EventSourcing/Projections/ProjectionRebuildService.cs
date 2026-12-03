// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.ExceptionServices;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Default implementation of <see cref="IProjectionRebuildService"/> that replays events
/// through projection handlers to rebuild projection state.
/// </summary>
/// <remarks>
/// <para>
/// This service tracks rebuild status per projection type using a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> for thread safety.
/// It delegates event loading to the <see cref="Queries.IGlobalStreamQuery"/>
/// and projection application to registered <see cref="MultiStreamProjection{TProjection}"/> instances.
/// </para>
/// </remarks>
[SuppressMessage(
	"Design",
	"CA1506:AvoidExcessiveClassCoupling",
	Justification = "The global-stream read yields PositionedEvent, which adds the envelope type to code that already sat at the coupling threshold. The envelope is what makes an unmeasured global position inexpressible, so the added type buys a correctness guarantee rather than structure.")]
internal sealed partial class ProjectionRebuildService : IProjectionRebuildService, IDisposable
{
	private readonly IServiceProvider _serviceProvider;
	private readonly SemaphoreSlim _rebuildCapacity;
	private readonly IOptions<ProjectionRebuildOptions> _options;
	private readonly ILogger<ProjectionRebuildService> _logger;
	private readonly StoredEventResolver _eventResolver;
	private readonly ConcurrentDictionary<Type, ProjectionRebuildStatus> _statuses = new();

	// Per-projection in-progress claim set: a rebuild atomically claims its projection name here so a
	// second concurrent StartRebuild for the same projection is rejected rather than interleaving replays and
	// racing the final UpsertAsync. Released in a finally so a later rebuild (after this one finishes) proceeds.
	private readonly ConcurrentDictionary<Type, byte> _rebuildsInProgress = new();

	/// <summary>
	/// Initializes a new instance of the <see cref="ProjectionRebuildService"/> class.
	/// </summary>
	/// <param name="serviceProvider">The service provider for resolving projections and stores.</param>
	/// <param name="eventSerializer">The event serializer for deserializing stored events.</param>
	/// <param name="options">The rebuild options.</param>
	/// <param name="logger">The logger.</param>
	public ProjectionRebuildService(
		IServiceProvider serviceProvider,
		IEventSerializer eventSerializer,
		IOptions<ProjectionRebuildOptions> options,
		ILogger<ProjectionRebuildService> logger)
	{
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
		ArgumentNullException.ThrowIfNull(eventSerializer);
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		var maximum = options.Value.MaxParallelism;
		ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
		_rebuildCapacity = new SemaphoreSlim(maximum, maximum);

		// The same resolver every reader uses, so a rebuilt read model folds the shape the write model does.
		_eventResolver = StoredEventResolver.Create(eventSerializer, serviceProvider);
	}

	/// <summary>
	/// Removes this projection's subscription member and its checkpoint, so a rebuild folds from zero.
	/// </summary>
	/// <typeparam name="TProjection">The projection being rebuilt.</typeparam>
	/// <param name="services">The rebuild execution scope.</param>
	/// <param name="store">The actual rebuild store.</param>
	/// <param name="mode">The registered projection mode.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task that completes when the member has been released, or when there was none.</returns>
	private async Task ReleaseSubscriptionMemberAsync<TProjection>(IServiceProvider services,
        IProjectionStore<TProjection> store, ProjectionMode mode, CancellationToken cancellationToken) where TProjection : class
    {
        var source = mode == ProjectionMode.Inline ? services.GetService<InlineProjectionSource>() : null;
        var checkpoints = source?.Checkpoints ?? services.GetService<Subscriptions.ISubscriptionCheckpointStore>()
            ?? throw new InvalidOperationException("Projection rebuild requires a subscription checkpoint store.");
        checkpoints = ProjectionCapacitySource.Checkpoints(services, checkpoints);
        var options = services.GetService<IOptions<GlobalStreamProjectionOptions>>()?.Value
            ?? throw new InvalidOperationException("Projection rebuild requires configured subscription options.");
        var name = (mode == ProjectionMode.Inline ? "Inline:" : string.Empty) + options.ProjectionName;
        var key = Subscriptions.SubscriptionKeys.ProjectionKey(typeof(TProjection));
        var roster = await checkpoints.ReadSubscriptionAsync(name, cancellationToken).ConfigureAwait(false);
        var member = roster.Members.FirstOrDefault(m => m.ProjectionKey == key);
        if (member is null) { return; }
        var identity = (store.GetService(typeof(IProjectionDestinationIdentity)) as IProjectionDestinationIdentity)?.Identity;
        var cluster = services.GetService<ProjectionCapacity>() is { } capacity
            ? await capacity.ReadScopeAsync(store, cancellationToken).ConfigureAwait(false)
            : store.GetService(typeof(IAsyncProjectionDestinationScope)) is IAsyncProjectionDestinationScope asyncScope
            ? await asyncScope.GetScopeAsync(cancellationToken).ConfigureAwait(false)
            : (store.GetService(typeof(IProjectionDestinationScope)) as IProjectionDestinationScope)?.Scope;
        var actualScope = ProjectionTenantValidation.Scope(store, cluster);
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(actualScope)
            || member.Destination != identity || member.DestinationScope != actualScope)
        {
            throw new InvalidOperationException("The rebuild destination and tenant boundary do not match the bound projection. Its lifetime has not been retired.");
        }
        if (!await checkpoints.ReleaseSubscriptionMemberAsync(name, key, member.BindingId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Projection '{key}' changed lifetime while preparing its rebuild.");
        }
        LogRebuildReleasedMember(name, key);
    }

    /// <inheritdoc />
    // Internal type: the consumer-facing wording lives once, on the interface member. Keep these bare so a
    // correction to that wording has one site, not four.
    [RequiresUnreferencedCode("Rebuilding serializes the projection type reflectively through IProjectionStore.")]
    [RequiresDynamicCode("Rebuilding serializes the projection type reflectively through IProjectionStore.")]
    public async Task RebuildAsync<TProjection>(CancellationToken cancellationToken) where TProjection : class
    {
        ProjectionCapacity.ValidateAdmission(ProjectionCapacityKind.Rebuild);
        await using var scope = _serviceProvider.CreateAsyncScope();
        await RebuildCoreAsync<TProjection>(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
    }

    private static ValueTask<IReadOnlyList<PositionedEvent>> ReadEventsAsync(IServiceProvider services, Queries.IGlobalStreamQuery query,
        Queries.GlobalStreamPosition position, int count, CancellationToken token) =>
        ProjectionCapacitySource.ReadAsync(services, query, ct => query.ReadAllAsync(position, count, ct), token);

    internal static ValueTask<long> ReadHeadAsync(IServiceProvider services, Queries.IGlobalStreamQuery query, CancellationToken token) =>
        ProjectionCapacitySource.ReadAsync(services, query, query.GetHeadPositionAsync, token);

    internal static Queries.IGlobalStreamQuery? ResolveQuery(IServiceProvider services, ProjectionMode mode) =>
        (mode == ProjectionMode.Inline ? services.GetService<InlineProjectionSource>()?.Query : null)
        ?? services.GetService<Queries.IGlobalStreamQuery>();

	// Propagates the replay path's reflective projection serialization up to the public entry point
	// rather than suppressing it, so a trimmed or AOT consumer is told at build time.
	[RequiresUnreferencedCode("Rebuilding serializes the projection type reflectively through IProjectionStore.")]
	[RequiresDynamicCode("Rebuilding serializes the projection type reflectively through IProjectionStore.")]
	private async Task RebuildCoreAsync<TProjection>(IServiceProvider services, CancellationToken cancellationToken)
		where TProjection : class
	{
		var projectionName = typeof(TProjection).Name;

		// Reject an overlapping rebuild of the same projection: the atomic TryAdd claim ensures only
		// one rebuild per projection runs at a time, so two starts cannot interleave reindex/upsert and leave
		// the read model partially overwritten. A second concurrent start fails fast instead of racing.
		if (!_rebuildsInProgress.TryAdd(typeof(TProjection), 0))
		{
			LogRebuildAlreadyInProgress(projectionName);
			throw new InvalidOperationException(
				$"A rebuild for projection '{projectionName}' is already in progress; concurrent rebuilds of the same projection are not allowed.");
		}

		LogRebuildStarted(projectionName);

		_statuses[typeof(TProjection)] = new ProjectionRebuildStatus(
			projectionName,
			ProjectionRebuildState.Rebuilding,
			Progress: 0,
			LastRebuiltAt: null);

		var capacityAcquired = false;
		try
        {
            await _rebuildCapacity.WaitAsync(cancellationToken).ConfigureAwait(false);
            capacityAcquired = true;
            cancellationToken.ThrowIfCancellationRequested();
            EventNotificationServiceCollectionExtensions.ConfigureProjections(services);
            var registered = services.GetService<IProjectionRegistry>()?.GetRegistration(typeof(TProjection));
            var mode = registered?.Mode ?? ProjectionMode.Async;
            if (mode == ProjectionMode.TransactionalInline)
            {
                throw new NotSupportedException("TransactionalInline projections cannot be rebuilt through the global-stream processor. Their models are written only inside the coordinated event transaction.");
            }
            // Resolve the global stream query from the same source that owns this mode's checkpoint.
			// A rebuild that cannot run THROWS. Returning normally would hand the caller a completed task for a
			// read model nothing rebuilt; the catch below still records Failed for status readers.
			if (ResolveQuery(services, mode) is not { } globalQuery)
			{
				throw new InvalidOperationException(
					$"Cannot rebuild projection '{projectionName}': no IGlobalStreamQuery is registered, so there is no "
					+ "global stream to replay. Register an event store provider that supplies one.");
			}

			// The in-memory fold for the shapes the durable path does not cover: the registered mutable projection,
			// or one registered only as a MultiStreamProjection<T> service. The registry is consulted first, so a
			// projection registered through AddProjection never reaches the reflective service lookup.
			var projection = registered?.Projection as IInMemoryRebuildFold ?? IInMemoryRebuildFold.Resolve<TProjection>(services);

			if (projection is null && registered?.InlineApply is null)
			{
				if (registered?.Projection is { } other && other.GetType().IsGenericType
					&& other.GetType().GetGenericTypeDefinition() == typeof(ImmutableMultiStreamProjection<>))
				{
					throw new NotSupportedException(
						$"Projection '{projectionName}' is registered as an immutable projection with no persisted apply "
						+ "path (an Ephemeral projection), so there is nothing in a store for an in-place rebuild to repair. "
						+ "Register it with Async() or Inline() to persist and rebuild it.");
				}

				throw new InvalidOperationException(
					$"Cannot rebuild projection '{projectionName}': no projection is registered for it. Register it with "
					+ $"AddProjection<{projectionName}>() before rebuilding.");
			}

            var store = services.GetService(typeof(IProjectionStore<TProjection>)) as IProjectionStore<TProjection>
                ?? throw new InvalidOperationException($"No projection store is registered for '{projectionName}'.");
            if (!_options.Value.OfflineRebuildAcknowledged)
            {
                throw new InvalidOperationException("In-place rebuild requires OfflineRebuildAcknowledged after all writers and other rebuilds have stopped and drained. For online evolution, populate a separate projection generation and switch its reader pointer.");
            }
            // Without a leader election a second host's clear is neither excluded nor fenced, so the consumer must state
            // that only this host rebuilds. Refused here, before anything is released or cleared.
            if (services.GetService<Dispatch.LeaderElection.ILeaderElectionFactory>() is null && !_options.Value.SingleHost)
            {
                throw new InvalidOperationException(
                    $"In-place rebuild of projection '{projectionName}' requires a registered ILeaderElectionFactory, so that "
                    + "rebuilds on different hosts exclude each other and are fenced at the destination. On a host that is "
                    + $"the only one that ever rebuilds this destination, set ProjectionRebuildOptions.{nameof(ProjectionRebuildOptions.SingleHost)} instead.");
            }
            // THE DURABLE PATH whenever the registration carries the live apply delegate and the store records
            // positions: clear, then fold through the live apply path with a fenced progress checkpoint. Every
            // other shape keeps the in-memory replay, which restarts from zero.
            var positionedStore = PositionedProjectionWriter<TProjection>.Resolve(store);
            Func<CancellationToken, Task> replay = registered?.InlineApply is not null && positionedStore is not null
                ? token => ReplayDurablyAsync(services, registered, store, positionedStore, mode, globalQuery, token)
                : token => (projection ?? throw new NotSupportedException(
                    $"Projection '{projectionName}' can be rebuilt only through a store that records positions."))
                    .ReplayInMemoryAsync(this, services, store, mode, globalQuery, token);
            if (services.GetService<ProjectionCapacity>() is { } capacity)
            {
                var resource = await capacity.ResolveResourceAsync(store, cancellationToken).ConfigureAwait(false);
                _ = await capacity.ExecuteAsync(resource, ProjectionCapacityKind.Rebuild, async token =>
                {
                    await replay(token).ConfigureAwait(false);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await replay(cancellationToken).ConfigureAwait(false);
            }
		}
		catch (Exception ex)
		{
			_statuses[typeof(TProjection)] = new ProjectionRebuildStatus(
				projectionName,
				ProjectionRebuildState.Failed,
				Progress: 0,
				LastRebuiltAt: null);

			LogRebuildFailed(projectionName, ex);
			throw;
		}
		finally
		{
			if (capacityAcquired) { _rebuildCapacity.Release(); }
			// Release the claim so a subsequent rebuild of this projection can proceed once this one ends
			// (success, failure, or cancellation).
			_ = _rebuildsInProgress.TryRemove(typeof(TProjection), out _);
		}
	}

    [RequiresUnreferencedCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
    [RequiresDynamicCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
    internal async Task ReplayProjectionAsync<TProjection>(IServiceProvider services, MultiStreamProjection<TProjection> projection,
        IProjectionStore<TProjection> store, ProjectionMode mode, Queries.IGlobalStreamQuery globalQuery, CancellationToken cancellationToken)
        where TProjection : class, new()
    {
        var projectionName = typeof(TProjection).Name;

            var positioned = PositionedProjectionWriter<TProjection>.Resolve(store);

			// PER PROJECTION ID, not one state for the whole run.
			//
			// This service used to fold every event of the global stream into a single TProjection and
			// write it under the literal type name. Every apply path keys by the registered key selector
			// falling back to the aggregate id, so the two key spaces were disjoint: a rebuild wrote one
			// document under a key no read path queries and left every row a reader actually loads
			// exactly as it was -- while reporting Completed. A singleton projection is not a separate
			// shape to detect; it is a key selector that returns a constant, and it falls out of the
			// same derivation.
			//
			// The fold itself lives in ProjectionReplayFold, which documents the three places a replay
			// must NOT reuse the live apply path: the seed, the already-folded filter, and the settle
			// predicate.
			var fold = new ProjectionReplayFold<TProjection>(projection, store, positioned, services);
            await ReleaseSubscriptionMemberAsync(services, store, mode, cancellationToken).ConfigureAwait(false);

			var position = new Queries.GlobalStreamPosition(0, DateTimeOffset.MinValue);
			var opts = _options.Value;
			var totalProcessed = 0L;

			while (!cancellationToken.IsCancellationRequested)
			{
				var events = await ReadEventsAsync(services, globalQuery, position, opts.BatchSize, cancellationToken)
					.ConfigureAwait(false);

				// A rebuild writes projection positions too, so it walks the page through the same loop as the
				// projection hosts rather than relying on a decorator a consumer registration can displace: the
				// page is cut at its first gap, an erasure tombstone is covered without being folded (mirroring
				// EventSourcedRepository's rehydration path, so erasure omits the subject rather than making the
				// projection unrebuildable), and a poison event halts the walk. A page cut to nothing meets the
				// head check below, which refuses to report Completed.
				var walk = await WalkRebuildPageAsync(fold, events, position.Position, globalQuery.GetType().Name, projectionName,
					cancellationToken).ConfigureAwait(false);

				if (walk.DeliveredThrough is not { } last)
				{
					// AN EMPTY READ IS AMBIGUOUS, and guessing wrong here persists a lie.
					//
					// The global-stream read delivers only the CONTIGUOUS run from our position and stops at
					// the first gap, so an empty result means one of two different things: we are genuinely
					// caught up, or the very next position is absent and everything above it was withheld.
					// Treating the second as the first ends the replay early and writes the projection under
					// a position that asserts a complete fold -- a truncated read model reported as Completed,
					// which is exactly the silent class this service exists to repair.
					//
					// The head position separates them: if the stream has advanced beyond us and we were
					// still handed nothing, the run was withheld rather than exhausted.
					var head = await ReadHeadAsync(services, globalQuery, cancellationToken).ConfigureAwait(false);
					if (head > position.Position)
					{
						// HALT, the same way a poison event halts above, and for the same reason: the partial
						// state must NOT be persisted as Completed. A gap that is merely an in-flight append
						// clears on its own, so re-running the rebuild is the remedy; a PERMANENT hole needs
						// the archival backfill applied first, and the caller is told which position to look at.
						throw new InvalidOperationException(
							$"Rebuild of projection '{projectionName}' stopped at position {position.Position} "
							+ $"while the stream head is {head}: the global-stream read returned nothing because "
							+ $"position {position.Position + 1} is absent, not because the stream was exhausted. "
							+ "Refusing to persist a partial rebuild as Completed. If that position belongs to an "
							+ "append still in flight, re-run the rebuild. If it is permanently absent -- a store "
							+ "archived by a version that DELETED event rows -- apply the archival gap backfill "
							+ "for your provider first.");
					}

					break;
				}

				totalProcessed += walk.Covered;

				// Advance by the GLOBAL stream ordinal (GlobalPosition), not the per-aggregate Version,
				// which skipped/duplicated events across aggregates during rebuild.
				position = new Queries.GlobalStreamPosition(last.GlobalPosition, last.Event.Timestamp);

				LogBatchRebuilt(projectionName, walk.Covered, totalProcessed);

				if (opts.BatchDelay > TimeSpan.Zero)
				{
					await Task.Delay(opts.BatchDelay, cancellationToken).ConfigureAwait(false);
				}
			}

			if (store is null)
			{
				LogNoProjectionStoreRegistered(projectionName);
			}
			else
			{
				var registration =
					(services.GetService(typeof(IProjectionRegistry)) as IProjectionRegistry)
						?.GetRegistration(typeof(TProjection));

				cancellationToken.ThrowIfCancellationRequested();
				await fold.FlushAsync(
						registration?.SearchTextComputer,
						registration?.SearchTextSetter,
						projectionName,
						cancellationToken)
					.ConfigureAwait(false);

				LogRebuildPersisted(projectionName);
			}

			cancellationToken.ThrowIfCancellationRequested();
			_statuses[typeof(TProjection)] = new ProjectionRebuildStatus(
				projectionName,
				ProjectionRebuildState.Completed,
				Progress: 100,
				LastRebuiltAt: DateTimeOffset.UtcNow);

			LogRebuildCompleted(projectionName, totalProcessed);
    }

    /// <summary>Folds one rebuild page through the shared page loop, rethrowing the poison event it halts at.</summary>
    [RequiresUnreferencedCode("Folds through IProjectionStore, which serializes the projection type reflectively.")]
    [RequiresDynamicCode("Folds through IProjectionStore, which serializes the projection type reflectively.")]
    private async Task<GlobalStreamPageWalk> WalkRebuildPageAsync<TProjection>(ProjectionReplayFold<TProjection> fold,
        IReadOnlyList<PositionedEvent> events, long position, string source, string projectionName, CancellationToken cancellationToken)
        where TProjection : class, new()
    {
		var walk = await GlobalStreamPageLoop.WalkAsync(
			position,
			events,
			source,
			through: null,
			include: null,
			tombstone: null,
			async (positioned, token) =>
			{
				var storedEvent = positioned.Event;
				var domainEvent = _eventResolver.Resolve(storedEvent)!;

				// Folded through the shared seam, which derives the projection id the SAME way the
				// live apply path does, dispatches through ApplyAsync so an asynchronous handler
				// is not silently dropped, and reproduces the OverrideProjectionId hatch.
				_ = await fold.FoldAsync(
						domainEvent,
						storedEvent.AggregateId,
						storedEvent.AggregateType,
						storedEvent.Version,
						storedEvent.Timestamp,
						positioned.GlobalPosition,
						token, storedEvent.TenantId)
					.ConfigureAwait(false);
			},
			cancellationToken).ConfigureAwait(false);

		if (walk.PoisonEvent is { } poisonEvent)
		{
			// Poison event (deserialize failure, null deserialization, or apply failure): HALT the
			// rebuild at the failed event rather than skip-and-continue (which would advance past it
			// and persist a read model silently missing the event). Rethrow so the rebuild is marked
			// Failed and the partial state is NOT persisted as Completed.
			LogEventProcessingError(projectionName, poisonEvent.Event.EventId, walk.PoisonError!);
			ExceptionDispatchInfo.Capture(walk.PoisonError!).Throw();
		}

		return walk;
    }

	/// <inheritdoc />
	public async Task<ProjectionRebuildStatus> GetStatusAsync<TProjection>(CancellationToken cancellationToken)
		where TProjection : class
	{
		var projectionName = typeof(TProjection).Name;
		_ = _statuses.TryGetValue(typeof(TProjection), out var found);

		// What this process is doing, or just failed doing, is the most specific answer. Otherwise the durable
		// progress record answers for a rebuild running in another process or interrupted anywhere.
		if (found is { State: ProjectionRebuildState.Rebuilding or ProjectionRebuildState.Failed })
		{
			return found;
		}

		return await ProjectionRebuildDurableStatus.ReadAsync<TProjection>(_serviceProvider, cancellationToken).ConfigureAwait(false)
			?? found
			?? new ProjectionRebuildStatus(projectionName, ProjectionRebuildState.Idle, Progress: 0, LastRebuiltAt: null);
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<ProjectionRebuildStatus>> GetAllStatusesAsync(CancellationToken cancellationToken)
	{
		IReadOnlyList<ProjectionRebuildStatus> result = [.. _statuses.Values];
		return Task.FromResult(result);
	}

	/// <inheritdoc />
	public void Dispose() => _rebuildCapacity.Dispose();

	#region Logging

	[LoggerMessage(EventSourcingEventId.ProjectionRebuilt, LogLevel.Information,
		"Projection rebuild started for {ProjectionName}")]
	private partial void LogRebuildStarted(string projectionName);

	[LoggerMessage(EventSourcingEventId.ProjectionCaughtUp, LogLevel.Information,
		"Projection rebuild completed for {ProjectionName}: {TotalEvents} events processed")]
	private partial void LogRebuildCompleted(string projectionName, long totalEvents);

	[LoggerMessage(EventSourcingEventId.ProjectionError, LogLevel.Error,
		"Projection rebuild failed for {ProjectionName}")]
	private partial void LogRebuildFailed(string projectionName, Exception ex);

	/// <remarks>
	/// Information, not Debug: a rebuild resetting a durable cursor is an operational event an operator
	/// wants in the record, because it is the point from which the projection re-folds its whole history.
	/// </remarks>
	[LoggerMessage(EventSourcingEventId.ProjectionRebuildReleasedMember, LogLevel.Information,
		"Rebuild released subscription member '{ProjectionKey}' from '{SubscriptionName}'; "
		+ "that projection will re-bind and fold from the beginning.")]
	private partial void LogRebuildReleasedMember(string subscriptionName, string projectionKey);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildAlreadyInProgress, LogLevel.Warning,
		"Rebuild rejected for {ProjectionName}: a rebuild is already in progress")]
	private partial void LogRebuildAlreadyInProgress(string projectionName);

	[LoggerMessage(EventSourcingEventId.ProjectionBatchProcessed, LogLevel.Debug,
		"Projection {ProjectionName}: batch of {BatchSize} events rebuilt, {TotalProcessed} total")]
	private partial void LogBatchRebuilt(string projectionName, int batchSize, long totalProcessed);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildEventError, LogLevel.Error,
		"Error processing event {EventId} during rebuild of projection {ProjectionName}")]
	private partial void LogEventProcessingError(string projectionName, string eventId, Exception ex);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildPersisted, LogLevel.Information,
		"Projection rebuild persisted for {ProjectionName}")]
	private partial void LogRebuildPersisted(string projectionName);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildNoStore, LogLevel.Warning,
		"No IProjectionStore<{ProjectionName}> registered. Rebuilt state was not persisted. " +
		"Register a projection store to persist rebuild results.")]
	private partial void LogNoProjectionStoreRegistered(string projectionName);

	#endregion
}
