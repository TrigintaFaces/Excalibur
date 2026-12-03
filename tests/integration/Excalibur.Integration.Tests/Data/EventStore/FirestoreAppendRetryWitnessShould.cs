// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Google.Cloud.Firestore;
using Grpc.Core;
using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(FirestoreEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
[Trait("Database", "Firestore")]
public sealed class FirestoreAppendRetryWitnessShould(FirestoreEventStoreContainerFixture fixture)
{
    private readonly string _collectionName = fixture.CollectionName + "_" + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Firestore is required; unavailable infrastructure is not a pass.");
        var store = Store();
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
        var store = Store();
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
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NeverRepairAPartiallyMissingAppendAsANewCommit(int missingVersion)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await Document(stream, missingVersion).DeleteAsync();
        var result = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Unknown);
        (await Document(stream, missingVersion).GetSnapshotAsync()).Exists.ShouldBeFalse();
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RejectACombinedBatchWhoseFirstSingletonAlreadyCommitted()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RejectLegacyBatchMetadata()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await Document(stream, 0).UpdateAsync(new Dictionary<string, object> { ["batchExpectedVersion"] = FieldValue.Delete, ["batchEventCount"] = FieldValue.Delete });
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task PreserveTheFiveHundredEventBoundary()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        var events = Enumerable.Range(0, 500).Select(i => E(stream, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        await Should.ThrowAsync<EventBatchTooLargeException>(async () =>
            await store.AppendAsync(stream, "Retry", events.Append(E(stream, "extra")), 499, CancellationToken.None));
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(500);
    }

    [Fact]
    public async Task PreserveDuplicateMembershipWithoutCertifyingBlankIdentity()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "A")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
    }

    // A blank event identity cannot be expressed in the serialized append, so it never reaches the store.
    [Fact]
    public async Task RefuseABlankEventIdentityBeforeTheStoreIsReached()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        await Should.ThrowAsync<ArgumentException>(() =>
            store.AppendAsync(stream, "Retry", [E(stream, ""), E(stream, "")], -1, CancellationToken.None).AsTask());
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CaptureTenantBeforeEnumeration()
    {
        var tenant = new MutableTenant { TenantId = "original" };
        IEventStore store = new FirestoreEventStore(fixture.Db,
            Options.Create(new FirestoreEventStoreOptions { ProjectId = fixture.ProjectId, EventsCollectionName = _collectionName }),
            NullLogger<FirestoreEventStore>.Instance, tenant);
        var stream = Guid.NewGuid().ToString("N");
        // Encoded up front: the store must capture the tenant before it enumerates its own input.
        var encoded = new IDomainEvent[] { E(stream, "A"), E(stream, "B") }.ToEventData(stream, "Retry");
        IEnumerable<EventData> Events()
        {
            tenant.TenantId = "other";
            foreach (var e in encoded) { yield return e; }
        }
        (await store.AppendAsync(stream, "Retry", Events(), -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        tenant.TenantId = "original";
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("streamId", "wrong-stream")]
    [InlineData("aggregateType", "WrongType")]
    [InlineData("version", 7L)]
    public async Task RefuseAMalformedPredecessor(string field, object value)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await Document(stream, 0).UpdateAsync(new Dictionary<string, object> { [field] = value });
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None));
        (await Document(stream, 1).GetSnapshotAsync()).Exists.ShouldBeFalse();
    }

    [Theory]
    [InlineData("streamId", "wrong-stream")]
    [InlineData("aggregateType", "WrongType")]
    [InlineData("version", 7L)]
    public async Task RefuseAMalformedOccupiedNextSlot(string field, object value)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        (await store.AppendAsync(stream, "Retry", [E(stream, "B")], 0, CancellationToken.None)).Success.ShouldBeTrue();
        await Document(stream, 1).UpdateAsync(new Dictionary<string, object> { [field] = value });
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await store.AppendAsync(stream, "Retry", [E(stream, "C")], 0, CancellationToken.None));
        (await Document(stream, 2).GetSnapshotAsync()).Exists.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepOuterAlreadyExistsUncertain(bool committed)
    {
        var stream = Guid.NewGuid().ToString("N");
        var store = Store(async (run, ct) =>
        {
            if (committed) { await run(ct); }
            throw new RpcException(new Status(StatusCode.AlreadyExists, "Injected ambiguous transaction response"));
        });
        (await ((IEventStore)store).AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Unknown);
        (await ((IEventStore)store).LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(committed ? 1 : 0);
    }

    [Fact]
    public async Task ClearEarlierConflictWhenTheTransactionOperationIsRetried()
    {
        var stream = Guid.NewGuid().ToString("N");
        (await Store().AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var store = Store(async (run, ct) =>
        {
            await run(ct);
            await Document(stream, 0).DeleteAsync(cancellationToken: ct);
            await run(ct);
        });
        var result = await ((IEventStore)store).AppendAsync(stream, "Retry", [E(stream, "B")], -1, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        (await ((IEventStore)store).LoadAsync(stream, "Retry", CancellationToken.None)).Single().EventId.ShouldBe("B");
    }

    private DocumentReference Document(string stream, int version) => fixture.Db.Collection(_collectionName)
        .Document($"{TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "Retry", stream)}:{version}");
    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => true;
    }

    private IEventStore Store(Func<Func<CancellationToken, Task>, CancellationToken, Task>? interceptor = null) => new FirestoreEventStore(fixture.Db,
        Options.Create(new FirestoreEventStoreOptions { ProjectId = fixture.ProjectId, EventsCollectionName = _collectionName }),
        NullLogger<FirestoreEventStore>.Instance, SingleTenantTestContext.Instance) { RunAppendTransactionInterceptor = interceptor };
    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = id, Data = id };
}
