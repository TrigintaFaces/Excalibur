// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;

using Excalibur.Compliance;
using Excalibur.Dispatch;

namespace Excalibur.AuditLogging;

/// <summary>
/// In-memory implementation of <see cref="IAuditStore"/> for testing and development.
/// </summary>
/// <remarks>
/// <para>
/// This implementation is NOT suitable for production use:
/// - Events are not persisted across application restarts
/// - Memory grows unbounded
/// - No multi-instance support
/// </para>
/// <para> For production, use a persistent store implementation (SQL Server, Postgres, etc.). </para>
/// </remarks>
internal sealed class InMemoryAuditStore : IAuditStore, IDisposable
{
	private readonly ConcurrentDictionary<string, AuditEvent> _eventsById = new(StringComparer.Ordinal);

	// The position each record was stored at, so a verification can state which positions it examined.
	private readonly ConcurrentDictionary<string, long> _sequenceByEventId = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, List<AuditEvent>> _eventsByTenant = new(StringComparer.Ordinal);
	private readonly SemaphoreSlim _sequenceSemaphore = new(1, 1);
	private readonly IAuditIntegrityStrategy _integrity;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);

	private long _sequenceNumber;

	/// <summary>
	/// Identity bound into page tokens. Per INSTANCE, deliberately: this store's sequences are its own
	/// and mean nothing to another instance, so a token must not survive being presented elsewhere.
	/// </summary>
	private readonly string _storeIdentity = "memory:" + Guid.NewGuid().ToString("N");
	private volatile bool _disposed;

	/// <summary>
	/// The partition key for events carrying no tenant.
	/// </summary>
	/// <remarks>
	/// This is <see cref="TenantScope.UntenantedSentinel"/>, not a locally-invented label. A prior version
	/// of this store used a private constant of its own, which meant that reads scoped through
	/// <see cref="TenantScope"/> (every read path below) could never reach the partition writes actually
	/// used unless the ambient context happened to resolve that exact private string — which no supported
	/// <see cref="ITenantContext"/> implementation does. Using the shared sentinel is what makes an
	/// explicitly-untenanted ambient context (one resolving <see cref="TenantScope.UntenantedSentinel"/>)
	/// read back what it wrote. It remains deliberately distinct from
	/// <see cref="TenantDefaults.DefaultTenantId"/> — the identity a single-tenant host operates as is a
	/// real, if implicit, tenant, not the reserved "no tenant" partition, and the two are not
	/// interchangeable here any more than they are anywhere else in the framework.
	/// </remarks>
	private static readonly string UntenantedPartitionKey = TenantScope.UntenantedSentinel;

	/// <summary>
	/// Initializes a new instance of the <see cref="InMemoryAuditStore"/> class.
	/// </summary>
	/// <param name="integrity">The shared audit-integrity strategy (keyed-MAC + hash-chain).</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="integrity"/> is null.</exception>
	public InMemoryAuditStore(IAuditIntegrityStrategy integrity, ITenantContext tenantContext)
	{
		_integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
	}

	/// <summary>
	/// Resolves the partition every read is confined to. The tenant is a <em>scope</em> taken from ambient
	/// context, not a filter supplied by the caller: the query carries no tenant field, so a caller can
	/// neither widen the scope by omission nor redirect it by naming another tenant.
	/// </summary>
	/// <returns>The tenant partition key for the ambient tenant, or the untenanted partition.</returns>
	/// <exception cref="TenantRequiredException">
	/// Multi-tenancy is registered but resolves no tenant — the read fails closed rather than widening to
	/// every partition.
	/// </exception>
	private string ResolveTenantKey()
	{
		var scope = CurrentTenantScope;

		return scope.TenantId;
	}

	/// <inheritdoc />
	public async Task<AuditEventId> StoreAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvent);
		cancellationToken.ThrowIfCancellationRequested();

		var tenantKey = auditEvent.TenantId ?? UntenantedPartitionKey;

		// Async-safe critical section: the keyed-MAC tag computation is async, so the chain-ordering
		// invariant (read prior tag -> compute this tag -> append) is held under a SemaphoreSlim, not a
		// lock (you cannot await inside a lock). Serializing here keeps concurrent appends from forking the chain.
		await _sequenceSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_sequenceNumber++;
			var sequenceNumber = _sequenceNumber;

			// Prior tag for chain linking (null = genesis; the keyed MAC over null-prior + tenant-bearing
			// canonical content makes a cross-tenant splice fail verification).
			var previousHash = GetPreviousHash(tenantKey);

			// Keyed integrity tag for this event.
			var eventHash = await _integrity.ComputeTagAsync(
				AuditEventCanonicalizer.Canonicalize(auditEvent), previousHash, cancellationToken).ConfigureAwait(false);

			// Create stored event with tag and chain link
			var storedEvent = auditEvent with { PreviousEventHash = previousHash, EventHash = eventHash };

			// Store the event
			if (!_eventsById.TryAdd(storedEvent.EventId, storedEvent))
			{
				throw new InvalidOperationException($"Audit event with ID '{storedEvent.EventId}' already exists.");
			}

			_sequenceByEventId[storedEvent.EventId] = sequenceNumber;

			var tenantEvents = _eventsByTenant.GetOrAdd(tenantKey, _ => []);
			lock (tenantEvents)
			{
				tenantEvents.Add(storedEvent);
			}

			return new AuditEventId
			{
				EventId = storedEvent.EventId,
				EventHash = eventHash,
				SequenceNumber = sequenceNumber,
				RecordedAt = DateTimeOffset.UtcNow
			};
		}
		finally
		{
			_ = _sequenceSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		cancellationToken.ThrowIfCancellationRequested();

		// A lookup by primary key is still a tenant-scoped read. The identifier alone does not authorise the
		// row: without this check a caller holding an event id obtained from anywhere — a log line, an export,
		// a correlation trail — reads another tenant's audit record verbatim. The by-id index is deliberately
		// flat (ids are unique across tenants and StoreAsync relies on that to reject duplicates), so the
		// scope is applied on the way out, against the same partition key the query paths resolve.
		if (!_eventsById.TryGetValue(eventId, out var auditEvent))
		{
			return Task.FromResult<AuditEvent?>(null);
		}

		var partitionKey = auditEvent.TenantId ?? UntenantedPartitionKey;

		return Task.FromResult(
			string.Equals(partitionKey, ResolveTenantKey(), StringComparison.Ordinal) ? auditEvent : null);
	}

	/// <inheritdoc />
	public Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);
		cancellationToken.ThrowIfCancellationRequested();

		// SECURITY: the partition is resolved from AMBIENT context, never from query.TenantId. Reading the
		// caller field made tenancy opt-in -- omitting it returned every tenant events, and naming another
		// tenant returned theirs. Both are closed by never consulting it here. The same resolved value is
		// what a page token is checked against, so a token cannot carry a cursor across tenants.
		var partition = ResolveTenantKey();

		if (!_eventsByTenant.TryGetValue(partition, out var tenantEvents))
		{
			return Task.FromResult(AuditPage.Empty);
		}

		List<AuditEvent> snapshot;
		lock (tenantEvents)
		{
			snapshot = tenantEvents.ToList();
		}

		// Insertion order IS sequence order: appends happen under this store sequence lock and the list is
		// only ever appended to. One-based so zero can mean "before everything" for a first page. EventId
		// is unique by construction, since the add is a TryAdd that refuses a duplicate.
		var sequenceOf = new Dictionary<string, long>(snapshot.Count, StringComparer.Ordinal);
		for (var index = 0; index < snapshot.Count; index++)
		{
			sequenceOf[snapshot[index].EventId] = index + 1;
		}

		var fingerprint = AuditPageTokenCodec.Fingerprint(query);
		long watermark;
		long cursorTicks;
		long cursorSequence;

		if (query.PageToken is null)
		{
			// The watermark CLOSES the enumeration set at this first page. Records appended after this
			// instant are out of scope by construction rather than missed, which is what lets an export
			// state what it is complete as of.
			watermark = snapshot.Count;
			cursorTicks = query.OrderByDescending ? long.MaxValue : long.MinValue;
			cursorSequence = query.OrderByDescending ? long.MaxValue : 0;
		}
		else if (!AuditPageTokenCodec.TryOpen(
			query.PageToken,
			_storeIdentity,
			fingerprint,
			query.OrderByDescending,
			partition,
			out watermark,
			out cursorTicks,
			out cursorSequence))
		{
			throw new ArgumentException(
				"The page token does not belong to this enumeration. A token continues one query, in one "
				+ "direction, for one tenant, on the store that issued it, and is refused rather than "
				+ "silently answered when any of those differ -- including when the caller own "
				+ "authorization has since narrowed what the query may see. Begin a new enumeration with "
				+ "no token.",
				nameof(query));
		}

		// THE CURSOR IS THE COMPOSITE BECAUSE THE SORT IS. Ordering is timestamp-first with the sequence
		// as tiebreaker, so a cursor naming the sequence alone would skip records: at (ts 10, seq 1),
		// (ts 30, seq 2), (ts 20, seq 3) the ascending order is first, third, second, and a page ending on
		// sequence 3 followed by "sequence greater than 3" loses the record at ts 30 outright.
		var candidates = ApplyFilters(snapshot, query).Where(e =>
		{
			var sequence = sequenceOf[e.EventId];
			if (sequence > watermark)
			{
				return false;
			}

			var ticks = e.Timestamp.UtcTicks;
			return query.OrderByDescending
				? ticks < cursorTicks || (ticks == cursorTicks && sequence < cursorSequence)
				: ticks > cursorTicks || (ticks == cursorTicks && sequence > cursorSequence);
		});

		var ordered = query.OrderByDescending
			? candidates.OrderByDescending(e => e.Timestamp).ThenByDescending(e => sequenceOf[e.EventId])
			: candidates.OrderBy(e => e.Timestamp).ThenBy(e => sequenceOf[e.EventId]);

		// One more than asked for, so "is there another page" is OBSERVED rather than guessed. Issuing a
		// token whenever a page came back full hands the caller a round trip that returns nothing; never
		// issuing one on a full page truncates the enumeration.
		var taken = ordered.Take(query.MaxResults + 1).ToList();
		var hasMore = taken.Count > query.MaxResults;
		var records = hasMore ? taken.GetRange(0, query.MaxResults) : taken;

		if (!hasMore || records.Count == 0)
		{
			return Task.FromResult(new AuditPage(records, null));
		}

		var last = records[^1];
		var nextToken = AuditPageTokenCodec.Format(
			_storeIdentity,
			fingerprint,
			query.OrderByDescending,
			partition,
			watermark,
			last.Timestamp.UtcTicks,
			sequenceOf[last.EventId]);

		return Task.FromResult(new AuditPage(records, nextToken));
	}

	/// <inheritdoc />
	public Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);
		cancellationToken.ThrowIfCancellationRequested();

		// SECURITY: a count is a disclosure — an estate-wide count tells one tenant how much audit activity
		// every other tenant has. Scoped from ambient context exactly as the read is, and for the same reason.
		IEnumerable<AuditEvent> events;

		if (!_eventsByTenant.TryGetValue(ResolveTenantKey(), out var tenantEvents))
		{
			return Task.FromResult(0L);
		}

		lock (tenantEvents)
		{
			events = tenantEvents.ToList();
		}

		events = ApplyFilters(events, query);
		return Task.FromResult((long)events.Count());
	}

	/// <inheritdoc />
	public async Task<AuditIntegrityResult> VerifyChainIntegrityAsync(
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		// Taken before the snapshot: everything stored before this instant is in it.
		var coveredAsOf = DateTimeOffset.UtcNow;

		// Chain verification is a tenant-scoped read like every other read path. The flat by-id index spans
		// all tenants, so reading it here would report another tenant's event count and leak the identifier
		// of their first violating event through firstViolationEventId. Scope against the same partition,
		// resolved by the same ResolveTenantKey() the query and count paths already use.
		List<AuditEvent> tenantSnapshot;

		if (!_eventsByTenant.TryGetValue(ResolveTenantKey(), out var tenantEvents))
		{
			return AuditIntegrityResult.NoEventsInScope(startDate, endDate);
		}

		lock (tenantEvents)
		{
			tenantSnapshot = tenantEvents.ToList();
		}

		// The chain is built in append order, so it is walked in append order. Ordering by timestamp here
		// would reorder the chain whenever a clock skews or an event is backdated, and every record after
		// the transposition would then be reported broken on a trail nothing had touched.
		var firstInRange = -1;
		var lastInRange = -1;
		for (var i = 0; i < tenantSnapshot.Count; i++)
		{
			var timestamp = tenantSnapshot[i].Timestamp;
			if (timestamp < startDate || timestamp > endDate)
			{
				continue;
			}

			if (firstInRange < 0)
			{
				firstInRange = i;
			}

			lastInRange = i;
		}

		if (firstInRange < 0)
		{
			return AuditIntegrityResult.NoEventsInScope(startDate, endDate);
		}

		// The contiguous run of the chain spanning the window, not just the records whose timestamps fall
		// inside it. A record written between two in-range records but stamped outside them is still a link
		// in this chain; excluding it would leave a hole indistinguishable from a deletion.
		var events = tenantSnapshot.GetRange(firstInRange, lastInRange - firstInRange + 1);

		// The left edge is bound to the record preceding the window, so deleting records from the front of
		// the range is detected rather than mistaken for a range that legitimately starts at genesis.
		var anchorPriorTag = firstInRange > 0 ? tenantSnapshot[firstInRange - 1].EventHash : null;

		// The right edge is bound the same way, to the record following the window. Without it the survivors
		// of a deletion at the end of the range chain perfectly to one another and to the anchor, and nothing
		// in the examined records mentions the removed suffix. Absent when the range runs to the end of the
		// chain, which is the one case a stored trail cannot pin from within itself.
		var successor = lastInRange + 1 < tenantSnapshot.Count ? tenantSnapshot[lastInRange + 1] : null;

		var result = await AuditChainVerifier.VerifyAsync(
			_integrity,
			[AuditChainPartition.FromList(anchorPriorTag, events, successor)],
			startDate,
			endDate,
			// The in-memory store always chains: it supplies one partition bound to the records either side
			// of the window, so deletion, insertion and reordering are tested.
			isHashChained: true,
			cancellationToken).ConfigureAwait(false);

		// The positions the records were stored at. A record this store did not store itself has none, and
		// then the range is not stated rather than guessed.
		return result.Outcome != AuditIntegrityOutcome.NoEventsInScope
			&& _sequenceByEventId.TryGetValue(events[0].EventId, out var first)
			&& _sequenceByEventId.TryGetValue(events[^1].EventId, out var last)
			&& first <= last
				? result.WithCoverage(first, last, coveredAsOf)
				: result;
	}

	/// <inheritdoc />
	public Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		// SECURITY: scope, not filter — bound unconditionally from ambient context, same as GetByIdAsync
		// and QueryAsync above. This previously honoured a caller-supplied tenantId argument directly
		// (tenantId ?? UntenantedPartitionKey), which let ANY caller read ANY tenant's last event by
		// naming it -- the exact cross-tenant leak the SQL Server and Postgres stores were fixed against.
		// The interface no longer accepts the argument at all, so the leak is now unformable here too.
		var tenantKey = ResolveTenantKey();

		if (!_eventsByTenant.TryGetValue(tenantKey, out var tenantEvents))
		{
			return Task.FromResult<AuditEvent?>(null);
		}

		lock (tenantEvents)
		{
			var lastEvent = tenantEvents.LastOrDefault();
			return Task.FromResult(lastEvent);
		}
	}

	/// <summary>
	/// Clears all events from the store. For testing purposes only.
	/// </summary>
	public void Clear()
	{
		_sequenceSemaphore.Wait();
		try
		{
			_eventsById.Clear();
			_sequenceByEventId.Clear();
			_eventsByTenant.Clear();
			_sequenceNumber = 0;
		}
		finally
		{
			_ = _sequenceSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_sequenceSemaphore.Dispose();
	}

	/// <summary>
	/// Gets the total count of events in the store.
	/// </summary>
	public int Count => _eventsById.Count;

	private string? GetPreviousHash(string tenantKey)
	{
		// Genesis is a null prior tag: no separate genesis seed is needed because each link's keyed
		// MAC already covers the tenant via the canonical content, so a cross-tenant splice fails verification.
		if (!_eventsByTenant.TryGetValue(tenantKey, out var tenantEvents))
		{
			return null;
		}

		lock (tenantEvents)
		{
			return tenantEvents.LastOrDefault()?.EventHash;
		}
	}

	private static IEnumerable<AuditEvent> ApplyFilters(IEnumerable<AuditEvent> events, AuditQuery query)
	{
		if (query.StartDate.HasValue)
		{
			events = events.Where(e => e.Timestamp >= query.StartDate.Value);
		}

		if (query.EndDate.HasValue)
		{
			events = events.Where(e => e.Timestamp <= query.EndDate.Value);
		}

		if (query.EventTypes is { Count: > 0 })
		{
			events = events.Where(e => query.EventTypes.Contains(e.EventType));
		}

		if (query.Outcomes is { Count: > 0 })
		{
			events = events.Where(e => query.Outcomes.Contains(e.Outcome));
		}

		if (!string.IsNullOrEmpty(query.ActorId))
		{
			events = events.Where(e => string.Equals(e.ActorId, query.ActorId, StringComparison.Ordinal));
		}

		if (!string.IsNullOrEmpty(query.ResourceId))
		{
			events = events.Where(e => string.Equals(e.ResourceId, query.ResourceId, StringComparison.Ordinal));
		}

		if (!string.IsNullOrEmpty(query.ResourceType))
		{
			events = events.Where(e => string.Equals(e.ResourceType, query.ResourceType, StringComparison.Ordinal));
		}

		if (query.MinimumClassification.HasValue)
		{
			events = events.Where(e => e.ResourceClassification >= query.MinimumClassification.Value);
		}

		if (!string.IsNullOrEmpty(query.ApplicationName))
		{
			events = events.Where(e => string.Equals(e.ApplicationName, query.ApplicationName, StringComparison.Ordinal));
		}

		if (!string.IsNullOrEmpty(query.CorrelationId))
		{
			events = events.Where(e => string.Equals(e.CorrelationId, query.CorrelationId, StringComparison.Ordinal));
		}

		if (!string.IsNullOrEmpty(query.Action))
		{
			events = events.Where(e => string.Equals(e.Action, query.Action, StringComparison.Ordinal));
		}

		if (!string.IsNullOrEmpty(query.IpAddress))
		{
			events = events.Where(e => string.Equals(e.IpAddress, query.IpAddress, StringComparison.Ordinal));
		}

		return events;
	}
}
