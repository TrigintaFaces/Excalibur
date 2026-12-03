// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.IO;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Sqlite;

[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Conformance")]
public sealed class SqliteBoundedStreamReaderShould : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bounded-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_path};Pooling=False";
    private SqliteEventStore Store() => new(ConnectionString, NullLogger<SqliteEventStore>.Instance,
        TestTenantContext.SingleTenantDefault, Options.Create(new TenantContextOptions()));

    [Fact]
    public async Task ReadBoundedContiguousRowsWithTenantAndGlobalPosition()
    {
        var store = Store();
        var events = Enumerable.Range(0, 5).Select(i => (IDomainEvent)new TestDomainEvent
        {
            AggregateId = "stream", Version = i, EventId = Guid.NewGuid().ToString(),
        }).ToArray();
        (await store.AppendAsync("stream", "type", events, -1, CancellationToken.None)).Success.ShouldBeTrue();
        var reader = ((IServiceProvider)store).GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
        var tenant = KeyedTenantPartition.FromContext(TestTenantContext.SingleTenantDefault);
        (await reader.GetHeadAsync(tenant, "stream", "type", CancellationToken.None)).ShouldBe(4);
        var page = await reader.LoadPageAsync(tenant, "stream", "type", 0, 2, CancellationToken.None);
        page.Select(row => row.Version).ShouldBe(new long[] { 1, 2 });
        page.ShouldAllBe(row => row.TenantId == tenant.TenantId && row.GlobalPosition > 0);
        (await reader.LoadPageAsync(tenant, "stream", "type", long.MaxValue, 2, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RefuseForeignTenantBeforeOpeningDatabase()
    {
        var reader = ((IServiceProvider)Store()).GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
        await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
            await reader.GetHeadAsync(KeyedTenantPartition.Scoped("foreign"), "stream", "type", CancellationToken.None));
        File.Exists(_path).ShouldBeFalse();
    }

    [Fact]
    public async Task RefuseUnprovisionedStoreWithoutCreatingSchema()
    {
        var reader = ((IServiceProvider)Store()).GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
        await Should.ThrowAsync<SqliteException>(async () =>
            await reader.GetHeadAsync(KeyedTenantPartition.FromContext(TestTenantContext.SingleTenantDefault),
                "stream", "type", CancellationToken.None));
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
        Convert.ToInt64(await command.ExecuteScalarAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task RejectGapsRatherThanSkippingMissingHistory()
    {
        var store = await SeedAsync();
        await ExecuteAsync("DELETE FROM Events WHERE Version=1");
        var reader = Reader(store);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await reader.LoadPageAsync(Tenant, "stream", "type", 0, 2, CancellationToken.None));
    }

    [Theory]
    [InlineData("Stream", "type")]
    [InlineData("stream ", "type")]
    [InlineData("stream", "Type")]
    [InlineData("stream", "type ")]
    public async Task PreserveOrdinalStreamIdentity(string id, string type)
    {
        var reader = Reader(await SeedAsync());
        (await reader.GetHeadAsync(Tenant, id, type, CancellationToken.None)).ShouldBe(-1);
        (await reader.LoadPageAsync(Tenant, id, type, -1, 2, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ObserveCommittedRowsWhileAnotherConnectionHasUncommittedChanges()
    {
        var reader = Reader(await SeedAsync());
        await using var writer = new SqliteConnection(ConnectionString);
        await writer.OpenAsync();
        await using var transaction = writer.BeginTransaction();
        await using var command = writer.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Events WHERE Version=2";
        await command.ExecuteNonQueryAsync();
        (await reader.GetHeadAsync(Tenant, "stream", "type", CancellationToken.None)).ShouldBe(2);
        (await reader.LoadPageAsync(Tenant, "stream", "type", -1, 3, CancellationToken.None)).Count.ShouldBe(3);
        await transaction.RollbackAsync();
        (await reader.GetHeadAsync(Tenant, "stream", "type", CancellationToken.None)).ShouldBe(2);
        await ExecuteAsync("DELETE FROM Events WHERE Version=2");
        (await reader.GetHeadAsync(Tenant, "stream", "type", CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task HonorCancellationBeforeOpeningDatabase()
    {
        var reader = Reader(Store());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await reader.GetHeadAsync(Tenant, "stream", "type", cancellation.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await reader.LoadPageAsync(Tenant, "stream", "type", -1, 2, cancellation.Token));
        File.Exists(_path).ShouldBeFalse();
    }

    [Fact]
    public async Task RefuseDirtySharedCacheReadsAndRecoverAfterRollback()
    {
        await SeedAsync();
        var shared = $"Data Source={_path};Cache=Shared;Pooling=True;Default Timeout=1";
        var unpooled = $"Data Source={_path};Cache=Shared;Pooling=False;Default Timeout=1";
        try
        {
            await using var writer = new SqliteConnection(unpooled);
            await writer.OpenAsync();
            await using var transaction = writer.BeginTransaction();
            await using var command = writer.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Events WHERE Version=2";
            await command.ExecuteNonQueryAsync();

            // Positive control: the same database really permits the dirty read when explicitly enabled.
            await using (var dirty = new SqliteConnection(shared))
            {
                await dirty.OpenAsync();
                await using var unsafeRead = dirty.CreateCommand();
                unsafeRead.CommandText = "PRAGMA read_uncommitted=1; SELECT MAX(Version) FROM Events";
                Convert.ToInt64(await unsafeRead.ExecuteScalarAsync()).ShouldBe(1);
            }

            var store = new SqliteEventStore(shared, NullLogger<SqliteEventStore>.Instance,
                TestTenantContext.SingleTenantDefault, Options.Create(new TenantContextOptions()));
            var reader = Reader(store);
            var error = await Should.ThrowAsync<SqliteException>(async () =>
                await reader.GetHeadAsync(Tenant, "stream", "type", CancellationToken.None));
            error.SqliteErrorCode.ShouldBe(6); // SQLITE_LOCKED: never return the uncommitted head.
            await transaction.RollbackAsync();
            (await reader.GetHeadAsync(Tenant, "stream", "type", CancellationToken.None)).ShouldBe(2);
        }
        finally
        {
            using var pool = new SqliteConnection(shared);
            SqliteConnection.ClearPool(pool);
        }
    }

    [Theory]
    [InlineData("file:events.db?immutable=1")]
    [InlineData("file:events.db?nolock=1")]
    public void DeclineUriProfilesThatCanDisableLiveReadGuarantees(string source)
    {
        var store = new SqliteEventStore(new SqliteConnectionStringBuilder { DataSource = source }.ToString(),
            NullLogger<SqliteEventStore>.Instance, TestTenantContext.SingleTenantDefault, Options.Create(new TenantContextOptions()));
        ((IServiceProvider)store).GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    private static KeyedTenantPartition Tenant => KeyedTenantPartition.FromContext(TestTenantContext.SingleTenantDefault);

    [Fact]
    public async Task ObserveCancellationDuringAuthorizationEvenForExhaustedCursor()
    {
        using var cancellation = new CancellationTokenSource();
        var context = new CancellingTenant(cancellation);
        var store = new SqliteEventStore(ConnectionString, NullLogger<SqliteEventStore>.Instance,
            context, Options.Create(new TenantContextOptions()));
        var reader = Reader(store);
        context.Enabled = true;
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await reader.LoadPageAsync(Tenant, "stream", "type", long.MaxValue, 1, cancellation.Token));
        File.Exists(_path).ShouldBeFalse();
    }

    private sealed class CancellingTenant(CancellationTokenSource cancellation) : ITenantContext
    {
        public bool Enabled { get; set; }
        public bool HasTenant => true;
        public string TenantId
        {
            get
            {
                if (Enabled) { cancellation.Cancel(); }
                return TenantDefaults.DefaultTenantId;
            }
        }
    }

    private static IEventStoreStreamReader Reader(SqliteEventStore store) =>
        ((IServiceProvider)store).GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>()!;

    private async Task<SqliteEventStore> SeedAsync()
    {
        var store = Store();
        var events = Enumerable.Range(0, 3).Select(i => (IDomainEvent)new TestDomainEvent
        {
            AggregateId = "stream", Version = i, EventId = Guid.NewGuid().ToString(),
        }).ToArray();
        (await store.AppendAsync("stream", "type", events, -1, CancellationToken.None)).Success.ShouldBeTrue();
        return store;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Only fixed test-owned statements call this helper.
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + "-wal");
        File.Delete(_path + "-shm");
    }
}
