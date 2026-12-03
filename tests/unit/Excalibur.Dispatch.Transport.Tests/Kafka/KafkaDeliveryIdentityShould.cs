// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// Kafka keeps no delivery count, so a received record must say its count is unknown rather than report
/// a number a retry policy would read as "never failed"; and its identity must name the same record on
/// every redelivery.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaDeliveryIdentityShould
{
	private const string Topic = "orders";

	[Theory]
	[InlineData(null, null, "orders:0:41")]
	[InlineData("pub-1", null, "pub-1")]
	[InlineData(null, "ce-7", "ce-7")]
	[InlineData("pub-1", "ce-7", "pub-1")]
	public async Task Receiver_report_an_unknown_count_and_a_redelivery_stable_identity(string? messageIdHeader, string? ceId, string expected)
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var queue = new Queue<KafkaConsumeResult?>([Record(41, messageIdHeader, ceId)]);
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => queue.Count > 0 ? queue.Dequeue() : null);
		var receiver = new KafkaTransportReceiver(consumer, Topic, NullLogger<KafkaTransportReceiver>.Instance, 1024, false, null);

		var message = (await receiver.ReceiveAsync(10, CancellationToken.None)).ShouldHaveSingleItem();

		message.DeliveryCount.ShouldBeNull("Kafka does not count deliveries");
		message.MessageId.ShouldBe(expected);
	}

	[Fact]
	public async Task Subscriber_report_the_same_identity_and_count_as_the_receiver()
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var queue = new Queue<KafkaConsumeResult>([Record(41, null, null)]);
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => queue.Count > 0 ? queue.Dequeue() : null);
		var subscriber = new KafkaTransportSubscriber(
			consumer, Topic, NullLogger<KafkaTransportSubscriber>.Instance, 1024, false, new KafkaPartitionProgress());
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		TransportReceivedMessage? handled = null;

		await subscriber.SubscribeAsync(
			(message, _) =>
			{
				handled = message;
				cts.Cancel();
				return Task.FromResult(MessageAction.Acknowledge);
			},
			cts.Token);

		handled.ShouldNotBeNull();
		handled.DeliveryCount.ShouldBeNull();
		handled.MessageId.ShouldBe("orders:0:41");
	}

	private static KafkaConsumeResult Record(long offset, string? messageId, string? ceId)
	{
		var headers = new Headers();
		if (messageId is not null)
		{
			headers.Add("message-id", System.Text.Encoding.UTF8.GetBytes(messageId));
		}

		if (ceId is not null)
		{
			headers.Add("ce_id", System.Text.Encoding.UTF8.GetBytes(ceId));
		}

		return new KafkaConsumeResult
		{
			Topic = Topic,
			Partition = new Partition(0),
			Offset = new Offset(offset),
			Message = new Message<string, byte[]> { Key = "k", Value = [1], Headers = headers },
		};
	}
}
