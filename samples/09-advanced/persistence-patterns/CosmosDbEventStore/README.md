# Cosmos DB Event Store Sample

This sample demonstrates how to use **Azure Cosmos DB** as an event store with **Excalibur.EventSourcing**.

Each new domain event needs its own stable `EventId`. A batch that repeats an identity
is rejected before Cosmos DB access, including when the two payloads differ. For a retry
of the same append, retain its original ordered events and identities; generating new
IDs does not reconcile an uncertain commit. The repository handles event encoding.

## Features

- **Cosmos DB Event Store** - Persistent event storage with global distribution
- **Partition Key Strategy** - Events partitioned by stream ID for optimal performance
- **Transactional Batch** - Atomic writes for multiple events
- **Change Feed Support** - Available in the provider; this program does not demonstrate a subscription
- **Local Development** - Works with Cosmos DB Emulator

## Prerequisites

### Option 1: Cosmos DB Emulator (Local Development)

```bash
# Install the emulator
winget install Microsoft.Azure.CosmosEmulator

# Or download from:
# https://aka.ms/cosmosdb-emulator
```

The emulator runs at `https://localhost:8081/` with a well-known key.

### Option 2: Azure Cosmos DB (Cloud)

1. Create a Cosmos DB account in the Azure Portal
2. Select "NoSQL" API
3. Copy the connection string to `appsettings.json`

## Running the Sample

```bash
# Build
dotnet build

# Real persistence: configure CosmosDb__ConnectionString first, including for the emulator
dotnet run -- --real

# Offline illustration: explicitly selected, no database operations
dotnet run -- --illustrative
```

The default is real mode. Connection, reload and state-verification failures exit unsuccessfully;
they never switch to illustrative output. Real operations share a 60-second cancellation deadline.
The sample verifies the reloaded account's identity, balance, status, transaction count and version
using a fresh service provider and repository.
Configured emulator credentials are preserved. Set the emulator's connection string explicitly;
the sample does not supply account credentials. `DatabaseName` and `ContainerName` are used by the
database initialization and event-store configuration.

Use a fresh container for the event-store admission protocol. The first creator
publishes a non-expiring manifest; restarts validate it. Existing unmarked
containers are refused even when empty, and incomplete provisioning is never
recovered by silently deleting or adopting a container. Let the sample provision
its fresh container; afterward it can be reused by the same protocol.

The account must report exactly one writable region and retain that topology
while writers are active. Quiesce and restart writers after topology changes.
Each append atomically advances a retained stream head and creates up to **99
events**. Payload expiration does not reset the head. Ordinary reads still use
the account's consistency model; partitioning alone does not provide strong reads.

## Configuration

### appsettings.json

```json
{
  "CosmosDb": {
    "ConnectionString": "your-connection-string",
    "DatabaseName": "events",
    "ContainerName": "events"
  }
}
```

### Environment Variables

```bash
# Override connection string
export CosmosDb__ConnectionString="AccountEndpoint=https://..."
```

## Partition Key Strategy

Events are partitioned by **stream ID**, which is the owning tenant followed by the aggregate type and id:

```
/streamId = "t:__default__:BankAccountAggregate:12345678-1234-1234-1234-123456789abc"
```

This sample runs single-tenant, so the tenant segment is the framework's default tenant identifier. A
multi-tenant host resolves a real tenant and gets a different partition per tenant.

### Why Stream ID?

| Benefit | Description |
|---------|-------------|
| **Atomic Admission** | The stream head and events advance in one conditional transaction |
| **Efficient Queries** | Loading an aggregate reads one partition |
| **Transactional Writes** | Multiple events can be written atomically |
| **Optimistic Concurrency** | Version conflicts detected per stream |
| **Tenant Confinement** | The tenant is part of the key, so two tenants holding the same aggregate id get separate partitions and separate version sequences |

The event store requires exactly `/streamId`; both configuration and the physical
container are validated. Use separate projection containers for reporting layouts.

### Verify the real sample

With Docker running, execute from the repository root:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj -p:BuildExamplesAndTests=true --filter FullyQualifiedName~CosmosDbConsumerSampleShould
```

This runs the same `CosmosDbSample.RunAsync` flow as the console entry point against
the pinned emulator. Only configuration and client creation are supplied by the
harness. Each service provider owns a fresh client; the second provider reloads
and verifies persisted account state. The harness reuses the fixture's certificate
and endpoint handling without changing machine trust settings. The sample's
`MaxBatchSize=100` is a change-feed page hint, separate from the 99-event append limit.

## Code Walkthrough

### 1. Configure Cosmos DB Client

```csharp
services.AddSingleton(_ =>
{
    var options = new CosmosClientOptions
    {
        ConnectionMode = ConnectionMode.Direct,
        SerializerOptions = new CosmosSerializationOptions
        {
            PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase
        }
    };

    return new CosmosClient(connectionString, options);
});
```

### 2. Add Event Sourcing with Cosmos DB Event Store

```csharp
services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es =>
    {
        es.UseCosmosDb(cosmos => cosmos.ContainerName("events"));
        es.AddRepository<BankAccountAggregate, Guid>(
            id => new BankAccountAggregate(id));
    }));

// Advanced event store options via post-configure
services.Configure<CosmosDbEventStoreOptions>(options =>
{
    options.PartitionKeyPath = "/streamId";
    options.CreateContainerIfNotExists = true;
    options.ContainerThroughput = 400;
});
```

### 4. Use the Repository

```csharp
var repository = provider.GetRequiredService<
    IEventSourcedRepository<BankAccountAggregate, Guid>>();

// Create aggregate
var account = BankAccountAggregate.Open(
    Guid.NewGuid(), "Jane Doe", "Savings", 1000m);
await repository.SaveAsync(account, cancellationToken);

// Load and modify
var loaded = await repository.GetByIdAsync(accountId, cancellationToken);
loaded.Deposit(500m, "Paycheck");
await repository.SaveAsync(loaded, cancellationToken);
```

## Event Document Structure

Events are stored as JSON documents:

```json
{
  "id": "t:__default__:BankAccountAggregate:abc123:1",
  "streamId": "t:__default__:BankAccountAggregate:abc123",
  "eventId": "evt-456",
  "aggregateId": "abc123",
  "aggregateType": "BankAccountAggregate",
  "eventType": "AccountOpened",
  "version": 1,
  "timestamp": "2026-01-22T12:00:00Z",
  "eventData": "...",
  "metadata": "...",
  "isDispatched": false,
  "_etag": "..."
}
```

## Change Feed Subscription

A raw stream of event documents for your own handlers. It does not drive the framework's projection
processing, which needs a gapless global position this store does not assign.

```csharp
var eventStore = provider.GetRequiredService<IEventStore>();
var changeFeed = (ICloudNativeEventStoreChangeFeed?)eventStore.GetService(typeof(ICloudNativeEventStoreChangeFeed))
    ?? throw new NotSupportedException("The configured store has no change feed.");

await using var subscription = await changeFeed.SubscribeToChangesAsync(options: null, cancellationToken);

await foreach (var evt in subscription.ReadChangesAsync(cancellationToken))
{
    // Update read model / projection
    Console.WriteLine($"Event: {evt.EventType} seq#{evt.SequenceNumber}");
}
```

## Performance Considerations

### Request Units (RU/s)

The earlier RU costs and provisioning values below are unverified illustrative estimates, not measured sample costs or universal production sizing. Costs depend on payloads, indexing, queries and account configuration; measure request charges and workload demand.

| Operation | Typical RU Cost |
|-----------|-----------------|
| Point read (by ID) | 1 RU |
| Write single event | 5-10 RU |
| Query by stream ID | 2-5 RU |
| Cross-partition query | 50+ RU |

### Earlier Illustrative Provisioning Values

| Scenario | Throughput |
|----------|------------|
| Development | 400 RU/s (minimum) |
| Low traffic | 1,000 RU/s |
| Production | 10,000+ RU/s or autoscale |

### Best Practices

1. **Evaluate Direct mode** against deployment requirements and measure latency
2. **Enable autoscale** for variable workloads
3. **Set TTL** for temporary data (e.g., saga state)
4. **Monitor RU consumption** in Azure Portal

## Troubleshooting

### "Unable to connect to localhost:8081"

The emulator is not running. Start it from:
- Windows: Start Menu > Azure Cosmos DB Emulator
- Command line: `%ProgramFiles%\Azure Cosmos DB Emulator\CosmosDB.Emulator.exe`

### "Request rate is large"

You've exceeded the provisioned throughput. Options:
1. Increase RU/s in Azure Portal
2. Enable autoscale
3. Add retry logic with backoff

### "Certificate error"

The emulator uses a self-signed certificate. The Docker integration command above
supplies the fixture's emulator transport, including certificate handling and
mapped-port rewriting. Use that command for isolated verification without changing
machine trust settings. Production clients use normal certificate validation.

## Related Samples

- [SQL Server Event Store](../SqlServerEventStore/) - Alternative provider
- [Snapshot Strategies](../SnapshotStrategies/) - Performance optimization
- [Event Upcasting](../../advanced/Versioning.Examples/EventUpcasting/) - Schema evolution
- [EventSourcingIntro](../../../01-getting-started/EventSourcingIntro/) - CQRS basics

## Learn More

- [Azure Cosmos DB Documentation](https://learn.microsoft.com/azure/cosmos-db/)
- [Cosmos DB Emulator](https://learn.microsoft.com/azure/cosmos-db/local-emulator)
- [Event Sourcing Patterns](https://learn.microsoft.com/azure/architecture/patterns/event-sourcing)
