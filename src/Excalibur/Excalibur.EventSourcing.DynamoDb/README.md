# Excalibur.EventSourcing.DynamoDb

AWS DynamoDB event store implementation for Excalibur event sourcing.

## Features

- **Partition-aware event storage** using an escaped tenant/type/aggregate composite as partition key
- **Transactional write support** for atomic event appending (up to 100 events)
- **DynamoDB Streams integration** for event streaming
- **Optimistic concurrency** with conditional writes
- **Auto-provisioning** of tables with configurable capacity modes

## Installation

```bash
dotnet add package Excalibur.EventSourcing.DynamoDb
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseDynamoDb(dynamo => dynamo
        .Region(RegionEndpoint.USEast1)
        .TableName("Events"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseDynamoDb(dynamo => dynamo.BindConfiguration("DynamoDbEventStore"))));
```

## Usage

The package registers `IEventStore`. Optional capabilities, such as the change feed, are resolved through
`IEventStore.GetService`:

```csharp
public class MyService
{
    private readonly IEventStore _eventStore;

    public MyService(IEventStore eventStore)
    {
        _eventStore = eventStore;
    }

    public async Task AppendEventsAsync(
        string aggregateId,
        IEnumerable<IDomainEvent> events,
        long expectedVersion,
        CancellationToken ct)
    {
        var result = await _eventStore.AppendAsync(
            aggregateId,
            "MyAggregate",
            events,
            expectedVersion,
            ct);

        if (!result.Success)
        {
            // Unknown is not proof of rollback. Preserve the operation and its original IDs
            // for reconciliation; do not blindly create replacement events.
            // Reload before making a new decision after a concurrency conflict.
        }
    }
}
```

## DynamoDB Streams Subscription

The change feed is a raw, provider-ordered stream of event documents for your own handlers. It does not
drive the framework's projection processing: async, inline and rebuild projections need a gapless global
position, which this store does not assign, so a host that enables them over this store is refused at
startup.

```csharp
var changeFeed = (ICloudNativeEventStoreChangeFeed?)
    _eventStore.GetService(typeof(ICloudNativeEventStoreChangeFeed))
    ?? throw new NotSupportedException("The configured store has no change feed.");
await using var subscription = await changeFeed.SubscribeToChangesAsync(null, ct);
await subscription.StartAsync(ct);

await foreach (var change in subscription.ReadChangesAsync(ct))
{
    // Process event change
    Console.WriteLine($"Event: {change.Document?.EventType}");
}
```

## Table Schema

The event store uses the following DynamoDB table schema:

| Attribute | Type | Description |
|-----------|------|-------------|
| pk | String (Partition Key) | Escaped tenant/type/aggregate stream identity |
| sk | Number (Sort Key) | Event version |
| eventId | String | Unique event identifier |
| aggregateId | String | Aggregate identifier |
| aggregateType | String | Aggregate type name |
| eventType | String | Event type name |
| version | Number | Event version |
| timestamp | String | ISO 8601 timestamp |
| eventData | String | Base64-encoded event data |
| metadata | String | Base64-encoded JSON metadata |
| batchExpectedVersion | Number | Original append precondition |
| batchEventCount | Number | Original append size |

## Retry identity and operational limits

Keep an append's ordered event IDs and original expected version stable across retries.
`AlreadyCommitted` requires an atomic `TransactGetItems` read of every original version
slot, matching tenant-qualified stream, aggregate identity, event IDs, version and original
batch metadata. Subsets, reordered events and combined independent commits do not match.
Missing or unreadable evidence remains `Unknown`; documents without batch metadata cannot
establish a complete retry. The witness is not a payload digest, permanent event-ID ownership
registry, or stream-incarnation protocol. Keep the data associated with an event ID immutable.

The transaction token hashes the complete captured ordered identity using length-prefixed
encoding. DynamoDB retains request tokens for ten minutes; changed request contents can
raise `IdempotentParameterMismatch`. The persisted witness is used beyond that token window.
The provider retains a maximum of 100 events per atomic append; AWS transaction size limits
also apply. Read guarantees are scoped to the table's account and Region, not asynchronous
replication across global-table regions.

IAM policies must permit `dynamodb:GetItem` for the identity attributes in the transactional
read. If a policy restricts `dynamodb:EnclosingOperation`, allow `TransactGetItems` as well as
the operations used for appending. A denied reconciliation read produces uncertainty rather
than a false success. See [AWS transaction IAM guidance](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis-iam.html).

The real LocalStack regression examples are in
`tests/integration/Excalibur.Integration.Tests/Data/EventStore/DynamoDbAppendRetryWitnessShould.cs`.
Run them from the repository root with Docker available:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj -p:BuildExamplesAndTests=true --filter FullyQualifiedName~DynamoDbAppendRetryWitnessShould
```

These provider regressions do not certify the entire DynamoDB SDK path for NativeAOT.

## Requirements

- .NET 10.0+
- AWS DynamoDB access (local or cloud)
- `Excalibur.Data.DynamoDb` for AWS SDK setup

## License

See LICENSE files in repository root.
