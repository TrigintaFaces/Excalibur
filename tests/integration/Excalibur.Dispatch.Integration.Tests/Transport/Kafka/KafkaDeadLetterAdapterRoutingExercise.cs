// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;
using Confluent.Kafka.Admin;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// Managed provider evidence for direct adapters supplied with public-DI keyed managers.
/// This does not exercise the separate public named source-session registration contract.
/// </summary>
internal static class KafkaDeadLetterAdapterRoutingExercise
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

	internal static async Task<int> RunAsync(string firstBroker, string secondBroker, CancellationToken cancellationToken)
	{
		firstBroker.ShouldNotBe(secondBroker);
		var id = Guid.NewGuid().ToString("N");
		var topic = "adapter-source-" + id;
		var dlq = topic + ".dead-letter";
		await CreateTopicsAsync(firstBroker, topic, dlq, cancellationToken);
		await CreateTopicsAsync(secondBroker, topic, dlq, cancellationToken);
		var services = new ServiceCollection();
		services.AddLogging();
		Register(services, "orders", firstBroker, topic, "dlq-a-" + id);
		Register(services, "audit", secondBroker, topic, "dlq-b-" + id);
		await using var provider = services.BuildServiceProvider();
		var a = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders");
		var b = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("audit");
		a.ShouldNotBeSameAs(b);
		// Exercise the last registered endpoint first as an independent positive setup control.
		await RouteEndpointAsync(secondBroker, topic, dlq, "source-b-" + id, "B", b, cancellationToken);
		AssertHighWater(firstBroker, dlq, 0);
		await RouteEndpointAsync(firstBroker, topic, dlq, "source-a-" + id, "A", a, cancellationToken);
		// Fresh, single-partition, nontransactional topics have precisely the two enumerated copies each.
		AssertHighWater(firstBroker, dlq, 2);
		AssertHighWater(secondBroker, dlq, 2);
		return 4;
	}

	private static async Task RouteEndpointAsync(string broker, string topic, string dlq, string group,
		string endpoint, IDeadLetterQueueManager manager, CancellationToken cancellationToken)
	{
		using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
		{
			BootstrapServers = broker, Acks = Acks.All,
		}).Build();
		var poisonBody = Encoding.UTF8.GetBytes("oversized-" + endpoint);
		var normalBody = Encoding.UTF8.GetBytes(endpoint);
		var poisonOffset = await PublishAsync(producer, topic, "poison-" + endpoint, poisonBody, endpoint, cancellationToken);
		var normalOffset = await PublishAsync(producer, topic, "normal-" + endpoint, normalBody, endpoint, cancellationToken);
		normalOffset.ShouldBe(poisonOffset + 1);
		using var source = Consumer(broker, group);
		using var observedCopies = Consumer(broker, "copy-observer-" + Guid.NewGuid().ToString("N"));
		using var committed = Consumer(broker, group); // Query-only; never joins or receives a group assignment.
		var partition = new TopicPartition(topic, new Partition(0));
		source.Assign(new TopicPartitionOffset(partition, Offset.Beginning));
		observedCopies.Assign(new TopicPartitionOffset(dlq, new Partition(0), Offset.Beginning));
		committed.Committed([partition], Deadline).ShouldHaveSingleItem().Offset.ShouldBe(Offset.Unset);
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([partition]);
		var router = new KafkaPoisonRecordRouter(manager, null, group, NullLogger.Instance);
		// Direct receiver borrows this actual native consumer. Only this method owns/disposes the raw handle.
		await using var receiver = new KafkaTransportReceiver(source, group, NullLogger<KafkaTransportReceiver>.Instance,
			maxPayloadBytes: 4, progress: progress, poison: router);
		var received = await ReceiveOneAsync(receiver, cancellationToken);
		received.Body.ToArray().ShouldBe(normalBody, "the oversize record must never be returned as a valid delivery");
		received.MessageId.ShouldBe($"{topic}:0:{normalOffset}");
		var poisonCopy = ReadRecord(observedCopies, cancellationToken);
		AssertCopy(poisonCopy, topic, $"{topic}:0:{poisonOffset}", poisonBody, endpoint);
		Encoding.UTF8.GetString(poisonCopy.Message.Headers.GetLastBytes("dlq_exception_type"))
			.ShouldContain("PayloadTooLargeException");
		// Observe the durable copy before inspecting the real source group's committed position.
		committed.Committed([partition], Deadline).ShouldHaveSingleItem().Offset.Value.ShouldBe(poisonOffset + 1);
		await receiver.RejectAsync(received, "rejected-" + endpoint, requeue: false, cancellationToken)
			.WaitAsync(Deadline, cancellationToken);
		var rejectedCopy = ReadRecord(observedCopies, cancellationToken);
		AssertCopy(rejectedCopy, topic, $"{topic}:0:{normalOffset}", normalBody, endpoint);
		Encoding.UTF8.GetString(rejectedCopy.Message.Headers.GetLastBytes("dlq_reason")).ShouldBe("rejected-" + endpoint);
		committed.Committed([partition], Deadline).ShouldHaveSingleItem().Offset.Value.ShouldBe(normalOffset + 1);
		observedCopies.Position(new TopicPartition(dlq, new Partition(0))).Value.ShouldBe(2);
	}

	private static void Register(IServiceCollection services, string name, string broker, string topic, string group)
	{
		services.AddKafkaTransport(name, kafka => kafka.BootstrapServers(broker).RequireTls(false)
			.ConfigureConsumer(options => options.GroupId("business-" + group).EnableAutoCommit(false)));
		services.Configure<KafkaOptions>(name, options => options.Topic = topic);
		services.AddKafkaDeadLetterQueue(name, options => options.ConsumerGroupId = group);
	}

	private static async Task CreateTopicsAsync(string broker, string topic, string dlq, CancellationToken cancellationToken)
	{
		using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = broker }).Build();
		await admin.CreateTopicsAsync(new[] { topic, dlq }.Select(name => new global::Confluent.Kafka.Admin.TopicSpecification
		{
			Name = name, NumPartitions = 1, ReplicationFactor = 1,
		}), new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline }).WaitAsync(Deadline, cancellationToken);
	}

	private static async Task<long> PublishAsync(IProducer<string, byte[]> producer, string topic, string key,
		byte[] body, string endpoint, CancellationToken cancellationToken)
	{
		var result = await producer.ProduceAsync(topic, new Message<string, byte[]>
		{
			Key = key, Value = body, Headers = new Headers { { "case-endpoint", Encoding.UTF8.GetBytes(endpoint) } },
		}, cancellationToken).WaitAsync(Deadline, cancellationToken);
		result.Status.ShouldBe(PersistenceStatus.Persisted);
		return result.Offset.Value;
	}

	private static IConsumer<string, byte[]> Consumer(string broker, string group) =>
		new ConsumerBuilder<string, byte[]>(new ConsumerConfig
		{
			BootstrapServers = broker, GroupId = group, EnableAutoCommit = false,
			EnableAutoOffsetStore = false, IsolationLevel = IsolationLevel.ReadCommitted,
		}).Build();

	private static async Task<TransportReceivedMessage> ReceiveOneAsync(KafkaTransportReceiver receiver, CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(Deadline);
		while (true)
		{
			deadline.Token.ThrowIfCancellationRequested();
			var messages = await receiver.ReceiveAsync(1, deadline.Token).WaitAsync(Deadline, deadline.Token);
			if (messages.Count > 0) return messages.ShouldHaveSingleItem();
		}
	}

	private static KafkaRecord ReadRecord(IConsumer<string, byte[]> observer, CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(Deadline);
		while (true)
		{
			deadline.Token.ThrowIfCancellationRequested();
			var record = observer.Consume(TimeSpan.FromMilliseconds(100));
			if (record is not null && !record.IsPartitionEOF) return record;
		}
	}

	private static void AssertCopy(KafkaRecord record, string source, string key, byte[] body, string endpoint)
	{
		record.Topic.ShouldBe(source + ".dead-letter");
		record.Message.Key.ShouldBe(key);
		record.Message.Value.ShouldBe(body);
		Encoding.UTF8.GetString(record.Message.Headers.GetLastBytes("case-endpoint")).ShouldBe(endpoint);
		Encoding.UTF8.GetString(record.Message.Headers.GetLastBytes("dlq_original_topic")).ShouldBe(source);
	}

	private static void AssertHighWater(string broker, string topic, long expected)
	{
		using var observer = Consumer(broker, "watermark-" + Guid.NewGuid().ToString("N"));
		observer.QueryWatermarkOffsets(new TopicPartition(topic, new Partition(0)), Deadline).High.Value.ShouldBe(expected);
	}
}
