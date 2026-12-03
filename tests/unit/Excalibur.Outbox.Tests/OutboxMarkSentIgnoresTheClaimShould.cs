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

using DeliveryOutboxOptions = Excalibur.Dispatch.Options.Delivery.OutboxDeliveryOptions;
using DispatchMessageResult = Excalibur.Dispatch.MessageResult;
using ProducerMetadata = Excalibur.Dispatch.Metadata.MessageMetadata;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// "It was sent" is true whoever holds the claim. A publish that outlasts the claim's lease, and is then
/// accepted by the transport, must still be recorded as sent; refusing the mark because the lease lapsed
/// and someone re-claimed the row guarantees that the row is published again.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
[Trait("Priority", "0")]
public sealed class OutboxMarkSentIgnoresTheClaimShould
{
	private static readonly TimeSpan PastTheLease = TimeSpan.FromMilliseconds(1300);

	[Theory]
	[InlineData(1, false)]
	[InlineData(4, false)]
	[InlineData(1, true)]
	[InlineData(4, true)]
	public async Task RecordTheSend_WhenTheLeaseLapsedAndTheRowWasReclaimedDuringThePublish(int parallelProcessingDegree, bool fenced)
	{
		MessageTypeRegistry.RegisterType<SlowProbeEvent>();

		var reclaimedDuringPublish = -1;
		var dispatcher = A.Fake<IDispatcher>();

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryOutboxStore(o => o.LeaseTimeoutSeconds = 1);
		_ = services.AddScoped(_ => dispatcher);
		await using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredKeyedService<IOutboxStore>("inmemory");

		_ = A.CallTo(() => dispatcher.DispatchAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.ReturnsLazily(() => new ValueTask<IMessageResult>(PublishOutlastingTheLeaseAsync()));

		async Task<IMessageResult> PublishOutlastingTheLeaseAsync()
		{
			// The publish outlasts the lease, and another poller re-claims the row meanwhile.
			await Task.Delay(PastTheLease).ConfigureAwait(false);
			reclaimedDuringPublish = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).Count();
			return DispatchMessageResult.Success();
		}

		var options = Options.Create(new DeliveryOutboxOptions
		{
			QueueCapacity = 4,
			ProducerBatchSize = 1,
			ConsumerBatchSize = 1,
			PerRunTotal = 1,
			MaxAttempts = 3,
			BatchProcessing = { ParallelProcessingDegree = parallelProcessingDegree },
		});
		var serializer = new DispatchJsonSerializer();

		await using var processor = new OutboxProcessor(
			options, store, serializer, MeteredServiceProvider.With(provider), NullLogger<OutboxProcessor>.Instance,
			deadLetterQueue: NullDeadLetterQueue.Instance,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance,
			leaderGate: fenced ? new FixedTokenGate() : null);
		processor.Init("mark-sent-ignores-claim");
		await using var outbox = new MessageOutbox(store, processor, serializer, options, NullLogger<MessageOutbox>.Instance);

		await outbox.SaveEventsAsync([new SlowProbeEvent("slow")], Metadata(), CancellationToken.None).ConfigureAwait(false);
		_ = await processor.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);

		reclaimedDuringPublish.ShouldBe(1, "the arrangement must actually re-claim the row while the publish is in flight");

		await Task.Delay(PastTheLease).ConfigureAwait(false);
		var stillUnsent = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).Count();
		stillUnsent.ShouldBe(0, "the transport accepted the message, so it is sent; leaving it unsent republishes it");
	}

	private static ProducerMetadata Metadata() => new()
	{
		MessageId = Guid.NewGuid().ToString(),
		CorrelationId = "correlation-slow-probe",
		MessageType = typeof(SlowProbeEvent).FullName!,
		ContentType = "application/json",
		CreatedTimestampUtc = DateTimeOffset.UtcNow,
	};

	private sealed record SlowProbeEvent(string Value) : IIntegrationEvent;

	// A leader holding a constant fencing token, so the processor drains through the fenced members.
	private sealed class FixedTokenGate : ILeaderProcessingGate
	{
		public bool ShouldProcess => true;
		public long? FencingToken => 7;
		public ValueTask RelinquishAsync(long? observedHighWater, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}
}
