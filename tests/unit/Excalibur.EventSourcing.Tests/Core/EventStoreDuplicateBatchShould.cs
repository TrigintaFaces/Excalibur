// Copyright (c) 2026 The Excalibur Project

using System.Runtime.CompilerServices;

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBv2;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.CosmosDb;
using Excalibur.EventSourcing.DynamoDb;
using Excalibur.EventSourcing.Firestore;
using Excalibur.EventSourcing.MongoDB;
using Excalibur.EventSourcing.Oracle;
using Excalibur.EventSourcing.Redis;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace Excalibur.EventSourcing.Tests.Core;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "STORE")]
public sealed class EventStoreDuplicateBatchShould
{
    [Theory]
    [InlineData("CosmosDb", false)]
    [InlineData("CosmosDb", true)]
    [InlineData("DynamoDb", false)]
    [InlineData("DynamoDb", true)]
    [InlineData("Firestore", false)]
    [InlineData("Firestore", true)]
    [InlineData("MongoDB", false)]
    [InlineData("MongoDB", true)]
    [InlineData("Oracle", false)]
    [InlineData("Oracle", true)]
    [InlineData("Redis", false)]
    [InlineData("Redis", true)]
    public async Task RejectDuplicateIdentitiesBeforeAccessingStorage(string provider, bool sameObject)
    {
        var store = CreateWithoutStorage(provider);
        var first = new EventData("event-1", "OrderPlaced", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
        var second = sameObject ? first
            : new EventData("event-1", "OrderPlaced", DateTimeOffset.UnixEpoch, new byte[] { 2 }, null);
        var enumerations = 0;

        IEnumerable<EventData> Events()
        {
            (++enumerations).ShouldBe(1, "The consumer-owned sequence must be captured once.");
            yield return first;
            yield return second;
        }

        var exception = await Should.ThrowAsync<ArgumentException>(
            () => store.AppendAsync("order-1", "Order", Events(), -1, CancellationToken.None).AsTask());

        exception.ParamName.ShouldBe("events");
        enumerations.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectOracleDuplicateIdentitiesBeforeTransactionalCallbacks(bool projections)
    {
        var store = (OracleEventStore)CreateWithoutStorage("Oracle");
        var first = new EventData("event-1", "OrderPlaced", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
        var callbacks = 0;
        var exception = await Should.ThrowAsync<ArgumentException>(async () =>
        {
            if (projections)
            {
                await store.AppendWithProjectionsAsync("order-1", "Order", new[] { first, first }, -1,
                    (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
            }
            else
            {
                await store.AppendWithOutboxStagingAsync("order-1", "Order", new[] { first, first }, -1,
                    (_, _) => { callbacks++; return ValueTask.CompletedTask; }, CancellationToken.None);
            }
        });
        exception.ParamName.ShouldBe("events");
        callbacks.ShouldBe(0);
    }

    // Every driver boundary is unusable. Invalid input must be rejected before initialization,
    // connection acquisition or command execution, without requiring any external service.
    private static IEventStore CreateWithoutStorage(string provider) => provider switch
    {
        "CosmosDb" => new CosmosDbEventStore(A.Fake<CosmosClient>(o => o.Strict()),
            Options.Create(new CosmosDbEventStoreOptions()), NullLogger<CosmosDbEventStore>.Instance,
            UntenantedContext.Instance),
        "DynamoDb" => new DynamoDbEventStore(A.Fake<IAmazonDynamoDB>(o => o.Strict()),
            A.Fake<IAmazonDynamoDBStreams>(o => o.Strict()), Options.Create(new DynamoDbEventStoreOptions()),
            NullLogger<DynamoDbEventStore>.Instance, UntenantedContext.Instance),
        "Firestore" => new FirestoreEventStore(Options.Create(new FirestoreEventStoreOptions()),
            NullLogger<FirestoreEventStore>.Instance, UntenantedContext.Instance),
        "MongoDB" => new MongoDbEventStore(Options.Create(new MongoDbEventStoreOptions
            { ConnectionString = "invalid-connection-string" }),
            NullLogger<MongoDbEventStore>.Instance, UntenantedContext.Instance),
        "Oracle" => new OracleEventStore(() => throw new InvalidOperationException("Storage accessed."),
            NullLogger<OracleEventStore>.Instance, UntenantedContext.Instance),
        "Redis" => new RedisEventStore(
            (ConnectionMultiplexer)RuntimeHelpers.GetUninitializedObject(typeof(ConnectionMultiplexer)),
            Options.Create(new RedisEventStoreOptions()), NullLogger<RedisEventStore>.Instance,
            UntenantedContext.Instance),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };
}
