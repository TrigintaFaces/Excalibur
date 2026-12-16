// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

using Excalibur.Dispatch;
using Excalibur.Inbox.Redis;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.Redis.Inbox;

/// <summary>
/// Exercises message preservation through the real Redis lease scripts, including a controlled
/// competing write between a client's snapshot read and its attempted transition.
/// </summary>
[Collection(RedisTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Redis")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Store")]
public sealed class RedisInboxStorePayloadPreservationShould(RedisContainerFixture fixture)
{
	private const string MessageId = "message";
	private const string HandlerType = "handler";
	private const string Tenant = "tenant-preservation";
	private static readonly TimeSpan LiveLease = TimeSpan.FromMinutes(5);
	private static readonly byte[] Payload = [0, 1, 127, 255];

	[Fact]
	public async Task KeepManagedApplicationMetadataThroughPublicCreateAndGet()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		try
		{
			_ = await store.CreateEntryAsync(MessageId, HandlerType, "Codec.Managed", Payload.ToArray(),
				new Dictionary<string, object>
				{
					["Application"] = new ApplicationMetadata("managed", null, 9007199254740993L),
					["Null"] = null!,
				}, deadline.Token);

			var stored = (string)(await database.StringGetAsync(key))!;
			using var raw = JsonDocument.Parse(stored);
			const string ExpectedApplication = """{"DisplayName":"managed","Optional":null,"Amount":9007199254740993}""";
			raw.RootElement.GetProperty("Metadata").GetProperty("Application").GetRawText().ShouldBe(ExpectedApplication);
			raw.RootElement.GetProperty("Metadata").GetProperty("Null").ValueKind.ShouldBe(JsonValueKind.Null);
			raw.RootElement.GetProperty("Payload").GetBytesFromBase64().ShouldBe(Payload);
			raw.RootElement.GetProperty("TenantId").GetString().ShouldBe(Tenant);

			var read = (await store.GetEntryAsync(MessageId, HandlerType, deadline.Token)).ShouldNotBeNull();
			read.Metadata["Application"].ShouldBeOfType<JsonElement>().GetRawText().ShouldBe(ExpectedApplication);
			read.Metadata["Null"].ShouldBeNull();
			read.Payload.ShouldBe(Payload);
			read.TenantId.ShouldBe(Tenant);
			((string)(await database.StringGetAsync(key))!).ShouldBe(stored, "a codec read must not rewrite its document");
		}
		finally
		{
			await database.KeyDeleteAsync(key);
		}
	}

	[Fact]
	public async Task KeepSupportedJsonMetadataThroughPublicCreateAndGet()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		using var element = JsonDocument.Parse("""{"values":[9007199254740993,[],{},null]}""");
		try
		{
			_ = await store.CreateEntryAsync(MessageId, HandlerType, "Codec.Json", Payload.ToArray(),
				new Dictionary<string, object>(StringComparer.Ordinal)
				{
					["Case"] = "upper",
					["case"] = "lower",
					["Long"] = 9007199254740993L,
					["Decimal"] = 1234567890.1234567890123456789m,
					["Element"] = element.RootElement.Clone(),
					["Null"] = null!,
				}, deadline.Token);

			var stored = (string)(await database.StringGetAsync(key))!;
			using var raw = JsonDocument.Parse(stored);
			raw.RootElement.GetProperty("Metadata").GetRawText().ShouldBe(
				"""{"Case":"upper","case":"lower","Long":9007199254740993,"Decimal":1234567890.1234567890123456789,"Element":{"values":[9007199254740993,[],{},null]},"Null":null}""");
			var read = (await store.GetEntryAsync(MessageId, HandlerType, deadline.Token)).ShouldNotBeNull();
			read.Metadata.Count.ShouldBe(6);
			read.Metadata["Case"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("upper");
			read.Metadata["case"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("lower");
			read.Metadata["Long"].ShouldBeOfType<JsonElement>().GetInt64().ShouldBe(9007199254740993L);
			read.Metadata["Decimal"].ShouldBeOfType<JsonElement>().GetDecimal().ShouldBe(1234567890.1234567890123456789m);
			read.Metadata["Element"].ShouldBeOfType<JsonElement>().GetRawText().ShouldBe(element.RootElement.GetRawText());
			read.Metadata["Null"].ShouldBeNull();
			((string)(await database.StringGetAsync(key))!).ShouldBe(stored, "a codec read must not rewrite its document");
		}
		finally
		{
			await database.KeyDeleteAsync(key);
		}
	}

	[Fact]
	public async Task PreserveTheMessageThroughClaimFailureAndReadmission()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);

		var term = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
			.ShouldNotBeNull();
		AssertMessagePreserved(original, (string)(await database.StringGetAsync(key))!);

		(await store.FailAsync(MessageId, HandlerType, term, "transient failure", CancellationToken.None)).ShouldBeTrue();
		var failed = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(original, failed);
		using (var document = JsonDocument.Parse(failed))
		{
			document.RootElement.GetProperty("Status").GetInt32().ShouldBe((int)InboxStatus.Failed);
			document.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(1);
		}

		var retryTerm = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
			.ShouldNotBeNull();
		var readmitted = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(original, readmitted);
		using var retried = JsonDocument.Parse(readmitted);
		AssertOwned(retried.RootElement, retryTerm);
		retried.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(1);
		(await database.KeyTimeToLiveAsync(key)).ShouldBeNull("a nonterminal message must not expire through retention");
	}

	[Fact]
	public async Task PreserveTheMessageOnFailureIndependentlyOfClaimPreservation()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);
		var term = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
			.ShouldNotBeNull();

		// Restore the staged message with the actual server-issued term. This isolates FailAsync so
		// the broken acquisition cannot make the failure test pass on an already-empty baseline.
		await SeedOwnedMessageAsync(database, key, original, term);
		(await store.FailAsync(MessageId, HandlerType, term, "handler failed", CancellationToken.None)).ShouldBeTrue();
		var failed = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(original, failed);
		(await store.FailAsync(MessageId, HandlerType, term, "duplicate failure", CancellationToken.None)).ShouldBeFalse();
		((string)(await database.StringGetAsync(key))!).ShouldBe(failed,
			"repeating a completed failure must neither increment the attempt nor rewrite the message");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveACompetingUpdateBetweenSnapshotAndTransition(bool failing)
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var tenantContext = new MutableTenantContext();
		await using var store = CreateStore(connection, out var key, tenantContext);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);
		LeaseToken owner = default;
		if (failing)
		{
			owner = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
				.ShouldNotBeNull();
			await SeedOwnedMessageAsync(database, key, original, owner);
		}

		var changed = JsonNode.Parse(original)!.AsObject();
		changed["Source"] = "changed-between-read-and-transition";
		var expected = changed.ToJsonString();
		var injected = 0;
		InterceptDatabase(store, database, afterRead: async (_, snapshot) =>
			{
				if (Interlocked.Exchange(ref injected, 1) == 0)
				{
					tenantContext.TenantId = "another-tenant";
					var concurrent = JsonNode.Parse((string)snapshot!)!.AsObject();
					concurrent["Source"] = "changed-between-read-and-transition";
					await database.StringSetAsync(key, concurrent.ToJsonString());
				}
			});

		LeaseToken appliedClaim = default;
		if (failing)
		{
			(await store.FailAsync(MessageId, HandlerType, owner, "handler failed", CancellationToken.None)).ShouldBeTrue();
		}
		else
		{
			appliedClaim = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
				.ShouldNotBeNull();
		}

		injected.ShouldBe(1, "the competing writer must actually run; an unexercised race is not evidence");
		var transitioned = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(expected, transitioned);
		using var document = JsonDocument.Parse(transitioned);
		if (failing)
		{
			document.RootElement.GetProperty("Status").GetInt32().ShouldBe((int)InboxStatus.Failed);
			document.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(1);
			(!document.RootElement.TryGetProperty("LeaseExpiresAt", out var expiry) || expiry.ValueKind == JsonValueKind.Null)
				.ShouldBeTrue("an applied failure must clear ownership");
			tenantContext.TenantId = Tenant;
			(await store.FailAsync(MessageId, HandlerType, owner, "duplicate failure", CancellationToken.None)).ShouldBeFalse();
			((string)(await database.StringGetAsync(key))!).ShouldBe(transitioned);
			var retryTerm = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
				.ShouldNotBeNull();
			var readmitted = (string)(await database.StringGetAsync(key))!;
			AssertMessagePreserved(expected, readmitted);
			using var retried = JsonDocument.Parse(readmitted);
			AssertOwned(retried.RootElement, retryTerm);
		}
		else
		{
			AssertOwned(document.RootElement, appliedClaim);
			document.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(0);
			tenantContext.TenantId = Tenant;
			(await store.FailAsync(MessageId, HandlerType, appliedClaim, "proof of ownership", CancellationToken.None))
				.ShouldBeTrue("a reported acquisition must actually grant a usable term");
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task MatchTheOpaqueTermWithLargestExpiryIncludingScientificJsonNotation(bool scientific)
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);
		var term = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, TimeSpan.MaxValue, CancellationToken.None))
			.ShouldNotBeNull();
		using (var acquired = JsonDocument.Parse((string)(await database.StringGetAsync(key))!))
		{
			AssertOwned(acquired.RootElement, term);
		}

		await SeedOwnedMessageAsync(database, key, original, term);
		if (scientific)
		{
			var document = JsonNode.Parse((string)(await database.StringGetAsync(key))!)!.AsObject();
			var expiresAt = document["LeaseExpiresAt"]!.GetValue<long>();
			document["LeaseExpiresAt"] = JsonNode.Parse(expiresAt.ToString("E17", CultureInfo.InvariantCulture));
			await database.StringSetAsync(key, document.ToJsonString());
		}

		(await store.FailAsync(MessageId, HandlerType, term, "large term", CancellationToken.None)).ShouldBeTrue();
		var failed = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(original, failed);
		using var state = JsonDocument.Parse(failed);
		state.RootElement.GetProperty("Status").GetInt32().ShouldBe((int)InboxStatus.Failed);
		state.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(1);
		(!state.RootElement.TryGetProperty("LeaseExpiresAt", out var expiry) || expiry.ValueKind == JsonValueKind.Null).ShouldBeTrue();
		state.RootElement.TryGetProperty("LeaseToken", out _).ShouldBeFalse();
	}

	[Fact]
	public async Task RefuseAStaleTermAtMaximumRetryCountAndLeaveAnOverflowingOwnedFailureUnchanged()
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);
		var term = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
			.ShouldNotBeNull();
		await SeedOwnedMessageAsync(database, key, original, term);
		var document = JsonNode.Parse((string)(await database.StringGetAsync(key))!)!.AsObject();
		document["RetryCount"] = int.MaxValue;
		var maximum = document.ToJsonString();
		await database.StringSetAsync(key, maximum);
		var stale = new LeaseToken("stale-" + term.Value);

		(await store.FailAsync(MessageId, HandlerType, stale, "stale failure", CancellationToken.None)).ShouldBeFalse();
		((string)(await database.StringGetAsync(key))!).ShouldBe(maximum);
		await Should.ThrowAsync<OverflowException>(() =>
			store.FailAsync(MessageId, HandlerType, term, "counter exhausted", CancellationToken.None).AsTask());
		((string)(await database.StringGetAsync(key))!).ShouldBe(maximum,
			"an overflow must not persist an unreadable retry count or discard the message");
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task RespectCancellationBeforeWritingAndReturnAnAlreadyAppliedOutcome(bool failing, bool afterWrite)
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		await using var store = CreateStore(connection, out var key);
		var database = connection.GetDatabase();
		var original = await StageMessageAsync(store, database, key);
		LeaseToken owner = default;
		if (failing)
		{
			owner = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, CancellationToken.None))
				.ShouldNotBeNull();
			await SeedOwnedMessageAsync(database, key, original, owner);
		}

		var before = (string)(await database.StringGetAsync(key))!;
		using var cancelled = new CancellationTokenSource();
		if (afterWrite)
		{
			InterceptDatabase(store, database, afterScript: cancelled.Cancel);
		}
		else
		{
			InterceptDatabase(store, database, afterRead: (_, _) =>
			{
				cancelled.Cancel();
				return Task.CompletedTask;
			});
		}

		async Task TransitionAsync()
		{
			if (failing)
			{
				(await store.FailAsync(MessageId, HandlerType, owner, "failure", cancelled.Token)).ShouldBeTrue();
			}
			else
			{
				var claimed = (await store.TryAcquireLeaseAsync(MessageId, HandlerType, LiveLease, cancelled.Token))
					.ShouldNotBeNull();
				using var state = JsonDocument.Parse((string)(await database.StringGetAsync(key))!);
				AssertOwned(state.RootElement, claimed);
			}
		}

		if (afterWrite)
		{
			await TransitionAsync();
			var applied = (string)(await database.StringGetAsync(key))!;
			AssertMessagePreserved(original, applied);
			using var state = JsonDocument.Parse(applied);
			state.RootElement.GetProperty("Status").GetInt32().ShouldBe((int)(failing ? InboxStatus.Failed : InboxStatus.Processing));
			state.RootElement.GetProperty("RetryCount").GetInt32().ShouldBe(failing ? 1 : 0);
		}
		else
		{
			await Should.ThrowAsync<OperationCanceledException>(TransitionAsync);
			((string)(await database.StringGetAsync(key))!).ShouldBe(before);
		}

		cancelled.IsCancellationRequested.ShouldBeTrue("the cancellation schedule must actually run");
	}

	private static void InterceptDatabase(
		RedisInboxStore store,
		IDatabase database,
		Func<RedisKey, RedisValue, Task>? afterRead = null,
		Action? afterScript = null)
	{
		var controlledDatabase = A.Fake<IDatabase>();
		A.CallTo(() => controlledDatabase.StringGetAsync(A<RedisKey>._, A<CommandFlags>._))
			.ReturnsLazily(async (RedisKey key, CommandFlags flags) =>
			{
				var snapshot = await database.StringGetAsync(key, flags);
				if (afterRead is not null)
				{
					await afterRead(key, snapshot);
				}

				return snapshot;
			});
		A.CallTo(() => controlledDatabase.ScriptEvaluateAsync(
				A<string>._, A<RedisKey[]>._, A<RedisValue[]>._, A<CommandFlags>._))
			.ReturnsLazily(async (string script, RedisKey[] keys, RedisValue[] values, CommandFlags flags) =>
			{
				var result = await database.ScriptEvaluateAsync(script, keys, values, flags);
				afterScript?.Invoke();
				return result;
			});

		// Only scheduling is intercepted: GET, competing SET, and Lua execute against the real server.
		typeof(RedisInboxStore).GetField("_database", BindingFlags.Instance | BindingFlags.NonPublic)
			.ShouldNotBeNull().SetValue(store, controlledDatabase);
	}

	private RedisInboxStore CreateStore(ConnectionMultiplexer connection, out RedisKey key, ITenantContext? tenantContext = null)
	{
		fixture.DockerAvailable.ShouldBeTrue("the real-Redis preservation checks are never skipped");
		var prefix = $"inbox-preservation-{Guid.NewGuid():N}";
		key = $"{prefix}:{Tenant}:{MessageId}:{HandlerType}";
		return new RedisInboxStore(connection, Options.Create(new RedisInboxOptions
		{
			ConnectionString = fixture.ConnectionString,
			KeyPrefix = prefix,
		}), NullLogger<RedisInboxStore>.Instance, tenantContext ?? new FixedTenantContext());
	}

	private static async Task<string> StageMessageAsync(RedisInboxStore store, IDatabase database, RedisKey key)
	{
		using var metadata = JsonDocument.Parse(
			"""
			{"Large":9007199254740993,"Precise":1234567890.1234567890123456789,"EmptyArray":[],"EmptyObject":{},"Nested":{"values":[1,[],{}]},"Text":"snow 雪, quote \", newline \n"}
			""");
		var values = metadata.RootElement.EnumerateObject()
			.ToDictionary(property => property.Name, property => (object)property.Value.Clone(), StringComparer.Ordinal);
		values["CorrelationId"] = "correlation-preserved";
		await store.CreateEntryAsync(MessageId, HandlerType, "InventoryAdjusted", Payload.ToArray(), values, CancellationToken.None);
		var initial = (string)(await database.StringGetAsync(key))!;
		using (var staged = JsonDocument.Parse(initial))
		{
			staged.RootElement.GetProperty("MessageId").GetString().ShouldBe(MessageId);
			staged.RootElement.GetProperty("HandlerType").GetString().ShouldBe(HandlerType);
			staged.RootElement.GetProperty("MessageType").GetString().ShouldBe("InventoryAdjusted");
			staged.RootElement.GetProperty("Payload").GetBytesFromBase64().ShouldBe(Payload);
			staged.RootElement.GetProperty("TenantId").GetString().ShouldBe(Tenant);
			staged.RootElement.GetProperty("CorrelationId").GetString().ShouldBe("correlation-preserved");
			AssertMetadataTypesAndPrecision(staged.RootElement.GetProperty("Metadata"));
		}
		var document = JsonNode.Parse(initial)!.AsObject();
		document["Source"] = "original-source";
		document["Extension"] = JsonNode.Parse("""{"future":[9007199254740993,[],{}]}""");
		var stored = document.ToJsonString();
		await database.StringSetAsync(key, stored);
		return stored;
	}

	private static async Task SeedOwnedMessageAsync(IDatabase database, RedisKey key, string original, LeaseToken term)
	{
		using var acquired = JsonDocument.Parse((string)(await database.StringGetAsync(key))!);
		var document = JsonNode.Parse(original)!.AsObject();
		document["Status"] = (int)InboxStatus.Processing;
		document["LeaseExpiresAt"] = acquired.RootElement.GetProperty("LeaseExpiresAt").GetInt64();
		document["LeaseToken"] = term.Value;
		await database.StringSetAsync(key, document.ToJsonString());
	}

	private static void AssertMessagePreserved(string expectedJson, string actualJson)
	{
		using var expected = JsonDocument.Parse(expectedJson);
		using var actual = JsonDocument.Parse(actualJson);
		foreach (var property in expected.RootElement.EnumerateObject())
		{
			if (property.Name is "Status" or "RetryCount" or "LastError" or "LastAttemptAt" or "LeaseExpiresAt" or "LeaseToken")
			{
				continue;
			}

			actual.RootElement.TryGetProperty(property.Name, out var value).ShouldBeTrue($"preserve {property.Name}");
			JsonNode.DeepEquals(JsonNode.Parse(property.Value.GetRawText()), JsonNode.Parse(value.GetRawText()))
				.ShouldBeTrue($"preserve the value and JSON shape of {property.Name}");
		}

		AssertMetadataTypesAndPrecision(actual.RootElement.GetProperty("Metadata"));
		actual.RootElement.GetProperty("Extension").GetProperty("future")[0].GetInt64().ShouldBe(9007199254740993L);
	}

	private static void AssertMetadataTypesAndPrecision(JsonElement metadata)
	{
		metadata.GetProperty("Large").GetInt64().ShouldBe(9007199254740993L);
		metadata.GetProperty("Precise").GetDecimal().ShouldBe(1234567890.1234567890123456789m);
		metadata.GetProperty("EmptyArray").ValueKind.ShouldBe(JsonValueKind.Array);
		metadata.GetProperty("EmptyArray").GetArrayLength().ShouldBe(0);
		metadata.GetProperty("EmptyObject").ValueKind.ShouldBe(JsonValueKind.Object);
	}

	private static void AssertOwned(JsonElement document, LeaseToken term)
	{
		document.GetProperty("Status").GetInt32().ShouldBe((int)InboxStatus.Processing);
		document.GetProperty("LeaseExpiresAt").GetInt64().ShouldBeGreaterThan(0);
		document.GetProperty("LeaseToken").GetString().ShouldBe(term.Value);
	}

	private sealed record ApplicationMetadata(string DisplayName, string? Optional, long Amount);

	private sealed class FixedTenantContext : ITenantContext
	{
		public string TenantId => Tenant;
		public bool HasTenant => true;
	}

	private sealed class MutableTenantContext : ITenantContext
	{
		public string TenantId { get; set; } = Tenant;
		public bool HasTenant => true;
	}
}
