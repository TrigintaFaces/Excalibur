// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Npgsql;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(PostgresBoundedReaderCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Contract")]
[Trait("Database", "Postgres")]
public sealed class PostgresBoundedStreamReaderShould(PostgresEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReadBoundedContiguousPagesAndRetainErasureMarkers(int size)
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(-1);
        var events = Enumerable.Range(0, 7).Select(i => new TestDomainEvent { AggregateId = "s", Version = i, Data = new string('x', 4096) }).ToArray();
        (await store.AppendAsync("s", "Order", events, -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(6);
        long cursor = -1;
        var ids = new List<string>();
        while (cursor < 6)
        {
            var page = await reader.LoadPageAsync(tenant, "s", "Order", cursor, size, CancellationToken.None);
            page.Count.ShouldBe(Math.Min(size, (int)(6 - cursor)));
            page.Select(e => e.Version).ShouldBe(Enumerable.Range((int)cursor + 1, page.Count).Select(i => (long)i));
            ids.AddRange(page.Select(e => e.EventId));
            cursor = page[^1].Version;
        }
        ids.ShouldBe(events.Select(e => e.EventId));
        (await reader.LoadPageAsync(tenant, "s", "Order", long.MaxValue, size, CancellationToken.None)).ShouldBeEmpty();
        await store.EraseEventsAsync("s", "Order", Guid.NewGuid(), CancellationToken.None);
        var markers = await reader.LoadPageAsync(tenant, "s", "Order", -1, size, CancellationToken.None);
        markers.Count.ShouldBe(size);
        markers.ShouldAllBe(e => ErasedEventMarker.IsErased(e.EventType));
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(6);
    }

    [Fact]
    public async Task RefuseGapsAndKeepExactIdentity()
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", Enumerable.Range(0, 3).Select(i => new TestDomainEvent { AggregateId = "s", Version = i }), -1, CancellationToken.None)).Success.ShouldBeTrue();
        foreach (var type in new[] { "order", "Ordér", "Order " })
        {
            (await reader.GetHeadAsync(tenant, "s", type, CancellationToken.None)).ShouldBe(-1);
            (await reader.LoadPageAsync(tenant, "s", type, -1, 2, CancellationToken.None)).ShouldBeEmpty();
        }
        await using var connection = await database.OpenConnectionAsync();
        await using var corrupt = new NpgsqlCommand("DELETE FROM public.events WHERE version = 1", connection);
        await corrupt.ExecuteNonQueryAsync();
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.LoadPageAsync(tenant, "s", "Order", -1, 3, CancellationToken.None));
    }

    [Fact]
    public async Task RejectUnauthorizedInvalidAndCancelledCalls()
    {
        await using var database = await CreateDatabaseAsync();
        var reader = Reader(Store(database));
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.GetHeadAsync(KeyedTenantPartition.Untenanted, "s", "Order", CancellationToken.None));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await reader.LoadPageAsync(tenant, "s", "Order", -2, 1, CancellationToken.None));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await reader.LoadPageAsync(tenant, "s", "Order", -1, 0, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await reader.GetHeadAsync(tenant, "s", "Order", cancelled.Token));
    }

    [Fact]
    public async Task ObserveCommittedHistoryOutsideAnAmbientTransaction()
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        using var ambient = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.Serializable }, TransactionScopeAsyncFlowOption.Enabled);
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(0);
        (await reader.LoadPageAsync(tenant, "s", "Order", -1, 1, CancellationToken.None)).Count.ShouldBe(1);
        Transaction.Current.ShouldNotBeNull();
    }

    [Fact]
    public async Task ObserveErasureAndNewEventsOutsideAnOlderAmbientSnapshot()
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        using var ambient = new TransactionScope(TransactionScopeOption.RequiresNew,
            new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead }, TransactionScopeAsyncFlowOption.Enabled);
        var originalTransaction = Transaction.Current;
        await using var stale = await database.OpenConnectionAsync();
        await using var query = new NpgsqlCommand("SELECT event_type FROM public.events WHERE version = 0", stale);
        var oldType = await query.ExecuteScalarAsync();
        using (var outside = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            await store.EraseEventsAsync("s", "Order", Guid.NewGuid(), CancellationToken.None);
            (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s", Version = 1 }], 0, CancellationToken.None)).Success.ShouldBeTrue();
        }
        (await query.ExecuteScalarAsync()).ShouldBe(oldType);
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(1);
        var page = await reader.LoadPageAsync(tenant, "s", "Order", -1, 2, CancellationToken.None);
        page.Count.ShouldBe(2);
        page[0].EventType.ShouldBe(ErasedEventMarker.EventType);
        Transaction.Current.ShouldBeSameAs(originalTransaction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservePreviousCommittedSnapshotThenFreshInsertedState(bool commit)
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await using var writer = await database.OpenConnectionAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        // Controlled storage interleaving, preserving the counter and batch witness in the same transaction.
        await using var insert = new NpgsqlCommand("""
            UPDATE public.events_position SET value = 2 WHERE id = 1;
            INSERT INTO public.events
                (position, event_id, batch_first_position, batch_event_count, append_kind,
                 aggregate_id, aggregate_type, event_type, event_data, metadata, version, timestamp, tenant_id)
            SELECT 2, @id, 2, 1, 0, aggregate_id, aggregate_type, event_type, event_data,
                   metadata, 1, timestamp, tenant_id FROM public.events WHERE version = 0;
            """, writer, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid().ToString());
        await insert.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await reader.GetHeadAsync(tenant, "s", "Order", deadline.Token)).ShouldBe(0);
        (await reader.LoadPageAsync(tenant, "s", "Order", 0, 1, deadline.Token)).ShouldBeEmpty();
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        (await reader.GetHeadAsync(tenant, "s", "Order", deadline.Token)).ShouldBe(commit ? 1 : 0);
        (await reader.LoadPageAsync(tenant, "s", "Order", 0, 1, deadline.Token)).Count.ShouldBe(commit ? 1 : 0);
    }

    [Fact]
    public async Task BindExactTenantAndStreamDespiteContextMutation()
    {
        await using var database = await CreateDatabaseAsync();
        // A padded tenant can no longer be authored: the bound tenant is "a", the context is mutated to "b" during
        // the read, and an "a " neighbour on the same stream is planted with the raw client (written under a
        // staging tenant, then re-tagged). The bound "a" read must neither follow the mutation nor include it.
        var staging = "staging-" + Guid.NewGuid().ToString("N");
        var context = new ChangingTenant { Value = staging };
        var store = new PostgresEventStore(database, NullLogger<PostgresEventStore>.Instance, context);
        (await store.AppendAsync("s ", "Order ", [new TestDomainEvent { AggregateId = "s " }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await using (var retag = database.CreateCommand("UPDATE public.events SET tenant_id = 'a ' WHERE tenant_id = $1"))
        {
            retag.Parameters.AddWithValue(staging);
            (await retag.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        context.Value = "a";
        (await store.AppendAsync("s ", "Order ", [new TestDomainEvent { AggregateId = "s " }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var tenant = KeyedTenantPartition.FromContext(context);
        var reader = Reader(store);
        context.MutateTo = "b";
        context.MutateOnRead = true;
        (await reader.LoadPageAsync(tenant, "s ", "Order ", -1, 2, CancellationToken.None)).Count.ShouldBe(1);
        context.Value.ShouldBe("b");
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.GetHeadAsync(tenant, "s ", "Order ", CancellationToken.None));
        await using (var count = database.CreateCommand("SELECT COUNT(*) FROM public.events WHERE tenant_id = 'a '"))
        {
            Convert.ToInt64(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1L);
        }

        context.Value = "a";
        (await reader.GetHeadAsync(tenant, "s ", "Order ", CancellationToken.None)).ShouldBe(0);
        (await reader.LoadPageAsync(tenant, "s", "Order ", -1, 1, CancellationToken.None)).ShouldBeEmpty();
        (await reader.LoadPageAsync(tenant, "s ", "Order", -1, 1, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BoundPayloadAllocationBeforeMaterialization()
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        var payload = new string('x', 128 * 1024);
        var events = Enumerable.Range(0, 64).Select(i => new TestDomainEvent { AggregateId = "s", Version = i, Data = payload }).ToArray();
        (await store.AppendAsync("s", "Order", events, -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await reader.LoadPageAsync(tenant, "s", "Order", -1, 1, CancellationToken.None)).Count.ShouldBe(1);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var page = await reader.LoadPageAsync(tenant, "s", "Order", -1, 1, CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        page.Count.ShouldBe(1);
        page[0].EventData!.Length.ShouldBeGreaterThan(128 * 1024);
        allocated.ShouldBeLessThan(4L * 1024 * 1024, "one-row paging must not materialize the eight-megabyte stream");
    }

    private sealed class ChangingTenant : ITenantContext
    {
        internal string Value { get; set; } = "a";
        internal bool MutateOnRead { get; set; }
        internal string MutateTo { get; set; } = "a";
        public string? TenantId
        {
            get
            {
                var captured = Value;
                if (MutateOnRead) { Value = MutateTo; MutateOnRead = false; }
                return captured;
            }
        }
        public bool HasTenant => true;
    }

    private async Task<NpgsqlDataSource> CreateDatabaseAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Bounded reader requires real PostgreSQL; never skip.");
        await fixture.EnsureInitializedAsync();
        await fixture.CleanupTableAsync();
        return NpgsqlDataSource.Create(fixture.ConnectionString);
    }

    private static PostgresEventStore Store(NpgsqlDataSource source) => new(source,
        NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);

    private static IEventStoreStreamReader Reader(IEventStore store) =>
        store.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>()!;
}

// Allocation controls use a process-wide counter; exclude unrelated parallel test allocations.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgresBoundedReaderCollection : ICollectionFixture<PostgresEventStoreContainerFixture>
{
    public const string Name = "Postgres bounded stream reader";
}
