// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Inbox.Redis;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.Redis.Inbox;

/// <summary>Separates ownership identity from an identical server-clock expiration on real Redis.</summary>
[Collection(RedisTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Redis")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Store")]
public sealed class RedisInboxLeaseEpochShould(RedisContainerFixture fixture)
{
	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task RefuseThePredecessorWhenTheSuccessorHasTheSameExpiry(bool recreateEntry, bool sameClock)
	{
		fixture.DockerAvailable.ShouldBeTrue("this regression requires actual Redis atomic operations");
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var database = connection.GetDatabase();
		var prefix = $"inbox-epoch-{Guid.NewGuid():N}";
		RedisKey key = $"{prefix}:__untenanted__:message:handler";
		await using var store = new RedisInboxStore(connection, Options.Create(new RedisInboxOptions
		{
			ConnectionString = fixture.ConnectionString,
			KeyPrefix = prefix,
		}), NullLogger<RedisInboxStore>.Instance, UntenantedContext.Instance);
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		await store.CreateEntryAsync("message", "handler", "EpochMessage", [1, 2, 3],
			new Dictionary<string, object> { ["source"] = "epoch-regression" }, deadline.Token);

		var clockReads = 0;
		var controlled = A.Fake<IDatabase>();
		A.CallTo(() => controlled.StringGetAsync(A<RedisKey>._, A<CommandFlags>._))
			.ReturnsLazily((RedisKey entryKey, CommandFlags flags) => database.StringGetAsync(entryKey, flags));
		A.CallTo(() => controlled.ScriptEvaluateAsync(
				A<string>._, A<RedisKey[]>._, A<RedisValue[]>._, A<CommandFlags>._))
			.ReturnsLazily((string script, RedisKey[] keys, RedisValue[] values, CommandFlags flags) =>
			{
				const string ClockExpression = "redis.call('TIME')";
				if (script.Contains(ClockExpression, StringComparison.Ordinal))
				{
					(script.Split(ClockExpression, StringSplitOptions.None).Length - 1).ShouldBe(1);
					var microseconds = clockReads++ == 0 || sameClock ? 0 : 500000;
					// Only the clock observation is controlled. The actual production GET, eligibility,
					// snapshot comparison and SET execute atomically on Redis, with real persisted state.
					script = script.Replace(ClockExpression, $"{{'1700000000','{microseconds}'}}", StringComparison.Ordinal);
				}

				return database.ScriptEvaluateAsync(script, keys, values, flags);
			});
		typeof(RedisInboxStore).GetField("_database", BindingFlags.Instance | BindingFlags.NonPublic)
			.ShouldNotBeNull().SetValue(store, controlled);

		try
		{
			var predecessor = (await store.TryAcquireLeaseAsync("message", "handler", TimeSpan.FromSeconds(1), deadline.Token))
				.ShouldNotBeNull();
			var firstExpiry = await ReadExpiryAsync();
			(await store.FailAsync("message", "handler", predecessor, "first failure", deadline.Token)).ShouldBeTrue();
			if (recreateEntry)
			{
				(await database.KeyDeleteAsync(key)).ShouldBeTrue();
				await database.StringSetAsync(key,
					"""{"MessageId":"message","HandlerType":"handler","MessageType":"EpochMessage","Payload":"AQID","Metadata":{"source":"epoch-regression"},"Status":0,"RetryCount":0,"TenantId":"__untenanted__"}""");
			}

			var successor = (await store.TryAcquireLeaseAsync("message", "handler",
				TimeSpan.FromMilliseconds(sameClock ? 1000 : 500), deadline.Token)).ShouldNotBeNull();
			clockReads.ShouldBe(2);
			firstExpiry.ShouldBe(1700000001000L);
			(await ReadExpiryAsync()).ShouldBe(firstExpiry, "the test must construct equal deadlines, not rely on timing luck");
			var owned = (string)(await database.StringGetAsync(key))!;
			(await store.FailAsync("message", "handler", predecessor, "delayed predecessor", deadline.Token)).ShouldBeFalse();
			((string)(await database.StringGetAsync(key))!).ShouldBe(owned, "a stale owner must leave its successor's document unchanged");
			successor.ShouldNotBe(predecessor, "a deadline is not an ownership identity");
			(await store.FailAsync("message", "handler", successor, "current failure", deadline.Token)).ShouldBeTrue();
			using var failed = JsonDocument.Parse((string)(await database.StringGetAsync(key))!);
			failed.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(recreateEntry ? 1 : 2);
			failed.RootElement.GetProperty("Payload").GetBytesFromBase64().ShouldBe(new byte[] { 1, 2, 3 });
			failed.RootElement.GetProperty("Metadata").GetProperty("source").GetString().ShouldBe("epoch-regression");
		}
		finally
		{
			await database.KeyDeleteAsync(key);
		}

		async Task<long> ReadExpiryAsync()
		{
			using var document = JsonDocument.Parse((string)(await database.StringGetAsync(key))!);
			return document.RootElement.GetProperty("LeaseExpiresAt").GetInt64();
		}
	}
}
