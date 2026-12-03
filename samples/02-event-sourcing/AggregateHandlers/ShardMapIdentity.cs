// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Examples.AggregateHandlers;

internal static class ShardMapIdentity
{
    public static async Task VerifyAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        var shards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
        {
            ["a"] = new("a", "database-one"),
            ["A"] = new("A", "database-two"),
            ["a "] = new("a ", "database-three"),
        };
        var tenants = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tenant"] = "a", ["Tenant"] = "A", ["tenant "] = "a ",
        };
        builder.Services.AddInMemoryTenantShardMap(shards, tenants, options => options.DefaultShardId = "A");
        ConfigureRoutedStores(builder.Services);
        shards.Clear();
        tenants.Clear();
        var host = builder.Build();
        await using var hostLifetime = (IAsyncDisposable)host;
        await host.StartAsync();
        var map = host.Services.GetRequiredService<ITenantShardMap>();
        if (map.GetShardInfo("tenant").ConnectionString != "database-one"
            || map.GetShardInfo("Tenant").ConnectionString != "database-two"
            || map.GetShardInfo("tenant ").ConnectionString != "database-three"
            || map.GetShardInfo("unknown").ShardId != "A")
        {
            throw new InvalidOperationException("Public shard map lost exact identity, snapshot or default semantics.");
        }
        try
        {
            map.GetShardById("unknown");
            throw new InvalidOperationException("Physical lookup incorrectly used tenant fallback.");
        }
        catch (KeyNotFoundException) { }

        // Exact tenant identity has TWO halves and they differ, which is the point of this sample.
        //
        // ADDRESSING a tenant names one explicitly, so the map above routes "tenant", "Tenant" and
        // "tenant " to three different shards: the value is compared exactly, and padding is part of
        // the value.
        //
        // ESTABLISHING the ambient tenant is the other half, and it REFUSES a padded identifier
        // instead of trimming it. Trimming would hand back a different tenant than the caller named
        // and silently merge two tenants' data. So the routed persistence below runs for "tenant" and
        // "Tenant" only -- a padded identifier cannot become the ambient tenant at all.
        try
        {
            using var padded = TenantContextHolder.BeginScope("tenant ");
            throw new InvalidOperationException("Ambient tenant scope accepted a padded identifier.");
        }
        catch (ArgumentException) { }
        await VerifyRoutedPersistenceAsync(host.Services);
        await host.StopAsync();
        Console.WriteLine("PASS public hosted shard map and routed persistence: exact identities, copied configuration and keyed default.");
    }

    private static void ConfigureRoutedStores(IServiceCollection services)
    {
        // Routing by tenant is a multi-tenant deployment, so say so: a tenant-resolving context left in
        // single-tenant mode is refused when the host starts.
        services.AddTenantContext(options => options.RequireTenant = true);
        services.AddAotEventSerializer(OrderJson.Default);
        services.AddSingleton<ITenantStoreResolver<IEventStore>>(sp =>
            new SampleShardResolver(sp.GetRequiredService<ITenantShardMap>(), sp.GetRequiredService<ITenantContext>()));
        services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
        {
            es.EnableTenantSharding(options => options.DefaultShardId = "A");
            es.RegisterEventTypes<OrderRenamed>();
            es.AddRepository<Order, Guid>(id => new Order(id));
            es.AddSubscriptions();
        }));
    }

    private static async Task VerifyRoutedPersistenceAsync(IServiceProvider services)
    {
        var id = Guid.NewGuid();
        foreach (var tenant in new[] { "tenant", "Tenant" })
        {
            using var tenantScope = TenantContextHolder.BeginScope(tenant);
            await using var scope = services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
            var order = new Order(id);
            order.Rename("Order for " + tenant);
            await repository.SaveAsync(order, CancellationToken.None);
        }
        foreach (var tenant in new[] { "tenant", "Tenant" })
        {
            using var tenantScope = TenantContextHolder.BeginScope(tenant);
            await using var scope = services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
            var loaded = await repository.GetByIdAsync(id, CancellationToken.None);
            if (loaded?.Name != "Order for " + tenant
                || !ReferenceEquals(scope.ServiceProvider.GetRequiredService<IEventStore>(),
                    scope.ServiceProvider.GetRequiredKeyedService<IEventStore>("default")))
            {
                throw new InvalidOperationException("Keyed repository routing lost tenant or outer-store identity.");
            }
            var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
            var subscription = manager.CreateSubscription("routing-capability", new EventSubscriptionOptions
            {
                StartPosition = SubscriptionStartPosition.End,
                BufferSize = 1,
                PollingInterval = TimeSpan.FromMilliseconds(10),
            });
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await subscription.SubscribeAsync(id.ToString(), loaded.AggregateType, events =>
            {
                if (events.Count == 1 && events[0] is OrderRenamed renamed) { received.TrySetResult(renamed.Name); }
                else { received.TrySetException(new InvalidOperationException("Routed subscription lost typed delivery.")); }
                return Task.CompletedTask;
            }, CancellationToken.None);
            loaded.Rename("Subscribed " + tenant);
            await repository.SaveAsync(loaded, CancellationToken.None);
            if (await received.Task.WaitAsync(TimeSpan.FromSeconds(30)) != "Subscribed " + tenant)
            {
                throw new InvalidOperationException("Routed subscription delivered another tenant's event.");
            }
        }
    }

    // Development-only example of the public resolver seam. Each physical shard owns a separate store.
    private sealed class SampleShardResolver : ITenantStoreResolver<IEventStore>, IAsyncDisposable
    {
        private readonly ITenantShardMap _map;
        private readonly Dictionary<string, ServiceProvider> _stores;

        public SampleShardResolver(ITenantShardMap map, ITenantContext context)
        {
            _map = map;
            _stores = map.GetRegisteredShardIds().ToDictionary(id => id,
                _ => Program.CreateProvider(configureServices: services => services.AddSingleton(context)), StringComparer.Ordinal);
        }

        public IEventStore Resolve(string tenantId) => _stores[_map.GetShardInfo(tenantId).ShardId].GetRequiredKeyedService<IEventStore>("default");

        public async ValueTask DisposeAsync()
        {
            foreach (var provider in _stores.Values) { await provider.DisposeAsync(); }
        }
    }
}
