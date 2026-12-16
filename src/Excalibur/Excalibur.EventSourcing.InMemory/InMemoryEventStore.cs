// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Buffers;
using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Observability;

namespace Excalibur.EventSourcing.InMemory;

/// <summary>
/// In-memory implementation of <see cref="IEventStore"/> for testing and development.
/// </summary>
/// <remarks>
/// <para>
/// Thread-safe implementation using concurrent collections and locks for atomic operations.
/// </para>
/// <para>
/// Streams are keyed by a composite of (Tenant, AggregateId, AggregateType), so two tenants can address
/// distinct aggregates under one aggregate id without colliding. In a single-tenant deployment the tenant
/// term is the reserved untenanted marker, so the key shape does not vary by deployment.
/// </para>
/// <para>
/// <b>Warning:</b> Not recommended for production use - data is lost on process restart.
/// This implementation is intended for:
/// <list type="bullet">
/// <item>Unit testing</item>
/// <item>Integration testing</item>
/// <item>Local development</item>
/// <item>Proof-of-concept implementations</item>
/// </list>
/// </para>
/// </remarks>
internal sealed class InMemoryEventStore: IEventStore, IEventStoreErasure, IEventStoreVersionProbe, IEventStoreStreamReader
{
	private readonly ConcurrentDictionary<(string TenantId, string AggregateId, string AggregateType), List<StoredEvent>> _events = new();
	private readonly ConcurrentDictionary<(string TenantId, string EventId), StoredEvent> _eventsById = new();
	private readonly Dictionary<(string TenantId, string FirstEventId), AppendReceipt> _appendReceipts = new();

	// Carries the allocated global positions, not just the version. A retry landing on AlreadyCommitted
	// must state the same positions the original append stated: a consumer testing their own
	// read-your-writes retry against this store would otherwise get no position to wait for, while a
	// relational store would give them one -- so their test would pass against the single implementation
	// that cannot exhibit the behaviour they are testing.
	private sealed record AppendReceipt(
		(string TenantId, string AggregateId, string AggregateType) Stream,
		string[] EventIds,
		long Version,
		long FirstPosition,
		long LastPosition);
	private readonly Lock _lock = new();
	private readonly ITenantContext _tenantContext;
	private long _position;

	/// <summary>
	/// Initializes a new instance of the <see cref="InMemoryEventStore"/> class.
	/// </summary>
	/// <param name="tenantContext">
	/// Resolves the tenant each operation addresses. Consulted per call rather than captured, because one
	/// registered store serves every caller and the tenant belongs to the operation. Its resolved value
	/// becomes part of the stream key, so two tenants writing distinct aggregates under one aggregate id
	/// do not collide.
	/// <para>
	/// Required, not optional. A caller that deliberately runs untenanted passes
	/// <see cref="UntenantedContext.Instance"/>, which names the reserved untenanted partition explicitly.
	/// Were the dependency omissible, "this host runs untenanted" and "the context was forgotten" would
	/// reach the store as the same state, and the two name different partitions -- so events written under
	/// one would stop being visible under the other with nothing raised.
	/// </para>
	/// </param>
	/// <exception cref="ArgumentNullException"><paramref name="tenantContext"/> is <see langword="null"/>.</exception>
	public InMemoryEventStore(ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
	}

	/// <summary>
	/// The tenant partition the current call addresses, re-resolved per call.
	/// </summary>
	/// <remarks>
	/// Re-read rather than captured because this store is registered once and serves every caller: the
	/// tenant is a property of the operation, not of the instance. <see cref="TenantScope.FromContext"/>
	/// fails closed when multi-tenancy is active but no tenant is resolved, so the store cannot reach a
	/// key with no tenant term in it, and yields the reserved untenanted marker in a single-tenant
	/// deployment.
	/// </remarks>
	private TenantScope CurrentTenantScope => TenantScope.FromContext(_tenantContext);

	/// <summary>
	/// Composes the stream key for the aggregate as addressed by the calling tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The tenant term is part of the key because an aggregate id is chosen by the writing application and
	/// is unique only within the tenant that issued it, so two tenants routinely address distinct
	/// aggregates under one id. Keyed on the pair alone, both resolve to a single stream: the second
	/// tenant's append lands in the first tenant's history and its load returns the first tenant's events.
	/// Nothing throws -- it is a cross-tenant read and write on the success path.
	/// </para>
	/// <para>
	/// The key is a tuple, not a delimited string, so it is injective by construction: an aggregate id
	/// containing the character a string form would join on cannot shift a term across the tuple boundary
	/// and collide with another tenant's stream.
	/// </para>
	/// </remarks>
	private (string TenantId, string AggregateId, string AggregateType) GetKey(string aggregateId, string aggregateType)
		=> (CurrentTenantScope.TenantId, aggregateId, aggregateType);

	/// <inheritdoc/>
	public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
 string aggregateId,
 string aggregateType,
 CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
 return LoadAsync(aggregateId, aggregateType, -1, cancellationToken);
	}

	/// <summary>
	/// Reads the global event stream in position order, across every aggregate and every tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Lives on the store rather than on the query type because the traversal has to observe the store's
	/// own locking discipline: the outer lock first, then each stream's list lock, in that order. Taking
	/// them the other way round against a concurrent append would deadlock, and that ordering is not
	/// something a separate type should have to know.
	/// </para>
	/// <para>
	/// Events are held per stream, so a global read scans the store while retaining only the earliest
	/// requested matches. Selection memory is bounded by the page size; scanning time still depends
	/// on the retained history. Only the selected events' payload buffers are copied for the caller.
	/// </para>
	/// </remarks>
	/// <param name="fromPosition">The exclusive lower position bound.</param>
	/// <param name="maxCount">The maximum number of events to return.</param>
	/// <param name="eventType">When supplied, only events of this type are returned.</param>
	internal IReadOnlyList<PositionedEvent> ReadGlobalStream(long fromPosition, int maxCount, string? eventType)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(maxCount);
		if (maxCount == 0) { return Array.Empty<PositionedEvent>(); }
		// Reverse priority keeps the latest selected position at the root, ready for eviction.
		// Grow from actual matches: an arbitrarily large requested limit must not allocate eagerly.
		var selected = new PriorityQueue<StoredEvent, long>(Comparer<long>.Create(static (left, right) => right.CompareTo(left)));

		lock (_lock)
		{
			// Values creates a snapshot of every stream. Enumerate entries to avoid that allocation.
			foreach (var entry in _events)
			{
				var stream = entry.Value;
				lock (stream)
				{
					foreach (var stored in stream)
					{
						// Every row this store holds was given its position by the append, so it is never absent.
						var position = stored.GlobalPosition!.Value;
						if (position > fromPosition
							&& (eventType is null || string.Equals(stored.EventType, eventType, StringComparison.Ordinal)))
						{
							if (selected.Count < maxCount)
							{
								selected.Enqueue(stored, position);
							}
							else
							{
								_ = selected.EnqueueDequeue(stored, position);
							}
						}
					}
				}
			}
		}

		// The max heap drains in descending order; fill backward to return ascending positions.
		var page = new PositionedEvent[selected.Count];
		for (var index = page.Length - 1; index >= 0; index--)
		{
			var row = DetachBuffers(selected.Dequeue());
			page[index] = new PositionedEvent(row.GlobalPosition!.Value, row);
		}

		return page;
	}

	// The record is immutable, but its byte arrays are not. Each read owns its buffers,
	// including tombstones, so consumers cannot alter persisted history or sibling reads.
	private static StoredEvent DetachBuffers(StoredEvent stored) => stored with
	{
		EventData = stored.EventData?.ToArray(),
		Metadata = stored.Metadata?.ToArray(),
	};

	/// <summary>
	/// Gets the highest global position allocated by this store, or 0 when nothing has been appended.
	/// </summary>
	/// <remarks>
	/// Read from the allocation counter rather than scanned from the events, which is exact here because
	/// positions are allocated under the same lock that adds the events and the version check that can
	/// reject an append runs BEFORE any allocation -- so no allocated position is ever abandoned.
	/// </remarks>
	internal long GetHeadPosition() => Interlocked.Read(ref _position);

	/// <inheritdoc />
	public ValueTask<long> GetMaxVersionAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(GetStreamHead(GetKey(aggregateId, aggregateType), cancellationToken));
    }

    /// <inheritdoc />
    public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
        CancellationToken cancellationToken)
    {
        AuthorizeStream(tenant, aggregateId, aggregateType, cancellationToken);
        return ValueTask.FromResult(GetStreamHead((tenant.TenantId, aggregateId, aggregateType), cancellationToken));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
        string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1L);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxCount, 0);
        AuthorizeStream(tenant, aggregateId, aggregateType, cancellationToken);
        if (afterVersion == long.MaxValue
            || !_events.TryGetValue((tenant.TenantId, aggregateId, aggregateType), out var events))
        {
            return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
        }

        lock (events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = FindFirstVersionAfter(events, afterVersion);
            var count = Math.Min(maxCount, events.Count - start);
            var page = new StoredEvent[count];
            var expected = afterVersion;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = events[start + index];
                if (expected == long.MaxValue || row.Version != expected + 1
                    || !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The event stream cannot establish the requested contiguous tenant-bound prefix.");
                }
                page[index] = DetachBuffers(row);
                expected = row.Version;
            }
            return ValueTask.FromResult<IReadOnlyList<StoredEvent>>(page);
        }
    }

    private void AuthorizeStream(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        cancellationToken.ThrowIfCancellationRequested();
        if (!KeyedTenantPartition.FromContext(_tenantContext).Equals(tenant))
        {
            throw new InvalidOperationException("The requested stream is outside the reader's authorized tenant.");
        }
        // Authorization can invoke consumer context code. Addressing below uses only the explicit key.
        cancellationToken.ThrowIfCancellationRequested();
    }

    private long GetStreamHead((string TenantId, string AggregateId, string AggregateType) key, CancellationToken cancellationToken)
    {
        if (!_events.TryGetValue(key, out var events)) { return -1; }
        lock (events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return events.Count == 0 ? -1 : events[^1].Version;
        }
    }

    private static int FindFirstVersionAfter(List<StoredEvent> events, long afterVersion)
    {
        var start = 0;
        var end = events.Count;
        while (start < end)
        {
            var middle = start + ((end - start) / 2);
            if (events[middle].Version <= afterVersion) { start = middle + 1; }
            else { end = middle; }
        }
        return start;
    }

	/// <inheritdoc/>
	public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
 string aggregateId,
 string aggregateType,
 long fromVersion,
 CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
 cancellationToken.ThrowIfCancellationRequested();

 using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType, fromVersion);

 try
 {
 var key = GetKey(aggregateId, aggregateType);
 if (!_events.TryGetValue(key, out var events))
 {
 _ = (activity?.SetTag(EventSourcingTags.EventCount, 0));
 activity.SetOperationResult(EventSourcingTagValues.Success);
 // Performance optimization: - ValueTask avoids heap allocation for sync completions
 return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
 }

 lock (events)
 {
 // Events are stored in version order (appended sequentially), so we can use
 // binary search to find the starting index and avoid OrderBy allocation.
 // Performance optimization:, - avoid LINQ materializations
 if (fromVersion < 0)
 {
 // Return all events - they're already sorted by version
 _ = (activity?.SetTag(EventSourcingTags.EventCount, events.Count));
 activity.SetOperationResult(EventSourcingTagValues.Success);
 var allEvents = new StoredEvent[events.Count];
 for (var index = 0; index < events.Count; index++)
 {
 allEvents[index] = DetachBuffers(events[index]);
 }
 return new ValueTask<IReadOnlyList<StoredEvent>>(allEvents);
 }

 // Find the upper bound without adding to fromVersion, which may be long.MaxValue.
 // Appends assign increasing storage versions; erasure preserves those versions.
 // Keep the stream lock through both the search and the copy.
 var startIndex = FindFirstVersionAfter(events, fromVersion);

 // A failed append can leave an existing empty stream. Preserve its fresh empty
 // array path below, separately from an exhausted nonempty stream's shared empty.
 if (startIndex == events.Count && events.Count > 0)
 {
 // All events have version <= fromVersion
 _ = (activity?.SetTag(EventSourcingTags.EventCount, 0));
 activity.SetOperationResult(EventSourcingTagValues.Success);
 return new ValueTask<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
 }

 // Copy range from startIndex to end - avoids LINQ Where/OrderBy/ToList allocations
 var count = events.Count - startIndex;
 var result = new StoredEvent[count];
 for (var index = 0; index < count; index++)
 {
 result[index] = DetachBuffers(events[startIndex + index]);
 }

 _ = (activity?.SetTag(EventSourcingTags.EventCount, count));
 activity.SetOperationResult(EventSourcingTagValues.Success);

 return new ValueTask<IReadOnlyList<StoredEvent>>(result);
 }
 }
 catch (Exception ex)
 {
 activity.RecordException(ex);
 activity.SetOperationResult(EventSourcingTagValues.Failure);
 throw;
 }
	}

	/// <inheritdoc/>
	/// <exception cref="ArgumentException">
	/// The batch contains null events, blank or duplicate event identities, or identities already owned
	/// by a different ordered batch or stream in this tenant. Nothing is appended.
	/// </exception>
	public ValueTask<AppendResult> AppendAsync(
 string aggregateId,
 string aggregateType,
 IEnumerable<EventData> events,
 long expectedVersion,
 CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
 cancellationToken.ThrowIfCancellationRequested();

 // Snapshot membership and identities once. The receipt and stored rows must use the same IDs,
 // even when a caller supplies a collection with changing enumeration.
 IReadOnlyList<EventData> eventList = events.ToArray();
 var eventIds = new string[eventList.Count];
 var distinctIds = new HashSet<string>(StringComparer.Ordinal);
 for (var index = 0; index < eventList.Count; index++)
 {
 var eventId = eventList[index]?.EventId;
 if (string.IsNullOrWhiteSpace(eventId) || !distinctIds.Add(eventId))
 {
 throw new ArgumentException("Events must have distinct, nonblank identities and cannot contain null elements.", nameof(events));
 }
 eventIds[index] = eventId;
 }

 if (eventList.Count == 0)
 {
 // Performance optimization: - ValueTask avoids heap allocation for sync completions
 return new ValueTask<AppendResult>(AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null));
 }

 using var activity = EventSourcingActivitySource.StartAppendActivity(
 aggregateId, aggregateType, eventList.Count, expectedVersion);

 try
 {
 var key = GetKey(aggregateId, aggregateType);

 lock (_lock)
 {
 // Reconcile ownership before OCC: retrying at the current head must not append the batch again.
 // A final ID alone cannot witness a batch: [A,B] does not prove that [C,B] was ever written.
 if (ReconcileBatch(key, eventIds, nameof(events)) is { } priorAppend)
 {
 activity.SetOperationResult(EventSourcingTagValues.Success);
 return new ValueTask<AppendResult>(priorAppend);
 }

 // Get or create event list for this aggregate
 var aggregateEvents = _events.GetOrAdd(key, _ => new List<StoredEvent>());

 lock (aggregateEvents)
 {
 // Check current version for optimistic concurrency
 // Events are stored in order, so last event has max version - avoid LINQ Max
 var currentVersion = aggregateEvents.Count > 0
 ? aggregateEvents[^1].Version
: -1;

 if (currentVersion != expectedVersion)
 {
 // Concurrency conflict detected via return value (no exception)
 activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
 return new ValueTask<AppendResult>(AppendResult.CreateConcurrencyConflict(expectedVersion, currentVersion));
 }

 // PREPARE EVERYTHING FIRST, ALLOCATE SECOND, MUTATE THIRD. The ordering carries the
 // guarantee and is not stylistic.
 //
 // A lock provides mutual exclusion, not rollback. If preparation throws partway through
 // a batch after the block has been reserved, the events written so far stay in the list,
 // the counter is never restored, and the remainder of the block becomes a permanent hole
 // -- exactly the defect the persistent providers use a transaction to make impossible.
 // The enclosing lock cannot stand in for that transaction, and an earlier comment here
 // claimed it could.
 //
 // Prepare every row and repeat admission before reserving positions. No consumer callbacks or
 // ordinary validation run once mutation starts. As with the other in-memory collections, fatal
 // allocation failures are not a recoverable transaction outcome.
 var version = currentVersion;
 var prepared = new List<StoredEvent>(eventList.Count);
 var eventIndex = 0;

 foreach (var @event in eventList)
 {
 version++;

 // Copied: this store keeps the bytes, and the caller may reuse its buffers.
 prepared.Add(new StoredEvent(
 EventId: eventIds[eventIndex++],
 AggregateId: aggregateId,
 AggregateType: aggregateType,
 EventType: @event.EventType,
 EventData: @event.Data.ToArray(),
 Metadata: @event.Metadata?.ToArray(),
 Version: version,
 Timestamp: @event.OccurredAt) { TenantId = key.TenantId });
 }

 cancellationToken.ThrowIfCancellationRequested();
 // Repeat admission immediately before allocating or mutating anything. Preparation runs no consumer
 // code, so this recheck is a guard, not the mechanism; the lock is reentrant and cheap to re-verify.
 if (ReconcileBatch(key, eventIds, nameof(events)) is { } nestedAppend)
 {
 activity.SetOperationResult(EventSourcingTagValues.Success);
 return new ValueTask<AppendResult>(nestedAppend);
 }
 if (!_events.TryGetValue(key, out var canonicalEvents) || !ReferenceEquals(canonicalEvents, aggregateEvents))
 {
 throw new InvalidOperationException("The event store was cleared during the append. No events from this append were written.");
 }
 var admittedVersion = aggregateEvents.Count > 0 ? aggregateEvents[^1].Version : -1;
 if (admittedVersion != expectedVersion)
 {
 activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
 return new ValueTask<AppendResult>(AppendResult.CreateConcurrencyConflict(expectedVersion, admittedVersion));
 }
 var firstPosition = Interlocked.Add(ref _position, eventList.Count) - eventList.Count + 1;
 var nextPosition = firstPosition;

 foreach (var row in prepared)
 {
  // Without this the in-memory store cannot host a global-stream projection at all:
  // GlobalPosition is an init property outside the positional constructor, so every
  // stored event silently carried 0 and the stream had no order to be read by.
 var storedEvent = row with { GlobalPosition = nextPosition++ };

 aggregateEvents.Add(storedEvent);
 _eventsById[(key.TenantId, storedEvent.EventId)] = storedEvent;
 }

 _appendReceipts.Add(
  (key.TenantId, eventIds[0]),
  new AppendReceipt(key, eventIds, version, firstPosition, firstPosition + eventList.Count - 1));

 _ = (activity?.SetTag(EventSourcingTags.Version, version));
 activity.SetOperationResult(EventSourcingTagValues.Success);
 // Interlocked.Add above reserved exactly eventList.Count consecutive positions, so the last
 // event sits at firstPosition + eventList.Count - 1.
 return new ValueTask<AppendResult>(
  AppendResult.CreateSuccess(version, firstPosition, firstPosition + eventList.Count - 1));
 }
 }
 }
 catch (Exception ex) when (ex is not OperationCanceledException)
 {
 activity.RecordException(ex);
 activity.SetOperationResult(EventSourcingTagValues.Failure);
 // A corrupted in-memory structure is a programming error, not a store outcome. It propagates: a caller
 // cannot act on it, a resilience pipeline must not retry it, and swallowing it into a failure result
 // would hide the defect behind a value that looks like an ordinary infrastructure fault.
 throw;
 }
	}

	// Called only while holding _lock. No consumer callbacks may run between final reconciliation
	// and mutation. Receipts deliberately bind identities, not payload fingerprints or incarnations.
	private AppendResult? ReconcileBatch(
		(string TenantId, string AggregateId, string AggregateType) key, string[] eventIds, string parameterName)
	{
		if (_appendReceipts.TryGetValue((key.TenantId, eventIds[0]), out var receipt)
			&& receipt.Stream == key && receipt.EventIds.AsSpan().SequenceEqual(eventIds))
		{
			return AppendResult.CreateAlreadyCommitted(
				receipt.Version, receipt.FirstPosition, receipt.LastPosition);
		}
		foreach (var eventId in eventIds)
		{
			if (_eventsById.ContainsKey((key.TenantId, eventId)))
			{
				throw new ArgumentException("Event identities belong to a different ordered append batch or stream.", parameterName);
			}
		}
		return null;
	}

	/// <summary>
	/// The event type marker used for tombstoned (erased) events.
	/// </summary>
	/// <remarks>
	/// sourced from <see cref="ErasedEventMarker.EventType"/> so the sentinel has a single
	/// source of truth across all event-store providers (avoids a latent GDPR-erasure desync).
	/// </remarks>
	internal const string TombstoneEventType = ErasedEventMarker.EventType;

	private static readonly byte[] TombstonePayload = "ERASED"u8.ToArray();

	// Tenant-keyed for the same reason the stream itself is: one tenant erasing its aggregate must not
	// make another tenant's same-id aggregate report as erased, which would suppress that tenant's replay.
	private readonly HashSet<(string TenantId, string AggregateId, string AggregateType)> _erasedAggregates = [];

	/// <inheritdoc/>
	public Task<int> EraseEventsAsync(
 string aggregateId,
 string aggregateType,
 Guid erasureRequestId,
 CancellationToken cancellationToken)
	{
 cancellationToken.ThrowIfCancellationRequested();

 var key = GetKey(aggregateId, aggregateType);

 lock (_lock)
 {
 if (!_events.TryGetValue(key, out var aggregateEvents))
 {
 return Task.FromResult(0);
 }

 lock (aggregateEvents)
 {
 // The audit linkage the three durable stores write into the tombstoned row, in the same shape, so a
 // row read back from any store names the request that erased it. Built once per call rather than per
 // event: it is constant across the stream.
 var tombstoneMetadata = System.Text.Encoding.UTF8.GetBytes(
 $"{{\"erased\":true,\"erasureRequestId\":\"{erasureRequestId}\"}}");

 var count = aggregateEvents.Count;
 for (var i = 0; i < aggregateEvents.Count; i++)
 {
 var original = aggregateEvents[i];
 var tombstoned = original with
 {
 EventType = TombstoneEventType,
 EventData = TombstonePayload,
 Metadata = tombstoneMetadata
 };
 aggregateEvents[i] = tombstoned;
 _eventsById[(key.TenantId, original.EventId)] = tombstoned;
 }

 _erasedAggregates.Add(key);
 return Task.FromResult(count);
 }
 }
	}

	/// <inheritdoc/>
	public Task<bool> IsErasedAsync(
 string aggregateId,
 string aggregateType,
 CancellationToken cancellationToken)
	{
 cancellationToken.ThrowIfCancellationRequested();

 lock (_lock)
 {
 return Task.FromResult(_erasedAggregates.Contains(GetKey(aggregateId, aggregateType)));
 }
	}

	/// <summary>
	/// Clears all stored events. For testing purposes only.
	/// </summary>
	public void Clear()
	{
 lock (_lock)
 {
 _events.Clear();
 _eventsById.Clear();
 _appendReceipts.Clear();
 _erasedAggregates.Clear();
 _position = 0;
 }
	}

	/// <summary>
	/// Gets the total count of stored events across all aggregates.
	/// </summary>
	/// <returns>The total number of events stored.</returns>
	public int GetEventCount()
	{
 lock (_lock)
 {
 return _eventsById.Count;
 }
	}
}
