---
sidebar_position: 4
title: Snapshot Setup
description: Configure snapshot strategies to optimize event replay performance
---

# Snapshot Setup

Snapshots store the current state of an aggregate, avoiding the need to replay all historical events. This is essential for aggregates with many events.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.EventSourcing
  dotnet add package Excalibur.EventSourcing.SqlServer  # or your provider
  ```
- Familiarity with [event stores](../event-sourcing/event-store.md) and [event store setup](./event-store-setup.md)

## Why Use Snapshots?

Without snapshots:
```
Load aggregate with 10,000 events
→ Replay all 10,000 events
→ Slow load time, high memory usage
```

With snapshots (every 100 events):
```
Load snapshot at version 9,900
→ Replay only 100 events
→ Fast load time, consistent performance
```

## Basic Setup

```csharp
// Configure event sourcing with provider and snapshot strategy in one builder
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.UseSqlServer(sql => sql.ConnectionString(connectionString));
    builder.AddRepository<OrderAggregate, Guid>();
    builder.UseIntervalSnapshots(100);  // Snapshot every 100 events
}));
```

## Snapshot Strategies

### Interval-Based (Recommended)

Create a snapshot every N events:

```csharp
builder.UseIntervalSnapshots(100);
```

| Event Count | Recommended Interval |
|-------------|---------------------|
| < 1,000 | 50-100 |
| 1,000 - 10,000 | 100-500 |
| > 10,000 | 500-1,000 |

### Time-Based

Create snapshots after a time interval:

```csharp
builder.UseTimeBasedSnapshots(TimeSpan.FromHours(1));
```

Useful when:
- Event frequency varies significantly
- You want predictable snapshot timing
- Aggregates receive bursts of events

### Size-Based

Create snapshots when event data exceeds a size threshold:

```csharp
builder.UseSizeBasedSnapshots(maxSizeInBytes: 1_000_000);  // 1 MB
```

Useful when:
- Events vary significantly in size
- Memory usage is a primary concern

### Composite Strategy

Combine multiple strategies with OR logic:

```csharp
builder.UseCompositeSnapshotStrategy(composite =>
{
    composite.AddIntervalStrategy(100)      // Every 100 events
             .AddTimeBasedStrategy(TimeSpan.FromHours(1))  // OR every hour
             .AddSizeBasedStrategy(500_000);  // OR when > 500 KB
});
```

### No Snapshots

For aggregates with few events:

```csharp
builder.UseNoSnapshots();
```

## Snapshot Storage

### Inline with Events

Store snapshots in the same database as events (default):

```csharp
// SQL Server stores snapshots in the Snapshots table alongside events
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UseSqlServer(opts => opts.ConnectionString(connectionString));
}));
```

### Separate Store

Use a different storage backend for snapshots:

:::info A built-in snapshot manager is registered when you configure a snapshot trigger
Snapshot **stores** ship for Redis, SQL Server, Postgres, Oracle, SQLite, MongoDB, Cosmos DB,
DynamoDB, Firestore and in-memory. Calling `UseIntervalSnapshots`, `UseTimeBasedSnapshots`,
`UseSizeBasedSnapshots`, `UseCompositeSnapshotStrategy`, `AddSnapshotStrategy<T>` or
`UseAutoSnapshots` registers a built-in manager that asks the aggregate for its snapshot and reads
and writes the registered snapshot store. You do not need to write one.

- With **no trigger configured** (or `UseNoSnapshots()`), no manager is registered and the
  repository performs no snapshot read and no snapshot write.
- With a trigger configured and **no snapshot store registered**, each due snapshot fails and is
  logged as a warning; the save itself still succeeds. Nothing fails at startup.
- A strategy registered directly on `IServiceCollection`, rather than through the builder methods
  above, does not register the built-in manager.
- `UseSnapshotManager<T>` replaces the built-in manager with your own type, in either call order.
:::

```csharp
// Register event store and a snapshot store
services.AddSqlServerEventStore(opts => opts.ConnectionString = connectionString);

services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    // Registers the built-in manager over the snapshot store
    builder.UseIntervalSnapshots(100);

    // Optional: replace it with your own
    // builder.UseSnapshotManager<MySnapshotManager>();
}));
```

## Implementing Snapshot Methods

Your aggregate must override the snapshot methods from `AggregateRoot`. The `ISnapshot` interface uses `ReadOnlyMemory<byte> Data` for serialized state (ensuring immutability) — you define a domain state type and serialize it:

```csharp ignore
[MessageName("Order")]
public class Order : AggregateRoot<OrderId>
{
    public string CustomerId { get; private set; }
    public OrderStatus Status { get; private set; }
    public decimal TotalAmount { get; private set; }
    private readonly List<OrderItem> _items = new();

    // Override to create snapshot from current state
    public override ISnapshot CreateSnapshot()
    {
        // Create domain state object (NOT ISnapshot)
        var state = new OrderSnapshotState
        {
            CustomerId = CustomerId,
            Status = Status,
            TotalAmount = TotalAmount,
            Items = _items.Select(i => new OrderItemState
            {
                Sku = i.Sku,
                Quantity = i.Quantity,
                UnitPrice = i.UnitPrice
            }).ToList()
        };

        // Serialize to bytes and wrap in Snapshot using factory method
        return Snapshot.Create(
            aggregateId: Id.ToString(),
            version: Version,
            data: JsonSerializer.SerializeToUtf8Bytes(state),
            aggregateType: nameof(Order));
    }

    // Override to restore state from snapshot
    protected override void ApplySnapshot(ISnapshot snapshot)
    {
        // Deserialize state from snapshot.Data
        var state = JsonSerializer.Deserialize<OrderSnapshotState>(snapshot.Data)
            ?? throw new InvalidOperationException("Failed to deserialize snapshot");

        CustomerId = state.CustomerId;
        Status = state.Status;
        TotalAmount = state.TotalAmount;
        _items.Clear();
        _items.AddRange(state.Items.Select(i => new OrderItem
        {
            Sku = i.Sku,
            Quantity = i.Quantity,
            UnitPrice = i.UnitPrice
        }));
    }
}

// Domain state to be serialized — NOT ISnapshot
public record OrderSnapshotState
{
    public string CustomerId { get; init; } = string.Empty;
    public OrderStatus Status { get; init; }
    public decimal TotalAmount { get; init; }
    public List<OrderItemState> Items { get; init; } = new();
}

public record OrderItemState
{
    public string Sku { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public decimal UnitPrice { get; init; }
}
```

## Custom Snapshot Strategy

Implement `ISnapshotStrategy` for custom logic:

```csharp
public class BusinessHoursSnapshotStrategy : ISnapshotStrategy
{
    public bool ShouldCreateSnapshot(IAggregateRoot aggregate)
    {
        // Only snapshot during off-peak hours
        var hour = DateTime.UtcNow.Hour;
        var isOffPeak = hour < 6 || hour > 22;

        return isOffPeak && aggregate.Version % 50 == 0;
    }
}

// Register
builder.AddSnapshotStrategy<BusinessHoursSnapshotStrategy>();
```

## Snapshot Manager

Control when snapshots are created:

```csharp
using Excalibur.Domain.Model;

public interface ISnapshotManager
{
    Task<ISnapshot> CreateSnapshotAsync<TAggregate>(
        TAggregate aggregate, CancellationToken cancellationToken);

    Task SaveSnapshotAsync(
        string streamId, ISnapshot snapshot, CancellationToken cancellationToken);

    Task<ISnapshot?> GetLatestSnapshotAsync(
        string streamId, CancellationToken cancellationToken);

    Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(
        ISnapshot snapshot, CancellationToken cancellationToken);
}
```

### Manual Snapshots

Force a snapshot outside normal strategy:

```csharp
// Resolves once a snapshot trigger is configured (the built-in manager) or you called
// UseSnapshotManager<T>; with neither, this throws because nothing supplies the interface.
var manager = services.GetRequiredService<ISnapshotManager>();

var snapshot = await manager.CreateSnapshotAsync(aggregate, ct);
await manager.SaveSnapshotAsync(streamId, snapshot, ct);
```

### Bulk Snapshot Creation

For existing aggregates without snapshots, snapshot each one through `ISnapshotManager` — the same two
calls as above, in a loop:

```csharp ignore
public sealed class SnapshotMigrationJob(
    IEventSourcedRepository<Order, OrderId> repository,
    ISnapshotManager snapshots)
{
    public async Task MigrateAsync(IReadOnlyList<string> aggregateIds, CancellationToken ct)
    {
        foreach (var id in aggregateIds)
        {
            var aggregate = await repository.GetByIdAsync(id, ct);
            if (aggregate is null)
            {
                continue;
            }

            var snapshot = await snapshots.CreateSnapshotAsync(aggregate, ct);
            await snapshots.SaveSnapshotAsync(id, snapshot, ct);
        }
    }
}
```

:::note Where the aggregate ids come from
`IEventStore` loads and appends a **named** stream, so it has no "give me every aggregate id" call. Use
`IGlobalStreamQuery` for that — it pages the global stream, and each `PositionedEvent` carries the
`StoredEvent.AggregateId` you need:

```csharp ignore
var seen = new HashSet<string>(StringComparer.Ordinal);
var position = GlobalStreamPosition.Start;

while (true)
{
    var batch = await globalStream.ReadAllAsync(position, maxCount: 500, ct);
    if (batch.Count == 0)
    {
        break;
    }

    foreach (var positioned in batch)
    {
        seen.Add(positioned.Event.AggregateId);
    }

    var last = batch[^1];
    position = new GlobalStreamPosition(last.GlobalPosition, last.Event.Timestamp);
}
```

`ReadAllAsync` is exclusive of the position you pass and ascending, so paging on the last position of
each batch terminates and never revisits an event. If a projection or your own table already tracks your
aggregates, read the ids from there instead — it is cheaper than a full scan.
:::

## Performance Considerations

### Snapshot Serialization

Choose efficient serialization:

```csharp
// Register your custom IEventSerializer implementation
builder.UseEventSerializer<MyCustomEventSerializer>();
```

| Serializer | Size | Speed | Human-Readable |
|------------|------|-------|----------------|
| JSON | Payload dependent | Workload dependent | Yes |
| MessagePack | Payload dependent | Workload dependent | No |
| MemoryPack | Payload dependent | Workload dependent | No |

Compare the complete snapshot representation and API; this guide establishes no
serializer ranking. Framework envelope observations do not measure snapshot workloads.

### Snapshot Size

Keep snapshots small:

```csharp
// DON'T: Include derived data
public record BadSnapshot
{
    public List<OrderItem> Items { get; init; }
    public decimal TotalAmount { get; init; }  // Can be computed from Items
}

// DO: Only include essential state
public record GoodSnapshot
{
    public List<OrderItem> Items { get; init; }
    // TotalAmount computed when needed
}
```

## Monitoring

### Snapshot Metrics

```csharp
services.AddOpenTelemetry()
    .WithMetrics(metrics =>
    {
        metrics.AddMeter("Excalibur.EventSourcing.SnapshotStore");
        metrics.AddMeter("Excalibur.EventSourcing.AutoSnapshot");
        metrics.AddMeter("Excalibur.EventSourcing.EventStore");
    });
```

`AddEventSourcingInstrumentation()` registers the tracing `ActivitySource` only. Metrics are subscribed by meter name, as above.

Meter `Excalibur.EventSourcing.SnapshotStore`:
- `excalibur.eventsourcing.snapshotstore.operations` — Counter of snapshot store operations, tagged `store.operation` (`get_snapshot`, `save_snapshot`, `delete_snapshots`, `delete_snapshots_older`), `operation.result` (`success` or `failure`), `store.provider` and `aggregate.type`
- `excalibur.eventsourcing.snapshotstore.duration` — Histogram in seconds over the same operations, carrying the same tags

Meter `Excalibur.EventSourcing.AutoSnapshot`:
- `excalibur.eventsourcing.auto_snapshot.evaluated` — Counter of auto-snapshot policy evaluations
- `excalibur.eventsourcing.auto_snapshot.created` — Counter of auto-snapshots created
- `excalibur.eventsourcing.auto_snapshot.failed` — Counter of auto-snapshot creation failures

Meter `Excalibur.EventSourcing.EventStore`:
- `excalibur.eventsourcing.eventstore.events_loaded` — Counter of events loaded from the store. After a snapshot this is the replayed tail, so it is the instrument behind "monitor replay counts" below.

Snapshot payload size is not instrumented.

### Health Check

Snapshot store health is monitored automatically when `HealthChecks.RegisterHealthChecks = true` in `SqlServerEventSourcingOptions` (default). See [Event Store Setup](./event-store-setup.md) for details.

## Best Practices

| Practice | Reason |
|----------|--------|
| Choose appropriate interval | Balance storage vs. replay time |
| Override snapshot methods | Required for snapshot support |
| Keep snapshots small | Faster serialization/deserialization |
| Monitor replay counts | Detect missing snapshot coverage |
| Test snapshot restoration | Ensure state is correctly restored |

## Troubleshooting

### Snapshot not being created

1. Verify aggregate overrides `CreateSnapshot()` and `ApplySnapshot()`
2. Check strategy threshold is being reached
3. Verify snapshot store is configured

### State mismatch after restore

1. Verify `CreateSnapshot()` captures all state
2. Verify `ApplySnapshot()` restores all state
3. Check for missing private fields

### Large snapshot size

1. Review what's included in snapshot
2. Remove derived/computed data
3. Consider more compact serialization

## See Also

- [Snapshots](../event-sourcing/snapshots.md) — Snapshot concepts and how they integrate with event sourcing
- [Event Store Setup](../configuration/event-store-setup.md) — Configure event stores and aggregate repositories
- [Aggregates](../event-sourcing/aggregates.md) — Aggregate root design, including snapshot method overrides
- [Event Sourcing Overview](../event-sourcing/index.md) — Introduction to event sourcing patterns in Excalibur
