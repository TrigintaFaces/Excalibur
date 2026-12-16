---
sidebar_position: 1
title: Handlers
description: Action handlers for commands and queries, plus event handlers for pub-sub
---

# Handlers

Dispatch provides two types of handlers: **action handlers** for request/response patterns and **event handlers** for pub-sub notifications.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [getting started](./getting-started/index.md) and [dependency injection](./core-concepts/dependency-injection.md)

## Action Handlers

Action handlers process actions (commands and queries) dispatched through the pipeline.

### Commands (No Return Value)

Use `IActionHandler<TAction>` for commands that don't return data:

```csharp
using Excalibur.Dispatch;

public record CreateOrderAction(string CustomerId, List<string> Items) : IDispatchAction;

public class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly IOrderRepository _repository;

    public CreateOrderHandler(IOrderRepository repository)
    {
        _repository = repository;
    }

    public async ValueTask HandleAsync(
        CreateOrderAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = action.CustomerId,
            Items = action.Items,
            Status = OrderStatus.Created
        };

        await _repository.SaveAsync(order, cancellationToken);
    }
}
```

### Queries (With Return Value)

Use `IActionHandler<TAction, TResult>` for queries that return data:

```csharp
using Excalibur.Dispatch;

public record GetOrderAction(Guid OrderId) : IDispatchAction<Order>;

public class GetOrderHandler : IActionHandler<GetOrderAction, Order>
{
    private readonly IOrderRepository _repository;

    public GetOrderHandler(IOrderRepository repository)
    {
        _repository = repository;
    }

    public async ValueTask<Order> HandleAsync(
        GetOrderAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        return await _repository.GetByIdAsync(action.OrderId, cancellationToken);
    }
}
```

## Event Handlers

Event handlers subscribe to domain events for pub-sub messaging. Multiple handlers can process the same event.

```csharp
using Excalibur.Dispatch;

public record OrderCreatedEvent(Guid OrderId, string CustomerId, DateTime CreatedAt)
    : IDispatchEvent;

public class SendOrderConfirmationHandler : IEventHandler<OrderCreatedEvent>
{
    private readonly IEmailService _emailService;

    public SendOrderConfirmationHandler(IEmailService emailService)
    {
        _emailService = emailService;
    }

    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        await _emailService.SendOrderConfirmationAsync(
            @event.OrderId,
            @event.CustomerId,
            cancellationToken);
    }
}

public class UpdateInventoryHandler : IEventHandler<OrderCreatedEvent>
{
    private readonly IInventoryService _inventoryService;

    public UpdateInventoryHandler(IInventoryService inventoryService)
    {
        _inventoryService = inventoryService;
    }

    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        await _inventoryService.ReserveItemsAsync(
            @event.OrderId,
            cancellationToken);
    }
}
```

## Handler Registration

Register handlers during service configuration:

```csharp
// Auto-discover all handlers in an assembly (recommended)
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// Or register from multiple assemblies
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(OrderHandler).Assembly);
    dispatch.AddHandlersFromAssembly(typeof(InventoryHandler).Assembly);
});
```

## Dispatching Messages

### Dispatching Actions

Dispatch manages message context automatically - no explicit context needed:

```csharp
public class OrderService
{
    private readonly IDispatcher _dispatcher;

    public OrderService(IDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public async Task<Order> GetOrderAsync(Guid orderId, CancellationToken ct)
    {
        var action = new GetOrderAction(orderId);

        // Name both type arguments to get a typed IMessageResult<Order>, which carries ReturnValue.
        var result = await _dispatcher.DispatchAsync<GetOrderAction, Order>(action, ct);

        if (result.Succeeded)
            return result.ReturnValue;

        throw new OrderNotFoundException(orderId);
    }

    public async Task CreateOrderAsync(string customerId, List<string> items, CancellationToken ct)
    {
        var action = new CreateOrderAction(customerId, items);

        // Simple dispatch without explicit context
        var result = await _dispatcher.DispatchAsync(action, ct);

        if (!result.Succeeded)
            throw new OrderCreationException(result.ErrorMessage);
    }
}
```

### Publishing Events

```csharp
public class OrderService
{
    private readonly IDispatcher _dispatcher;

    public async Task CompleteOrderAsync(Guid orderId, CancellationToken ct)
    {
        // ... order completion logic ...

        // Publish the follow-on event. When this runs inside a dispatch
        // (e.g. invoked from a handler), DispatchAsync propagates
        // correlation/tenant and sets CausationId to the parent message,
        // preserving the causal chain. Handlers must remain idempotent.
        var @event = new OrderCompletedEvent(orderId, DateTime.UtcNow);
        await _dispatcher.DispatchAsync(@event, ct);
    }
}
```

### Context setter registration

`HandlerActivatorRegistry.RegisterContextSetter<THandler>` provides a typed context setter for handlers that need one. A registration completed before dispatch begins is observed even when activation or dispatch plans have already been cached or frozen. Replacing a registration affects subsequent dispatches; a dispatch overlapping the replacement can observe either complete setter. `IMessageContextAware.SetContext` takes precedence over registry setters.

Prefer registering setters during startup. Late registration remains supported, but singleton handlers still need their own concurrency discipline when storing mutable per-dispatch state. A registry replacement does not serialize concurrent handler executions.

## Context Propagation

A handler receives the context of the message it is handling as a parameter. To dispatch a follow-up message, pass `context.CreateChildContext()` (namespace `Excalibur.Dispatch.Features`): the follow-up is a child of the message being handled and keeps its lineage for distributed tracing and debugging.

### Top-Level vs Nested Dispatch

```csharp
using Microsoft.AspNetCore.Mvc;

public class OrderController : ControllerBase
{
    private readonly IDispatcher _dispatcher;

    [HttpPost]
    public async Task<IActionResult> CreateOrder(CreateOrderRequest request, CancellationToken ct)
    {
        // Top-level dispatch: context created automatically
        var result = await _dispatcher.DispatchAsync(
            new CreateOrderAction(request.CustomerId, request.Items), ct);

        return result.Succeeded
            ? Ok()
            : Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
    }
}

public class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly IDispatcher _dispatcher;
    private readonly IOrderRepository _repository;

    public CreateOrderHandler(IDispatcher dispatcher, IOrderRepository repository)
    {
        _dispatcher = dispatcher;
        _repository = repository;
    }

    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        var order = new Order { Id = Guid.NewGuid(), CustomerId = action.CustomerId };
        await _repository.SaveAsync(order, ct);

        // Nested dispatch: a child of CreateOrderAction
        await _dispatcher.DispatchAsync(
            new ValidateInventoryAction(order.Id, action.Items), context.CreateChildContext(), ct);
    }
}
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

### What Gets Propagated

A context created with `context.CreateChildContext()` carries:

| Property | Behavior |
|----------|----------|
| `CorrelationId` | Copied from parent (maintains distributed trace) |
| `TenantId` | Copied from parent (multi-tenant isolation) |
| `UserId` | Copied from parent (audit trail) |
| `SessionId` | Copied from parent (message grouping) |
| `WorkflowId` | Copied from parent (saga orchestration) |
| `TraceParent` | Copied from parent (OpenTelemetry integration) |
| `Source` | Copied from parent (origin tracking) |
| `CausationId` | Set to parent's `MessageId` (causal chain) |
| `MessageId` | New unique ID generated |

### How `DispatchAsync` Behaves by Context

What a dispatch means depends on the context you pass:

| Call | Behavior |
|------|----------|
| `DispatchAsync(message, context.CreateChildContext(), cancellationToken)` | Dispatches a child message: a fresh `MessageId`, `CausationId` set to the parent's `MessageId`, and the parent's correlation, tenant and identity. Works on every host. |
| `DispatchAsync(message, context, cancellationToken)` | Dispatches **on** the context you pass. Use it with a context you own; do not pass the context a handler is currently running with. |
| `DispatchAsync(message, cancellationToken)` outside a handler | Creates a fresh root context. |
| `DispatchAsync(message, cancellationToken)` inside a handler | A **new root** on a default host: no correlation, causation, tenant or user is carried over. A child only when the host called `services.AddMessageContextAccessor()`. |

Inside a handler, dispatch through the context you were handed:

```csharp
using Excalibur.Dispatch.Features;

public sealed class PlaceOrderHandler(IDispatcher dispatcher) : IActionHandler<PlaceOrder>
{
    public async ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        // Child of PlaceOrder: same CorrelationId, CausationId = PlaceOrder's MessageId.
        await dispatcher.DispatchAsync(new ReserveStock(action.Sku), context.CreateChildContext(), cancellationToken);
    }
}
```

Analyzer [DISP009](./diagnostics/DISP009.md) reports a `DispatchAsync(message, cancellationToken)` written
inside a handler and offers a fix that rewrites it to the form above.

:::caution A service called by a handler
DISP009 sees only calls written inside `HandleAsync`. A service your handler calls that dispatches with
`DispatchAsync(message, cancellationToken)` starts a new root on a default host, and nothing reports it:
no exception, no log line, a well-formed message without its parent's correlation, tenant or user. Pass
the context down to that service and have it dispatch on `context.CreateChildContext()`.
:::

The three-argument overload dispatches **on** the context you give it, and a context carries one dispatch
at a time. Running a second message on a context that is still handling one replaces the message the
handler is handling. On a host that registered the accessor, passing the context a handler is currently
being run with throws `InvalidOperationException`. On a default host nothing refuses it: dispatching one
message at a time per context is your obligation. From inside a handler, always pass
`context.CreateChildContext()`. A context you own can be reused for a new dispatch once the previous one
has finished.

Where the refusal is in force it covers the calling flow only. Work a handler started and did not await is
not covered, and must not dispatch on the handler's context.

### Reading the context outside a handler

`IMessageContextAccessor` is opt-in, as `IHttpContextAccessor` is in ASP.NET Core. `AddDispatch()` does not
register it. Prefer passing the context as an argument; when code cannot be handed the context, register
the accessor:

```csharp
services.AddDispatch();
services.AddMessageContextAccessor();
```

With the accessor registered, the dispatcher publishes the current context for the duration of each
handler, `IMessageContextAccessor.MessageContext` returns it, and a
`DispatchAsync(message, cancellationToken)` made while a handler is running is a child of that handler's
message. Without it, resolving `IMessageContextAccessor` fails and nothing is published.

### Do not keep the message context

A message context belongs to one dispatch. When the dispatch finishes, the framework takes the context back
and reuses it for another message. Do not store it in a field, capture it in a task you do not await, or
hand it to anything that outlives the handler. Copy the values you need instead.

Until the instance is reused, reading `Items` or `Features` on a kept reference throws
`ObjectDisposedException`. After it has been reused there is no error: the reference now reads and writes a
different message. This is the same rule ASP.NET Core has for `HttpContext`.

:::note What the accessor costs

On a default host a dispatch publishes nothing. Measured in November 2026 in a Release build under the unit-test host, with
singleton handlers that complete synchronously, a command and a typed query each allocate 0 B per dispatch,
both on a context the caller supplies and with no context passed. With the accessor registered the same
dispatches allocate 160 B (on a caller's context) or 184 B (no context passed): one `AsyncLocal` write per dispatch, whose
size grows with the number of `AsyncLocal` values your application keeps live. Tenant and authorization
middleware and scoped handlers add their own allocations and were not part of this measurement.
:::

```csharp
// From a controller or service (top-level) - creates a fresh root context
await _dispatcher.DispatchAsync(action, cancellationToken);

// From within a handler (nested) - a child of the message being handled
await _dispatcher.DispatchAsync(childAction, context.CreateChildContext(), cancellationToken);
```

### Causal Chain Example

When `DispatchAsync` is called from within a handler, the message chain becomes traceable:

```
CreateOrderAction (MessageId: "msg-001")
    └── ValidateInventoryAction (MessageId: "msg-002", CausationId: "msg-001")
            └── ReserveStockAction (MessageId: "msg-003", CausationId: "msg-002")
```

All three messages share the same `CorrelationId`, making it easy to trace the entire business transaction in logs and monitoring tools.

## Streaming Handlers

Dispatch provides specialized handlers for processing large documents and data streams efficiently using `IAsyncEnumerable<T>`. These handlers enable memory-efficient processing without loading entire datasets into memory.

### Document-to-Stream Handler

Use `IStreamingDocumentHandler<TDocument, TOutput>` when a single document produces multiple outputs:

```csharp
using Excalibur.Dispatch;
using System.Runtime.CompilerServices;

public record CsvDocument(string Content) : IDispatchDocument;

public class CsvRowHandler : IStreamingDocumentHandler<CsvDocument, DataRow>
{
    public async IAsyncEnumerable<DataRow> HandleAsync(
        CsvDocument document,
        IMessageContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var line in document.Content.Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return ParseRow(line);
        }
    }

    private DataRow ParseRow(string line) => new DataRow(line.Split(','));
}
```

**Use cases:**
- CSV/JSON parsing into records
- Document splitting into pages
- Entity extraction from text
- Report row generation

### Stream Consumer Handler

Use `IStreamConsumerHandler<TDocument>` to consume an incoming stream of documents:

```csharp
using Excalibur.Dispatch;

public class BatchImportHandler : IStreamConsumerHandler<DataRow>
{
    private readonly IDatabase _database;

    public BatchImportHandler(IDatabase database) => _database = database;

    public async Task HandleAsync(
        IAsyncEnumerable<DataRow> documents,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var batch = new List<DataRow>();
        await foreach (var row in documents.WithCancellation(cancellationToken))
        {
            batch.Add(row);
            if (batch.Count >= 1000)
            {
                await _database.BulkInsertAsync(batch, cancellationToken);
                batch.Clear();
            }
        }
        if (batch.Count > 0)
        {
            await _database.BulkInsertAsync(batch, cancellationToken);
        }
    }
}
```

**Use cases:**
- Batch imports with buffering
- ETL sinks writing to storage
- Message queue consumers
- Aggregation pipelines

### Stream Transform Handler

Use `IStreamTransformHandler<TInput, TOutput>` for stream-to-stream transformations:

```csharp
using Excalibur.Dispatch;
using System.Runtime.CompilerServices;

public class EnrichmentHandler : IStreamTransformHandler<CustomerRecord, EnrichedCustomer>
{
    private readonly IExternalService _service;

    public EnrichmentHandler(IExternalService service) => _service = service;

    public async IAsyncEnumerable<EnrichedCustomer> HandleAsync(
        IAsyncEnumerable<CustomerRecord> input,
        IMessageContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var record in input.WithCancellation(cancellationToken))
        {
            var enriched = await _service.EnrichAsync(record, cancellationToken);
            yield return enriched;
        }
    }
}
```

**Use cases:**
- Data enrichment from external sources
- Format conversion
- Filtering and aggregation
- Batching and flattening

### Progress Document Handler

Use `IProgressDocumentHandler<TDocument>` for long-running operations with progress reporting:

```csharp
using Excalibur.Dispatch.Delivery;

public class PdfExportHandler : IProgressDocumentHandler<ExportDocument>
{
    public async Task HandleAsync(
        ExportDocument document,
        IProgress<DocumentProgress> progress,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var pages = document.GetPages();
        var total = pages.Count;

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProcessPageAsync(pages[i], cancellationToken);

            progress.Report(DocumentProgress.FromItems(
                itemsProcessed: i + 1,
                totalItems: total,
                currentPhase: $"Processing page {i + 1} of {total}"));
        }

        progress.Report(DocumentProgress.Completed(total, "Export complete"));
    }
}
```

**Use cases:**
- Large file processing
- Multi-step transformations
- Report generation
- Data migrations

### Streaming Handler Summary

| Interface | Input | Output | Purpose |
|-----------|-------|--------|---------|
| `IStreamingDocumentHandler<TDoc, TOut>` | Single document | `IAsyncEnumerable<TOut>` | Document to stream |
| `IStreamConsumerHandler<TDoc>` | `IAsyncEnumerable<TDoc>` | `Task` | Consume stream |
| `IStreamTransformHandler<TIn, TOut>` | `IAsyncEnumerable<TIn>` | `IAsyncEnumerable<TOut>` | Transform stream |
| `IProgressDocumentHandler<TDoc>` | Document + `IProgress<T>` | `Task` | Progress reporting |

## Handler Interfaces Summary

Dispatch provides these handler interfaces:

### Recommended Handlers (Application Code)

These handlers return your business types directly. The framework automatically wraps results in `IMessageResult`:

| Interface | Purpose | Return | Framework Wraps To |
|-----------|---------|--------|-------------------|
| `IActionHandler<TAction>` | Commands without return value | `Task` | `IMessageResult` |
| `IActionHandler<TAction, TResult>` | Queries with return value | `Task<TResult>` | `IMessageResult<TResult>` |
| `IEventHandler<TEvent>` | Pub-sub event subscribers | `Task` | `IMessageResult` |
| `IDocumentHandler<TDocument>` | Document processing | `Task` | `IMessageResult` |

### Streaming Handlers

| Interface | Input | Output | Purpose |
|-----------|-------|--------|---------|
| `IStreamingDocumentHandler<TDoc, TOut>` | Single document | `IAsyncEnumerable<TOut>` | Document to stream |
| `IStreamConsumerHandler<TDoc>` | `IAsyncEnumerable<TDoc>` | `Task` | Consume stream |
| `IStreamTransformHandler<TIn, TOut>` | `IAsyncEnumerable<TIn>` | `IAsyncEnumerable<TOut>` | Transform stream |
| `IProgressDocumentHandler<TDoc>` | Document + `IProgress<T>` | `Task` | Progress reporting |

## Message Interfaces Summary

| Interface | Purpose |
|-----------|---------|
| `IDispatchAction` | Marker for commands (no return) |
| `IDispatchAction<TResult>` | Marker for queries (with return) |
| `IDispatchEvent` | Events for pub-sub dispatch |
| `IDomainEvent` | Domain events with event sourcing metadata (extends `IDispatchEvent`) |

## Best Practices

### Keep Handlers Focused

Each handler should do one thing well:

```csharp
// Good: Single responsibility
public class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        // Only creates the order
    }
}

// Good: Separate handler for side effects
public class SendOrderConfirmationHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken ct)
    {
        // Only sends confirmation
    }
}
```

### Use Constructor Injection

Handlers support full dependency injection:

```csharp
public class ComplexHandler : IActionHandler<ComplexAction>
{
    private readonly IOrderRepository _repository;
    private readonly IValidator _validator;
    private readonly ILogger<ComplexHandler> _logger;

    public ComplexHandler(
        IOrderRepository repository,
        IValidator validator,
        ILogger<ComplexHandler> logger)
    {
        _repository = repository;
        _validator = validator;
        _logger = logger;
    }

    public async ValueTask HandleAsync(ComplexAction action, IMessageContext context, CancellationToken ct)
    {
        _logger.LogInformation("Processing {ActionType}", action.GetType().Name);
        // ...
    }
}
```

### Handle Cancellation

Always respect the cancellation token:

```csharp
public async ValueTask HandleAsync(LongRunningAction action, IMessageContext context, CancellationToken ct)
{
    foreach (var item in action.Items)
    {
        ct.ThrowIfCancellationRequested();
        await ProcessItemAsync(item, ct);
    }
}
```

## See Also

- [Pipeline](./pipeline/index.md) - Add middleware for cross-cutting concerns
- [Middleware](./middleware/index.md) - Built-in and custom middleware components
- [Event Sourcing](./event-sourcing/index.md) - Build event-sourced aggregates with handlers
