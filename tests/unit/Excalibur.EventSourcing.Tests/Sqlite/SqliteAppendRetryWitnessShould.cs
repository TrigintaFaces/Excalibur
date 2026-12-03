// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Sqlite;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class SqliteAppendRetryWitnessShould : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sqlite-retry-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_path};Pooling=False";
    private SqliteEventStore Store(string tenant = "tenant") => new(ConnectionString,
        NullLogger<SqliteEventStore>.Instance, new Tenant(tenant), Options.Create(new TenantContextOptions()));
    private static IDomainEvent E(string id) => new RetryEvent(id);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectAmbientTransactionsBeforeWriting(bool empty)
    {
        var store = Store();
        using (var ambient = new System.Transactions.TransactionScope(
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await store.AppendAsync("stream", "Order", empty ? [] : [E("A")], -1, CancellationToken.None));
            File.Exists(_path).ShouldBeFalse();
        }

        (await store.LoadAsync("stream", "Order", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PreserveAcknowledgedCommitWhenLoggingThrows()
    {
        var logger = new ThrowingLogger();
        var store = new SqliteEventStore(ConnectionString, logger,
            new Tenant("tenant"), Options.Create(new TenantContextOptions()));
        var result = await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        logger.Calls.ShouldBe(1);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await Store().AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.FirstEventPosition.ShouldBe(result.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(result.LastEventPosition);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReportUnknownWhenCommitAcknowledgementIsLost(bool commitLanded, bool constraintFault)
    {
        var store = new SqliteEventStore(ConnectionString, NullLogger<SqliteEventStore>.Instance,
            new Tenant("tenant"), Options.Create(new TenantContextOptions()))
        {
            CommitTransactionAsync = async (transaction, token) =>
            {
                if (commitLanded)
                {
                    await transaction.CommitAsync(token);
                }

                if (constraintFault)
                {
                    throw new SqliteException("Injected lost commit response", 19);
                }

                throw new IOException("Injected lost commit response");
            },
        };

        var result = await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Unknown);
        var reopened = Store();
        (await reopened.LoadAsync("stream", "Order", CancellationToken.None)).Count.ShouldBe(commitLanded ? 2 : 0);
        var retry = await reopened.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(commitLanded ? AppendOutcome.AlreadyCommitted : AppendOutcome.Committed);
        (await reopened.LoadAsync("stream", "Order", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Theory]
    [InlineData("C", "B")]
    [InlineData("A", "C")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        var store = Store();
        (await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        IDomainEvent[] attempted = second is null ? [E(first)] : [E(first), E(second)];
        var retry = await store.AppendAsync("stream", "Order", attempted, -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync("stream", "Order", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task PreserveOriginalReceiptAfterLaterAppendsAndReopening()
    {
        var store = Store();
        var committed = await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        (await store.AppendAsync("stream", "Order", [E("C")], 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await Store().AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(committed.NextExpectedVersion);
        retry.FirstEventPosition.ShouldBe(committed.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(committed.LastEventPosition);
    }

    [Fact]
    public async Task RejectCombiningIndependentAppends()
    {
        var store = Store();
        (await store.AppendAsync("stream", "Order", [E("A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync("stream", "Order", [E("B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Theory]
    [InlineData("other", "Order", "tenant")]
    [InlineData("stream", "Other", "tenant")]
    public async Task RejectForeignScopeEvidence(string stream, string type, string tenant)
    {
        (await Store().AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await Store(tenant).AppendAsync(stream, type, [E("A"), E("B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task RejectAStoredPaddedTenantsRowsAsForeignScopeEvidence()
    {
        // A padded tenant can no longer be authored, so the padded rows are planted as stored data.
        (await Store().AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var plant = connection.CreateCommand();
        plant.CommandText = "UPDATE Events SET TenantId = 'tenant ' WHERE TenantId = 'tenant';";
        (await plant.ExecuteNonQueryAsync()).ShouldBe(2);
        (await Store().AppendAsync("stream", "Order", [E("A"), E("B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await Store().LoadAsync("stream", "Order", CancellationToken.None)).ShouldBeEmpty();
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Events WHERE TenantId = 'tenant ';";
        (await count.ExecuteScalarAsync()).ShouldBe(2L);
        (await Store().AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        count.CommandText = "SELECT COUNT(*) FROM Events;";
        (await count.ExecuteScalarAsync()).ShouldBe(4L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectMatchingHeadOverlapBeforeAnyCallback(bool transactional)
    {
        var store = Store();
        (await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var callbacks = 0;
        var result = transactional
            ? await store.AppendWithProjectionsAsync("stream", "Order", [E("C"), E("B")], 1,
                (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None)
            : await store.AppendAsync("stream", "Order", [E("C"), E("B")], 1, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Failed);
        callbacks.ShouldBe(0);
        (await store.LoadAsync("stream", "Order", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task KeepTransactionalRetryUncertainWhenCallerCollectionEmpties()
    {
        var store = Store();
        (await store.AppendWithProjectionsAsync("stream", "Order", [E("A"), E("B")], -1,
            (_, _) => ValueTask.CompletedTask, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var callbacks = 0;
        var events = new EmptyAfterEnumeration([E("A"), E("B")]);
        var result = await store.AppendWithProjectionsAsync("stream", "Order", events, -1,
            (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
        events.Count.ShouldBe(0);
        result.Outcome.ShouldBe(AppendOutcome.Unknown);
        callbacks.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveUnknownLegacyWitnessesAndRejectDuplicateLegacyIdentity(bool duplicate)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE Events (GlobalPosition INTEGER PRIMARY KEY, EventId TEXT NOT NULL,
                AggregateId TEXT NOT NULL, AggregateType TEXT NOT NULL, EventType TEXT NOT NULL,
                EventData BLOB, Metadata BLOB, Version INTEGER NOT NULL, Timestamp TEXT NOT NULL,
                TenantId TEXT NOT NULL, BatchFirstPosition INTEGER,
                UNIQUE(AggregateId, AggregateType, Version, TenantId));
            INSERT INTO Events VALUES (1, 'A', 'stream', 'Order', 'Sqlite.RetryWitness.Event', X'7B7D', NULL, 0,
                '2026-01-01T00:00:00Z', 'tenant', NULL);
            """;
        _ = await create.ExecuteNonQueryAsync();
        if (duplicate)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Events SELECT 2, EventId, AggregateId, AggregateType, EventType, EventData, Metadata, 1, Timestamp, TenantId, NULL FROM Events;";
            _ = await insert.ExecuteNonQueryAsync();
            await Should.ThrowAsync<SqliteException>(async () => await Store().LoadAsync("stream", "Order", CancellationToken.None));
            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Events;";
            (await count.ExecuteScalarAsync()).ShouldBe(2L);
            return;
        }
        var store = Store();
        (await store.AppendAsync("stream", "Order", [E("A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.AppendAsync("stream", "Order", [E("B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync("stream", "Order", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task AdmitTheSameEventIdInDistinctTenants()
    {
        (await Store("first").AppendAsync("stream", "Order", [E("A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await Store("second").AppendAsync("stream", "Order", [E("A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await Store("first").LoadAsync("stream", "Order", CancellationToken.None)).Count.ShouldBe(1);
        (await Store("second").LoadAsync("stream", "Order", CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task PreserveNullAndEmptyPayloadsInOrdinaryAndTransactionalReads()
    {
        var store = Store();
        (await store.AppendAsync("stream", "Order", [E("A"), E("B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Events SET EventData = NULL, Metadata = NULL WHERE EventId = 'A'; UPDATE Events SET EventData = X'', Metadata = X'' WHERE EventId = 'B';";
            _ = await command.ExecuteNonQueryAsync();
        }
        var ordinary = await store.LoadAsync("stream", "Order", CancellationToken.None);
        ordinary[0].EventData.ShouldBeNull();
        ordinary[0].Metadata.ShouldBeNull();
        ordinary[1].EventData.ShouldNotBeNull().ShouldBeEmpty();
        ordinary[1].Metadata.ShouldNotBeNull().ShouldBeEmpty();
        var callbacks = 0;
        var result = await store.AppendWithProjectionsAsync("stream", "Order", [E("C")], 1,
            (transaction, _) =>
            {
                callbacks++;
                transaction.History[0].EventData.ShouldBeNull();
                transaction.History[0].Metadata.ShouldBeNull();
                transaction.History[1].EventData.ShouldNotBeNull().ShouldBeEmpty();
                transaction.History[1].Metadata.ShouldNotBeNull().ShouldBeEmpty();
                return ValueTask.CompletedTask;
            }, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        callbacks.ShouldBe(1);
    }

    private sealed class EmptyAfterEnumeration(IDomainEvent[] events) : IReadOnlyList<IDomainEvent>
    {
        private bool _enumerated;
        public int Count => _enumerated ? 0 : events.Length;
        public IDomainEvent this[int index] => events[index];
        public IEnumerator<IDomainEvent> GetEnumerator()
        {
            foreach (var item in events) { yield return item; }
            _enumerated = true;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + "-wal");
        File.Delete(_path + "-shm");
    }

    private sealed record Tenant(string TenantId) : ITenantContext { public bool HasTenant => true; }

    private sealed class ThrowingLogger : ILogger<SqliteEventStore>
    {
        public int Calls { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Calls++;
            throw new IOException("Injected logging failure after commit acknowledgement");
        }
    }

    [MessageName("Sqlite.RetryWitness.Event")]
    private sealed record RetryEvent(string EventId) : IDomainEvent
    {
        public string AggregateId => "stream";
        public long Version => 0;
        public DateTimeOffset OccurredAt { get; } = DateTimeOffset.UtcNow;
        public IDictionary<string, object>? Metadata => null;
    }
}
