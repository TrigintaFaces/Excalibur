// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Redis.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using StackExchange.Redis;
using Excalibur.Data;

namespace Excalibur.EventSourcing.Redis;

/// <summary>
/// Redis Streams-based implementation of <see cref="IEventStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Uses Redis Streams for the event log: one stream per aggregate (<c>es:{aggregateType}:{aggregateId}</c>).
/// </para>
/// <para>
/// Optimistic concurrency is enforced against an authoritative per-stream version counter (a companion
/// key holding the highest version appended), never against the raw stream length. Stream length
/// (<c>XLEN</c>) drifts below the true version when entries are trimmed or deleted (<c>XTRIM</c>/
/// <c>XDEL</c>), which would corrupt a length-based concurrency check; the stored counter is immune to
/// trimming. The counter check, increment, and event append all execute inside a single Lua script so
/// they are atomic.
/// </para>
/// </remarks>
public sealed partial class RedisEventStore : IEventStore
{
	private readonly ConnectionMultiplexer _connection;
	private readonly RedisEventStoreOptions _options;
	private readonly ILogger<RedisEventStore> _logger;

	private readonly ITenantContext _tenantContext;

	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every stream key it builds
	/// binds the same value. The context is a required dependency, so the term is decided identically on
	/// every path: the store cannot resolve one partition on write and a different one on read. Matches
	/// <see cref="RedisSnapshotStore"/>'s own shape — its sibling store in this package, which already
	/// does this.
	/// </summary>
	private TenantScope CurrentTenantScope => TenantScope.FromContext(_tenantContext);

	/// <summary>
	/// Lua script for atomic append with optimistic concurrency control.
	/// The current aggregate version is read from an authoritative version counter (<c>KEYS[2]</c>),
	/// NOT from the stream length, so trimmed or deleted stream entries can never produce a false
	/// concurrency match. For a new-aggregate create (<c>expectedVersion == -1</c>) the counter must be
	/// absent; otherwise the stored version must equal the expected version before appending. On success
	/// the counter is advanced to the new highest version atomically with the appends. Returns the new
	/// version on success, or <c>-1</c> plus the actual stored version on concurrency conflict.
	/// </summary>
	/// <remarks>
	/// KEYS[1] = stream key; KEYS[2] = version counter key; KEYS[3] = retry-recognition set.
	/// </remarks>
    private const long MaxExactVersion = 9_007_199_254_740_991;
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly string AppendScript = """
        if not redis.acl_check_cmd then
            return {-2, 'Redis event append requires Redis 7.0 or newer for permission preflight'}
        end
        local stream_key, version_key, marker_key = KEYS[1], KEYS[2], KEYS[3]
        local expected_version, event_count = tonumber(ARGV[1]), tonumber(ARGV[2])
        local receipt, recognition_window = ARGV[3], tonumber(ARGV[4])
        local max_exact = 9007199254740991
        local function integer(value, minimum)
            return value and value >= minimum and value <= max_exact and value == math.floor(value)
        end
        if not integer(expected_version, -1) or not integer(event_count, 1)
            or not integer(recognition_window, 1) or event_count > max_exact - expected_version then
            return {-2, 'Redis append arguments exceed the supported exact integer range'}
        end
        local new_version = expected_version + event_count
        local new_version_text = string.format('%.0f', new_version)
        local marker_type = redis.call('TYPE', marker_key)['ok']
        if marker_type ~= 'zset' and marker_type ~= 'none' then
            return {-2, 'Append receipt key has an incompatible Redis type'}
        end
        local stored = redis.call('GET', version_key)
        local current_version = -1
        if stored ~= false then
            current_version = tonumber(stored)
            if not integer(current_version, 0) then
                return {-2, 'Stored stream version is not an exact supported integer'}
            end
        end
        if current_version ~= expected_version then
            if receipt ~= '' and marker_type == 'zset' then
                local marked = redis.call('ZSCORE', marker_key, receipt)
                if marked then
                    local score = tonumber(marked)
                    if not integer(score, 0) or score ~= new_version then
                        return {-2, 'Append receipt version is inconsistent with the requested operation'}
                    end
                    return {score, '0-0', 1}
                end
            end
            return {-1, current_version, 0}
        end
        local stream_type = redis.call('TYPE', stream_key)['ok']
        if stream_type ~= 'stream' and stream_type ~= 'none' then
            return {-2, 'Event stream key has an incompatible Redis type'}
        end
        -- Build once and check every mutation permission before issuing any writes.
        local commands = {}
        for i = 1, event_count do
            local base = 4 + (i - 1) * 2
            commands[#commands + 1] = {'XADD', stream_key, '*', ARGV[base + 1], ARGV[base + 2]}
        end
        commands[#commands + 1] = {'SET', version_key, new_version_text}
        if receipt ~= '' then
            -- Publish evidence only after every event and the version have been written.
            commands[#commands + 1] = {'ZADD', marker_key, new_version_text, receipt}
            commands[#commands + 1] = {'ZREMRANGEBYRANK', marker_key, 0, -(recognition_window + 1)}
        end
        for _, command in ipairs(commands) do
            if not redis.acl_check_cmd(unpack(command)) then
                return {-2, 'Redis append permission denied for ' .. command[1]}
            end
        end
        -- Redis does not roll back earlier commands after a runtime error. A lost/error reply is Unknown.
        local first_id = nil
        for _, command in ipairs(commands) do
            local reply = redis.call(unpack(command))
            if command[1] == 'XADD' and not first_id then first_id = reply end
        end
        return {new_version, first_id or '0-0', 0}
        """;

    private static string CreateReceipt(string[] ids, long expectedVersion)
    {
        var anonymous = false;
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id)) { anonymous = true; }
            if (id is null) { continue; }
            try { _ = StrictUtf8.GetByteCount(id); }
            catch (System.Text.EncoderFallbackException error)
            {
                throw new ArgumentException("Event identifiers must contain well-formed UTF-16.", nameof(ids), error);
            }
        }
        if (anonymous) { return string.Empty; }
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(expectedVersion);
            foreach (var id in ids) { writer.WriteStringValue(id); }
            writer.WriteEndArray();
        }
        return Convert.ToBase64String(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

	/// <summary>
	/// Initializes a new instance of the <see cref="RedisEventStore"/> class.
	/// </summary>
	/// <param name="connection">The Redis connection multiplexer.</param>
	/// <param name="options">The event store options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions streams by tenant, and it resolves
	/// that partition from here, so there is no state in which the partition is undecided. A
	/// single-tenant host receives the framework default context and operates as the one canonical
	/// tenant.
	/// </param>
	public RedisEventStore(
		ConnectionMultiplexer connection,
		IOptions<RedisEventStoreOptions> options,
		ILogger<RedisEventStore> logger,
		ITenantContext tenantContext)
	{
		_connection = connection ?? throw new ArgumentNullException(nameof(connection));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
		cancellationToken.ThrowIfCancellationRequested();

		var db = GetDatabase();
		var streamKey = GetStreamKey(aggregateType, aggregateId);

		cancellationToken.ThrowIfCancellationRequested();
		var entries = await db.StreamRangeAsync(streamKey, "-", "+").ConfigureAwait(false);

		var events = ParseStreamEntries(entries);
		LogEventsLoaded(aggregateId, aggregateType, events.Count);

		return events;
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
		cancellationToken.ThrowIfCancellationRequested();

		var db = GetDatabase();
		var streamKey = GetStreamKey(aggregateType, aggregateId);

		// Load all events then filter by version (Redis Streams don't have native version filtering)
		cancellationToken.ThrowIfCancellationRequested();
		var entries = await db.StreamRangeAsync(streamKey, "-", "+").ConfigureAwait(false);

		var allEvents = ParseStreamEntries(entries);
		var filtered = allEvents.Where(e => e.Version > fromVersion).ToList();

		LogEventsLoaded(aggregateId, aggregateType, filtered.Count);

		return filtered;
	}

	// Internal fault-injection boundary, the same role as the commit seams on the relational stores:
	// a test receives the real script evaluation as a delegate and may run it, skip it, and then throw.
	internal Func<Func<Task<RedisResult[]?>>, Task<RedisResult[]?>>? ScriptEvaluateInterceptor { get; init; }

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
		cancellationToken.ThrowIfCancellationRequested();

		var streamKey = GetStreamKey(aggregateType, aggregateId);
        var eventList = events.ToList();
        var eventIds = new string[eventList.Count];
        var uniqueIds = eventList.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < eventList.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(eventList[i]);
            eventIds[i] = eventList[i].EventId;
            if (uniqueIds is not null && !uniqueIds.Add(eventIds[i]))
            {
                throw new ArgumentException("An append batch must contain distinct event identifiers.", nameof(events));
            }
        }
        var lastVersion = checked(expectedVersion + eventList.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lastVersion, MaxExactVersion);
        var receipt = CreateReceipt(eventIds, expectedVersion);
		cancellationToken.ThrowIfCancellationRequested();
		if (eventList.Count == 0)
		{
			// Redis tracks only a per-stream version counter, not a store-wide global sequence, so there
			// is no meaningful global first-event position to report; global ordering is unsupported here.
			return AppendResult.CreateSuccess(expectedVersion, firstEventPosition: null, lastEventPosition: null);
		}

		// The boundary must ENCLOSE the handler below, not sit inside it: its Unknown arm only fires for
		// a fault that ESCAPES, and what lets a post-dispatch fault escape is the !state.Dispatched filter.
		return await AppendCommitBoundary.ExecuteAsync(
				state => AppendCoreAsync(state, aggregateId, aggregateType, streamKey, eventList, eventIds, receipt, expectedVersion, cancellationToken))
			.ConfigureAwait(false);
	}

	/// <summary>Appends inside a commit boundary, which owns the post-dispatch outcome.</summary>
	private async ValueTask<AppendResult> AppendCoreAsync(
		AppendCommitBoundary state,
		string aggregateId,
		string aggregateType,
		string streamKey,
        List<EventData> eventList, string[] eventIds, string receipt,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		var db = GetDatabase();

		var args = new List<RedisValue>
		{
			expectedVersion,
			eventList.Count,
			receipt,
			_options.RetryRecognitionWindow,
		};

		var nextVersion = expectedVersion;
        var eventIndex = 0;
		foreach (var evt in eventList)
		{
			nextVersion++;
			// Named arguments, deliberately: this envelope is built positionally by every other store, but
			// here the metadata term is the one whose type (byte[]?) accepts a bare `null` silently. A
			// literal null in that position is indistinguishable from a supplied value at a glance, and is
			// exactly how this store came to drop metadata on the contract surface while every sibling
			// carried it. Naming the arguments makes the omission unspellable rather than merely unlikely.
			var storedEvent = new StoredEvent(
				EventId: eventIds[eventIndex],
				AggregateId: aggregateId,
				AggregateType: aggregateType,
				EventType: evt.EventType,
				EventData: EventDataBytes.Of(evt.Data),
				// The event's own metadata, carried on the envelope as every other event store carries it:
				// a consumer reads StoredEvent.Metadata, and switching a provider must not empty it.
				Metadata: EventDataBytes.Of(evt.Metadata),
				Version: nextVersion,
				Timestamp: evt.OccurredAt);

			var serialized = JsonSerializer.Serialize(storedEvent, RedisEventStoreJsonContext.Default.StoredEvent);
			args.Add(eventIds[eventIndex++]);
			args.Add(serialized);
		}

		var versionKey = GetVersionKey(streamKey);

		try
		{
			// Observe cancellation before crossing the commit boundary; after dispatch, preserve the acknowledged result rather than abandon the wait.
			cancellationToken.ThrowIfCancellationRequested();
			// Mark before sending: without an acknowledgement we cannot establish which writes ran.
			// Redis isolates script execution but does not roll back earlier writes on a runtime error.
			// Unknown therefore covers absent, complete, or partial effects; it never promises rollback.
			state.MarkDispatched();

			async Task<RedisResult[]?> EvaluateAppendScriptAsync() => (RedisResult[]?)await db.ScriptEvaluateAsync(
				AppendScript,
				[streamKey, versionKey, GetRetryMarkerKey(streamKey)],
				args.ToArray()).ConfigureAwait(false);

			// Routed through the interceptor so a test can place a fault on either side of a REAL script
			// evaluation. Without it the Unknown arm below is reachable in production and unreachable in
			// a test, which is the shape of a guarantee nothing binds.
			var result = ScriptEvaluateInterceptor is { } intercept
				? await intercept(EvaluateAppendScriptAsync).ConfigureAwait(false)
				: await EvaluateAppendScriptAsync().ConfigureAwait(false);

			if (result == null || result.Length < 2)
			{
				// NOT Failed: this reply came back FROM a script that ran, so the append may well have
				// been applied and we simply cannot read the answer. Claiming nothing was written here is
				// the same falsehood as claiming it after a lost reply.
				return AppendResult.CreateUnknown(
					"The append script returned a reply this client could not interpret, so its outcome could "
					+ "not be established. Reconcile the original operation.");
			}

			var statusValue = (long)result[0];

			if (statusValue == -2)
			{
				// This explicit reply is emitted only before any mutation. Lost replies and script
				// exceptions still flow through the commit boundary as Unknown.
				return AppendResult.CreateFailure((string?)result[1] ?? "Redis append preflight rejected the operation.");
			}

			if (statusValue == -1)
			{
				var actualVersion = (long)result[1];
				LogConcurrencyConflict(aggregateId, aggregateType, expectedVersion, actualVersion);
				return AppendResult.CreateConcurrencyConflict(expectedVersion, actualVersion);
			}

			// Read the version the SCRIPT reports rather than the one computed here: on a recognised retry
			// it is the version the earlier attempt reached, which is the honest answer.
			var committedVersion = statusValue;

			// WHETHER THIS CALL WROTE THE EVENTS, carried explicitly rather than inferred. The script has
			// always known -- the retry marker is how it recognises a re-presented batch -- but the result
			// carried no way to SAY so, and both paths returned an indistinguishable success. The second
			// slot cannot stand in for it: a fresh append with no stream id also yields '0-0'.
			//
			// The length guard is defensive rather than a version bridge, and the distinction matters
			// because the obvious reading is wrong: an older script CANNOT reach this reader. Dispatch
			// is by script TEXT and EVALSHA keys on the hash of that text, so a script that returned two
			// elements has a different hash and this client never invokes it. What the guard actually
			// buys is that a malformed or truncated reply degrades to "not recognised" instead of
			// throwing or, worse, reading a fresh append as a retry -- which would fire the erasure
			// probe on every save. It costs nothing and it fails in the safe direction.
			var recognisedRetry = result.Length >= 3 && (long)result[2] == 1;

			LogEventsAppended(aggregateId, aggregateType, eventList.Count, committedVersion);
			// Per-stream version counter only — no store-wide global sequence, so no global first-event position.
			var appended = recognisedRetry
				? AppendResult.CreateAlreadyCommitted(committedVersion, firstEventPosition: null, lastEventPosition: null)
				: AppendResult.CreateSuccess(committedVersion, firstEventPosition: null, lastEventPosition: null);
			state.MarkAcknowledged(appended);
			return appended;
		}
		// Only a provider fault normalizes to a failure result. Cancellation, and any programming error
		// (a null reference, a bad argument), propagates untouched: the caller asked to stop, or the code is
		// wrong. Neither is a store outcome, and neither should be retried by a resilience pipeline.
		// !state.Dispatched IS THE EVIDENCE. Normalising a provider fault into a RESULT is right and is
		// unchanged; WHICH result it is was wrong. Failed asserts nothing was written, and once the
		// script has been sent this handler cannot establish that.
		catch (RedisException ex) when (!state.Dispatched)
		{
			// Liskov (MS-01): a transient Redis fault (connection loss, timeout) is REPORTED as a failed
			// result — never propagated as a raw RedisException. Version conflicts are returned above; a
			// leaked provider exception is the substitutability violation this normalizes away.
			return AppendResult.CreateFailure(ex.Message);
		}
	}

	private IDatabase GetDatabase() =>
		_options.DatabaseIndex >= 0
			? _connection.GetDatabase(_options.DatabaseIndex)
			: _connection.GetDatabase();

	/// <summary>
	/// Builds the key identifying a single aggregate's stream, including the tenant term. Every read and
	/// write path routes through this one method, so the tenant cannot be applied on some operations and
	/// forgotten on others — the exact gap this store used to have: two tenants
	/// appending events for the same (aggregateType, aggregateId) shared one stream and one version
	/// counter, a cross-tenant collision rather than merely a read leak.
	/// </summary>
	private string GetStreamKey(string aggregateType, string aggregateId)
	{
		var scope = CurrentTenantScope;
		// The store prefix stays raw; everything from the tenant term onward is the shared injective
		// composition, so no pair of tenant and identifier can address another pair's stream.
		return $"{_options.StreamKeyPrefix}:"
			+ TenantScopedKey.Compose(scope.TenantId, aggregateType, aggregateId);
	}

	// The authoritative per-stream version counter lives in a companion key. The stream key is wrapped
	// in a Redis Cluster hash tag so the counter always hashes to the same slot as its stream, keeping
	// the multi-key append script single-slot (and therefore cluster-safe). The stream key already binds
	// the tenant (GetStreamKey), so the version key inherits it automatically.
	private static string GetVersionKey(string streamKey) => $"{{{streamKey}}}:ver";

	// Holds the identities of this stream's most recent successful appends -- at most
	// RetryRecognitionWindow of them -- so a retry carrying one of those identifiers can be told apart from
	// a rival writer however many appends intervened. Hash-tagged onto the stream key for the same reason
	// the version counter is: all three must live on one cluster slot for the script to be atomic.
	private static string GetRetryMarkerKey(string streamKey) => $"{{{streamKey}}}:retry:v2";

	private static List<StoredEvent> ParseStreamEntries(StreamEntry[] entries)
	{
		var events = new List<StoredEvent>(entries.Length);

		foreach (var entry in entries)
		{

			// Each stream entry has a single field-value pair where the value is serialized JSON
			foreach (var nv in entry.Values)
			{
				var json = nv.Value.ToString();
				var storedEvent = JsonSerializer.Deserialize(json, RedisEventStoreJsonContext.Default.StoredEvent);
				if (storedEvent != null)
				{
					// This store allocates no global position. Entries written before the position became
					// nullable carry a serialized 0; that value was never measured, so it is not reported.
					events.Add(storedEvent.GlobalPosition is null ? storedEvent : storedEvent with { GlobalPosition = null });
				}

				break; // Only one field-value pair per entry
			}
		}

		return events;
	}

	[LoggerMessage(RedisEventSourcingEventId.EventsLoaded, LogLevel.Debug,
		"Loaded {EventCount} events for aggregate {AggregateId} of type {AggregateType}")]
	private partial void LogEventsLoaded(string aggregateId, string aggregateType, int eventCount);

	[LoggerMessage(RedisEventSourcingEventId.EventsAppended, LogLevel.Debug,
		"Appended {EventCount} events for aggregate {AggregateId} of type {AggregateType}, new version {NewVersion}")]
	private partial void LogEventsAppended(string aggregateId, string aggregateType, int eventCount, long newVersion);

	[LoggerMessage(RedisEventSourcingEventId.ConcurrencyConflict, LogLevel.Warning,
		"Concurrency conflict for aggregate {AggregateId} of type {AggregateType}: expected version {ExpectedVersion}, actual {ActualVersion}")]
	private partial void LogConcurrencyConflict(string aggregateId, string aggregateType, long expectedVersion, long actualVersion);
}
