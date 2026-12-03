# Excalibur.EventSourcing.CosmosDb

Azure Cosmos DB event store implementation for Excalibur event sourcing.

## Features

- **Partition-aware event storage** using an escaped tenant/type/aggregate composite as the `/streamId` partition key
- **Transactional batch support** for atomic event appending
- **Change feed integration** for event streaming
- **Optimistic concurrency** with version-based conflict detection
- **Auto-provisioning** of containers with configurable throughput

## Installation

```bash
dotnet add package Excalibur.EventSourcing.CosmosDb
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseCosmosDb(cosmos => cosmos
        .ConnectionString("AccountEndpoint=...;AccountKey=...")
        .DatabaseName("mydb")
        .ContainerName("events"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseCosmosDb(cosmos => cosmos.BindConfiguration("CosmosDbEventStore"))));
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
            events.ToList(),
            expectedVersion,
            ct);

        if (!result.Success)
        {
            // Unknown is not proof of rollback. Preserve this operation and its event IDs
            // for reconciliation; do not create replacement IDs and blindly append again.
            // ConcurrencyConflict requires reloading before making a new decision.
        }
    }
}
```

## Cloud-Native Features

The events container must use the exact, case-sensitive partition path `/streamId`.
The store builds a tenant-qualified stream identifier and uses that value for
document partition keys and atomic writes. A different path cannot be substituted
through `CosmosDbEventStoreOptions.PartitionKeyPath`: options validation and direct
store construction reject it before making a provider request. Provision existing
containers with the same path; validating configuration does not verify an
already provisioned container's physical schema.

## Change Feed Subscription

The change feed is a raw, provider-ordered stream of event documents for your own handlers. It does not
drive the framework's projection processing: async, inline and rebuild projections need a gapless global
position, which this store does not assign, so a host that enables them over this store is refused at
startup.

```csharp
var changeFeed = (ICloudNativeEventStoreChangeFeed?)
    _eventStore.GetService(typeof(ICloudNativeEventStoreChangeFeed))
    ?? throw new NotSupportedException("The configured store has no change feed.");
await using var subscription = await changeFeed.SubscribeToChangesAsync(options: null, ct);
await subscription.StartAsync(ct);

await foreach (var change in subscription.ReadChangesAsync(ct))
{
    // Process event change
    Console.WriteLine($"Event: {change.Document?.EventType}");
}
```

## Append results and retry evidence

An append is limited to **99 events** in one atomic operation: one of Cosmos DB's
100 transactional operations conditionally advances the stream head. Single-event
appends use the same transaction. Retry the same ordered events
with the original expected version and stable event IDs. `AlreadyCommitted` requires every
original version slot to match the captured stream, event ID, original expected version and
batch size. A subset, reordered list, or combination of independent commits is not that operation.
Missing or unreadable evidence returns `Unknown`; legacy documents without batch metadata
cannot establish a complete retry. Keep the event data associated with an ID immutable:
this witness is not a payload hash or a permanent event-ID ownership registry.

The cloud API returns a session token with a recognized retry, read from the final verified
item. Carry that token into session-consistent reads when moving across client instances.
Append admission uses an ETag-conditional head update. When a read observes a
different version, a successful conditional validation write establishes that
version before classifying the precondition. A stale ETag causes a bounded retry;
exhausted contention or lost acknowledgements remain `Unknown`. Incomplete retry
evidence still cannot prove an earlier attempt committed. Ordinary reads retain
the account/request consistency model; they are not globally linearizable reads.

### Provisioning and retained stream heads

Use a **fresh events container** for this protocol. With the default
`CreateContainerIfNotExists=true`, only the caller that receives Cosmos's
container-created response publishes the immutable protocol manifest. Other
callers validate that manifest before admitting writes. An existing unmarked
container is refused even if a query says it is empty. A crash or lost creation
acknowledgement before manifest publication requires explicit deployment recovery;
the provider never adopts, deletes, or recreates that container automatically.
Once provisioned, applications can set `CreateContainerIfNotExists=false`.

Initialization verifies the physical `/streamId` partition path and exactly one
reported writable region. Keep that topology stable while writers are active;
quiesce and restart writers to revalidate after topology changes. This check does
not inspect the SDK's internal multiple-write-locations flag. Multi-write-region
operation is outside this protocol's concurrency guarantee.

The manifest and stream heads have `ttl=-1`, even when event payloads expire.
The store's version reads use the retained head, so expired payloads cannot reset
the admission version. Do not delete heads or write into the reserved metadata
namespace outside this protocol. Administrative deletion, restoration and
incarnation changes require a separate coordinated procedure. Store load and
change-feed APIs exclude these metadata documents. Versions above
9,007,199,254,740,991 are rejected to preserve exact JSON numeric representation.

The real-emulator regression cases are in
`tests/integration/Excalibur.Integration.Tests/Data/EventStore/CosmosDbAppendRetryWitnessShould.cs`.
From the repository root, with Docker available:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj -p:BuildExamplesAndTests=true --filter FullyQualifiedName~CosmosDbAppendRetryWitnessShould
```

These cases cover ordered identity, missing evidence, tenant capture, the 99-event limit,
session-token propagation, and unrelated uniqueness failures. They do not certify the
provider for NativeAOT. The package currently declares `IsAotCompatible=false` because its
Cosmos SDK path requires reflection; a source-generated payload serializer alone does not
verify the complete transport/storage path.

Change-feed subscriptions support calling `StopAsync` before `DisposeAsync`,
including repeated stops. Dispose subscriptions with `await using` to release
their iterator resources. Stopping does not support restarting the subscription
or guarantee that its background polling task has finished.

`CosmosDbHeadAdmissionShould` exercises metadata filtering through the real
change feed and the stop-then-dispose sequence, as well as container admission,
retained stream versions, stale ETags, and competing writers.

## Requirements

- .NET 10.0+
- Azure Cosmos DB account
- `Excalibur.Data.CosmosDb` for connection management

## License

See LICENSE files in repository root.
