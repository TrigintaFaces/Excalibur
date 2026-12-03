// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Npgsql;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
public sealed class PostgresAppendRetryWitnessShould(PostgresEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("C", "B", false)]
    [InlineData("A", "C", false)]
    [InlineData("B", "A", false)]
    [InlineData("A", null, false)]
    [InlineData("B", null, false)]
    [InlineData("C", "B", true)]
    [InlineData("A", "C", true)]
    [InlineData("B", "A", true)]
    [InlineData("A", null, true)]
    [InlineData("B", null, true)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second, bool staging)
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await AppendAsync(store, stream, [E(stream, "A"), E(stream, "B")], -1, staging)).Outcome.ShouldBe(AppendOutcome.Committed);
        IDomainEvent[] requested = second is null ? [E(stream, first)] : [E(stream, first), E(stream, second)];
        (await AppendAsync(store, stream, requested, -1, staging)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "RetryWitness", CancellationToken.None)).Select(e => e.EventId)
            .ShouldBe([stream + "-A", stream + "-B"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveExactOriginalReceiptAfterLaterAppend(bool staging)
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        var original = await AppendAsync(store, stream, [E(stream, "A"), E(stream, "B")], -1, staging);
        original.Outcome.ShouldBe(AppendOutcome.Committed);
        (await AppendAsync(store, stream, [E(stream, "C")], 1, staging)).Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await AppendAsync(store, stream, [E(stream, "A"), E(stream, "B")], -1, staging);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.FirstEventPosition.ShouldBe(original.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(original.LastEventPosition);
        retry.NextExpectedVersion.ShouldBe(original.NextExpectedVersion);
    }

    [Fact]
    public async Task RejectCombiningIndependentCommits()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await AppendAsync(store, stream, [E(stream, "A")], -1, false)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await AppendAsync(store, stream, [E(stream, "B")], 0, false)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await AppendAsync(store, stream, [E(stream, "A"), E(stream, "B")], -1, false)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task RejectAnotherStreamsEvidence()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await AppendAsync(store, stream, [E(stream, "A"), E(stream, "B")], -1, false)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await AppendAsync(store, stream + "-other", [E(stream, "A"), E(stream, "B")], 0, false)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task PreserveOneWitnessAcrossMultipleInsertChunks()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        var events = Enumerable.Range(0, 600).Select(i => E(stream, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        var committed = await AppendAsync(store, stream, events, -1, false);
        committed.Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await AppendAsync(store, stream, events, -1, false);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.FirstEventPosition.ShouldBe(committed.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(committed.LastEventPosition);
        (await AppendAsync(store, stream, events[..256], -1, false)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task RejectObservedIdentityBeforeStagingAndSeparateAppendKinds()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await AppendAsync(store, stream, [E(stream, "A")], -1, false)).Outcome.ShouldBe(AppendOutcome.Committed);
        var callbacks = 0;
        var result = await store.AppendWithOutboxStagingAsync(stream, "RetryWitness", [E(stream, "A")], 0,
            (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Failed);
        callbacks.ShouldBe(0);
        (await AppendAsync(store, stream, [E(stream, "A")], -1, true)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Role identifier is the fixed retry_ prefix plus an internally generated GUID in N format; no caller input.")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollBackTheLosingRacingCallbackWithoutSerializingUnrelatedStreams(bool failVersionReread)
    {
        var store = await StoreAsync();
        var run = Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS retry_race_markers (id text PRIMARY KEY)", connection))
        {
            _ = await setup.ExecuteNonQueryAsync();
        }
        var role = "retry_" + run;
        if (failVersionReread)
        {
            await using var permissions = new NpgsqlCommand($"CREATE ROLE {role} LOGIN PASSWORD 'test_only'; GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT, INSERT ON public.events TO {role}; GRANT SELECT, UPDATE ON public.events_position TO {role}; GRANT INSERT ON retry_race_markers TO {role};", connection);
            _ = await permissions.ExecuteNonQueryAsync();
            var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Username = role, Password = "test_only", Pooling = false };
            store = new PostgresEventStore(settings.ConnectionString, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);
        }
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<AppendResult> AppendRaceAsync(string suffix)
        {
            return await store.AppendWithOutboxStagingAsync(run + suffix, "RetryWitness", [E(run, "shared")], -1,
                async (transaction, token) =>
                {
                    var pg = (NpgsqlTransaction)transaction;
                    await using var marker = new NpgsqlCommand("INSERT INTO retry_race_markers (id) VALUES (@id)", pg.Connection, pg);
                    _ = marker.Parameters.AddWithValue("id", run + suffix);
                    _ = await marker.ExecuteNonQueryAsync(token);
                    if (Interlocked.Increment(ref entered) == 2)
                    {
                        if (failVersionReread)
                        {
                            await using var revoke = new NpgsqlCommand($"REVOKE SELECT ON public.events FROM {role}", connection);
                            _ = await revoke.ExecuteNonQueryAsync(token);
                        }
                        bothEntered.TrySetResult();
                    }
                    await bothEntered.Task.WaitAsync(token);
                }, timeout.Token);
        }
        var results = await Task.WhenAll(AppendRaceAsync("-one"), AppendRaceAsync("-two"));
        entered.ShouldBe(2);
        results.Count(r => r.Outcome == AppendOutcome.Committed).ShouldBe(1);
        results.Count(r => r.Outcome == AppendOutcome.Failed).ShouldBe(1);
        await using var count = new NpgsqlCommand("SELECT COUNT(*) FROM retry_race_markers WHERE id = @one OR id = @two", connection);
        _ = count.Parameters.AddWithValue("one", run + "-one");
        _ = count.Parameters.AddWithValue("two", run + "-two");
        ((long)(await count.ExecuteScalarAsync())!).ShouldBe(1);
        // Administrative reads still verify persisted state after the writer's SELECT grant is removed.
        store = await StoreAsync();
        var winner = results.Single(r => r.Outcome == AppendOutcome.Committed);
        var next = await AppendAsync(store, run + "-next", [E(run, "next")], -1, false);
        next.Outcome.ShouldBe(AppendOutcome.Committed);
        next.FirstEventPosition.ShouldBe(winner.LastEventPosition + 1);
        var first = await store.LoadAsync(run + "-one", "RetryWitness", CancellationToken.None);
        var second = await store.LoadAsync(run + "-two", "RetryWitness", CancellationToken.None);
        (first.Count + second.Count).ShouldBe(1);
    }

    [Fact]
    public async Task KeepProjectionRetryUnknownWhenCallerCollectionEmpties()
    {
        var store = await StoreAsync();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendWithProjectionsAsync(stream, "RetryWitness", [E(stream, "A")], -1,
            (_, _) => ValueTask.CompletedTask, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var callbacks = 0;
        var events = new EmptyAfterEnumeration([E(stream, "A")]);
        var result = await store.AppendWithProjectionsAsync(stream, "RetryWitness", events, -1,
            (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
        events.Count.ShouldBe(0);
        result.Outcome.ShouldBe(AppendOutcome.Unknown);
        callbacks.ShouldBe(0);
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

    private async Task<PostgresEventStore> StoreAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Retry guarantees require real PostgreSQL; unavailable infrastructure is not a pass.");
        await fixture.EnsureInitializedAsync();
        return new PostgresEventStore(fixture.ConnectionString, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);
    }

    private static IDomainEvent E(string stream, string suffix) => new TestDomainEvent
        { AggregateId = stream, EventId = stream + "-" + suffix, Data = suffix };

    private static ValueTask<AppendResult> AppendAsync(PostgresEventStore store, string stream,
        IDomainEvent[] events, long expectedVersion, bool staging) => staging
        ? store.AppendWithOutboxStagingAsync(stream, "RetryWitness", events, expectedVersion,
            (_, _) => ValueTask.CompletedTask, CancellationToken.None)
        : store.AppendAsync(stream, "RetryWitness", events, expectedVersion, CancellationToken.None);
}
