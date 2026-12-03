// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DynamoDb;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(DynamoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Regression")]
[Trait("Database", "DynamoDb")]
public sealed class DynamoDbAppendRetryWitnessShould(DynamoDbEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("A", "C")]
    [InlineData("C", "B")]
    [InlineData("B", "A")]
    [InlineData("A", null)]
    [InlineData("B", null)]
    public async Task RejectPartialReorderedAndSubsetWitnesses(string first, string? second)
    {
        fixture.DockerAvailable.ShouldBeTrue("Real DynamoDB is required; unavailable infrastructure is not a pass.");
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefuseMissingOrLegacyEvidence(bool delete)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var key = new Dictionary<string, AttributeValue>
        {
            ["pk"] = new() { S = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "Retry", stream) },
            ["sk"] = new() { N = "0" }
        };
        if (delete)
        {
            await fixture.Client.DeleteItemAsync(new DeleteItemRequest { TableName = fixture.TableName, Key = key });
        }
        else
        {
            await fixture.Client.UpdateItemAsync(new UpdateItemRequest { TableName = fixture.TableName, Key = key,
                UpdateExpression = "REMOVE batchExpectedVersion, batchEventCount" });
        }
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Outcome
            .ShouldBe(delete ? AppendOutcome.Unknown : AppendOutcome.ConcurrencyConflict);
    }

    [Fact]
    public async Task PreserveTheHundredEventBoundary()
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        var events = Enumerable.Range(0, 100).Select(i => E(stream, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.AppendAsync(stream, "Retry", events, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        await Should.ThrowAsync<EventBatchTooLargeException>(async () =>
            await store.AppendAsync(stream, "Retry", events.Append(E(stream, "extra")), 99, CancellationToken.None));
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).Count.ShouldBe(100);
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
        IEventStore store = new DynamoDbEventStore(fixture.Client,
            Options.Create(new DynamoDbEventStoreOptions { EventsTableName = fixture.TableName }),
            NullLogger<DynamoDbEventStore>.Instance, tenant);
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

    [Fact]
    public async Task KeepWitnessReadFailuresUncertain()
    {
        using var client = new ObservingClient(fixture.ServiceUrl);
        IEventStore store = new DynamoDbEventStore(client,
            Options.Create(new DynamoDbEventStoreOptions { EventsTableName = fixture.TableName }),
            NullLogger<DynamoDbEventStore>.Instance, SingleTenantTestContext.Instance);
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        client.FailWitness = true;
        var retry = await store.AppendAsync(stream, "Retry", [E(stream, "A"), E(stream, "B")], -1, CancellationToken.None);
        retry.Outcome.ShouldBe(AppendOutcome.Unknown);
        retry.IsConcurrencyConflict.ShouldBeFalse();
    }

    [Fact]
    public async Task BindTokensToCompleteOrderedIdentity()
    {
        using var client = new ObservingClient(fixture.ServiceUrl) { FailWrites = true };
        IEventStore store = new DynamoDbEventStore(client,
            Options.Create(new DynamoDbEventStoreOptions { EventsTableName = fixture.TableName }),
            NullLogger<DynamoDbEventStore>.Instance, SingleTenantTestContext.Instance);
        var stream = Guid.NewGuid().ToString("N");
        foreach (string[] ids in new[] { new[] { "A", "B" }, new[] { "A", "C" }, new[] { "B", "A" }, new[] { "A", "B", "C" }, new[] { "A", "B" } })
        {
            (await store.AppendAsync(stream, "Retry", ids.Select(id => E(stream, id)), -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.Unknown);
        }
        client.Tokens.Count.ShouldBe(5);
        client.Tokens.Take(4).Distinct(StringComparer.Ordinal).Count().ShouldBe(4);
        client.Tokens[4].ShouldBe(client.Tokens[0]);
        (await store.LoadAsync(stream, "Retry", CancellationToken.None)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-1")]
    [InlineData("7")]
    public async Task RefuseMalformedHeadsBeforeWriting(string? storedVersion)
    {
        var store = Store();
        var stream = Guid.NewGuid().ToString("N");
        (await store.AppendAsync(stream, "Retry", [], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var streamId = TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "Retry", stream);
        var item = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = streamId }, ["sk"] = new() { N = "0" } };
        if (storedVersion is not null) { item["version"] = new() { N = storedVersion }; }
        await fixture.Client.PutItemAsync(new PutItemRequest { TableName = fixture.TableName, Item = item });
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await store.AppendAsync(stream, "Retry", [E(stream, "A")], -1, CancellationToken.None));
        var rows = await fixture.Client.QueryAsync(new QueryRequest { TableName = fixture.TableName,
            KeyConditionExpression = "pk = :pk", ExpressionAttributeValues = new() { [":pk"] = new() { S = streamId } }, ConsistentRead = true });
        rows.Items.Count.ShouldBe(1);
    }

    private sealed class ObservingClient(string endpoint)
        : AmazonDynamoDBClient(new BasicAWSCredentials("test", "test"), new AmazonDynamoDBConfig { ServiceURL = endpoint })
    {
        public bool FailWitness { get; set; }
        public bool FailWrites { get; set; }
        public List<string> Tokens { get; } = [];
        public override Task<TransactGetItemsResponse> TransactGetItemsAsync(TransactGetItemsRequest request, CancellationToken cancellationToken = default) =>
            FailWitness ? throw new InternalServerErrorException("Injected witness failure") : base.TransactGetItemsAsync(request, cancellationToken);
        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(TransactWriteItemsRequest request, CancellationToken cancellationToken = default)
        {
            Tokens.Add(request.ClientRequestToken);
            return FailWrites ? throw new InternalServerErrorException("Injected dispatch failure") : base.TransactWriteItemsAsync(request, cancellationToken);
        }
    }

    private sealed class MutableTenant : ITenantContext
    {
        public string? TenantId { get; set; }
        public bool HasTenant => true;
    }

    private IEventStore Store() => new DynamoDbEventStore(fixture.Client,
        Options.Create(new DynamoDbEventStoreOptions { EventsTableName = fixture.TableName }),
        NullLogger<DynamoDbEventStore>.Instance, SingleTenantTestContext.Instance);
    private static IDomainEvent E(string stream, string id) => new TestDomainEvent { AggregateId = stream, EventId = id, Data = id };
}
