// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Excalibur.Dispatch.Transport.RabbitMQ;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;

using Tests.Shared.Categories;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ;

/// <summary>
/// The RabbitMQ receiver replaces a channel the broker closed on its next poll. Delivery tags restart on every
/// channel, so a delivery is settled on the channel that issued it, never on its replacement, where the same tag names
/// a different message.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqReceiverChannelRecoveryShould
{
	[Fact]
	public async Task Poll_on_a_replacement_when_the_channel_has_closed()
	{
		var closed = Channel(isOpen: false, tag: null);
		var replacement = Channel(isOpen: true, tag: 1);
		await using var receiver = Receiver(closed, () => replacement);

		var received = await receiver.ReceiveAsync(1, CancellationToken.None);

		received.ShouldHaveSingleItem();
		A.CallTo(() => closed.BasicGetAsync(A<string>._, A<bool>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task Settle_a_delivery_on_the_channel_that_issued_it_after_the_channel_is_replaced()
	{
		var first = Channel(isOpen: true, tag: 1);
		var second = Channel(isOpen: true, tag: 1);
		await using var receiver = Receiver(first, () => second);

		var early = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
		A.CallTo(() => first.IsOpen).Returns(false);
		var late = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		// Both deliveries carry tag 1. The early one belongs to the closed channel; acknowledging it there fails and
		// the broker redelivers it. Acknowledging it on the replacement would settle the late one instead.
		late.DeliveryId.ShouldNotBe(early.DeliveryId);
		await receiver.AcknowledgeAsync(early, CancellationToken.None);
		A.CallTo(() => first.BasicAckAsync(1, false, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => second.BasicAckAsync(A<ulong>._, A<bool>._, A<CancellationToken>._)).MustNotHaveHappened();

		// LIVENESS: the late delivery settles on its own channel.
		await receiver.AcknowledgeAsync(late, CancellationToken.None);
		A.CallTo(() => second.BasicAckAsync(1, false, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Declare_the_topology_before_the_first_poll()
	{
		var channel = Channel(isOpen: true, tag: 1);
		var declared = 0;
		await using var receiver = new RabbitMqTransportReceiver(
			channel, "orders", "orders", NullLogger<RabbitMqTransportReceiver>.Instance,
			ensureTopology: (_, _) =>
			{
				declared++;
				return Task.CompletedTask;
			});

		_ = await receiver.ReceiveAsync(1, CancellationToken.None);
		_ = await receiver.ReceiveAsync(1, CancellationToken.None);

		declared.ShouldBe(1);
	}

	private static RabbitMqTransportReceiver Receiver(IChannel channel, Func<IChannel> next) =>
		new(channel, "orders", "orders", NullLogger<RabbitMqTransportReceiver>.Instance,
			channelFactory: _ => Task.FromResult(next()));

	private static IChannel Channel(bool isOpen, ulong? tag)
	{
		var channel = A.Fake<IChannel>();
		A.CallTo(() => channel.IsOpen).Returns(isOpen);
		var delivered = false;
		A.CallTo(() => channel.BasicGetAsync(A<string>._, A<bool>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				if (tag is not { } deliveryTag || delivered)
				{
					return Task.FromResult<BasicGetResult?>(null);
				}

				delivered = true;
				return Task.FromResult<BasicGetResult?>(new BasicGetResult(
					deliveryTag, redelivered: false, exchange: "", routingKey: "orders", messageCount: 0,
					basicProperties: new global::RabbitMQ.Client.BasicProperties(), body: new byte[] { 1 }));
			});
		A.CallTo(() => channel.BasicAckAsync(A<ulong>._, A<bool>._, A<CancellationToken>._)).Returns(ValueTask.CompletedTask);
		return channel;
	}
}
