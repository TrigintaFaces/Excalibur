// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.CosmosDb;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(CosmosDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Concurrency")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbHeadAdmissionShould(CosmosDbEventStoreContainerFixture fixture) : IAsyncLifetime
{
    private readonly string _containerName = "head_admission_" + Guid.NewGuid().ToString("N");
    private const string AggregateId = "stream";
    private const string AggregateType = "HeadAdmission";

    public ValueTask InitializeAsync()
    {
        fixture.DockerAvailable.ShouldBeTrue("Real Cosmos admission controls cannot be skipped.");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await fixture.DeleteContainerAsync(_containerName);

    [Fact]
    public async Task ReopenAMarkedContainerAndHideMetadataFromBothLoadPaths()
    {
        await using (var first = Store())
        {
            (await Append(first, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        }
        await using var restarted = Store();
        (await Append(restarted, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        var events = (IEventStore)restarted;
        (await events.LoadAsync(AggregateId, AggregateType, CancellationToken.None)).Select(e => e.EventId).ShouldBe(["A", "B"]);
        (await events.LoadAsync(AggregateId, AggregateType, 0, CancellationToken.None)).Select(e => e.EventId).ShouldBe(["B"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseUnmarkedContainersWithoutAdoptingTheirHistory(bool legacyEvent)
    {
        var created = await fixture.Client.GetDatabase(fixture.DatabaseName)
            .CreateContainerAsync(new ContainerProperties(_containerName, "/streamId"));
        if (legacyEvent)
        {
            await created.Container.CreateItemAsync(new { id = "old:0", streamId = "old", version = 0 }, new PartitionKey("old"));
        }
        await using var store = Store();
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => Append(store, "A", -1));
        failure.Message.ShouldContain("manifest");
        using var manifest = await created.Container.ReadItemStreamAsync(CosmosDbEventStore.ManifestDocumentId,
            new PartitionKey("t:__excalibur_store_protocol_v1__"));
        manifest.StatusCode.ShouldBe(System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RefusePhysicalPartitionMismatchDespiteValidConfiguration()
    {
        await fixture.Client.GetDatabase(fixture.DatabaseName)
            .CreateContainerAsync(new ContainerProperties(_containerName, "/aggregateId"));
        await using var store = Store(createContainer: false);
        (await Should.ThrowAsync<InvalidOperationException>(() => Append(store, "A", -1))).Message.ShouldContain("/streamId");
    }

    [Fact]
    public async Task RetainAdmissionVersionAfterPayloadRemoval()
    {
        await using var store = Store();
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        var container = fixture.Client.GetContainer(fixture.DatabaseName, _containerName);
        var stream = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, AggregateType, AggregateId);
        var partition = new PartitionKey(stream);
        var head = await container.ReadItemAsync<EventDocument>(CosmosDbEventStore.HeadDocumentId, partition);
        head.Resource.TimeToLive.ShouldBe(-1);
        await container.DeleteItemAsync<object>(stream + ":0", partition);
        (await store.GetCurrentVersionAsync(AggregateId, AggregateType,
            new Excalibur.Data.CloudNative.PartitionKey(stream), CancellationToken.None)).ShouldBe(0);
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.Unknown);
        (await Append(store, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await ((IEventStore)store).LoadAsync(AggregateId, AggregateType, CancellationToken.None))
            .Select(e => e.Version).ShouldBe([1L]);
    }

    [Theory]
    [InlineData("/documentKind", "event")]
    [InlineData("/aggregateType", "wrong")]
    public async Task RefuseMalformedHeadIdentity(string field, string value)
    {
        await using var store = Store();
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        var stream = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, AggregateType, AggregateId);
        await fixture.Client.GetContainer(fixture.DatabaseName, _containerName).PatchItemAsync<object>(
            CosmosDbEventStore.HeadDocumentId, new PartitionKey(stream), [PatchOperation.Replace(field, value)]);
        await Should.ThrowAsync<InvalidOperationException>(() => Append(store, "B", 0));
    }

    [Fact]
    public async Task AllowCompetingStartupWithoutDuplicateAppends()
    {
        var stores = Enumerable.Range(0, 8).Select(_ => Store()).ToArray();
        try
        {
            var results = await Task.WhenAll(stores.Select((store, index) => Append(store, "event-" + index, -1)));
            results.Count(result => result.Outcome == AppendOutcome.Committed).ShouldBe(1);
            results.Count(result => result.Outcome == AppendOutcome.ConcurrencyConflict).ShouldBe(7);
        }
        finally
        {
            foreach (var store in stores) await store.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileAStaleHeadWithoutOverwritingACommittedAppend(bool ownRetry)
    {
        await using var seed = Store();
        (await Append(seed, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        var stream = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, AggregateType, AggregateId);
        var oldHead = await fixture.Client.GetContainer(fixture.DatabaseName, _containerName)
            .ReadItemAsync<EventDocument>(CosmosDbEventStore.HeadDocumentId, new PartitionKey(stream));
        (await Append(seed, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        var reads = 0;
        await using var stale = new CosmosDbEventStore(fixture.Client,
            Options.Create(new CosmosDbEventStoreOptions { DatabaseName = fixture.DatabaseName, EventsContainerName = _containerName }),
            NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance)
        {
            HeadReadInterceptor = actual => Interlocked.Increment(ref reads) == 1 ? oldHead : actual,
        };
        (await Append(stale, ownRetry ? "B" : "C", 0)).Outcome.ShouldBe(
            ownRetry ? AppendOutcome.AlreadyCommitted : AppendOutcome.ConcurrencyConflict);
        reads.ShouldBeGreaterThan(1, "the stale ETag must be rejected before the next observation");
        (await ((IEventStore)stale).LoadAsync(AggregateId, AggregateType, CancellationToken.None))
            .Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Fact]
    public async Task AdvancePastMetadataOnlyFeedPagesWithoutPublishingThem()
    {
        await using var store = Store();
        (await Append(store, "not-written", 5)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var subscription = await store.SubscribeToChangesAsync(null, deadline.Token);
        await subscription.StartAsync(deadline.Token);
        await using var reader = subscription.ReadChangesAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
        var first = reader.MoveNextAsync().AsTask();
        while (string.IsNullOrEmpty(((CosmosDbEventStoreChangeFeedSubscription)subscription).CurrentContinuationToken))
        {
            await Task.Delay(20, deadline.Token);
        }
        first.IsCompleted.ShouldBeFalse("the producer consumed a metadata-only page, which is not a domain event");
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await first.WaitAsync(deadline.Token)).ShouldBeTrue();
        reader.Current.Document.ShouldNotBeNull().EventId.ShouldBe("A");
        (await Append(store, "not-written", 7)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await Append(store, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await reader.MoveNextAsync().AsTask().WaitAsync(deadline.Token)).ShouldBeTrue();
        reader.Current.Document.ShouldNotBeNull().EventId.ShouldBe("B");
        await subscription.StopAsync(CancellationToken.None);
        await subscription.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RejectAStaleValidationBarrierBeforeClassifyingARetryAsAFutureVersion()
    {
        await using var seed = Store();
        (await Append(seed, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        var stream = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, AggregateType, AggregateId);
        var oldHead = await fixture.Client.GetContainer(fixture.DatabaseName, _containerName)
            .ReadItemAsync<EventDocument>(CosmosDbEventStore.HeadDocumentId, new PartitionKey(stream));
        (await Append(seed, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await Append(seed, "C", 1)).Outcome.ShouldBe(AppendOutcome.Committed);
        var reads = 0;
        await using var retry = new CosmosDbEventStore(fixture.Client,
            Options.Create(new CosmosDbEventStoreOptions { DatabaseName = fixture.DatabaseName, EventsContainerName = _containerName }),
            NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance)
        {
            HeadReadInterceptor = actual => Interlocked.Increment(ref reads) == 1 ? oldHead : actual,
        };
        var result = await Append(retry, "C", 1);
        result.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        result.NextExpectedVersion.ShouldBe(2);
        reads.ShouldBeGreaterThan(1, "the conditional validation must reject stale head 0 before classifying expected version 1");
        (await ((IEventStore)retry).LoadAsync(AggregateId, AggregateType, CancellationToken.None))
            .Select(e => e.EventId).ShouldBe(["A", "B", "C"]);
    }

    [Fact]
    public async Task AdmitAndReconcileWhenTheClientDisablesWriteResponseBodies()
    {
        using var client = new CosmosClient(fixture.ConnectionString, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            HttpClientFactory = () => new HttpClient(fixture.EmulatorHttpMessageHandler, disposeHandler: false),
            EnableContentResponseOnWrite = false,
        });
        await using var store = new CosmosDbEventStore(client,
            Options.Create(new CosmosDbEventStoreOptions { DatabaseName = fixture.DatabaseName, EventsContainerName = _containerName }),
            NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance);
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await Append(store, "future", 5)).Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        (await Append(store, "A", -1)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        (await Append(store, "B", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await ((IEventStore)store).LoadAsync(AggregateId, AggregateType, CancellationToken.None))
            .Select(e => e.EventId).ShouldBe(["A", "B"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task RefuseAHeadResponseWithoutAUsableEtag(string etag)
    {
        await using var seed = Store();
        (await Append(seed, "A", -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        await using var store = new CosmosDbEventStore(fixture.Client,
            Options.Create(new CosmosDbEventStoreOptions { DatabaseName = fixture.DatabaseName, EventsContainerName = _containerName }),
            NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance)
        {
            HeadReadInterceptor = response => new HeadResponseWithoutEtag(response.Resource, etag),
        };
        (await Should.ThrowAsync<InvalidOperationException>(() => Append(store, "B", 0))).Message.ShouldContain("ETag");
        (await ((IEventStore)seed).LoadAsync(AggregateId, AggregateType, CancellationToken.None))
            .Select(e => e.EventId).ShouldBe(["A"]);
        (await Append(seed, "C", 0)).Outcome.ShouldBe(AppendOutcome.Committed);
    }

    private sealed class HeadResponseWithoutEtag(EventDocument document, string etag) : ItemResponse<EventDocument>
    {
        public override EventDocument Resource => document;
        public override string ETag => etag;
    }

    private CosmosDbEventStore Store(bool createContainer = true) => new(fixture.Client,
        Options.Create(new CosmosDbEventStoreOptions { DatabaseName = fixture.DatabaseName, EventsContainerName = _containerName, CreateContainerIfNotExists = createContainer }),
        NullLogger<CosmosDbEventStore>.Instance, SingleTenantTestContext.Instance);

    private static Task<AppendResult> Append(CosmosDbEventStore store, string eventId, long expectedVersion) =>
        ((IEventStore)store).AppendAsync(AggregateId, AggregateType,
            [new TestDomainEvent { AggregateId = AggregateId, EventId = eventId, Data = eventId }], expectedVersion, CancellationToken.None).AsTask();
}
