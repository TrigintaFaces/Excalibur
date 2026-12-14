---
sidebar_position: 7
title: "Tutorial: Event-Sourced Order System in 30 Minutes"
description: Extend the order system tutorial with AggregateRoot, event store, and projections using Excalibur.EventSourcing and SQL Server or PostgreSQL.
---

# Event-Sourced Order System in 30 Minutes

This tutorial extends the [Order System Tutorial](./order-system-tutorial.md) with event sourcing. Instead of storing current state, you'll store the sequence of events that produced the state — enabling full audit trails, temporal queries, and rebuild-from-history.

:::tip Prerequisites

- Completed the [Order System Tutorial](./order-system-tutorial.md)
- SQL Server or PostgreSQL available (local install, Docker, or remote instance)
- Familiarity with domain-driven design concepts (aggregates, events)
:::

## What You'll Add

- **`AggregateRoot`** — an order aggregate that enforces business rules and raises domain events
- **`IEventStore`** — SQL Server persistence for event streams
- **`IEventSourcedRepository`** — load and save aggregates via their event history
- **Read model projection** — a denormalized query view built from events

## Step 1: Add Packages

import Tabs from '@theme/Tabs';
import TabItem from '@theme/TabItem';

<Tabs groupId="es-provider">
<TabItem value="sqlserver" label="SQL Server" default>

```bash
cd OrderSystem
dotnet add package Excalibur.Dispatch.SqlServer
```

One metapackage bundles Dispatch + Domain + EventSourcing + SqlServer.

</TabItem>
<TabItem value="postgres" label="PostgreSQL">

```bash
cd OrderSystem
dotnet add package Excalibur.Dispatch.Postgres
```

One metapackage bundles Dispatch + Domain + EventSourcing + Postgres.

</TabItem>
</Tabs>

### Create the tables

The event store, snapshot and projection tables are created by SQL scripts that ship in the provider
package's `scripts/` folder (`Excalibur.EventSourcing.SqlServer` or `Excalibur.EventSourcing.Postgres`).
**In production, apply those scripts with your normal database deployment tooling** and do not let the
application change its own schema. **In development** on PostgreSQL you can let the app apply them. The
Postgres package also embeds its scripts, so registering the migrator with only a connection string is
enough; it records each applied script and runs only the new ones:

```csharp
using Excalibur.EventSourcing.Postgres.DependencyInjection;

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddPostgresMigrator(options =>
    {
        options.ConnectionString = connectionString;
        options.AutoMigrateOnStartup = true;
    });
}
```

The embedded scripts target the default schema (`public`) and table names. If you set
`MigrationAssembly` and `MigrationNamespace`, the migrator runs your scripts instead of the package's;
the two sets are not combined.

## Step 2: Define Domain Events

Domain events are immutable records that describe what happened. Extend the `DomainEvent` base record — it auto-generates `EventId` and `OccurredAt` for you. Each event declares the permanent name it is stored and transmitted under with `[MessageName]`; the attribute is required, and registering an event type without one throws. See [Stable Message Names](../event-sourcing/domain-events.md#stable-message-names).

```csharp title="Domain/Events.cs"
using Excalibur.Dispatch;

namespace OrderSystem;

[MessageName("Contoso.Orders.OrderCreated")]
public record OrderCreated(
    Guid OrderId,
    string CustomerId,
    List<OrderLineData> Lines) : DomainEvent;

[MessageName("Contoso.Orders.OrderLineAdded")]
public record OrderLineAdded(
    Guid OrderId,
    string ProductId,
    string ProductName,
    decimal Price,
    int Quantity) : DomainEvent;

[MessageName("Contoso.Orders.OrderConfirmed")]
public record OrderConfirmed(Guid OrderId, decimal Total) : DomainEvent;

[MessageName("Contoso.Orders.OrderCancelled")]
public record OrderCancelled(Guid OrderId, string Reason) : DomainEvent;

// Shared data record for order lines (not an event)
public record OrderLineData(string ProductId, string ProductName, decimal Price, int Quantity);
```

## Step 3: Build the Aggregate

The aggregate is the consistency boundary. It validates commands, raises events, and applies them to update internal state via pattern matching.

The aggregate carries `[MessageName]` too, for a different reason than the events do: it is the name of the aggregate's **stream** in the event store. It is required on any type deriving from `AggregateRoot<TKey>` — registering a repository for an aggregate that declares no name throws — and like an event name it is permanent, so renaming or moving the class never orphans the stored stream.

```csharp title="Domain/OrderAggregate.cs"
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace OrderSystem;

[StreamName("OrderAggregate")]
public class OrderAggregate : AggregateRoot<Guid>
{
    private readonly List<OrderLineData> _lines = [];

    public string CustomerId { get; private set; } = string.Empty;
    public OrderStatus Status { get; private set; } = OrderStatus.Pending;
    public decimal Total { get; private set; }
    public IReadOnlyList<OrderLineData> Lines => _lines;

    // Required: parameterless constructor for hydration from events
    public OrderAggregate() { }

    // Convenience constructor for new aggregates
    public OrderAggregate(Guid id) : base(id) { }

    // --- Commands (public methods that enforce invariants and raise events) ---

    public void Create(string customerId, List<OrderLineData> lines)
    {
        if (Status != OrderStatus.Pending)
            throw new InvalidOperationException("Order already created.");

        if (lines.Count == 0)
            throw new ArgumentException("Order must have at least one line.", nameof(lines));

        RaiseEvent(new OrderCreated(Id, customerId, lines));

        foreach (var line in lines)
        {
            RaiseEvent(new OrderLineAdded(Id, line.ProductId, line.ProductName, line.Price, line.Quantity));
        }
    }

    public void Confirm()
    {
        if (Status != OrderStatus.Pending)
            throw new InvalidOperationException($"Cannot confirm order in {Status} status.");

        RaiseEvent(new OrderConfirmed(Id, Total));
    }

    public void Cancel(string reason)
    {
        if (Status == OrderStatus.Cancelled)
            throw new InvalidOperationException("Order is already cancelled.");

        RaiseEvent(new OrderCancelled(Id, reason));
    }

    // --- Event application (pattern matching, no business logic here) ---

    protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
    {
        OrderCreated e => Apply(e),
        OrderLineAdded e => Apply(e),
        OrderConfirmed e => Apply(e),
        OrderCancelled e => Apply(e),
        _ => false
    };

    private bool Apply(OrderCreated e)
    {
        Id = e.OrderId;
        CustomerId = e.CustomerId;
        Status = OrderStatus.Pending;
        return true;
    }

    private bool Apply(OrderLineAdded e)
    {
        _lines.Add(new OrderLineData(e.ProductId, e.ProductName, e.Price, e.Quantity));
        Total += e.Price * e.Quantity;
        return true;
    }

    private bool Apply(OrderConfirmed _)
    {
        Status = OrderStatus.Confirmed;
        return true;
    }

    private bool Apply(OrderCancelled _)
    {
        Status = OrderStatus.Cancelled;
        return true;
    }
}

public enum OrderStatus { Pending, Confirmed, Cancelled }
```

:::info Why Pattern Matching?

`ApplyEventInternal` uses a `switch` expression — no reflection, no virtual dispatch overhead. This is a deliberate design choice for performance. The aggregate knows all its event types at compile time.
:::

## Step 4: Create the Read Model

The read model (projection) is a denormalized view optimized for queries. It's built from events, not from the aggregate directly.

```csharp title="ReadModels/OrderSummary.cs"
namespace OrderSystem;

public class OrderSummary
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Status { get; set; } = "Pending";
    public int LineCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CancellationReason { get; set; }
}
```

## Step 5: Create Command Handlers

Handlers load the aggregate from the repository, call command methods, and save.

```csharp title="Handlers/OrderCommandHandlers.cs"
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace OrderSystem;

// CreateOrderAction and CancelOrderAction are defined in Messages/OrderActions.cs below
public sealed class CreateOrderHandler(
    IEventSourcedRepository<OrderAggregate, Guid> repository)
    : IActionHandler<CreateOrderAction>
{
    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        var order = new OrderAggregate(Guid.NewGuid());
        order.Create(action.CustomerId, action.Lines);
        order.Confirm();

        await repository.SaveAsync(order, ct);
    }
}

// GetOrderQuery and GetCustomerOrdersQuery are defined in Messages/OrderActions.cs below
public sealed class CancelOrderHandler(
    IEventSourcedRepository<OrderAggregate, Guid> repository)
    : IActionHandler<CancelOrderAction>
{
    public async ValueTask HandleAsync(CancelOrderAction action, IMessageContext context, CancellationToken ct)
    {
        var order = await repository.GetByIdAsync(action.OrderId, ct)
            ?? throw new InvalidOperationException($"Order {action.OrderId} not found.");

        order.Cancel(action.Reason);

        await repository.SaveAsync(order, ct);
    }
}
```

```csharp title="Messages/OrderActions.cs"
using Excalibur.Dispatch;

namespace OrderSystem;

// Commands
public record CreateOrderAction(
    string CustomerId,
    List<OrderLineData> Lines) : IDispatchAction;

public record CancelOrderAction(Guid OrderId, string Reason) : IDispatchAction;

// Queries
public record GetOrderQuery(Guid OrderId) : IDispatchAction<OrderSummary?>;
public record GetCustomerOrdersQuery(string CustomerId) : IDispatchAction<IReadOnlyList<OrderSummary>>;
```

## Step 6: Create Query Handlers with Projections

Query handlers read from the projection store — a denormalized, query-optimized view of the data.

```csharp title="Handlers/OrderQueryHandlers.cs"
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Dapper;
namespace OrderSystem;

public sealed class GetOrderHandler(
    IProjectionStore<OrderSummary> projections)
    : IActionHandler<GetOrderQuery, OrderSummary?>
{
    public async ValueTask<OrderSummary?> HandleAsync(GetOrderQuery action, IMessageContext context, CancellationToken ct)
    {
        return await projections.GetByIdAsync(action.OrderId.ToString(), ct);
    }
}

public sealed class GetCustomerOrdersHandler(
    IProjectionStore<OrderSummary> projections)
    : IActionHandler<GetCustomerOrdersQuery, IReadOnlyList<OrderSummary>>
{
    public async ValueTask<IReadOnlyList<OrderSummary>> HandleAsync(
        GetCustomerOrdersQuery action,
        IMessageContext context,
        CancellationToken ct)
    {
        return await projections.QueryAsync(
            new Dictionary<string, object> { ["CustomerId"] = action.CustomerId },
            null,
            ct);
    }
}
```

## Step 7: Build the Projection from Events

An event handler listens to domain events and updates the read model. This is the "projection" -- it projects events into a queryable shape.

:::tip The builder API, and reading your own write

This tutorial uses `IEventHandler<T>` for projections, which processes events through the Dispatch
pipeline. The framework's own projection system is the `AddProjection<T>().Async()` builder API: it
stores the projection, applies it through the projection host, and lets a caller that needs to observe
its own write carry the save's token into `IProjectionSessionReader.ReadAsync`.

See [Mutable Projections](../event-sourcing/projections.md#mutable-projections),
[Reading Your Own Writes](../event-sourcing/projections.md#reading-your-own-writes-session-consistency),
and the [CQRS Program.cs template](./program-cs-templates.md#cqrs-with-event-sourcing-and-projections)
for a complete example.
:::

```csharp title="Projections/OrderSummaryProjection.cs"
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace OrderSystem;

public sealed class OrderSummaryProjection(IProjectionStore<OrderSummary> store) :
    IEventHandler<OrderCreated>,
    IEventHandler<OrderLineAdded>,
    IEventHandler<OrderConfirmed>,
    IEventHandler<OrderCancelled>
{
    public async ValueTask HandleAsync(OrderCreated @event, IMessageContext context, CancellationToken ct)
    {
        var summary = new OrderSummary
        {
            Id = @event.OrderId,
            CustomerId = @event.CustomerId,
            Status = "Pending",
            CreatedAt = @event.OccurredAt.UtcDateTime,
        };

        await store.UpsertAsync(@event.OrderId.ToString(), summary, ct);
    }

    public async ValueTask HandleAsync(OrderLineAdded @event, IMessageContext context, CancellationToken ct)
    {
        var summary = await store.GetByIdAsync(@event.OrderId.ToString(), ct);
        if (summary is null) return;

        summary.LineCount++;
        summary.Total += @event.Price * @event.Quantity;

        await store.UpsertAsync(@event.OrderId.ToString(), summary, ct);
    }

    public async ValueTask HandleAsync(OrderConfirmed @event, IMessageContext context, CancellationToken ct)
    {
        var summary = await store.GetByIdAsync(@event.OrderId.ToString(), ct);
        if (summary is null) return;

        summary.Status = "Confirmed";
        summary.Total = @event.Total;

        await store.UpsertAsync(@event.OrderId.ToString(), summary, ct);
    }

    public async ValueTask HandleAsync(OrderCancelled @event, IMessageContext context, CancellationToken ct)
    {
        var summary = await store.GetByIdAsync(@event.OrderId.ToString(), ct);
        if (summary is null) return;

        summary.Status = "Cancelled";
        summary.CancellationReason = @event.Reason;

        await store.UpsertAsync(@event.OrderId.ToString(), summary, ct);
    }
}
```

:::warning Switching this projection to `.Async()` later requires a rebuild

The handler above writes with `UpsertAsync`, and that is the only write available to it: an
`IEventHandler<T>` receives the event and nothing else, so it has no global stream position to write
against. On a store that records positions — which every shipped projection store does — a write with no
position leaves the row recording that its state cannot be related to any prefix of the stream.

**Nothing goes wrong while this handler is the only writer**, which is the case in this tutorial. It
matters if you later register the same projection through `AddProjection<OrderSummary>().Async()`, because
the async host **does** write positioned: the first positioned write against such a row is refused
terminally with `ProjectionAdvanceOutcome.Unplaceable`, and the projection must be rebuilt from the event
stream before it can advance.

So choose per projection, and if you migrate one from a pipeline handler to `.Async()`, rebuild it as part
of the migration rather than meeting the refusal at runtime. [What a projection's position
means](../event-sourcing/projections.md#what-a-projections-position-means) explains the three states and
the repair.
:::

## Step 8: Wire It Up

The provider-specific part is the three registration lines; the endpoints below are the same for both.

<Tabs groupId="es-provider">
<TabItem value="sqlserver" label="SQL Server" default>

```csharp
var connectionString = builder.Configuration.GetConnectionString("OrderDb")
    ?? "Server=(localdb)\\MSSQLLocalDB;Database=OrderSystem;Trusted_Connection=true;";

// Single call: Dispatch + SQL Server event sourcing (auto-discovers handlers)
builder.Services.AddDispatchWithSqlServer(connectionString);
builder.Services.AddSqlServerProjectionStore<OrderSummary>(opts => opts.ConnectionString = connectionString);
```

</TabItem>
<TabItem value="postgres" label="PostgreSQL">

```csharp
var connectionString = builder.Configuration.GetConnectionString("OrderDb")
    ?? "Host=localhost;Database=ordersystem;Username=postgres;Password=postgres";

// Single call: Dispatch + PostgreSQL event sourcing (auto-discovers handlers)
builder.Services.AddDispatchWithPostgres(connectionString);
builder.Services.AddPostgresProjectionStore<OrderSummary>(opts => opts.ConnectionString = connectionString);
```

</TabItem>
</Tabs>

```csharp title="Program.cs"
using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AspNetCore;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

// ... the connection string and the two provider lines from the tab above ...

// Register the aggregate repository (provider-independent)
builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.AddRepository<OrderAggregate, Guid>(id => new OrderAggregate(id));
}));

var app = builder.Build();

// --- Endpoints using Railway-Oriented Programming ---

app.MapPost("/orders", (CreateOrderAction action, IDispatcher dispatcher, CancellationToken ct) =>
    dispatcher.DispatchAsync(action, ct)
        .ToApiResult());

app.MapGet("/orders/{id:guid}", (Guid id, IDispatcher dispatcher, CancellationToken ct) =>
    dispatcher
        .DispatchAsync<GetOrderQuery, OrderSummary?>(new GetOrderQuery(id), ct)
        .Match(
            onSuccess: summary => summary is not null ? Results.Ok(summary) : Results.NotFound(),
            onFailure: problem => Results.Problem(detail: problem?.Detail)));

app.MapGet("/orders/customer/{customerId}",
    (string customerId, IDispatcher dispatcher, CancellationToken ct) =>
        dispatcher
            .DispatchAsync<GetCustomerOrdersQuery, IReadOnlyList<OrderSummary>>(
                new GetCustomerOrdersQuery(customerId), ct)
            .ToApiResult());

app.MapPost("/orders/{id:guid}/cancel",
    (Guid id, CancelRequest req, IDispatcher dispatcher, CancellationToken ct) =>
        dispatcher.DispatchAsync(new CancelOrderAction(id, req.Reason), ct)
            .ToNoContentResult());

app.Run();

record CancelRequest(string Reason);
```

## Step 9: Run and Test

```bash
dotnet run
```

```bash
# Create an order
curl -X POST http://localhost:5000/orders \
  -H "Content-Type: application/json" \
  -d '{
    "customerId": "cust-001",
    "lines": [
      { "productId": "prod-1", "productName": "Widget", "price": 29.99, "quantity": 2 },
      { "productId": "prod-2", "productName": "Gadget", "price": 49.99, "quantity": 1 }
    ]
  }'

# Query the read model
curl http://localhost:5000/orders/customer/cust-001

# Cancel the order
curl -X POST http://localhost:5000/orders/{order-id}/cancel \
  -H "Content-Type: application/json" \
  -d '{ "reason": "Changed my mind" }'
```

## What's Different from the First Tutorial

| Aspect | Dispatch-Only Tutorial | Event-Sourced Tutorial |
|--------|----------------------|----------------------|
| **State storage** | In-memory `ConcurrentDictionary` | SQL Server event store |
| **Data model** | Current state (mutable) | Event stream (append-only) |
| **Aggregate** | None — handlers have all logic | `AggregateRoot<Guid>` enforces invariants |
| **Query model** | Same as write model | Separate `OrderSummary` projection |
| **Audit trail** | None | Complete — every event is preserved |
| **Business rules** | In handlers | In aggregate (single consistency boundary) |
| **Rebuild state** | Not possible | Replay events from any point in time |

## How Event Sourcing Works Here

```
CreateOrderAction (command)
    │
    ▼
CreateOrderHandler
    │ loads/creates aggregate
    ▼
OrderAggregate.Create(...)
    │ validates invariants
    │ raises OrderCreated, OrderLineAdded (x2)
    ▼
OrderAggregate.Confirm()
    │ raises OrderConfirmed
    ▼
repository.SaveAsync(order)
    │ appends events to IEventStore (SQL Server)
    │ dispatches events through pipeline
    ▼
OrderSummaryProjection (event handler)
    │ updates IProjectionStore<OrderSummary>
    ▼
GetOrderQuery → reads from projection store (fast, denormalized)
```

## Key Concepts

### Command vs Query Separation (CQRS)

- **Write side**: Commands go through the aggregate → events are appended to the event store
- **Read side**: Queries read from projections → denormalized views built from events
- The two sides are eventually consistent — projections update after events are dispatched

### Optimistic Concurrency

The repository uses `Version` to prevent concurrent writes:

```
Load: events [1, 2, 3] → aggregate at version 3
Save: "append events 4, 5 expecting version 3"
      → succeeds if no one else appended since version 3
      → throws ConcurrencyException if version has moved
```

### Event Replay

To rebuild an aggregate, the repository replays all events through `ApplyEventInternal`:

```
GetByIdAsync("order-123")
  → loads events [OrderCreated, OrderLineAdded, OrderConfirmed]
  → creates new OrderAggregate()
  → calls ApplyEventInternal for each event
  → returns fully hydrated aggregate at version 3
```

## Next Steps

| Want to... | Add this |
|-----------|----------|
| Snapshot large aggregates | Override `CreateSnapshot()` / `ApplySnapshot()` on your aggregate |
| Replay projections from scratch | Use `IMaterializedViewBuilder<T>` for batch rebuilds |
| Reliable event dispatch | Add the [Outbox Pattern](../patterns/outbox.md) for at-least-once delivery |
| Long-running workflows | Add [Sagas](../event-sourcing/index.md) for multi-aggregate coordination |
| Multiple read models | Register additional `IProjectionStore<T>` + event handlers per view |
| Authorization and audit logging | Continue to [Secure Order System in 45 Minutes](./secure-order-tutorial.md) — add grants, audit, and structured commands |

See [Event Sourcing Concepts](../event-sourcing/index.md) for the full architecture reference.
