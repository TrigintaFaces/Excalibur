---
sidebar_position: 3
title: LLM Quick Reference
description: Compact reference for LLM coding agents helping developers use Excalibur.Dispatch
---

# Excalibur LLM Quick Reference

:::tip For AI Coding Agents

This page is optimized for LLM coding agents and AI pair-programming assistants. It provides the essential information needed to help developers use this framework without reading all documentation pages. For the full docs, see the sidebar navigation.
:::

**Excalibur** is a .NET 10 NuGet package framework (75+ packages) with focused package families:

- **`Excalibur.Dispatch.*`** — Messaging (MediatR alternative): dispatching, pipelines, middleware, transports
- **`Excalibur.Domain`** — Domain modeling (DDD): aggregates, entities, value objects
- **`Excalibur.EventSourcing.*`** — Persistence: event stores, snapshots, repositories
- **`Excalibur.Saga.*`** — Workflows: sagas, process managers, outbox

`Excalibur.Dispatch` is the foundation. All other families depend on it, but it depends on none of them.

## Package Map

| Install This | When You Need |
|---|---|
| `Excalibur.Dispatch` + `Excalibur.Dispatch.Abstractions` | In-process messaging (MediatR replacement) |
| `Excalibur.Dispatch.Transport.RabbitMQ` | RabbitMQ transport |
| `Excalibur.Dispatch.Transport.Kafka` | Kafka transport |
| `Excalibur.Dispatch.Transport.AzureServiceBus` | Azure Service Bus transport |
| `Excalibur.Dispatch.Transport.AwsSqs` | AWS SQS transport |
| `Excalibur.Dispatch.Transport.GooglePubSub` | Google Pub/Sub transport |
| `Excalibur.Domain` | Aggregates, entities, value objects (DDD building blocks) |
| `Excalibur.Application` | CQRS base classes: `CommandBase`, `QueryBase`, `ICommand`, `IQuery<T>` |
| `Excalibur.EventSourcing` + `Excalibur.EventSourcing.Abstractions` | Event store, repository, snapshots, upcasting |
| `Excalibur.EventSourcing.SqlServer` | SQL Server event store + snapshot store |
| `Excalibur.Outbox` | Transactional outbox pattern |
| `Excalibur.Saga` | Saga / process manager abstractions |
| `Excalibur.Data` + `Excalibur.Data.Abstractions` | Data access: `IDb`, `IDataRequest`, `IUnitOfWork` |
| `Excalibur.Dispatch.Observability` | OpenTelemetry metrics and tracing |
| `Excalibur.Dispatch.Resilience.Polly` | Circuit breakers, retries (Polly v8) |
| `Excalibur.Security` | Authentication, encryption, signing |
| `Excalibur.Dispatch.Testing` | Test utilities and fakes |

## Dispatch Core Types

All message types are in namespace `Excalibur.Dispatch`. Handler types are in `Excalibur.Dispatch.Delivery`.

| Type | Kind | Key Members |
|---|---|---|
| `IDispatchMessage` | Marker interface | Base for all messages. No members. |
| `IDispatchAction` | Command (no return) | Extends `IDispatchMessage` |
| `IDispatchAction<TResponse>` | Query (returns T) | Extends `IDispatchAction` |
| `IDispatchEvent` | Event (pub/sub) | Extends `IDispatchMessage`. Multiple handlers allowed. |
| `IDispatchDocument` | Document/batch | Extends `IDispatchMessage`. For ETL, bulk processing. |
| `IDomainEvent` | Domain event | Extends `IDispatchEvent`. Has `EventId`, `OccurredAt`, `Metadata`, `CorrelationId`, `CausationId`. Carries NO aggregate id or stream version — those are supplied to / assigned by the event store. |
| `DomainEvent` | Base record | Abstract record implementing `IDomainEvent` with auto-generated `EventId` (UUID v7). Namespace: `Excalibur.Dispatch`. |
| `MessageNameAttribute` | Stable name | `[MessageName("Contoso.Orders.OrderCreated")]`. Required on every registered event type; it is the name used by the event store, the outbox `MessageType`, and the CloudEvents `type`. Namespace: `Excalibur.Dispatch`. |
| `MessageNameAliasAttribute` | Retired name | `[MessageNameAlias("Contoso.Crm.CustomerCreated")]`. Repeatable, read-side only — lets data written under an old name stay readable. |
| `IActionHandler<TAction>` | Command handler | 1 method: `ValueTask HandleAsync(TAction action, CancellationToken cancellationToken)` |
| `IActionHandler<TAction, TResult>` | Query handler | 1 method: `ValueTask<TResult> HandleAsync(TAction action, CancellationToken cancellationToken)` |
| `IEventHandler<TEvent>` | Event handler | 1 method: `ValueTask HandleAsync(TEvent eventMessage, CancellationToken cancellationToken)` |
| `IDispatcher` | Central dispatcher | 6 dispatch methods + `ServiceProvider` property |
| `IMessageResult` | Result wrapper | `Succeeded`, `ErrorMessage`, `ProblemDetails` |
| `IMessageResult<T>` | Typed result | Adds `ReturnValue` property |

## Excalibur Domain Types

Domain building blocks are in namespace `Excalibur.Domain.Model`.

| Type | Kind | Key Members |
|---|---|---|
| `AggregateRoot<TKey>` | Aggregate base | `Id`, `Version`, `ETag`, `RaiseEvent(IDomainEvent)`, abstract `ApplyEventInternal(IDomainEvent)`, `LoadFromHistory(IEnumerable<HistoricEvent>)`, `LoadFromSnapshot(ISnapshot)`, `GetUncommittedEvents()`, `MarkEventsAsCommitted()` |
| `AggregateRoot` | String-key shorthand | Extends `AggregateRoot<string>` |
| `HistoricEvent` | Replay envelope | `readonly record struct HistoricEvent(IDomainEvent Event, long Version)`. Pairs a persisted event with the store-assigned stream version used during replay. `FromEvents`/`LoadFromHistory` consume `IEnumerable<HistoricEvent>` — the version comes from this envelope, never from the event payload. |
| `EntityBase<TKey>` | Entity base | Abstract `Key` property, equality by type + key |
| `EntityBase` | String-key shorthand | Extends `EntityBase<string>` |
| `ValueObjectBase` | Value object base | Abstract `GetEqualityComponents()`, component-based equality, `==`/`!=` operators |
| `DomainEvent` | Domain event base | Abstract record. Auto-generates `EventId` (UUID v7) and `OccurredAt` (UTC via `TimeProvider`). Its stored name comes from the required `[MessageName]` attribute. Put event data in the record's own properties. Fluent API: `WithMetadata()`, `WithCorrelationId()`, `WithCausationId()`. Namespace: `Excalibur.Dispatch`. |
| `ISnapshot` | Snapshot interface | `SnapshotId`, `AggregateId`, `AggregateType`, `Version`, `CreatedAt`, `Data` |

:::note Two DomainEvent base types

- `DomainEvent` in `Excalibur.Dispatch.Abstractions` — parameterless construction, event data in the record's own properties, uses UUID v7 EventId, fluent metadata API

Both implement `IDomainEvent`. Use whichever fits your project.
:::

## Excalibur CQRS Types

CQRS types are in `Excalibur.Application`. They extend Dispatch's `IDispatchAction` with richer metadata.

| Type | Kind | Key Members |
|---|---|---|
| `ICommand` | Command interface | Extends `IDispatchAction`. Has `Id`, `MessageId`, `CorrelationId`, `TenantId`. Transactions are declared with `[Transaction]` on the message type, not by a property on the command. |
| `ICommand<TResult>` | Command with result | Extends `ICommand` + `IDispatchAction<TResult>` |
| `CommandBase` | Command base class | Constructor: `CommandBase(Guid correlationId, string? tenantId = null)`. Provides `Id`, `MessageId`, `Headers`, transaction control. |
| `CommandBase<TResponse>` | Command with result | Extends `CommandBase`, implements `ICommand<TResponse>` |
| `IQuery<TResult>` | Query interface | Extends `IDispatchAction<TResult>`. Has same metadata as `ICommand`. |
| `QueryBase<TResult>` | Query base class | Constructor: `QueryBase(Guid correlationId, string? tenantId = null)` |
| `ICommandHandler<TCommand>` | Command handler | Extends `IActionHandler<TCommand>` where `TCommand : ICommand` |
| `ICommandHandler<TCommand, TResult>` | Command+result handler | Extends `IActionHandler<TCommand, TResult>` |
| `IQueryHandler<TQuery, TResult>` | Query handler | Extends `IActionHandler<TQuery, TResult>` where `TQuery : IQuery<TResult>` |

## Excalibur Event Sourcing Types

Event sourcing types are in `Excalibur.EventSourcing.Abstractions`.

| Type | Kind | Key Members |
|---|---|---|
| `IEventStore` | Event persistence | 3 methods: `LoadAsync` (2 overloads — full stream + from-version), `AppendAsync` (optimistic concurrency via `expectedVersion`). Takes `aggregateId` + `aggregateType` as explicit parameters. |
| `IEventSourcedRepository<TAggregate, TKey>` | Repository | 5 methods: `GetByIdAsync`, `SaveAsync` (2 overloads: with/without ETag), `ExistsAsync`, `DeleteAsync` |
| `IEventSourcedRepository<TAggregate>` | String-key shorthand | Extends `IEventSourcedRepository<TAggregate, string>` |
| `ISnapshotStore` | Snapshot persistence | 4 methods: `GetLatestSnapshotAsync`, `SaveSnapshotAsync`, `DeleteSnapshotsAsync`, `DeleteSnapshotsOlderThanAsync`. The read and delete members take `aggregateId` + `aggregateType`. |
| `ISnapshotStrategy` | When to snapshot | `ShouldCreateSnapshot(aggregate)` |

## Message Type Decision Tree

```
Need to DO something (no result)?    → IDispatchAction  (or ICommand for CQRS)
Need to DO + GET a result?           → IDispatchAction<T> (or IQuery<T> / ICommand<T>)
Something HAPPENED (pub/sub)?        → IDispatchEvent
Domain event with sourcing metadata? → IDomainEvent (extends IDispatchEvent)
Processing documents/batches?        → IDispatchDocument
```

## DI Registration

### Dispatch (messaging only)

```csharp
// Minimal: register pipeline + handlers
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});
```

The `AddDispatch(Action<IDispatchBuilder>?)` overload creates the pipeline, discovers handlers, and builds the configuration. When no handler assembly is named, both overloads discover handlers from the **entry assembly** — the application's own assembly, not the assembly that made the call. Handlers that live in a separate class library are not found this way; name that assembly explicitly with `AddDispatch(typeof(SomeHandler).Assembly)` or `dispatch.AddHandlersFromAssembly(...)`.

### Excalibur Event Sourcing

```csharp
builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.AddRepository<OrderAggregate, Guid>(key => new OrderAggregate(key))
      .UseIntervalSnapshots(100)
      .UseEventStore<SqlServerEventStore>();
}));
```

The `IEventSourcingBuilder` provides fluent configuration: `AddRepository`, `UseEventStore`, `UseIntervalSnapshots`, `UseTimeBasedSnapshots`, `UseNoSnapshots`, `UseEventSerializer`, `UseTransactionalOutboxWriter`, `AddUpcastingPipeline`, `AddSnapshotUpgrading`.

### Excalibur Outbox

```csharp
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
    // Configure outbox via IOutboxBuilder
}));
```

### Excalibur Saga

```csharp
builder.Services.AddExcalibur(excalibur => excalibur.AddSaga(saga =>
{
    // Configure saga via ISagaBuilder
}));
```

### Excalibur Data Services

Data-access primitives (`IDataRequest`, `IDb`) are registered as part of the unified builder. Use `services.AddExcalibur(...)` with the relevant persistence providers (e.g. SQL Server via `UseSqlServer(...)` on the event sourcing builder) — the pre-unification `AddExcaliburDataServices(...)` / `AddExcaliburDataServicesWithPersistence(...)` aggregators have been removed.

## Handler Patterns

### Dispatch Handlers (lightweight)

```csharp
using Excalibur.Dispatch;

// 1. Command (no return value)
public record CreateOrder(string CustomerId, List<string> Items) : IDispatchAction;

public sealed class CreateOrderHandler : IActionHandler<CreateOrder>
{
    public async ValueTask HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        // Process command...
    }
}

// 2. Query (with return value)
public record GetOrder(Guid OrderId) : IDispatchAction<Order>;

public sealed class GetOrderHandler : IActionHandler<GetOrder, Order>
{
    public async ValueTask<Order> HandleAsync(GetOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        return await _repository.GetByIdAsync(action.OrderId, cancellationToken);
    }
}

// 3. Event (multiple handlers, pub/sub)
[MessageName("Contoso.Orders.OrderPlaced")]
public record OrderPlaced(string OrderId) : IDispatchEvent;

public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced eventMessage, IMessageContext context, CancellationToken cancellationToken)
    {
        // React to event...
        return ValueTask.CompletedTask;
    }
}
```

### CQRS Handlers (rich metadata)

```csharp
using Excalibur.Application.Requests.Commands;
using Excalibur.Application.Requests.Queries;

// Command with CQRS base class (adds CorrelationId, TenantId, transaction control)
public class PlaceOrder : CommandBase
{
    public PlaceOrder(string customerId, Guid correlationId)
        : base(correlationId) => CustomerId = customerId;

    public string CustomerId { get; }
}

public class PlaceOrderHandler : ICommandHandler<PlaceOrder>
{
    public async ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        // ICommandHandler<T> extends IActionHandler<T> — same signature
    }
}

// Query with CQRS base class
public class GetOrderById : QueryBase<Order>
{
    public GetOrderById(Guid orderId, Guid correlationId)
        : base(correlationId) => OrderId = orderId;

    public Guid OrderId { get; }
}

public class GetOrderByIdHandler : IQueryHandler<GetOrderById, Order>
{
    public async ValueTask<Order> HandleAsync(GetOrderById action, IMessageContext context, CancellationToken cancellationToken)
    {
        return await _repository.GetByIdAsync(action.OrderId, cancellationToken);
    }
}
```

## Dispatching Messages

```csharp
// Inject IDispatcher via DI
private readonly IDispatcher _dispatcher;

// Context-less dispatch (context created automatically)
// Extension method from DispatcherContextExtensions (requires Excalibur.Dispatch package)
var result = await _dispatcher.DispatchAsync(new CreateOrder("cust-1", items), cancellationToken);

// Query dispatch
var result = await _dispatcher.DispatchAsync<GetOrder, Order>(
    new GetOrder(orderId), cancellationToken);

// Check result
if (result.Succeeded)
    return Ok(result.ReturnValue);
else
    return Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
```

:::caution Do not map a failed result to 400

A failed `IMessageResult` means your handler **ran** and reported a failure — not, by default, that
the caller sent a bad request. Hard-coding `BadRequest(...)` reports a server-side fault to the
caller as their own mistake, so they retry a request that can never succeed, or abandon one that
would have.

`result.ProblemDetails.Status` carries the status the framework determined for that failure. With
the pipeline's exception mapping configured (`UseExceptionMapping()`), a validation failure arrives
as **400** and an authorization failure as **403**; a handler that threw with nothing mapping it
arrives as **500**. When no status was determined, `ProblemDetails` is `null` and `Problem(...)`
falls back to 500 — the safe direction, and never the caller's fault by accident.
:::

The 2-parameter `DispatchAsync(message, cancellationToken)` extension methods create a fresh root
context. Use them outside a handler.

Every handler receives its context as the `IMessageContext context` parameter of `HandleAsync`. To
dispatch a follow-up message from inside a handler, ALWAYS write
`DispatchAsync(message, context.CreateChildContext(), cancellationToken)` (`CreateChildContext` is an
extension in namespace `Excalibur.Dispatch.Features`): the follow-up is a child with the same correlation,
tenant and user, and causation set to the parent's message id. A `DispatchAsync(message, cancellationToken)`
inside a handler is a NEW ROOT on a default host and loses all of those; analyzer DISP009 reports it. It is
a child only when the host called `services.AddMessageContextAccessor()`.

`IMessageContextAccessor` is opt-in: `AddDispatch()` does not register it, and resolving it on a host that
has not called `services.AddMessageContextAccessor()` fails. Do not inject it into a handler; use the
`context` parameter. A service beneath a handler should be passed the context as an argument.

The three-argument overload dispatches ON the context it is given, and a context carries one dispatch at
a time. Never pass the context the handler is currently running with. On a host with the accessor
registered that throws `InvalidOperationException`; on a default host nothing refuses it.

`IOutboxWriter.WriteAsync(message, destination, context, cancellationToken)` takes the context as a
required parameter: inside a handler, pass the `context` parameter of `HandleAsync`.

## Aggregate + Event Sourcing Pattern

```csharp
using Excalibur.EventSourcing;
using Excalibur.Domain.Model;
using Excalibur.Dispatch;

// 1. Define domain events (every event declares its stable name)
[MessageName("Contoso.Orders.PurchaseCreated")]
public record PurchaseCreated(string OrderId, string CustomerId) : DomainEvent;

[MessageName("Contoso.Orders.PurchaseItemAdded")]
public record PurchaseItemAdded(string OrderId, string ItemId) : DomainEvent;

// 2. Define the aggregate
[StreamName("OrderAggregate")]
public class OrderAggregate : AggregateRoot
{
    public string CustomerId { get; private set; } = string.Empty;
    public List<string> Items { get; } = [];

    public OrderAggregate(string id) => Id = id;

    // Commands raise events
    public void Start(string customerId)
    {
        RaiseEvent(new PurchaseCreated(Id, customerId));
    }

    public void AddItem(string itemId)
    {
        RaiseEvent(new PurchaseItemAdded(Id, itemId));
    }

    // Pattern-matching event application (no reflection, O(1))
    protected override bool ApplyEventInternal(IDomainEvent domainEvent)
    {
        switch (domainEvent)
        {
            case PurchaseCreated e:
            {
                CustomerId = e.CustomerId;
                return true;
            }
            case PurchaseItemAdded e:
            {
                Items.Add(e.ItemId);
                return true;
            }
            default:
                return false;
        }
    }
}

// 3. Define the command the handler accepts
public record SubmitPurchase(string CustomerId) : IDispatchAction;

// 4. Use in a handler
public sealed class SubmitPurchaseHandler : IActionHandler<SubmitPurchase>
{
    private readonly IEventSourcedRepository<OrderAggregate> _repository;

    public SubmitPurchaseHandler(IEventSourcedRepository<OrderAggregate> repository)
        => _repository = repository;

    public async ValueTask HandleAsync(SubmitPurchase action, IMessageContext context, CancellationToken cancellationToken)
    {
        var order = new OrderAggregate(Guid.NewGuid().ToString());
        order.Start(action.CustomerId);

        await _repository.SaveAsync(order, cancellationToken).ConfigureAwait(false);
    }
}
```

Key points:
- `RaiseEvent()` records events AND applies them via `ApplyEventInternal`
- `LoadFromHistory()` replays events to rebuild state (called by repository)
- `LoadFromSnapshot()` restores from a snapshot, then replays subsequent events
- `GetUncommittedEvents()` returns events raised since last save
- `MarkEventsAsCommitted()` clears the uncommitted list after persistence

## Common LLM Mistakes

1. **Wrong handler namespace**: Handlers are in `Excalibur.Dispatch.Delivery`, not `Excalibur.Dispatch`.
2. **Optional CancellationToken**: Framework requires `CancellationToken cancellationToken` as required parameter (no `= default`).
3. **Missing ConfigureAwait**: Library code must use `await task.ConfigureAwait(false)`.
4. **Confusing Action vs Event**: `IDispatchAction` routes to exactly 1 handler. `IDispatchEvent` supports multiple handlers (pub/sub).
5. **Explicit context creation**: Most code should use the 2-parameter `DispatchAsync(message, ct)` extensions. Only create `IMessageContext` explicitly when you need to set correlation IDs or tenant context.
6. **DomainEvent is parameterless**: `DomainEvent` uses `virtual init` properties with sensible defaults. Put event data in your record's own properties. Events carry no aggregate id or stream version — the aggregate id is passed to the event store and the version is store-assigned.
7. **Only ONE DomainEvent base**: `DomainEvent` in `Excalibur.Dispatch`. The old `DomainEventBase` from `Excalibur.Domain.Model` was removed.
8. **No EntityFramework**: This framework uses **Dapper** for SQL, not EF Core. Never suggest EF migrations or DbContext.
9. **Blocking async in Dispose**: Use `IAsyncDisposable` with `DisposeAsync()`, never `task.GetAwaiter().GetResult()`.
10. **Missing aggregate factory**: `AddRepository` requires a factory function: `es.AddRepository<MyAggregate>(key => new MyAggregate(key))`.
11. **Missing `[MessageName]`**: every registered event type must declare one — registration throws without it. Never write `EventType`; that member no longer exists. See [stable message names](../event-sourcing/domain-events.md#stable-message-names).

## Deep Dive Links

- [Getting Started](../getting-started/index.md) - Full 5-minute quickstart
- [Core Concepts](../core-concepts/index.md) - Actions, handlers, context, results, DI, configuration
- [Handlers](../handlers.md) - Handler patterns deep dive
- [Pipeline & Middleware](../pipeline/index.md) - Request pipeline and middleware
- [Transports](../transports/index.md) - Multi-transport messaging
- [Event Sourcing](../event-sourcing/index.md) - Event stores, repositories, snapshots, projections
- [Domain Modeling](../domain-modeling/index.md) - Aggregates, entities, value objects
- [Data Providers](../data-providers/index.md) - SQL Server, Postgres, CosmosDB, MongoDB
- [Patterns](../patterns/index.md) - Outbox, inbox, dead letter, claim check
- [Observability](../observability/index.md) - Metrics, tracing, health checks
- [Security](../security/index.md) - Authentication, encryption, audit logging
- [Testing](../testing/index.md) - Test utilities and strategies
- [Deployment](../deployment/index.md) - ASP.NET Core, Docker, K8s, serverless
- [Migration from MediatR](../migration/from-mediatr.md) - Step-by-step migration guide
