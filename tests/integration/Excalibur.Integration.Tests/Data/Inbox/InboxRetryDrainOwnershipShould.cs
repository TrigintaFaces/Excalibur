// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Nodes;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Resilience.Polly;
using Excalibur.Dispatch.Serialization;
using Excalibur.Inbox.Redis;
using Excalibur.Integration.Tests.Redis;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

using Tests.Shared.Infrastructure;

using DrainOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>Orders competing operations explicitly over actual Redis storage and production Lua.</summary>
[Collection(RedisTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
[Trait("Database", "Redis")]
public sealed class InboxRetryDrainOwnershipShould(RedisContainerFixture fixture)
{
	[Theory]
	[InlineData(null)]
	[InlineData("")]
	public async Task RefuseAnUnissuedRetryTermWithoutChangingTheEntry(string? token)
	{
		await using var harness = await Harness.CreateAsync(fixture, 3);
		await harness.ChangeAsync(row =>
		{
			row["Status"] = (int)InboxStatus.Processing;
			row["LeaseToken"] = token;
		});
		var before = await harness.ReadRawAsync();
		(await harness.Inner.FailRetryAsync(Harness.Id, Harness.Handler,
			new InboxRetryLease(new LeaseToken(token!), 1), "unissued term", null, CancellationToken.None)).ShouldBeFalse();
		(await harness.ReadRawAsync()).ShouldBe(before);
	}

	[Fact]
	public async Task RefuseAStaleDrainFailureAfterAnotherOwnerTakesOver()
	{
		await using var harness = await Harness.CreateAsync(fixture, 5);
		LeaseToken successor = default;
		string? owned = null;
		harness.DuringDispatch = async () =>
		{
			await harness.ChangeAsync(row => row["LeaseExpiresAt"] = 0);
			successor = (await harness.Inner.TryAcquireLeaseAsync(Harness.Id, Harness.Handler,
				TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldNotBeNull();
			owned = await harness.ReadRawAsync();
		};

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(1);
		(await harness.ReadRawAsync()).ShouldBe(owned, "the delayed failure cannot charge or release its successor");
		(await harness.Inner.FailAsync(Harness.Id, Harness.Handler, successor, "successor failure", CancellationToken.None))
			.ShouldBeTrue("the current owner must remain able to settle");
	}

	[Fact]
	public async Task LeaveTheLeaseAndCountUntouchedWhenTheCircuitPreventsDispatch()
	{
		await using var harness = await Harness.CreateAsync(fixture, 3, circuitOpen: true);

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(0);
		harness.Publications.ShouldBe(0);
		var row = await harness.ReadAsync();
		row["Status"]!.GetValue<int>().ShouldBe((int)InboxStatus.Processing);
		row["RetryCount"]!.GetValue<int>().ShouldBe(1);
		row["LeaseToken"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
		await harness.ChangeAsync(value => value["LeaseExpiresAt"] = 0);
		(await harness.Inner.TryAcquireRetryLeaseAsync(Harness.Id, Harness.Handler, TimeSpan.FromMinutes(1),
			3, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldNotBeNull("expiry must still permit a later retry");
	}

	[Fact]
	public async Task UseTheAdmittedCountAndPublishBeforeExcludingTheFinalAttempt()
	{
		await using var harness = await Harness.CreateAsync(fixture, 3);
		harness.AfterInventory = async () =>
		{
			var intervening = (await harness.Inner.TryAcquireLeaseAsync(Harness.Id, Harness.Handler,
				TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldNotBeNull();
			(await harness.Inner.FailAsync(Harness.Id, Harness.Handler, intervening, "intervening attempt", CancellationToken.None))
				.ShouldBeTrue();
			await harness.MakeDueAsync();
		};
		harness.DuringPublication = async metadata =>
		{
			var row = await harness.ReadAsync();
			row["Status"]!.GetValue<int>().ShouldBe((int)InboxStatus.Processing);
			row["RetryCount"]!.GetValue<int>().ShouldBe(2, "the final attempt remains replayable until publication is acknowledged");
			metadata["Attempts"].ShouldBe("3", "DLQ metadata must use the granted receipt, not the stale inventory");
		};

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(1);
		harness.Publications.ShouldBe(1);
		var settled = await harness.ReadAsync();
		settled["RetryCount"]!.GetValue<int>().ShouldBe(3);
		settled["RecoveryDisposition"]!.GetValue<int>().ShouldBe((int)InboxRecoveryDisposition.DeadLetterAcknowledged);
	}

	[Fact]
	public async Task RecoverWithoutDispatchWhenInterveningFailuresExhaustTheBudgetAfterInventory()
	{
		await using var harness = await Harness.CreateAsync(fixture, 3);
		string? lastAttempt = null;
		harness.AfterInventory = async () =>
		{
			for (var index = 0; index < 2; index++)
			{
				var intervening = (await harness.Inner.TryAcquireLeaseAsync(Harness.Id, Harness.Handler,
					TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldNotBeNull();
				(await harness.Inner.FailAsync(Harness.Id, Harness.Handler, intervening, "intervening failure", CancellationToken.None))
					.ShouldBeTrue();
			}

			await harness.MakeDueAsync();
			var exhausted = await harness.ReadRawAsync();
			(await harness.Inner.TryAcquireRetryLeaseAsync(Harness.Id, Harness.Handler, TimeSpan.FromMinutes(1),
				3, DateTimeOffset.MaxValue, CancellationToken.None)).ShouldBeNull("the old retry API keeps its exclusive ceiling");
			(await harness.ReadRawAsync()).ShouldBe(exhausted, "old retry refusal must not alter the exhausted entry");
		};
		harness.DuringPublication = async metadata =>
		{
			var owned = await harness.ReadAsync();
			owned["Status"]!.GetValue<int>().ShouldBe((int)InboxStatus.Processing);
			owned["RetryCount"]!.GetValue<int>().ShouldBe(3);
			owned["RecoveryDisposition"]!.GetValue<int>().ShouldBe((int)InboxRecoveryDisposition.None);
			metadata["Attempts"].ShouldBe("3", "DLQ-only work must use the current receipt, not stale inventory count1");
			lastAttempt = owned["LastAttemptAt"]!.ToJsonString();
		};

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(0, "exhausted recovery must never invoke another handler");
		harness.Publications.ShouldBe(1);
		harness.PublishedAttemptCounts.ShouldBe([3], "the queued message must carry the authoritative receipt count too");
		var settled = await harness.ReadAsync();
		settled["Status"]!.GetValue<int>().ShouldBe((int)InboxStatus.Failed);
		settled["RecoveryDisposition"]!.GetValue<int>().ShouldBe((int)InboxRecoveryDisposition.DeadLetterAcknowledged);
		settled["RetryCount"]!.GetValue<int>().ShouldBe(3);
		settled["LastAttemptAt"]!.ToJsonString().ShouldBe(lastAttempt, "DLQ-only settlement does not invent a new attempt");
		(await harness.Inner.GetAllTenantsRecoveryEntriesAsync(null, 10, CancellationToken.None)).ShouldBeEmpty();
		await harness.DrainAsync();
		harness.Dispatches.ShouldBe(0);
		harness.Publications.ShouldBe(1, "acknowledged recovery must remain excluded on the next pass");
	}

	[Theory]
	[InlineData("recent")]
	[InlineData("acknowledged")]
	[InlineData("deleted")]
	[InlineData("received")]
	[InlineData("processed")]
	public async Task RecheckEligibilityAfterTheInventoryRead(string change)
	{
		await using var harness = await Harness.CreateAsync(fixture, 3);
		string? current = null;
		harness.AfterInventory = async () =>
		{
			if (change == "deleted")
			{
				await harness.Database.KeyDeleteAsync(harness.Key);
			}
			else if (change == "acknowledged")
			{
				(await harness.Inner.RecordRecoveryDispositionAsync(KeyedTenantPartition.Untenanted, Harness.Id, Harness.Handler,
					1, InboxRecoveryDisposition.DeadLetterAcknowledged, false, "intervening acknowledgement", CancellationToken.None))
					.ShouldBeTrue();
			}
			else
			{
				await harness.ChangeAsync(row =>
				{
					switch (change)
					{
						case "recent": row["LastAttemptAt"] = DateTimeOffset.UtcNow.AddHours(1); break;
						case "received": row["Status"] = (int)InboxStatus.Received; break;
						case "processed": row["Status"] = (int)InboxStatus.Processed; break;
					}
				});
			}
			current = await harness.ReadRawAsync();
		};

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(0, "retry admission must decide against current persisted state");
		harness.Publications.ShouldBe(0);
		(await harness.ReadRawAsync()).ShouldBe(current);
	}

	[Fact]
	public async Task LeaveTheFinalAttemptReplayableWhenPublicationHasNoAcknowledgement()
	{
		await using var harness = await Harness.CreateAsync(fixture, 2);
		harness.DuringPublication = _ => throw new InvalidOperationException("unknown publication outcome");

		await harness.DrainAsync();

		harness.Dispatches.ShouldBe(1);
		harness.Publications.ShouldBe(1);
		var row = await harness.ReadAsync();
		row["RetryCount"]!.GetValue<int>().ShouldBe(1);
		row["Status"]!.GetValue<int>().ShouldBe((int)InboxStatus.Processing);
		row["RecoveryDisposition"]!.GetValue<int>().ShouldBe((int)InboxRecoveryDisposition.None);
		await harness.ChangeAsync(value => value["LeaseExpiresAt"] = 0);
		harness.DuringPublication = _ => Task.CompletedTask;
		await harness.DrainAsync();
		harness.Publications.ShouldBe(2, "publication may repeat after an unknown acknowledgement");
		var acknowledged = await harness.ReadAsync();
		acknowledged["RetryCount"]!.GetValue<int>().ShouldBe(2);
		acknowledged["RecoveryDisposition"]!.GetValue<int>().ShouldBe((int)InboxRecoveryDisposition.DeadLetterAcknowledged);
	}

	// The middleware's second key term is the name the message DECLARES, not its CLR type name.
	private const string RetryProbeName = "zz.probe.retry-drain-ownership";

	[MessageName(RetryProbeName)]
	private sealed record RetryProbe(string Id) : IDispatchEvent;

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task KeepTheDrainResponsibleWhenItsBorrowedLeaseHasExpired(bool handlerThrows)
	{
		await using var harness = await Harness.CreateAsync(fixture, 2);
		var lease = (await harness.Inner.TryAcquireLeaseAsync(Harness.Id, Harness.Handler,
			TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldNotBeNull();
		await harness.ChangeAsync(row => row["LeaseExpiresAt"] = 0);
		var before = await harness.ReadRawAsync();
		var context = new MessageContext { MessageId = Harness.Id };
		var responsibility = context.GetOrCreateInboxLeaseFeature();
		responsibility.MessageId = Harness.Id;
		responsibility.HandlerType = Harness.Handler;
		responsibility.Lease = lease;
		var middleware = new InboxMiddleware(Options.Create(new InboxConfigurationOptions { Enabled = true }),
			harness.Inner,
			null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));
		var invocations = 0;
		var failure = new InvalidOperationException("borrowed invocation failure");
		try
		{
			var result = await middleware.InvokeAsync(new RetryProbe(Harness.Id), context, (_, _, _) =>
			{
				invocations++;
				if (handlerThrows) throw failure;
				return new ValueTask<IMessageResult>(MessageResult.Failed("borrowed failed result"));
			}, CancellationToken.None);
			result.Succeeded.ShouldBeFalse();
			handlerThrows.ShouldBeFalse("a borrowed exception must propagate unchanged");
		}
		catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
		{
			handlerThrows.ShouldBeTrue();
		}

		invocations.ShouldBe(1);
		responsibility.Disposition.ShouldBe(InboxLeaseDisposition.Admitted);
		(await harness.ReadRawAsync()).ShouldBe(before, "the borrower cannot acquire a replacement term or consume the final attempt before the drain publishes");
	}

	private sealed class Harness : IAsyncDisposable
	{
		internal const string Id = "retry-message";
		internal const string Handler = RetryProbeName;
		private readonly ConnectionMultiplexer _connection;
		private readonly ServiceProvider _services;
		private readonly PollyTransportCircuitBreakerRegistry _breakers = new();
		private InboxProcessor _processor = null!;
		private bool _inventoryObserved;

		private Harness(ConnectionMultiplexer connection, RedisInboxStore inner, ServiceProvider services, RedisKey key)
		{
			_connection = connection;
			Inner = inner;
			_services = services;
			Key = key;
		}

		internal RedisInboxStore Inner { get; }
		internal IDatabase Database => _connection.GetDatabase();
		internal RedisKey Key { get; }
		internal Func<Task>? AfterInventory { get; set; }
		internal Func<Task>? DuringDispatch { get; set; }
		internal Func<IDictionary<string, string>, Task>? DuringPublication { get; set; }
		internal int Dispatches { get; private set; }
		internal int Publications { get; private set; }
		internal List<int> PublishedAttemptCounts { get; } = [];

		internal static async Task<Harness> CreateAsync(RedisContainerFixture fixture, int maxAttempts, bool circuitOpen = false)
		{
			fixture.DockerAvailable.ShouldBeTrue("the drain regression requires a real Redis provider");
			MessageTypeRegistry.RegisterType<RetryProbe>();
			var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
			var prefix = $"drain-ownership-{Guid.NewGuid():N}";
			var inner = new RedisInboxStore(connection, Options.Create(new RedisInboxOptions
			{
				ConnectionString = fixture.ConnectionString,
				KeyPrefix = prefix,
			}), NullLogger<RedisInboxStore>.Instance, UntenantedContext.Instance);
			var dispatcher = A.Fake<IDispatcher>();
			var services = new ServiceCollection().AddLogging().AddMetrics().AddScoped(_ => dispatcher).BuildServiceProvider();
			var harness = new Harness(connection, inner, services, $"{prefix}:__untenanted__:{Id}:{Handler}");
			var store = A.Fake<IInboxStore>(options => options.Wrapping(inner)
				.Implements<IInboxStoreAdmin>().Implements<ILeasedInboxStore>());
			A.CallTo(() => ((IInboxStoreAdmin)store).GetAllTenantsRecoveryEntriesAsync(
					A<DateTimeOffset?>._, A<int>._, A<CancellationToken>._))
				.ReturnsLazily((DateTimeOffset? cutoff, int batch, CancellationToken token) =>
					new ValueTask<IEnumerable<InboxEntry>>(harness.InventoryAsync(cutoff, batch, token)));
			A.CallTo(() => ((IInboxStoreAdmin)store).MarkFailedAsync(A<KeyedTenantPartition>._, A<string>._,
					A<string>._, A<string>._, A<int>._, A<CancellationToken>._))
				.ReturnsLazily((KeyedTenantPartition tenant, string id, string handler, string error, int count, CancellationToken token) =>
					inner.MarkFailedAsync(tenant, id, handler, error, count, token));
			A.CallTo(() => ((ILeasedInboxStore)store).TryAcquireLeaseAsync(A<string>._, A<string>._, A<TimeSpan>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, TimeSpan duration, CancellationToken token) =>
					inner.TryAcquireLeaseAsync(id, handler, duration, token));
			A.CallTo(() => ((ILeasedInboxStore)store).TryAcquireRecoveryLeaseAsync(A<string>._, A<string>._, A<TimeSpan>._,
					A<DateTimeOffset>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, TimeSpan duration, DateTimeOffset cutoff, CancellationToken token) =>
					inner.TryAcquireRecoveryLeaseAsync(id, handler, duration, cutoff, token));
			A.CallTo(() => ((ILeasedInboxStore)store).RecordRecoveryDispositionAsync(A<string>._, A<string>._, A<InboxRetryLease>._,
					A<InboxRecoveryDisposition>._, A<bool>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, InboxRetryLease lease, InboxRecoveryDisposition disposition,
					bool recordFailure, string error, CancellationToken token) =>
					inner.RecordRecoveryDispositionAsync(id, handler, lease, disposition, recordFailure, error, token));
			A.CallTo(() => ((ILeasedInboxStore)store).FailRetryAsync(A<string>._, A<string>._, A<InboxRetryLease>._,
					A<string>._, A<DateTimeOffset?>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, InboxRetryLease lease, string error, DateTimeOffset? next, CancellationToken token) =>
					inner.FailRetryAsync(id, handler, lease, error, next, token));
			A.CallTo(() => ((ILeasedInboxStore)store).FailAsync(A<string>._, A<string>._, A<LeaseToken>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, LeaseToken lease, string error, CancellationToken token) =>
					inner.FailAsync(id, handler, lease, error, token));
			A.CallTo(() => ((ILeasedInboxStore)store).CompleteAsync(A<string>._, A<string>._, A<LeaseToken>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string handler, LeaseToken lease, CancellationToken token) => inner.CompleteAsync(id, handler, lease, token));
			A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.ReturnsLazily(() => new ValueTask<IMessageResult>(harness.DispatchAsync()));
			var dlq = A.Fake<IDeadLetterQueue>();
			A.CallTo(() => dlq.EnqueueAsync(A<IInboxMessage>._, A<DeadLetterReason>._, A<CancellationToken>._,
					A<Exception?>._, A<IDictionary<string, string>?>._))
				.ReturnsLazily((IInboxMessage message, DeadLetterReason reason, CancellationToken token, Exception? exception,
					IDictionary<string, string>? metadata) => harness.PublishAsync(message, metadata!));
			var backoff = A.Fake<IBackoffCalculator>();
			A.CallTo(() => backoff.CalculateDelay(A<int>._)).Returns(TimeSpan.Zero);
			ITransportCircuitBreakerRegistry breakers = harness._breakers;
			if (circuitOpen)
			{
				var openPolicy = A.Fake<ICircuitBreakerPolicy>();
				A.CallTo(() => openPolicy.State).Returns(CircuitState.Open);
				breakers = A.Fake<ITransportCircuitBreakerRegistry>();
				A.CallTo(() => breakers.GetOrCreate(A<string>._)).Returns(openPolicy);
			}
			harness._processor = new InboxProcessor(Options.Create(new DrainOptions
			{
				MaxAttempts = maxAttempts,
				Capacity = { QueueCapacity = 1, ProducerBatchSize = 1, ConsumerBatchSize = 1, PerRunTotal = 1, ParallelProcessingDegree = 1 },
				BatchTuning = { BatchProcessingTimeout = TimeSpan.FromSeconds(30) },
			}), store, services, new DispatchJsonSerializer(), NullLogger<InboxProcessor>.Instance,
				breakers, backoffCalculator: backoff, deadLetterQueue: dlq);
			harness._processor.Init("retry-ownership-probe");
			await inner.CreateEntryAsync(Id, Handler, typeof(RetryProbe).Name,
				JsonSerializer.SerializeToUtf8Bytes(new RetryProbe(Id)), new Dictionary<string, object>(), CancellationToken.None);
			await inner.MarkFailedAsync(Id, Handler, "initial failure", CancellationToken.None);
			await harness.MakeDueAsync();
			return harness;
		}

		internal Task DrainAsync() => _processor.DispatchPendingMessagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
		internal async Task<string?> ReadRawAsync() => (string?)await Database.StringGetAsync(Key);
		internal async Task<JsonObject> ReadAsync() => JsonNode.Parse((await ReadRawAsync())!)!.AsObject();
		internal async Task ChangeAsync(Action<JsonObject> update)
		{
			var row = await ReadAsync();
			update(row);
			await Database.StringSetAsync(Key, row.ToJsonString());
		}
		internal Task MakeDueAsync() => ChangeAsync(row => row["LastAttemptAt"] = DateTimeOffset.Parse("2020-01-01T00:00:00Z"));

		private async Task<IEnumerable<InboxEntry>> InventoryAsync(DateTimeOffset? cutoff, int batch, CancellationToken token)
		{
			var snapshot = (await Inner.GetAllTenantsRecoveryEntriesAsync(cutoff, batch, token)).ToArray();
			if (!_inventoryObserved && snapshot.Length != 0)
			{
				_inventoryObserved = true;
				if (AfterInventory is not null) await AfterInventory();
			}
			return snapshot;
		}

		private async Task<IMessageResult> DispatchAsync()
		{
			Dispatches++;
			if (DuringDispatch is not null) await DuringDispatch();
			throw new InvalidOperationException("handler failure");
		}

		private async Task<Guid> PublishAsync(IInboxMessage message, IDictionary<string, string> metadata)
		{
			PublishedAttemptCounts.Add(message.Attempts);
			Publications++;
			if (DuringPublication is not null) await DuringPublication(metadata);
			return Guid.NewGuid();
		}

		public async ValueTask DisposeAsync()
		{
			await _processor.DisposeAsync();
			_breakers.Dispose();
			await _services.DisposeAsync();
			await Database.KeyDeleteAsync(Key);
			await Inner.DisposeAsync();
			await _connection.DisposeAsync();
		}
	}
}
