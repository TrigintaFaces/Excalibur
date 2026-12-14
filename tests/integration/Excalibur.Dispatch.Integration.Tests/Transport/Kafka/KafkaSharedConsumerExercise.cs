// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;
using Confluent.Kafka.Admin;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// Actual-broker public-DI exercise shared by the integration test and the native executable.
/// </summary>
internal static class KafkaSharedConsumerExercise
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    internal static async Task<int> RunAsync(string bootstrapServers, CancellationToken cancellationToken)
    {
        var checks = new Checks();
        var suffix = Guid.NewGuid().ToString("N");
        var topic = $"shared-lifecycle-{suffix}";
        var group = $"shared-group-{suffix}";
        var name = $"shared-transport-{suffix}";
        var partition = new TopicPartition(topic, new Partition(0));
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        await admin.CreateTopicsAsync([new global::Confluent.Kafka.Admin.TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
            new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline })
            .WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
        using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = bootstrapServers }).Build();
        var first = await ProduceAsync(producer, partition, "first", cancellationToken).ConfigureAwait(false);
        var second = await ProduceAsync(producer, partition, "second", cancellationToken).ConfigureAwait(false);
        var interrupted = await ProduceAsync(producer, partition, "interrupted", cancellationToken).ConfigureAwait(false);
        checks.Check(second.Offset == first.Offset + 1 && interrupted.Offset == second.Offset + 1, "The fixture must have contiguous records in one partition.");

        // This observer queries the group's broker offsets without subscribing or joining its assignment.
        using var observer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = group,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
        }).Build();
        using var rebalance = new RebalanceProbe();
        await using var provider = BuildProvider(bootstrapServers, topic, group, name, rebalance);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(name);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(name);
        checks.Check(receiver.Source == group && subscriber.Source == group, "Adapter source remains the configured group.");
        var held = await ReceiveOneAsync(receiver, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, held, first, topic);
        var assignment = rebalance.Snapshot();
        checks.Check(assignment.Assigned > 0 && assignment.Revoked == 0 && assignment.Lost == 0, "A real initial assignment must precede the handoff.");

        TransportReceivedMessage? observedSecond = null;
        TransportReceivedMessage? observedInterrupted = null;
        var interruptedToken = CancellationToken.None;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = new TaskCompletionSource<TransportReceivedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var subscription = Task.Run(() => subscriber.SubscribeAsync(async (message, token) =>
        {
            var offset = (long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey];
            if (offset == second.Offset)
            {
                observedSecond = message;
                return MessageAction.Acknowledge;
            }
            if (offset == interrupted.Offset)
            {
                observedInterrupted = message;
                interruptedToken = token;
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                throw new InvalidOperationException("The interrupted handler must stop through cancellation.");
            }
            unexpected.TrySetResult(message);
            return MessageAction.Requeue;
        }, stop.Token), CancellationToken.None);
        try
        {
            var reached = await Task.WhenAny(entered.Task, unexpected.Task).WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            checks.Check(ReferenceEquals(reached, entered.Task), "The subscriber received an unexpected record instead of the later records.");
            checks.Check(observedSecond is not null && observedInterrupted is not null, "Both later subscriber records must actually reach their handlers.");
            CheckRecord(checks, observedSecond!, second, topic);
            CheckRecord(checks, observedInterrupted!, interrupted, topic);
            // Entering the next handler is a positive witness that the preceding ACK path has finished.
            var before = Committed(observer, partition);
            checks.Check(before == Offset.Unset || before.Value <= first.Offset, "The later subscriber ACK must not commit past the earlier receiver delivery.");
            await receiver.AcknowledgeAsync(held, cancellationToken).ConfigureAwait(false);
            checks.Check(Committed(observer, partition).Value == interrupted.Offset, "Closing the earlier gap must commit both settled records, but not the held subscriber record.");

            await stop.CancelAsync().ConfigureAwait(false);
            checks.Check(!interruptedToken.IsCancellationRequested, "Ordinary subscription cancellation must not cancel an active handler.");
            await subscriber.DisposeAsync().AsTask().WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            checks.Check(interruptedToken.IsCancellationRequested, "Explicit adapter disposal must cancel and drain the active handler.");
            await subscription.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            checks.Check(subscription.IsCompletedSuccessfully, "The subscription must complete gracefully after stop and explicit disposal.");
            await subscriber.DisposeAsync().ConfigureAwait(false);

            var redelivered = await ReceiveOneAsync(receiver, cancellationToken).ConfigureAwait(false);
            CheckRecord(checks, redelivered, interrupted, topic);
            checks.Check(redelivered.MessageId == observedInterrupted!.MessageId, "Cancellation must redeliver the exact interrupted identity.");
            checks.Check(rebalance.Snapshot() == assignment, "Sibling handoff must not depend on a revoke, loss, or new assignment.");
            checks.Check(Committed(observer, partition).Value == interrupted.Offset, "Redelivery itself cannot settle the interrupted record.");
            await receiver.AcknowledgeAsync(redelivered, cancellationToken).ConfigureAwait(false);
            checks.Check(Committed(observer, partition).Value == interrupted.Offset + 1, "The retry ACK must advance the broker's committed prefix.");

            var later = await ProduceAsync(producer, partition, "later", cancellationToken).ConfigureAwait(false);
            var receivedLater = await ReceiveOneAsync(receiver, cancellationToken).ConfigureAwait(false);
            CheckRecord(checks, receivedLater, later, topic);
            await receiver.AcknowledgeAsync(receivedLater, cancellationToken).ConfigureAwait(false);
            checks.Check(Committed(observer, partition).Value == later.Offset + 1, "The surviving sibling must consume and settle fresh work.");
            checks.Check(rebalance.Snapshot() == assignment, "The shared handle must retain its original assignment through fresh sibling work.");
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await subscriber.DisposeAsync().AsTask().WaitAsync(Deadline).ConfigureAwait(false);
            await subscription.WaitAsync(Deadline).ConfigureAwait(false);
        }

        await provider.DisposeAsync().ConfigureAwait(false);
        var sentinel = await ProduceAsync(producer, partition, "after-provider-disposal", cancellationToken).ConfigureAwait(false);
        using var nextRebalance = new RebalanceProbe();
        await using var nextProvider = BuildProvider(bootstrapServers, topic, group, name, nextRebalance);
        var nextReceiver = nextProvider.GetRequiredKeyedService<ITransportReceiver>(name);
        var next = await ReceiveOneAsync(nextReceiver, cancellationToken).ConfigureAwait(false);
        CheckRecord(checks, next, sentinel, topic);
        await nextReceiver.AcknowledgeAsync(next, cancellationToken).ConfigureAwait(false);
        checks.Check(Committed(observer, partition).Value == sentinel.Offset + 1, "A fresh group member must start after the prior acknowledged records and make progress.");
        return checks.Count;
    }

    private static ServiceProvider BuildProvider(string bootstrapServers, string topic, string group, string name, RebalanceProbe rebalance)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Information).AddProvider(rebalance));
        _ = services.AddKafkaTransport(name, kafka => kafka.BootstrapServers(bootstrapServers).RequireTls(false)
            .ConfigureConsumer(consumer => consumer.GroupId(group).AutoOffsetReset(KafkaOffsetReset.Earliest).EnableAutoCommit(false)));
        _ = services.Configure<KafkaOptions>(name, options => options.Topic = topic);
        return services.BuildServiceProvider();
    }

    private static async Task<ExpectedRecord> ProduceAsync(IProducer<string, byte[]> producer, TopicPartition partition, string text, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var result = await producer.ProduceAsync(partition, new Message<string, byte[]> { Key = "one-partition", Value = body }, cancellationToken)
            .WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
        return new ExpectedRecord(result.Offset.Value, body);
    }

    private static async Task<TransportReceivedMessage> ReceiveOneAsync(ITransportReceiver receiver, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Deadline);
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var batch = await receiver.ReceiveAsync(1, timeout.Token).ConfigureAwait(false);
            if (batch.Count == 1) return batch[0];
            if (batch.Count != 0) throw new InvalidOperationException("A one-record receive returned an invalid batch size.");
        }
    }

    private static Offset Committed(IConsumer<string, byte[]> observer, TopicPartition partition) =>
        observer.Committed([partition], Deadline).Single().Offset;

    private static void CheckRecord(Checks checks, TransportReceivedMessage message, ExpectedRecord expected, string topic)
    {
        checks.Check(message.MessageId == $"{topic}:0:{expected.Offset}", "The fallback identity must name the exact broker record.");
        checks.Check(message.Source == topic, "Received source must name the actual topic, not the group.");
        checks.Check((string)message.ProviderData["kafka.topic"] == topic, "Topic metadata differs.");
        checks.Check((int)message.ProviderData["kafka.partition"] == 0, "Partition metadata differs.");
        checks.Check((long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey] == expected.Offset, "Offset metadata differs.");
        checks.Check(message.Body.Span.SequenceEqual(expected.Body), "Record payload differs.");
        checks.Check(message.DeliveryCount is null, "Kafka does not provide a reliable delivery count.");
    }

    private sealed record ExpectedRecord(long Offset, byte[] Body);

    private sealed class Checks
    {
        internal int Count { get; private set; }
        internal void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            Count++;
        }
    }

    private sealed class RebalanceProbe : ILoggerProvider, ILogger
    {
        private int _assigned;
        private int _revoked;
        private int _lost;
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
        internal (int Assigned, int Revoked, int Lost) Snapshot() =>
            (Volatile.Read(ref _assigned), Volatile.Read(ref _revoked), Volatile.Read(ref _lost));
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // Existing Kafka diagnostic IDs: assigned, revoked, and lost. The positive assignment assertion
            // prevents a disabled logger from making the no-rebalance comparison vacuously pass.
            if (eventId.Id == 22106) Interlocked.Increment(ref _assigned);
            else if (eventId.Id == 22107) Interlocked.Increment(ref _revoked);
            else if (eventId.Id == 22134) Interlocked.Increment(ref _lost);
        }
    }
}
