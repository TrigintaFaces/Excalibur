// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Runtime.CompilerServices;

using Excalibur.Data;
using Excalibur.Domain.Model;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing.Snapshots;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
// Use Excalibur.EventSourcing as canonical source

namespace Excalibur.EventSourcing.Implementation;

/// <summary>
/// Event-sourced repository implementation with generic key support, optional automatic event upcasting, and outbox integration.
/// </summary>
/// <typeparam name="TAggregate"> The aggregate type. </typeparam>
/// <typeparam name="TKey"> The type of the aggregate identifier. </typeparam>
/// <remarks>
/// <para> This repository provides full event sourcing capabilities with strongly-typed keys:
/// <list type="bullet">
/// <item> Event loading and replay with version tracking </item>
/// <item> Automatic upcasting via <see cref="IUpcastingPipeline" /> when configured </item>
/// <item> Snapshot support via <see cref="ISnapshotManager" /> </item>
/// <item> ETag-based optimistic concurrency control </item>
/// <item> Outbox integration for reliable messaging of <see cref="IIntegrationEvent" /> instances </item>
/// <item> CQRS write-side only — query operations belong in a separate read model </item>
/// </list>
/// </para>
/// <para> <b> Usage: </b>
/// <code>
///services.AddMessageUpcasting(builder =&gt; builder
///.RegisterUpcaster&lt;OrderCreatedV1, OrderCreatedV2&gt;(new OrderCreatedV1ToV2())
///.EnableAutoUpcastOnReplay());
///
///services.AddExcalibur(x => x.AddEventSourcing(builder =&gt; builder
///.AddRepository&lt;OrderAggregate, Guid&gt;()));
/// </code>
/// </para>
/// </remarks>
// NAMED AS A TRADE RATHER THAN APPLIED QUIETLY. SaveAsync already carried this suppression for its own
// coupling, with the justification that orchestration is its role; returning SaveResult pushed the
// enclosing class one type past the same ceiling. The alternative was to not report the session token --
// trading a correctness property for a member count, which this repository's own precedence rule
// forbids: a threshold is a smell, not a veto, and the invariant wins while the threshold becomes
// tracked debt. The debt is real: this class coordinates append, outbox, snapshots and notification, and
// splitting it is worth doing on its own terms, not as a side effect of adding a return value.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Coordination role; see the note above. Splitting this class is tracked separately.")]
public class EventSourcedRepository<TAggregate, TKey> : IEventSourcedRepository<TAggregate, TKey>
	where TAggregate : class, Domain.Model.IAggregateRoot<TKey>, Domain.Model.IAggregateSnapshotSupport
	where TKey : notnull
{
	private static readonly CompositeFormat SaveFailedFormat =
		CompositeFormat.Parse(Resources.EventSourcedRepository_SaveFailedFormat);

	private readonly IEventStore _eventStore;
	private readonly StoredEventResolver _eventResolver;
	private readonly IEventSerializer _eventSerializer;
	private EventDataEncoder? _eventDataEncoder;

	/// <summary>Gets the encoder that serializes each event before it is appended.</summary>
	/// <value>
	/// The encoder supplied by event-sourcing registration, which carries the host's type-info resolver; by
	/// default, one built from this repository's event serializer with no resolver. The same serializer
	/// decodes on load, so what the store persists is what this repository reads back.
	/// </value>
	public EventDataEncoder EventDataEncoder
	{
		get => _eventDataEncoder ??= new EventDataEncoder(_eventSerializer);
		init => _eventDataEncoder = value ?? throw new ArgumentNullException(nameof(value));
	}

    /// <summary>Gets the optional coordinator used for transactionally registered read models.</summary>
    /// <value>The coordinator supplied by event-sourcing registration, or null.</value>
    public ITransactionalProjectionCoordinator? TransactionalProjections { get; init; }

	// Set by the registration when a change-feed outbox is registered: one that declares the staging
	// capability and gives this repository no IOutboxStore to stage through.
	internal bool OutboxRegisteredThatCannotBeStagedThrough { get; init; }
	private readonly ISnapshotManager? _snapshotManager;
	private readonly ISnapshotStrategy? _snapshotStrategy;
	private readonly IPayloadSerializer? _outboxPayloadSerializer;
	private readonly ITenantContext? _tenantContext;
	private readonly ITransactionalOutboxWriter? _transactionalOutboxWriter;
	private readonly IOutboxStore? _outboxStore;
	private readonly OutboxStagingStrategy _outboxStagingStrategy;
	private readonly SnapshotVersionManager? _snapshotVersionManager;
	private readonly bool _verifyStreamReachesSnapshot;
	private readonly bool _enableAutoSnapshotUpgrade;
	private readonly int _targetSnapshotVersion;
	private readonly Func<TKey, TAggregate> _aggregateFactory;

	// The category this repository addresses, resolved ONCE from the type it was registered for.
	//
	// Registration validates typeof(TAggregate); every read of the property resolves the instance's own
	// type. Those agree only while the instance is exactly the registered type, so a subclass declaring
	// its own category made the write address one stream and the read another, for one key, with no error:
	// the aggregate came back at version 0 and the next save landed somewhere else again. Resolving here
	// makes the repository's category a property of its registration rather than of whatever instance it
	// is handed, and the guard below turns a divergence into a refusal at the call that causes it.
	//
	// It also removes the property from the per-operation path, where it was read more than twenty times
	// across a save.
	//
	// NULL for a type that implements the aggregate contracts DIRECTLY instead of deriving the framework
	// base. Registration deliberately exempts those -- they supply their own category per instance and are
	// never asked for an attribute -- so requiring one here would have refused a supported registration
	// while the gate admitted it. The category is then latched from the first instance seen, which keeps
	// the one-repository-one-category invariant without demanding a declaration the type does not use.
	private readonly string? _streamCategory;

	// The latched category for a direct implementor. Only written once, under the lock, so two threads
	// racing the first operation cannot latch different values and each believe its own is the category.
	private readonly System.Threading.Lock _latchGate = new();
	private string? _latchedCategory;
	private readonly IOptionsMonitor<AutoSnapshotOptions>? _autoSnapshotOptions;
	private readonly IEventNotificationBroker? _eventNotificationBroker;
	private readonly TimeProvider _timeProvider;
	private readonly TimeSpan _outboxAdmissionWindow;
	private readonly ILogger? _logger;

	// Tracked per aggregate ID for auto-snapshot decision context (thread-safe for concurrent loads/saves).
	// Bounded by MaxTrackedAggregates so a high-cardinality aggregate space cannot grow this map without limit.
	private const int MaxTrackedAggregates = 1024;
	private readonly ConcurrentDictionary<string, SnapshotTrackingState> _snapshotTracking = new(StringComparer.Ordinal);

	private readonly record struct SnapshotTrackingState(long Version, DateTimeOffset Timestamp);

	// Admission and execution ownership use a short lock; callbacks and awaits run outside it.
	// Reservations survive uncertain appends and staging failures until the original operation resolves.
	private const int MaxPendingStages = 1024;
	private readonly System.Threading.Lock _pendingStageLock = new();
	private readonly Dictionary<PendingStageKey, PendingOutboxStage> _pendingStages = new();

	private readonly record struct PendingStageKey(TenantScope Tenant, string AggregateType, string AggregateId);

	private sealed record CapturedSave(
		PendingStageKey? Scope, string AggregateId, string AggregateType, long Version, string[] EventIds);

	private sealed class PendingOutboxStage(IReadOnlyList<string> eventIds, long expectedVersion)
	{
		public IReadOnlyList<string> EventIds { get; } = eventIds;
		public long ExpectedVersion { get; } = expectedVersion;
		public IReadOnlyList<IPreparedOutboxStage>? Submissions { get; set; }
		public DateTimeOffset AdmissionExpiresAt { get; set; }
		public int AcceptedCount { get; set; }
		public bool AppendAdmissionClosed { get; set; }
		public long? LastEventPosition { get; set; }
		public bool Appended { get; set; }
		public bool MayHaveCommitted { get; set; }
		public bool InUse { get; set; } = true;
	}

	/// <summary>
	/// Records the latest snapshot-tracking state for an aggregate while bounding the total number of
	/// tracked entries.
	/// </summary>
	/// <remarks>
	/// Updates to an already-tracked aggregate always apply; a brand-new aggregate is added only while the
	/// map is below <see cref="MaxTrackedAggregates" />. Beyond the cap, a later miss makes <c>SaveAsync</c>
	/// re-derive the auto-snapshot decision from the aggregate's own version, so the policy degrades safely
	/// rather than leaking memory. Mirrors the bounded-cache pattern used by RetryMiddleware.
	/// </remarks>
	/// <param name="aggregateId"> The aggregate identifier. </param>
	/// <param name="state"> The snapshot-tracking state to record. </param>
	private void TrackSnapshotState(string aggregateId, SnapshotTrackingState state)
	{
		if (_snapshotTracking.ContainsKey(aggregateId) || _snapshotTracking.Count < MaxTrackedAggregates)
		{
			_snapshotTracking[aggregateId] = state;
		}
	}

	private PendingOutboxStage ReservePendingStage(PendingStageKey key, IReadOnlyList<string> eventIds, long expectedVersion)
	{
		lock (_pendingStageLock)
		{
			if (_pendingStages.TryGetValue(key, out var existing))
			{
				if (existing.InUse || existing.ExpectedVersion != expectedVersion
					|| !existing.EventIds.SequenceEqual(eventIds, StringComparer.Ordinal))
				{
					throw new InvalidOperationException("This stream already has an unresolved outbox save. Complete its original operation before saving another.");
				}
				existing.InUse = true;
				return existing;
			}
			if (_pendingStages.Count >= MaxPendingStages)
			{
				throw new InvalidOperationException("Pending outbox recovery capacity is exhausted. Resolve existing operations before appending more events.");
			}
			var stage = new PendingOutboxStage(eventIds, expectedVersion);
			_pendingStages.Add(key, stage);
			return stage;
		}
	}

	private void ReleasePendingStage(PendingStageKey? key, PendingOutboxStage? stage)
	{
		if (key is not { } capturedKey || stage is null) { return; }
		lock (_pendingStageLock)
		{
			if (!_pendingStages.TryGetValue(capturedKey, out var current) || !ReferenceEquals(current, stage)) { return; }
			stage.InUse = false;
			if (!stage.MayHaveCommitted) { _pendingStages.Remove(capturedKey); }
		}
	}

	private void RemovePendingStage(PendingStageKey? key, PendingOutboxStage? stage)
	{
		if (key is not { } capturedKey || stage is null) { return; }
		lock (_pendingStageLock)
		{
			if (_pendingStages.TryGetValue(capturedKey, out var current) && ReferenceEquals(current, stage))
			{
				_pendingStages.Remove(capturedKey);
			}
		}
	}

	private static void QuarantinePendingStage(PendingOutboxStage? stage)
	{
		if (stage is null) { return; }
		stage.Appended = false;
		stage.MayHaveCommitted = true;
	}

	private void EnsureSaveUnchanged(TAggregate aggregate, CapturedSave captured, bool mayHaveCommitted, PendingOutboxStage? pending)
	{
		bool unchanged;
		try
		{
			unchanged = string.Equals(StreamId(aggregate), captured.AggregateId, StringComparison.Ordinal)
				&& string.Equals(aggregate.AggregateType, captured.AggregateType, StringComparison.Ordinal)
				&& aggregate.Version == captured.Version
				&& EventIdsMatch(captured.EventIds, aggregate.GetUncommittedEvents())
				&& (captured.Scope is not { } key || TenantScope.FromContext(_tenantContext!) == key.Tenant);
		}
		catch (Exception ex) when (mayHaveCommitted)
		{
			QuarantinePendingStage(pending);
			throw new AppendOutcomeUnknownException("The save identity could not be verified after an append may have committed.", ex);
		}

		if (!unchanged)
		{
			if (mayHaveCommitted)
			{
				QuarantinePendingStage(pending);
				throw new AppendOutcomeUnknownException("The save identity changed after an append may have committed. Reconcile the original operation before retrying.");
			}

			throw new InvalidOperationException("The save identity changed before append. Restore the original tenant, aggregate and event identities before retrying.");
		}
	}

	/// <summary>
	/// Determines whether two event sequences carry the same ordered set of event identifiers.
	/// </summary>
	/// <remarks>
	/// Used to confirm a retried <c>SaveAsync</c> is re-submitting the exact events a prior attempt already
	/// appended before skipping the re-append. A mismatch means the breadcrumb belongs to a
	/// different unit of work, so the normal append path runs.
	/// </remarks>
	/// <param name="recorded"> The events recorded by the prior attempt. </param>
	/// <param name="current"> The events submitted by the current attempt. </param>
	/// <returns> <see langword="true" /> if both sequences have identical ordered event ids. </returns>
	private static bool EventIdsMatch(IReadOnlyList<string> recorded, IReadOnlyList<IDomainEvent> current)
	{
		if (recorded.Count != current.Count)
		{
			return false;
		}

		for (var i = 0; i < recorded.Count; i++)
		{
			if (!string.Equals(recorded[i], current[i].EventId, StringComparison.Ordinal))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="EventSourcedRepository{TAggregate, TKey}" /> class
	/// using the Options pattern for configuration.
	/// </summary>
	/// <param name="eventStore"> The event store for persistence. </param>
	/// <param name="eventSerializer"> The event serializer for deserialization. </param>
	/// <param name="aggregateFactory"> Factory function to create aggregate instances from a key. </param>
	/// <param name="options"> Configuration options for the repository. </param>
	/// <param name="upcastingPipeline"> Optional upcasting pipeline. When supplied, every loaded versioned event is upcast through it; supply it only when the host enables upcasting on replay, so the repository folds the same shape every other reader does. </param>
	/// <param name="snapshotManager"> Optional snapshot manager. </param>
	/// <param name="snapshotStrategy"> Optional snapshot strategy. </param>
	/// <param name="transactionalOutboxWriter"> Optional transactional outbox writer for staging integration events atomically with event appends. </param>
	/// <param name="outboxStore"> Optional outbox store for eventually-consistent staging when transactional writer is unavailable. </param>
	/// <param name="snapshotVersionManager"> Optional snapshot version manager for automatic snapshot upgrading. </param>
	/// <param name="logger"> Optional logger for diagnostics. </param>
	/// <param name="eventNotificationBroker"> Optional broker for the post-commit notification handlers. </param>
	/// <param name="autoSnapshotOptions"> Optional auto-snapshot configuration for automatic snapshot creation after save. </param>
	/// <param name="timeProvider"> Optional time provider for deterministic testing. </param>
	/// <param name="outboxPayloadSerializer"> Framed messaging codec required when staging integration events. </param>
	/// <param name="tenantContext">The same tenant context used by the event store. Without it, cached retry append-skipping is disabled.</param>
	public EventSourcedRepository(
		IEventStore eventStore,
		IEventSerializer eventSerializer,
		Func<TKey, TAggregate> aggregateFactory,
		IOptions<EventSourcedRepositoryOptions> options,
		ITenantContext tenantContext,
		IOptionsMonitor<AutoSnapshotOptions>? autoSnapshotOptions = null,
		IUpcastingPipeline? upcastingPipeline = null,
		ISnapshotManager? snapshotManager = null,
		ISnapshotStrategy? snapshotStrategy = null,
		ITransactionalOutboxWriter? transactionalOutboxWriter = null,
		IOutboxStore? outboxStore = null,
		SnapshotVersionManager? snapshotVersionManager = null,
		IEventNotificationBroker? eventNotificationBroker = null,
		TimeProvider? timeProvider = null,
		ILogger<EventSourcedRepository<TAggregate, TKey>>? logger = null,
		IPayloadSerializer? outboxPayloadSerializer = null)
	{
		ArgumentNullException.ThrowIfNull(eventStore);
		ArgumentNullException.ThrowIfNull(eventSerializer);
		ArgumentNullException.ThrowIfNull(aggregateFactory);
		ArgumentNullException.ThrowIfNull(options);

		// Resolved before anything else uses it, and only for a type whose category comes from the
		// attribute. The predicate is the registration gate's own, so the two cannot disagree about which
		// types owe a declaration. Registration already refuses an undeclared one, so this throw is
		// reachable only for a repository constructed directly, and it surfaces here with a real stack
		// rather than on the first save.
		_streamCategory = DependencyInjection.AggregateStreamIdentity.TakesCategoryFromAttribute(typeof(TAggregate))
			? StreamNameAttribute.GetDeclaredName(typeof(TAggregate))
				?? throw new InvalidOperationException(
					$"Aggregate type '{typeof(TAggregate)}' declares no stream name, so this repository has "
					+ $"no stream category to address. Add [StreamName(\"...\")] to "
					+ $"'{typeof(TAggregate).Name}'. The name addresses the aggregate's stream in the event "
					+ "store, so it must not change when the class is renamed or moved.")
			: null;

		_eventStore = eventStore;
		_outboxPayloadSerializer = outboxPayloadSerializer;
		_tenantContext = tenantContext;
		_aggregateFactory = aggregateFactory;
		_eventResolver = new StoredEventResolver(eventSerializer, upcastingPipeline);
		_eventSerializer = eventSerializer;
		_snapshotManager = snapshotManager;
		_snapshotStrategy = snapshotStrategy;
		_transactionalOutboxWriter = transactionalOutboxWriter;
		_outboxStore = outboxStore;
		_outboxStagingStrategy = options.Value.OutboxStagingStrategy;
		_outboxAdmissionWindow = options.Value.OutboxAdmissionWindow;
		if (_outboxAdmissionWindow <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(options), "OutboxAdmissionWindow must be positive.");
		}
		_snapshotVersionManager = snapshotVersionManager;
		_verifyStreamReachesSnapshot = options.Value.VerifyStreamReachesSnapshot;
		_enableAutoSnapshotUpgrade = options.Value.EnableAutoSnapshotUpgrade;
		_targetSnapshotVersion = options.Value.TargetSnapshotVersion;
		_eventNotificationBroker = eventNotificationBroker;
		_timeProvider = timeProvider ?? TimeProvider.System;
		_logger = logger;
		_autoSnapshotOptions = autoSnapshotOptions;
	}

	/// <inheritdoc />
	public async Task<TAggregate?> GetByIdAsync(TKey aggregateId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(aggregateId);

		var aggregate = _aggregateFactory(aggregateId);
		var aggregateType = RefuseForeignStreamCategory(aggregate, "the registered factory");
		var stringId = StreamId(aggregate);

		// Try to load from snapshot first
		var snapshotVersion = -1L;
		if (_snapshotManager is not null)
		{
			var snapshot = await _snapshotManager.GetLatestSnapshotAsync(stringId, aggregateType, cancellationToken)
				.ConfigureAwait(false);
			// A snapshot is discarded when the stream beneath it has been erased. Applying it would make the
			// load request only events above its own floor, and an erased stream's tombstoned rows all sit
			// below that floor -- so the erased sentinel would never return and the pre-erasure state would
			// be handed back as the aggregate.
			if (snapshot is not null
				&& !await MustDiscardSnapshotAsErasedAsync(stringId, aggregateType, cancellationToken)
					.ConfigureAwait(false))
			{
				snapshot = TryUpgradeSnapshot(snapshot, aggregateType);
				aggregate.LoadFromSnapshot(snapshot);
				snapshotVersion = snapshot.Version;

				// Track snapshot state for auto-snapshot decisions in SaveAsync
				TrackSnapshotState(stringId, new SnapshotTrackingState(snapshot.Version, snapshot.CreatedAt));
			}
		}

		// Load events after snapshot (or all events if no snapshot)
		// Note: snapshot.Version is the aggregate's version COUNT (e.g., 3 means 3 events committed) Event store uses 0-indexed versions
		// (events 0, 1, 2 for 3 events) LoadAsync filters Version > fromVersion, so we pass snapshotVersion - 1 to load events with Version
		// > (snapshotVersion - 1), i.e., Version >= snapshotVersion (0-indexed)
		var fromVersion = snapshotVersion > 0 ? snapshotVersion - 1 : snapshotVersion;
		var storedEvents = await _eventStore.LoadAsync(stringId, aggregateType, fromVersion, cancellationToken)
			.ConfigureAwait(false);

		if (storedEvents.Count == 0 && snapshotVersion == -1)
		{
			// Aggregate doesn't exist
			return null;
		}

		// The empty tail is the one case the version-hole guard below cannot see. Zero rows here is
		// genuinely ambiguous: either the snapshot sits at the head of the stream -- the normal, common
		// case -- or the stream stops BELOW the snapshot and the events that would account for the
		// snapshot's state are gone. The guard below needs a first event to compare against and has none,
		// so without this the second case rehydrates from the snapshot alone and returns an aggregate at a
		// version its own stream never reached.
		//
		// OPT-IN, off by default. The empty tail is also the ordinary state of a snapshot that is already
		// current, so verifying it costs a query on a healthy path. Hosts whose event store is trimmed by
		// something else opt in. Only a store that can answer cheaply is asked, and only here. A store
		// that does not provide the capability resolves to null here and behaves exactly as it did before
		// this probe existed.
		//
		// CORRECTION. This comment previously justified the default by claiming that "this framework never
		// removes events below a snapshot, so it cannot itself produce the damage". That is FALSE: erasure
		// tombstones event rows below a snapshot in place, and for this probe a tombstoned row is
		// observationally identical to a removed one, so the framework does produce the state through a
		// path it ships.
		//
		// AND THE PROBE BELOW DOES NOT DETECT THAT STATE, ON OR OFF. Its test is a TRUNCATION test --
		// maxVersion < snapshotVersion - 1 -- and erasure leaves Version untouched, so maxVersion still
		// reports the real stream maximum and the comparison is false. Enabling this flag therefore does
		// NOT protect a host against a snapshot that survives an erasure; treating it as though it did
		// would be a protection nobody has. The defect is this predicate, not the default, and the fix is
		// to ask whether the events below the snapshot are still READABLE rather than whether they are
		// still NUMBERED.
		if (_verifyStreamReachesSnapshot
			&& storedEvents.Count == 0
			&& snapshotVersion > 0
			&& _eventStore.GetService(typeof(IEventStoreVersionProbe)) is IEventStoreVersionProbe versionProbe)
		{
			var maxVersion = await versionProbe
				.GetMaxVersionAsync(stringId, aggregateType, cancellationToken)
				.ConfigureAwait(false);

			// snapshotVersion is an event COUNT, stream versions are zero-based, so a snapshot at count N is
			// accounted for by events through version N-1. A maximum below that is a truncated stream.
			if (maxVersion < snapshotVersion - 1)
			{
				_logger?.LogError(
					"Version hole detected for aggregate '{AggregateId}' ({AggregateType}): " +
					"snapshot at version {SnapshotVersion}, highest stored event version {MaxVersion}. " +
					"Refusing to reconstitute an aggregate with a version hole.",
					stringId, aggregateType, snapshotVersion, maxVersion);

				throw new InvalidOperationException(
					$"Version hole detected while rehydrating aggregate '{stringId}' ({aggregateType}): the snapshot " +
					$"is at version {snapshotVersion}, so the stream should reach version {snapshotVersion - 1}, but the " +
					$"highest stored event version is {maxVersion}. The events that account for the snapshot's state are " +
					$"missing, so rehydrating from the snapshot alone would produce an aggregate at a version its own " +
					$"stream never reached (a state that never legitimately existed). Refusing to return a corrupt " +
					$"aggregate; restore the missing events or rebuild the snapshot.");
			}
		}

		// Detect a version hole between the snapshot and the events that follow it and FAIL LOUD.
		// Events are loaded with Version >= snapshotVersion (LoadAsync filters Version > snapshotVersion - 1),
		// so the first event after the snapshot must be exactly at snapshotVersion for the history to be
		// contiguous. When the first available event is BEYOND snapshotVersion, the intervening versions are
		// missing: the snapshot's own version sits ahead of the events that would connect to it, so replaying
		// the loaded events onto the snapshot would reconstitute an aggregate with a version hole. That is a
		// silent data-integrity corruption (the returned aggregate would be in a state that never legitimately
		// existed), so refuse it -- mirroring the load-path refusals to skip an unresolvable/erased event or
		// apply a stale-schema snapshot -- rather than warning and proceeding.
		if (snapshotVersion > 0 && storedEvents.Count > 0 && storedEvents[0].Version > snapshotVersion)
		{
			_logger?.LogError(
				"Version hole detected for aggregate '{AggregateId}' ({AggregateType}): " +
				"snapshot at version {SnapshotVersion}, first available event at version {FirstEventVersion}. " +
				"Refusing to reconstitute an aggregate with a version hole.",
				stringId, aggregateType, snapshotVersion, storedEvents[0].Version);

			throw new InvalidOperationException(
				$"Version hole detected while rehydrating aggregate '{stringId}' ({aggregateType}): the snapshot " +
				$"is at version {snapshotVersion} but the first available event is at version {storedEvents[0].Version}, " +
				$"leaving versions {snapshotVersion} to {storedEvents[0].Version - 1} missing. Replaying the available " +
				$"events onto the snapshot would produce an aggregate with a version hole (a state that never legitimately " +
				$"existed). Refusing to return a corrupt aggregate; restore the missing events or rebuild the snapshot.");
		}

		// Deserialize, optionally upcast, and collect events for replay
		var eventsToApply = new List<HistoricEvent>(storedEvents.Count);
		foreach (var storedEvent in storedEvents)
		{
			// GDPR erasure: an erased stream is tombstoned in place with the closed,
			// framework-controlled ErasedEventMarker.EventType discriminator (its payload nulled/replaced).
			// Recognize the tombstone STRUCTURALLY — by the marker constant, checked positively and BEFORE
			// any deserialization attempt — and refuse the load with the defined, identifier-free exception.
			// This is never a "deserialize failed => assume erased" heuristic (which would mask genuine
			// corruption as erasure); strict no-skip is preserved for every other deserialization failure.
			// Nothing is returned: an empty aggregate would read as live, and null would read as never-existed.
			if (ErasedEventMarker.IsErased(storedEvent.EventType))
			{
				throw new ErasedStreamException();
			}

			// Do NOT silently skip a stored event during rehydration — skipping corrupts the
			// source-of-truth aggregate (it would replay an incomplete history into a wrong state).
			// Fail loud so the caller never receives a silently-truncated aggregate.
			var domainEvent = DeserializeEvent(storedEvent)
				?? throw new InvalidOperationException(
					$"Event '{storedEvent.EventId}' (type '{storedEvent.EventType}', version {storedEvent.Version}) " +
					$"deserialized to null while rehydrating aggregate '{stringId}' ({aggregateType}). Refusing to " +
					$"skip it and return a corrupt aggregate; ensure the event type is registered and resolvable.");

			// The store's version is authoritative and travels in the persistence envelope, never on the
			// event payload. Pair each event with its stream position so replay reconstructs the aggregate
			// from the envelope rather than trusting the payload to carry its own version.
			eventsToApply.Add(new HistoricEvent(domainEvent, storedEvent.Version));
		}

		// Use LoadFromHistory to properly replay events with version tracking
		aggregate.LoadFromHistory(eventsToApply);

		// A loaded aggregate participates in the same conditional-save contract as the instance
		// returned from SaveAsync. Derive its ETag after both snapshot and tail replay establish
		// the committed version; snapshot metadata or a factory-provided ETag is not authoritative.
		aggregate.ETag = $"{aggregate.AggregateType}:{StreamId(aggregate)}:v{aggregate.Version}";

		return aggregate;
	}

	/// <inheritdoc />
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
		Justification = "SaveAsync orchestrates event append, transactional outbox, fallback outbox, snapshots, and notifications -- coupling is inherent to the coordination role.")]
	public async Task<SaveResult> SaveAsync(TAggregate aggregate, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(aggregate);

		// THE CATEGORY IS CAPTURED FIRST, before any other guard reads it. The padding guard used to run
		// ahead of this and read the property itself, so a varying category was sampled TWICE before the
		// save began -- the padding guard judged one value and the category guard latched the next.
		// CAPTURED ONCE, then used for the rest of this save. The guard returns the authoritative category
		// and this call used to discard it, while the save went on to read aggregate.AggregateType afresh
		// at every point that needed it -- including the staging key, the captured save, and
		// EventDataEncoder.Encode, which is the storage address itself.
		//
		// That made the guard a SAMPLE rather than a check. For a type deriving the framework base the
		// category is an attribute lookup and cannot vary, so the reads agreed; for a type implementing
		// the contracts directly it is arbitrary consumer code, and a property that returned a different
		// value on a later read would have passed the guard and then supplied a different address to the
		// events. A check on a value that is read again is not a check on the value that gets used.
		var streamCategory = RefuseForeignStreamCategory(aggregate, "the instance passed to SaveAsync");
		RefusePaddedStreamKey(aggregate, streamCategory);
		var entryTenant = _tenantContext is null ? (TenantScope?)null : TenantScope.FromContext(_tenantContext);

		var rawEvents = aggregate.GetUncommittedEvents();
		if (rawEvents.Count == 0)
		{
			// Nothing was written, so there is no position for a reader to wait on. Null here says exactly
			// that -- it does not say the save failed.
			return new SaveResult(aggregate.Version, SessionToken: null, ProjectionFreshness.NotRequested);
		}

		// Snapshot the events before MarkEventsAsCommitted clears the aggregate's internal list.
		// The snapshot is used for event notification after commit.
		var uncommittedEvents = rawEvents.ToList();

		var stringId = StreamId(aggregate);

		PendingStageKey? pendingKey = entryTenant is { } tenant
			? new PendingStageKey(tenant, streamCategory, stringId) : null;
		var capturedSave = new CapturedSave(pendingKey, stringId, streamCategory, aggregate.Version,
			[.. uncommittedEvents.Select(static e => e.EventId)]);

		// Propagate CorrelationId/TenantId from current Activity into event metadata
		EnrichEventsWithActivityContext(uncommittedEvents);

		// Serialize every event before anything is written: a payload the serializer refuses must fail the
		// save while nothing has been appended or staged. The store persists these bytes exactly.
		var eventData = EventDataEncoder.Encode(uncommittedEvents, stringId, streamCategory);

		// Calculate expected version for optimistic concurrency: Version represents count of committed events (0 = none, 5 = five events
		// committed) Event store expects the max version of stored events (-1 = no events, 4 = five events with versions 0-4)
		// Formula: (committed event count) - 1 = max version
		var expectedVersion = aggregate.Version - 1;

		// Resolve effective staging strategy
		var strategy = ResolveEffectiveStagingStrategy();

		var eventualPublication = strategy == OutboxStagingStrategy.EventuallyConsistent && _outboxStore is not null
			&& uncommittedEvents.Any(static e => e is IIntegrationEvent);
		// The default strategy beside an outbox the repository cannot stage through resolves to Deferred. Saving
		// here would append the event and stage it nowhere, with nothing to say so; refuse before the append. A
		// repository that states Deferred itself has said it publishes integration events, and is not refused.
		if (OutboxRegisteredThatCannotBeStagedThrough
			&& _outboxStagingStrategy == OutboxStagingStrategy.Auto
			&& strategy == OutboxStagingStrategy.Deferred
			&& uncommittedEvents.Any(static e => e is IIntegrationEvent))
		{
			throw new InvalidOperationException(
				"This aggregate raised an integration event, and the registered outbox is a change-feed store " +
				"(Cosmos DB, DynamoDB or Firestore) that the event-sourced repository cannot stage through, so the " +
				"event would be saved and never staged. Nothing was saved. Set " +
				$"{nameof(EventSourcedRepositoryOptions)}.{nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy)} " +
				"to OutboxStagingStrategy.Deferred and publish integration events yourself, or to " +
				"OutboxStagingStrategy.Transactional with a transactional event store and outbox writer.");
		}

		var ordinaryPreparer = eventualPublication
			? _outboxStore!.GetService(typeof(IOutboxPreparer)) as IOutboxPreparer
				?? throw OutboxStoreCannotPrepare(_outboxStore)
			: null;
		if (eventualPublication && _tenantContext is null)
		{
			throw new InvalidOperationException("Eventually-consistent publication requires an explicit ITenantContext for retained recovery ownership.");
		}

		EnsureSaveUnchanged(aggregate, capturedSave, false, null);
		var pending = eventualPublication && pendingKey is { } key
			? ReservePendingStage(key, capturedSave.EventIds, expectedVersion) : null;
		try
		{
			var alreadyAppended = pending?.Appended == true;
			var willStage = (strategy == OutboxStagingStrategy.Transactional && _transactionalOutboxWriter is not null)
				|| (strategy == OutboxStagingStrategy.EventuallyConsistent && _outboxStore is not null);
			cancellationToken.ThrowIfCancellationRequested();
			// Capture all framed payloads before any append. A later codec failure must not
			// leave an eventually-consistent append committed without a recoverable message.
			if (pending is not null && pending.Submissions is null)
			{
				// The deadline is read from the repository's OWN TimeProvider, which is the same clock the
				// expiry check below uses. An earlier change derived it from the first event's OccurredAt
				// to make it recomputable by another process; that was REVERTED because DomainEvent stamps
				// OccurredAt from TimeProvider.System, so the deadline came from wall-clock time while
				// expiry was checked against the injected provider -- a clock-source split that silently
				// disabled admission expiry for any consumer supplying a TimeProvider.
				//
				// Recomputability is not needed: a reconciling sweeper does not have to match this
				// identity. The receipt and the message row are inserted in ONE SERIALIZABLE TRANSACTION,
				// with the receipt written second -- not one conditional write, which this said until the
				// distinction was found to matter. The implication is unchanged and is what the sweeper
				// relies on: they share a commit, so a
				// receipt existing means this message was accepted -- which makes Staged, AlreadyStaged
				// AND Conflict all mean "accepted" from a sweeper's seat. A sweeper presenting a fresh
				// deadline is always admissible (floor < E) and can treat Conflict as already handled.
				pending.AdmissionExpiresAt = _timeProvider.GetUtcNow() + _outboxAdmissionWindow;
			}
			var preparedMessages = pending?.Submissions is not null ? Array.Empty<OutboundMessage>()
				: willStage ? PrepareIntegrationMessages(uncommittedEvents, stringId, streamCategory)
				: Array.Empty<OutboundMessage>();
			if (pending is not null && pending.Submissions is null)
			{
				pending.Submissions = await PrepareOrdinarySubmissionsAsync(preparedMessages, ordinaryPreparer!,
					pendingKey!.Value.Tenant, pending.AdmissionExpiresAt, cancellationToken).ConfigureAwait(false);
			}
			cancellationToken.ThrowIfCancellationRequested();
			EnsureSaveUnchanged(aggregate, capturedSave, pending?.MayHaveCommitted == true, pending);

			// The session token: the global position of the LAST event this save writes, captured from whichever
			// append path runs. Null stays null when the store assigns no global ordering, or when a recognised
			// retry appended nothing because an earlier call already had.
			long? sessionToken = null;

			// Ask the store for the capability rather than testing its type: a decorated store -- telemetry,
			// tenant scoping, encryption, tiered storage -- does not itself implement ITransactionalEventStore
			// even when the store beneath it does, and a type test would silently drop us off the atomic path.
			if (TransactionalProjections?.Handles(streamCategory) == true)
			{
				if (strategy == OutboxStagingStrategy.Transactional && _transactionalOutboxWriter is null)
				{
					throw new InvalidOperationException("TransactionalInline with Transactional outbox staging requires an ITransactionalOutboxWriter.");
				}

				if (strategy == OutboxStagingStrategy.EventuallyConsistent && _outboxStore is not null)
				{
					throw new InvalidOperationException("TransactionalInline with integration outbox staging requires Transactional or Deferred staging.");
				}

				var result = await TransactionalProjections.AppendAsync(_eventStore, stringId, streamCategory,
					uncommittedEvents, eventData, expectedVersion,
					stored => DeserializeEvent(stored)
						?? throw new InvalidOperationException("Transactional projection history contains an erased event."),
					strategy == OutboxStagingStrategy.Transactional && _transactionalOutboxWriter is not null
						? async (transaction, token) =>
						{
							foreach (var message in preparedMessages)
							{
								EnsureSaveUnchanged(aggregate, capturedSave, false, pending);
								await _transactionalOutboxWriter.StageMessageAsync(message, transaction, token).ConfigureAwait(false);
							}
						}
						: null,
					cancellationToken).ConfigureAwait(false);
				EnsureSaveUnchanged(aggregate, capturedSave, result.Success || result.Outcome == AppendOutcome.Unknown, pending);
				ThrowIfAppendFailed(result, aggregate);
				sessionToken = result.LastEventPosition;
			}
			else if (strategy == OutboxStagingStrategy.Transactional
				&& _transactionalOutboxWriter is not null
				&& _eventStore.GetService(typeof(ITransactionalEventStore)) is ITransactionalEventStore txStore)
			{
				// Transactional: append events and stage outbox messages in a single atomic transaction.
				var txResult = await SaveWithTransactionalOutboxAsync(
						txStore, stringId, aggregate, eventData, preparedMessages, expectedVersion, capturedSave, cancellationToken)
					.ConfigureAwait(false);
				EnsureSaveUnchanged(aggregate, capturedSave, true, pending);

				// A recognised retry stages nothing new -- the original transaction already staged -- but the
				// notification below still runs from the LIVE payloads, so the guard belongs on this path too.
				sessionToken = txResult.LastEventPosition;

				if (txResult.Outcome == AppendOutcome.AlreadyCommitted)
				{
					await RefuseRepublicationIfErasedAsync(stringId, streamCategory, pendingKey, pending, cancellationToken)
						.ConfigureAwait(false);
				}
			}
			else
			{
				// Non-transactional path: append events first.
				// Retry after append: a prior attempt may have appended these exact events but then
				// failed during outbox staging, leaving a pending-stage breadcrumb. In that case re-appending
				// would raise a stale-version ConcurrencyException and orphan the appended events — so skip the
				// re-append and go straight to re-staging the SAME events.
				// The two ways this call can be a RECOGNISED RETRY rather than a fresh append: the in-memory
				// breadcrumb above, and the store recognising its own durable rows by identity. Both mean the
				// events were written by an EARLIER call, so present no longer implies retrievable.
				var recognisedRetry = alreadyAppended;

				// RECOVER THE TOKEN the earlier attempt produced. The append is deliberately skipped below,
				// so this is the only place the position can come from on a recovery -- and without it a
				// successful recovery reported no token at all.
				if (alreadyAppended)
				{
					sessionToken = pending!.LastEventPosition;
				}

				if (!alreadyAppended)
				{
					var priorUncertainty = pending?.MayHaveCommitted == true;
					if (pending is not null && (pending.AppendAdmissionClosed || _timeProvider.GetUtcNow() >= pending.AdmissionExpiresAt))
					{
						pending.AppendAdmissionClosed = true;
						if (priorUncertainty)
						{
							throw new AppendOutcomeUnknownException("The original outbox admission window expired before append reconciliation. Preserve the unresolved operation; an append-capable retry is unsafe.");
						}
						throw new InvalidOperationException("The outbox admission window expired before append. No events were appended by this attempt.");
					}
					EnsureSaveUnchanged(aggregate, capturedSave, priorUncertainty, pending);
					if (pending is not null) { pending.MayHaveCommitted = true; }
					var result = await _eventStore.AppendAsync(
						stringId,
						streamCategory,
						eventData,
						expectedVersion,
						cancellationToken).ConfigureAwait(false);

					if (pending is not null && !result.Success && result.Outcome != AppendOutcome.Unknown)
					{
						// Rejection of this attempt does not resolve an earlier unknown attempt.
						pending.MayHaveCommitted = priorUncertainty;
					}
					EnsureSaveUnchanged(aggregate, capturedSave, result.Success || result.Outcome == AppendOutcome.Unknown || priorUncertainty, pending);
					if (priorUncertainty && !result.Success)
					{
						throw new AppendOutcomeUnknownException("This retry did not reconcile the earlier uncertain append. Preserve the original operation.");
					}
					ThrowIfAppendFailed(result, aggregate);

					sessionToken = result.LastEventPosition;

					recognisedRetry = result.Outcome == AppendOutcome.AlreadyCommitted;

					if (pending is not null)
					{
						pending.LastEventPosition = sessionToken;
						pending.Appended = true;
					}

				}

				if (recognisedRetry)
				{
					await RefuseRepublicationIfErasedAsync(stringId, streamCategory, pendingKey, pending, cancellationToken)
						.ConfigureAwait(false);
				}

				// Eventually-consistent: stage integration events after successful append.
				if (strategy == OutboxStagingStrategy.EventuallyConsistent && _outboxStore is not null)
				{
					EnsureSaveUnchanged(aggregate, capturedSave, true, pending);
					await StageIntegrationEventsAsync(
						aggregate, capturedSave, pending, cancellationToken).ConfigureAwait(false);

				}

				// Deferred: no staging here; events are picked up later by a background service.
			}

			EnsureSaveUnchanged(aggregate, capturedSave, true, pending);
			aggregate.MarkEventsAsCommitted();
			RemovePendingStage(pendingKey, pending);

			// Update ETag to reflect the new version
			// Format: "{AggregateType}:{Id}:v{Version}" provides deterministic, version-linked ETags
			aggregate.ETag = $"{streamCategory}:{StreamId(aggregate)}:v{aggregate.Version}";

			// Notify the registered event notification handlers.
			// Events are already committed -- the broker handles failure per the configured policy.
			// When no broker is registered in DI, this is a no-op (zero behavioral change).
			// NotRequested until a broker says otherwise: no broker, or no Inline projection, means no wait was
			// ever asked for -- which is a different answer from a wait that was asked for and did not finish.
			var completion = new ProjectionCompletion(ProjectionFreshness.NotRequested);
			if (_eventNotificationBroker is not null)
			{
				var context = new EventNotificationContext(
					stringId,
					streamCategory,
					aggregate.Version,
					_timeProvider.GetUtcNow(), GlobalPosition: sessionToken);

				// No token passed, and none accepted: the events above are already durable, so the caller's
				// cancellation can no longer undo anything here -- it can only leave the read model behind
				// while reporting the durable save as failed. The broker bounds this phase on its own clock.
				completion = await _eventNotificationBroker.NotifyAsync(uncommittedEvents, context)
					.ConfigureAwait(false);
			}

			// One snapshot decision per save. The strategy is asked first; when it decides to snapshot, the
			// auto-snapshot thresholds below are not also evaluated, so one save never writes two snapshots.
			var strategyDecidedToSnapshot = false;

			// Check if we should create a snapshot (failure must not propagate as save failure)
			if (_snapshotManager is not null && _snapshotStrategy is not null)
			{
				try
				{
					if (_snapshotStrategy.ShouldCreateSnapshot(aggregate))
					{
						strategyDecidedToSnapshot = true;
						var snapshot = await _snapshotManager.CreateSnapshotAsync(aggregate, cancellationToken)
							.ConfigureAwait(false);
						await _snapshotManager.SaveSnapshotAsync(stringId, snapshot, cancellationToken)
							.ConfigureAwait(false);

						// Update tracked state after successful snapshot
						TrackSnapshotState(stringId, new SnapshotTrackingState(aggregate.Version, _timeProvider.GetUtcNow()));
					}
				}
				// Catches OperationCanceledException deliberately, and the exclusion must not be restored. The
				// events are already durable here, so a cancellation during snapshotting cannot undo anything --
				// it can only report a durable save as failed, which is the one outcome this phase must never
				// produce. The token is still passed so a caller who gives up stops paying for derived work it no
				// longer wants; abandoning the snapshot is free, because the next save rebuilds it.
				catch (Exception ex)
				{
					try
					{
						_logger?.LogWarning(
							ex,
							"Snapshot creation failed after successful save for aggregate '{AggregateId}'. " +
							"The aggregate was saved correctly; snapshot will be retried on next save.",
							stringId);
					}
					catch (Exception)
					{
						// Diagnostic sinks are optional too; do not revoke the committed save or recurse into logging.
					}
				}
			}

			// Auto-snapshot check: evaluate configured thresholds (best-effort, failure must not fail save)
			if (_autoSnapshotOptions is not null && _snapshotManager is not null && !strategyDecidedToSnapshot)
			{
				try
				{
					var autoOptions = _autoSnapshotOptions.Get(streamCategory);

					// Skip evaluation when no thresholds are configured (zero overhead)
					if (autoOptions.EventCountThreshold is not null
						|| autoOptions.TimeThreshold is not null
						|| autoOptions.VersionThreshold is not null
						|| autoOptions.CustomPolicy is not null)
					{
						var tracked = _snapshotTracking.GetValueOrDefault(stringId);
						var lastVersion = tracked.Version > 0 ? (long?)tracked.Version : null;
						var lastTimestamp = tracked.Timestamp != default ? (DateTimeOffset?)tracked.Timestamp : null;
						// Keep the stream's full version range when evaluating consumer policies.
						var eventsSinceSnapshot = checked(aggregate.Version - (lastVersion ?? 0));
						var decisionContext = new SnapshotDecisionContext(
							stringId,
							streamCategory,
							aggregate.Version,
							lastVersion,
							lastTimestamp,
							eventsSinceSnapshot);

						AutoSnapshotMetrics.RecordEvaluated();

						if (AutoSnapshotPolicy.ShouldSnapshot(autoOptions, decisionContext, _timeProvider))
						{
							var snapshot = await _snapshotManager.CreateSnapshotAsync(aggregate, cancellationToken)
								.ConfigureAwait(false);
							await _snapshotManager.SaveSnapshotAsync(stringId, snapshot, cancellationToken)
								.ConfigureAwait(false);

							// Update tracked state after successful auto-snapshot
							TrackSnapshotState(stringId, new SnapshotTrackingState(aggregate.Version, _timeProvider.GetUtcNow()));

							AutoSnapshotMetrics.RecordCreated();
						}
					}
				}
				// Catches OperationCanceledException for the same reason as the strategy-driven snapshot
				// above: after the commit, cancellation can only turn a durable save into a reported
				// failure.
				catch (Exception ex)
				{
					try
					{
						AutoSnapshotMetrics.RecordFailed();

						_logger?.LogWarning(
							ex,
							"Auto-snapshot failed for aggregate '{AggregateId}' at version {Version}. " +
							"The aggregate was saved correctly; snapshot will be retried on next save.",
							stringId,
							aggregate.Version);
					}
					catch (Exception)
					{
						// A failing metric listener or logger cannot change the already durable outcome.
					}
				}
			}

			// Snapshots above are best-effort and deliberately cannot fail the save, so the token is reported
			// regardless of how they went: it describes the durable events, not the derived copies.
			return new SaveResult(aggregate.Version, sessionToken, completion.Freshness) { Attestation = completion.Attestation };
		}
		finally
		{
			ReleasePendingStage(pendingKey, pending);
		}
	}

	/// <inheritdoc />
	public async Task<SaveResult> SaveAsync(TAggregate aggregate, string? expectedETag, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(aggregate);

		// Validate ETag if provided
		if (expectedETag is not null && aggregate.ETag != expectedETag)
		{
			throw new ConcurrencyException(
				StreamId(aggregate),
				aggregate.AggregateType,
				expectedETag,
				aggregate.ETag ?? string.Empty);
		}

		return await SaveAsync(aggregate, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<bool> ExistsAsync(TKey aggregateId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(aggregateId);

		var aggregate = _aggregateFactory(aggregateId);
		_ = RefuseForeignStreamCategory(aggregate, "the registered factory");
		var stringId = StreamId(aggregate);

		// A store that can report the stream's highest version answers without loading the stream.
		if (_eventStore.GetService(typeof(IEventStoreVersionProbe)) is IEventStoreVersionProbe versionProbe)
		{
			return await versionProbe.GetMaxVersionAsync(stringId, aggregate.AggregateType, cancellationToken)
				.ConfigureAwait(false) >= 0;
		}

		var events = await _eventStore.LoadAsync(stringId, aggregate.AggregateType, cancellationToken)
			.ConfigureAwait(false);

		return events.Count > 0;
	}

	/// <summary>
	/// The stream key the aggregate itself declares: <see cref="Domain.Model.IAggregateRoot.Id"/>, which
	/// <see cref="Domain.Model.AggregateRoot{TKey}"/> formats with the invariant culture. Never the key's
	/// default <see cref="object.ToString"/>.
	/// </summary>
	private static string StreamId(TAggregate aggregate)
	{
		var id = ((Domain.Model.IAggregateRoot)aggregate).Id;

		// NOT the place for the padded-identifier refusal: StreamId serves the READ path too, and a
		// padded key already in the store is not ours to invalidate. The refusal belongs to the write
		// operation, which is what mints identity — see SaveAsync.
		//
		// Refused here, by name: left to the store, an empty identifier fails an argument check on a parameter the
		// caller never passed empty, which says nothing about the factory that dropped the key.
		return !string.IsNullOrWhiteSpace(id)
			? id
			: throw new InvalidOperationException(
				$"The {typeof(TAggregate).Name} aggregate has no identifier. The repository addresses a stream by the " +
				"aggregate's own Id, so the factory passed to AddRepository must construct the aggregate with the key " +
				$"it is given, for example AddRepository<{typeof(TAggregate).Name}>(id => new {typeof(TAggregate).Name}(id)), " +
				"and a new aggregate must have its identifier before it is saved.");
	}

	/// <summary>
	/// Refuses a padded stream key before a write mints identity with it, judging the category this
	/// operation has already captured.
	/// </summary>
	/// <param name="aggregate">The aggregate whose key is checked.</param>
	/// <param name="streamCategory">The category captured for this operation.</param>
	/// <remarks>
	/// <para>
	/// Applied to the WRITE path only, and that asymmetry is the contract rather than an oversight. An
	/// append CREATES identity, so it owes canonicality: exactly one byte sequence addresses a given
	/// stream, or a padded key mints a second stream nobody intended. A load RESOLVES identity that
	/// already exists, and a padded key already in a consumer's store is not ours to invalidate —
	/// guarding the read path would make their own history unreachable through the API.
	/// </para>
	/// <para>
	/// SQL comparison pads the shorter operand, so <c>order-1 </c> and <c>order-1</c> are one value to a
	/// bare equality and two values to the shipped key, which carries a persisted byte length beside each
	/// key column. Trimming here would silently merge the caller's stream with another's, so the value is
	/// refused and the caller is told. <c>IsNullOrWhiteSpace</c> does not catch this: it rejects a value
	/// made only of whitespace, never one that merely ends in a space.
	/// </para>
	/// <para>
	/// The category is a PARAMETER rather than read from the aggregate, and that is the point: this guard
	/// used to read the property itself, so it sampled one value while the category guard sampled another
	/// and the save used a third. A check on a value that is read again is not a check on the value that
	/// gets used.
	/// </para>
	/// </remarks>
	private static void RefusePaddedStreamKey(TAggregate aggregate, string streamCategory)
	{
		StreamIdentity.ThrowIfSurroundingWhitespace(
			((Domain.Model.IAggregateRoot)aggregate).Id, "aggregateId");
		StreamIdentity.ThrowIfSurroundingWhitespace(streamCategory, "aggregateType");
	}

	/// <summary>
	/// Refuses an instance whose category is not the one this repository addresses.
	/// </summary>
	/// <param name="aggregate">The instance entering or leaving the repository.</param>
	/// <param name="origin">Where the instance came from, named in the message.</param>
	/// <remarks>
	/// A repository addresses the category of the type it was registered for. An instance reporting another
	/// one -- a subclass declaring its own, or a factory returning a subtype -- would have its events
	/// written under a category this repository's own reads never address. That loss is not recoverable by
	/// retrying: the key reads as empty forever while the events exist under the other name. Refusing at
	/// the call that causes it is the only outcome a caller can act on.
	/// </remarks>
	private string RefuseForeignStreamCategory(TAggregate aggregate, string origin)
	{
		var reported = aggregate.AggregateType;
		var expected = _streamCategory ?? LatchCategory(reported);

		if (string.Equals(reported, expected, StringComparison.Ordinal))
		{
			// Returned rather than discarded, so a caller needing the category takes the authoritative one
			// from the guard that just validated it instead of re-reading a nullable field.
			return expected;
		}

		var source = _streamCategory is null
			? "was established by the first instance this repository saw"
			: $"is declared on '{typeof(TAggregate).Name}'";

		// THE REMEDY DEPENDS ON WHICH MISTAKE THIS IS, and naming the wrong one sends the caller to debug
		// the wrong thing. A DIFFERENT type reporting a different category is a subtype or a registration
		// mistake. The SAME type reporting a different category cannot be either: the category is then a
		// function of something that varies between instances, and the key is the thing it is usually a
		// function of -- returning a per-key category so each aggregate gets "its own stream" is the most
		// likely wrong implementation and the one a subtype-shaped message would hide.
		var remedy = aggregate.GetType() == typeof(TAggregate)
			? $"'{typeof(TAggregate).Name}' is the type this repository was registered for, so this is not "
				+ "a subtype or registration mistake: the category is varying between instances of one "
				+ "type. It must be a constant of the type -- most often this is a category derived from "
				+ "the aggregate's own key, which is unnecessary because a stream is already addressed by "
				+ "the category TOGETHER WITH the key, and harmful because it routes one aggregate's "
				+ "history across several categories."
			: $"Register a repository for '{aggregate.GetType().Name}' and use that one, or remove the "
				+ "stream name declared on it so it shares its base's category.";

		throw new InvalidOperationException(
			$"This repository addresses the stream category '{expected}', which {source}, but {origin} "
			+ $"reports '{reported}' (type '{aggregate.GetType().Name}'). A repository reads and writes one "
			+ $"category, so proceeding would store events under '{reported}' that no read through this "
			+ $"repository would ever address. {remedy}");
	}

	/// <summary>
	/// Latches the category of a type that supplies its own, so later instances are held to it.
	/// </summary>
	/// <param name="reported">The category the first instance reports.</param>
	/// <returns>The latched category.</returns>
	/// <remarks>
	/// Only reached for a type implementing the aggregate contracts directly, where the category is not
	/// knowable from the type. Latching keeps the one-repository-one-category invariant for those without
	/// demanding an attribute they do not use. It is written once under a lock, because two threads racing
	/// the repository's first operation would otherwise each latch their own value and each conclude it was
	/// the category -- which is the divergence this guard exists to refuse, arriving by a different route.
	/// </remarks>
	private string LatchCategory(string reported)
	{
		lock (_latchGate)
		{
			if (_latchedCategory is null)
			{
				// VALIDATED BEFORE IT IS LATCHED, and this is the half that was missing. A direct
				// implementor's category is a plain interface implementation that nothing checks: the
				// attribute's validation never runs for it, and the only other guard on the value refuses
				// a whitespace-surrounded string while passing "", "   " and null by documented design.
				//
				// Unvalidated here is worse than unvalidated on the old overridable property, because the
				// latch burns the FIRST instance's value in as this repository's storage address for every
				// later operation -- including operations on instances that would have reported something
				// valid. And a latched null is the silent case: the divergence check is a string
				// comparison, and two instances both reporting null compare as AGREEING.
				StreamNameAttribute.ThrowIfNotAddressable(reported, nameof(IAggregateSnapshotSupport.AggregateType));
				_latchedCategory = reported;
			}

			return _latchedCategory;
		}
	}

	/// <summary>
	/// Enriches uncommitted events with CorrelationId and TenantId from the current Activity context.
	/// </summary>
	/// <remarks>
	/// Only sets metadata keys that are not already present, preserving explicitly set values.
	/// Keys follow transport header conventions: <c>correlation-id</c>, <c>tenant-id</c>.
	/// </remarks>
	private static void EnrichEventsWithActivityContext(IReadOnlyList<IDomainEvent> events)
	{
		var activity = Activity.Current;
		if (activity is null)
		{
			return;
		}

		var correlationId = activity.TraceId.ToString();
		string? tenantId = null;

		// Check Activity tags for tenant-id (set by middleware or upstream services)
		foreach (var tag in activity.Tags)
		{
			if (string.Equals(tag.Key, OutboxHeaderNames.TenantId, StringComparison.Ordinal)
				|| string.Equals(tag.Key, "tenant.id", StringComparison.Ordinal))
			{
				tenantId = tag.Value;
				break;
			}
		}

		foreach (var @event in events)
		{
			if (@event.Metadata is null)
			{
				continue;
			}

			if (!@event.Metadata.ContainsKey(OutboxHeaderNames.CorrelationId))
			{
				@event.Metadata[OutboxHeaderNames.CorrelationId] = correlationId;
			}

			if (tenantId is not null && !@event.Metadata.ContainsKey(OutboxHeaderNames.TenantId))
			{
				@event.Metadata[OutboxHeaderNames.TenantId] = tenantId;
			}
		}
	}

	/// <summary>
	/// Deserializes a stored event to a domain event.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private IDomainEvent? DeserializeEvent(StoredEvent storedEvent)
	{
		// Only explicit erasure permits omission. A missing archived payload must fail the load.
		if (ErasedEventMarker.IsErased(storedEvent.EventType))
		{
			return null;
		}

		try
		{
			return _eventResolver.Resolve(storedEvent);
		}
		catch (Exception ex) when (ex is JsonException or TypeLoadException or InvalidOperationException)
		{
			// Rehydration must NOT swallow a deserialization failure into a skipped event — that
			// corrupts the source-of-truth aggregate. Surface the failure (preserving the cause) so
			// the load fails loud rather than returning a silently-incomplete aggregate.
			_logger?.LogError(
				ex,
				"Failed to deserialize event type '{EventType}' for aggregate '{AggregateId}' at version {Version} " +
				"during rehydration. Failing the load rather than skipping the event.",
				storedEvent.EventType,
				storedEvent.AggregateId,
				storedEvent.Version);

			throw new InvalidOperationException(
				$"Failed to deserialize event '{storedEvent.EventId}' (type '{storedEvent.EventType}', " +
				$"version {storedEvent.Version}) for aggregate '{storedEvent.AggregateId}' during rehydration. " +
				$"Refusing to skip it and return a corrupt aggregate.",
				ex);
		}
	}

	/// <summary>
	/// Reads a snapshot schema version from a metadata value. A store that round-trips metadata through
	/// JSON hands the stamped <see cref="int"/> back as a <see cref="JsonElement"/>, a <see cref="long"/>
	/// or a string, so each of those is accepted; anything else is treated as absent.
	/// </summary>
	private static int? ReadSchemaVersion(object? value) => value switch
	{
		int version => version,
		long version when version is >= int.MinValue and <= int.MaxValue => (int)version,
		JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var version) => version,
		JsonElement { ValueKind: JsonValueKind.String } element => ReadSchemaVersion(element.GetString()),
		string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) => version,
		_ => null,
	};

	/// <summary>
	/// Attempts to upgrade snapshot data if auto-upgrading is enabled and the version differs.
	/// </summary>
	/// <remarks>
	/// Fail-closed: when auto-snapshot-upgrade is enabled, the stored snapshot's schema version
	/// differs from the target, and no upgrader path exists, this throws an
	/// <see cref="InvalidOperationException"/> rather than returning the stale snapshot -- applying a
	/// snapshot from an unsupported schema would silently corrupt the rehydrated aggregate.
	/// </remarks>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Domain.Model.ISnapshot TryUpgradeSnapshot(Domain.Model.ISnapshot snapshot, string aggregateType)
	{
		if (!_enableAutoSnapshotUpgrade || _snapshotVersionManager is null)
		{
			return snapshot;
		}

		// Get schema version from metadata (default: 1)
		var currentSchemaVersion = 1;
		if (snapshot.Metadata?.TryGetValue("SnapshotSchemaVersion", out var versionObj) == true
			&& ReadSchemaVersion(versionObj) is { } schemaVersion)
		{
			currentSchemaVersion = schemaVersion;
		}

		if (currentSchemaVersion == _targetSnapshotVersion)
		{
			return snapshot;
		}

		if (!_snapshotVersionManager.CanUpgrade(aggregateType, currentSchemaVersion, _targetSnapshotVersion))
		{
			// Fail-closed: auto-snapshot-upgrade is enabled and the stored snapshot's schema
			// version differs from the target, but no upgrader path is registered. Applying the stale
			// snapshot would rehydrate the aggregate from a schema the code no longer understands -- a
			// silent-corruption hazard. Refuse it loudly, mirroring the events-path refusal to skip an
			// unresolvable event during rehydration (see GetByIdAsync / DeserializeEvent throws), rather
			// than returning a stale-schema aggregate.
			throw new InvalidOperationException(
				$"Snapshot for aggregate '{snapshot.AggregateId}' ({aggregateType}) is at schema version " +
				$"{currentSchemaVersion} but the target snapshot schema version is {_targetSnapshotVersion}, " +
				$"and no upgrader path is registered while automatic snapshot upgrading is enabled. Refusing " +
				$"to apply the stale snapshot and return a corrupt aggregate; register a snapshot upgrader for " +
				$"this version range, or disable EnableAutoSnapshotUpgrade.");
		}

		var upgradedData = _snapshotVersionManager.UpgradeSnapshot(
			aggregateType, snapshot.Data.ToArray(), currentSchemaVersion, _targetSnapshotVersion);

		return new UpgradedSnapshot(snapshot, upgradedData, _targetSnapshotVersion);
	}

	/// <summary>
	/// Appends events and stages outbox messages within a single database transaction.
	/// </summary>
	private async Task<AppendResult> SaveWithTransactionalOutboxAsync(
		ITransactionalEventStore txStore,
		string aggregateId,
		TAggregate aggregate,
		IReadOnlyList<EventData> eventData,
		IReadOnlyList<OutboundMessage> preparedMessages,
		long expectedVersion,
		CapturedSave capturedSave,
		CancellationToken cancellationToken)
	{
		// Store-owned atomic unit of work: the event store opens and owns a single connection/transaction,
		// appends the events, invokes this stageOutbox callback on that same transaction, then commits.
		// Append and outbox staging therefore share one transaction — neither can persist without the other.
		var result = await txStore.AppendWithOutboxStagingAsync(
			aggregateId,
			aggregate.AggregateType,
			eventData,
			expectedVersion,
			async (transaction, ct) =>
			{
				foreach (var message in preparedMessages)
				{
					EnsureSaveUnchanged(aggregate, capturedSave, false, null);
					await _transactionalOutboxWriter!.StageMessageAsync(message, transaction, ct)
						.ConfigureAwait(false);
				}
			},
			cancellationToken).ConfigureAwait(false);

		ThrowIfAppendFailed(result, aggregate);

		return result;
	}

	/// <summary>
	/// Answers whether a snapshot that was loaded must be discarded because the aggregate's event stream
	/// has been erased.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The shape.</b> A snapshot save already in flight when an erasure runs can land after the erasure
	/// destroyed the snapshot, creating one again from a pre-erasure payload. Hydration then reads a
	/// snapshot at count N and requests only events above N-1, while an erased stream's tombstoned rows all
	/// sit below that floor — so no row loads, the tombstone is never seen, and the subject's full
	/// pre-erasure state is returned as a legitimate aggregate. The erasure reports success and no probe,
	/// log or metric records it. Resurrection cannot be made impossible without quiescing writers, so it is
	/// made harmless here instead: the read path is the one participant that is not racing.
	/// </para>
	/// <para>
	/// <b>A snapshot having been loaded is the whole trigger.</b> This is deliberately not also conditioned
	/// on the loaded event tail being empty. After a resurrection a caller can load, mutate and append, so
	/// the tail becomes non-empty and a tail-conditioned check would stop firing — serving pre-erasure state
	/// with newer events replayed on top of it.
	/// </para>
	/// <para>
	/// <b>A failure to answer discards the snapshot; it does not fail the load.</b> This probe sits on the
	/// hydration path, so it can throw. The event stream is the record and a full replay is the authority a
	/// snapshot only optimises over, so discarding costs exactly what hydration costs for an aggregate that
	/// has no snapshot. It is logged at warning rather than swallowed: "a full replay ran because erasure
	/// could not be established" is operationally meaningful.
	/// </para>
	/// <para>
	/// <b>An absent capability is a sound negative, not a gap.</b> An erasure can only be performed through
	/// <see cref="IEventStoreErasure"/> on this same store chain, so a store that does not present the
	/// capability cannot have been erased through it and pays nothing. A host that has configured erasure
	/// pays for erasure correctness. The capability is asked of the store rather than inferred from its
	/// type, because a decorator answers on behalf of the store it wraps while a type test would report the
	/// decorator.
	/// </para>
	/// </remarks>
	/// <param name="aggregateId"> The aggregate identifier. </param>
	/// <param name="aggregateType"> The aggregate type name. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns>
	/// <see langword="true"/> when the stream is erased, or when erasure could not be established, and the
	/// snapshot must therefore not be applied; otherwise <see langword="false"/>.
	/// </returns>
	private async Task<bool> MustDiscardSnapshotAsErasedAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		if (_eventStore.GetService(typeof(IEventStoreErasure)) is not IEventStoreErasure erasure)
		{
			return false;
		}

		try
		{
			return await erasure.IsErasedAsync(aggregateId, aggregateType, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger?.LogWarning(
				ex,
				"Could not establish whether aggregate '{AggregateId}' ({AggregateType}) has been erased. " +
				"Discarding its snapshot and rehydrating from the full event stream.",
				aggregateId,
				aggregateType);

			return true;
		}
	}

	/// <summary>
	/// Refuses to republish an erased stream's payloads, on the recognised-retry path only.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The shape.</b> An append commits, its acknowledgement is lost, an erasure tombstones those
	/// events, and this caller — still holding the aggregate the payloads came from — retries. The store
	/// answers <see cref="AppendOutcome.AlreadyCommitted"/>, correctly: the append did commit, and erasure
	/// rewrites existing rows rather than removing them, so the identity probe still finds them. What has
	/// stopped being true is that present implies retrievable. Staging and notifying from here would push
	/// the erased subject's own payloads to the outbox and to its notification handlers AFTER the erasure
	/// certificate was issued, and nothing downstream would ever learn.
	/// </para>
	/// <para>
	/// <b>Cost on the ordinary path is zero.</b> This runs only when the append was recognised rather than
	/// written — the store's identity probe fired, or the in-memory staging breadcrumb matched — which is
	/// itself a failure-path outcome. A fresh append never reaches here and never pays a round trip.
	/// </para>
	/// <para>
	/// <b>An absent capability is a sound negative, not a gap.</b> The erasure that would create this
	/// hazard can only be performed through <see cref="IEventStoreErasure"/> on this same store chain, so
	/// a store that does not present the capability cannot have been erased through it. The probe asks the
	/// store for the capability rather than testing its type, because a decorator answers on behalf of the
	/// store it wraps while a type test would report the decorator.
	/// </para>
	/// </remarks>
	private async Task RefuseRepublicationIfErasedAsync(
		string aggregateId,
		string aggregateType,
		PendingStageKey? pendingKey,
		PendingOutboxStage? pending,
		CancellationToken cancellationToken)
	{
		if (_eventStore.GetService(typeof(IEventStoreErasure)) is not IEventStoreErasure erasure)
		{
			return;
		}

		var erased = await erasure.IsErasedAsync(aggregateId, aggregateType, cancellationToken)
			.ConfigureAwait(false);

		if (!erased)
		{
			return;
		}

		// Drop the breadcrumb. Leaving it would keep sending every later retry of this aggregate down the
		// recognised-retry path holding the same live payloads, which is the state we are refusing.
		RemovePendingStage(pendingKey, pending);

		// No identifier, no payload, and no log line. The exception TYPE is the whole signal — a caller
		// that needs to know catches it — because the message and any log built from it are surfaces the
		// erased subject must not reach.
		throw new ErasedStreamRepublicationException();
	}

	/// <summary>
	/// Resolves the effective outbox staging strategy based on configuration and available infrastructure.
	/// </summary>
	private OutboxStagingStrategy ResolveEffectiveStagingStrategy() =>
		OutboxStagingResolution.Resolve(
			_outboxStagingStrategy,
			hasTransactionalPair: _outboxStagingStrategy == OutboxStagingStrategy.Auto
				&& _transactionalOutboxWriter is not null
				&& _eventStore.GetService(typeof(ITransactionalEventStore)) is ITransactionalEventStore,
			hasOutboxStore: _outboxStore is not null);

	/// <summary>
	/// Stages integration events to the outbox without transaction atomicity (eventually-consistent fallback).
	/// </summary>
	private async Task StageIntegrationEventsAsync(
		TAggregate aggregate,
		CapturedSave capturedSave,
		PendingOutboxStage? pending,
		CancellationToken cancellationToken)
	{
		if (pending is null) { return; } // No integration events in this save.
		var submissions = pending.Submissions!;
		while (pending.AcceptedCount < submissions.Count)
		{
			EnsureSaveUnchanged(aggregate, capturedSave, true, pending);
			OutboxStageResult result;
			try
			{
				result = await submissions[pending.AcceptedCount].StageAsync(cancellationToken).ConfigureAwait(false);
			}
			// CANCELLATION IS THE ONE SHAPE A CALLER CANNOT RECOVER FROM, and it is the only one wrapped
			// here. The events are already durable at this point, and the three failure shapes are not
			// equivalent from the caller's seat:
			//
			//   a timeout or a connection fault  -- convention says retry, and retrying IS correct here:
			//                                       the retained breadcrumb re-stages the same prepared
			//                                       handles, so the cause type is diagnostic and the
			//                                       preserved operation is the remedy;
			//   ObjectDisposedException          -- names a programming error the caller must fix, and
			//                                       retrying cannot help, so the type is the answer;
			//   OperationCanceledException       -- the caller asked to stop and WILL NOT RETRY. It reads
			//                                       as "nothing happened", the append committed, and the
			//                                       message stays owed with nobody left intending to act.
			//
			// So only cancellation is converted. The breadcrumb is deliberately NOT quarantined: the
			// retry path is what resolves the operation, and the conversion changes only what a caller
			// who has stopped is told, so it can reconcile instead of assuming nothing was written.
			catch (OperationCanceledException ex)
			{
				throw new AppendOutcomeUnknownException(
					"The save was cancelled after its events were appended and before an integration message was staged. Preserve the original operation, its event identities and its fixed deadline, and reconcile before retrying or publishing effects.",
					ex);
			}

			if (result is not (OutboxStageResult.Staged or OutboxStageResult.AlreadyStaged))
			{
				throw new InvalidOperationException($"Prepared outbox submission remains unresolved ({result}). Preserve the original operation and its fixed deadline.");
			}
			// Retain acknowledged acceptance before any later callback or cancellation can fail.
			// Receipt expiry must not force an already accepted prefix to be attested again.
			pending.AcceptedCount++;
		}
	}

	// No event has been appended when this is thrown: the preparer is resolved before the append.
	private static InvalidOperationException OutboxStoreCannotPrepare(IOutboxStore store) => new(
		$"This aggregate raised an integration event, and the registered outbox store ({store.GetType().Name}) does not " +
		$"offer {nameof(IOutboxPreparer)}, which eventually-consistent publication stages through. Nothing was saved. " +
		"Use an outbox store that offers it, or OutboxStagingStrategy.Transactional with a transactional event store " +
		"and outbox writer, or OutboxStagingStrategy.Deferred and publish integration events yourself.");

	private static async Task<IReadOnlyList<IPreparedOutboxStage>> PrepareOrdinarySubmissionsAsync(
		IReadOnlyList<OutboundMessage> messages, IOutboxPreparer preparer, TenantScope tenant,
		DateTimeOffset deadline, CancellationToken cancellationToken)
	{
		var submissions = new List<IPreparedOutboxStage>(messages.Count);
		foreach (var message in messages)
		{
			if (message.TenantId is not null && !string.Equals(message.TenantId, tenant.TenantId, StringComparison.Ordinal))
			{
				throw new InvalidOperationException("Integration event tenant provenance differs from the captured repository tenant.");
			}
			message.TenantId = tenant.TenantId;
			message.Headers[OutboxHeaderNames.TenantId] = tenant.TenantId;
			var aggregateId = (string)message.Headers[OutboxHeaderNames.AggregateId];
			var aggregateType = (string)message.Headers[OutboxHeaderNames.AggregateType];
			message.PartitionKey = BuildStreamPartitionKey(tenant == TenantScope.Untenanted ? null : tenant.TenantId, aggregateType, aggregateId);
			var messageId = message.Id;
			var submission = await preparer.PrepareMessageAsync(message, deadline, cancellationToken).ConfigureAwait(false);
			if (!string.Equals(submission.MessageId, messageId, StringComparison.Ordinal)
				|| !string.Equals(submission.TenantId, tenant.TenantId, StringComparison.Ordinal)
				|| submission.AdmissionExpiresAt != deadline)
			{
				throw new InvalidOperationException("The selected outbox preparer returned different submission identity, tenant or deadline.");
			}
			submissions.Add(submission);
		}
		return submissions;
	}

	/// <summary>
	/// Prepares every integration message before appending any events.
	/// </summary>
	private IReadOnlyList<OutboundMessage> PrepareIntegrationMessages(
		IReadOnlyList<IDomainEvent> events, string aggregateId, string aggregateType)
	{
		List<OutboundMessage>? messages = null;
		foreach (var domainEvent in events)
		{
			if (domainEvent is not IIntegrationEvent)
			{
				continue;
			}

			if (_outboxPayloadSerializer is null)
			{
				// No event has been appended when this is thrown: every integration message is framed first.
				throw new InvalidOperationException(
					$"This aggregate raised an integration event ({domainEvent.GetType().Name}), and no " +
					$"{nameof(IPayloadSerializer)} is registered to frame it for the outbox. Nothing was saved. " +
					"Register one with services.AddPluggableSerializer(SerializerIds.SystemTextJson, " +
					"SystemTextJsonSerializer.Create(YourJsonContext.Default), setAsCurrent: true), or use " +
					"OutboxStagingStrategy.Deferred and publish integration events yourself.");
			}

			(messages ??= []).Add(CreateOutboundMessage(domainEvent, aggregateId, aggregateType));
		}

		return messages is null ? (OutboundMessage[])[] : messages;
	}

	// Delegates to the shared factory rather than building the message here. A reconciling sweeper
	// replaying an event read back from the event store must produce the SAME message, and it walks a
	// global stream of every aggregate type so it cannot reach a member of this generic type. One
	// construction path is what keeps the two from drifting; see IntegrationMessageFactory.
	private OutboundMessage CreateOutboundMessage(IDomainEvent @event, string aggregateId, string aggregateType) =>
		IntegrationMessageFactory.Create(@event, aggregateId, aggregateType, _outboxPayloadSerializer!, _timeProvider);

	/// <summary>
	/// Builds the outbox partition key for an aggregate's event stream.
	/// </summary>
	/// <remarks>
	/// Forwards to the shared factory so both staging call sites and any reconciling reader derive the
	/// same partition from the same code.
	/// </remarks>
	internal static string BuildStreamPartitionKey(string? tenantId, string aggregateType, string aggregateId) =>
		IntegrationMessageFactory.BuildStreamPartitionKey(tenantId, aggregateType, aggregateId);

	/// <summary>
	/// Throws appropriate exception if the append result indicates failure.
	/// </summary>
	private void ThrowIfAppendFailed(AppendResult result, TAggregate aggregate)
	{
		if (result.Success)
		{
			return;
		}

		if (result.Outcome == AppendOutcome.Unknown)
		{
			throw new AppendOutcomeUnknownException();
		}

		if (result.IsConcurrencyConflict)
		{
			throw new ConcurrencyException(
				string.Format(
					CultureInfo.CurrentCulture,
					SaveFailedFormat,
					aggregate.Id,
					result.ErrorMessage));
		}

		throw new ResourceException(
			string.Format(
				CultureInfo.CurrentCulture,
				SaveFailedFormat,
				aggregate.Id,
				result.ErrorMessage));
	}

	/// <summary>
	/// Wraps an existing snapshot with upgraded data bytes.
	/// </summary>
	private sealed class UpgradedSnapshot : Domain.Model.ISnapshot
	{
		private readonly Domain.Model.ISnapshot _original;
		private readonly byte[] _upgradedData;
		private readonly int _schemaVersion;

		public UpgradedSnapshot(Domain.Model.ISnapshot original, byte[] upgradedData, int schemaVersion)
		{
			_original = original;
			_upgradedData = upgradedData;
			_schemaVersion = schemaVersion;
		}

		public string SnapshotId => _original.SnapshotId;
		public string AggregateId => _original.AggregateId;
		public long Version => _original.Version;
		public DateTimeOffset CreatedAt => _original.CreatedAt;
		public ReadOnlyMemory<byte> Data => _upgradedData;
		public string AggregateType => _original.AggregateType;

		/// <summary>
		/// Forwards the wrapped snapshot's tenant. An upgraded snapshot that dropped this would strip
		/// the discriminator during schema upgrade, losing one tenant's snapshot to another.
		/// </summary>
		public string? TenantId => _original.TenantId;

		public IDictionary<string, object>? Metadata
		{
			get
			{
				// Defensive copy to avoid mutating the original snapshot's metadata dictionary
				var metadata = _original.Metadata is not null
					? new Dictionary<string, object>(_original.Metadata)
					: new Dictionary<string, object>();
				metadata["SnapshotSchemaVersion"] = _schemaVersion;
				return metadata;
			}
		}
	}
}

/// <summary>
/// Event-sourced repository implementation for aggregates with string keys. This is a convenience class that wraps
/// <see cref="EventSourcedRepository{TAggregate, TKey}" /> with a string key type.
/// </summary>
/// <typeparam name="TAggregate"> The aggregate type. </typeparam>
/// <remarks>
/// <para>
/// Use this class when your aggregates use string identifiers. For other key types, use
/// <see cref="EventSourcedRepository{TAggregate, TKey}" /> directly.
/// </para>
/// </remarks>
public class EventSourcedRepository<TAggregate> : EventSourcedRepository<TAggregate, string>,
	IEventSourcedRepository<TAggregate>
	where TAggregate : class, Domain.Model.IAggregateRoot<string>, Domain.Model.IAggregateSnapshotSupport
{
	/// <summary>
	/// Initializes a new instance of the <see cref="EventSourcedRepository{TAggregate}" /> class
	/// using the Options pattern for configuration.
	/// </summary>
	/// <param name="eventStore"> The event store for persistence. </param>
	/// <param name="eventSerializer"> The event serializer for deserialization. </param>
	/// <param name="aggregateFactory"> Factory function to create aggregate instances from a string key. </param>
	/// <param name="options"> Configuration options for the repository. </param>
	/// <param name="autoSnapshotOptions"> Optional auto-snapshot configuration for automatic snapshot creation after save. </param>
	/// <param name="upcastingPipeline"> Optional upcasting pipeline. When supplied, every loaded versioned event is upcast through it; supply it only when the host enables upcasting on replay, so the repository folds the same shape every other reader does. </param>
	/// <param name="snapshotManager"> Optional snapshot manager. </param>
	/// <param name="snapshotStrategy"> Optional snapshot strategy. </param>
	/// <param name="transactionalOutboxWriter"> Optional transactional outbox writer for staging integration events atomically with event appends. </param>
	/// <param name="outboxStore"> Optional outbox store for eventually-consistent staging when transactional writer is unavailable. </param>
	/// <param name="snapshotVersionManager"> Optional snapshot version manager for automatic snapshot upgrading. </param>
	/// <param name="eventNotificationBroker"> Optional broker for the post-commit notification handlers. </param>
	/// <param name="timeProvider"> Optional time provider for deterministic testing. </param>
	/// <param name="logger"> Optional logger for diagnostics. </param>
	/// <param name="outboxPayloadSerializer"> Framed messaging codec required when staging integration events. </param>
	/// <param name="tenantContext">The same tenant context used by the event store. Without it, cached retry append-skipping is disabled.</param>
	public EventSourcedRepository(
		IEventStore eventStore,
		IEventSerializer eventSerializer,
		Func<string, TAggregate> aggregateFactory,
		IOptions<EventSourcedRepositoryOptions> options,
		ITenantContext tenantContext,
		IOptionsMonitor<AutoSnapshotOptions>? autoSnapshotOptions = null,
		IUpcastingPipeline? upcastingPipeline = null,
		ISnapshotManager? snapshotManager = null,
		ISnapshotStrategy? snapshotStrategy = null,
		ITransactionalOutboxWriter? transactionalOutboxWriter = null,
		IOutboxStore? outboxStore = null,
		SnapshotVersionManager? snapshotVersionManager = null,
		IEventNotificationBroker? eventNotificationBroker = null,
		TimeProvider? timeProvider = null,
		ILogger<EventSourcedRepository<TAggregate, string>>? logger = null,
		IPayloadSerializer? outboxPayloadSerializer = null)
		: base(eventStore, eventSerializer, aggregateFactory, options, tenantContext, autoSnapshotOptions,
			upcastingPipeline, snapshotManager, snapshotStrategy, transactionalOutboxWriter,
			outboxStore, snapshotVersionManager, eventNotificationBroker, timeProvider, logger, outboxPayloadSerializer)
	{
	}
}
