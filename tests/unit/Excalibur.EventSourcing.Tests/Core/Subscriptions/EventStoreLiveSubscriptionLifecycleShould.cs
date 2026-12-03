// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Concurrency")]
public sealed class EventStoreLiveSubscriptionLifecycleShould
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task NeverDeliverAnOldReadToTheReplacementHandler()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var serializer = A.Fake<IEventSerializer>();
        var domainEvent = A.Fake<IDomainEvent>();
        A.CallTo(() => serializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(domainEvent);
        var entered = Signal();
        var cancelled = Signal();
        // Inline completion deliberately drives the old read continuation before the test proceeds.
        var release = new TaskCompletionSource<IReadOnlyList<StoredEvent>>();
        var newRead = Signal();
        CancellationTokenRegistration cancellation = default;
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "A", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long _, int _, CancellationToken token) =>
            {
                cancellation = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                return new ValueTask<IReadOnlyList<StoredEvent>>(release.Task);
            });
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "B", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                newRead.TrySetResult();
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
            });
        await using var subscription = Create(store, serializer);
        var deliveredToB = new ConcurrentQueue<IDomainEvent>();
        await subscription.SubscribeAsync("A", "Order", _ => Task.CompletedTask, CancellationToken.None);
        await entered.Task.WaitAsync(Timeout);
        var replacement = subscription.SubscribeAsync("B", "Order", events =>
        {
            foreach (var item in events) { deliveredToB.Enqueue(item); }
            return Task.CompletedTask;
        }, CancellationToken.None);
        try
        {
            await cancelled.Task.WaitAsync(Timeout);
            release.TrySetResult([new StoredEvent("event-A", "A", "Order", "TestEvent", [], null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId }]);
            await replacement.WaitAsync(Timeout);
            await newRead.Task.WaitAsync(Timeout);
            deliveredToB.ShouldBeEmpty();
        }
        finally
        {
            release.TrySetResult([]);
            await replacement.WaitAsync(Timeout);
            cancellation.Dispose();
        }
    }

    [Fact]
    public async Task ContinueAfterAnUnrelatedCancelledOperation()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var retried = Signal();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        var calls = 0;
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return ValueTask.FromException<IReadOnlyList<StoredEvent>>(new OperationCanceledException(unrelated.Token));
                }
                retried.TrySetResult();
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
            });
        await using var subscription = Create(store, A.Fake<IEventSerializer>());
        await subscription.SubscribeAsync("A", "Order", _ => Task.CompletedTask, CancellationToken.None);
        await retried.Task.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData("subscribe")]
    [InlineData("unsubscribe")]
    [InlineData("dispose")]
    public async Task RefuseLifecycleReentryFromHandler(string operation)
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult<IReadOnlyList<StoredEvent>>(
                [new StoredEvent("event-A", "A", "Order", "TestEvent", [], null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId }]));
        A.CallTo(() => serializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(A.Fake<IDomainEvent>());
        await using var subscription = Create(store, serializer);
        var observed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscription.SubscribeAsync("A", "Order", async _ =>
        {
            try
            {
                await (operation switch
                {
                    "subscribe" => subscription.SubscribeAsync("B", "Order", _ => Task.CompletedTask, CancellationToken.None),
                    "unsubscribe" => subscription.UnsubscribeAsync(CancellationToken.None),
                    _ => subscription.DisposeAsync().AsTask()
                });
                observed.TrySetResult(null);
            }
            catch (Exception error) { observed.TrySetResult(error); }
        }, CancellationToken.None);
        (await observed.Task.WaitAsync(Timeout)).ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task JoinActiveHandlerForEveryConcurrentDisposal()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult<IReadOnlyList<StoredEvent>>(
                [new StoredEvent("event-A", "A", "Order", "TestEvent", [], null, 0, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId }]));
        A.CallTo(() => serializer.ResolveType("TestEvent")).Returns(typeof(IDomainEvent));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(A.Fake<IDomainEvent>());
        var subscription = Create(store, serializer);
        var entered = Signal();
        var release = Signal();
        await subscription.SubscribeAsync("A", "Order", async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(Timeout);
        var first = subscription.DisposeAsync().AsTask();
        var second = subscription.DisposeAsync().AsTask();
        var queued = subscription.SubscribeAsync("B", "Order", _ => Task.CompletedTask, CancellationToken.None);
        try
        {
            first.IsCompleted.ShouldBeFalse();
            second.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(Timeout);
        }
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            queued);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "B", "Order", A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("subscribe")]
    [InlineData("unsubscribe")]
    [InlineData("dispose")]
    public async Task RefuseLifecycleReentryFromLogger(string operation)
    {
        var logger = new CallbackLogger();
        var store = A.Fake<IEventStore>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(A.Fake<IEventStoreStreamReader>());
        await using var subscription = new EventStoreLiveSubscription(store, A.Fake<IEventSerializer>(),
            new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.Beginning }, logger, UntenantedContext.Instance);
        Task? nested = null;
        logger.Callback = () =>
        {
            if (Interlocked.Exchange(ref logger.Invoked, 1) != 0) { return; }
            nested = operation switch
            {
                "subscribe" => subscription.SubscribeAsync("B", "Order", _ => Task.CompletedTask, CancellationToken.None),
                "unsubscribe" => subscription.UnsubscribeAsync(CancellationToken.None),
                _ => subscription.DisposeAsync().AsTask()
            };
        };
        await subscription.SubscribeAsync("A", "Order", _ => Task.CompletedTask, CancellationToken.None);
        _ = nested.ShouldNotBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => nested.WaitAsync(Timeout));
    }

    private sealed class CallbackLogger : ILogger<EventStoreLiveSubscription>
    {
        internal Action? Callback { get; set; }
        internal int Invoked;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Callback?.Invoke();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static EventStoreLiveSubscription Create(IEventStore store, IEventSerializer serializer) => new(
        store, serializer,
        new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.Beginning, PollingInterval = TimeSpan.FromMilliseconds(1) },
        NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
}
