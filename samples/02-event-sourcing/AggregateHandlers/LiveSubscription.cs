// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Sharding;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Examples.AggregateHandlers;

public static partial class Program
{
    public static async Task VerifyLiveSubscriptionAsync()
    {
        await VerifyLiveSubscriptionAsync(tenantScoped: false);
        await VerifyLiveSubscriptionAsync(tenantScoped: true);
        await VerifyLiveSubscriptionAsync(tenantScoped: true, diagnosticFault: 1);
        await VerifyLiveSubscriptionAsync(tenantScoped: true, diagnosticFault: 2);
    }

    private static async Task VerifyLiveSubscriptionAsync(bool tenantScoped, int diagnosticFault = 0)
    {
        var diagnostics = diagnosticFault == 0 ? null : new ThrowingSubscriptionLoggerFactory(diagnosticFault == 2);
        await using var provider = CreateSubscriptionProvider(tenantScoped, diagnostics);
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("Before subscription");
        await repository.SaveAsync(order, CancellationToken.None);
        var store = scope.ServiceProvider.GetRequiredKeyedService<IEventStore>("default");
        VerifySubscriptionStore(store, tenantScoped);
        var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
        var subscription = manager.CreateSubscription("order-changes",
            new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.End, PollingInterval = TimeSpan.FromMilliseconds(10) });
        var received = new TaskCompletionSource<IReadOnlyList<IDomainEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscription.SubscribeAsync(order.Id.ToString(), order.AggregateType, events =>
        {
            received.TrySetResult(events);
            return Task.CompletedTask;
        }, CancellationToken.None);
        order.Rename("After subscription");
        await repository.SaveAsync(order, CancellationToken.None);
        var events = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (events.Count != 1 || events[0] is not OrderRenamed { Name: "After subscription" })
        {
            throw new InvalidOperationException("Typed live subscription did not start after the observed stream head.");
        }
        var bounded = store.GetService(typeof(IEventStoreStreamReader)) as IEventStoreStreamReader
            ?? throw new InvalidOperationException("The configured in-memory store must expose bounded stream reading.");
        var tenant = KeyedTenantPartition.FromContext(scope.ServiceProvider.GetRequiredService<ITenantContext>());
        var page = await bounded.LoadPageAsync(tenant, order.Id.ToString(), order.AggregateType, -1, 1, CancellationToken.None);
        var head = await bounded.GetHeadAsync(tenant, order.Id.ToString(), order.AggregateType, CancellationToken.None);
        if (page.Count != 1 || page[0].Version != 0 || head != 1 || page[0].TenantId != tenant.TenantId)
        {
            throw new InvalidOperationException("The bounded stream reader did not preserve prefix or head identity.");
        }
        await scope.DisposeAsync();
        try
        {
            manager.CreateSubscription("after-disposal", new EventSubscriptionOptions());
            throw new InvalidOperationException("The scoped subscription manager accepted work after shutdown.");
        }
        catch (ObjectDisposedException) { }
        if (diagnostics is not null)
        {
            if (diagnostics.FaultAttempts < 2)
            {
                throw new InvalidOperationException("The failing subscription diagnostics were not exercised during delivery and shutdown.");
            }
            Console.WriteLine("PASS actual subscription delivery and scope shutdown despite throwing diagnostics.");
        }
        Console.WriteLine("PASS scoped subscription registration and scope-owned shutdown.");
        Console.WriteLine("PASS bounded tenant-bound stream page and authoritative in-memory head.");
        Console.WriteLine("PASS typed live subscription from observed End with generated event decoding.");
        if (tenantScoped)
        {
            Console.WriteLine("PASS tenant-decorated public subscription manager with exact padded tenant identity.");
        }
    }

    private static ServiceProvider CreateSubscriptionProvider(bool tenantScoped, ILoggerFactory? diagnostics) =>
        CreateProvider(configureServices: services =>
        {
            if (diagnostics is not null) { services.AddSingleton(diagnostics); }
            if (tenantScoped)
            {
                services.AddSingleton<ITenantContext>(new SubscriptionTenantContext());
                services.DecorateKeyedStores<IEventStore>(static (inner, sp) =>
                    new TenantScopedEventStore(inner, sp.GetRequiredService<ITenantContext>()));
            }
        });

    private static void VerifySubscriptionStore(IEventStore store, bool tenantScoped)
    {
        if (tenantScoped && store is not TenantScopedEventStore)
        {
            throw new InvalidOperationException("The subscription must consume the tenant-decorated outer store.");
        }
    }

    private sealed class SubscriptionTenantContext : ITenantContext
    {
        public string TenantId => "subscription-tenant";
        public bool HasTenant => true;
    }

    private sealed class ThrowingSubscriptionLoggerFactory(bool failIsEnabled) : ILoggerFactory, ILogger
    {
        private int _faultAttempts;
        public int FaultAttempts => Volatile.Read(ref _faultAttempts);
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(EventStoreLiveSubscription).FullName ? this : NullLogger.Instance;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel)
        {
            if (failIsEnabled) { Interlocked.Increment(ref _faultAttempts); throw new InvalidOperationException("Sample IsEnabled callback failed."); }
            return true;
        }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _faultAttempts);
            throw new InvalidOperationException("Sample Log callback failed.");
        }
    }
}
