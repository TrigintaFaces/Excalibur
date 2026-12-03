// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using DotPulsar;
using DotPulsar.Abstractions;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Pulsar;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.Pulsar;

/// <summary>
/// A Pulsar reject without requeue is the dead-letter outcome: the message is produced to the configured
/// dead-letter topic BEFORE the original is acknowledged, and with no topic the reject is refused rather than
/// acknowledging the message away.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class PulsarDeadLetterShould
{
	private const string Topic = "persistent://public/default/orders";
	private static readonly MessageId NativeId = new(1, 42, -1, -1, Topic);

	[Fact]
	public async Task Produce_to_the_dead_letter_topic_before_acknowledging()
	{
		var consumer = Consumer(redeliveryCount: 0);
		var producer = A.Fake<IProducer<byte[]>>();
		var order = new List<string>();
		A.CallTo(() => producer.Send(A<MessageMetadata>._, A<byte[]>._, A<CancellationToken>._))
			.Invokes(() => order.Add("dead-letter"))
			.Returns(new ValueTask<MessageId>(NativeId));
		A.CallTo(() => consumer.Acknowledge(NativeId, A<CancellationToken>._))
			.Invokes(() => order.Add("ack"))
			.Returns(ValueTask.CompletedTask);
		await using var receiver = new PulsarTransportReceiver(consumer, Topic, NullLogger<PulsarTransportReceiver>.Instance, deadLetterProducer: producer);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None);

		order.ShouldBe(["dead-letter", "ack"]);
		A.CallTo(() => producer.Send(
				A<MessageMetadata>.That.Matches(m => m["message-id"] == "pub-1" && m["dead-letter-reason"] == "poison"),
				A<byte[]>.That.Matches(b => b.Length == 3), A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Refuse_a_reject_it_cannot_dead_letter_and_keep_the_message()
	{
		var consumer = Consumer(redeliveryCount: 0);
		await using var receiver = new PulsarTransportReceiver(consumer, Topic, NullLogger<PulsarTransportReceiver>.Instance);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		_ = await Should.ThrowAsync<TransportSettlementException>(() => receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None));

		A.CallTo(() => consumer.Acknowledge(A<MessageId>._, A<CancellationToken>._)).MustNotHaveHappened();

		// LIVENESS: the refused message is still settleable.
		await receiver.RejectAsync(message, "retry", requeue: true, CancellationToken.None);
		A.CallTo(() => consumer.RedeliverUnacknowledgedMessages(A<IEnumerable<MessageId>>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Not_acknowledge_when_the_dead_letter_write_fails()
	{
		var consumer = Consumer(redeliveryCount: 0);
		var producer = A.Fake<IProducer<byte[]>>();
		A.CallTo(() => producer.Send(A<MessageMetadata>._, A<byte[]>._, A<CancellationToken>._))
			.Returns(new ValueTask<MessageId>(Task.FromException<MessageId>(new IOException("broker unreachable"))));
		await using var receiver = new PulsarTransportReceiver(consumer, Topic, NullLogger<PulsarTransportReceiver>.Instance, deadLetterProducer: producer);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		_ = await Should.ThrowAsync<TransportSettlementException>(() => receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None));

		A.CallTo(() => consumer.Acknowledge(A<MessageId>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Theory]
	[InlineData(0u, 1)]
	[InlineData(3u, 4)]
	public async Task Report_the_delivery_count_counting_this_delivery(uint redeliveryCount, int expected)
	{
		var consumer = Consumer(redeliveryCount);
		await using var receiver = new PulsarTransportReceiver(consumer, Topic, NullLogger<PulsarTransportReceiver>.Instance);

		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		message.DeliveryCount.ShouldBe(expected);
		message.MessageId.ShouldBe("pub-1");
	}

	private static IConsumer<byte[]> Consumer(uint redeliveryCount)
	{
		var consumer = A.Fake<IConsumer<byte[]>>();
		var native = A.Fake<IMessage<byte[]>>();
		A.CallTo(() => native.MessageId).Returns(NativeId);
		A.CallTo(() => native.Value()).Returns(new byte[] { 1, 2, 3 });
		A.CallTo(() => native.RedeliveryCount).Returns(redeliveryCount);
		A.CallTo(() => native.Properties).Returns(new Dictionary<string, string> { ["message-id"] = "pub-1" });
		var queue = new Queue<IMessage<byte[]>>([native]);
		A.CallTo(() => consumer.Receive(A<CancellationToken>._))
			.ReturnsLazily(call => queue.Count > 0
				? new ValueTask<IMessage<byte[]>>(queue.Dequeue())
				: new ValueTask<IMessage<byte[]>>(Task.FromCanceled<IMessage<byte[]>>(new CancellationToken(true))));
		return consumer;
	}
}
