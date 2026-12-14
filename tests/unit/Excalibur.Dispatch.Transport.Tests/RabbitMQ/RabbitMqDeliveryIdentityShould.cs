// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;

using RabbitMqBasicProperties = RabbitMQ.Client.BasicProperties;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ;

/// <summary>
/// The identity and delivery count a RabbitMQ delivery reports, on both the pull receiver and the push
/// subscriber. A delivery tag is per channel and changes on every redelivery, so it must never be the
/// message identity; and a classic queue reports no count, so the count must say "unknown" rather than
/// a number that saturates at 2.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqDeliveryIdentityShould
{
	private const string Queue = "identity-queue";

	[Fact]
	public async Task Report_no_message_identity_when_the_publisher_supplied_none()
	{
		var channel = A.Fake<IChannel>();
		await using var receiver = new RabbitMqTransportReceiver(channel, Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance);

		var first = await PullAsync(receiver, channel, 7, redelivered: false, new RabbitMqBasicProperties());
		var redelivery = await PullAsync(receiver, channel, 8, redelivered: true, new RabbitMqBasicProperties());

		first.MessageId.ShouldBeNull();
		redelivery.MessageId.ShouldBeNull();
		first.DeliveryId.ShouldNotBe(redelivery.DeliveryId, "DeliveryId is the per-delivery correlation value");
	}

	[Fact]
	public async Task Report_the_publisher_identity_on_every_delivery()
	{
		var channel = A.Fake<IChannel>();
		await using var receiver = new RabbitMqTransportReceiver(channel, Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance);

		var first = await PullAsync(receiver, channel, 7, redelivered: false, new RabbitMqBasicProperties { MessageId = "pub-1" });
		var redelivery = await PullAsync(receiver, channel, 8, redelivered: true, new RabbitMqBasicProperties { MessageId = "pub-1" });

		first.MessageId.ShouldBe("pub-1");
		redelivery.MessageId.ShouldBe("pub-1");
	}

	[Theory]
	[InlineData(false, null, 1)]   // a first delivery is known to be the first
	[InlineData(true, null, null)] // classic queue redelivery: the broker does not count
	[InlineData(true, 4L, 5)]      // quorum queue: x-delivery-count counts PRIOR deliveries
	[InlineData(false, 0L, 1)]
	public async Task Pull_report_the_broker_delivery_count_or_unknown(bool redelivered, long? priorDeliveries, int? expected)
	{
		var channel = A.Fake<IChannel>();
		await using var receiver = new RabbitMqTransportReceiver(channel, Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance);

		var message = await PullAsync(receiver, channel, 3, redelivered, Props(priorDeliveries));

		message.DeliveryCount.ShouldBe(expected);
	}

	[Theory]
	[InlineData(false, null, 1)]
	[InlineData(true, null, null)]
	[InlineData(true, 4L, 5)]
	public async Task Push_report_the_same_count_as_pull(bool redelivered, long? priorDeliveries, int? expected)
	{
		var channel = A.Fake<IChannel>();
		var ready = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._, A<bool>._, A<string>._, A<bool>._, A<bool>._,
				A<IDictionary<string, object?>>._, A<IAsyncBasicConsumer>._, A<CancellationToken>._))
			.Invokes(call => ready.TrySetResult((IAsyncBasicConsumer)call.Arguments[6]!))
			.Returns(Task.FromResult("consumer-tag"));

		var subscriber = new RabbitMqTransportSubscriber(channel, Queue, Queue, NullLogger<RabbitMqTransportSubscriber>.Instance,
			prefetchCount: 0, prefetchGlobal: false, maxPayloadBytes: null);
		TransportReceivedMessage? seen = null;
		using var cts = new CancellationTokenSource();
		var subscribe = subscriber.SubscribeAsync((m, _) => { seen = m; return Task.FromResult(MessageAction.Acknowledge); }, cts.Token);

		var consumer = await ready.Task;
		await consumer.HandleBasicDeliverAsync("consumer-tag", 11, redelivered, "ex", "rk", Props(priorDeliveries),
			new byte[] { 1 }, CancellationToken.None);
		await cts.CancelAsync();
		await subscribe;

		seen.ShouldNotBeNull();
		seen.DeliveryCount.ShouldBe(expected);
		seen.MessageId.ShouldBeNull();
	}

	private static RabbitMqBasicProperties Props(long? priorDeliveries) =>
		priorDeliveries is { } prior
			? new RabbitMqBasicProperties { Headers = new Dictionary<string, object?> { ["x-delivery-count"] = prior } }
			: new RabbitMqBasicProperties();

	private static async Task<TransportReceivedMessage> PullAsync(
		RabbitMqTransportReceiver receiver, IChannel channel, ulong tag, bool redelivered, RabbitMqBasicProperties properties)
	{
		var delivery = new BasicGetResult(tag, redelivered, "", Queue, 0, properties, new byte[] { 1 });
		A.CallTo(() => channel.BasicGetAsync(Queue, false, A<CancellationToken>._)).ReturnsNextFromSequence(delivery, null);
		var received = await receiver.ReceiveAsync(1, CancellationToken.None);
		return received.ShouldHaveSingleItem();
	}
}
