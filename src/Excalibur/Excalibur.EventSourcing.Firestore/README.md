# Excalibur.EventSourcing.Firestore

Google Cloud Firestore event store implementation for Excalibur event sourcing.

## Features

- **Document-based event storage** using an escaped tenant/type/aggregate composite as stream ID
- **Transactional writes** for atomic event appending with optimistic concurrency
- **Real-time listeners** for event change subscriptions
- **Optimistic concurrency** with version-based conflict detection
- **Emulator support** for local development

## Installation

```bash
dotnet add package Excalibur.EventSourcing.Firestore
```

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseFirestore(firestore => firestore
        .ProjectId("my-gcp-project")
        .CollectionName("events")
        .CredentialsPath("/path/to/credentials.json"))));
```

Or via configuration:

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseFirestore(firestore => firestore.BindConfiguration("FirestoreEventStore"))));
```

### Using the Emulator

For local development with the Firestore emulator:

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseFirestore(firestore => firestore
        .EmulatorHost("localhost:8080")
        .CollectionName("events"))));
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
            // for reconciliation instead of blindly creating replacement events.
            // Reload before making a new decision after a concurrency conflict.
        }
    }
}
```

## Real-time Subscription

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

## Document Schema

The event store uses the following Firestore document schema:

| Field | Type | Description |
|-------|------|-------------|
| streamId | String | Escaped tenant/type/aggregate stream identity |
| eventId | String | Unique event identifier |
| aggregateId | String | Aggregate identifier |
| aggregateType | String | Aggregate type name |
| eventType | String | Event type name |
| version | Number | Event version |
| timestamp | String | ISO 8601 timestamp |
| eventData | String | Base64-encoded event data |
| metadata | String | Base64-encoded metadata |
| batchExpectedVersion | Number | Original append precondition |
| batchEventCount | Number | Original append size |

## Append retries

Retry the same ordered event IDs with the original expected version. `AlreadyCommitted`
requires all original version slots to match the captured stream, aggregate identity,
event IDs, versions and original batch metadata in one transaction. A subset, reordered
list or combination of independent commits does not identify that original append.
Missing members remain uncertain; a stored, explicitly different original batch is a
conflict. Legacy documents without batch metadata cannot establish a complete retry.

Fresh appends use keyed admission reads and transactional `Create` operations; they do
not scan an index range across streams. Existing predecessor documents must match the
stream and expected version. An occupied later slot aborts the entire append, including
when an earlier slot has been deleted. An unreconciled transaction error, including
`AlreadyExists`, returns `Unknown` rather than proving that nothing committed.

`MaxBatchSize` bounds this provider's atomic append (default 500 events); service size and
time limits can reject smaller batches. The provider does not split one append into
multiple commits. The witness does not establish payload identity, permanent event-ID
ownership or a stream incarnation. Keep the data associated with an event ID immutable.

Runnable real-emulator regression examples are in
`tests/integration/Excalibur.Integration.Tests/Data/EventStore/FirestoreAppendRetryWitnessShould.cs`.
From the repository root with Docker available:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj -p:BuildExamplesAndTests=true --filter FullyQualifiedName~FirestoreAppendRetryWitnessShould
```

These provider tests do not certify the full Firestore SDK path for NativeAOT.

## Requirements

- .NET 10.0+
- Google Cloud Firestore access (or local emulator)
- `Excalibur.Data.Firestore` for GCP SDK setup

## License

See LICENSE files in repository root.
