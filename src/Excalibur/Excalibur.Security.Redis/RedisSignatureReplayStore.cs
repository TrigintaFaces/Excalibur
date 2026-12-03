// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Security.Cryptography;

using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace Excalibur.Security.Redis;

/// <summary>
/// A replay store shared by every instance connected to one Redis server.
/// </summary>
/// <remarks>
/// <para>
/// Each operation is one Lua script, so a claim and the inspection of what already holds the key cannot be
/// separated. Expiry uses Redis's own clock (<c>PX</c>), so no application clock decides when a claim lapses.
/// A value is <c>c:{token}</c> while claimed and <c>d:{token}</c> once consumed.
/// </para>
/// <para>
/// <strong>Best effort under failover.</strong> Redis replicates asynchronously: a failover can lose a claim
/// or a consumed mark the old primary had acknowledged, and a replay of that message can then be accepted.
/// </para>
/// </remarks>
internal sealed class RedisSignatureReplayStore : ISignatureReplayStore
{
	// SET NX PX, and if the key exists, return its value in the same atomic step.
	private const string ClaimScript = """
		if redis.call('SET', KEYS[1], 'c:' .. ARGV[1], 'NX', 'PX', ARGV[2]) then return 'claimed' end
		return redis.call('GET', KEYS[1])
		""";

	// Success is recorded without the claim; returns 1 when another caller's live claim was replaced.
	private const string CompleteScript = """
		local v = redis.call('GET', KEYS[1])
		if v and string.sub(v, 1, 2) == 'd:' then return 0 end
		redis.call('SET', KEYS[1], 'd:' .. ARGV[1], 'PX', ARGV[2])
		if v and v ~= ('c:' .. ARGV[1]) then return 1 end
		return 0
		""";

	// Removes the key only while it is still the caller's own claim.
	private const string ReleaseScript = """
		if redis.call('GET', KEYS[1]) == 'c:' .. ARGV[1] then return redis.call('DEL', KEYS[1]) end
		return 0
		""";

	private readonly IConnectionMultiplexer _connection;
	private readonly string _keyPrefix;

	public RedisSignatureReplayStore(IConnectionMultiplexer connection, IOptions<RedisSignatureReplayStoreOptions> options)
	{
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(options);
		_connection = connection;
		_keyPrefix = options.Value.KeyPrefix;
	}

	public async ValueTask<SignatureReplayClaim> TryClaimAsync(string key, TimeSpan lease, CancellationToken cancellationToken)
	{
		var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
		var result = (string?)await Database.ScriptEvaluateAsync(
			ClaimScript, [Key(key)], [token, Milliseconds(lease)]).ConfigureAwait(false);

		return result switch
		{
			"claimed" => new SignatureReplayClaim(SignatureReplayOutcome.Claimed, token),
			{ } value when value.StartsWith("d:", StringComparison.Ordinal) => new SignatureReplayClaim(SignatureReplayOutcome.Consumed, Token: null),
			_ => new SignatureReplayClaim(SignatureReplayOutcome.InFlight, Token: null),
		};
	}

	public async ValueTask<bool> CompleteAsync(string key, string claimToken, TimeSpan retainFor, CancellationToken cancellationToken) =>
		(long)await Database.ScriptEvaluateAsync(
			CompleteScript, [Key(key)], [claimToken, Milliseconds(retainFor)]).ConfigureAwait(false) == 1;

	public async ValueTask<bool> ReleaseAsync(string key, string claimToken, CancellationToken cancellationToken) =>
		(long)await Database.ScriptEvaluateAsync(
			ReleaseScript, [Key(key)], [claimToken]).ConfigureAwait(false) == 1;

	private IDatabase Database => _connection.GetDatabase();

	private RedisKey Key(string key) => _keyPrefix + key;

	// PX must be a positive integer.
	private static string Milliseconds(TimeSpan duration) =>
		Math.Max(1L, (long)Math.Ceiling(duration.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);
}
