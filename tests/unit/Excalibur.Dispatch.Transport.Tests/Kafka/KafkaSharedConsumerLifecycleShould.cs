// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using KafkaConsumeResult = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>
/// Public DI composition owns the shared consumer; stopping one adapter must preserve its sibling.
/// The native client is a unit-test substitute, not real-broker evidence.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
[Trait(TraitNames.Pattern, "Regression")]
public sealed class KafkaSharedConsumerLifecycleShould
{
    private const string TransportName = "shared-consumer";
    private const string Topic = "orders-topic";
    private const string Group = "orders-group";

    [Fact]
    public async Task SubscribeToTheConfiguredTopicOnce_WhenBothAdaptersStart()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var subscriptions = new List<string[]>();
        A.CallTo(() => consumer.Subscribe(A<string>._))
            .Invokes((string topic) => subscriptions.Add([topic]));
        A.CallTo(() => consumer.Subscribe(A<IEnumerable<string>>._))
            .Invokes((IEnumerable<string> topics) => subscriptions.Add(topics.ToArray()));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var polls = 0;
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() =>
            {
                if (++polls > 1) stop.Cancel();
                return null;
            });
        await using var provider = BuildProvider(consumer);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        _ = await receiver.ReceiveAsync(1, CancellationToken.None);
        await subscriber.SubscribeAsync((_, _) => throw new InvalidOperationException("No record was supplied."), stop.Token);

        polls.ShouldBe(2, "both adapters must reach their consume operation");
        subscriptions.ShouldHaveSingleItem().ShouldBe([Topic]);
    }

    [Fact]
    public async Task PreserveTheSharedConsumer_WhenTheSubscriberStopsAndIsDisposed()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() =>
            {
                stop.Cancel();
                return null;
            });
        await using var provider = BuildProvider(consumer);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        await subscriber.SubscribeAsync((_, _) => throw new InvalidOperationException("No record was supplied."), stop.Token);
        await subscriber.DisposeAsync();
        await subscriber.DisposeAsync();

        A.CallTo(() => consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => consumer.Dispose()).MustNotHaveHappened();
        var available = new Queue<KafkaConsumeResult>([Record(7)]);
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() => available.TryDequeue(out var record) ? record : null);
        var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        message.MessageId.ShouldBe($"{Topic}:0:7");
        message.Source.ShouldBe(Topic);
        message.Body.ToArray().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task LeaveCloseToTheExternalFactoryOwner_WhileDiDisposesItsResultOnce()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var cleanup = new List<string>();
        A.CallTo(() => consumer.Close()).Invokes(() => cleanup.Add("Close"));
        A.CallTo(() => consumer.Dispose()).Invokes(() => cleanup.Add("Dispose"));
        await using var provider = BuildProvider(consumer);
        _ = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        _ = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        cleanup.ShouldBe(["Dispose"], "an external factory owns Close; DI owns one Dispose of its returned consumer");
    }

    [Fact]
    public async Task LeaveAnExternallySuppliedInstanceEntirelyToItsCaller()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var services = BuildServices(consumer);
        services.Replace(ServiceDescriptor.Singleton(consumer));
        await using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        _ = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        await provider.DisposeAsync();

        A.CallTo(() => consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => consumer.Dispose()).MustNotHaveHappened();
    }

    [Fact]
    public async Task PreserveEachProvidersOwnership_WhenTheServiceCollectionIsReused()
    {
        var factoryConsumer = A.Fake<IConsumer<string, byte[]>>();
        var instanceConsumer = A.Fake<IConsumer<string, byte[]>>();
        var services = BuildServices(factoryConsumer);
        await using var firstProvider = services.BuildServiceProvider();
        services.Replace(ServiceDescriptor.Singleton(instanceConsumer));
        await using var secondProvider = services.BuildServiceProvider();
        // Resolve the first provider after mutation: its ownership cannot be inferred from the current collection.
        _ = firstProvider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);
        _ = secondProvider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        await firstProvider.DisposeAsync();
        A.CallTo(() => factoryConsumer.Close()).MustNotHaveHappened();
        A.CallTo(() => factoryConsumer.Dispose()).MustHaveHappenedOnceExactly();
        A.CallTo(() => instanceConsumer.Dispose()).MustNotHaveHappened();
        await secondProvider.DisposeAsync();
        A.CallTo(() => instanceConsumer.Close()).MustNotHaveHappened();
        A.CallTo(() => instanceConsumer.Dispose()).MustNotHaveHappened();
    }

    [Fact]
    public async Task RetrySubscriptionInitialization_WhenTheNativeSubscribeFails()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var expectedFailure = new InvalidOperationException("First native subscription failed.");
        var attempts = 0;
        A.CallTo(() => consumer.Subscribe(A<IEnumerable<string>>._))
            .Invokes(() =>
            {
                if (++attempts == 1) throw expectedFailure;
            });
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._)).Returns(Record(7));
        await using var provider = BuildProvider(consumer);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => receiver.ReceiveAsync(1, CancellationToken.None));
        failure.ShouldBeSameAs(expectedFailure);
        A.CallTo(() => consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
        var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();

        message.MessageId.ShouldBe($"{Topic}:0:7");
        attempts.ShouldBe(2);
        A.CallTo(() => consumer.Consume(A<TimeSpan>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task CancelAndDrainTheActiveHandler_WhenTheSubscriberIsDisposed()
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var available = new Queue<KafkaConsumeResult>([Record(7)]);
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() => available.TryDequeue(out var record) ? record : null);
        await using var provider = BuildProvider(consumer);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerToken = CancellationToken.None;
        var subscription = Task.Run(() => subscriber.SubscribeAsync(async (_, token) =>
        {
            handlerToken = token;
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return MessageAction.Acknowledge;
            }
            finally { exited.TrySetResult(); }
        }, stop.Token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposal = subscriber.DisposeAsync().AsTask();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            await subscription.WaitAsync(TimeSpan.FromSeconds(5));

            handlerToken.IsCancellationRequested.ShouldBeTrue();
            stop.IsCancellationRequested.ShouldBeFalse("adapter disposal does not cancel the caller's token source");
            subscription.IsCompletedSuccessfully.ShouldBeTrue();
            A.CallTo(() => consumer.Close()).MustNotHaveHappened();
            A.CallTo(() => consumer.Dispose()).MustNotHaveHappened();
        }
        finally
        {
            await stop.CancelAsync();
            await subscription.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteDiCleanup_WhenAnAdapterDisposalLoggerThrows(bool useSubscriber)
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var receiverLogger = new ThrowingCleanupLogger<KafkaTransportReceiver>();
        var subscriberLogger = new ThrowingCleanupLogger<KafkaTransportSubscriber>();
        var services = BuildServices(consumer);
        _ = services.AddSingleton<ILogger<KafkaTransportReceiver>>(receiverLogger);
        _ = services.AddSingleton<ILogger<KafkaTransportSubscriber>>(subscriberLogger);
        await using var provider = services.BuildServiceProvider();
        if (useSubscriber)
            _ = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);
        else
            _ = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        // Normal construction and operational logging remain untouched. Only cleanup logging fails.
        receiverLogger.ThrowEnabled = true;
        subscriberLogger.ThrowEnabled = true;

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        (useSubscriber ? subscriberLogger.ThrowAttempts : receiverLogger.ThrowAttempts).ShouldBeGreaterThan(0,
            "the logger must actually throw on the disposal path, not be bypassed by IsEnabled=false");
        A.CallTo(() => consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => consumer.Dispose()).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DrainAnAwaitedDeadLetterCopy_AndReturnOnlyAnInterruptedReceipt(bool copyAcknowledgesOnStop, bool seekThrows)
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var available = new Queue<KafkaConsumeResult>([Record(7), Record(8)]);
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() => available.TryDequeue(out var record) ? record : null);
        var seeks = new List<long>();
        A.CallTo(() => consumer.Seek(A<TopicPartitionOffset>._)).Invokes((TopicPartitionOffset position) =>
        {
            seeks.Add(position.Offset.Value);
            if (seekThrows) throw new InvalidOperationException("Native Seek failed after interrupted copy.");
        });
        var commits = new List<long>();
        A.CallTo(() => consumer.Commit(A<IEnumerable<TopicPartitionOffset>>._))
            .Invokes((IEnumerable<TopicPartitionOffset> positions) => commits.AddRange(positions.Select(position => position.Offset.Value)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copyToken = CancellationToken.None;
        OperationCanceledException? copyCancellation = null;
        var deadLetter = A.Fake<IDeadLetterQueueManager>();
        A.CallTo(() => deadLetter.MoveToDeadLetterAsync(A<TransportMessage>._, A<string>._, A<Exception?>._, A<CancellationToken>._))
            .ReturnsLazily(async (TransportMessage _, string _, Exception? _, CancellationToken token) =>
            {
                copyToken = token;
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("The controlled copy must finish through explicit shutdown.");
                }
                catch (OperationCanceledException exception) when (token.IsCancellationRequested)
                {
                    copyCancellation = exception;
                    cancellationObserved.TrySetResult();
                    await releaseCopy.Task;
                    if (copyAcknowledgesOnStop) return "acknowledged-copy";
                    throw;
                }
            });
        var services = BuildServices(consumer);
        _ = services.AddKeyedSingleton<IDeadLetterQueueManager>(TransportName, deadLetter);
        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);
        var held = await receiver.ReceiveAsync(2, CancellationToken.None);
        held.Count.ShouldBe(2);
        var rejection = receiver.RejectAsync(held[0], "controlled-copy", requeue: false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = receiver.DisposeAsync().AsTask();
        try
        {
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            disposal.IsCompleted.ShouldBeFalse("disposal must drain the active copy even after its token is canceled");
            rejection.IsCompleted.ShouldBeFalse();
            seeks.ShouldBeEmpty("no receipt may return to redelivery while its copy is still running");
            commits.ShouldBeEmpty("no offset may settle before the copy acknowledges");
        }
        finally
        {
            releaseCopy.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        }

        if (copyAcknowledgesOnStop)
        {
            await rejection.WaitAsync(TimeSpan.FromSeconds(5));
            seeks.ShouldBeEmpty("a confirmed copy is terminal even when shutdown was requested");
        }
        else
        {
            // Shouldly 4.3.0 replaces canceled-task exceptions; observe the public await directly.
            OperationCanceledException? failure = null;
            try
            {
                await rejection.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException exception)
            {
                failure = exception;
            }

            failure.ShouldNotBeNull("a failed Seek must not mask the awaited-copy cancellation");
            rejection.IsCanceled.ShouldBeTrue();
            copyToken.IsCancellationRequested.ShouldBeTrue();
            copyCancellation.ShouldNotBeNull();
            copyCancellation.CancellationToken.ShouldBe(copyToken);
            failure.CancellationToken.ShouldBe(copyToken);
            seeks.ShouldBe([7L]);
            commits.ShouldBeEmpty();
        }

        // Controlled native redelivery in the same assignment tests tracker eligibility independently of
        // whether Seek succeeded. Offset8 was returned to another caller and must not be swept into retry.
        available.Enqueue(Record(7));
        available.Enqueue(Record(8));
        available.Enqueue(Record(9));
        var delivered = new List<TransportReceivedMessage>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await subscriber.SubscribeAsync(async (message, _) =>
        {
            delivered.Add(message);
            if ((long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey] == 9) await stop.CancelAsync();
            return MessageAction.Acknowledge;
        }, stop.Token);
        delivered.Select(message => (long)message.ProviderData[TransportOrderingMetadata.KafkaOffsetKey])
            .ShouldBe(copyAcknowledgesOnStop ? [9L] : [7L, 9L]);
        if (!copyAcknowledgesOnStop)
        {
            delivered[0].MessageId.ShouldBe(held[0].MessageId);
            delivered[0].Body.ToArray().ShouldBe(held[0].Body.ToArray());
        }
        commits.ShouldNotBeEmpty();
        commits.ShouldAllBe(position => position == 8, "the unrelated receipt at8 remains owed and blocks later commits");
        A.CallTo(() => consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => consumer.Dispose()).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DrainThenCloseTheOwnedSessionBeforeDiDisposal_EvenWhenCleanupCallbacksFail(bool closeThrows, bool cancellationThrows)
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        var cleanup = new List<string>();
        A.CallTo(() => consumer.Close()).Invokes(() =>
        {
            cleanup.Add("Close");
            if (closeThrows) throw new InvalidOperationException("Native Close failed.");
        });
        A.CallTo(() => consumer.Dispose()).Invokes(() => cleanup.Add("Dispose"));
        var logger = new LifecycleLogger();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IConsumer<string, byte[]>>(_ => consumer);
        // This is an internal owned-session lifecycle control. Public override factories remain borrowed
        // for Close; the actual-broker exercise separately executes the default framework factory.
        _ = services.AddSingleton(serviceProvider => new KafkaConsumerSession(
            serviceProvider.GetRequiredService<IConsumer<string, byte[]>>(), new KafkaPartitionProgress(), [Topic], Group, logger, closeConsumer: true));
        await using var provider = services.BuildServiceProvider();
        var session = provider.GetRequiredService<KafkaConsumerSession>();
        using var operation = session.EnterOperation();
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = session.StoppingToken.Register(() =>
        {
            cancellationObserved.TrySetResult();
            if (cancellationThrows) throw new InvalidOperationException("User cancellation callback failed.");
        });
        var disposal = provider.DisposeAsync().AsTask();
        try
        {
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            disposal.IsCompleted.ShouldBeFalse("the entered operation still owns its drain lease");
            A.CallTo(() => consumer.Close()).MustNotHaveHappened();
            A.CallTo(() => consumer.Dispose()).MustNotHaveHappened();
            Should.Throw<ObjectDisposedException>(() => session.EnterOperation());
            session.CloseAsync().ShouldBeSameAs(session.CloseAsync());
            session.DisposeAsync().AsTask().ShouldBeSameAs(session.DisposeAsync().AsTask());
        }
        finally
        {
            operation.Dispose();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await provider.DisposeAsync();
        cleanup.ShouldBe(["Close", "Dispose"]);
        logger.Events.Count(id => id == 22956).ShouldBe(cancellationThrows ? 1 : 0);
        logger.Events.Count(id => id == 22957).ShouldBe(closeThrows ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseMissingTopicsOnFirstUse_WithoutFallingBackToTheGroup(bool useSubscriber)
    {
        var consumer = A.Fake<IConsumer<string, byte[]>>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        A.CallTo<KafkaConsumeResult?>(() => consumer.Consume(A<TimeSpan>._))
            .ReturnsLazily(() =>
            {
                stop.Cancel();
                return null;
            });
        await using var provider = BuildProvider(consumer, configureTopic: false);
        // Resolution remains lazy; the configuration error belongs to the first receive/subscribe operation.
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(TransportName);

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            if (useSubscriber)
                await subscriber.SubscribeAsync((_, _) => throw new InvalidOperationException("No record was supplied."), stop.Token);
            else
                _ = await receiver.ReceiveAsync(1, stop.Token);
        });

        A.CallTo(() => consumer.Subscribe(A<string>._)).MustNotHaveHappened();
        A.CallTo(() => consumer.Subscribe(A<IEnumerable<string>>._)).MustNotHaveHappened();
        A.CallTo(() => consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
    }

    private static ServiceProvider BuildProvider(IConsumer<string, byte[]> consumer, bool configureTopic = true) =>
        BuildServices(consumer, configureTopic).BuildServiceProvider();

    private static ServiceCollection BuildServices(IConsumer<string, byte[]> consumer, bool configureTopic = true)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        // DI disposes the factory result; only the external factory's owner may Close this consumer.
        _ = services.AddSingleton<IConsumer<string, byte[]>>(_ => consumer);
        _ = services.AddKafkaTransport(TransportName, kafka => kafka
            .BootstrapServers("unused:9092")
            .RequireTls(false)
            .ConfigureConsumer(options => options
                .GroupId(Group)
                .AutoOffsetReset(KafkaOffsetReset.Earliest)
                .EnableAutoCommit(false)));
        if (configureTopic)
            _ = services.Configure<KafkaOptions>(TransportName, options => options.Topic = Topic);
        return services;
    }

    private static KafkaConsumeResult Record(long offset) => new()
    {
        Topic = Topic,
        Partition = new Partition(0),
        Offset = new Offset(offset),
        Message = new Message<string, byte[]> { Key = "order", Value = [1, 2, 3], Headers = new Headers() },
    };

    private sealed class LifecycleLogger : ILogger
    {
        internal ConcurrentQueue<int> Events { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Events.Enqueue(eventId.Id);
    }

    private sealed class ThrowingCleanupLogger<T> : ILogger<T>
    {
        internal bool ThrowEnabled { get; set; }
        internal int ThrowAttempts { get; private set; }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!ThrowEnabled) return;
            ThrowAttempts++;
            throw new InvalidOperationException("Cleanup logging provider failed.");
        }
    }
}
