// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(SqlServerBoundedReaderCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Contract")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerBoundedStreamReaderShould(SqlServerEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReadBoundedContiguousPagesAndRetainErasureMarkers(int size)
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database.ConnectionString);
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
        var store = Store(database.ConnectionString);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", Enumerable.Range(0, 3).Select(i => new TestDomainEvent { AggregateId = "s", Version = i }), -1, CancellationToken.None)).Success.ShouldBeTrue();
        foreach (var type in new[] { "order", "Ordér", "Order " })
        {
            (await reader.GetHeadAsync(tenant, "s", type, CancellationToken.None)).ShouldBe(-1);
            (await reader.LoadPageAsync(tenant, "s", type, -1, 2, CancellationToken.None)).ShouldBeEmpty();
        }
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var corrupt = new SqlCommand("DELETE FROM dbo.EventStoreEvents WHERE Version = 1", connection);
        await corrupt.ExecuteNonQueryAsync();
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.LoadPageAsync(tenant, "s", "Order", -1, 3, CancellationToken.None));
    }

    [Fact]
    public async Task RejectUnauthorizedInvalidAndCancelledCalls()
    {
        await using var database = await CreateDatabaseAsync();
        var reader = Reader(Store(database.ConnectionString));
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
        var store = Store(database.ConnectionString);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        using var ambient = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.Serializable }, TransactionScopeAsyncFlowOption.Enabled);
        (await reader.GetHeadAsync(tenant, "s", "Order", CancellationToken.None)).ShouldBe(0);
        (await reader.LoadPageAsync(tenant, "s", "Order", -1, 1, CancellationToken.None)).Count.ShouldBe(1);
        Transaction.Current.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task WaitForUncommittedWriterAndObserveOnlyItsFinalState(bool rcsi, bool commit, bool cancel)
    {
        await using var database = await CreateDatabaseAsync();
        await ConfigureDatabaseAsync(database.ConnectionString, rcsi ? "SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE" : "SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE");
        var store = Store(database.ConnectionString);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await using var writer = new SqlConnection(database.ConnectionString);
        await writer.OpenAsync();
        await using var getSession = new SqlCommand("SELECT @@SPID", writer);
        var session = Convert.ToInt32(await getSession.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        await using var transaction = writer.BeginTransaction();
        await using var update = new SqlCommand("UPDATE dbo.EventStoreEvents SET EventData = 0x010203 WHERE Version = 0", writer, transaction);
        await update.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pending = reader.LoadPageAsync(tenant, "s", "Order", -1, 1, deadline.Token).AsTask();
        try
        {
            await using var observer = new SqlConnection(database.ConnectionString);
            await observer.OpenAsync();
            await using var blocked = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @session AND database_id = DB_ID()", observer);
            blocked.Parameters.AddWithValue("session", session);
            while ((int)(await blocked.ExecuteScalarAsync(deadline.Token))! == 0)
            {
                pending.IsCompleted.ShouldBeFalse("the reader must not return an older RCSI version or dirty payload");
                await Task.Delay(20, deadline.Token);
            }
            if (cancel)
            {
                deadline.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(async () => await pending);
                await transaction.RollbackAsync();
                return;
            }
            if (commit) { await transaction.CommitAsync(); }
            else { await transaction.RollbackAsync(); }
            var page = await pending;
            page.Count.ShouldBe(1);
            page[0].EventData!.SequenceEqual(new byte[] { 1, 2, 3 }).ShouldBe(commit);
        }
        finally
        {
            deadline.Cancel();
        }
    }

    [Fact]
    public async Task SuppressStaleSnapshotAndRejectReadOnlyEvenForAbsence()
    {
        await using var database = await CreateDatabaseAsync();
        await ConfigureDatabaseAsync(database.ConnectionString, "SET ALLOW_SNAPSHOT_ISOLATION ON");
        var store = Store(database.ConnectionString);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        using (var ambient = new TransactionScope(TransactionScopeOption.RequiresNew,
            new TransactionOptions { IsolationLevel = IsolationLevel.Snapshot }, TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var stale = new SqlConnection(database.ConnectionString);
            await stale.OpenAsync();
            await using var query = new SqlCommand("SELECT EventType FROM dbo.EventStoreEvents WHERE Version = 0", stale);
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
        }
        await ConfigureDatabaseAsync(database.ConnectionString, "SET READ_ONLY WITH ROLLBACK IMMEDIATE");
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.GetHeadAsync(tenant, "absent", "Order", CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.LoadPageAsync(tenant, "s", "Order", long.MaxValue, 1, CancellationToken.None));
    }

    [Fact]
    public async Task BindAuthorizedTenantBeforeFactoryAndRejectBorrowedConnections()
    {
        await using var database = await CreateDatabaseAsync();
        // A padded tenant can no longer be authored, so the authorized tenant is "a" and the context is mutated to
        // "b" inside the factory. The "a" / "a " pair is kept at the storage layer: a same-stream row is planted
        // under "a " with the raw client, and the bound "a" page must not include it.
        var context = new MutableTenant { TenantId = "staging-" + Guid.NewGuid().ToString("N") };
        var store = new SqlServerEventStore(database.ConnectionString, NullLogger<SqlServerEventStore>.Instance, context);
        (await store.AppendAsync("s ", "Order ", [new TestDomainEvent { AggregateId = "s " }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await RawPaddedTenant.RetagAsync(database.ConnectionString, "dbo.EventStoreEvents", context.TenantId, "a ")).ShouldBe(1);
        context.TenantId = "a";
        var tenant = KeyedTenantPartition.FromContext(context);
        (await store.AppendAsync("s ", "Order ", [new TestDomainEvent { AggregateId = "s " }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var reader = SqlServerAuthoritativeEventReader.CreateConfined(() =>
        {
            Transaction.Current.ShouldBeNull();
            context.TenantId = "b";
            return new SqlConnection(database.ConnectionString);
        }, "dbo", "EventStoreEvents", context);
        (await reader.LoadPageAsync(tenant, "s ", "Order ", -1, 2, CancellationToken.None)).Count.ShouldBe(1,
            "the page is bound to \"a\" before the factory runs, and must not include the stored \"a \" row");
        (await RawPaddedTenant.CountAsync(database.ConnectionString, "dbo.EventStoreEvents", "a ")).ShouldBe(1);
        await Should.ThrowAsync<InvalidOperationException>(async () => await reader.GetHeadAsync(tenant, "s ", "Order ", CancellationToken.None));
        await using var borrowed = new SqlConnection(database.ConnectionString);
        await borrowed.OpenAsync();
        var borrowedReader = SqlServerAuthoritativeEventReader.CreateConfined(() => borrowed, "dbo", "EventStoreEvents", context);
        await Should.ThrowAsync<InvalidOperationException>(async () => await borrowedReader.GetHeadAsync(KeyedTenantPartition.FromContext(context), "s", "Order", CancellationToken.None));
        borrowed.State.ShouldBe(System.Data.ConnectionState.Open);
        new SqlServerEventStore(() => new SqlConnection(database.ConnectionString), NullLogger<SqlServerEventStore>.Instance, context)
            .GetService(typeof(IEventStoreStreamReader)).ShouldBeNull("an ordinary factory does not attest owned primary connections");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObserveHeadAndNextPageOnlyAfterInsertedRowCommitsOrRollsBack(bool commit)
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database.ConnectionString);
        var reader = Reader(store);
        var tenant = KeyedTenantPartition.FromContext(SingleTenantTestContext.Instance);
        (await store.AppendAsync("s", "Order", [new TestDomainEvent { AggregateId = "s" }], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await using var writer = new SqlConnection(database.ConnectionString);
        await writer.OpenAsync();
        await using var getSession = new SqlCommand("SELECT @@SPID", writer);
        var session = Convert.ToInt32(await getSession.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        await using var transaction = writer.BeginTransaction();
        // Controlled storage interleaving: valid next event plus its global counter, left uncommitted.
        await using var insert = new SqlCommand("""
            UPDATE dbo.EventStoreEventsPosition SET Value = 2 WHERE Id = 1;
            INSERT INTO dbo.EventStoreEvents
                (Position, EventId, BatchFirstPosition, BatchEventCount, AppendKind, AggregateId,
                 AggregateType, EventType, EventData, Metadata, Version, Timestamp, TenantId)
            SELECT 2, CONVERT(nvarchar(255), NEWID()), 2, 1, 0, AggregateId, AggregateType,
                   EventType, EventData, Metadata, 1, Timestamp, TenantId
            FROM dbo.EventStoreEvents WHERE Version = 0;
            """, writer, transaction);
        await insert.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var head = reader.GetHeadAsync(tenant, "s", "Order", deadline.Token).AsTask();
        var page = reader.LoadPageAsync(tenant, "s", "Order", 0, 1, deadline.Token).AsTask();
        try
        {
            await using var observer = new SqlConnection(database.ConnectionString);
            await observer.OpenAsync();
            await using var blocked = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND (blocking_session_id = @session OR blocking_session_id IN (SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @session AND database_id = DB_ID()))", observer);
            blocked.Parameters.AddWithValue("session", session);
            // Readers may queue behind each other on a range lock; count the observed
            // two-level wait chain rooted at our writer, not only its direct waiters.
            while ((int)(await blocked.ExecuteScalarAsync(deadline.Token))! < 2)
            {
                head.IsCompleted.ShouldBeFalse();
                page.IsCompleted.ShouldBeFalse();
                await Task.Delay(20, deadline.Token);
            }
            if (commit) { await transaction.CommitAsync(); }
            else { await transaction.RollbackAsync(); }
            (await head).ShouldBe(commit ? 1 : 0);
            (await page).Count.ShouldBe(commit ? 1 : 0);
        }
        finally { deadline.Cancel(); }
    }

    [Fact]
    public async Task BoundPayloadAllocationBeforeMaterialization()
    {
        await using var database = await CreateDatabaseAsync();
        var store = Store(database.ConnectionString);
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

    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => TenantId is not null;
    }

    private static async Task ConfigureDatabaseAsync(string connectionString, string option)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var name = builder.InitialCatalog;
        System.Text.RegularExpressions.Regex.IsMatch(name, "^StreamIdentity_[0-9a-f]{32}$").ShouldBeTrue();
        builder.InitialCatalog = "master";
        await using var admin = new SqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
#pragma warning disable CA2100 // Private helper: owned generated database name and fixed test option literals only.
        await using var command = new SqlCommand($"ALTER DATABASE [{name}] {option}", admin);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private Task<SqlServerIdentityTestDatabase> CreateDatabaseAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Bounded reader requires real SQL; never skip.");
        return SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
    }

    private static SqlServerEventStore Store(string connectionString) => new(connectionString,
        NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);

    private static IEventStoreStreamReader Reader(IEventStore store) =>
        store.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>()!;
}

// Allocation controls use a process-wide counter; exclude unrelated parallel test allocations.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerBoundedReaderCollection : ICollectionFixture<SqlServerEventStoreContainerFixture>
{
    public const string Name = "SqlServer bounded stream reader";
}
