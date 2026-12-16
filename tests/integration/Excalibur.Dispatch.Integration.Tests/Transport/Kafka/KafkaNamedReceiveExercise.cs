// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;
using Confluent.Kafka.Admin;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Public named receive composition against two actual brokers; shared by managed and native gates.</summary>
internal static class KafkaNamedReceiveExercise
{
    internal const int IsolationChecks = 59;
    internal const int AliasChecks = 8;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    internal static async Task<int> RunIsolationAsync(string brokerA, string brokerB, CancellationToken cancellationToken)
    {
        var checks = new Checks();
        checks.Check(!string.Equals(brokerA, brokerB, StringComparison.Ordinal), "Two distinct broker endpoints are required.");
        var id = Guid.NewGuid().ToString("N");
        var topic = "named-receive-" + id;
        var dlq = topic + ".dead-letter";
        var groupA = "receive-a-" + id;
        var groupB = "receive-b-" + id;
        var partition = new TopicPartition(topic, new Partition(0));
        await CreateTopicsAsync(brokerA, [topic, dlq], cancellationToken).ConfigureAwait(false);
        await CreateTopicsAsync(brokerB, [topic, dlq], cancellationToken).ConfigureAwait(false);
        using var producerA = Producer(brokerA);
        using var producerB = Producer(brokerB);
        var firstA = await ProduceAsync(producerA, partition, Encoding.UTF8.GetBytes("a-first"), cancellationToken).ConfigureAwait(false);
        var secondA = await ProduceAsync(producerA, partition, Encoding.UTF8.GetBytes("a-second"), cancellationToken).ConfigureAwait(false);
        var firstB = await ProduceAsync(producerB, partition, Encoding.UTF8.GetBytes("b-first"), cancellationToken).ConfigureAwait(false);
        var secondB = await ProduceAsync(producerB, partition, Encoding.UTF8.GetBytes("b-second"), cancellationToken).ConfigureAwait(false);
        checks.Check(firstA.Offset == 0 && firstB.Offset == 0 && secondA.Offset == 1 && secondB.Offset == 1
            && !firstA.Body.AsSpan().SequenceEqual(firstB.Body),
            "The two isolated logs must contain distinct bodies at identical coordinates.");

        // These four observers never subscribe, assign, consume, store or commit offsets.
        using var offsetsA = CheckpointObserver(brokerA, groupA);
        using var offsetsB = CheckpointObserver(brokerB, groupB);
        using var foreignA = CheckpointObserver(brokerB, groupA);
        using var foreignB = CheckpointObserver(brokerA, groupB);
        using var deadLettersA = RawObserver(brokerA, "raw-a-" + id, dlq);
        using var deadLettersB = RawObserver(brokerB, "raw-b-" + id, dlq);
        var services = new ServiceCollection();
        services.AddLogging();
        Register(services, "a", brokerA, topic, groupA, deadLetters: true);
        Register(services, "b", brokerB, topic, groupB, deadLetters: true);
        await using var provider = services.BuildServiceProvider();
        var receiverA = provider.GetRequiredKeyedService<ITransportReceiver>("a");
        var subscriberA = provider.GetRequiredKeyedService<ITransportSubscriber>("a");
        var heldA = await ReceiveOneAsync(receiverA, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, heldA, firstA, topic); // The first endpoint is a real positive control before probing B.

        var receiverB = provider.GetRequiredKeyedService<ITransportReceiver>("b");
        var subscriberB = provider.GetRequiredKeyedService<ITransportSubscriber>("b");
        var rawA = receiverA.GetService(typeof(IConsumer<string, byte[]>));
        var rawB = receiverB.GetService(typeof(IConsumer<string, byte[]>));
        checks.Check(rawA is IConsumer<string, byte[]> && rawB is IConsumer<string, byte[]> && !ReferenceEquals(rawA, rawB),
            "Distinct endpoint names must expose distinct native handles.");
        checks.Check(ReferenceEquals(rawA, subscriberA.GetService(typeof(IConsumer<string, byte[]>))), "A adapters must share A's handle.");
        checks.Check(ReferenceEquals(rawB, subscriberB.GetService(typeof(IConsumer<string, byte[]>))), "B adapters must share B's handle.");
        checks.Check(receiverA.Source == groupA && subscriberA.Source == groupA && receiverB.Source == groupB && subscriberB.Source == groupB,
            "Adapter sources must retain their respective configured groups.");
        var heldB = await ReceiveOneAsync(receiverB, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, heldB, firstB, topic);
        await receiverB.AcknowledgeAsync(heldB, cancellationToken).ConfigureAwait(false);
        CheckCommit(checks, offsetsB, partition, 1, "B must commit its first record independently.");
        CheckCommit(checks, offsetsA, partition, Offset.Unset.Value, "B's ACK cannot settle A's equal-coordinate held record.");

        var laterA = await SubscribeOneAsync(subscriberA, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, laterA, secondA, topic);
        // Awaiting the subscription, whose handler returned ACK, is a positive completion witness.
        CheckCommit(checks, offsetsA, partition, Offset.Unset.Value, "A's later subscriber ACK cannot cross its earlier receiver delivery.");
        await receiverA.AcknowledgeAsync(heldA, cancellationToken).ConfigureAwait(false);
        CheckCommit(checks, offsetsA, partition, 2, "Closing A's hole must commit both settled records.");
        CheckCommit(checks, offsetsB, partition, 1, "A's prefix advancement cannot change B's prefix.");
        var laterB = await ReceiveOneAsync(receiverB, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, laterB, secondB, topic);
        await receiverB.AcknowledgeAsync(laterB, cancellationToken).ConfigureAwait(false);
        CheckCommit(checks, offsetsB, partition, 2, "B's second delivery must remain independently actionable.");

        await receiverA.DisposeAsync().ConfigureAwait(false);
        var thirdB = await ProduceAsync(producerB, partition, Encoding.UTF8.GetBytes("b-after-a-stop"), cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, await SubscribeOneAsync(subscriberB, cancellationToken).ConfigureAwait(false), thirdB, topic);
        CheckCommit(checks, offsetsB, partition, 3, "B's subscriber must remain live after A's receiver stops.");
        CheckCommit(checks, offsetsA, partition, 2, "Stopping A and running B cannot advance A.");
        var thirdA = await ProduceAsync(producerA, partition, Encoding.UTF8.GetBytes("a-surviving-sibling"), cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, await SubscribeOneAsync(subscriberA, cancellationToken).ConfigureAwait(false), thirdA, topic);
        CheckCommit(checks, offsetsA, partition, 3, "A's subscriber must survive its own receiver's disposal.");

        var poisonBody = Enumerable.Repeat((byte)0xA3, 128).ToArray();
        _ = await ProduceAsync(producerA, partition, poisonBody, cancellationToken).ConfigureAwait(false);
        var afterPoison = await ProduceAsync(producerA, partition, Encoding.UTF8.GetBytes("a-after-poison"), cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, await SubscribeOneAsync(subscriberA, cancellationToken).ConfigureAwait(false), afterPoison, topic);
        CheckDeadLetter(checks, ReadRaw(deadLettersA, cancellationToken), poisonBody, topic);
        CheckCommit(checks, offsetsA, partition, 5, "A's poison copy and following ACK must advance A's own prefix.");
        CheckCommit(checks, offsetsB, partition, 3, "A poison routing cannot advance B.");
        await subscriberA.DisposeAsync().ConfigureAwait(false);

        var rejectedB = await ProduceAsync(producerB, partition, Encoding.UTF8.GetBytes("b-rejected"), cancellationToken).ConfigureAwait(false);
        var rejection = await ReceiveOneAsync(receiverB, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, rejection, rejectedB, topic);
        await receiverB.RejectAsync(rejection, "named-receive-reject", requeue: false, cancellationToken).ConfigureAwait(false);
        CheckDeadLetter(checks, ReadRaw(deadLettersB, cancellationToken), rejectedB.Body, topic);
        CheckCommit(checks, offsetsB, partition, 4, "B's receive/reject path must work after both A adapters stop.");
        CheckCommit(checks, offsetsA, partition, 5, "B rejection cannot change A's final prefix.");
        CheckRawCount(checks, deadLettersA, dlq, 1);
        CheckRawCount(checks, deadLettersB, dlq, 1);
        CheckCommit(checks, foreignA, partition, Offset.Unset.Value, "A's group must not be used on B's broker.");
        CheckCommit(checks, foreignB, partition, Offset.Unset.Value, "B's group must not be used on A's broker.");
        return checks.Count;
    }

    internal static async Task<int> RunDefaultAliasAsync(string brokerA, string brokerB, CancellationToken cancellationToken)
    {
        var checks = new Checks();
        var id = Guid.NewGuid().ToString("N");
        var topic = "named-raw-alias-" + id;
        var group = "raw-alias-owner-" + id;
        var partition = new TopicPartition(topic, new Partition(0));
        await CreateTopicsAsync(brokerA, [topic], cancellationToken).ConfigureAwait(false);
        using var producer = Producer(brokerA);
        var expected = await ProduceAsync(producer, partition, Encoding.UTF8.GetBytes("owner-after-alias-refusal"), cancellationToken).ConfigureAwait(false);
        using var observer = CheckpointObserver(brokerA, group);
        var services = new ServiceCollection();
        services.AddLogging();
        Register(services, "owner", brokerA, topic, group, deadLetters: false);
        Register(services, "alias", brokerB, topic, "unused-" + id, deadLetters: false);
        services.AddKeyedSingleton<IConsumer<string, byte[]>>("alias", (sp, _) => sp.GetRequiredService<IConsumer<string, byte[]>>());
        await using var provider = services.BuildServiceProvider();

        // No receiver/session is resolved before the alias attempt: public raw-client creation itself must reserve ownership.
        var raw = provider.GetRequiredService<IConsumer<string, byte[]>>();
        checks.Check(raw.Subscription.Count == 0 && raw.Assignment.Count == 0, "The raw owner must begin without a receive subscription or assignment.");
        var refused = false;
        try
        {
            _ = provider.GetRequiredKeyedService<ITransportReceiver>("alias");
        }
        catch (InvalidOperationException)
        {
            refused = true;
        }
        checks.Check(refused, "A raw default client created before its adapters cannot be rebound to a second name.");
        checks.Check(raw.Subscription.Count == 0 && raw.Assignment.Count == 0, "The refused alias cannot subscribe or consume the winning raw owner.");
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("owner");
        checks.Check(ReferenceEquals(raw, receiver.GetService(typeof(IConsumer<string, byte[]>))), "The rightful endpoint must retain the already-created raw client.");
        var message = await ReceiveOneAsync(receiver, cancellationToken).ConfigureAwait(false);
        // Combine body and coordinates here so this arm has eight named checks independent of the four-check helper.
        checks.Check(message.Body.Span.SequenceEqual(expected.Body) && message.MessageId == $"{topic}:0:{expected.Offset}",
            "The rightful owner must remain usable after alias refusal.");
        checks.Check(message.Source == topic && (long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey] == expected.Offset,
            "The surviving owner must receive its own source coordinates.");
        await receiver.AcknowledgeAsync(message, cancellationToken).ConfigureAwait(false);
        CheckCommit(checks, observer, partition, expected.Offset + 1, "The surviving owner must commit after alias refusal.");
        var refusedAgain = false;
        try
        {
            _ = provider.GetRequiredKeyedService<ITransportSubscriber>("alias");
        }
        catch (InvalidOperationException)
        {
            refusedAgain = true;
        }
        checks.Check(refusedAgain, "The same alias cannot acquire the client through the other adapter kind.");
        return checks.Count;
    }

    private static void Register(IServiceCollection services, string name, string broker, string topic, string group, bool deadLetters)
    {
        services.AddKafkaTransport(name, kafka => kafka.BootstrapServers(broker).RequireTls(false)
            .ConfigureConsumer(consumer => consumer.GroupId(group).AutoOffsetReset(KafkaOffsetReset.Earliest).EnableAutoCommit(false)));
        services.Configure<KafkaOptions>(name, options =>
        {
            options.Topic = topic;
            options.Consumer.MaxPayloadBytes = 64;
        });
        if (deadLetters)
        {
            services.AddKafkaDeadLetterQueue(name, options => options.ConsumerGroupId = "dlq-" + group);
        }
    }

    private static async Task CreateTopicsAsync(string broker, string[] topics, CancellationToken cancellationToken)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = broker }).Build();
        await admin.CreateTopicsAsync(topics.Select(topic => new global::Confluent.Kafka.Admin.TopicSpecification
        {
            Name = topic,
            NumPartitions = 1,
            ReplicationFactor = 1,
        }), new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline })
            .WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
    }

    private static IProducer<string, byte[]> Producer(string broker) =>
        new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = broker, Acks = Acks.All }).Build();

    private static async Task<ExpectedRecord> ProduceAsync(IProducer<string, byte[]> producer, TopicPartition partition, byte[] body, CancellationToken cancellationToken)
    {
        var delivery = await producer.ProduceAsync(partition, new Message<string, byte[]> { Key = "same-partition", Value = body }, cancellationToken)
            .WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
        if (delivery.Status != PersistenceStatus.Persisted)
        {
            throw new InvalidOperationException("The fixture publication was not persisted.");
        }
        return new ExpectedRecord(delivery.Offset.Value, body);
    }

    private static async Task<TransportReceivedMessage> ReceiveOneAsync(ITransportReceiver receiver, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Deadline);
        while (true)
        {
            budget.Token.ThrowIfCancellationRequested();
            var batch = await receiver.ReceiveAsync(1, budget.Token).ConfigureAwait(false);
            if (batch.Count == 1)
            {
                return batch[0];
            }
            if (batch.Count != 0)
            {
                throw new InvalidOperationException("The one-record receive returned an invalid batch size.");
            }
        }
    }

    private static async Task<TransportReceivedMessage> SubscribeOneAsync(ITransportSubscriber subscriber, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(Deadline);
        TransportReceivedMessage? observed = null;
        await subscriber.SubscribeAsync((message, _) =>
        {
            if (observed is not null)
            {
                throw new InvalidOperationException("A one-record subscription invoked its handler twice.");
            }
            observed = message;
            stop.Cancel();
            return Task.FromResult(MessageAction.Acknowledge);
        }, stop.Token).WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
        return observed ?? throw new InvalidOperationException("The subscriber did not deliver its expected record.");
    }

    private static IConsumer<string, byte[]> CheckpointObserver(string broker, string group) =>
        new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = broker,
            GroupId = group,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
        }).Build();

    private static IConsumer<string, byte[]> RawObserver(string broker, string group, string topic)
    {
        var observer = CheckpointObserver(broker, group);
        try
        {
            observer.Assign(new TopicPartitionOffset(topic, new Partition(0), Offset.Beginning));
            return observer;
        }
        catch
        {
            observer.Dispose();
            throw;
        }
    }

    private static KafkaRecord ReadRaw(IConsumer<string, byte[]> observer, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Deadline);
        while (true)
        {
            budget.Token.ThrowIfCancellationRequested();
            var record = observer.Consume(TimeSpan.FromMilliseconds(100));
            if (record is not null && !record.IsPartitionEOF)
            {
                return record;
            }
        }
    }

    private static void CheckRecord(Checks checks, TransportReceivedMessage message, ExpectedRecord expected, string topic)
    {
        checks.Check(message.Body.Span.SequenceEqual(expected.Body), "The endpoint received another broker's body or an unexpected record.");
        checks.Check(message.MessageId == $"{topic}:0:{expected.Offset}", "The received identity must name the exact broker record.");
        checks.Check(message.Source == topic && (string)message.ProviderData["kafka.topic"] == topic, "The received source topic differs.");
        checks.Check((int)message.ProviderData["kafka.partition"] == 0
            && (long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey] == expected.Offset, "The received partition/offset differ.");
    }

    private static void CheckCommit(Checks checks, IConsumer<string, byte[]> observer, TopicPartition partition, long expected, string reason) =>
        checks.Check(observer.Committed([partition], Deadline).Single().Offset.Value == expected, reason);

    private static void CheckDeadLetter(Checks checks, KafkaRecord record, byte[] expectedBody, string source)
    {
        checks.Check(record.Message.Value.AsSpan().SequenceEqual(expectedBody), "The resolved named DLQ must preserve its own endpoint's body.");
        checks.Check(record.Topic == source + ".dead-letter"
            && record.Message.Headers.TryGetLastBytes("dlq_original_topic", out var topicBytes)
            && Encoding.UTF8.GetString(topicBytes) == source, "The DLQ source topic must be the actual receive topic.");
    }

    private static void CheckRawCount(Checks checks, IConsumer<string, byte[]> observer, string topic, long expected)
    {
        var partition = new TopicPartition(topic, new Partition(0));
        // Fresh single-partition DLQs have no transactions, control records, or other writers.
        checks.Check(observer.QueryWatermarkOffsets(partition, Deadline).High.Value == expected && observer.Position(partition).Value == expected,
            "Each DLQ must contain exactly its one expected copy, with no cross-endpoint copy.");
    }

    private sealed record ExpectedRecord(long Offset, byte[] Body);

    private sealed class Checks
    {
        internal int Count { get; private set; }

        internal void Check(bool condition, string reason)
        {
            if (!condition)
            {
                throw new InvalidOperationException(reason);
            }
            Count++;
        }
    }
}
