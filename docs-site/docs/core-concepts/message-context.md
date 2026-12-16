---
sidebar_position: 2
title: Message Context
description: Learn how to use the message context to pass metadata through the Dispatch pipeline.
---

# Message Context

The message context carries metadata through the pipeline, enabling correlation, multi-tenancy, and custom data propagation.

:::info Why Should I Care?

Without message context, every handler needs to manually thread correlation IDs, tenant info, and user identity through its own method parameters and down into every service it calls. Message context solves this by handing each handler and each middleware **one per-dispatch object** they can read and write -- similar to `HttpContext` in ASP.NET Core, but for any dispatch pipeline (HTTP, queue, background job). The pipeline passes it to your handler as a parameter of `HandleAsync`, so the context your handler sees is always the one for the message it is handling. It belongs to that one dispatch: read what you need inside `HandleAsync` and do not keep a reference to it after your awaited work completes.
:::

## Before You Start

- **.NET 10.0**
- Install the required package:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [actions and handlers](./actions-and-handlers.md) and [pipeline concepts](../pipeline/index.md)

## What is Message Context?

Every message dispatch has an associated `IMessageContext` that flows through the pipeline. It contains:

- **MessageId** - Unique identifier for this message
- **CorrelationId** - Unique identifier linking related operations
- **CausationId** - ID of the operation that caused this one
- **Items** - Key-value store for transport-specific and custom data
- **Features** - Typed feature collection for cross-cutting concerns (identity, routing, processing state, etc.)

## Accessing Context

### In Handlers

A handler receives the context of the message it is handling as a parameter of `HandleAsync`:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly ILogger<CreateOrderHandler> _logger;

    public CreateOrderHandler(ILogger<CreateOrderHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        // Core property (direct on interface)
        var correlationId = context.CorrelationId;

        // Cross-cutting concerns via feature extensions
        var tenantId = context.GetTenantId();
        var userId = context.GetUserId();

        // Use in logging
        _logger.LogInformation(
            "Processing order for tenant {TenantId} with correlation {CorrelationId}",
            tenantId,
            correlationId);
    }
}
```

### In a service beneath a handler

Pass the context down as an argument. That works on every host and costs nothing.

When code cannot be handed the context, register `IMessageContextAccessor`. It is opt-in, as
`IHttpContextAccessor` is in ASP.NET Core; `AddDispatch()` does not register it, and resolving it on a host
that has not registered it fails.

```csharp
services.AddDispatch();
services.AddMessageContextAccessor();
```

With the accessor registered, the dispatcher publishes the current context for the duration of each
handler and `IMessageContextAccessor.MessageContext` returns it; outside a dispatch it returns `null`.
Publishing is one `AsyncLocal` write per dispatch. Measured in November 2026 in a Release build under the unit-test host,
with singleton handlers that complete synchronously, a command and a typed query allocate 0 B per dispatch
without the accessor and 160 B (on a caller's context) or 184 B (no context passed) with it. Tenant and authorization middleware and scoped handlers
add their own allocations and were not part of that measurement.

### In Middleware

Middleware receives context directly:

```csharp
public class LoggingMiddleware : IDispatchMiddleware
{
    private readonly ILogger<LoggingMiddleware> _logger;

    public LoggingMiddleware(ILogger<LoggingMiddleware> logger)
    {
        _logger = logger;
    }

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        var correlationId = context.CorrelationId;

        _logger.LogInformation(
            "[{CorrelationId}] Handling {MessageType}",
            correlationId,
            message.GetType().Name);

        return await nextDelegate(message, context, cancellationToken);
    }
}
```

## Core Properties vs Features

`IMessageContext` has 7 core properties plus a typed `Features` dictionary for cross-cutting concerns:

### Core Properties (Direct on Interface)

| Property | Type | Purpose |
|----------|------|---------|
| `MessageId` | `string?` | Unique message identifier |
| `CorrelationId` | `string?` | Links related operations |
| `CausationId` | `string?` | Links to causing message |
| `Message` | `IDispatchMessage?` | The message payload |
| `RequestServices` | `IServiceProvider` | Scoped DI container |
| `Items` | `IDictionary<string, object>` | Transport metadata and custom data |
| `Features` | `IDictionary<Type, object>` | Typed feature collection |

### Feature Interfaces

Cross-cutting concerns are accessed via typed feature interfaces:

| Feature | Properties | Use Case |
|---------|-----------|----------|
| `IMessageIdentityFeature` | UserId, TenantId, SessionId, WorkflowId, ExternalId, TraceParent | Identity and multi-tenancy |
| `IMessageProcessingFeature` | ProcessingAttempts, IsRetry, FirstAttemptTime, DeliveryCount | Retry and delivery tracking |
| `IMessageValidationFeature` | ValidationPassed, ValidationTimestamp | Validation state |
| `IMessageTimeoutFeature` | TimeoutExceeded, TimeoutElapsed | Timeout tracking |
| `IMessageRateLimitFeature` | RateLimitExceeded, RateLimitRetryAfter | Rate limiting |
| `IMessageRoutingFeature` | RoutingDecision, PartitionKey, Source | Routing decisions |
| `IMessageTransactionFeature` | Transaction, TransactionId | Transaction context |
| `ITransportDeliveryFeature` | TransportName, DeliveryId, MessageId, TryGetProperty, TryGetProviderValue | What the transport knows about the delivery (read-only; `null` off the inbound pump) |

```csharp
using Excalibur.Dispatch.Features;

// Read via convenience extensions
var tenantId = context.GetTenantId();
var isRetry = context.GetIsRetry();
var partitionKey = context.GetPartitionKey();

// Write via feature instance
var identity = context.GetOrCreateIdentityFeature();
identity.TenantId = "acme-corp";
identity.UserId = currentUser.Id;

// Processing state
var processing = context.GetOrCreateProcessingFeature();
processing.ProcessingAttempts++;
```

### Reading transport metadata in a handler

A message that arrived over a transport carries what the broker reported, on a read-only feature. It lives
in the transport abstractions package, so a handler that reads it takes a dependency on transports
deliberately rather than by accident.

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport;

public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken)
    {
        var delivery = context.GetTransportDeliveryFeature();
        if (delivery is null)
        {
            // No transport reported metadata for this dispatch.
            return ValueTask.CompletedTask;
        }

        // The transport's own name, and the two identifiers.
        var transport = delivery.TransportName;
        var deliveryId = delivery.DeliveryId;
        var messageId = delivery.MessageId;

        // The broker's native values, under the published key constants. Every lookup can miss.
        if (delivery.TryGetProviderValue(TransportOrderingMetadata.KafkaPartitionKey, out var partition)
            && delivery.TryGetProviderValue(TransportOrderingMetadata.KafkaOffsetKey, out var offset))
        {
            Console.WriteLine($"{transport} {partition}/{offset} delivery {deliveryId} message {messageId}");
        }

        // A header the sender carried outside the body.
        if (delivery.TryGetProperty("x-source-system", out var source))
        {
            Console.WriteLine($"from {source}");
        }

        return ValueTask.CompletedTask;
    }
}
```

Four things to know before you rely on it:

- **`null` does not mean the dispatch was in-process.** Several transports hand the pipeline an
  already-deserialized message with no broker metadata to report, and those read `null` too. Use
  `IMessageDirectionFeature` for the local-versus-remote question.
- **Never key an idempotency store on `DeliveryId`.** It names one delivery: a redelivery of the same
  message reports a different value, and two concurrent receivers of one queue may report the same value
  for two different messages. `MessageId` is the only member here that may key deduplication, and `null`
  there means the message has no identity that survives redelivery — so nothing can deduplicate it.
- **Provider-data keys belong to the transport.** Only the constants on `TransportOrderingMetadata` are a
  supported contract; any other key is one provider's implementation detail. Every lookup can miss, and a
  reader must not fail when it does.
- **The feature is valid for the duration of the dispatch.** Do not capture it beyond the handler's return;
  by then the provider may have settled the delivery and released what those values name.

## Context Items

Use context items to pass custom data through the pipeline.

### Setting Items

Items are typically set early in the pipeline (middleware):

```csharp
using Microsoft.AspNetCore.Http;

public class TenantMiddleware : IDispatchMiddleware
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public TenantMiddleware(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        // Extract tenant from HTTP header and set on identity feature
        var tenantId = _httpContextAccessor.HttpContext?.Request
            .Headers["X-Tenant-Id"]
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(tenantId))
        {
            var identity = context.GetOrCreateIdentityFeature();
            identity.TenantId = tenantId;
        }

        return await nextDelegate(message, context, cancellationToken);
    }
}
```

### Reading Items

```csharp
// Get with type (for custom/transport-specific data)
var customValue = context.GetItem<string>("MyCustomKey");

// Check existence and get value
if (context.ContainsItem("MyCustomKey"))
{
    var value = context.GetItem<string>("MyCustomKey");
    // Use value
}

// Get all items
var items = context.Items;
```

### Type-Safe Context Extensions

Define extension methods for type-safe access to custom data:

```csharp
public static class OrderContextExtensions
{
    private const string OrderIdKey = "Order.OrderId";

    public static string? GetOrderId(this IMessageContext context)
        => context.GetItem<string>(OrderIdKey);

    public static void SetOrderId(this IMessageContext context, string orderId)
        => context.SetItem(OrderIdKey, orderId);
}

// Usage
context.SetOrderId("ORD-12345");
var orderId = context.GetOrderId();
```

:::info Ambient Tenant Context

The current tenant is exposed as the ambient `ITenantContext` (registered via `AddTenantContext()`, which `AddExcaliburA3()` calls for you). That context reports whichever tenant the current execution flow has established through `TenantContextHolder.BeginScope` — it does not select a tenant of its own, and no framework component substitutes one when the scope is empty. On `Excalibur.Hosting.Web`, the per-request middleware opens that scope from the request's `X-Tenant-Id` header or `tenantId` query value (both must parse as a `Guid`); when a request supplies neither, the scope is opened with no tenant and `ITenantContext.HasTenant` reports `false`. A single-tenant deployment that wants every operation to run under one identity opens the scope itself, using the framework's single-tenant identifier `TenantDefaults.DefaultTenantId`. Read that identifier from the constant rather than copying its literal value — it is the identity your rows are stored under, so a hardcoded copy that drifts from it silently changes which rows an operation can see.

```csharp
services.AddExcaliburA3()
    .UsePostgres();

// Multi-tenant: establish the ambient tenant per request before dispatching.
// Excalibur.Hosting.Web wires this middleware automatically; to scope manually:
var tenantId = httpContext?.Request.Headers["X-Tenant-ID"].FirstOrDefault();
using (TenantContextHolder.BeginScope(tenantId))
{
    // ITenantContext.TenantId resolves to this tenant here.
}
```

Web apps built on `Excalibur.Hosting.Web` establish the ambient tenant per request automatically (from HTTP headers / message properties, falling back to the configured default). The ambient `ITenantContext` is used by A3 authorization, grants, and audit search — which **fail closed** when no tenant is resolved. Audit retrieval by event ID is not tenant-scoped; see [Audit Logging](../compliance/audit-logging.md#multi-tenant-isolation).
:::

## Correlation ID

The correlation ID links all related operations together.

### Automatic Generation

When dispatching without an existing context, a new `CorrelationId` is generated:

```csharp
// Top-level dispatch - new CorrelationId generated
await dispatcher.DispatchAsync(action, cancellationToken);
```

### Preserving Correlation

When dispatching from within a handler, pass `context.CreateChildContext()` (namespace `Excalibur.Dispatch.Features`). The follow-up is a child of the message being handled and keeps its correlation:

```csharp
public sealed class OrderHandler : IActionHandler<CreateOrderAction>
{
    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        // Child dispatch - same CorrelationId
        await _dispatcher.DispatchAsync(new NotifyAction(), context.CreateChildContext(), ct);
    }
}
```

A `DispatchAsync(message, ct)` inside a handler, with no context, is a child only on a host that called
`services.AddMessageContextAccessor()`. On a default host it starts a new root: no correlation, causation,
tenant or user is carried over. Analyzer [DISP009](../diagnostics/DISP009.md) reports that call when it is
written inside `HandleAsync`. It does not see a call made by a service the handler calls; such a call
starts a root on a default host and nothing reports it, so pass the context down.

### External Correlation

For an ASP.NET Core request, build the context from the request rather than assembling one by hand.
`CreateDispatchMessageContext` reads the correlation, causation, tenant and user values from the
request, applies the allowlisted header capture, and carries `RequestServices` so scoped dependencies
resolve:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AspNetCore;
using Excalibur.Dispatch.Messaging;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

var app = WebApplication.Create();

app.MapPost("/orders", async (HttpContext http, CreateOrderAction action, IDispatcher dispatcher, CancellationToken ct) =>
{
    var context = http.CreateDispatchMessageContext();
    var result = await dispatcher.DispatchAsync(action, context, ct);

    http.Response.Headers[WellKnownHeaderNames.CorrelationId] = context.CorrelationId;
    return result.Succeeded ? Results.Accepted() : Results.Problem(result.ErrorMessage);
});

// The action this endpoint accepts. A type declaration follows the top-level statements above.
public sealed record CreateOrderAction(string CustomerId) : IDispatchAction<bool>;
```

`WellKnownHeaderNames` is where the header spellings live — `CorrelationId`, `CausationId`, `TenantId`,
`ETag`, `RaisedBy`. Use the constants rather than the literal, so a rename reaches every reader.

:::note The construction below the surface
`MessageContext` takes the message and an `IServiceProvider` on its constructor, so
`new MessageContext { ... }` with no arguments does not compile. Prefer
`CreateDispatchMessageContext()` for a request,
`DispatchContextInitializer.CreateFromHeaders(headers)` for any other inbound envelope, or the
`DispatchAsync(message, cancellationToken)` overload, which creates the context for you.
:::

## Causation Chain

Track what caused what with causation IDs:

```csharp
// Original action
// CorrelationId: abc123
// CausationId: (none - this is the root)

// Child action dispatched from handler
// CorrelationId: abc123 (same)
// CausationId: original-message-id
```

This creates an audit trail:
- All related actions share the same `CorrelationId`
- Each action knows what caused it via `CausationId`

## Child Context Creation

Create child contexts for cascading messages:

```csharp
var childContext = context.CreateChildContext();
```

**Propagated automatically:**
- `CorrelationId` - Maintains distributed tracing
- `IMessageIdentityFeature` (TenantId, UserId, SessionId, WorkflowId, ExternalId, TraceParent)
- `IMessageRoutingFeature.Source` - Preserves origin tracking

**Set automatically:**
- `CausationId` - Set to parent's `MessageId`
- `MessageId` - New unique identifier

## Context in Distributed Systems

When messages cross service boundaries:

### Outgoing Messages

```csharp
public class OutboxMiddleware : IDispatchMiddleware
{
    private readonly IOutboxWriter _outboxWriter;

    public OutboxMiddleware(IOutboxWriter outboxWriter)
    {
        _outboxWriter = outboxWriter;
    }

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PostProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        var result = await nextDelegate(message, context, cancellationToken);

        // The writer takes correlation, causation and the context items from the
        // context you pass and puts them on the staged message; nothing to copy by hand.
        await _outboxWriter.WriteAsync(message, destination: "orders", context, cancellationToken);

        return result;
    }
}
```

### Incoming Messages

**You do not restore context by hand.** Register the inbound pump and the framework does it, including
several things a hand-written consumer cannot easily reproduce:

```csharp
using Microsoft.Extensions.DependencyInjection;

public static class InboundPumpRegistration
{
    public static void Configure(IServiceCollection services)
    {
        services.AddDispatch(dispatch => dispatch.UseKafka("orders", k => k.BootstrapServers("localhost:9092")));

        // One registration per transport name. The pump receives, rebuilds the context, dispatches to your
        // handler, and acknowledges or dead-letters on the outcome.
        services.AddTransportInboundPump("orders");
    }
}
```

What the pump restores before your handler runs:

| | |
|---|---|
| **A DI scope per message** | your scoped handler dependencies resolve per message, not from the root container |
| **Correlation and causation** | from the CloudEvent's `correlationid` / `causationid`. Without this a correlation chain ends at every transport hop |
| **`MessageId`** | and it logs when a message arrives unkeyed, rather than inventing one silently |
| **Tenant identity** | from the CloudEvent `tenantid` attribute or the `tenant-id` property, then enforced against the endpoint's tenancy mode — a message naming a different tenant than the endpoint serves is **refused**, not accepted |
| **Message direction** | `MessageDirection.Inbound`, which is what middleware that verifies or refuses inbound traffic reads. Omit it and that middleware does not fire |
| **Transport headers** | the whole property bag under one key, `context.Items["transport.properties"]` |

In your handler, read what you need through the context:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

[MessageName("Contoso.Orders.OrderPlaced")]
public sealed record OrderPlaced(Guid OrderId) : DomainEvent;

public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(
        OrderPlaced eventMessage,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var correlation = context.CorrelationId;
        var tenant = context.GetTenantId();

        // The headers the message arrived with, if you need one the framework does not model.
        if (context.Items.TryGetValue("transport.properties", out var raw)
            && raw is IReadOnlyDictionary<string, object> properties)
        {
            // ...
        }
    }
}
```

:::warning Do not copy the inbound property bag into context items
A context item is put on the wire by every remote transport, written into message metadata, and
persisted by at least one outbox provider. Copying every inbound header into `Items` therefore
forwards the caller's `Authorization` and `Cookie` to every downstream system and stores them. This
framework did exactly that once and the behaviour was removed; the headers now arrive under the single
`transport.properties` key instead. To carry an additional value **beyond this process**, mark it for
propagation explicitly rather than copying the bag.
:::

#### Choosing a receive path

Three mechanisms sit near inbound messages and they do different jobs. Only the pump receives.

| | receives from the broker | de-duplicates | drains stored entries | register with |
|---|---|---|---|---|
| Inbound pump | **yes** | no | — | `AddTransportInboundPump(name)` |
| Inbox middleware | no | **yes** | — | `UseInbox()` on `IDispatchBuilder` |
| Inbox store-and-drain | no — you hand it the message | — | **yes**, on a hosted service | `AddInboxHostedService()` |

**For an at-least-once broker, use the pump together with `UseInbox()`.** The pump restores the context
and dispatches; the middleware makes a redelivery idempotent. They compose — transport → pump →
`InboxMiddleware` → handler — and neither replaces the other. `UseIdempotency()` is an alias for the
same middleware.

`UseInbox()` has two modes and picks automatically: **Full** when an `IInboxStore` is registered, which
persists the receipt before your handler runs and therefore survives a restart; **Light** otherwise,
which de-duplicates in memory. `UseInbox()` registers the in-memory deduplicator itself, so the Light
path is always available and seating the middleware never leaves you with no de-duplication at all.
Choose Full when a duplicate must still be refused after a process restart.

The third row is a different shape: `IInbox.SaveMessageAsync(...)` accepts a message now, and
`IInbox.RunInboxDispatchAsync(dispatcherId, ct)` — or `IInboxProcessor.Init(dispatcherId)` plus
`DispatchPendingMessagesAsync(ct)`, the same pair the outbox exposes — processes it later. Reach for it
when acceptance and processing must be separated, or when you drive the drain yourself on a serverless
trigger rather than running a hosted service.

:::caution The inbox registrations are split across two packages
`AddExcaliburInbox(...)` lives in **`Excalibur.Inbox`** and gives you the store plus its startup
prerequisite validation. It does **not** register the hosted service. `AddInboxHostedService()`,
`MessageInbox` and `InboxProcessor` are in **`Excalibur.Outbox`**. So installing `Excalibur.Inbox`
alone gives you the de-duplication store but nothing that drains it; add
`AddInboxHostedService()` from the outbox package for the store-and-drain path.
:::

#### Hosting without the pump

For a host that owns its own receive loop — an Azure Function, a custom worker — build the context from
headers with the shipped factory rather than by hand. It reads only the correlation, causation, trace,
user and tenant headers and **ignores the rest**, which is the same default-deny rule as above:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

public static class CustomReceiveLoop
{
    public static ValueTask<IMessageResult> HandleAsync(
        IDispatcher dispatcher,
        IDispatchMessage message,
        IDictionary<string, string?> headers,
        CancellationToken cancellationToken)
    {
        var context = DispatchContextInitializer.CreateFromHeaders(headers);
        return dispatcher.DispatchAsync(message, context, cancellationToken);
    }
}
```

`CreateFromMetadata` does the same from a metadata dictionary or a `MessageMetadata`, and
`CreateDefaultContext(IServiceProvider)` seeds correlation from `Activity.Current` when there is no
inbound envelope to read. For an ASP.NET Core request, `httpContext.CreateDispatchMessageContext()`
does it from the request, with the same allowlisted header capture.

## Best Practices

### Do

- Use feature extensions for cross-cutting concerns (`GetTenantId()`, `GetUserId()`)
- Use type-safe extension methods for custom Items data
- Propagate context in child dispatches
- Include correlation in all logging
- Preserve context across service boundaries

### Don't

- Store large objects in context items
- Use context for data that should be in the action
- Assume Items exist without checking
- Modify context in handlers (do it in middleware)
- Use Items for data that has a feature interface (identity, routing, processing state)

## What's Next

- [Results and Errors](results-and-errors.md) - Handle success and failure
- [Configuration](configuration.md) - Configure Dispatch options
- [Pipeline](../pipeline/index.md) - Add behaviors that interact with context
- [Middleware](../middleware/index.md) - Cross-cutting concerns using context

## See Also

- [Actions and Handlers](./actions-and-handlers.md) — Define the messages that flow through the context pipeline
- [MessageContext Design](../architecture/messagecontext-design.md) — Architectural decisions behind the MessageContext design
- [MessageContext Items Usage](../architecture/messagecontext-items-usage.md) — Patterns and conventions for using context items across the framework
- [Custom Middleware](../middleware/custom.md) — Build middleware that reads and writes context items
