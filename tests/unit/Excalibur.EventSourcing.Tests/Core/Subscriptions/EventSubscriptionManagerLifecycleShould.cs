// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Excalibur.EventSourcing.Diagnostics;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Concurrency")]
public sealed class EventSubscriptionManagerLifecycleShould
{
    [Fact]
    public async Task RefuseCreationAfterShutdown()
    {
        await using var manager = CreateManager();
        await manager.DisposeAsync();
        Should.Throw<ObjectDisposedException>(() => manager.CreateSubscription("late", Options()));
    }

    [Fact]
    public async Task JoinTheActiveHandlerForEveryConcurrentDisposer()
    {
        await using var manager = CreateManager();
        var subscription = manager.CreateSubscription("active", Options());
        var entered = Signal();
        var release = Signal();
        await subscription.SubscribeAsync("id", "Order", async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var first = manager.DisposeAsync().AsTask();
        var second = manager.DisposeAsync().AsTask();
        try
        {
            first.IsCompleted.ShouldBeFalse();
            second.IsCompleted.ShouldBeFalse();
            Should.Throw<ObjectDisposedException>(() => manager.CreateSubscription("late", Options()));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        }
        await Should.ThrowAsync<ObjectDisposedException>(() => subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public async Task RefuseHandlerReentryWithoutAbandoningTheOwnedSubscription()
    {
        await using var manager = CreateManager();
        var subscription = manager.CreateSubscription("active", Options());
        var observed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscription.SubscribeAsync("id", "Order", async _ =>
        {
            observed.TrySetResult(await Record.ExceptionAsync(() => manager.DisposeAsync().AsTask()));
        }, CancellationToken.None);
        try
        {
            var error = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            error.ShouldBeOfType<InvalidOperationException>();
            manager.GetSubscription("active").ShouldBeSameAs(subscription);
        }
        finally
        {
            // Keep the regression itself from leaking the child on the old implementation.
            await subscription.UnsubscribeAsync(CancellationToken.None);
            await manager.DisposeAsync();
        }
    }

    [Fact]
    public async Task RefuseCreationPausedInLoggerFactoryWhenShutdownWinsAdmission()
    {
        var factory = A.Fake<ILoggerFactory>();
        var entered = Signal();
        using var release = new ManualResetEventSlim();
        A.CallTo(() => factory.CreateLogger(A<string>._)).ReturnsLazily(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30))) { throw new TimeoutException("test logger release"); }
            return NullLogger.Instance;
        });
        await using var manager = new EventSubscriptionManager(A.Fake<IEventStore>(), A.Fake<IEventSerializer>(), factory, UntenantedContext.Instance);
        var creating = Task.Run(() => Record.Exception(() => manager.CreateSubscription("racing", Options())));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { release.Set(); }
        (await creating.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeOfType<ObjectDisposedException>();
        manager.GetSubscription("racing").ShouldBeNull();
    }

    [Fact]
    public async Task RefuseStopLoggerReentryBeforeReturningTheManagersOwnCompletion()
    {
        var logger = new StopLogger();
        var factory = A.Fake<ILoggerFactory>();
        A.CallTo(() => factory.CreateLogger(A<string>._)).Returns(logger);
        await using var manager = CreateManager(factory);
        Exception? nestedError = null;
        Task? nestedDisposal = null;
        logger.OnStop = () => nestedError = Record.Exception(() => { nestedDisposal = manager.DisposeAsync().AsTask(); });
        var subscription = manager.CreateSubscription("active", Options());
        await subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None);
        await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        if (nestedDisposal is not null) { await nestedDisposal.WaitAsync(TimeSpan.FromSeconds(30)); }
        nestedError.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task ShareTheFailureOutcomeAfterJoiningEveryOtherChild()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var ready = Signal();
        var entered = Signal();
        var release = Signal();
        var registered = false;
        CancellationTokenRegistration registration = default;
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string id, string _, long cursor, int _, CancellationToken token) =>
            {
                if (id == "failing")
                {
                    if (!registered)
                    {
                        registered = true;
                        registration = token.Register(() => throw new InvalidOperationException("cancellation callback failed"));
                        ready.TrySetResult();
                    }
                    return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
                }
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>(cursor == -1
                    ? [new StoredEvent("e0", id, "Order", "Event", [], null, 0, DateTimeOffset.UtcNow)
                        { TenantId = KeyedTenantPartition.Untenanted.TenantId }]
                    : []);
            });
        A.CallTo(() => serializer.ResolveType("Event")).Returns(typeof(IDomainEvent));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(A.Fake<IDomainEvent>());
        // Disposal deliberately fails; observe its outcome explicitly instead of implicit await using.
        var manager = new EventSubscriptionManager(store, serializer, NullLoggerFactory.Instance, UntenantedContext.Instance);
        var failing = manager.CreateSubscription("failing", Options());
        var slow = manager.CreateSubscription("slow", Options());
        await failing.SubscribeAsync("failing", "Order", _ => Task.CompletedTask, CancellationToken.None);
        await slow.SubscribeAsync("slow", "Order", async _ => { entered.TrySetResult(); await release.Task; }, CancellationToken.None);
        try
        {
            await Task.WhenAll(ready.Task, entered.Task).WaitAsync(TimeSpan.FromSeconds(30));
            var first = manager.DisposeAsync().AsTask();
            var second = manager.DisposeAsync().AsTask();
            first.ShouldBeSameAs(second);
            first.IsCompleted.ShouldBeFalse();
            release.TrySetResult();
            var firstError = await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(30)));
            var secondError = await Record.ExceptionAsync(() => second.WaitAsync(TimeSpan.FromSeconds(30)));
            firstError.ShouldBeOfType<AggregateException>();
            secondError.ShouldBeSameAs(firstError);
            await Should.ThrowAsync<ObjectDisposedException>(() => slow.SubscribeAsync("slow", "Order", _ => Task.CompletedTask, CancellationToken.None));
        }
        finally
        {
            release.TrySetResult();
            _ = await Record.ExceptionAsync(() => manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
            registration.Dispose();
        }
    }

    private sealed class StopLogger : ILogger
    {
        internal Action? OnStop { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == EventSourcingEventId.SubscriptionStopped) { OnStop?.Invoke(); }
        }
    }

    private static EventSubscriptionManager CreateManager(ILoggerFactory? factory = null)
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long cursor, int _, CancellationToken _) =>
                ValueTask.FromResult<IReadOnlyList<StoredEvent>>(cursor == -1
                    ? [new StoredEvent("e0", "id", "Order", "Event", [], null, 0, DateTimeOffset.UtcNow)
                        { TenantId = KeyedTenantPartition.Untenanted.TenantId }]
                    : []));
        A.CallTo(() => serializer.ResolveType("Event")).Returns(typeof(IDomainEvent));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._)).Returns(A.Fake<IDomainEvent>());
        return new EventSubscriptionManager(store, serializer, factory ?? NullLoggerFactory.Instance, UntenantedContext.Instance);
    }

    private static EventSubscriptionOptions Options() => new()
    {
        StartPosition = SubscriptionStartPosition.Beginning,
        PollingInterval = TimeSpan.FromMilliseconds(1)
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
