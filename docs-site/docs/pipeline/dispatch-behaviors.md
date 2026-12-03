---
sidebar_position: 3
title: Dispatch Behaviors
description: Wrap the handler call for one action type with the typed message and response in hand, composed once per container.
---

# Dispatch behaviors

A dispatch behavior wraps the handler call for **one action type**. Unlike middleware, which sees every
message as an `IDispatchMessage` and every result as an `IMessageResult`, a behavior receives the typed
action and returns the typed response.

```csharp
public sealed class AuditCreateOrder(IAuditLog audit) : IDispatchBehavior<CreateOrder, Guid>
{
    public async ValueTask<Guid> HandleAsync(
        CreateOrder message,
        IMessageContext context,
        DispatchActionDelegate<CreateOrder, Guid> next,
        CancellationToken cancellationToken)
    {
        var orderId = await next(message, context, cancellationToken).ConfigureAwait(false);
        audit.Record(context.CorrelationId, orderId);
        return orderId;
    }
}

services.AddDispatch();
services.AddActionHandler<CreateOrder, Guid, CreateOrderHandler>();
services.AddDispatchBehavior<CreateOrder, Guid, AuditCreateOrder>();
```

## How behaviors run

- **Per action type, closed.** A behavior is registered for exactly one action type and response type.
  There is no open-generic behavior: nothing is resolved by reflection at dispatch time, so behaviors work
  under trimming and Native AOT.
- **Composed once.** The behaviors for an action are composed into that action's handler slot the first
  time the container dispatches, in registration order: the first registered is the outermost. A dispatch
  through a behavior that allocates nothing allocates nothing for the chain.
- **Singletons.** A behavior is resolved once per container and reused for every dispatch, so it must be
  safe to call concurrently. Resolve per-dispatch services from `context.RequestServices`.
- **Inside the middleware pipeline.** Behaviors wrap the handler call itself, on every path that runs the
  action's handler: a typed or untyped dispatch, with or without middleware.
- **Free when unused.** An action with no behavior runs exactly as it did before; a container with no
  behavior at all pays nothing for the feature.
- **Refused when unreachable.** A behavior for an action that has no registered handler, or whose handler
  has no typed invoker (under Native AOT, a handler the source generator did not discover), makes the first
  dispatch throw `InvalidOperationException` naming the action, rather than being skipped.

Registering the same behavior for the same action twice has no effect. A behavior can short-circuit by not
calling `next`.

## Behaviors or middleware?

Use **middleware** for a concern that applies to many message types (logging, authorization, retries,
tracing). Use a **behavior** for a concern about one action where the typed message or response matters,
the shape MediatR's `IPipelineBehavior<TRequest, TResponse>` is used for.
