// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.MongoDB;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(MongoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
public sealed class MongoDbAppendRetryWitnessShould(MongoDbEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real MongoDB is required; unavailable infrastructure is not a pass.");
        await using var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        IDomainEvent[] attempted = second is null ? [E(stream, first)] : [E(stream, first), E(stream, second)];
        (await store.AppendAsync(stream, "Retry", attempted, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task PreserveExactReceiptAfterLaterAppend()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        var original = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        original.Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "C")], 1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var retry = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(original.NextExpectedVersion);
        retry.FirstEventPosition.ShouldBe(original.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(original.LastEventPosition);
    }

    [Fact]
    public async Task RejectCombiningIndependentCommits()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ReconcileTheActualWinnerAfterDuplicateKey(bool exact, bool uncertain)
    {
        fixture.DockerAvailable.ShouldBeTrue();
        var stream = Guid.NewGuid().ToString("N");
        await using var winner = Store();
        AppendResult? committed = null;
        await using var racing = new MongoDbEventStore(Options.Create(new MongoDbEventStoreOptions
        {
            ConnectionString = fixture.ConnectionString,
            DatabaseName = fixture.DatabaseName,
        }), NullLogger<MongoDbEventStore>.Instance, SingleTenantTestContext.Instance)
        {
            WriteEventDocumentsInterceptor = async (write, token) =>
            {
                committed = await winner.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, token);
                committed.Outcome.ShouldBe(AppendOutcome.Committed);
                try
                {
                    await write(token);
                }
                catch (MongoException ex) when (uncertain)
                {
                    ex.AddErrorLabel("UnknownTransactionCommitResult");
                    throw;
                }
            },
        };
        var result = await racing.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, exact ? "B" : "C")], -1, CancellationToken.None);
        result.Outcome.ShouldBe(exact ? AppendOutcome.AlreadyCommitted : uncertain ? AppendOutcome.Unknown : AppendOutcome.ConcurrencyConflict);
        if (exact)
        {
            result.FirstEventPosition.ShouldBe(committed!.FirstEventPosition);
            result.LastEventPosition.ShouldBe(committed.LastEventPosition);
        }
        (await winner.LoadAsync(stream, "Retry", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task CaptureTenantBeforeEnumeratingConsumerEvents()
    {
        var context = new MutableTenant { TenantId = "original-" + Guid.NewGuid().ToString("N") };
        var original = context.TenantId;
        var other = "other-" + Guid.NewGuid().ToString("N");
        await using var store = Store(context);
        var stream = Guid.NewGuid().ToString("N");
        // Encoded up front: the store must capture the tenant before it enumerates its own input.
        var encoded = new IDomainEvent[] { E(stream, "A"), E(stream, "B") }.ToEventData(stream, "Retry");
        IEnumerable<EventData> Events()
        {
            context.TenantId = other;
            foreach (var e in encoded) { yield return e; }
        }
        (await store.AppendAsync(stream, "Retry", Events(), -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        context.TenantId = original;
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task RefuseLegacyDocumentsWithoutOriginalBatchEvidence()
    {
        await using var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var client = new MongoClient(fixture.ConnectionString);
        var rows = client.GetDatabase(fixture.DatabaseName).GetCollection<BsonDocument>("event_store_events");
        var result = await rows.UpdateManyAsync(Builders<BsonDocument>.Filter.Eq("streamId",
            TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, stream)),
            Builders<BsonDocument>.Update.Unset("batchFirstGlobalSequence").Unset("batchEventCount"));
        result.ModifiedCount.ShouldBe(2);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(2);
    }

    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => true;
    }

    private MongoDbEventStore Store(ITenantContext? context = null)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real MongoDB is required; infrastructure absence is not a pass.");
        return new MongoDbEventStore(Options.Create(new MongoDbEventStoreOptions
        {
            ConnectionString = fixture.ConnectionString,
            DatabaseName = fixture.DatabaseName,
        }), NullLogger<MongoDbEventStore>.Instance, context ?? SingleTenantTestContext.Instance);
    }

    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = id, Data = id };
}
