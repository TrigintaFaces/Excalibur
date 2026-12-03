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
/// A message received from a partition carries a token that is cancelled when this consumer loses the
/// partition, so work on it can stop while the new owner runs the same record.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class KafkaRevocationCancelsInFlightShould
{
	private const string Topic = "orders";
	private static readonly TopicPartition Partition0 = new(Topic, new Partition(0));
	private static readonly TopicPartition Partition1 = new(Topic, new Partition(1));

	[Theory]
	[InlineData(true)]  // revoked
	[InlineData(false)] // a new tenure begins without a revoke being seen
	public async Task Cancel_the_delivery_token_of_a_message_whose_partition_is_lost(bool revoke)
	{
		var (receiver, progress) = Receiver(Record(0, 10), Record(1, 20));
		var messages = await receiver.ReceiveAsync(10, CancellationToken.None);
		messages.Count.ShouldBe(2);
		var onLost = messages.Single(m => (int)m.ProviderData["kafka.partition"] == 0);
		var onKept = messages.Single(m => (int)m.ProviderData["kafka.partition"] == 1);

		TransportDeliveryLease.TryGetLostToken(onLost, out var lost).ShouldBeTrue();
		TransportDeliveryLease.TryGetLostToken(onKept, out var kept).ShouldBeTrue();
		lost.IsCancellationRequested.ShouldBeFalse("LIVENESS: an owned partition's token is live");

		if (revoke)
		{
			progress.OnPartitionsRevoked([Partition0]);
		}
		else
		{
			progress.OnPartitionsAssigned([Partition0]);
		}

		await WaitUntilAsync(() => lost.IsCancellationRequested);
		kept.IsCancellationRequested.ShouldBeFalse("a partition this consumer still owns is unaffected");
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
		while (!condition())
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, "the revoked partition's token was never cancelled");
			await Task.Delay(10);
		}
	}

	private static (KafkaTransportReceiver Receiver, KafkaPartitionProgress Progress) Receiver(params KafkaConsumeResult[] records)
	{
		var consumer = A.Fake<IConsumer<string, byte[]>>();
		var queue = new Queue<KafkaConsumeResult?>(records);
		A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => queue.Count > 0 ? queue.Dequeue() : null);
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([Partition0, Partition1]);
		return (new KafkaTransportReceiver(consumer, Topic, NullLogger<KafkaTransportReceiver>.Instance, 1024, false, progress), progress);
	}

	private static KafkaConsumeResult Record(int partition, long offset) =>
		new()
		{
			Topic = Topic,
			Partition = new Partition(partition),
			Offset = new Offset(offset),
			Message = new Message<string, byte[]> { Key = "k", Value = [1] },
		};
}
