// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class EventSubscriptionRegistrationShould
{
    [Fact]
    public async Task RegisterOneManagerPerScopeAndPreserveCustomRegistration()
    {
        var services = Services();
        var builder = new ExcaliburEventSourcingBuilder(services);
        builder.AddSubscriptions().ShouldBeSameAs(builder);
        builder.AddSubscriptions();
        services.Count(item => item.ServiceType == typeof(IEventSubscriptionManager)).ShouldBe(1);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IEventSubscriptionManager>());
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var manager = first.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
        first.ServiceProvider.GetRequiredService<IEventSubscriptionManager>().ShouldBeSameAs(manager);
        second.ServiceProvider.GetRequiredService<IEventSubscriptionManager>().ShouldNotBeSameAs(manager);

        var customServices = Services();
        var custom = A.Fake<IEventSubscriptionManager>();
        customServices.AddScoped<IEventSubscriptionManager>(_ => custom);
        new ExcaliburEventSourcingBuilder(customServices).AddSubscriptions();
        await using var customProvider = customServices.BuildServiceProvider();
        await using var customScope = customProvider.CreateAsyncScope();
        customScope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>().ShouldBeSameAs(custom);
    }

    [Theory]
    [InlineData("store")]
    [InlineData("serializer")]
    [InlineData("tenant")]
    [InlineData("logger")]
    public async Task RefuseMissingDependenciesRatherThanInventDefaults(string missing)
    {
        var services = Services();
        new ExcaliburEventSourcingBuilder(services).AddSubscriptions();
        switch (missing)
        {
            case "store": services.RemoveAllKeyed<IEventStore>("default"); break;
            case "serializer": services.RemoveAll<IEventSerializer>(); break;
            case "tenant": services.RemoveAll<ITenantContext>(); break;
            default: services.RemoveAll<ILoggerFactory>(); break;
        }
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        Should.Throw<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>());
    }

    [Fact]
    public async Task SelectTheFinalDefaultOuterStoreAndRespectItsCapabilityDenial()
    {
        var services = Services();
        var builder = new ExcaliburEventSourcingBuilder(services);
        builder.AddSubscriptions();
        var other = new InMemoryEventStore(UntenantedContext.Instance);
        services.AddSingleton<IEventStore>(other);
        services.AddKeyedSingleton<IEventStore>("raw", other);
        var outer = A.Fake<IEventStore>();
        A.CallTo(() => outer.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        services.AddKeyedSingleton<IEventStore>("default", outer);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
        var subscription = manager.CreateSubscription("denied", Options());
        await Should.ThrowAsync<NotSupportedException>(() => subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None));
        A.CallTo(() => outer.GetService(typeof(IEventStoreStreamReader))).MustHaveHappenedOnceExactly();
        A.CallTo(() => outer.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task KeepTwoTenantScopesIsolatedInTheSamePhysicalStore()
    {
        var context = new FlowTenantContext();
        var store = Store(context);
        var services = Services(store, context);
        new ExcaliburEventSourcingBuilder(services).AddSubscriptions();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var bothWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        async Task<string> ConsumeAsync(string tenant)
        {
            context.Set(tenant);
            await using var scope = provider.CreateAsyncScope();
            (await store.AppendAsync("same-id", "Order", [new SubscriptionObserved(tenant)], -1, CancellationToken.None)).Success.ShouldBeTrue();
            if (Interlocked.Increment(ref writes) == 2) { bothWritten.TrySetResult(); }
            await bothWritten.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
            var subscription = manager.CreateSubscription("same-name", Options());
            var received = new TaskCompletionSource<IReadOnlyList<IDomainEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
            await subscription.SubscribeAsync("same-id", "Order", events => { received.TrySetResult(events); return Task.CompletedTask; }, CancellationToken.None);
            var events = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
            events.Count.ShouldBe(1);
            return events[0].ShouldBeOfType<SubscriptionObserved>().Value;
        }
        var first = ConsumeAsync("tenant");
        var second = ConsumeAsync("Tenant");
        (await first).ShouldBe("tenant");
        (await second).ShouldBe("Tenant");
    }

    [Fact]
    public async Task JoinActiveDeliveryWhenTheOwningScopeIsDisposed()
    {
        var store = Store(UntenantedContext.Instance);
        (await store.AppendAsync("id", "Order", [new SubscriptionObserved("event")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var services = Services(store);
        var outer = A.Fake<IEventStore>(options => options.Implements<IAsyncDisposable>());
        A.CallTo(() => outer.GetService(typeof(IEventStoreStreamReader)))
            .Returns(((IEventStore)store).GetService(typeof(IEventStoreStreamReader)));
        services.AddKeyedScoped<IEventStore>("default", (_, _) => outer);
        var ownedStore = (IAsyncDisposable)outer;
        var scopedContext = A.Fake<ITenantContext>(options => options.Implements<IDisposable>());
        A.CallTo(() => scopedContext.TenantId).Returns(KeyedTenantPartition.Untenanted.TenantId);
        A.CallTo(() => scopedContext.HasTenant).Returns(true);
        services.AddScoped<ITenantContext>(_ => scopedContext);
        var codec = new AotJsonEventSerializer(LiveSubscriptionJson.Default, typeof(SubscriptionObserved));
        var scopedSerializer = A.Fake<IEventSerializer>(options => options.Implements<IDisposable>());
        A.CallTo(() => scopedSerializer.ResolveType(A<string>._)).ReturnsLazily((string type) => codec.ResolveType(type));
        A.CallTo(() => scopedSerializer.DeserializeEvent(A<byte[]>._, A<Type>._))
            .ReturnsLazily((byte[] data, Type type) => codec.DeserializeEvent(data, type));
        services.AddScoped<IEventSerializer>(_ => scopedSerializer);
        new ExcaliburEventSourcingBuilder(services).AddSubscriptions();
        await using var provider = services.BuildServiceProvider();
        var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
        var subscription = manager.CreateSubscription("owned", Options());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscription.SubscribeAsync("id", "Order", async _ => { entered.TrySetResult(); await release.Task; }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var disposing = scope.DisposeAsync().AsTask();
        try
        {
            disposing.IsCompleted.ShouldBeFalse();
            A.CallTo(() => ownedStore.DisposeAsync()).MustNotHaveHappened();
            A.CallTo(() => ((IDisposable)scopedContext).Dispose()).MustNotHaveHappened();
            A.CallTo(() => ((IDisposable)scopedSerializer).Dispose()).MustNotHaveHappened();
        }
        finally { release.TrySetResult(); await disposing.WaitAsync(TimeSpan.FromSeconds(30)); }
        A.CallTo(() => ownedStore.DisposeAsync()).MustHaveHappenedOnceExactly();
        A.CallTo(() => ((IDisposable)scopedContext).Dispose()).MustHaveHappenedOnceExactly();
        A.CallTo(() => ((IDisposable)scopedSerializer).Dispose()).MustHaveHappenedOnceExactly();
        Should.Throw<ObjectDisposedException>(() => manager.CreateSubscription("late", Options()));
        await Should.ThrowAsync<ObjectDisposedException>(() => subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None));
    }

    [Fact]
    public void RefuseNullBuilder() => Should.Throw<ArgumentNullException>(() => EventSubscriptionServiceCollectionExtensions.AddSubscriptions(null!));

    private static ServiceCollection Services(IEventStore? store = null, ITenantContext? context = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantContext>(context ?? UntenantedContext.Instance);
        services.AddSingleton<IEventSerializer>(new AotJsonEventSerializer(LiveSubscriptionJson.Default, typeof(SubscriptionObserved)));
        services.AddKeyedSingleton<IEventStore>("default", store ?? Store(UntenantedContext.Instance));
        return services;
    }

    private static InMemoryEventStore Store(ITenantContext context) => new(context);

    private static EventSubscriptionOptions Options() => new()
    {
        StartPosition = SubscriptionStartPosition.Beginning,
        PollingInterval = TimeSpan.FromMilliseconds(1)
    };

    private sealed class FlowTenantContext : ITenantContext
    {
        private readonly AsyncLocal<string?> _tenant = new();
        public string? TenantId => _tenant.Value;
        public bool HasTenant => TenantId is not null;
        internal void Set(string tenant) => _tenant.Value = tenant;
    }
}
