---
sidebar_position: 1
title: Aggregates
description: Model domain boundaries with aggregate roots
---

# Aggregates

Aggregates are the primary building blocks for domain modeling. An aggregate is a cluster of domain objects that can be treated as a single unit for data changes. Every aggregate has a root entity (the **Aggregate Root**) that controls all access to objects within the aggregate.

## Before You Start

- **.NET 10.0**
- Install the required package:
  ```bash
  dotnet add package Excalibur.Domain
  ```
- Familiarity with [domain modeling concepts](./index.md) and [event sourcing](../event-sourcing/index.md)

## The AggregateRoot Base Class

Excalibur provides `AggregateRoot<TId>` as the base class for all aggregates:

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("Order")]
public class Order : AggregateRoot<Guid>
{
    protected override bool ApplyEventInternal(IDomainEvent change)
    {
        if (change is not OrderOpened opened) return false;
        Id = opened.OrderId;
        return true;
    }
}

[MessageName("Contoso.Orders.OrderOpened")]
public sealed record OrderOpened(Guid OrderId) : DomainEvent;
```

### Key Properties

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `TId` | Unique identifier for the aggregate |
| `Version` | `long` | Current version (event count) |
| `ETag` | `string?` | Concurrency token for optimistic locking |
| `AggregateType` | `string` | The stream name declared with `[MessageName]` |

### Key Methods

| Method | Purpose |
|--------|---------|
| `RaiseEvent(event)` | Record a new domain event |
| `GetUncommittedEvents()` | Get events pending persistence |
| `MarkEventsAsCommitted()` | Clear uncommitted events after save |
| `LoadFromHistory(events)` | Rehydrate from stored events |
| `CreateSnapshot()` | Create state snapshot (optional) |

## Creating Aggregates

### Constructor Pattern

Always emit events in constructors rather than setting state directly:

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("Order")]
public class Order : AggregateRoot<Guid>
{
    public string CustomerId { get; private set; } = string.Empty;
    public OrderStatus Status { get; private set; }

    // Parameterless constructor for rehydration
    public Order() { }

    // Domain constructor emits creation event
    public Order(Guid id, string customerId)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Order ID cannot be empty", nameof(id));

        if (string.IsNullOrWhiteSpace(customerId))
            throw new ArgumentException("Customer ID is required", nameof(customerId));

        RaiseEvent(new OrderCreated(id, customerId));
    }

    protected override bool ApplyEventInternal(IDomainEvent change)
    {
        if (change is not OrderCreated created) return false;
        Id = created.OrderId;
        CustomerId = created.CustomerId;
        Status = OrderStatus.Draft;
        return true;
    }
}

[MessageName("Contoso.Orders.OrderCreated")]
public sealed record OrderCreated(Guid OrderId, string CustomerId) : DomainEvent;

public enum OrderStatus { Draft, Shipped }
```

### Domain Events

Define events as immutable records extending `DomainEvent`:

```csharp
using Excalibur.Dispatch;

[MessageName("Contoso.Orders.OrderCreated")]
public record OrderCreated(Guid OrderId, string CustomerId) : DomainEvent;

[MessageName("Contoso.Orders.OrderLineAdded")]
public record OrderLineAdded(Guid OrderId, string ProductId, int Quantity, decimal UnitPrice) : DomainEvent;

[MessageName("Contoso.Orders.OrderSubmitted")]
public record OrderSubmitted(Guid OrderId) : DomainEvent;
```

`[MessageName]` declares the permanent name the event is stored and transmitted under. It is required on
every registered event type, and it is the one identity used by the event store, the outbox `MessageType`,
and the CloudEvents `type`. See [Stable Message Names](../event-sourcing/domain-events.md#stable-message-names).

The `DomainEvent` abstract record automatically provides:
- `EventId` - UUID v7 for time-ordered uniqueness
- `OccurredAt` - UTC timestamp (auto-generated)
- `Metadata` - Dictionary for cross-cutting concerns

A domain event carries only its own business data. The aggregate id is supplied to the event store when appending or loading events; the stream version is assigned by the store (`StoredEvent.Version` / `HistoricEvent`), never on the event payload.

## Event Application

Excalibur uses the **RaiseEvent/Apply** pattern with direct pattern matching for event application. Event application time depends on the event handlers and state changes; the current benchmark refresh establishes no per-event latency bound. For a detailed explanation of why this pattern was chosen over alternatives like `When/Apply`, see the [Event Application Pattern](../event-sourcing/event-application-pattern.md) guide.

```csharp
protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
{
    OrderCreated e => Apply(e),
    OrderLineAdded e => Apply(e),
    OrderSubmitted e => Apply(e),
    _ => false
};

private bool Apply(OrderCreated e)
{
    Id = e.OrderId;
    CustomerId = e.CustomerId;
    Status = OrderStatus.Draft;
    return true;
}

private bool Apply(OrderLineAdded e)
{
    _lines.Add(new OrderLine(e.ProductId, e.Quantity, e.UnitPrice));
    Total = _lines.Sum(l => l.Quantity * l.UnitPrice);
    return true;
}

private bool Apply(OrderSubmitted e)
{
    Status = OrderStatus.Submitted;
    return true;
}
```

## Enforcing Invariants

Aggregates are the natural place to enforce business rules:

```csharp
public void AddLine(string productId, int quantity, decimal unitPrice)
{
    // Invariant: Can only modify draft orders
    if (Status != OrderStatus.Draft)
        throw new InvalidOperationException("Can only add lines to draft orders");

    // Invariant: Positive quantities
    if (quantity <= 0)
        throw new ArgumentException("Quantity must be positive", nameof(quantity));

    // Invariant: Maximum lines limit
    if (_lines.Count >= 100)
        throw new InvalidOperationException("Order cannot have more than 100 lines");

    // Invariant: No duplicate products
    if (_lines.Any(l => l.ProductId == productId))
        throw new InvalidOperationException($"Product {productId} already in order");

    // All validations passed - emit event
    RaiseEvent(new OrderLineAdded(Id, productId, quantity, unitPrice));
}
```

## ID Types

Excalibur supports multiple ID types:

### String Keys (Default)

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("Customer")]
public class Customer : AggregateRoot
{
    protected override bool ApplyEventInternal(IDomainEvent change)
    {
        if (change is not CustomerOpened opened) return false;
        Id = opened.CustomerId;
        return true;
    }
}

[MessageName("Contoso.Customers.CustomerOpened")]
public sealed record CustomerOpened(string CustomerId) : DomainEvent;
```

### GUID Keys

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("Order")]
public class Order : AggregateRoot<Guid>
{
    protected override bool ApplyEventInternal(IDomainEvent change)
    {
        if (change is not OrderOpened opened) return false;
        Id = opened.OrderId;
        return true;
    }
}

[MessageName("Contoso.Orders.OrderOpened")]
public sealed record OrderOpened(Guid OrderId) : DomainEvent;
```

### Strongly-Typed IDs

For maximum type safety, use custom ID types:

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

var orderId = OrderId.New();
var order = new Order(orderId, "CUST-123");

// Define the ID type
public readonly record struct OrderId(Guid Value)
{
    public static OrderId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString();
}

// Use in aggregate
[StreamName("Order")]
public class Order : AggregateRoot<OrderId>
{
    public Order(OrderId id, string customerId)
    {
        RaiseEvent(new TypedOrderCreated(id, customerId));
    }

    public string CustomerId { get; private set; } = string.Empty;

    protected override bool ApplyEventInternal(IDomainEvent change)
    {
        if (change is not TypedOrderCreated created) return false;
        Id = created.OrderId;
        CustomerId = created.CustomerId;
        return true;
    }
}

[MessageName("Contoso.Orders.TypedOrderCreated")]
public sealed record TypedOrderCreated(OrderId OrderId, string CustomerId) : DomainEvent;
```

## CRTP Convenience Base Class

For aggregates that want zero-argument repository registration and built-in factory methods, use the CRTP (Curiously Recurring Template Pattern) base class:

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("OrderAggregate")]
public class OrderAggregate : AggregateRoot<OrderAggregate, Guid>
{
    public string CustomerId { get; private set; } = string.Empty;
    public OrderStatus Status { get; private set; }

    // CRTP requires parameterless constructor via new() constraint
    public OrderAggregate() { }

    // Static factory methods satisfy IAggregateRoot<TAggregate, TKey>
    public new static OrderAggregate Create(Guid id) => new() { Id = id };

    public new static OrderAggregate FromEvents(Guid id, IEnumerable<HistoricEvent> events)
    {
        var aggregate = Create(id);
        aggregate.LoadFromHistory(events);
        return aggregate;
    }

    protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
    {
        OrderCreated e => Apply(e),
        OrderShipped e => Apply(e),
        _ => false
    };

    private bool Apply(OrderCreated e) { Id = e.OrderId; CustomerId = e.CustomerId; Status = OrderStatus.Draft; return true; }
    private bool Apply(OrderShipped _) { Status = OrderStatus.Shipped; return true; }
}

[MessageName("Contoso.Orders.OrderShipped")]
public sealed record OrderShipped(Guid OrderId) : DomainEvent;
```

### Benefits of the CRTP Base Class

| Feature | `AggregateRoot<TKey>` | `AggregateRoot<TAggregate, TKey>` (CRTP) |
|---------|----------------------|------------------------------------------|
| DI registration | `AddRepository<OrderAggregate, Guid>()` | `AddRepository<OrderAggregate, Guid>()` with type inference |
| Factory methods | Manual | Built-in `Create(TKey)` + `FromEvents(TKey, events)` |
| `IAggregateRoot<TAggregate, TKey>` | Must implement separately | Automatic |
| Snapshot compatibility | ✅ | ✅ |
| Existing code impact | N/A | None — `AggregateRoot<TKey>` still works |

:::tip When to Use CRTP

Use CRTP when you want the framework to create aggregate instances (e.g., during rehydration from events or snapshot loading). If your aggregates use domain constructors with business parameters, the standard `AggregateRoot<TKey>` base class is sufficient.
:::

## Working with Uncommitted Events

After modifying an aggregate, uncommitted events are available for persistence:

```csharp
// Create and modify aggregate
var order = new Order(Guid.NewGuid(), "CUST-123");
order.AddLine("PROD-1", 2, 29.99m);
order.Submit();

// Get events to persist
var events = order.GetUncommittedEvents();
// Returns: [OrderCreated, OrderLineAdded, OrderSubmitted]

// After saving to event store
order.MarkEventsAsCommitted();
// Events cleared, version incremented
```

## Rehydrating from History

Load an aggregate from stored events:

```csharp
// Events from event store
var events = new IDomainEvent[]
{
    new OrderCreated(orderId, "CUST-123", createdAt),
    new OrderLineAdded(orderId, "PROD-1", 2, 29.99m),
    new OrderSubmitted(orderId, submittedAt)
};

// Create empty aggregate and load history
var order = new Order();
order.LoadFromHistory(events);

// State is now:
// order.Status == OrderStatus.Submitted
// order.Lines.Count == 1
// order.Version == 3
```

## Design Guidelines

### Keep Aggregates Small

Include only what's needed for invariant enforcement:

```csharp
using Excalibur.Domain.Model;

// Good: Order contains only what it needs
[StreamName("Order")]
public abstract class Order : AggregateRoot<Guid>
{
    public string CustomerId { get; private set; } = string.Empty;  // Reference by ID
    private readonly List<OrderLine> _lines = new();  // Part of order invariants
}
// Avoid storing a Customer reference here. Resolve the other aggregate by its ID.
```

### Reference Other Aggregates by ID

```csharp
using Excalibur.Domain.Model;

[StreamName("Order")]
public abstract class Order : AggregateRoot<Guid>
{
    public string CustomerId { get; private set; } = string.Empty;      // ID reference
    public Guid ShippingAddressId { get; private set; } // ID reference

    // Load related data through services when needed
}
```

### Protect Internal State

Use private setters and expose read-only collections:

```csharp
using Excalibur.Domain.Model;

[StreamName("Order")]
public abstract class Order : AggregateRoot<Guid>
{
    private readonly List<OrderLine> _lines = new();

    // Expose as read-only
    public IReadOnlyList<OrderLine> Lines => _lines;

    // All modifications through methods
    public void AddLine(string productId, int quantity, decimal unitPrice)
    {
        // Validation and event emission
    }
}

public sealed record OrderLine(string ProductId, int Quantity, decimal UnitPrice);
```

## Next Steps

- **[Entities](entities.md)** - Model objects with identity within aggregates
- **[Value Objects](value-objects.md)** - Model immutable concepts
- **[Event Sourcing](../event-sourcing/index.md)** - Persist aggregate state as events

## See Also

- [Entities](./entities.md) - Model objects with identity that live within aggregate boundaries
- [Value Objects](./value-objects.md) - Immutable domain concepts compared by their attributes
- [Event Sourcing Aggregates](../event-sourcing/aggregates.md) - Persisting and loading aggregates with event sourcing
