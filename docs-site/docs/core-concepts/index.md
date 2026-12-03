---
sidebar_position: 3
title: Core Concepts
description: Understand the foundational concepts of Dispatch - actions, handlers, results, and the message context.
---

# Core Concepts

This section covers the foundational concepts you need to understand to use Dispatch effectively.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Complete the [Getting Started](../getting-started/index.md) guide

## Overview

Dispatch is built around a simple flow:

```mermaid
flowchart LR
    A[Action] --> B[Dispatcher]
    B --> C[Pipeline]
    C --> D[Handler]
    D --> E[Result]

    style A fill:#e3f2fd
    style B fill:#fff3e0
    style C fill:#f3e5f5
    style D fill:#e8f5e9
    style E fill:#c8e6c9
```

1. **Action** - A message representing something you want to do
2. **Dispatcher** - Routes actions to the right handler
3. **Pipeline** - Optional behaviors that run before/after handling
4. **Handler** - Code that processes the action
5. **Result** - Success or failure with optional data

## Glossary

These docs use a few words with one meaning each. A **message** is anything you dispatch
(`IDispatchMessage`). An **action** is a message one handler processes (`IDispatchAction`, handled by
`IActionHandler<T>`); a **command** is an action that returns nothing and a **query** is an action that
returns a result (`IDispatchAction<TResult>`, handled by `IActionHandler<T, TResult>`). An **event** is a
message any number of handlers react to (`IDispatchEvent`, handled by `IEventHandler<T>`); a **domain
event** (`IDomainEvent`) is an event an aggregate records and an event store persists, and an
**integration event** (`IIntegrationEvent`) is one published to other services. A **document** is a
message carrying structured data for processing (`IDispatchDocument`, handled by `IDocumentHandler<T>`).
Every message and handler interface named here is in the `Excalibur.Dispatch` namespace, so one
`using Excalibur.Dispatch;` is all a handler file needs.

## Key Concepts

### Actions

Actions are messages that represent work to be done. They're simple data classes:

```csharp
// Action without return value (command)
public record CreateOrderAction(string CustomerId, List<string> Items) : IDispatchAction;

// Action with return value (query)
public record GetOrderAction(Guid OrderId) : IDispatchAction<Order>;
```

**Learn more:** [Actions and Handlers](actions-and-handlers.md)

### Handlers

Handlers contain the business logic that processes actions:

```csharp
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        // Process the action
    }
}
```

**Learn more:** [Actions and Handlers](actions-and-handlers.md)

### Results

Results indicate success or failure without exceptions:

```csharp
var result = await dispatcher.DispatchAsync(action, cancellationToken);

if (result.Succeeded)
{
    // Handle success
}
else
{
    // Handle failure
    var error = result.ErrorMessage;
}
```

**Learn more:** [Results and Errors](results-and-errors.md)

### Message Context

Context carries metadata through the pipeline:

```csharp
public sealed class MyHandler : IActionHandler<MyAction>
{
    public async ValueTask HandleAsync(MyAction action, IMessageContext context, CancellationToken ct)
    {
        var correlationId = context.CorrelationId;
        var tenantId = context.GetItem<string>("TenantId");
    }
}
```

**Learn more:** [Message Context](message-context.md)

### Dependency Injection

Dispatch integrates seamlessly with Microsoft.Extensions.DependencyInjection:

```csharp
// Recommended pattern with fluent configuration
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    dispatch.ConfigurePipeline("Default", pipeline =>
    {
        pipeline.Use<ValidationMiddleware>();
    });
});
```

**Learn more:** [Dependency Injection](dependency-injection.md)

## Gotchas and Common Mistakes

### Local event handlers can overlap

For local event delivery through `LocalMessageBus`, Dispatch invokes each handler before awaiting the collected asynchronous operations. Asynchronous work can overlap; synchronous work runs during each invocation and can delay later handlers. Dispatch waits for all handler operations to finish. Do not rely on handler completion order or assume handlers run on separate threads.

Handlers can share the event, message context and scoped dependencies. A shared scope manages lifetime; it does not synchronize access. Coordinate shared mutable state and do not depend on another handler completing first. Remote and custom message buses can have different delivery behavior.

An action has one selected handler, but separate action dispatch calls are not thereby serialized.

### Context is per-request scoped

`IMessageContext` is created fresh for each top-level `DispatchAsync` call. Items set on the context are visible to all middleware and the handler within that pipeline execution, but are **not shared** across separate dispatches.

**The mistake:** Setting a value on `IMessageContext` in one handler and expecting to read it in an unrelated dispatch:

```csharp
// In Handler A:
context.SetItem("TenantId", "acme");

// In a separate dispatch -- this is a NEW context, "TenantId" is NOT set
await dispatcher.DispatchAsync(new OtherAction(), ct);
```

**Correct approach:** Dispatch related messages on `context.CreateChildContext()` (it copies correlation, tenant and identity from the parent), or pass data through the message itself.

### A nested dispatch is a child only when you pass the child context

A handler receives its message context as a parameter. To dispatch a follow-up message as a child, pass `context.CreateChildContext()` (namespace `Excalibur.Dispatch.Features`):

```csharp
// The child carries the parent's CorrelationId, TenantId and UserId,
// and its CausationId is the parent's MessageId.
await _dispatcher.DispatchAsync(new NotifyCustomerAction(orderId), context.CreateChildContext(), ct);
```

**The mistake:** calling `DispatchAsync(message, ct)` inside a handler and expecting a child. On a default host that call starts a new root: no correlation, causation, tenant or user is carried over, and nothing reports it at run time. It is a child only when the host called `services.AddMessageContextAccessor()`. Analyzer [DISP009](../diagnostics/DISP009.md) reports the call when it is written inside `HandleAsync`; it does not see a call made by a service the handler calls, so pass the context down to such a service.

Do not pass `context` itself: `DispatchAsync(message, context, ct)` dispatches **on** that context, which is still carrying the message being handled.

## Recommended Reading Order

1. **[Actions and Handlers](actions-and-handlers.md)** -- Start here. Learn how messages flow and how handlers process them.
2. **[Results and Errors](results-and-errors.md)** -- How to handle success and failure without exceptions.
3. **[Message Context](message-context.md)** -- Passing metadata (correlation, tenant, user) through the pipeline.
4. **[Dependency Injection](dependency-injection.md)** -- Registration patterns and service lifetimes.
5. **[Configuration](configuration.md)** -- Builder API, options, and environment-specific settings.

## What's Next

Once you understand these core concepts, move on to building with Dispatch:

- [Handlers](../handlers.md) - Deep dive into action and event handler patterns
- [Pipeline](../pipeline/index.md) - Add middleware behaviors to your message processing
- [Transports](../transports/index.md) - Configure message transports for production

## See Also

- [Getting Started](../getting-started/index.md) - Quick start tutorial
- [Configuration](../configuration/index.md) - Detailed configuration reference
- [Middleware](../middleware/index.md) - Cross-cutting concerns and pipeline behaviors
