// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

namespace Excalibur.LeaderElection.Tests.Redis;

/// <summary>
/// The Redis election claims the lock and mints its token in one Lua script. Redis Cluster refuses a script whose
/// keys live in different hash slots, so the lock key and the fencing counter key must always share one slot.
/// RED when the counter key is the lock key under a plain prefix, which hashes the whole string differently.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
public sealed class RedisFencingKeySlotShould
{
	public static TheoryData<string> LockKeys() => new()
	{
		"excalibur:leader",      // the default lock key, no hash tag
		"leader-7f3a",
		"{orders}:leader",       // already hash-tagged: the tag must be kept
		"app:{tenant-1}:leader",
	};

	[Theory]
	[MemberData(nameof(LockKeys))]
	public async Task ClaimAndMintOnKeysInOneClusterSlot(string lockKey)
	{
		using var connection = A.Fake<IConnectionMultiplexer>();
		var database = A.Fake<IDatabase>();
		RedisKey[]? keys = null;
		A.CallTo(() => database.ScriptEvaluateAsync(A<string>._, A<RedisKey[]?>._, A<RedisValue[]?>._, A<CommandFlags>._))
			.ReturnsLazily((string _, RedisKey[]? k, RedisValue[]? _, CommandFlags _) =>
			{
				keys = k;
				return Task.FromResult(RedisResult.Create((RedisValue)7L));
			});
		var provider = new RedisFencingTokenProvider(connection);

		(await provider.ClaimAndIssueTokenAsync(database, lockKey, "owner", TimeSpan.FromSeconds(5))).ShouldBe(7L);

		keys.ShouldNotBeNull();
		keys.Length.ShouldBe(2);
		((string)keys[0]!).ShouldBe(lockKey);
		((string)keys[1]!).ShouldNotBe(lockKey);
		Slot(keys[1]!).ShouldBe(Slot(lockKey),
			$"the fencing key '{keys[1]}' must hash to the lock key's cluster slot, or the claim script is refused");
	}

	[Fact]
	public void ComputeTheClusterSlotTheWayRedisDoes()
	{
		// Controls for the slot function the arm above relies on: the CRC16 check value from the Redis Cluster
		// specification, hash-tag extraction, and two keys known to land in different slots.
		Crc16(Encoding.ASCII.GetBytes("123456789")).ShouldBe(0x31C3);
		Slot("{user1000}.following").ShouldBe(Slot("{user1000}.followers"));
		Slot("fencing:excalibur:leader").ShouldNotBe(Slot("excalibur:leader"));
	}

	private static int Slot(string key)
	{
		var open = key.IndexOf('{', StringComparison.Ordinal);
		if (open >= 0)
		{
			var close = key.IndexOf('}', open + 1);
			if (close > open + 1)
			{
				key = key[(open + 1)..close];
			}
		}

		return Crc16(Encoding.UTF8.GetBytes(key)) % 16384;
	}

	// CRC16-CCITT (XMODEM), the function Redis Cluster uses for key slots.
	private static int Crc16(byte[] data)
	{
		var crc = 0;
		foreach (var b in data)
		{
			crc ^= b << 8;
			for (var i = 0; i < 8; i++)
			{
				crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF;
			}
		}

		return crc;
	}
}
