// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using DeliveryOutboxOptions = Excalibur.Dispatch.Options.Delivery.OutboxDeliveryOptions;
using DispatchMessageResult = Excalibur.Dispatch.MessageResult;
using ProducerMetadata = Excalibur.Dispatch.Metadata.MessageMetadata;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// A message whose publish kills the process is claimed again with no failure ever recorded, so a ceiling on
/// recorded failures never reaches it. Every claim is a delivery: a row claimed more than
/// <see cref="DeliveryOutboxOptions.MaxDeliveryCount"/> times is dead-lettered instead of published again.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxProcessorDeliveryCeilingShould
{
	private const int LeaseSeconds = 10;

	[Fact]
	public async Task DeadLetterTheRow_InsteadOfPublishingIt_OnceItWasClaimedMoreThanTheCeiling()
	{
		var run = await RunAsync(maxDeliveryCount: 2, abandonedClaims: 2);

		run.Published.ShouldBe(0, "two deliveries already died without completing; a third would take the host down again");
		run.DeadLettered.ShouldBe([DeadLetterReason.PoisonMessage]);
	}

	[Fact]
	public async Task PublishTheRow_WhileItIsUnderTheCeiling()
	{
		var run = await RunAsync(maxDeliveryCount: 3, abandonedClaims: 2);

		run.Published.ShouldBe(1);
		run.DeadLettered.ShouldBeEmpty();
	}

	[Fact]
	public async Task NotCountAgainstTheFailureRetryColumn()
	{
		var run = await RunAsync(maxDeliveryCount: 3, abandonedClaims: 2);

		run.RetryCountSeenByTheDispatch.ShouldBe(0, "abandoned claims are deliveries, not recorded failures");
	}

	private static async Task<(int Published, List<DeadLetterReason> DeadLettered, int RetryCountSeenByTheDispatch)> RunAsync(
		int maxDeliveryCount, int abandonedClaims)
	{
		MessageTypeRegistry.RegisterType<CeilingProbeEvent>();

		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var published = 0;
		var dispatcher = A.Fake<IDispatcher>();
		_ = A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				_ = Interlocked.Increment(ref published);
				return new ValueTask<IMessageResult>(DispatchMessageResult.Success());
			});

		var deadLettered = new List<DeadLetterReason>();
		var queue = A.Fake<IDeadLetterQueue>();
		_ = A.CallTo(() => queue.EnqueueAsync(A<IOutboxMessage>._, A<DeadLetterReason>._, A<CancellationToken>._,
				A<Exception?>._, A<IDictionary<string, string>?>._))
			.ReturnsLazily((IOutboxMessage _, DeadLetterReason reason, CancellationToken _, Exception? _, IDictionary<string, string>? _) =>
			{
				deadLettered.Add(reason);
				return Task.FromResult(Guid.NewGuid());
			});

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<TimeProvider>(clock);
		_ = services.AddInMemoryOutboxStore(o => o.LeaseTimeoutSeconds = LeaseSeconds);
		_ = services.AddScoped(_ => dispatcher);
		await using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredKeyedService<IOutboxStore>("inmemory");

		var options = Options.Create(new DeliveryOutboxOptions
		{
			QueueCapacity = 4,
			ProducerBatchSize = 1,
			ConsumerBatchSize = 1,
			PerRunTotal = 1,
			MaxAttempts = 5,
			MaxDeliveryCount = maxDeliveryCount,
		});
		var serializer = new DispatchJsonSerializer();

		await using var processor = new OutboxProcessor(
			options, store, serializer, MeteredServiceProvider.With(provider), NullLogger<OutboxProcessor>.Instance,
			deadLetterQueue: queue,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance);
		processor.Init("delivery-ceiling");
		await using var outbox = new MessageOutbox(store, processor, serializer, options, NullLogger<MessageOutbox>.Instance);

		await outbox.SaveEventsAsync([new CeilingProbeEvent("poison")], Metadata(), CancellationToken.None);

		// Each of these claims stands for a delivery whose publish took the process down: nothing is ever
		// recorded against the row, and it becomes claimable again only when the lease lapses.
		var retryCountSeen = -1;
		for (var i = 0; i < abandonedClaims; i++)
		{
			var claimed = (await store.GetUnsentMessagesAsync(1, CancellationToken.None)).ToList();
			claimed.Count.ShouldBe(1, "the arrangement must actually claim the row each time");
			retryCountSeen = claimed[0].RetryCount;
			clock.Advance(TimeSpan.FromSeconds(LeaseSeconds + 1));
		}

		_ = await processor.DispatchPendingMessagesAsync(CancellationToken.None);
		return (Volatile.Read(ref published), deadLettered, retryCountSeen);
	}

	private static ProducerMetadata Metadata() => new()
	{
		MessageId = Guid.NewGuid().ToString(),
		CorrelationId = "correlation-ceiling-probe",
		MessageType = typeof(CeilingProbeEvent).FullName!,
		ContentType = "application/json",
		CreatedTimestampUtc = DateTimeOffset.UtcNow,
	};

	private sealed record CeilingProbeEvent(string Value) : IIntegrationEvent;
}
