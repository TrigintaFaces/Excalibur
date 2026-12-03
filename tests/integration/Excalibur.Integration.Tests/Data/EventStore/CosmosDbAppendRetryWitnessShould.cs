// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.CosmosDb;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Azure.Cosmos;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(CosmosDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbAppendRetryWitnessShould(CosmosDbEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real CosmosDB is required; unavailable infrastructure is not a pass.");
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

    [Fact]
    public async Task ReserveOneBatchOperationForTheHeadAndReturnAReconciliationSessionToken()
    {
        var store = (CosmosDbEventStore)Store();
        var stream = Guid.NewGuid().ToString("N");
        var partition = new Excalibur.Data.CloudNative.PartitionKey(stream);
        var events = Enumerable.Range(0, 99).Select(i => E(stream, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        var original = await store.AppendAsync(stream, "Retry", partition, events.ToEventData(stream, "Retry"), -1, CancellationToken.None);
        original.Success.ShouldBeTrue();
        var retry = await store.AppendAsync(stream, "Retry", partition, events.ToEventData(stream, "Retry"), -1, CancellationToken.None);
        retry.Outcome.ShouldBe(Excalibur.Data.CloudNative.CloudAppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(98);
        retry.SessionToken.ShouldNotBeNullOrWhiteSpace();
        retry.RequestCharge.ShouldBeGreaterThan(0);
        await Should.ThrowAsync<EventBatchTooLargeException>(() => store.AppendAsync(stream, "Retry", partition,
            events.Append(E(stream, "100")).ToEventData(stream, "Retry"), 98, CancellationToken.None));
        (await ((IEventStore)store).LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(99);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeverCertifyMissingOrLegacyBatchEvidence(bool removeItem)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        var streamId = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "Retry", stream);
        var container = fixture.Client.GetContainer(fixture.DatabaseName, "retry_witness_events");
        if (removeItem)
        {
            await container.DeleteItemAsync<object>(streamId + ":0", new PartitionKey(streamId));
        }
        else
        {
            await container.PatchItemAsync<object>(streamId + ":0", new PartitionKey(streamId),
                [PatchOperation.Remove("/batchExpectedVersion"), PatchOperation.Remove("/batchEventCount")]);
        }
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None))
            .Outcome.ShouldBe(removeItem ? AppendOutcome.Unknown : AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task CaptureTenantBeforeConsumerEnumeration()
    {
        var context = new MutableTenant { TenantId = "original" };
        var store = Store(context);
        var stream = Guid.NewGuid().ToString("N");
        // Encoded up front: the store must capture the tenant before it enumerates its own input.
        var encoded = new IDomainEvent[] { E(stream, "A"), E(stream, "B") }.ToEventData(stream, "Retry");
        IEnumerable<EventData> Events()
        {
            context.TenantId = "other";
            foreach (var e in encoded) { yield return e; }
        }
        (await store.AppendAsync(stream, "Retry", Events(), -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        context.TenantId = "original";
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task RejectAnUnrelatedUniqueKeyWithoutInventingAStreamConflict()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        var name = "unique_retry_" + Guid.NewGuid().ToString("N");
        var properties = new ContainerProperties(name, "/streamId");
        properties.UniqueKeyPolicy.UniqueKeys.Add(new UniqueKey { Paths = { "/eventType" } });
        var provisioned = await fixture.Client.GetDatabase(fixture.DatabaseName).CreateContainerAsync(properties);
        provisioned.StatusCode.ShouldBe(System.Net.HttpStatusCode.Created);
        // Trusted external provisioning: publish the protocol only after THIS operation
        // created the fresh custom-schema container. Never adopt an existing container.
        await provisioned.Container.CreateItemAsync(new
        {
            id = CosmosDbEventStore.ManifestDocumentId,
            streamId = "t:__excalibur_store_protocol_v1__", documentKind = "manifest", version = 1, ttl = -1,
        }, new PartitionKey("t:__excalibur_store_protocol_v1__"));
        try
        {
            var store = new CosmosDbEventStore(fixture.Client, Options.Create(new CosmosDbEventStoreOptions
            { DatabaseName = fixture.DatabaseName, EventsContainerName = name }),
                NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance);
            var stream = Guid.NewGuid().ToString("N");
            var result = await ((IEventStore)store).AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
            result.Outcome.ShouldBe(AppendOutcome.Failed);
            result.IsConcurrencyConflict.ShouldBeFalse();
            (await ((IEventStore)store).LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
        }
        finally
        {
            await fixture.Client.GetContainer(fixture.DatabaseName, name).DeleteContainerAsync();
        }
    }

    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => true;
    }

    private IEventStore Store(ITenantContext? context = null)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Cosmos emulator is required; infrastructure absence is not a pass.");
        return new CosmosDbEventStore(fixture.Client, Options.Create(new CosmosDbEventStoreOptions
        {
            DatabaseName = fixture.DatabaseName,
            EventsContainerName = "retry_witness_events",
        }), NullLogger<CosmosDbEventStore>.Instance, context ?? SingleTenantTestContext.Instance);
    }
    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = id, Data = id };
}
