// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Excalibur.Data.Redis.Diagnostics;
using Excalibur.Dispatch;

using Excalibur.Inbox.Observability;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace Excalibur.Inbox.Redis;

/// <summary>
/// Redis-based implementation of <see cref="IInboxStore"/>.
/// </summary>
/// <remarks>
/// Uses Redis SETNX (SET ... NX) for atomic first-writer-wins semantics.
/// <para>
/// Keys are formatted as <c>{KeyPrefix}:{tenant}:{messageId}:{handlerType}</c>. The tenant segment is
/// <b>always present</b>: a multi-tenant host composes the resolved tenant identifier, and a host with no
/// resolved tenant composes the framework's reserved untenanted marker, so the key shape is identical in
/// every deployment. The write, dedup, claim, and keyed-read paths are therefore isolated by construction —
/// two tenants carrying the same message id never dedup against each other. The tenant, message id, and
/// handler type are percent-escaped (<c>%</c> becomes <c>%25</c> and <c>:</c> becomes <c>%3A</c>) so a term
/// containing a colon cannot shift the segment boundaries; the key prefix is not escaped, so a
/// <c>{KeyPrefix}:*</c> pattern still matches every key. An external tool that scans, audits, or cleans
/// these keys must parse four segments and unescape the last three.
/// </para>
/// Uses Redis TTL for automatic cleanup of processed entries.
/// <para>
/// The <see cref="IInboxStoreAdmin"/> operator surface (<c>GetAllEntries</c>, <c>GetFailedEntries</c>,
/// <c>GetStatistics</c>, <c>Cleanup</c>) scans <c>{KeyPrefix}:*</c> and is <b>estate-wide by design</b>:
/// it serves operators and background services (dashboards, retention, retry processors), not the
/// per-tenant request path. A message handler depends on <see cref="IInboxStore"/>, which does not expose
/// these methods, so a per-tenant caller cannot reach a cross-tenant read or delete. This estate-wide scan
/// is a deliberate global, not an oversight — matching <c>SqlServerInboxStore</c>.
/// </para>
/// </remarks>
public sealed partial class RedisInboxStore : IInboxStore, IProcessingTrackingInboxStore, IClaimableInboxStore, ILeasedInboxStore, IInboxStoreAdmin, IAsyncDisposable
{
	// Atomic conditional delete: remove the claim only if it exists and is NOT terminal (Processed), so a
	// concurrently-finalized entry is never deleted. Mirrors the Postgres "DELETE ... WHERE status <> Processed"
	// guarantee in a single round-trip (GET-then-DEL is not atomic on its own).
	private const string ReleaseClaimScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return 0 end
		local ok, doc = pcall(cjson.decode, v)
		if ok and doc and tonumber(doc.Status) == tonumber(ARGV[1]) then return 0 end
		return redis.call('DEL', KEYS[1])
		""";

	// Atomic guarded transition for a NON-terminal mutation (Processing / Failed): replace the stored value
	// only if the entry exists AND its CURRENT persisted Status is not terminal (Processed). Prevents a
	// concurrent read-modify-write from DOWNGRADING a finalized entry back to a non-terminal state, which
	// would re-admit the message → double-processing. Returns 1 = transitioned, 0 = refused (terminal),
	// -1 = not found. ARGV[1] = Processed ordinal, ARGV[2] = new serialized document.
	private const string GuardedTransitionIfNotProcessedScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return -1 end
		local ok, doc = pcall(cjson.decode, v)
		if ok and doc and tonumber(doc.Status) == tonumber(ARGV[1]) then return 0 end
		redis.call('SET', KEYS[1], ARGV[2])
		return 1
		""";

	// Atomic finalize to the terminal Processed state: set the new value (and optional retention TTL) only if
	// the entry exists AND is not ALREADY Processed; otherwise report the existing state so the caller can
	// honor the not-found / already-processed contracts without a separate non-atomic GET. Returns 1 =
	// finalized, 0 = already Processed, -1 = not found. ARGV[1] = Processed ordinal, ARGV[2] = new value,
	// ARGV[3] = retention TTL seconds (<= 0 => no TTL).
	private const string FinalizeProcessedScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return -1 end
		local ok, doc = pcall(cjson.decode, v)
		if ok and doc and tonumber(doc.Status) == tonumber(ARGV[1]) then return 0 end
		redis.call('SET', KEYS[1], ARGV[2])
		local ttl = tonumber(ARGV[3])
		if ttl and ttl > 0 then redis.call('PEXPIRE', KEYS[1], ttl * 1000) end
		return 1
		""";

	// Atomic lease CAS. Claim IFF the entry is absent, its status is Received/Failed, or its status is Processing
	// but its lease has expired (reclaiming a dead processor). "now" comes from redis.call('TIME') (the
	// SERVER clock) so competing app instances never decide expiry with a skewed local clock. The lease
	// expiry is appended to the prepared entry JSON (LeaseExpiresAt, unix-ms). Ownership is a separate
	// fresh opaque identity: failed-entry readmission may have the SAME deadline as its predecessor.
	// Expiry is formatted as plain decimal, never Lua's potentially scientific tostring(). The body is never re-encoded by
	// CJSON: it inspects control fields only. Existing message data comes from an exact GET snapshot.
	// Returns {1, term} = applied, {0} = denied, {2} = snapshot changed (re-read before retrying).
	// ARGV[1] = prepared Processing JSON without LeaseExpiresAt; [2] = lease ms; [3..5] = status values;
	// [6] = original GET value; [7] = 1 if absent; [8] = fresh identity; [9] = retry admission.
	private const string LeaseClaimScript =
		"""
		local cur = redis.call('GET', KEYS[1])
		local t = redis.call('TIME')
		local now_ms = (tonumber(t[1]) * 1000) + math.floor(tonumber(t[2]) / 1000)
		local lease_ms = tonumber(ARGV[2])
		local received = tonumber(ARGV[3])
		local processing = tonumber(ARGV[4])
		local failed = tonumber(ARGV[5])
		local retry = ARGV[9] == '1'
		local claimable = false
		if not cur then
			claimable = not retry
		else
			local ok, doc = pcall(cjson.decode, cur)
			if ok and doc then
				local status = tonumber(doc.Status)
				if status == received then
					claimable = not retry
				elseif status == failed then
					claimable = true
				elseif status == processing then
					-- A Processing entry is reclaimable ONLY if it carries an EXPIRED lease (a dead
					-- processor). A nil LeaseExpiresAt means a live claim with no lease (e.g. the non-lease
					-- MarkProcessing path) — treat it as LIVE, never reclaimable, or two claimants could both
					-- admit the same message (double-processing).
					local exp = tonumber(doc.LeaseExpiresAt)
					if (exp ~= nil) and (exp < now_ms) then claimable = true end
				end
			end
		end
		if not claimable then return {0} end
		if cur then
			if ARGV[7] == '1' or cur ~= ARGV[6] then return {2} end
		elseif ARGV[7] ~= '1' then
			return {2}
		end
		local expiresAt = now_ms + lease_ms
		local expiry = string.format('%.0f', expiresAt)
		local replacement = string.sub(ARGV[1], 1, -2) .. ',"LeaseExpiresAt":' .. expiry .. ',"LeaseToken":' .. cjson.encode(ARGV[8]) .. '}'
		redis.call('SET', KEYS[1], replacement)
		return {1, ARGV[8]}
		""";

	// Atomic finalize to Processed. NOT fenced by the term: the handler's effects happened whoever holds the
	// lease now, so the processed mark is recorded by whoever finishes and never undone. The written document
	// carries no LeaseExpiresAt, so a successor's term no longer matches and its failure cannot clear the mark.
	// KEYS[1] = entry key. ARGV[1] = caller's term (unused). ARGV[2] = new serialized Processed document.
	// ARGV[3] = retention TTL seconds (<= 0 => no TTL). ARGV[4] = the Processed status value.
	// Returns 1 = the entry is Processed (now or already), 0 = no entry.
	private const string LeaseCompleteScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return 0 end
		local ok, doc = pcall(cjson.decode, v)
		if not ok or not doc then return 0 end
		if tonumber(doc.Status) == tonumber(ARGV[4]) then return 1 end
		redis.call('SET', KEYS[1], ARGV[2])
		local ttl = tonumber(ARGV[3])
		if ttl and ttl > 0 then redis.call('PEXPIRE', KEYS[1], ttl * 1000) end
		return 1
		""";

	// Atomic lease-fenced transition to Failed. The replacement is derived from the exact stored
	// snapshot, preserving the message and incrementing that snapshot's RetryCount once. It carries no
	// LeaseExpiresAt or LeaseToken, so an applied failure clears ownership. No expiry check: an unreclaimed holder may
	// still record its failure. ARGV[1] = term; [2] = prepared Failed JSON; [3] = original GET value.
	// ARGV[4] = Processing; [5] = compare count; [6] = acquired count. Tokens stay opaque strings.
	// Returns 1 = applied, 0 = stale term / missing, 2 = snapshot changed (re-read before retrying).
	private const string LeaseFailScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return 0 end
		local ok, doc = pcall(cjson.decode, v)
		if not ok or not doc then return 0 end
		if tonumber(doc.Status) ~= tonumber(ARGV[4]) or doc.LeaseToken ~= ARGV[1] then return 0 end
		if ARGV[5] == '1' and (tonumber(doc.RetryCount) or 0) ~= tonumber(ARGV[6]) then return 0 end
		if v ~= ARGV[3] then return 2 end
		redis.call('SET', KEYS[1], ARGV[2])
		return 1
		""";

	private static readonly CompositeFormat EntryAlreadyExistsFormat =
		CompositeFormat.Parse("Inbox entry already exists for message '{0}' and handler '{1}'.");

	private static readonly CompositeFormat EntryNotFoundFormat =
		CompositeFormat.Parse("Inbox entry not found for message '{0}' and handler '{1}'.");

	private static readonly CompositeFormat EntryAlreadyProcessedFormat =
		CompositeFormat.Parse("Inbox entry already processed for message '{0}' and handler '{1}'.");

	private readonly RedisInboxOptions _options;
	private readonly ILogger<RedisInboxStore> _logger;

	// Ambient tenant context. The tenant is composed INTO the Redis key (via GetKey) so two tenants'
	// identical (messageId, handlerType) never collide on the dedup key, and stamped on write. TenantScope
	// is total, so there is no "no tenant" case: a host with no resolved tenant composes the reserved
	// untenanted sentinel and the key carries the same four segments as a tenanted one.
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);


	private ConnectionMultiplexer? _connection;
	private IDatabase? _database;
	private bool _ownsConnection;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="RedisInboxStore"/> class.
	/// </summary>
	/// <param name="options">The Redis inbox options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public RedisInboxStore(
		IOptions<RedisInboxOptions> options,
		ILogger<RedisInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_options.Validate();
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		LogDeduplicationWindow();
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="RedisInboxStore"/> class with an existing connection.
	/// </summary>
	/// <param name="connection">An existing Redis connection multiplexer.</param>
	/// <param name="options">The Redis inbox options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public RedisInboxStore(
		ConnectionMultiplexer connection,
		IOptions<RedisInboxOptions> options,
		ILogger<RedisInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_connection = connection;
		_options = options.Value;
		_options.Validate();
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_database = connection.GetDatabase(_options.DatabaseId);
		LogDeduplicationWindow();
	}

	/// <summary>
	/// States the deduplication window once, at construction.
	/// </summary>
	/// <remarks>
	/// The processed mark is what makes a redelivery a duplicate, so a mark that has EXPIRED cannot
	/// suppress anything: a redelivery arriving after this window is indistinguishable from a first
	/// delivery and the handler runs again, reporting success. Nothing reports the moment a mark expires,
	/// which is why the window is disclosed at start-up instead — an operator who never chose this number
	/// would otherwise discover it only from a handler that ran twice. The store is a singleton, so this
	/// runs once per process and costs nothing per message.
	/// </remarks>
	private void LogDeduplicationWindow()
	{
		if (_options.DefaultTtlSeconds <= 0)
		{
			_logger.LogInformation(
				"Redis inbox deduplication marks never expire (DefaultTtlSeconds = {Ttl}), so the duplicate "
				+ "window is unbounded and marks accumulate until something removes them.",
				_options.DefaultTtlSeconds);
			return;
		}

		_logger.LogInformation(
			"Redis inbox deduplication marks expire after {Window} (DefaultTtlSeconds = {Ttl}). A redelivery "
			+ "arriving later than this re-runs the handler and reports success. Raise it above the longest "
			+ "dead-letter replay, broker redrive or consumer-group offset reset you operate, or set 0 to "
			+ "disable expiry.",
			TimeSpan.FromSeconds(_options.DefaultTtlSeconds),
			_options.DefaultTtlSeconds);
	}

	// The tenant to stamp on a written row. The ambient scope always binds a concrete term, so a written
	// row always carries one.
	private string StampTenant()
	{
		var scope = CurrentTenantScope;
		return scope.TenantId;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry> CreateEntryAsync(
		string messageId,
		string handlerType,
		string messageType,
		byte[] payload,
		IDictionary<string, object> metadata,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
		ArgumentNullException.ThrowIfNull(payload);
		ArgumentNullException.ThrowIfNull(metadata);

		using var activity = InboxActivitySource.StartCreateEntryActivity(messageId, handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var entry = new InboxEntry(messageId, handlerType, messageType, payload, metadata);
		var key = GetKey(messageId, handlerType);
		var value = SerializeEntry(entry);

		// Use SETNX for atomic first-writer-wins
		var wasSet = await db.StringSetAsync(
			key,
			value,
			when: When.NotExists).ConfigureAwait(false);

		if (!wasSet)
		{
			throw new InvalidOperationException(
				string.Format(
					CultureInfo.InvariantCulture,
					EntryAlreadyExistsFormat,
					messageId,
					handlerType));
		}

		// NO TTL on a freshly-created (non-terminal, Received) entry — same reasoning as TryClaimAsync: a
		// retention TTL on an in-flight entry could expire before the handler finishes and finalizes it,
		// re-admitting the message → double-processing. The retention TTL is applied only on the terminal
		// Processed transition. Aligns with the other inbox providers.

		LogCreatedEntry(_logger, messageId, handlerType, null);
		return entry;
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			throw new InvalidOperationException(
				string.Format(
					CultureInfo.InvariantCulture,
					EntryNotFoundFormat,
					messageId,
					handlerType));
		}

		var entry = DeserializeEntry(value!);
		entry.MarkProcessed();

		// Atomic finalize: refuse if the entry was concurrently finalized (already Processed) or removed, so the
		// not-found / already-processed contracts hold even under concurrent finalizers (no GET-then-SET race).
		var finalizeResult = (long)await db.ScriptEvaluateAsync(
			FinalizeProcessedScript,
			[key],
			[(int)InboxStatus.Processed, SerializeEntry(entry), _options.DefaultTtlSeconds]).ConfigureAwait(false);

		if (finalizeResult == -1)
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, EntryNotFoundFormat, messageId, handlerType));
		}

		if (finalizeResult == 0)
		{
			throw new InvalidOperationException(
				string.Format(CultureInfo.InvariantCulture, EntryAlreadyProcessedFormat, messageId, handlerType));
		}

		LogProcessedEntry(_logger, messageId, handlerType, null);
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessingAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			throw new InvalidOperationException(
				string.Format(
					CultureInfo.InvariantCulture,
					EntryNotFoundFormat,
					messageId,
					handlerType));
		}

		var entry = DeserializeEntry(value!);
		entry.MarkProcessing();

		// Atomic guarded write: never downgrade a concurrently-finalized (Processed) entry back to Processing,
		// which would re-admit the message → double-processing. Refused (terminal) → no-op.
		var transitionResult = (long)await db.ScriptEvaluateAsync(
			GuardedTransitionIfNotProcessedScript,
			[key],
			[(int)InboxStatus.Processed, SerializeEntry(entry)]).ConfigureAwait(false);

		if (transitionResult == 1)
		{
			_logger.LogDebug("Marked inbox entry as processing for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug(
				"Skipped Processing transition for message {MessageId} and handler {HandlerType} (entry finalized or removed concurrently)",
				messageId, handlerType);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);

		// Create a minimal entry for the processed record
		var entry = new InboxEntry
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = InboxStatus.Processed,
			ProcessedAt = DateTimeOffset.UtcNow
		};

		var value = SerializeEntry(entry);

		// Use SETNX for atomic first-writer-wins. Value + retention TTL are written in a SINGLE
		// atomic SET so a crash between the two cannot leave a terminal (Processed) entry with no
		// expiry — an immortal dedup key. This is the terminal transition, so the retention TTL is safe.
		var expiry = _options.DefaultTtlSeconds > 0
			? TimeSpan.FromSeconds(_options.DefaultTtlSeconds)
			: (TimeSpan?)null;

		var wasSet = await db.StringSetAsync(
			key,
			value,
			expiry,
			when: When.NotExists).ConfigureAwait(false);

		if (wasSet)
		{
			LogTryMarkProcessedSuccess(_logger, messageId, handlerType, null);
			return true;
		}

		LogTryMarkProcessedDuplicate(_logger, messageId, handlerType, null);
		return false;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);
		var key = GetKey(messageId, handlerType);

		// Atomic first-writer-wins claim into the NON-TERMINAL Processing state via SET NX. true => claim
		// acquired; false => an entry already exists (already claimed/processed) => duplicate. The claim is a
		// placeholder finalized via MarkProcessedAsync (Processing -> Processed) and removed via ReleaseAsync.
		var entry = new InboxEntry
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = InboxStatus.Processing,
			ReceivedAt = DateTimeOffset.UtcNow,
		};

		var claimed = await db.StringSetAsync(key, SerializeEntry(entry), when: When.NotExists).ConfigureAwait(false);

		// NO TTL on a non-terminal (Processing) claim: the retention TTL is only applied once the entry
		// reaches the terminal Processed state (MarkProcessedAsync / TryMarkAsProcessedAsync). A TTL on the
		// transient claim would let the dedup key expire while the handler is still running (handler
		// runtime > TTL), re-admitting the message → double-processing. On handler failure the claim is
		// removed via ReleaseAsync. Aligns with the other inbox providers.

		if (claimed)
		{
			_logger.LogDebug("Claimed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Claim denied (already claimed/processed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return claimed;
	}

	/// <inheritdoc/>
	public async ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken)
	{
		var acquired = await AcquireLeaseCoreAsync(messageId, handlerType, leaseDuration, null, default, cancellationToken)
			.ConfigureAwait(false);
		return acquired?.Token;
	}

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken) =>
		AcquireLeaseCoreAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, cancellationToken);

	private async ValueTask<InboxRetryLease?> AcquireLeaseCoreAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int? maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken,
		bool recovery = false)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
		if (maxAttempts is { } ceiling)
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ceiling);
		}

		cancellationToken.ThrowIfCancellationRequested();
		var tenant = CurrentTenantScope;
		var key = GetKey(tenant.TenantId, messageId, handlerType);
		var db = await GetDatabaseAsync().ConfigureAwait(false);
		// As with the document providers, uniqueness assumes independent GUID identities. Keeping
		// identity separate also avoids reuse after a failed entry is deleted and recreated.
		var ownership = Guid.NewGuid().ToString("N");

		while (true)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var snapshot = await db.StringGetAsync(key).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			var source = snapshot;
			if (snapshot.IsNull)
			{
				if (maxAttempts.HasValue || recovery)
				{
					return null;
				}

				// The lease API receives no payload for a previously unseen key. Preserve its existing
				// placeholder semantics, while stamping the tenant captured before the first await.
				source = SerializeEntry(new InboxEntry
				{
					MessageId = messageId,
					HandlerType = handlerType,
					MessageType = "Unknown",
					Status = InboxStatus.Processing,
					ReceivedAt = DateTimeOffset.UtcNow,
				}, tenant.TenantId);
			}

			byte[] replacement;
			int retryCount;
			using (var document = JsonDocument.Parse((byte[])source!))
			{
				retryCount = document.RootElement.TryGetProperty("RetryCount", out var count) && count.ValueKind != JsonValueKind.Null
					? count.GetInt32() : 0;
				if ((maxAttempts is { } maximum && retryCount >= maximum)
					|| ((maxAttempts.HasValue || recovery) && document.RootElement.TryGetProperty("LastAttemptAt", out var lastAttempt)
						&& lastAttempt.ValueKind != JsonValueKind.Null && lastAttempt.GetDateTimeOffset() >= lastAttemptBefore)
					|| (recovery && ReadRecoveryDisposition(document.RootElement) != InboxRecoveryDisposition.None))
				{
					return null;
				}

				// Lua compares this exact snapshot before writing. Both eligibility and the returned
				// count therefore belong to the successful atomic transition, not to a later read.
				replacement = PatchLeaseDocument(document.RootElement);
			}
			cancellationToken.ThrowIfCancellationRequested();
			var result = (RedisResult[])(await db.ScriptEvaluateAsync(
				LeaseClaimScript,
				[key],
				[
					replacement,
					(long)leaseDuration.TotalMilliseconds,
					(int)InboxStatus.Received,
					(int)InboxStatus.Processing,
					(int)InboxStatus.Failed,
					snapshot.IsNull ? string.Empty : snapshot,
					snapshot.IsNull ? 1 : 0,
					ownership,
					maxAttempts.HasValue || recovery ? 1 : 0,
				]).ConfigureAwait(false))!;

			switch ((long)result[0])
			{
				case 2:
					// A competing mutation made this replacement obsolete. Rebuild from its current
					// message; neither contention nor an ambiguous network failure is an admission denial.
					continue;
				case 0:
					_logger.LogDebug("Lease-claim denied (live lease or processed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
					return null;
				case 1:
					_logger.LogDebug("Lease-claimed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
					return new InboxRetryLease(new LeaseToken((string)result[1]!), retryCount);
				default:
					throw new InvalidOperationException("Redis returned an unknown inbox lease transition outcome.");
			}
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> CompleteAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);
		var key = GetKey(messageId, handlerType);

		var entry = new InboxEntry
		{
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			Status = InboxStatus.Processed,
			ProcessedAt = DateTimeOffset.UtcNow,
		};

		var result = (long)await db.ScriptEvaluateAsync(
			LeaseCompleteScript,
			[key],
			[
				lease.Value,
				SerializeEntry(entry),
				_options.DefaultTtlSeconds,
				(int)InboxStatus.Processed
			]).ConfigureAwait(false);

		var completed = result == 1;

		if (completed)
		{
			_logger.LogDebug("Lease-completed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Lease-complete found no entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return completed;
	}

	/// <inheritdoc/>
	public ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken) =>
		FailCoreAsync(messageId, handlerType, lease, null, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
	{
		if (nextAttemptAt is not null)
		{
			throw new NotSupportedException("Redis inbox retry admission uses the last-attempt floor and does not persist a per-entry retry schedule.");
		}

		return FailCoreAsync(messageId, handlerType, lease.Token, lease.RetryCount, errorMessage, cancellationToken);
	}

	private async ValueTask<bool> FailCoreAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		int? expectedRetryCount,
		string errorMessage,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		cancellationToken.ThrowIfCancellationRequested();
		if (string.IsNullOrEmpty(lease.Value))
		{
			return false;
		}

		var tenant = CurrentTenantScope;
		var key = GetKey(tenant.TenantId, messageId, handlerType);
		var db = await GetDatabaseAsync().ConfigureAwait(false);

		while (true)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var snapshot = await db.StringGetAsync(key).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			if (snapshot.IsNull)
			{
				_logger.LogDebug("Lease-fail refused (stale term or missing entry) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
				return false;
			}

			var replacement = snapshot;
			using (var document = JsonDocument.Parse((byte[])snapshot!))
			{
				if (document.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Processing
					&& document.RootElement.TryGetProperty("LeaseToken", out var ownership)
					&& ownership.ValueKind == JsonValueKind.String
					&& ownership.GetString() == lease.Value
					&& (!expectedRetryCount.HasValue
						|| (document.RootElement.TryGetProperty("RetryCount", out var count) && count.ValueKind != JsonValueKind.Null
							? count.GetInt32() : 0) == expectedRetryCount.Value))
				{
					// Only prepare an increment for this holder. A stale caller must still be refused when
					// its successor has exhausted the integer counter. Lua validates the term again atomically.
					replacement = PatchLeaseDocument(document.RootElement, errorMessage);
				}
			}

			cancellationToken.ThrowIfCancellationRequested();
			var result = (long)await db.ScriptEvaluateAsync(
				LeaseFailScript,
				[key],
				[lease.Value, replacement, snapshot, (int)InboxStatus.Processing, expectedRetryCount.HasValue ? 1 : 0,
					expectedRetryCount.GetValueOrDefault()]).ConfigureAwait(false);
			if (result == 2)
			{
				continue;
			}

			var recorded = result == 1;
			if (recorded)
			{
				LogFailedEntry(_logger, messageId, handlerType, errorMessage, null);
			}
			else
			{
				_logger.LogDebug("Lease-fail refused (stale term or missing entry) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
			}

			return recorded;
		}
	}

	/// <inheritdoc/>
	public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);
		var key = GetKey(messageId, handlerType);

		// Atomically remove the non-terminal claim so a redelivery can re-admit; the Lua guard never deletes a
		// finalized (Processed) entry. No-op if already removed or never claimed.
		_ = await db.ScriptEvaluateAsync(
			ReleaseClaimScript,
			[key],
			[(int)InboxStatus.Processed]).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartExistsActivity(messageId, handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			return false;
		}

		var entry = DeserializeEntry(value!);
		return entry.Status == InboxStatus.Processed;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			return null;
		}

		return DeserializeEntry(value!);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var key = GetKey(messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			// REPORTED, NOT THROWN. This used to raise InvalidOperationException while the SQL stores
			// affected zero rows in silence, so no caller could be written correct against both. The call
			// is issued from inside a drain's failure handling, where an exception abandons every other
			// entry the caller still holds -- a refusal on one entry must cost that entry only.
			//
			// Absence is the ONE branch this read decides rather than the script below, and it cannot
			// mislead: there is no stored value to mutate, so the write cannot be attempted at all. An
			// entry created in the window between this read and the script is Received, which the claim
			// path admits anyway, so nothing is stranded by naming it absent here.
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		var entry = DeserializeEntry(value!);
		entry.MarkFailed(errorMessage);

		// Atomic guarded write: never downgrade a concurrently-finalized (Processed) entry to Failed. The
		// script's own return code is what classifies the call -- 1 written, 0 refused as already
		// Processed, -1 vanished between the read above and the script -- so the refusal is decided inside
		// the same server-side invocation that would otherwise have performed the write, never by reading
		// the entry back afterwards.
		var code = (long)await db.ScriptEvaluateAsync(
			GuardedTransitionIfNotProcessedScript,
			[key],
			[(int)InboxStatus.Processed, SerializeEntry(entry)]).ConfigureAwait(false);

		if (code < 0)
		{
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (code == 0)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		LogFailedEntry(_logger, messageId, handlerType, errorMessage, null);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		// THE TENANT IS THE CALLER'S, NOT THE AMBIENT ONE. A caller reading the estate-wide drain sees
		// entries from every partition, so a key composed from ambient context would address a different
		// partition than the read that produced the entry, with nothing in either signature to say so.
		var key = GetKey(tenant.TenantId, messageId, handlerType);
		var value = await db.StringGetAsync(key).ConfigureAwait(false);

		if (value.IsNullOrEmpty)
		{
			// REPORTED, NOT THROWN. This used to raise InvalidOperationException while the SQL stores
			// affected zero rows in silence, so no caller could be written correct against both. The call
			// is issued from inside a drain's failure handling, where an exception abandons every other
			// entry the caller still holds -- a refusal on one entry must cost that entry only.
			//
			// Absence is the ONE branch this read decides rather than the script below, and it cannot
			// mislead: there is no stored value to mutate, so the write cannot be attempted at all. An
			// entry created in the window between this read and the script is Received, which the claim
			// path admits anyway, so nothing is stranded by naming it absent here.
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		var entry = DeserializeEntry(value!);

		// Set the retry count EXACTLY (no increment) so a transient short-circuit leaves the entry
		// re-admittable without consuming a delivery attempt.
		entry.Status = InboxStatus.Failed;
		entry.LastError = errorMessage;
		entry.RetryCount = retryCount;
		entry.LastAttemptAt = DateTimeOffset.UtcNow;
		entry.RecoveryDisposition = InboxRecoveryDisposition.None;

		// Atomic guarded write: never downgrade a concurrently-finalized (Processed) entry to Failed. The
		// script's own return code is what classifies the call -- 1 written, 0 refused as already
		// Processed, -1 vanished between the read above and the script -- so the refusal is decided inside
		// the same server-side invocation that would otherwise have performed the write, never by reading
		// the entry back afterwards.
		var code = (long)await db.ScriptEvaluateAsync(
			GuardedTransitionIfNotProcessedScript,
			[key],
			[(int)InboxStatus.Processed, SerializeEntry(entry)]).ConfigureAwait(false);

		if (code < 0)
		{
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (code == 0)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		LogFailedEntry(_logger, messageId, handlerType, errorMessage, null);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var entries = new List<InboxEntry>();
		var pattern = $"{_options.KeyPrefix}:*";

		// The drain's re-admission predicate. A Failed entry is retryable, and so is a Processing entry
		// whose lease has run out: that is a processor that died holding the entry, and admitting it is the
		// only way it ever reaches a terminal state. Without the expired-lease arm, leasing the drain would
		// move an entry to Processing and never select it again -- trading a duplicate dispatch for a
		// permanently stranded entry, which is the worse failure.
		//
		// This comparison uses the app clock while the lease CAS uses the SERVER clock, and that asymmetry
		// is safe BECAUSE this read is not the fence. A skewed reader can only offer an entry early or late;
		// the Lua compare-and-set still refuses it while the lease is genuinely live, so a duplicate
		// dispatch remains impossible. Only the fence needs the single skew-free clock.
		var nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

		foreach (var (entry, leaseExpiresAt) in await ReadAllDocumentsAsync(db, pattern, cancellationToken).ConfigureAwait(false))
		{
			// A null lease means a claim taken through the lease-less overload, which is held until its own
			// caller finalises or releases it. Absent is "no expiry", never "expired".
			var retryEligible = entry.Status == InboxStatus.Failed
				|| (entry.Status == InboxStatus.Processing && leaseExpiresAt is { } expiry && expiry < nowUnixMs);

			if (retryEligible && entry.RetryCount < maxRetries)
			{
				if (!olderThan.HasValue || entry.LastAttemptAt < olderThan)
				{
					entries.Add(entry);
					if (entries.Count >= batchSize)
					{
						break;
					}
				}
			}
		}

		return entries;
	}

	/// <summary>
	/// Enumerates every entry under <paramref name="pattern"/> using a SCAN to collect the keys and a
	/// single <c>MGET</c> (<c>IDatabase.StringGetAsync</c>) round-trip to
	/// read the values, rather than one <c>StringGetAsync</c> await per key (N round-trips).
	/// </summary>
	private async Task<List<InboxEntry>> ReadAllEntriesAsync(
		IDatabase db,
		string pattern,
		CancellationToken cancellationToken)
	{
		var documents = await ReadAllDocumentsAsync(db, pattern, cancellationToken).ConfigureAwait(false);
		var mapped = new List<InboxEntry>(documents.Count);

		foreach (var (entry, _) in documents)
		{
			mapped.Add(entry);
		}

		return mapped;
	}

	/// <summary>
	/// The same scan as <see cref="ReadAllEntriesAsync"/>, but keeping each entry's lease term alongside it.
	/// </summary>
	/// <remarks>
	/// <see cref="InboxEntry"/> carries no lease term, so a caller that must distinguish a live claim from a
	/// dead processor's expired one cannot do it from the mapped entry alone. Only the retry drain's read
	/// needs that; every other caller uses the mapped overload above.
	/// </remarks>
	private async Task<List<(InboxEntry Entry, long? LeaseExpiresAt)>> ReadAllDocumentsAsync(
		IDatabase db,
		string pattern,
		CancellationToken cancellationToken)
	{
		var keys = new List<RedisKey>();
		await foreach (var key in ScanKeysAsync(pattern).ConfigureAwait(false))
		{
			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}

			keys.Add(key);
		}

		if (keys.Count == 0)
		{
			return [];
		}

		// Single MGET round-trip for all scanned keys.
		var values = await db.StringGetAsync(keys.ToArray()).ConfigureAwait(false);

		var entries = new List<(InboxEntry Entry, long? LeaseExpiresAt)>(values.Length);
		foreach (var value in values)
		{
			if (!value.IsNullOrEmpty)
			{
				entries.Add(DeserializeDocument(value!));
			}
		}

		return entries;
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken)
	{
		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var pattern = $"{_options.KeyPrefix}:*";
		return await ReadAllEntriesAsync(db, pattern, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var total = 0;
		var processed = 0;
		var failed = 0;
		var pending = 0;

		var pattern = $"{_options.KeyPrefix}:*";

		foreach (var entry in await ReadAllEntriesAsync(db, pattern, cancellationToken).ConfigureAwait(false))
		{
			total++;

			switch (entry.Status)
			{
				case InboxStatus.Processed:
					processed++;
					break;

				case InboxStatus.Failed:
					failed++;
					break;

				case InboxStatus.Received:
				case InboxStatus.Processing:
					pending++;
					break;

				default:
					pending++;
					break;
			}
		}

		return new InboxStatistics { TotalEntries = total, ProcessedEntries = processed, FailedEntries = failed, PendingEntries = pending };
	}

	/// <inheritdoc/>
	public async ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartCleanupActivity();

		var db = await GetDatabaseAsync().ConfigureAwait(false);

		var cutoff = olderThan;
		var deleted = 0;
		var pattern = $"{_options.KeyPrefix}:*";

		const int scanChunkSize = 256;
		var buffer = new List<RedisKey>(scanChunkSize);

		await foreach (var key in ScanKeysAsync(pattern).ConfigureAwait(false))
		{
			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}

			buffer.Add(key);
			if (buffer.Count >= scanChunkSize)
			{
				deleted += await CleanupExpiredChunkAsync(db, buffer, cutoff).ConfigureAwait(false);
				buffer.Clear();
			}
		}

		if (buffer.Count > 0 && !cancellationToken.IsCancellationRequested)
		{
			deleted += await CleanupExpiredChunkAsync(db, buffer, cutoff).ConfigureAwait(false);
		}

		LogCleanedUpEntries(_logger, deleted, null);
		return deleted;
	}

	/// <summary>
	/// MGETs a batch of scanned keys in one pipelined round-trip, then pipelines the deletes for the
	/// entries eligible for cleanup — avoiding a per-key GET+DELETE network RTT during SCAN iteration.
	/// </summary>
	private async Task<int> CleanupExpiredChunkAsync(IDatabase db, IReadOnlyList<RedisKey> keys, DateTimeOffset cutoff)
	{
		var values = await db.StringGetAsync([.. keys]).ConfigureAwait(false);

		var toDelete = new List<RedisKey>(keys.Count);
		for (var i = 0; i < values.Length; i++)
		{
			var value = values[i];
			if (value.IsNullOrEmpty)
			{
				continue;
			}

			var entry = DeserializeEntry(value!);
			if (entry.Status == InboxStatus.Processed && entry.ProcessedAt.HasValue && entry.ProcessedAt < cutoff)
			{
				toDelete.Add(keys[i]);
			}
		}

		if (toDelete.Count == 0)
		{
			return 0;
		}

		var deleteTasks = new Task<bool>[toDelete.Count];
		for (var i = 0; i < toDelete.Count; i++)
		{
			deleteTasks[i] = db.KeyDeleteAsync(toDelete[i]);
		}

		var results = await Task.WhenAll(deleteTasks).ConfigureAwait(false);

		var deleted = 0;
		foreach (var removed in results)
		{
			if (removed)
			{
				deleted++;
			}
		}

		return deleted;
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		// Only tear down a multiplexer this store created. A caller-supplied multiplexer is shared and
		// owned by the caller — disposing it here would break other consumers of the same connection.
		if (_ownsConnection && _connection != null)
		{
			await _connection.CloseAsync().ConfigureAwait(false);
			_connection.Dispose();
		}
	}

	// Copy JSON values without materializing arbitrary metadata or rounding numbers through CJSON.
	// Every owned-field occurrence is omitted, including escaped aliases, then emitted once. Unknown
	// fields, nested values and case-distinct names remain part of the persisted message.
	private static byte[] PatchLeaseDocument(JsonElement document, string? errorMessage = null)
	{
		var failing = errorMessage is not null;
		var retryCount = 0;
		if (failing)
		{
			retryCount = document.TryGetProperty("RetryCount", out var retry) && retry.ValueKind != JsonValueKind.Null
				? retry.GetInt32()
				: 0;
			retryCount = checked(retryCount + 1);
		}

		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var property in document.EnumerateObject())
			{
				if (property.NameEquals("Status") || property.NameEquals("LeaseExpiresAt") || property.NameEquals("LeaseToken")
					|| property.NameEquals("RecoveryDisposition")
					|| (failing && (property.NameEquals("RetryCount") || property.NameEquals("LastError")
						|| property.NameEquals("LastAttemptAt"))))
				{
					continue;
				}

				property.WriteTo(writer);
			}

			writer.WriteNumber("Status", (int)(failing ? InboxStatus.Failed : InboxStatus.Processing));
			writer.WriteNumber("RecoveryDisposition", (int)InboxRecoveryDisposition.None);
			if (failing)
			{
				writer.WriteNumber("RetryCount", retryCount);
				writer.WriteString("LastError", errorMessage);
				writer.WriteString("LastAttemptAt", DateTimeOffset.UtcNow);
			}

			writer.WriteEndObject();
		}

		return buffer.WrittenSpan.ToArray();
	}

	private string SerializeEntry(InboxEntry entry, string? tenantId = null)
	{
		var document = new RedisInboxDocument
		{
			MessageId = entry.MessageId,
			HandlerType = entry.HandlerType,
			MessageType = entry.MessageType,
			Payload = entry.Payload,
			Metadata = new Dictionary<string, object>(entry.Metadata, StringComparer.Ordinal),
			ReceivedAt = entry.ReceivedAt,
			ProcessedAt = entry.ProcessedAt,
			Status = (int)entry.Status,
			RecoveryDisposition = (int)entry.RecoveryDisposition,
			LastError = entry.LastError,
			RetryCount = entry.RetryCount,
			LastAttemptAt = entry.LastAttemptAt,
			CorrelationId = entry.CorrelationId,
			TenantId = tenantId ?? StampTenant(),
			Source = entry.Source
		};

		return RedisInboxJson.Serialize(document);
	}

	private static InboxEntry DeserializeEntry(string json) => DeserializeDocument(json).Entry;

	/// <summary>
	/// Deserializes an entry together with its lease term, which <see cref="InboxEntry"/> does not carry.
	/// </summary>
	private static (InboxEntry Entry, long? LeaseExpiresAt) DeserializeDocument(string json)
	{
		var document = RedisInboxJson.Deserialize(json);

		var metadata = document.Metadata ?? new Dictionary<string, object>(StringComparer.Ordinal);

		var entry = new InboxEntry
		{
			MessageId = document.MessageId,
			HandlerType = document.HandlerType,
			MessageType = document.MessageType,
			Payload = document.Payload ?? [],
			Metadata = metadata,
			ReceivedAt = document.ReceivedAt,
			ProcessedAt = document.ProcessedAt,
			Status = (InboxStatus)document.Status,
			RecoveryDisposition = (InboxRecoveryDisposition)document.RecoveryDisposition,
			LastError = document.LastError,
			RetryCount = document.RetryCount,
			LastAttemptAt = document.LastAttemptAt,
			CorrelationId = document.CorrelationId,
			TenantId = document.TenantId,
			Source = document.Source
		};

		return (entry, document.LeaseExpiresAt);
	}

	[LoggerMessage(DataRedisEventId.InboxEntryCreated, LogLevel.Debug,
		"Created inbox entry for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogCreatedEntry(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataRedisEventId.InboxEntryProcessed, LogLevel.Debug,
		"Marked inbox entry as processed for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogProcessedEntry(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataRedisEventId.InboxTryMarkProcessedSuccess, LogLevel.Debug,
		"TryMarkAsProcessed succeeded for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogTryMarkProcessedSuccess(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataRedisEventId.InboxTryMarkProcessedDuplicate, LogLevel.Debug,
		"TryMarkAsProcessed detected duplicate for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogTryMarkProcessedDuplicate(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataRedisEventId.InboxEntryFailed, LogLevel.Warning,
		"Marked inbox entry as failed for message '{MessageId}' and handler '{HandlerType}': {ErrorMessage}")]
	private static partial void LogFailedEntry(ILogger logger, string messageId, string handlerType, string errorMessage,
		Exception? exception);

	[LoggerMessage(DataRedisEventId.InboxCleanedUp, LogLevel.Information, "Cleaned up {Count} inbox entries")]
	private static partial void LogCleanedUpEntries(ILogger logger, int count, Exception? exception);

	// Composes the tenant INTO the Redis key, so the dedup/claim key — and thus every keyed read/write — is
	// tenant-isolated by construction. An untenanted deployment composes the reserved sentinel, so the key
	// shape is the same in every deployment and a single-tenant host cannot collide with a tenanted one.
	private string GetKey(string messageId, string handlerType)
		=> GetKey(CurrentTenantScope.TenantId, messageId, handlerType);

	// The tenant-EXPLICIT composition. Required wherever a key is built for an entry that may belong to a
	// tenant other than the caller's -- the administrative mark-failed is handed the partition rather than
	// resolving one, because the entry it addresses came off an estate-wide read.
	private string GetKey(string tenantId, string messageId, string handlerType)
	{
		// The configured prefix is concatenated OUTSIDE the composition: it is a deployment-chosen literal,
		// not an identity term, and composing it as a segment would escape a prefix the operator expects to
		// see verbatim in the keyspace.
		return _options.KeyPrefix + ":"
			+ SegmentedKey.Compose(tenantId, messageId, handlerType);
	}

	// The ':' joining the terms is not injective on its own. Neither the tenant term nor the message id is
	// validated against any charset -- both are caller data -- so tenant "a:b" with message "c" and tenant
	// "a" with message "b:c" both composed the same Redis key and shared one entry. This is the dedup key,
	// so the collision does not surface as an error: the second message reads as already-processed and is
	// dropped, silently, across a tenant boundary.
	//
	// '%' is escaped FIRST and is what makes the encoding reversible. Escaping only ':' would map the
	// distinct terms "a:b" and "a%3Ab" onto one key -- a collision introduced by the escaping itself.
	//
	// The KeyPrefix is deliberately NOT escaped. It is configuration rather than caller data, it is
	// constant within a deployment so it cannot vary a key across messages, and the maintenance scans
	// match on "{KeyPrefix}:*" -- escaping it would break that pattern for a prefix containing a colon.
	//
	// This is deliberately a no-op for any term containing neither '%' nor ':'. The key is PERSISTED, so an
	// encoding that moved every existing key would orphan every in-flight dedup record on upgrade and
	// re-deliver already-processed messages. Only the previously-ambiguous keys change.
	private static string EscapeSegment(string value) =>
		SegmentedKey.Escape(value);

	/// <summary>
	/// Ensures the Redis connection is established and returns the database instance.
	/// </summary>
	private async Task<IDatabase> GetDatabaseAsync()
	{
		if (_database != null)
		{
			return _database;
		}

		var configOptions = ConfigurationOptions.Parse(_options.ConnectionString);
		configOptions.ConnectTimeout = _options.ConnectTimeoutMs;
		configOptions.SyncTimeout = _options.SyncTimeoutMs;
		configOptions.AbortOnConnectFail = _options.AbortOnConnectFail;
		configOptions.Ssl = _options.UseSsl;

		if (!string.IsNullOrEmpty(_options.Password))
		{
			configOptions.Password = _options.Password;
		}

		_connection = await ConnectionMultiplexer.ConnectAsync(configOptions).ConfigureAwait(false);
		_ownsConnection = true;
		_database = _connection.GetDatabase(_options.DatabaseId);
		return _database;
	}

	private async IAsyncEnumerable<RedisKey> ScanKeysAsync(string pattern)
	{
		var connection = _connection;
		if (connection == null)
		{
			yield break;
		}

		var server = connection.GetServers().FirstOrDefault();
		if (server == null)
		{
			yield break;
		}

		await foreach (var key in server.KeysAsync(_options.DatabaseId, pattern).ConfigureAwait(false))
		{
			yield return key;
		}
	}
}

/// <summary>
/// Internal document model for Redis serialization.
/// </summary>
internal sealed class RedisInboxDocument
{
	public string MessageId { get; set; } = string.Empty;
	public string HandlerType { get; set; } = string.Empty;
	public string MessageType { get; set; } = string.Empty;
	public byte[]? Payload { get; set; }
	public Dictionary<string, object>? Metadata { get; set; }
	public DateTimeOffset ReceivedAt { get; set; }
	public DateTimeOffset? ProcessedAt { get; set; }
	public int Status { get; set; }
	public int RecoveryDisposition { get; set; }
	public string? LastError { get; set; }
	public int RetryCount { get; set; }
	public DateTimeOffset? LastAttemptAt { get; set; }
	public string? CorrelationId { get; set; }
	public string? TenantId { get; set; }
	public string? Source { get; set; }

	// Unix-ms lease expiry, written SERVER-side by the lease Lua scripts and read back here so the retry
	// drain can tell a live claim from a dead processor's. Deserialize-only in practice: every C# write
	// builds this document from an InboxEntry, which carries no lease term, so this stays null on those
	// paths and they continue to clear the lease exactly as before. The lease is owned by the Lua scripts,
	// which are the only writers that may set it.
	public long? LeaseExpiresAt { get; set; }
}
