// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.DynamoDb;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
	"Maintainability",
	"CA1506:Avoid excessive class coupling",
	Justification = "Behavior tests intentionally exercise multiple AWS SDK branches and request shapes.")]
public sealed class DynamoDbEventStoreBehaviorShould : UnitTestBase
{
	[Fact]
	public async Task LoadAsync_ReturnPagedEventsAndCapacity()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse
			{
				Items = [CreateItem("Order:agg-1", "evt-1", 1)],
				LastEvaluatedKey = [],
				ConsumedCapacity = new ConsumedCapacity { CapacityUnits = 5.5 }
			}));

		var sut = CreateStore(client);

		var result = await sut.LoadAsync("agg-1", "Order", new PartitionKey("Order:agg-1"), null, CancellationToken.None);

		result.Events.Count.ShouldBe(1);
		result.Events[0].EventId.ShouldBe("evt-1");
	}

	[Fact]
	public async Task LoadFromVersionAsync_FilterByVersion()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse
			{
				Items = [CreateItem("Order:agg-1", "evt-3", 3)],
				LastEvaluatedKey = []
			}));

		var sut = CreateStore(client);

		var result = await sut.LoadFromVersionAsync("agg-1", "Order", new PartitionKey("Order:agg-1"), 2, null, CancellationToken.None);

		result.Events.Count.ShouldBe(1);
		result.Events[0].Version.ShouldBe(3);
	}

	[Fact]
	public async Task AppendAsync_ReturnSuccess_WhenNoEvents()
	{
		var sut = CreateStore(A.Fake<IAmazonDynamoDB>());

		var result = await sut.AppendAsync(
			"agg-1",
			"Order",
			new PartitionKey("Order:agg-1"),
			[],
			expectedVersion: 7,
			CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.IsConcurrencyConflict.ShouldBeFalse();
		result.NextExpectedVersion.ShouldBe(7);
	}

	[Fact]
	public async Task AppendAsync_ReturnFailureResult_WhenTransactionalBatchCannotAccessTable()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		// The contiguity pre-check (1gnr3d) reads the current tail version first; stub it to match
		// expectedVersion (0) so the code proceeds past the pre-check to the transactional-write path under test.
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-tail", 0)] }));
		// A TransactionCanceledException with NO ConditionalCheckFailed reason is a genuine transaction failure
		// (e.g. table access), not a concurrency conflict — only a ConditionalCheckFailed cancellation maps to a
		// conflict result; everything else propagates (it is not silently swallowed as a conflict).
		_ = A.CallTo(() => client.TransactWriteItemsAsync(A<TransactWriteItemsRequest>._, A<CancellationToken>._))
			.ThrowsAsync(new TransactionCanceledException("transaction cancelled (no conditional-check failure)"));

		var sut = CreateStore(client);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1"), new TestDomainEvent("evt-2") };

		// MS-01: the provider exception is normalized to a failure result rather than leaked. The
		// distinction this test has always protected still holds and is now asserted explicitly: a
		// TransactionCanceledException WITHOUT a ConditionalCheckFailed reason must NOT be reported as a
		// concurrency conflict — real conflicts are mapped in the callees, not here.
		//
		// IsTransient is deliberately NOT asserted. The store returns isTransient:true for every
		// non-conflict fault, so a `ShouldBeTrue()` here would pass for the wrong reason and lock in a
		// classification that reports terminal faults (and cancellation) as retryable.
		var result = await sut.AppendAsync(
			"agg-1", "Order", new PartitionKey("Order:agg-1"), events.ToEventData(), expectedVersion: 0, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.IsConcurrencyConflict.ShouldBeFalse();
		result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task AppendAsync_SequentialPath_ReturnFailure_WhenRejectedWithoutAChangedHead()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		// Contiguity pre-check (1gnr3d): stub the tail-version read to match expectedVersion (0) so the code
		// reaches the sequential PutItem path whose ConditionalCheckFailed → conflict mapping is under test.
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-tail", 0)] }));
		_ = A.CallTo(() => client.PutItemAsync(A<PutItemRequest>._, A<CancellationToken>._))
			.ThrowsAsync(new ConditionalCheckFailedException("conflict"));

		var sut = CreateStore(client);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1") };

		var result = await sut.AppendAsync("agg-1", "Order", new PartitionKey("Order:agg-1"), events.ToEventData(), expectedVersion: 0, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.IsConcurrencyConflict.ShouldBeFalse();
        result.Outcome.ShouldBe(CloudAppendOutcome.Failed);
	}

	[Fact]
	public async Task GetCurrentVersionAsync_ReturnMinusOne_WhenNoItemsFound()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse { Items = [] }));

		var sut = CreateStore(client);

		var version = await sut.GetCurrentVersionAsync("agg-1", "Order", new PartitionKey("Order:agg-1"), CancellationToken.None);

		version.ShouldBe(-1);
	}

	/// <summary>
	/// A lost race reports the version the WINNER committed, so the caller reloads against a version that
	/// exists.
	/// </summary>
	/// <remarks>
	/// Both conflict paths used to return this writer's own intended version -- expectedVersion plus the
	/// events it was trying to write -- which is a guess about a stream it just failed to write to. A
	/// caller that reloads at that number reloads at a version nobody has committed. Every other provider
	/// re-reads the tail; the two stubbed reads below are the pre-check (the tail this writer saw) and the
	/// re-read after the collision (the tail the winner left).
	/// </remarks>
	[Fact]
	public async Task IEventStoreAppendAsync_ReportTheWinnersCommittedVersion_OnTheSequentialPath()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.ReturnsNextFromSequence(
				Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-tail", 4)] }),
				Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-winner", 9)] }));
		_ = A.CallTo(() => client.PutItemAsync(A<PutItemRequest>._, A<CancellationToken>._))
			.ThrowsAsync(new ConditionalCheckFailedException("conflict"));

        A.CallTo(() => client.TransactGetItemsAsync(A<TransactGetItemsRequest>._, A<CancellationToken>._))
            .ReturnsLazily((TransactGetItemsRequest request, CancellationToken _) => Task.FromResult(new TransactGetItemsResponse
            {
                Responses = request.TransactItems.Select(action =>
                {
                    var version = long.Parse(action.Get.Key["sk"].N, System.Globalization.CultureInfo.InvariantCulture);
                    var item = CreateItem(action.Get.Key["pk"].S, "winner-event", version);
                    item["batchExpectedVersion"] = new AttributeValue { N = "4" };
                    item["batchEventCount"] = new AttributeValue { N = request.TransactItems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                    return new ItemResponse { Item = item };
                }).ToList()
            }));

		var sut = CreateStore(client);
		var eventStore = (IEventStore)sut;
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1") };

		var result = await eventStore.AppendAsync("agg-1", "Order", events, expectedVersion: 4, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.IsConcurrencyConflict.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(
			9,
			"the reload point is the stream's committed tail, not expectedVersion + this batch's size (5).");
	}

	/// <summary>
	/// The transactional path reports the winner's committed version too.
	/// </summary>
	/// <remarks>
	/// Separate from the sequential arm because the two paths build their conflict result in different
	/// methods, and the defect was present in both. A fix applied to one leaves this one red.
	/// </remarks>
	[Fact]
	public async Task AppendAsync_ReportTheWinnersCommittedVersion_OnTheTransactionalPath()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.ReturnsNextFromSequence(
				Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-tail", 4)] }),
				Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-winner", 11)] }));
		_ = A.CallTo(() => client.TransactWriteItemsAsync(A<TransactWriteItemsRequest>._, A<CancellationToken>._))
			.ThrowsAsync(new TransactionCanceledException("conflict")
			{
				CancellationReasons = [new CancellationReason { Code = "ConditionalCheckFailed" }]
			});

        A.CallTo(() => client.TransactGetItemsAsync(A<TransactGetItemsRequest>._, A<CancellationToken>._))
            .ReturnsLazily((TransactGetItemsRequest request, CancellationToken _) => Task.FromResult(new TransactGetItemsResponse
            {
                Responses = request.TransactItems.Select(action =>
                {
                    var version = long.Parse(action.Get.Key["sk"].N, System.Globalization.CultureInfo.InvariantCulture);
                    var item = CreateItem(action.Get.Key["pk"].S, "winner-event", version);
                    item["batchExpectedVersion"] = new AttributeValue { N = "4" };
                    item["batchEventCount"] = new AttributeValue { N = request.TransactItems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                    return new ItemResponse { Item = item };
                }).ToList()
            }));

		var sut = CreateStore(client);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1"), new TestDomainEvent("evt-2") };

		var result = await sut.AppendAsync(
			"agg-1", "Order", new PartitionKey("Order:agg-1"), events.ToEventData(), expectedVersion: 4, CancellationToken.None);

		result.IsConcurrencyConflict.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(
			11,
			"the reload point is the stream's committed tail, not expectedVersion + this batch's size (6).");
	}

	/// <summary>
	/// LIVENESS: a clean append still reports the version this writer committed, not a re-read.
	/// </summary>
	/// <remarks>
	/// The two arms above are both satisfied by a store that reports the tail read for every outcome,
	/// including success -- which would tell a winning caller to reload rather than continue. Only the
	/// conflict paths re-read.
	/// </remarks>
	[Fact]
	public async Task AppendAsync_ReportTheVersionItCommitted_WhenTheAppendSucceeds()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse { Items = [CreateItem("Order:agg-1", "evt-tail", 4)] }));

		var sut = CreateStore(client);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1"), new TestDomainEvent("evt-2") };

		var result = await sut.AppendAsync(
			"agg-1", "Order", new PartitionKey("Order:agg-1"), events.ToEventData(), expectedVersion: 4, CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(6);
	}

	[Fact]
	public async Task IEventStoreLoadAsync_MapCloudEventsToStoredEvents()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse
			{
				Items = [CreateItem("t:__untenanted__:Order:agg-1", "evt-1", 1)],
				LastEvaluatedKey = []
			}));

		var sut = CreateStore(client);
		var eventStore = (IEventStore)sut;

		var events = await eventStore.LoadAsync("agg-1", "Order", CancellationToken.None);

		events.Count.ShouldBe(1);
		events[0].TenantId.ShouldBe("__untenanted__");
		events[0].EventId.ShouldBe("evt-1");
		events[0].AggregateType.ShouldBe("Order");
		events[0].Version.ShouldBe(1);
	}

	[Fact]
	public async Task IEventStoreLoadAsyncFromVersion_MapCloudEventsToStoredEvents()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new QueryResponse
			{
				Items = [CreateItem("t:__untenanted__:Order:agg-1", "evt-7", 7)],
				LastEvaluatedKey = []
			}));

		var sut = CreateStore(client);
		var eventStore = (IEventStore)sut;

		var events = await eventStore.LoadAsync("agg-1", "Order", fromVersion: 5, CancellationToken.None);

		events.Count.ShouldBe(1);
		events[0].TenantId.ShouldBe("__untenanted__");
		events[0].EventId.ShouldBe("evt-7");
		events[0].Version.ShouldBe(7);
	}

	[Fact]
	public async Task AppendAsync_InitializeAndCreateTable_WhenMissing()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.DescribeTableAsync("Events", A<CancellationToken>._))
			.Throws(new ResourceNotFoundException("missing"));
		_ = A.CallTo(() => client.CreateTableAsync(A<CreateTableRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new CreateTableResponse()));
		_ = A.CallTo(() => client.DescribeTableAsync(A<DescribeTableRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new DescribeTableResponse
			{
				Table = new TableDescription { TableStatus = TableStatus.ACTIVE }
			}));

		var sut = CreateStore(client, configure: options =>
		{
			options.CreateTableIfNotExists = true;
			options.Throughput.UseOnDemandCapacity = true;
			options.EnableStreams = true;
		});

		var result = await sut.AppendAsync(
			"agg-1",
			"Order",
			new PartitionKey("Order:agg-1"),
			[],
			expectedVersion: 3,
			CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(3);

		A.CallTo(() => client.CreateTableAsync(
				A<CreateTableRequest>.That.Matches(r =>
					r.BillingMode == BillingMode.PAY_PER_REQUEST &&
					r.StreamSpecification != null &&
					r.StreamSpecification.StreamEnabled == true &&
					r.StreamSpecification.StreamViewType == Amazon.DynamoDBv2.StreamViewType.NEW_IMAGE),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task AppendAsync_InitializeWithProvisionedCapacity_WhenConfigured()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		_ = A.CallTo(() => client.DescribeTableAsync("Events", A<CancellationToken>._))
			.Throws(new ResourceNotFoundException("missing"));
		_ = A.CallTo(() => client.CreateTableAsync(A<CreateTableRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new CreateTableResponse()));
		_ = A.CallTo(() => client.DescribeTableAsync(A<DescribeTableRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new DescribeTableResponse
			{
				Table = new TableDescription { TableStatus = TableStatus.ACTIVE }
			}));

		var sut = CreateStore(client, configure: options =>
		{
			options.CreateTableIfNotExists = true;
			options.Throughput.UseOnDemandCapacity = false;
			options.Throughput.ReadCapacityUnits = 7;
			options.Throughput.WriteCapacityUnits = 9;
			options.EnableStreams = false;
		});

		_ = await sut.AppendAsync(
			"agg-1",
			"Order",
			new PartitionKey("Order:agg-1"),
			[],
			expectedVersion: 0,
			CancellationToken.None);

		A.CallTo(() => client.CreateTableAsync(
				A<CreateTableRequest>.That.Matches(r =>
					r.BillingMode == BillingMode.PROVISIONED &&
					r.ProvisionedThroughput != null &&
					r.ProvisionedThroughput.ReadCapacityUnits == 7 &&
					r.ProvisionedThroughput.WriteCapacityUnits == 9 &&
					r.StreamSpecification == null),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task SubscribeToChangesAsync_ReturnStreamsSubscription()
	{
		var sut = CreateStore(A.Fake<IAmazonDynamoDB>(), configure: options => options.CreateTableIfNotExists = false);

		var subscription = await sut.SubscribeToChangesAsync(options: null, CancellationToken.None);

		subscription.ShouldBeOfType<DynamoDbEventStoreStreamsSubscription>();
	}

	private static DynamoDbEventStore CreateStore(
		IAmazonDynamoDB client,
		Action<DynamoDbEventStoreOptions>? configure = null)
	{
		var options = new DynamoDbEventStoreOptions
		{
			EventsTableName = "Events",
			PartitionKeyAttribute = "pk",
			SortKeyAttribute = "sk",
			CreateTableIfNotExists = false,
		};
		configure?.Invoke(options);

		return new DynamoDbEventStore(
			client,
			A.Fake<IAmazonDynamoDBStreams>(),
			Options.Create(options),
			NullLogger<DynamoDbEventStore>.Instance,
			UntenantedContext.Instance);
	}

	private static Dictionary<string, AttributeValue> CreateItem(
		string streamId,
		string eventId,
		long version)
	{
		return new Dictionary<string, AttributeValue>
		{
			["pk"] = new AttributeValue { S = streamId },
			["sk"] = new AttributeValue { N = version.ToString() },
			["eventId"] = new AttributeValue { S = eventId },
			["aggregateId"] = new AttributeValue { S = "agg-1" },
			["aggregateType"] = new AttributeValue { S = "Order" },
			["eventType"] = new AttributeValue { S = "OrderCreated" },
			["version"] = new AttributeValue { N = version.ToString() },
			["timestamp"] = new AttributeValue { S = DateTimeOffset.UtcNow.ToString("O") },
			["eventData"] = new AttributeValue { S = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"id\":1}")) },
			["metadata"] = new AttributeValue { NULL = true }
		};
	}

	[MessageName("Test.Es.DynamoDbTestDomainEvent")]
	private sealed record TestDomainEvent(string EventId) : IDomainEvent
	{
		public string AggregateId => "agg-1";
		public long Version => 1;
		public DateTimeOffset OccurredAt => DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata => null;
	}
}
