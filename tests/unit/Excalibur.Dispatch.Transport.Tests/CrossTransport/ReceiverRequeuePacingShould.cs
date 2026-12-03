// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using RabbitMQ.Client;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.CrossTransport;

/// <summary>
/// A requeue through a RabbitMQ or Kafka receiver waits the redelivery backoff before handing the message
/// back, because neither broker can delay a redelivery: an immediate nack or seek replays a failing message
/// at full speed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class ReceiverRequeuePacingShould
{
	private const string Queue = "pace-q";
	private const string Topic = "pace";

	[Fact]
	public async Task RabbitMQ_nack_with_requeue_only_after_the_backoff()
	{
		var clock = new FakeTimeProvider();
		var channel = A.Fake<IChannel>();
		var delivery = new BasicGetResult(5, false, "", Queue, 0, new global::RabbitMQ.Client.BasicProperties(), new byte[] { 1 });
		A.CallTo(() => channel.BasicGetAsync(Queue, false, A<CancellationToken>._)).ReturnsNextFromSequence(delivery, null);
		await using var receiver = new RabbitMqTransportReceiver(channel, Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance, timeProvider: clock);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		var requeue = receiver.RejectAsync(message, "transient", requeue: true, CancellationToken.None);
		await Task.Delay(100);

		requeue.IsCompleted.ShouldBeFalse("the requeue waits for the backoff");
		A.CallTo(() => channel.BasicNackAsync(A<ulong>._, A<bool>._, A<bool>._, A<CancellationToken>._)).MustNotHaveHappened();

		clock.Advance(TimeSpan.FromSeconds(1));
		await requeue.WaitAsync(TimeSpan.FromSeconds(5));
		A.CallTo(() => channel.BasicNackAsync(5, false, true, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RabbitMQ_dead_letter_without_waiting()
	{
		var clock = new FakeTimeProvider();
		var channel = A.Fake<IChannel>();
		var delivery = new BasicGetResult(6, false, "", Queue, 0, new global::RabbitMQ.Client.BasicProperties(), new byte[] { 1 });
		A.CallTo(() => channel.BasicGetAsync(Queue, false, A<CancellationToken>._)).ReturnsNextFromSequence(delivery, null);
		await using var receiver = new RabbitMqTransportReceiver(channel, Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance, timeProvider: clock);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

		A.CallTo(() => channel.BasicNackAsync(6, false, false, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Kafka_seek_back_only_after_the_backoff()
	{
		var clock = new FakeTimeProvider();
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var queue = new Queue<KafkaConsumeResult?>([Record(10)]);
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._)).ReturnsLazily(() => queue.Count > 0 ? queue.Dequeue() : null);
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([new TopicPartition(Topic, new Partition(0))]);
		await using var receiver = new KafkaTransportReceiver(
			consumer, Topic, NullLogger<KafkaTransportReceiver>.Instance, 1024, false, progress, timeProvider: clock);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		var requeue = receiver.RejectAsync(message, "transient", requeue: true, CancellationToken.None);
		await Task.Delay(100);

		requeue.IsCompleted.ShouldBeFalse("the requeue waits for the backoff");
		A.CallTo(() => consumer.Seek(A<TopicPartitionOffset>._)).MustNotHaveHappened();

		clock.Advance(TimeSpan.FromSeconds(1));
		await requeue.WaitAsync(TimeSpan.FromSeconds(5));
		A.CallTo(() => consumer.Seek(A<TopicPartitionOffset>.That.Matches(t => t.Offset.Value == 10))).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Report_that_they_pace_their_own_redelivery()
	{
		await using var rabbit = new RabbitMqTransportReceiver(A.Fake<IChannel>(), Queue, Queue, NullLogger<RabbitMqTransportReceiver>.Instance);
		await using var kafka = new KafkaTransportReceiver(A.Fake<IConsumer<string, byte[]>>(), Topic, NullLogger<KafkaTransportReceiver>.Instance);

		TransportReceiverCapabilities.Of(rabbit).PacesRedelivery.ShouldBeTrue();
		TransportReceiverCapabilities.Of(kafka).PacesRedelivery.ShouldBeTrue();
	}

	private static KafkaConsumeResult Record(long offset) => new()
	{
		Topic = Topic,
		Partition = new Partition(0),
		Offset = new Offset(offset),
		Message = new Message<string, byte[]> { Key = "k", Value = [1] },
	};
}
