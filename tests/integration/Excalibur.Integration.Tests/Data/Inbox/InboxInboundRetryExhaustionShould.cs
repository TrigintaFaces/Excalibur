// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text.Json;

using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Resilience.Polly;
using Excalibur.Inbox.Redis;
using Excalibur.Integration.Tests.Redis;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

using Tests.Shared.Infrastructure;

using DrainOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>Exercises the ordinary Redis middleware path before a new processor drains its durable failures.</summary>
[Collection(RedisTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
[Trait("Database", "Redis")]
public sealed class InboxInboundRetryExhaustionShould(RedisContainerFixture fixture)
{
	[Fact]
	public async Task ProcessAnOrdinaryInboundFailureBelowTheDrainCeiling()
	{
		await using var harness = await Harness.CreateAsync(fixture);
		await harness.SeedAndFailInboundAsync(Harness.SiblingId, 1);

		await harness.DrainWithFreshProcessorAsync();

		harness.DrainMessages.ToArray().ShouldBe([Harness.Message(Harness.SiblingId)]);
		(await harness.ReadAsync(Harness.SiblingId)).Status.ShouldBe(InboxStatus.Processed);
		harness.Publications.ShouldBeEmpty();
	}

	[Fact]
	public async Task DeadLetterAnEntryExhaustedByInboundFailuresWithoutRunningItsHandlerAgain()
	{
		await using var harness = await Harness.CreateAsync(fixture);
		await harness.SeedAndFailInboundAsync(Harness.ExhaustedId, 2);
		await harness.SeedAndFailInboundAsync(Harness.SiblingId, 1);
		harness.InboundHandlerCalls.ShouldBe(3);
		harness.Publications.ShouldBeEmpty("ordinary middleware failures have not published either entry");

		await harness.DrainWithFreshProcessorAsync();

		harness.DrainMessages.ToArray().ShouldBe([Harness.Message(Harness.SiblingId)],
			"the below-ceiling sibling must run, while the exhausted entry must take a DLQ-only path");
		(await harness.ReadAsync(Harness.SiblingId)).Status.ShouldBe(InboxStatus.Processed,
			"the same real Redis inventory and fresh processor must demonstrably process eligible work");
		(await harness.ReadAsync(Harness.ExhaustedId)).Payload.ShouldBe(Harness.Payload(Harness.ExhaustedId));
		harness.Publications.Count.ShouldBe(1,
			"two ordinary middleware failures exhausted the shared budget, but did not acknowledge a dead-letter handoff");
		var publication = harness.Publications.Single();
		publication.MessageId.ShouldBe(Harness.ExhaustedId);
		publication.Reason.ShouldBe(DeadLetterReason.MaxRetriesExceeded);
		publication.Payload.ShouldBe(Harness.Payload(Harness.ExhaustedId));
		publication.Attempts.ShouldBe("2", "routing an exhausted entry must not invent another handler attempt");
	}

	// The middleware's second key term is the name the message DECLARES, not its CLR type name.
	private const string InboundRetryExhaustionProbeName = "zz.probe.inbound-retry-exhaustion";

	[MessageName(InboundRetryExhaustionProbeName)]
	private sealed record InboundRetryExhaustionProbe(string Id, string Value) : IDispatchEvent;

	private sealed record Publication(string MessageId, DeadLetterReason Reason, byte[] Payload, string? Attempts);

	private sealed class Harness : IAsyncDisposable
	{
		internal const string ExhaustedId = "exhausted-inbound";
		internal const string SiblingId = "below-ceiling-sibling";
		private const string Handler = InboundRetryExhaustionProbeName;
		private readonly ConnectionMultiplexer _connection;
		private readonly RedisInboxOptions _options;
		private readonly RedisInboxStore _inboundStore;
		private readonly List<string> _messageIds = [];

		private Harness(ConnectionMultiplexer connection, RedisInboxOptions options)
		{
			_connection = connection;
			_options = options;
			_inboundStore = CreateStore();
		}

		internal ConcurrentQueue<InboundRetryExhaustionProbe> DrainMessages { get; } = new();
		internal ConcurrentQueue<Publication> Publications { get; } = new();
		internal int InboundHandlerCalls { get; private set; }

		internal static async Task<Harness> CreateAsync(RedisContainerFixture fixture)
		{
			fixture.EnsureAvailable();
			MessageTypeRegistry.RegisterType<InboundRetryExhaustionProbe>();
			var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
			return new Harness(connection, new RedisInboxOptions
			{
				ConnectionString = fixture.ConnectionString,
				KeyPrefix = $"inbound-retry-exhaustion-{Guid.NewGuid():N}",
			});
		}

		internal static InboundRetryExhaustionProbe Message(string id) => new(id, $"preserved payload for {id}");
		internal static byte[] Payload(string id) => JsonSerializer.SerializeToUtf8Bytes(Message(id));

		internal async Task SeedAndFailInboundAsync(string id, int failures)
		{
			// Ordinary lease acquisition has no body argument. Seed a complete public inbox entry, then
			// let the real middleware acquire and settle each fresh inbound delivery itself.
			await _inboundStore.CreateEntryAsync(id, Handler, typeof(InboundRetryExhaustionProbe).Name,
				Payload(id), new Dictionary<string, object> { ["Origin"] = "ordinary-inbound-control" }, CancellationToken.None);
			_messageIds.Add(id);
			var initial = await ReadAsync(id);
			AssertIdentityAndPayload(initial, id);
			initial.Status.ShouldBe(InboxStatus.Received);
			initial.RetryCount.ShouldBe(0);
			var middleware = new InboxMiddleware(Options.Create(new InboxConfigurationOptions { Enabled = true }),
				_inboundStore,
				null,
				NullLogger<InboxMiddleware>.Instance,
				Excalibur.Dispatch.UntenantedContext.Instance,
				Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

			for (var attempt = 1; attempt <= failures; attempt++)
			{
				// No borrowed lease feature is supplied. A new context forces ordinary admission for
				// the same persisted message/type identity on every actual middleware invocation.
				var context = new MessageContext { MessageId = id };
				var previousCalls = InboundHandlerCalls;
				var result = await middleware.InvokeAsync(Message(id), context, (_, _, _) =>
				{
					InboundHandlerCalls++;
					return new ValueTask<IMessageResult>(MessageResult.Failed("actual ordinary inbound handler failure"));
				}, CancellationToken.None);

				result.Succeeded.ShouldBeFalse();
				InboundHandlerCalls.ShouldBe(previousCalls + 1, "each charged attempt must reach the handler");
				var failed = await ReadAsync(id);
				failed.Status.ShouldBe(InboxStatus.Failed);
				failed.RetryCount.ShouldBe(attempt, "only production middleware finalization may increment the count");
				failed.ReceivedAt.ShouldBe(initial.ReceivedAt);
				AssertIdentityAndPayload(failed, id);
				Publications.ShouldBeEmpty();
			}
		}

		internal async Task DrainWithFreshProcessorAsync()
		{
			// Neither this store nor this processor has observed the inbound calls in memory. There
			// are no wrapped inventory/admission methods and no direct retry-count mutations.
			await using var store = CreateStore();
			var dispatcher = A.Fake<IDispatcher>();
			A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.ReturnsLazily((IDispatchMessage message, IMessageContext context, CancellationToken token) =>
				{
					var probe = message.ShouldBeOfType<InboundRetryExhaustionProbe>();
					context.MessageId.ShouldBe(probe.Id);
					DrainMessages.Enqueue(probe);
					return new ValueTask<IMessageResult>(MessageResult.Success());
				});
			var dlq = A.Fake<IDeadLetterQueue>();
			A.CallTo(() => dlq.EnqueueAsync(A<IInboxMessage>._, A<DeadLetterReason>._, A<CancellationToken>._,
					A<Exception?>._, A<IDictionary<string, string>?>._))
				.ReturnsLazily((IInboxMessage message, DeadLetterReason reason, CancellationToken token, Exception? exception,
					IDictionary<string, string>? metadata) =>
				{
					Publications.Enqueue(new Publication(message.ExternalMessageId, reason, message.MessageBody.ToArray(),
						metadata is not null && metadata.TryGetValue("Attempts", out var attempts) ? attempts : null));
					return Task.FromResult(Guid.NewGuid());
				});
			var backoff = A.Fake<IBackoffCalculator>();
			A.CallTo(() => backoff.CalculateDelay(A<int>._)).Returns(TimeSpan.Zero);
			using var breakers = new PollyTransportCircuitBreakerRegistry();
			await using var services = new ServiceCollection().AddLogging().AddMetrics()
				.AddScoped(_ => dispatcher).BuildServiceProvider();
			await using var processor = new InboxProcessor(Options.Create(new DrainOptions
			{
				MaxAttempts = 2,
				Capacity = { QueueCapacity = 2, ProducerBatchSize = 2, ConsumerBatchSize = 2, PerRunTotal = 2, ParallelProcessingDegree = 1 },
				BatchTuning = { BatchProcessingTimeout = TimeSpan.FromSeconds(30) },
			}), store, services, new DispatchJsonSerializer(), NullLogger<InboxProcessor>.Instance,
				breakers, backoffCalculator: backoff, deadLetterQueue: dlq);
			processor.Init("ordinary-inbound-exhaustion-probe");
			await processor.DispatchPendingMessagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
		}

		internal async Task<InboxEntry> ReadAsync(string id) =>
			(await _inboundStore.GetEntryAsync(id, Handler, CancellationToken.None)).ShouldNotBeNull();

		private static void AssertIdentityAndPayload(InboxEntry entry, string id)
		{
			entry.MessageId.ShouldBe(id);
			entry.HandlerType.ShouldBe(Handler);
			entry.MessageType.ShouldBe(typeof(InboundRetryExhaustionProbe).Name);
			entry.Payload.ShouldBe(Payload(id));
			entry.Metadata["Origin"].ToString().ShouldBe("ordinary-inbound-control");
			entry.TenantId.ShouldBe(KeyedTenantPartition.Untenanted.TenantId);
		}

		private RedisInboxStore CreateStore() => new(_connection, Options.Create(_options),
			NullLogger<RedisInboxStore>.Instance, UntenantedContext.Instance);

		public async ValueTask DisposeAsync()
		{
			foreach (var id in _messageIds)
			{
				await _connection.GetDatabase().KeyDeleteAsync($"{_options.KeyPrefix}:__untenanted__:{id}:{Handler}");
			}

			await _inboundStore.DisposeAsync();
			await _connection.DisposeAsync();
		}
	}
}
