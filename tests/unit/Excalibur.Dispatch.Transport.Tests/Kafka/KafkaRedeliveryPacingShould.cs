// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask/Task

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// A record handed back for redelivery -- the handler threw, asked for a requeue, or rejected it with nowhere
/// to dead-letter it -- is sought back only after the redelivery backoff, never at once.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaRedeliveryPacingShould
{
	private const string Topic = "orders";
	private static readonly TopicPartition Partition0 = new(Topic, new Partition(0));

	[Theory]
	[InlineData("throw")]
	[InlineData("requeue")]
	[InlineData("reject-kept")]
	public async Task Seek_back_only_after_the_backoff(string outcome)
	{
		var clock = new FakeTimeProvider();
		var seeks = 0;
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var delivered = false;
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() =>
			{
				if (delivered)
				{
					return null;
				}

				delivered = true;
				return Record(10);
			});
		A.CallTo(() => consumer.Seek(A<TopicPartitionOffset>._)).Invokes(() => Interlocked.Increment(ref seeks));
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([Partition0]);
		var subscriber = new KafkaTransportSubscriber(
			consumer, Topic, NullLogger<KafkaTransportSubscriber>.Instance, 1024, false, progress, poison: null, timeProvider: clock);
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		var run = subscriber.SubscribeAsync(
			(_, _) =>
			{
				handled.TrySetResult();
				return outcome switch
				{
					"throw" => throw new TimeoutException("dependency down"),
					"requeue" => Task.FromResult(MessageAction.Requeue),
					_ => Task.FromResult(MessageAction.Reject),
				};
			},
			cts.Token);

		await handled.Task.WaitAsync(TimeSpan.FromSeconds(10));
		await Task.Delay(200);
		Volatile.Read(ref seeks).ShouldBe(0, "the record must not be sought back before the backoff elapses");

		clock.Advance(TimeSpan.FromSeconds(1));
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (Volatile.Read(ref seeks) == 0)
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, "LIVENESS: after the backoff the record is sought back");
			await Task.Delay(10);
		}

		await cts.CancelAsync();
		await run;
	}

	private static KafkaConsumeResult Record(long offset) =>
		new()
		{
			Topic = Topic,
			Partition = new Partition(0),
			Offset = new Offset(offset),
			Message = new Message<string, byte[]> { Key = "k", Value = [1] },
		};
}
