---
sidebar_position: 2
title: Repositories
description: Load and save aggregates with event-sourced repositories
---

# Event-Sourced Repositories

Repositories provide a high-level API for loading and saving event-sourced aggregates. They handle event store interactions, snapshot optimization, and concurrency control.

New to the framework? Start with the [EventStore walkthrough](walkthrough.md) to see these APIs in a running application.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.EventSourcing
  dotnet add package Excalibur.Domain
  ```
- Familiarity with [event stores](./event-store.md) and [domain modeling](../domain-modeling/entities.md)

## The Repository Interface

```csharp
public interface IEventSourcedRepository<TAggregate, TKey>
    where TAggregate : class, IAggregateRoot<TKey>, IAggregateSnapshotSupport
    where TKey : notnull
{
    // Load aggregate by ID (rehydrates from events/snapshot)
    Task<TAggregate?> GetByIdAsync(TKey aggregateId, CancellationToken cancellationToken);

    // Persist uncommitted events
    Task<SaveResult> SaveAsync(TAggregate aggregate, CancellationToken cancellationToken);

    // Save with ETag concurrency check (null skips validation)
    Task<SaveResult> SaveAsync(TAggregate aggregate, string? expectedETag, CancellationToken cancellationToken);

    // Check if aggregate exists
    Task<bool> ExistsAsync(TKey aggregateId, CancellationToken cancellationToken);
}
```

There is no `DeleteAsync`: an event stream is not deleted. End an aggregate's life by raising an event
that says so (see [Soft Delete](#soft-delete)), and use erasure for personal data.

## Basic Usage

### Loading Aggregates

```csharp
public class OrderService
{
    private readonly IEventSourcedRepository<Order, Guid> _repository;

    public async Task<OrderDto?> GetOrderAsync(Guid orderId, CancellationToken ct)
    {
        var order = await _repository.GetByIdAsync(orderId, ct);

        if (order is null)
            return null;

        return new OrderDto
        {
            Id = order.Id,
            Status = order.Status,
            Total = order.Total,
            Lines = order.Lines.Select(MapLine).ToList()
        };
    }
}
```

### Saving Aggregates

```csharp
public async Task CreateOrderAsync(CreateOrderCommand cmd, CancellationToken ct)
{
    // Create new aggregate (raises OrderCreated event)
    var order = new Order(cmd.OrderId, cmd.CustomerId);

    // Add lines (raises OrderLineAdded events)
    foreach (var line in cmd.Lines)
    {
        order.AddLine(line.ProductId, line.Quantity, line.UnitPrice);
    }

    // Save persists all uncommitted events
    await _repository.SaveAsync(order, ct);
}
```

### What a successful save tells you

`SaveAsync` returns a `SaveResult`. Event persistence and read-model freshness are separate outcomes:

| Projection mode | What the save waits for |
|---|---|
| `Async()` | Event persistence; projection processing continues independently. |
| `Inline()` | Event persistence, then a bounded wait for ordered projection processing. |
| `TransactionalInline(aggregateType)` | Events and the registered aggregate-local relational models commit together. |

For Inline, inspect `result.Projections`: `Attested` means projection completion was observed at save
time; `BoundExpired` means it was not confirmed within the bound. **The events remain committed in
either case.** Do not repeat the business command merely because its read model is behind. Use a
token-aware read through `IProjectionSessionReader`, or investigate the projection processor.

TransactionalInline is an explicit opt-in with dedicated read-model tables in the same relational
database, available starting in `10.0.0-alpha.21`.
Sharing a database does not make ordinary Inline transactional. A transactional projection
failure rolls back that append and its model writes. Other Async/Inline projections may still process
those events separately after a successful commit.

See [projection mode configuration and session reads](projections.md) for registration and read-side
examples. See [append outcomes and retry rules](event-store.md#two-different-failures-two-different-retries)
for the distinction between a real concurrency conflict and a lost acknowledgement.

### Modifying Aggregates

```csharp
public async Task AddLineToOrderAsync(Guid orderId, LineDto line, CancellationToken ct)
{
    // Load current state
    var order = await _repository.GetByIdAsync(orderId, ct)
        ?? throw new OrderNotFoundException(orderId);

    // Make changes (raises events)
    order.AddLine(line.ProductId, line.Quantity, line.UnitPrice);

    // Save new events
    await _repository.SaveAsync(order, ct);
}
```

## Optimistic Concurrency

### Using ETags

ETags prevent lost updates when multiple processes modify the same aggregate:

```csharp
public async Task UpdateOrderAsync(Guid orderId, UpdateRequest request, CancellationToken ct)
{
    var order = await _repository.GetByIdAsync(orderId, ct)
        ?? throw new OrderNotFoundException(orderId);

    // Capture ETag before modifications
    var originalETag = order.ETag;

    // Make changes
    order.UpdateShippingAddress(request.Address);

    try
    {
        // Save with ETag check
        await _repository.SaveAsync(order, originalETag, ct);
    }
    catch (ConcurrencyException)
    {
        // Another process modified the order
        throw new ConflictException("Order was modified by another process");
    }
}
```

### Automatic Concurrency (Version-Based)

The repository can use version numbers for concurrency:

```csharp
// Repository internally serializes the pending events once, then appends them:
var id = order.Id.ToString();
await eventStore.AppendAsync(
    aggregateId: id,
    aggregateType: "Order",
    events: encoder.Encode(order.GetUncommittedEvents(), id, "Order"),
    expectedVersion: order.Version - 1,  // the committed version; fails if another writer moved it
    cancellationToken: ct);
```

## Repository Registration

### Using the Builder (Recommended)

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    // With explicit factory
    builder.AddRepository<Order, Guid>(id => new Order());

    // Or use static Create method (aggregate must implement IAggregateRoot<TAggregate, TKey>)
    builder.AddRepository<Order, Guid>();  // Uses Order.Create(id)

    // String-keyed aggregates
    builder.AddRepository<Customer>(id => new Customer(id));
}));
```

### Generic Registration

For simple scenarios without factories:

```csharp
builder.Services.AddSingleton(typeof(IEventSourcedRepository<,>),
    typeof(EventSourcedRepository<,>));
```

## Advanced Operations

### Checking Existence

```csharp
public async Task<bool> CanCreateOrderAsync(Guid orderId, CancellationToken ct)
{
    // Asks the store for the stream's highest version when it can; otherwise loads the stream.
    return !await _repository.ExistsAsync(orderId, ct);
}
```

### Querying Aggregates

`IEventSourcedRepository` is a **write-side** contract following CQRS principles. It does not include query methods. For read workloads, use a separate read model or projection store.

> **Note:** For production query workloads, use [Projections](./projections.md) or a dedicated read model rather than querying the event store directly.

### Soft Delete

```csharp
public async Task CancelOrderAsync(Guid orderId, string reason, CancellationToken ct)
{
    var order = await _repository.GetByIdAsync(orderId, ct)
        ?? throw new OrderNotFoundException(orderId);

    // Cancel raises OrderCancelled event
    order.Cancel(reason);

    await _repository.SaveAsync(order, ct);
}

// In aggregate:
public void Cancel(string reason)
{
    if (Status == OrderStatus.Shipped)
        throw new InvalidOperationException("Cannot cancel shipped order");

    RaiseEvent(new OrderCancelled(Id, reason, DateTime.UtcNow));
}
```

## Working with the Event Store Directly

For advanced scenarios, access the event store:

```csharp
// A read model of your own. `LoadAsync` returns `StoredEvent`; project it into
// whatever shape your API surfaces.
// `StoredEvent.EventType` carries the name the event declared with [MessageName] —
// see "Stable Message Names" in Domain Events.
public sealed record EventInfo
{
    public long Version { get; init; }
    public string EventType { get; init; } = string.Empty;
    public DateTimeOffset Timestamp { get; init; }
    public byte[]? EventData { get; init; }
}

public class OrderHistoryService
{
    private readonly IEventStore _eventStore;

    public async Task<IReadOnlyList<EventInfo>> GetOrderHistoryAsync(
        Guid orderId,
        CancellationToken ct)
    {
        var events = await _eventStore.LoadAsync(
            orderId.ToString(),
            "Order",
            ct);

        return events.Select(e => new EventInfo
        {
            Version = e.Version,
            EventType = e.EventType,
            Timestamp = e.Timestamp,
            EventData = e.EventData
        }).ToList();
    }
}
```

## Repository Patterns

### Unit of Work Pattern

Coordinate multiple aggregate changes:

```csharp
public class OrderPlacementService
{
    private readonly IEventSourcedRepository<Order, Guid> _orderRepo;
    private readonly IEventSourcedRepository<Inventory, string> _inventoryRepo;
    private readonly IUnitOfWork _unitOfWork;

    public async Task PlaceOrderAsync(PlaceOrderCommand cmd, CancellationToken ct)
    {
        var order = new Order(cmd.OrderId, cmd.CustomerId);

        foreach (var line in cmd.Lines)
        {
            // Reserve inventory
            var inventory = await _inventoryRepo.GetByIdAsync(line.ProductId, ct)
                ?? throw new ProductNotFoundException(line.ProductId);

            inventory.Reserve(line.Quantity, cmd.OrderId);

            // Add line to order
            order.AddLine(line.ProductId, line.Quantity, line.UnitPrice);
        }

        order.Submit();

        // Save all changes atomically
        await _unitOfWork.CommitAsync(ct);
    }
}
```

## Error Handling

### Common Exceptions

```csharp
try
{
    await _repository.SaveAsync(order, ct);
}
catch (ConcurrencyException ex)
{
    // Version mismatch - aggregate was modified
    _logger.LogWarning("Concurrency conflict for order {OrderId}", order.Id);
    throw new ConflictException("Order was modified");
}
catch (Exception ex) when (ex is not ConflictException)
{
    // Any other failure comes from the underlying store (for example SqlException or
    // NpgsqlException), so log it and let it propagate.
    _logger.LogError(ex, "Failed to save order {OrderId}", order.Id);
    throw;
}
```

`SaveAsync` does not report a missing aggregate: an aggregate that does not exist is `null` from
`GetByIdAsync`, not an exception. Check for it where you load:

```csharp
var order = await _repository.GetByIdAsync(orderId, ct)
    ?? throw new ResourceNotFoundException("Order", orderId.ToString());
```

### Retry Logic

```csharp
public async Task AddLineWithRetryAsync(
    Guid orderId,
    LineDto line,
    CancellationToken ct)
{
    var maxRetries = 3;

    for (int attempt = 1; attempt <= maxRetries; attempt++)
    {
        try
        {
            var order = await _repository.GetByIdAsync(orderId, ct)
                ?? throw new OrderNotFoundException(orderId);

            order.AddLine(line.ProductId, line.Quantity, line.UnitPrice);
            await _repository.SaveAsync(order, ct);
            return;
        }
        catch (ConcurrencyException) when (attempt < maxRetries)
        {
            _logger.LogWarning(
                "Concurrency conflict, attempt {Attempt} of {MaxRetries}",
                attempt, maxRetries);
            await Task.Delay(100 * attempt, ct);
        }
    }
}
```

## Performance Considerations

### Snapshot Integration

Repositories automatically use snapshots when available:

```csharp
// Repository internally:
// 1. Try to load latest snapshot
var snapshot = await _snapshotStore.GetLatestSnapshotAsync(aggregateId);

// 2. Load events since snapshot
var events = snapshot != null
    ? await _eventStore.LoadAsync(aggregateId, aggregateType, snapshot.Version, ct)
    : await _eventStore.LoadAsync(aggregateId, aggregateType, ct);

// 3. Apply snapshot, then remaining events
if (snapshot != null)
    aggregate.LoadFromSnapshot(snapshot);
aggregate.LoadFromHistory(events);
```

### Batch Loading

For scenarios requiring multiple aggregates:

```csharp
public async Task<IReadOnlyList<Order>> GetOrdersAsync(
    IEnumerable<Guid> orderIds,
    CancellationToken ct)
{
    var tasks = orderIds.Select(id => _repository.GetByIdAsync(id, ct));
    var orders = await Task.WhenAll(tasks);
    return orders.Where(o => o != null).ToList()!;
}
```

## Next Steps

- **[Snapshots](snapshots.md)** - Optimize loading for long-lived aggregates
- **[Projections](projections.md)** - Build read models from events
- **[Core Concepts](concepts.md)** - Event sourcing fundamentals

## See Also

- [Event Store](./event-store.md) — Understand how events are persisted and loaded
- [Aggregates](./aggregates.md) — Build the aggregates that repositories load and save
- [Repository Testing](../testing/repository-testing.md) — Test patterns for event-sourced repositories
- [Snapshots](./snapshots.md) — How repositories use snapshots to optimize aggregate loading
