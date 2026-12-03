// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Sharding;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Sharding;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class TenantShardMapRegistrationShould
{
    [Fact]
    public void PreserveExactTenantAndPhysicalShardIdentityThroughPublicRegistration()
    {
        var services = new ServiceCollection();
        services.AddInMemoryTenantShardMap(Shards(), Mappings());
        using var provider = services.BuildServiceProvider();
        var map = provider.GetRequiredService<ITenantShardMap>();
        map.GetShardInfo("tenant").ConnectionString.ShouldBe("database-one");
        map.GetShardInfo("Tenant").ConnectionString.ShouldBe("database-two");
        map.GetShardInfo("tenant ").ConnectionString.ShouldBe("database-three");
        map.GetShardById("a").ConnectionString.ShouldBe("database-one");
        map.GetShardById("A").ConnectionString.ShouldBe("database-two");
        map.GetShardById("a ").ConnectionString.ShouldBe("database-three");
        Should.Throw<TenantShardNotFoundException>(() => map.GetShardInfo("TENANT"));
        Should.Throw<KeyNotFoundException>(() => map.GetShardById("unknown"));
        provider.GetRequiredService<ITenantShardMap>().ShouldBeSameAs(map);
    }

    [Fact]
    public void SnapshotCallerDictionariesBeforeContainerResolution()
    {
        var services = new ServiceCollection();
        var shards = Shards();
        var mappings = Mappings();
        services.AddInMemoryTenantShardMap(shards, mappings);
        shards.Clear();
        mappings.Clear();
        using var provider = services.BuildServiceProvider();
        var map = provider.GetRequiredService<ITenantShardMap>();
        map.GetRegisteredShardIds().Count.ShouldBe(3);
        map.GetShardInfo("tenant").ShardId.ShouldBe("a");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAtHostStartupAndUseTheSharedDefaultOptions(bool enableFirst)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateScopes = true, ValidateOnBuild = true,
        }));
        var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
        var context = A.Fake<ITenantContext>();
        string? currentTenant = null;
        A.CallTo(() => context.TenantId).ReturnsLazily(() => currentTenant);
        A.CallTo(() => context.HasTenant).ReturnsLazily(() => currentTenant is not null);
        builder.Services.AddSingleton(resolver);
        builder.Services.AddSingleton(context);

        // DECLARE MULTI-TENANT MODE, because that is what this fixture actually exercises: it varies
        // currentTenant and routes "tenant" and "Tenant" to different shards. A resolving ITenantContext
        // left in single-tenant mode (RequireTenant false) is the arrangement
        // TenantContextConsistencyValidator refuses at start-up -- it applies the single-tenant schema
        // while routing several tenants through the same keyed rows. The fixture evaded that guard only
        // because nothing in this composition registered it; the event-sourcing builder now does, as
        // AddOutbox and AddInbox already did.
        builder.Services.Configure<TenantContextOptions>(static o => o.RequireTenant = true);
        builder.Services.AddSingleton(A.Fake<IEventSerializer>());
        if (enableFirst) { Enable(builder.Services); }
        builder.Services.AddInMemoryTenantShardMap(Shards(), Mappings());
        if (!enableFirst) { Enable(builder.Services); }
        using var host = builder.Build();
        await host.StartAsync();
        A.CallTo(() => context.TenantId).MustNotHaveHappened();
        var map = host.Services.GetRequiredService<ITenantShardMap>();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventStore>().ShouldBeSameAs(
            host.Services.GetRequiredKeyedService<IEventStore>("default"));
        host.Services.GetRequiredKeyedService<IEventStore>("default").ShouldBeSameAs(
            host.Services.GetRequiredService<TenantRoutingEventStore>());
        foreach (var tenant in new[] { "tenant", "Tenant" })
        {
            currentTenant = tenant;
            var physicalStore = A.Fake<IEventStore>();
            IReadOnlyList<StoredEvent> rows = [new StoredEvent(map.GetShardInfo(tenant).ShardId, "id", "Order", "Event", [], null, 0, DateTimeOffset.UtcNow)];
            A.CallTo(() => resolver.Resolve(tenant)).Returns(physicalStore);
            A.CallTo(() => physicalStore.LoadAsync("id", "Order", CancellationToken.None)).Returns(rows);
            var routed = host.Services.GetRequiredKeyedService<IEventStore>("default");
            (await routed.LoadAsync("id", "Order", CancellationToken.None)).ShouldBeSameAs(rows);
            A.CallTo(() => physicalStore.LoadAsync("id", "Order", CancellationToken.None)).MustHaveHappenedOnceExactly();
        }
        var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
        var subscription = manager.CreateSubscription("unsupported", new EventSubscriptionOptions());
        await Should.ThrowAsync<NotSupportedException>(() => subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None));
        map.GetShardInfo("unknown").ShardId.ShouldBe("A");
        host.Services.GetRequiredService<IOptions<ShardMapOptions>>().Value.DefaultShardId.ShouldBe("A");
        Should.Throw<KeyNotFoundException>(() => map.GetShardById("unknown"));
        await host.StopAsync();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("a  ")]
    public async Task RefuseInvalidDefaultAtActualHostStartup(string defaultShard)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddInMemoryTenantShardMap(Shards(), Mappings(), options => options.DefaultShardId = defaultShard);
        using var host = builder.Build();
        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public void RefuseMismatchedShardDictionaryKey()
    {
        var services = new ServiceCollection();
        services.AddInMemoryTenantShardMap(new Dictionary<string, ShardInfo> { ["a"] = new("A", "database") }, new Dictionary<string, string>());
        using var provider = services.BuildServiceProvider();
        Should.Throw<ArgumentException>(() => provider.GetRequiredService<ITenantShardMap>());
    }

    [Fact]
    public void RefuseMissingMappedShard()
    {
        var services = new ServiceCollection();
        services.AddInMemoryTenantShardMap(Shards(), new Dictionary<string, string> { ["tenant"] = "missing" });
        using var provider = services.BuildServiceProvider();
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<ITenantShardMap>());
    }

    [Fact]
    public void PreserveCustomMapAndRegisterTheBuiltInOnlyOnce()
    {
        var services = new ServiceCollection();
        var custom = A.Fake<ITenantShardMap>();
        services.AddSingleton(custom);
        services.AddInMemoryTenantShardMap(Shards(), Mappings());
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITenantShardMap>().ShouldBeSameAs(custom);
        var builtIn = new ServiceCollection();
        builtIn.AddInMemoryTenantShardMap(Shards(), Mappings());
        builtIn.AddInMemoryTenantShardMap(Shards(), Mappings());
        builtIn.Count(item => item.ServiceType == typeof(ITenantShardMap)).ShouldBe(1);
    }

    [Fact]
    public void ReplaceRawDefaultOnceAndPreserveRoutingDescriptorsOnRepeatedEnable()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton("default", A.Fake<IEventStore>());
        Enable(services);
        var first = services.Where(item => item.ServiceType == typeof(IEventStore)).ToArray();
        Enable(services);
        var second = services.Where(item => item.ServiceType == typeof(IEventStore)).ToArray();
        second.Length.ShouldBe(first.Length);
        for (var i = 0; i < first.Length; i++) { second[i].ShouldBeSameAs(first[i]); }
        first.Count(item => item.IsKeyedService && Equals(item.ServiceKey, "default")).ShouldBe(1);
        first.Single(item => item.IsKeyedService && Equals(item.ServiceKey, "default")).Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public async Task RejectEmptyMapAtHostStartup()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddInMemoryTenantShardMap(new Dictionary<string, ShardInfo>(), new Dictionary<string, string>());
        using var host = builder.Build();
        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    private static void Enable(IServiceCollection services) =>
        services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
            es.EnableTenantSharding(options => options.DefaultShardId = "A").AddSubscriptions()));

    private static Dictionary<string, ShardInfo> Shards() => new(StringComparer.Ordinal)
    {
        ["a"] = new("a", "database-one"),
        ["A"] = new("A", "database-two"),
        ["a "] = new("a ", "database-three"),
    };

    private static Dictionary<string, string> Mappings() => new(StringComparer.Ordinal)
    {
        ["tenant"] = "a", ["Tenant"] = "A", ["tenant "] = "a ",
    };
}
