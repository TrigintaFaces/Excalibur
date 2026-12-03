// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Builders;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// A Kafka Reject is the dead-letter outcome. With a dead-letter destination the record is copied there
/// BEFORE its offset is settled; without one it is kept owed, never committed past and lost.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaRejectNeverDiscardsShould
{
	private const string Topic = "orders";
	private static readonly TopicPartition Partition0 = new(Topic, new Partition(0));

	/// <summary>SAFETY. Receiver, no dead-letter destination: the reject is refused and the offset stays owed.</summary>
	[Fact]
	public async Task Receiver_refuse_a_reject_it_cannot_dead_letter_and_keep_the_offset_owed()
	{
		var (receiver, progress, _) = Receiver(deadLetter: null);
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		_ = await Should.ThrowAsync<TransportSettlementException>(() => receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None));

		if (progress.TryGetPosition(Partition0, out var position))
		{
			position.GetValueOrDefault().ShouldBeLessThanOrEqualTo(10, "a rejected record with no copy anywhere must not be committed past");
		}

		// LIVENESS: the refused message is still settleable by its owner.
		await receiver.AcknowledgeAsync(message, CancellationToken.None);
		progress.TryGetPosition(Partition0, out var after).ShouldBeTrue();
		after.ShouldBe(11);
	}

	/// <summary>SAFETY and LIVENESS. Receiver, with a destination: copied first, then settled.</summary>
	[Fact]
	public async Task Receiver_dead_letter_a_rejected_record_before_settling_it()
	{
		var deadLetter = A.Fake<IDeadLetterQueueManager>();
		KafkaPartitionProgress? observed = null;
		var positionsSeen = new List<long?>();
		A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, A<string>._, A<Exception?>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				positionsSeen.Add(observed!.TryGetPosition(Partition0, out var p) ? p : null);
				return Task.FromResult("dlq-1");
			});
		var (receiver, progress, _) = Receiver(deadLetter);
		observed = progress;
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None);

		A.CallTo(() => deadLetter.MoveToDeadLetterAsync(
				A<TransportMessage>.That.Matches(m => m.Id == "orders:0:10"), A<string>._, A<Exception?>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		positionsSeen.ShouldHaveSingleItem().GetValueOrDefault(10).ShouldBeLessThanOrEqualTo(10);
		progress.TryGetPosition(Partition0, out var position).ShouldBeTrue();
		position.ShouldBe(11);
	}

	/// <summary>SAFETY. Subscriber, no destination: a handler's Reject is not committed past; the record is redelivered.</summary>
	[Fact]
	public async Task Subscriber_keep_a_rejected_record_when_it_cannot_dead_letter_it()
	{
		var deliveries = 0;
		var commits = new List<long>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var subscriber = Subscriber(null, commits, cts);

		await subscriber.SubscribeAsync(
			(_, _) =>
			{
				if (++deliveries == 2)
				{
					cts.Cancel();
				}

				return Task.FromResult(MessageAction.Reject);
			},
			cts.Token);

		deliveries.ShouldBe(2, "a reject with nowhere to go redelivers the record");
		commits.ShouldAllBe(c => c <= 10, "nothing may be committed past a record that has no copy anywhere");
	}

	/// <summary>LIVENESS. Subscriber, with a destination: copied, then committed past.</summary>
	[Fact]
	public async Task Subscriber_dead_letter_a_rejected_record_then_commit_past_it()
	{
		var deadLetter = A.Fake<IDeadLetterQueueManager>();
		A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, A<string>._, A<Exception?>._, A<CancellationToken>._))
			.Returns(Task.FromResult("dlq-1"));
		var commits = new List<long>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var subscriber = Subscriber(deadLetter, commits, cts);

		await subscriber.SubscribeAsync((_, _) => Task.FromResult(MessageAction.Reject), cts.Token);

		A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, A<string>._, A<Exception?>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		commits.ShouldContain(11L);
	}

	/// <summary>
	/// LIVENESS. A dead-letter decorator composed over the subscriber already took the copy, so the Kafka
	/// subscriber settles the record rather than keeping it, even with no destination of its own.
	/// </summary>
	[Fact]
	public async Task Subscriber_settle_a_record_the_dead_letter_decorator_already_copied()
	{
		var commits = new List<long>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var copies = 0;
		var deliveries = 0;
		var subscriber = new TransportSubscriberBuilder(Subscriber(null, commits, cts))
			.UseDeadLetterQueue("kafka", (_, _, _) => { copies++; return Task.CompletedTask; })
			.Build();

		await subscriber.SubscribeAsync(
			(_, _) =>
			{
				if (++deliveries == 2)
				{
					cts.Cancel();
				}

				return Task.FromResult(MessageAction.Reject);
			},
			cts.Token);

		deliveries.ShouldBe(1, "the decorator's copy is the dead-letter outcome; the record must not come back");
		copies.ShouldBe(1);
		commits.ShouldContain(11L);
	}

	/// <summary>LIVENESS. The same for the receiver: a decorator's copy lets the reject settle.</summary>
	[Fact]
	public async Task Receiver_settle_a_record_the_dead_letter_decorator_already_copied()
	{
		var (inner, progress, _) = Receiver(deadLetter: null);
		var copies = 0;
		var receiver = new TransportReceiverBuilder(inner)
			.UseDeadLetterQueue("kafka", (_, _, _) => { copies++; return Task.CompletedTask; })
			.Build();
		var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

		await receiver.RejectAsync(message, "poison", requeue: false, CancellationToken.None);

		copies.ShouldBe(1);
		progress.TryGetPosition(Partition0, out var position).ShouldBeTrue();
		position.ShouldBe(11);
	}

	private static (KafkaTransportReceiver Receiver, KafkaPartitionProgress Progress, IConsumer<string, byte[]> Consumer) Receiver(IDeadLetterQueueManager? deadLetter)
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var queue = new Queue<KafkaConsumeResult?>([Record(10)]);
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => queue.Count > 0 ? queue.Dequeue() : null);
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([Partition0]);
		var receiver = new KafkaTransportReceiver(
			consumer, Topic, NullLogger<KafkaTransportReceiver>.Instance, 1024, false, progress,
			new KafkaPoisonRecordRouter(deadLetter, meter: null, Topic, NullLogger.Instance));
		return (receiver, progress, consumer);
	}

	private static KafkaTransportSubscriber Subscriber(IDeadLetterQueueManager? deadLetter, List<long> commits, CancellationTokenSource cts)
	{
		var log = new List<KafkaConsumeResult> { Record(10) };
		var cursor = 0;
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() =>
			{
				if (cursor < log.Count)
				{
					return log[cursor++];
				}

				if (deadLetter is not null)
				{
					cts.Cancel();
				}

				return null;
			});
		A.CallTo(() => consumer.Seek(A<TopicPartitionOffset>._))
			.Invokes((TopicPartitionOffset target) => cursor = log.FindIndex(r => r.Offset.Value >= target.Offset.Value));
		A.CallTo(() => consumer.Commit(A<IEnumerable<TopicPartitionOffset>>._))
			.Invokes((IEnumerable<TopicPartitionOffset> offsets) => commits.AddRange(offsets.Select(o => o.Offset.Value)));
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([Partition0]);
		return new KafkaTransportSubscriber(
			consumer, Topic, NullLogger<KafkaTransportSubscriber>.Instance, 1024, false, progress,
			new KafkaPoisonRecordRouter(deadLetter, meter: null, Topic, NullLogger.Instance));
	}

	private static KafkaConsumeResult Record(long offset) =>
		new()
		{
			Topic = Topic,
			Partition = new Partition(0),
			Offset = new Offset(offset),
			Message = new Message<string, byte[]> { Key = $"m{offset}", Value = [1] },
		};
}
