# EventSourcingIntro

A sample demonstrating full CQRS/Event Sourcing patterns using Excalibur and Excalibur.Dispatch.

## Purpose

This sample shows how to build event-sourced aggregates using the Excalibur framework. It progresses from the pure Dispatch patterns shown in `DispatchOnly` to full domain modeling with aggregates, events, and repositories.

The in-memory event store returns detached payload and metadata buffers. Mutating a read result
does not change stored history: make domain changes by raising and appending events. Compare event
identifiers and values across reads rather than relying on object identity. In-memory state is lost
when the process exits.

For projection-enabled applications, `WithProjectionHealthChecks()` reports observed stream gaps
as well as lag. Recovery must read through the missing position; unrelated readers cannot clear it.
An incomplete gap-inventory warning can indicate too many unresolved positions or a delayed read
outliving retained recovery evidence. Investigate the store before resetting host monitoring.

## Running the Sample

```bash
dotnet run --project samples/01-getting-started/EventSourcingIntro/EventSourcingIntro.csproj
```

## What This Sample Demonstrates

### Event Sourcing Patterns

- **Aggregate Roots** - `AggregateRoot<TKey>` base class for event-sourced entities
- **Domain Events** - `DomainEvent` base record implementing `IDomainEvent`
- **Event Application** - `ApplyEventInternal()` with pattern matching (switch expressions)
- **Event Store** - In-memory event store for development/testing
- **Repository Pattern** - `IEventSourcedRepository<TAggregate, TKey>` for loading/saving

### Order Lifecycle

The sample demonstrates an order aggregate with these state transitions:

```
Created --> Confirmed --> Shipped
   |
   +--> Add Items (while in Created status)
```

Business invariants:
- Items can only be added to orders in `Created` status
- Orders can only be confirmed if they have at least one item
- Orders can only be shipped if they are `Confirmed`

## Project Structure

```
EventSourcingIntro/
├── Domain/
│   ├── Aggregates/
│   │   └── OrderAggregate.cs    # Event-sourced aggregate root
│   └── Events/
│       └── OrderEvents.cs       # Domain events (OrderCreated, etc.)
├── Messages/
│   └── OrderCommands.cs         # Commands (IDispatchAction) and queries
├── Handlers/
│   └── CreateOrderHandler.cs    # Command handlers using repository
├── Program.cs                   # Entry point
└── README.md
```

## Key Code Examples

### Defining Domain Events

```csharp
// Domain events are positional records deriving from DomainEvent — they carry only their payload.
// The stream identity and version are NOT part of the event payload; they live in the persistence
// envelope, assigned by the event store when the aggregate's events are appended.
public sealed record OrderCreated(Guid OrderId, string ProductId, int Quantity) : DomainEvent;
```

### Creating an Aggregate Root

```csharp
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

[StreamName("OrderAggregate")]
public class OrderAggregate : AggregateRoot<Guid>
{
    public OrderStatus Status { get; private set; }

    public static OrderAggregate Create(Guid id, string productId, int quantity)
    {
        var order = new OrderAggregate();
        order.RaiseEvent(new OrderCreated(id, productId, quantity));
        return order;
    }

    protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
    {
        OrderCreated e => ApplyOrderCreated(e),
        OrderItemAdded e => ApplyOrderItemAdded(e),
        OrderConfirmed e => ApplyOrderConfirmed(e),
        OrderShipped e => ApplyOrderShipped(e),
        _ => false
    };

    private bool ApplyOrderCreated(OrderCreated e)
    {
        Id = e.OrderId;
        Quantity = e.Quantity;
        Status = OrderStatus.Created;
        return true;
    }

    public int Quantity { get; private set; }
    private bool ApplyOrderItemAdded(OrderItemAdded e) { Quantity += e.Quantity; return true; }
    private bool ApplyOrderConfirmed(OrderConfirmed e) { Status = OrderStatus.Confirmed; return true; }
    private bool ApplyOrderShipped(OrderShipped e) { Status = OrderStatus.Shipped; return true; }
}

public enum OrderStatus { Created, Confirmed, Shipped }

[MessageName("Contoso.Orders.OrderCreated")]
public sealed record OrderCreated(Guid OrderId, string ProductId, int Quantity) : DomainEvent;

[MessageName("Contoso.Orders.OrderItemAdded")]
public sealed record OrderItemAdded(Guid OrderId, int Quantity) : DomainEvent;

[MessageName("Contoso.Orders.OrderConfirmed")]
public sealed record OrderConfirmed(Guid OrderId) : DomainEvent;

[MessageName("Contoso.Orders.OrderShipped")]
public sealed record OrderShipped(Guid OrderId) : DomainEvent;
```

### Command Handler with Repository

```csharp
public sealed class CreateOrderHandler : IActionHandler<CreateOrderCommand, Guid>
{
    private readonly IEventSourcedRepository<OrderAggregate, Guid> _repository;

    public async ValueTask<Guid> HandleAsync(CreateOrderCommand action, IMessageContext context, CancellationToken cancellationToken)
    {
        var order = OrderAggregate.Create(Guid.NewGuid(), action.ProductId, action.Quantity);
        await _repository.SaveAsync(order, cancellationToken);
        return order.Id;
    }
}
```

### Service Registration

```csharp
// Add Dispatch (messaging) with handlers from this assembly
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// Add event serializer (required for event sourcing)
services.AddSingleton<IEventSerializer, JsonEventSerializer>();

// Add Excalibur event sourcing with in-memory event store
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.AddRepository<OrderAggregate, Guid>(id => new OrderAggregate(id));
}));

// Add in-memory event store (for development/testing)
services.AddInMemoryEventStore();
```

## Comparison with DispatchOnly

| Concept | DispatchOnly | EventSourcingIntro |
|---------|-----------------|---------------|
| Commands | `IDispatchAction` | Same |
| Events | `IDispatchEvent` | `DomainEvent : IDomainEvent` |
| State | External (your DB) | In aggregate (event-sourced) |
| Persistence | Your choice | `IEventSourcedRepository` + event store |
| Handler Pattern | Direct action | Load aggregate → Execute → Save |

## Dependencies

This sample uses:

- `Dispatch` - Core messaging framework
- `Excalibur.Dispatch.Abstractions` - Message types and `IDomainEvent`
- `Excalibur.Domain` - `AggregateRoot<T>` base class
- `Excalibur.EventSourcing` - Repository and event store abstractions
- `Excalibur.EventSourcing.InMemory` - In-memory event store

## Known Issues

The InMemoryEventStore currently has a type resolution issue when loading events:
- Events are stored with simple type names (e.g., "OrderCreated")
- The serializer expects assembly-qualified type names for deserialization
- This causes events to fail silently during replay

This will be addressed in a future sprint. The sample still demonstrates the correct patterns for:
- Aggregate creation with `RaiseEvent()`
- Event application with `ApplyEventInternal()`
- Handler patterns with repository injection
- Business invariant enforcement

## Production Considerations

The in-memory event store is for development/testing only. For production, use:

- `Excalibur.EventSourcing.SqlServer` - SQL Server event store
- `Excalibur.EventSourcing.CosmosDb` - Azure Cosmos DB event store
- `Excalibur.EventSourcing.DynamoDb` - AWS DynamoDB event store

See the respective package documentation for setup instructions.

When adapting this sample to Redis, use Redis 7.0 or newer for safe in-script permission preflight,
and pass the request cancellation token to repository operations.
Cancellation observed before dispatch prevents the operation; cancellation racing with dispatch does
not prove rollback. The provider preserves an acknowledged commit and reports a lost append reply
as an unknown outcome. Follow the Redis package's cancellation guidance when handling retries.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](..\..\..\licenses\LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](..\..\..\licenses\LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](..\..\..\licenses\LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.


## Retrying in-memory event appends

When using the in-memory development provider, preserve the complete ordered event batch on a retry.
It recognizes the original batch even after later writes; partial overlaps, reordered identities and
cross-stream identity reuse are rejected before the batch is written. Do not regenerate events or
rebase the expected version after an uncertain acknowledgement. Identity recognition does not verify
changed payloads, and in-memory receipts do not survive process restart. Persistent providers require
their own documented retry and transaction guarantees.

When enabling automatic snapshots, metric measurement callback exceptions do not prevent snapshot policy evaluation
or persistence and do not turn a successful snapshot into a reported failure. Snapshot failures remain
best-effort after the event commit. See the snapshot guide for configuration; this sample does not
enable snapshots by default.

Global `UseAutoSnapshots` settings apply to all aggregate names; `UseAutoSnapshots<TAggregate>` overrides
inherit untouched settings and take precedence in either registration order. Both registration forms
validate thresholds at startup. Configuration-based registration uses generated binding.

