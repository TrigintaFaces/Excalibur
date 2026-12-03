// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;
using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(SqlServerBoundedReaderCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Contract")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerRoutedStreamReaderShould(SqlServerEventStoreContainerFixture fixture)
{
    [Fact]
    public async Task ReadAndSubscribeThroughPublicRoutingAcrossDistinctPrimaryDatabases()
    {
        fixture.DockerAvailable.ShouldBeTrue("Requires real SQL Server; never skip.");
        await using var first = await SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
        await using var second = await SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
        await using var provider = CreateProvider(first.ConnectionString, second.ConnectionString);
        var expectedIds = new Dictionary<string, string[]>(StringComparer.Ordinal);
        IEventStoreStreamReader? retained = null;
        // The pair differs ordinally by case only. A trailing-space sibling ("Tenant ") can no longer be a caller:
        // the ambient scope refuses it before any store or shard is resolved.
        _ = Should.Throw<ArgumentException>(() => TenantContextHolder.BeginScope("Tenant "));
        foreach (var tenantId in new[] { "tenant", "Tenant" })
        {
            using var tenantScope = TenantContextHolder.BeginScope(tenantId);
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredKeyedService<IEventStore>("default");
            store.ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<IEventStore>());
            var partition = KeyedTenantPartition.FromContext(provider.GetRequiredService<ITenantContext>());
            var reader = store.GetService(typeof(IEventStoreStreamReader)).ShouldNotBeNull().ShouldBeAssignableTo<IEventStoreStreamReader>()!;
            (await reader.GetHeadAsync(partition, "same-stream", "Order", CancellationToken.None)).ShouldBe(-1);
            if (retained is not null)
            {
                await Should.ThrowAsync<InvalidOperationException>(async () =>
                    await retained.GetHeadAsync(partition, "same-stream", "Order", CancellationToken.None));
            }
            retained = reader;
            var original = new TestDomainEvent { AggregateId = "same-stream", Data = tenantId };
            (await store.AppendAsync("same-stream", "Order", [original], -1, CancellationToken.None)).Success.ShouldBeTrue();
            (await reader.GetHeadAsync(partition, "same-stream", "Order", CancellationToken.None)).ShouldBe(0);
            var page = await reader.LoadPageAsync(partition, "same-stream", "Order", -1, 1, CancellationToken.None);
            page.Count.ShouldBe(1);
            page[0].EventId.ShouldBe(original.EventId);
            page[0].TenantId.ShouldBe(tenantId);
            (await reader.LoadPageAsync(partition, "same-stream", "Order", 0, 1, CancellationToken.None)).ShouldBeEmpty();

            var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
            var subscription = manager.CreateSubscription("routed", new EventSubscriptionOptions
            {
                StartPosition = SubscriptionStartPosition.End,
                BufferSize = 1,
                PollingInterval = TimeSpan.FromMilliseconds(10),
            });
            var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await subscription.SubscribeAsync("same-stream", "Order", events =>
            {
                if (events.Count == 1 && events[0] is TestDomainEvent item) { delivered.TrySetResult(item.Data); }
                else { delivered.TrySetException(new InvalidOperationException("Lost typed single-row delivery.")); }
                return Task.CompletedTask;
            }, CancellationToken.None);
            var live = new TestDomainEvent { AggregateId = "same-stream", Version = 1, Data = "live-" + tenantId };
            (await store.AppendAsync("same-stream", "Order", [live],
                0, CancellationToken.None)).Success.ShouldBeTrue();
            (await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe("live-" + tenantId);
            expectedIds.Add(tenantId, [original.EventId, live.EventId]);
        }
        // A broken resolver that puts both tenants in the first database still passes tenant-filtered
        // reads. Inspect the two physical stores independently to prove actual database routing.
        await VerifyPhysicalDatabaseAsync(first.ConnectionString, "tenant", expectedIds["tenant"]);
        await VerifyPhysicalDatabaseAsync(second.ConnectionString, "Tenant", expectedIds["Tenant"]);
    }

    [Fact]
    public async Task RefuseReadOnlyShardEvenWhenTheRequestedStreamIsAbsent()
    {
        fixture.DockerAvailable.ShouldBeTrue("Requires real SQL Server; never skip.");
        await using var database = await SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
        await using var provider = CreateProvider(database.ConnectionString, database.ConnectionString);
        using var tenantScope = TenantContextHolder.BeginScope("tenant");
        var store = provider.GetRequiredKeyedService<IEventStore>("default");
        var partition = KeyedTenantPartition.FromContext(provider.GetRequiredService<ITenantContext>());
        var reader = store.GetService(typeof(IEventStoreStreamReader)).ShouldNotBeNull().ShouldBeAssignableTo<IEventStoreStreamReader>()!;
        (await reader.GetHeadAsync(partition, "absent", "Order", CancellationToken.None)).ShouldBe(-1);
        var connection = new SqlConnectionStringBuilder(database.ConnectionString);
        var name = connection.InitialCatalog;
        System.Text.RegularExpressions.Regex.IsMatch(name, "^StreamIdentity_[0-9a-f]{32}$").ShouldBeTrue();
        connection.InitialCatalog = "master";
        await using var admin = new SqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
#pragma warning disable CA2100 // Owned generated database identifier validated immediately above; fixed option.
        await using var command = new SqlCommand($"ALTER DATABASE [{name}] SET READ_ONLY WITH ROLLBACK IMMEDIATE", admin);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await reader.GetHeadAsync(partition, "absent", "Order", CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await reader.LoadPageAsync(partition, "absent", "Order", -1, 1, CancellationToken.None));
    }

    private static async Task VerifyPhysicalDatabaseAsync(string connectionString, string tenant, string[] expectedIds)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT TenantId, EventId FROM dbo.EventStoreEvents ORDER BY Version", connection);
        await using var rows = await command.ExecuteReaderAsync();
        var actualIds = new List<string>();
        while (await rows.ReadAsync())
        {
            rows.GetString(0).ShouldBe(tenant);
            actualIds.Add(rows.GetString(1));
        }
        actualIds.ShouldBe(expectedIds);
    }

    private static ServiceProvider CreateProvider(string first, string second)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTenantContext();
        services.AddAotEventSerializer(RoutedStreamJson.Default);
        services.AddInMemoryTenantShardMap(new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
        {
            ["a"] = new("a", first, SchemaName: "dbo"),
            ["A"] = new("A", second, SchemaName: "dbo"),
        }, new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "a", ["Tenant"] = "A" });
        services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
        {
            es.UseSqlServer(sql => sql.ConnectionString(first));
            es.EnableTenantSharding(_ => { });
            es.UseSqlServerTenantEventStore();
            es.RegisterEventTypes<TestDomainEvent>();
            es.AddSubscriptions();
        }));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }
}

[JsonSerializable(typeof(TestDomainEvent))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class RoutedStreamJson : JsonSerializerContext;
