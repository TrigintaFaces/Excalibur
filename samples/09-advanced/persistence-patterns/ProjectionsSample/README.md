# Projections Sample

This sample demonstrates how to build **CQRS read models (projections)** from event-sourced aggregates using the Excalibur framework.

## Overview

Projections are read-optimized views of event-sourced data. They transform domain events into denormalized read models that support fast queries, without the complexity of replaying events for every read.

## Quick Start

```bash
dotnet run --project samples/09-advanced/persistence-patterns/ProjectionsSample
```

## Key Concepts

### 1. IProjection<TKey> - Read Model Interface

```csharp
public interface IProjection<out TKey> where TKey : notnull
{
    TKey Id { get; }
    long Version { get; }
    DateTimeOffset LastModified { get; }
}
```

All projections implement this interface, providing a consistent contract for identity, versioning, and modification tracking.

### 2. IProjectionStore<T> - Storage Abstraction

```csharp
public interface IProjectionStore<TProjection> where TProjection : class
{
    Task<TProjection?> GetByIdAsync(string id, CancellationToken ct);
    Task UpsertAsync(string id, TProjection projection, CancellationToken ct);
    Task DeleteAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<TProjection>> QueryAsync(
        IDictionary<string, object>? filters,
        QueryOptions? options,
        CancellationToken ct);
    Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken ct);
}
```

Multiple storage backends are available:
- `SqlServerProjectionStore` - SQL Server with JSON columns
- `PostgresProjectionStore` - PostgreSQL with JSONB
- `MongoDbProjectionStore` - MongoDB document store
- `CosmosDbProjectionStore` - Azure Cosmos DB
- `ElasticSearchProjectionStore` - Elasticsearch for full-text search

## Projection Patterns Demonstrated

### 1. Stored Projections (Builder API)

The sample uses `.Inline()` for the product catalog and `.Async()` for the category summary. Inline waits within a bound after events commit and registers recovery automatically; inspect the save outcome rather than assuming the model is current. Async remains independently driven. Both use ordered positioned folds. For a continuous introduction, follow the [EventStore walkthrough](../../../../docs-site/docs/event-sourcing/walkthrough.md). The explicit Async pattern is:

```csharp
services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es =>
    {
        es.AddProjection<ProductCatalogProjection>(p => p
            .Async()
            .When<ProductCreated>((proj, e) =>
            {
                proj.Id = e.ProductId.ToString();
                proj.Name = e.Name;
                proj.Price = e.Price;
            })
            .When<ProductPriceChanged>((proj, e) =>
            {
                proj.Price = e.NewPrice;
            }));

        // WITHOUT THIS, NOTHING EVER WRITES THE PROJECTION ABOVE -- and nothing says so.
        es.EnableProjectionProcessing(options => options.SubscriptionScope = "orders/events/read-models");
    }));
```

**Pros:**
- Declarative -- no handler classes needed
- One writer applying in global-stream order, so two concurrent saves cannot overwrite each
  other's fold
- `SaveAsync` pays nothing for projection I/O

**Cons:**
- The read model is not updated by the save. A caller that must observe its own write carries the
  `SaveResult` into `IProjectionSessionReader.ReadAsync`, which reports `Fresh` or `BoundExpired`
- Something must run or drive the host. This sample is a console application, so it calls
  `IProjectionProcessor.ProcessPendingAsync` explicitly -- the same call a Function or Lambda makes

### 2. Multi-Stream Projections (KeyedBy)

Use `KeyedBy<TEvent>()` to aggregate data from multiple event streams into a single projection instance keyed by custom data (e.g., category name instead of aggregate ID):

```csharp
builder.AddProjection<CategorySummaryProjection>(p => p
    .Async()
    .KeyedBy<ProductCreated>(e => e.Category.ToUpperInvariant())
    .KeyedBy<ProductPriceChanged>(e => e.Category.ToUpperInvariant())
    .When<ProductCreated>((proj, e) =>
    {
        proj.CategoryName = e.Category;
        proj.TotalProducts++;
        // ...
    })
    .When<ProductPriceChanged>((proj, e) =>
    {
        proj.ProductPrices[e.ProductId.ToString()] = e.NewPrice;
        // ...
    }));
```

The framework uses the `KeyedBy` selector to derive the projection ID from each event. All products in the same category share one `CategorySummaryProjection` instance, loaded and saved automatically during `SaveAsync()`.

This pattern is useful for:
- Dashboard summaries
- Category navigation
- Analytics and reporting

> **Before you key a projection by anything other than the aggregate id, read this.** A `KeyedBy`
> projection folds events from many aggregates into one row, so it has no aggregate id to erase by. When
> a data subject's events are erased, the framework clears a projection keyed by aggregate id, and it
> **cannot** clear this one — whatever the subject's events already contributed to the shared row stays
> there. Nothing in the sample above hits that, because a category summary holds counts and prices
> rather than personal data. It matters the moment a keyed projection folds in a name, an address, an
> email, or anything else that identifies a person.
>
> The framework does not hide this from you. It reports such a projection as **uncovered** rather than
> reporting the erasure complete, so an erasure certificate never claims a clean sweep over a read model
> that still holds the subject's material, and you can ask before you erase which projections are
> uncovered. What the framework cannot do is clear the row for you.
>
> So if a keyed projection will hold personal data, design the clearing yourself — recompute the row
> from the surviving events after an erasure, or keep the personal fields out of the shared row and join
> them from an aggregate-keyed projection that erasure does reach.

### 3. Checkpoint Tracking

Track progress for async projections:

```csharp
public record ProjectionCheckpoint
{
    public string ProjectionName { get; set; }
    public long LastPosition { get; set; }           // Global event position
    public DateTimeOffset LastProcessedAt { get; set; }
    public long TotalEventsProcessed { get; set; }
}
```

Checkpoints enable:
- Resume after restarts
- Rebuild from scratch
- Gap detection and recovery

### 4. Projection Rebuild

Rebuild a projection through the framework's rebuild service rather than replaying the store by hand.
It clears the projection, replays every event in global order, records durable progress so a restarted
host resumes, and fences the rebuild so two hosts never rebuild the same projection at once. The fence needs a
registered leader election; on a host that is the only one that ever rebuilds the projection, set
`ProjectionRebuildOptions.SingleHost` instead, or the rebuild is refused:

```csharp
var rebuild = services.GetRequiredService<IProjectionRebuildService>();
await rebuild.RebuildAsync<CategorySummaryProjection>(ct);
```

`Program.cs` simulates the steps with the sample's own checkpoint store so you can see them in the console
output; a real host calls `RebuildAsync` as shown above.

## Querying Projections

The `IProjectionStore<T>` supports rich querying:

```csharp
// Filter by property
var electronics = await store.QueryAsync(
    new Dictionary<string, object> { ["Category"] = "Electronics" },
    null, ct);

// Pagination and sorting
var topProducts = await store.QueryAsync(
    null,
    new QueryOptions(Skip: 0, Take: 10, OrderBy: "Price", Descending: true),
    ct);

// Advanced operators (SQL Server, PostgreSQL)
var affordable = await store.QueryAsync(
    new Dictionary<string, object> { ["Price:lt"] = 100 },
    null, ct);
```

Supported filter operators:
| Operator | Example | Description |
|----------|---------|-------------|
| (default) | `["Status"] = "Active"` | Equality |
| `:gt` | `["Price:gt"] = 100` | Greater than |
| `:gte` | `["Price:gte"] = 100` | Greater than or equal |
| `:lt` | `["Price:lt"] = 1000` | Less than |
| `:lte` | `["Price:lte"] = 1000` | Less than or equal |
| `:neq` | `["Status:neq"] = "Deleted"` | Not equals |
| `:in` | `["Tags:in"] = ["A", "B"]` | In collection |
| `:contains` | `["Name:contains"] = "test"` | String contains |

## Project Structure

```
ProjectionsSample/
├── Domain/
│   ├── Events.cs              # Domain events (all carry Category for KeyedBy)
│   └── ProductAggregate.cs    # Event-sourced aggregate
├── Projections/
│   ├── ProductCatalogProjection.cs          # Product read model (single-stream)
│   ├── ProductCatalogProjectionHandler.cs   # DI-resolved event handlers
│   └── CategorySummaryProjection.cs         # Multi-stream projection (KeyedBy)
├── Infrastructure/
│   ├── InMemoryProjectionStore.cs   # Demo store implementation
│   └── ProjectionCheckpoint.cs      # Checkpoint tracking
├── Program.cs                 # Demo scenarios
└── README.md                  # This file
```

## Best Practices

### 1. Design for Queries
Design projections around specific query needs, not around aggregates:
```csharp
// Good: Designed for catalog listing
class ProductCatalogProjection { Name, Price, InStock, Category }

// Bad: Just mirroring the aggregate
class ProductProjection { Name, Price, Stock, IsActive, CreatedAt, ... }
```

### 2. Use Eventual Consistency
Use asynchronous projections when their visibility and recovery semantics fit; measure processing capacity and projection lag:
```csharp
// Async projection with separate worker
public class ProjectionWorker : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var checkpoint = await _checkpointStore.GetAsync(_projectionName, ct);

        await foreach (var @event in _eventStore.ReadFromAsync(checkpoint.Position, ct))
        {
            await _handler.HandleAsync(@event, ct);
            await _checkpointStore.SaveAsync(checkpoint with { Position = @event.Position }, ct);
        }
    }
}
```

### 3. Handle Idempotency
Projections should handle duplicate events gracefully:
```csharp
public Task HandleAsync(
    ProductCatalogProjection projection,
    ProductCreated @event,
    ProjectionHandlerContext context,
    CancellationToken ct)
{
    // The committed stream version lives in the projection context (the persistence envelope),
    // not on the event payload. Skip events already folded into this projection.
    if (projection.Version >= context.CommittedVersion)
    {
        return Task.CompletedTask; // Already processed
    }
    // ... process event, then record progress:
    projection.Version = context.CommittedVersion;
    return Task.CompletedTask;
}
```

### 4. Batch Checkpoint Updates
Don't checkpoint after every event:
```csharp
const int BatchSize = 100;
var count = 0;

await foreach (var @event in events)
{
    await handler.HandleAsync(@event, ct);

    if (++count % BatchSize == 0)
    {
        await checkpointStore.SaveAsync(checkpoint, ct);
    }
}

await checkpointStore.SaveAsync(checkpoint, ct); // Final save
```

## Dependencies

- `Excalibur.Dispatch.Abstractions` - Core interfaces
- `Excalibur.EventSourcing.Abstractions` - `IProjectionStore<T>`, `QueryOptions`
- `Excalibur.Domain` - `AggregateRoot<T>`
- `Microsoft.Extensions.Logging` - Logging

## Production Considerations

1. **Choose the right store** - Use SQL Server/PostgreSQL for transactional consistency, MongoDB/Cosmos for scalability, Elasticsearch for search
2. **Monitor checkpoint lag** - Track the gap between event store position and projection position
3. **Plan for rebuilds** - Design projection handlers to support full replay
4. **Consider snapshots** - For large projections, snapshot periodically to speed up rebuilds
5. **Use transactions** - When updating multiple projections from the same event, use transactions if available
