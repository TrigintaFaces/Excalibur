// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Globalization;

using Excalibur.Dispatch.LeaderElection.Fencing;

using StackExchange.Redis;

namespace Excalibur.LeaderElection.Redis;

/// <summary>
/// Redis-backed <see cref="IFencingTokenProvider"/> reference implementation.
/// </summary>
/// <remarks>
/// <para>
/// Uses Redis <c>INCR</c> as the atomic monotonic mint: each issuance increments a
/// per-resource counter. <c>INCR</c> on a missing key
/// initializes to <c>1</c>, so the first leader receives <c>1</c> and every subsequent
/// leadership acquisition is strictly greater — the monotonic invariant holds without a
/// separate initialization step, and without any read-modify-write race that could mint two
/// equal tokens.
/// </para>
/// <para>
/// Validation is fail-closed against the current high-water mark: a token is accepted only
/// when it is at or above the stored counter, so a stale leader whose lease has been taken
/// over by a new leader (which advanced the counter) is rejected. This is the distributed
/// systems fencing-token pattern described by Martin Kleppmann.
/// </para>
/// <para>
/// The counter key always hashes to the same Redis Cluster slot as the resource id, so the election can claim
/// the lock and mint in one script on a cluster: an id carrying a hash tag keeps <c>fencing:</c> + id, and an
/// id without one is wrapped as <c>fencing:{</c>id<c>}</c>. A wrapped counter is first seeded from the value the
/// unwrapped key still holds, so a token issued before the key moved never outranks one issued after.
/// </para>
/// </remarks>
internal sealed class RedisFencingTokenProvider : IFencingTokenIssuer
{
	/// <summary>The Redis key prefix under which per-resource fencing counters are stored.</summary>
	private const string KeyPrefix = "fencing:";

	private readonly IConnectionMultiplexer _redis;

	/// <summary>
	/// Initializes a new instance of the <see cref="RedisFencingTokenProvider"/> class.
	/// </summary>
	/// <param name="redis">The Redis connection multiplexer.</param>
	public RedisFencingTokenProvider(IConnectionMultiplexer redis)
	{
		_redis = redis ?? throw new ArgumentNullException(nameof(redis));
	}

	/// <inheritdoc />
	public async ValueTask<long> IssueTokenAsync(string resourceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		// INCR is atomic + monotonic; a missing key initializes to 1. The returned value is the
		// newly minted token — strictly greater than any previously issued token for this resource.
		// Redis INCR does NOT wrap at the int64 ceiling — it fails the command with a server error
		// ("increment or decrement would overflow"); translate that (and any defensive non-positive
		// result) to the contract's FencingTokenExhaustedException so a consumer's fail-closed
		// catch(FencingTokenExhaustedException) relinquish path is honored rather than seeing a raw
		// RedisServerException (a wrapped/reused fencing token would be a split-brain catastrophe).
		var db = _redis.GetDatabase();
		long token;
		try
		{
			await SeedFromUnwrappedKeyAsync(db, resourceId).ConfigureAwait(false);
			token = await db.StringIncrementAsync(CounterKey(resourceId)).ConfigureAwait(false);
		}
		catch (RedisServerException ex) when (ex.Message.Contains("overflow", StringComparison.OrdinalIgnoreCase))
		{
			throw new FencingTokenExhaustedException(
				string.Format(
					CultureInfo.InvariantCulture,
					"Redis fencing token domain is exhausted for resource '{0}'.",
					resourceId),
				ex)
			{
				ResourceId = resourceId,
			};
		}

		if (token <= 0)
		{
			// Defensive: a non-positive INCR result would be non-monotonic. Fail closed rather than mint
			// an unsafe token.
			throw new FencingTokenExhaustedException(
				string.Format(
					CultureInfo.InvariantCulture,
					"Redis fencing token domain is exhausted for resource '{0}'.",
					resourceId))
			{
				ResourceId = resourceId,
			};
		}

		return token;
	}

	// The claim and the mint as one atomic step: INCR runs only when SET NX succeeded, so a candidate
	// whose claim was superseded can never advance the counter past the current holder's token.
	// An INCR failure deletes the key just set, so a candidate that cannot mint never holds the lock.
	// The two keys share a hash slot by construction (CounterKey), so Redis Cluster runs the script.
	private const string ClaimAndIssueScript = """
		if not redis.call('set', KEYS[1], ARGV[1], 'NX', 'PX', ARGV[2]) then return 0 end
		local t = redis.pcall('incr', KEYS[2])
		if type(t) == 'table' then redis.call('del', KEYS[1]) return t end
		if t <= 0 then redis.call('del', KEYS[1]) return redis.error_reply('non-positive fencing token') end
		return t
		""";

	// Raises the counter to the floor in one atomic step; a counter already at or above it is left alone.
	private const string AdvanceScript = """
		local c = tonumber(redis.call('get', KEYS[1]) or '0')
		if c < tonumber(ARGV[1]) then redis.call('set', KEYS[1], ARGV[1]) end
		return 1
		""";

	/// <inheritdoc />
	public async ValueTask<bool> AdvanceTokenAsync(string resourceId, long floor, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		var db = _redis.GetDatabase();
		await SeedFromUnwrappedKeyAsync(db, resourceId).ConfigureAwait(false);
		_ = await db.ScriptEvaluateAsync(AdvanceScript, [CounterKey(resourceId)], [floor]).ConfigureAwait(false);
		return true;
	}

	internal IConnectionMultiplexer Multiplexer => _redis;

	/// <summary>
	/// The counter key for <paramref name="resourceId"/>, which hashes to the same cluster slot as the id itself.
	/// </summary>
	/// <remarks>
	/// Redis hashes only the text between the first <c>{</c> and the next <c>}</c> when that text is non-empty.
	/// An id with such a tag keeps it under the prefix. An id with none is hashed whole, so wrapping it makes the
	/// whole id the tag; that is impossible only for an id containing <c>}</c>, which keeps the plain prefix.
	/// </remarks>
	internal static string CounterKey(string resourceId) =>
		HasHashTag(resourceId) || resourceId.Contains('}', StringComparison.Ordinal)
			? KeyPrefix + resourceId
			: KeyPrefix + "{" + resourceId + "}";

	private static bool HasHashTag(string key)
	{
		var open = key.IndexOf('{', StringComparison.Ordinal);
		return open >= 0 && key.IndexOf('}', open + 1) > open + 1;
	}

	// Reads the value a counter written before the key carried a hash tag still holds (0 when none).
	private static async Task<long> UnwrappedValueAsync(IDatabase database, string resourceId)
	{
		var unwrapped = KeyPrefix + resourceId;
		if (string.Equals(CounterKey(resourceId), unwrapped, StringComparison.Ordinal))
		{
			return 0;
		}

		var value = await database.StringGetAsync(unwrapped, CommandFlags.DemandMaster).ConfigureAwait(false);
		return value.HasValue && value.TryParse(out long held) && held > 0 ? held : 0;
	}

	// Seeds a wrapped counter that does not exist yet from the unwrapped key (SET NX, so a counter that already
	// exists is never lowered and concurrent seeds agree), so the next INCR is above every earlier token.
	private static async Task SeedFromUnwrappedKeyAsync(IDatabase database, string resourceId)
	{
		var held = await UnwrappedValueAsync(database, resourceId).ConfigureAwait(false);
		if (held > 0)
		{
			_ = await database.StringSetAsync(CounterKey(resourceId), held, when: When.NotExists).ConfigureAwait(false);
		}
	}

	/// <summary>Claims <paramref name="lockKey"/> and mints its token in one script.</summary>
	/// <returns>The minted token, or <see langword="null"/> when another owner holds the key.</returns>
	internal async Task<long?> ClaimAndIssueTokenAsync(IDatabase database, string lockKey, string owner, TimeSpan lease)
	{
		RedisResult result;
		try
		{
			await SeedFromUnwrappedKeyAsync(database, lockKey).ConfigureAwait(false);
			result = await database.ScriptEvaluateAsync(ClaimAndIssueScript, [lockKey, CounterKey(lockKey)],
				[owner, (long)lease.TotalMilliseconds]).ConfigureAwait(false);
		}
		catch (RedisServerException ex) when (ex.Message.Contains("overflow", StringComparison.OrdinalIgnoreCase) ||
			ex.Message.Contains("non-positive fencing token", StringComparison.Ordinal))
		{
			throw new FencingTokenExhaustedException(
				string.Format(CultureInfo.InvariantCulture, "Redis fencing token domain is exhausted for resource '{0}'.", lockKey),
				ex)
			{
				ResourceId = lockKey,
			};
		}

		var token = (long)result;
		return token == 0 ? null : token;
	}

	/// <inheritdoc />
	public async ValueTask<long?> GetTokenAsync(string resourceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
		cancellationToken.ThrowIfCancellationRequested();

		// null = no token has ever been issued for this resource (no active leader). Never a
		// fabricated/sentinel value — the idiomatic "no value" signal.
		// A stored ZERO is not a mark. The contract requires null -- never zero -- when no token has been
		// issued, INCLUDING when the backing store's counter exists but was never advanced, and the
		// reason is stated there: validation is a high-water comparison, so a mark reported as zero has
		// a value, passes the has-a-mark term, and then admits EVERY non-negative token presented
		// against it, a fabricated zero included. The state that must refuse everything is exactly the
		// state that would otherwise admit everything. This provider never writes zero, so the state
		// arrives from outside -- a restore, a migration, an external writer to the consumer's own
		// store, or a counter written by an older build -- and the comparison below is what makes it
		// inexpressible as a mark rather than merely unlikely.
		var db = _redis.GetDatabase();
		var value = await db.StringGetAsync(CounterKey(resourceId), CommandFlags.DemandMaster).ConfigureAwait(false);
		if (!value.HasValue)
		{
			// Nothing minted under the wrapped key yet: the mark is whatever the unwrapped key still holds.
			var held = await UnwrappedValueAsync(db, resourceId).ConfigureAwait(false);
			return held > 0L ? held : null;
		}

		return (long)value > 0L ? (long)value : null;
	}

	/// <inheritdoc />
	public async ValueTask<bool> ValidateTokenAsync(string resourceId, long token, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

		// Fail-closed high-water-mark check: with no issued token nothing is valid; otherwise accept
		// only tokens at or above the current counter, rejecting a stale leader's lower token.
		var current = await GetTokenAsync(resourceId, cancellationToken).ConfigureAwait(false);
		return current.HasValue && token >= current.Value;
	}
}
