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
/// A claim is only exclusive for its lease. A row published after the lease lapsed may be published by
/// another poller at the same time, so the processor stops publishing a batch once too little of the lease
/// is left and leaves the rest of the claimed rows for lease recovery.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxProcessorClaimLeaseBudgetShould
{
	private const int LeaseSeconds = 10;

	[Theory]
	[InlineData(1)]
	[InlineData(4)]
	public async Task StopPublishingTheBatch_WhenTheClaimLeaseIsNearlySpent(int parallelProcessingDegree)
	{
		var (published, unsentAfterLease) = await RunAsync(parallelProcessingDegree, advancePerPublish: TimeSpan.FromSeconds(9));

		published.ShouldBe(1, "the second row's claim has a tenth of its lease left, so publishing it risks a concurrent duplicate");
		unsentAfterLease.ShouldBe(1, "the row left unpublished must stay in the outbox for lease recovery, not be lost");
	}

	[Theory]
	[InlineData(1)]
	[InlineData(4)]
	public async Task PublishTheWholeBatch_WhenTheLeaseHasRoom(int parallelProcessingDegree)
	{
		var (published, unsentAfterLease) = await RunAsync(parallelProcessingDegree, advancePerPublish: TimeSpan.FromSeconds(1));

		published.ShouldBe(2);
		unsentAfterLease.ShouldBe(0);
	}

	private static async Task<(int Published, int UnsentAfterLease)> RunAsync(int parallelProcessingDegree, TimeSpan advancePerPublish)
	{
		MessageTypeRegistry.RegisterType<LeaseProbeEvent>();

		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var published = 0;
		var dispatcher = A.Fake<IDispatcher>();
		_ = A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				_ = Interlocked.Increment(ref published);
				clock.Advance(advancePerPublish);
				return new ValueTask<IMessageResult>(DispatchMessageResult.Success());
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
			ProducerBatchSize = 2,
			ConsumerBatchSize = 1,
			PerRunTotal = 2,
			MaxAttempts = 3,
			BatchProcessing = { ParallelProcessingDegree = parallelProcessingDegree },
		});
		var serializer = new DispatchJsonSerializer();

		await using var processor = new OutboxProcessor(
			options, store, serializer, MeteredServiceProvider.With(provider), NullLogger<OutboxProcessor>.Instance,
			deadLetterQueue: NullDeadLetterQueue.Instance,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance);
		processor.Init("lease-budget");
		await using var outbox = new MessageOutbox(store, processor, serializer, options, NullLogger<MessageOutbox>.Instance);

		await outbox.SaveEventsAsync([new LeaseProbeEvent("a"), new LeaseProbeEvent("b")], Metadata(), CancellationToken.None);
		_ = await processor.DispatchPendingMessagesAsync(CancellationToken.None);
		var publishedThisRun = Volatile.Read(ref published);

		clock.Advance(TimeSpan.FromSeconds(LeaseSeconds + 1));
		var unsent = (await store.GetUnsentMessagesAsync(10, CancellationToken.None)).Count();
		return (publishedThisRun, unsent);
	}

	private static ProducerMetadata Metadata() => new()
	{
		MessageId = Guid.NewGuid().ToString(),
		CorrelationId = "correlation-lease-probe",
		MessageType = typeof(LeaseProbeEvent).FullName!,
		ContentType = "application/json",
		CreatedTimestampUtc = DateTimeOffset.UtcNow,
	};

	private sealed record LeaseProbeEvent(string Value) : IIntegrationEvent;
}
