// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Internal implementation of <see cref="IProjectionRecovery"/> that reloads
/// events from the event store and re-applies them through registered handlers.
/// </summary>
internal sealed class ProjectionRecoveryService : IProjectionRecovery
{
	private readonly IProjectionRegistry _registry;
	private readonly IEventStore _eventStore;
	private readonly IEventSerializer _eventSerializer;
	private readonly StoredEventResolver _eventResolver;
	private readonly IServiceProvider _serviceProvider;
	private readonly ILogger<ProjectionRecoveryService> _logger;

	/// <summary>
	/// How many times a replay may be refused by a concurrent writer before recovery gives up.
	/// </summary>
	/// <remarks>
	/// A bound rather than an unbounded loop: a projection under continuous write pressure would
	/// otherwise spin forever, and a recovery that never returns is indistinguishable from one that
	/// hung. Exhausting the bound is reported, never swallowed.
	/// </remarks>
	private const int MaxRecoveryAttempts = 5;

	public ProjectionRecoveryService(
		IProjectionRegistry registry,
		IEventStore eventStore,
		IEventSerializer eventSerializer,
		IServiceProvider serviceProvider,
		ILogger<ProjectionRecoveryService> logger)
	{
		ArgumentNullException.ThrowIfNull(registry);
		ArgumentNullException.ThrowIfNull(eventStore);
		ArgumentNullException.ThrowIfNull(eventSerializer);
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(logger);

		_registry = registry;
		_eventStore = eventStore;
		_eventSerializer = eventSerializer;
		_eventResolver = StoredEventResolver.Create(eventSerializer, serviceProvider);
		_serviceProvider = serviceProvider;
		_logger = logger;
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>Recovery competes with the live processor, so it cannot simply overwrite.</b> It replays the
	/// aggregate's whole history into fresh state and then writes THROUGH the same position-conditional
	/// seam the incremental path uses, claiming the position it read before the replay began. A write
	/// refused because a processor moved the row is replayed again rather than forced: forcing it would
	/// discard whatever the processor folded in the meantime, which is the data-loss this seam exists to
	/// prevent.
	/// </para>
	/// <para>
	/// A store that records no positions keeps the previous unconditional behaviour, because there is
	/// nothing to be conditional on.
	/// </para>
	/// </remarks>
	[UnconditionalSuppressMessage("AOT", "IL3050",
		Justification = "Projection persistence is inherently dynamic; the interface this implements cannot carry the requirement, so consumers preserve their projection types.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026",
		Justification = "Projection persistence requires type metadata; the interface this implements cannot carry the requirement, so consumers preserve their projection types.")]
	public async Task ReapplyAsync<TProjection>(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
		where TProjection : class, new()
	{
        var registration = ValidateRecovery<TProjection>(aggregateId, aggregateType);
        await using var scope = _serviceProvider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = ProjectionStoreOperations<TProjection>.Legacy(services.GetRequiredService<IProjectionStore<TProjection>>()).WithCapacity(services);
        await ReapplyCoreAsync(aggregateId, aggregateType, registration, store, services, cancellationToken).ConfigureAwait(false);
    }

    internal Task ReapplyGeneratedAsync<TProjection>(string aggregateId, string aggregateType,
        ProjectionStoreOperations<TProjection> store, IServiceProvider handlerServices, CancellationToken cancellationToken) where TProjection : class, new()
    {
        var registration = ValidateRecovery<TProjection>(aggregateId, aggregateType);
        if (_eventSerializer is not AotJsonEventSerializer)
        {
            throw new InvalidOperationException("Generated projection recovery requires AddAotEventSerializer with the application's generated event context.");
        }
        return ReapplyCoreAsync(aggregateId, aggregateType, registration, store, handlerServices, cancellationToken);
    }

    private ProjectionRegistration ValidateRecovery<TProjection>(string aggregateId, string aggregateType)
    {
		ArgumentException.ThrowIfNullOrEmpty(aggregateId);
		ArgumentException.ThrowIfNullOrEmpty(aggregateType);
        EventNotificationServiceCollectionExtensions.ConfigureProjections(_serviceProvider);
		var registration = _registry.GetRegistration(typeof(TProjection))
			?? throw new InvalidOperationException(
				$"No projection registration found for type '{typeof(TProjection).Name}'. " +
				"Ensure the projection is registered via AddProjection<T>().");
        if (registration.Mode == ProjectionMode.TransactionalInline)
        {
            throw new NotSupportedException("TransactionalInline projections cannot be recovered through ordinary replay. Their models are written only inside the coordinated event transaction.");
        }
        return registration;
    }

    private async Task ReapplyCoreAsync<TProjection>(string aggregateId, string aggregateType,
        ProjectionRegistration registration, ProjectionStoreOperations<TProjection> store,
        IServiceProvider handlerServices, CancellationToken cancellationToken) where TProjection : class, new()
    {
		var projection = (MultiStreamProjection<TProjection>)registration.Projection;

		// REFUSED, not silently wrong. Recovery replays ONE aggregate onto a FRESH state and writes it
		// under the aggregate id. That is correct only when the aggregate id IS the projection id.
		//
		// With a KeyedBy selector registered the projection id is derived from the event -- a category, a
		// tenant, a date -- and many aggregates fold into one key. Writing the aggregate id would target a
		// key no reader queries; writing the DERIVED key would be worse, because this replay saw one
		// aggregate's events and would overwrite the key with a state missing every other aggregate that
		// contributes to it. Neither is recoverable after the fact and both succeed silently.
		//
		// A keyed projection is rebuilt whole, not one aggregate at a time. The same limit applies to an
		// asynchronous handler that redirects through OverrideProjectionId; that cannot be detected before
		// the handler runs, so it is stated as a consumer obligation rather than checked here.
		if (projection.HasKeySelectors)
		{
			throw new InvalidOperationException(
				$"Projection '{typeof(TProjection).Name}' registers a KeyedBy selector, so its projection "
				+ "ids are derived from event data and each one is fed by many aggregates. Recovering a "
				+ $"single aggregate ('{aggregateId}') cannot produce a correct row for such a key: this "
				+ "replay sees only that aggregate's events, so any key it wrote would be missing every "
				+ "other aggregate's contribution. Rebuild the whole projection instead.");
		}

		var positioned = store.IsPositioned ? store : null;

		for (var attempt = 1; ; attempt++)
		{
			// Read the position BEFORE the replay, so the write can claim to advance from the state the
			// replay started against. Reading it afterwards would claim a position the replay never saw.
			long? readAt = null;
			if (positioned is not null)
			{
				(_, var readAtPos) = await positioned.GetWithPositionAsync(aggregateId, cancellationToken)
					.ConfigureAwait(false);
				readAt = readAtPos.ExpectedPositionOrNull;
			}

			var replayed = await ReplayAsync(projection, aggregateId, aggregateType, positioned is not null, handlerServices,
					cancellationToken)
				.ConfigureAwait(false);

			// NOTHING TO RECOVER MEANS WRITE NOTHING. An aggregate with no events has no history to fold,
			// and replacing a row with the initial state is not a repair -- it is destruction.
			//
			// This is not a tidiness guard. The projection id is the aggregate id here, but that does NOT
			// make this aggregate the only contributor: a handler can redirect into this id at runtime
			// through the override hatch, which cannot be detected before the handler runs -- the note above
			// on keyed projections says exactly that. So a row keyed by an aggregate with no events can
			// legitimately hold ANOTHER aggregate's fold, and both paths below would corrupt it:
			//
			//   the row still exists  -> the re-fold path rewrites it to the initial state at the position it
			//                            already holds, so it then asserts a fold it does not contain
			//   the row was deleted   -> a state with no position is written, which no later writer can
			//                            advance from, so the other aggregate's projection stalls until rebuilt
			//
			// Returning leaves the row exactly as it was, which is the only honest outcome: this call has
			// nothing to contribute, and the writer that does own those events is the one that positioned it.
			if (replayed.EventCount == 0)
			{
				LogNothingToRecover(aggregateId, typeof(TProjection).Name);
				return;
			}

			if (positioned is null || (readAt is null && replayed.HighestPosition is null))
			{
				// Either the store does not record positions, or there is neither a position to
				// preserve nor one to claim. Nothing can be conditional on anything.
				//
				// THE STATE HERE IS A COMPLETE FOLD, and saying so is what stops this path recording the
			// opposite. Writing it through the blind surface would record "not a fold over any prefix",
			// which is false -- the replay folded the whole stream -- and the next batch would then be
			// REFUSED against a row this method had just correctly rebuilt.
			//
			// WHAT REACHES THIS BRANCH, corrected: only an aggregate with NO EVENTS AT ALL, or a store
			// that records no positions. It is NOT the erasure path any more. The highest position is now
			// taken over every event EXAMINED rather than every event folded, so a fully erased aggregate
			// yields the position of its highest tombstone and takes the numbered path above -- which is
			// the point, because a row left with no number is UNADVANCEABLE by the live apply path: every
			// subsequent batch is refused until someone rebuilds the projection.
			//
			// Superseded wording, quoted so an inheritor recognises it: "A fully erased aggregate yields
			// no position BY CONSTRUCTION -- every event is a tombstone and the replay skips them all --
			// so recovery lands here on exactly the compliance path that runs most often." That was true
			// until the position was taken over examined events; it is now the case this branch no longer
			// sees.
			//
			// KNOWN GAP, not fixed here: for an aggregate with no events the state written is the EMPTY
			// fold, which overwrites whatever the row held. Recovering an aggregate that has no history is
			// arguably a no-op rather than a wipe, and the row it leaves carries no number and is therefore
			// unadvanceable until rebuilt. That is a separate question from the one this change closes.
			if (positioned is not null)
				{
					await positioned.UpsertUnnumberedAsync(aggregateId, replayed.State, cancellationToken)
						.ConfigureAwait(false);
				}
				else
				{
					// No position is recorded by this store at all, so there is no third state to state.
					await store.UpsertAsync(aggregateId, replayed.State, cancellationToken)
						.ConfigureAwait(false);
				}

				LogRecovered(aggregateId, replayed.EventCount, typeof(TProjection).Name);
				return;
			}

			// ADVANCE vs RE-FOLD, decided by a comparison already in hand.
			//
			// The row is BEHIND only when the replay applied an event the row had not seen. Then the
			// position genuinely moves and the advancing write is correct -- including the create case,
			// where there is no row and readAt is null.
			//
			// Otherwise the row is caught up (highest == readAt) or the erasure SHORTENED the stream
			// (highest < readAt, or null when every event is a tombstone). In all three the position is
			// already correct and it is the STATE that changed. Advancing cannot express that: the store
			// requires the new position to exceed the stored one, so a caught-up row is refused and the
			// refusal reads as "someone is ahead, you are done" -- which is how an erasure remedy came to
			// report success while writing nothing.
			var advancing = replayed.HighestPosition is { } h && (readAt is not { } at || h > at);

			if (advancing)
			{
				var advanced = await positioned
					.UpsertAtPositionAsync(
						aggregateId, replayed.State, readAt, replayed.HighestPosition!.Value, cancellationToken)
					.ConfigureAwait(false);

				if (PositionedProjectionWriter<TProjection>.IsSettled(
						advanced, replayed.HighestPosition!.Value))
				{
					// Settled covers three endings, and all three mean STOP. The write landed; or the
					// row is gone, which is how erasure removes personal data and re-folding would
					// reinstate it; or a live processor is already at or beyond the position this
					// replay reached, so it holds everything this replay would have written.
					LogRecovered(aggregateId, replayed.EventCount, typeof(TProjection).Name);
					return;
				}

				// TERMINAL, AND CHECKED HERE RATHER THAN LEFT TO FALL INTO THE RETRY BELOW. The row carries
				// no position a write can advance from, so re-reading yields the same refusal and every
				// further attempt is another FULL STREAM REPLAY reaching the same answer.
				//
				// What falling through used to do, stated because the cost was not a tidiness point: it burned
				// MaxRecoveryAttempts complete replays and then threw the message below, which blames "another
				// writer advanced the projection during each replay" and advises retrying "when the projection's
				// processor is not actively writing it". Nothing was competing, nothing had advanced, and that
				// advice cannot succeed. So the framework's own documented remedy for a failed projection apply
				// replayed the stream five times and then misdirected the operator.
				//
				// This REPORTS rather than repairs, deliberately. The state in hand is this aggregate's fold,
				// and the row may legitimately hold ANOTHER aggregate's contribution through the override hatch
				// -- see the note on keyed projections above -- so calling RebuildAtPositionAsync with it would
				// overwrite a fold this replay never examined. A recovery call silently widening into a rebuild
				// is a larger action than the caller asked for, and on this path it could lose data.
				if (advanced.Outcome == ProjectionAdvanceOutcome.Unplaceable)
				{
					throw new InvalidOperationException(
						$"Recovery of projection '{typeof(TProjection).Name}' for aggregate '{aggregateId}' "
						+ "cannot be placed: the stored row carries no position a write can advance from. "
						+ "REPLAYING WILL NOT CHANGE THAT and nothing is competing for this row, so retrying is "
						+ "futile -- this failed on the first attempt rather than after several, because every "
						+ "attempt would replay the whole stream to reach the same refusal. Rebuild the "
						+ "projection from the event stream and write the result through "
						+ "RebuildAtPositionAsync, which writes state and position together and so needs no "
						+ "prior prefix to be conditional on. A row reaches this state when something writes the "
						+ "projection outside the positioned path -- IProjectionStore.UpsertAsync, "
						+ "UpsertUnnumberedAsync, or an apply batch in which no event carried a global position.");
				}
			}
			else
			{
				// Re-fold AT readAt, never at the highest surviving position. The row has folded
				// everything up to readAt; after the erasure "everything up to readAt" is a different,
				// smaller set. The position is still an honest statement about which prefix the state
				// covers. Writing the lower highest instead would retreat the position and make the row
				// look behind, so the next batch would re-fold events it already has.
				var refolded = await positioned
					.RefoldAtPositionAsync(aggregateId, replayed.State, readAt!.Value, cancellationToken)
					.ConfigureAwait(false);

				switch (refolded.Outcome)
				{
					case ProjectionRefoldOutcome.Applied:
					case ProjectionRefoldOutcome.Vanished:
						// Written, or the row is gone because erasure deleted it. Either way the
						// subject's data is not in the projection, which is what recovery is for.
						LogRecovered(aggregateId, replayed.EventCount, typeof(TProjection).Name);
						return;

					case ProjectionRefoldOutcome.RequiresRebuild:
						// Terminal. The row carries no position to match, so nothing about it will
						// change on its own and retrying is futile.
						throw new InvalidOperationException(
							$"Recovery of projection '{typeof(TProjection).Name}' for aggregate "
							+ $"'{aggregateId}' cannot be placed: the stored row carries no established "
							+ "position, so there is no prefix for the re-folded state to be written "
							+ "against. Rebuild the projection.");

					default:
						// Superseded, and for a RE-FOLD that is NEVER settled whatever position the
						// store holds. A writer that is ahead folded from the PRE-ERASURE stream, so
						// being ahead is precisely the condition under which the erased subject's data
						// has been reintroduced. Replay again against what the row holds now.
						break;
				}
			}

			// Refused, and the store is BEHIND what we tried to write -- another writer moved the row
			// between the read and the write. Replay again from the position it now holds.
			if (attempt >= MaxRecoveryAttempts)
			{
				throw new InvalidOperationException(
					$"Recovery of projection '{typeof(TProjection).Name}' for aggregate '{aggregateId}' "
					+ $"was refused {MaxRecoveryAttempts} times because another writer advanced the "
					+ "projection during each replay. The projection is not corrupt and no data was "
					+ "lost; recovery could not obtain a consistent window. Retry when the projection's "
					+ "processor is not actively writing it.");
			}
		}
	}

	/// <summary>Replays an aggregate's whole history into fresh projection state.</summary>
	/// <returns>The folded state, the highest position folded, and how many events were applied.</returns>
	private async Task<(TProjection State, long? HighestPosition, int EventCount)> ReplayAsync<TProjection>(
		MultiStreamProjection<TProjection> projection,
		string aggregateId,
        string aggregateType, bool positionRequired, IServiceProvider handlerServices,
        CancellationToken cancellationToken)
        where TProjection : class, new()
    {
        // Load all events for this aggregate using the caller-provided aggregate type
		var storedEvents = await _eventStore.LoadAsync(
			aggregateId,
			aggregateType,
			cancellationToken).ConfigureAwait(false);

		// Create fresh projection state
		var state = new TProjection();
		long? highest = null;

		// Deserialize and apply all events through the same handlers
		foreach (var storedEvent in storedEvents)
		{
			// THE POSITION OF EVERY EXAMINED EVENT COUNTS, INCLUDING A TOMBSTONE'S, and it must be taken
			// before the skip below rather than after the fold.
			//
			// A tombstone loses its PAYLOAD, not its position: it is a stored event with a real
			// GlobalPosition. Counting only folded events meant a fully erased aggregate -- every event a
			// tombstone -- produced NO highest position, which sent recovery down the branch that writes a
			// row carrying no number. The live apply path cannot advance from such a row at all, so every
			// subsequent batch is refused and the projection stalls until someone rebuilds it. Erasure is the
			// most reachable way to reach that branch, so the compliance path was its largest producer.
			//
			// Taking the max over EXAMINED events makes the resulting claim true rather than merely
			// avoidable: the state is the fold over every event feeding this projection at or below that
			// position, and the tombstones fold to nothing, which is exactly what an erased state is.
			//
			// The number comes from the events THIS replay read, never from a second observation such as the
			// stream head. A head read and the replay are two unordered observations: read it first and a
			// concurrent append makes the state a superset of the claim; read it after and a missed append
			// makes it a subset. Both are false. A maximum over the set actually folded is true in both
			// directions because the set and the number are one observation.
			// A POSITIONED STORE NEEDS A POSITION FOR EVERY EVENT FOLDED, and a store with no global order
			// supplies none. Refused before anything is written: a row written without a position is one the
			// live apply path can never advance from, so "recovered" would mean "stalled until rebuilt".
			if (storedEvent.GlobalPosition is not { } position)
			{
				if (positionRequired)
				{
					throw new InvalidOperationException(
						$"Recovery of projection '{typeof(TProjection).Name}' for aggregate '{aggregateId}' cannot "
						+ $"proceed: the event store '{_eventStore.GetType().Name}' reports no global position for "
						+ $"event '{storedEvent.EventId}'. The projection store records the global position each row "
						+ "covers, and a store with no global order cannot supply one. Nothing was written. Use a "
						+ "projection store that does not record positions with this event store, or an event store "
						+ "that allocates global positions.");
				}
			}
			else if (highest is null || position > highest)
			{
				highest = position;
			}

			// An erased (GDPR-tombstoned) event carries the reserved marker in place of its type and a nulled
			// payload, so no serializer can resolve it. Recognize it STRUCTURALLY, before any deserialization
			// attempt, and skip it. Recovering a fully erased aggregate therefore rebuilds its projection to
			// the empty initial state, carrying none of the subject's data forward -- rather than throwing and
			// leaving the projection permanently unrecoverable. Only the reserved marker is skipped.
			if (ErasedEventMarker.IsErased(storedEvent.EventType))
			{
				continue;
			}

			var domainEvent = _eventResolver.Resolve(storedEvent)!;

			// Recovery replays an aggregate's history, so isReplay is true and the identity is the
			// aggregate being recovered -- a recovered projection that lost its id is not recovered.
			// ApplyAsync, not Apply -- the synchronous overload cannot dispatch an asynchronous handler
			// and returned false, which this call site discarded. That matters more here than in the
			// rebuild: ReapplyAsync is the remedy the guarantee document names for clearing an erased
			// subject from a per-aggregate projection, so a GDPR erasure remedy was itself unable to fold
			// the events of any projection using WhenHandledBy.
			_ = await projection.ApplyAsync(
					state,
					domainEvent,
					new ProjectionContext(isReplay: true, storedEvent.GlobalPosition, aggregateId),
					new ProjectionHandlerContext(
						aggregateId,
						storedEvent.AggregateType,
						storedEvent.Version,
						storedEvent.Timestamp,
						isReplay: true),
					handlerServices,
					cancellationToken)
				.ConfigureAwait(false);

		}

		return (state, highest, storedEvents.Count);
	}

	private void LogNothingToRecover(string aggregateId, string projectionType) =>
		_logger.LogInformation(
			"Projection '{ProjectionType}' for aggregate '{AggregateId}' was not modified: the aggregate has "
			+ "no events, so there is nothing to fold. The stored row is left untouched, because replacing it "
			+ "with the initial state would discard any contribution redirected into this key by another "
			+ "aggregate.",
			projectionType,
			aggregateId);

	private void LogRecovered(string aggregateId, int eventCount, string projectionType) =>
		_logger.LogInformation(
			"Successfully recovered projection '{ProjectionType}' for aggregate '{AggregateId}' " +
			"by replaying {EventCount} events.",
			projectionType,
			aggregateId,
			eventCount);
}
