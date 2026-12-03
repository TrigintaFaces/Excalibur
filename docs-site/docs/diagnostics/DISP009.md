---
title: DISP009 — A dispatch inside a handler should go through the handler's context
description: A handler dispatches a follow-up message without passing a context, so on a default host the follow-up starts a new root and loses its parent's correlation, causation, tenant and user.
---

# DISP009: A Dispatch Inside A Handler Should Go Through The Handler's Context

| Property | Value |
|----------|-------|
| **Diagnostic ID** | DISP009 |
| **Title** | A dispatch inside a handler should go through the handler's context |
| **Category** | Excalibur.Dispatch.Messaging.Handlers |
| **Severity** | Warning |
| **Enabled by default** | Yes |
| **Code fix** | Yes — "Dispatch as a child of the message being handled" |

## Cause

A `DispatchAsync` call that names no context — `DispatchAsync(message, cancellationToken)` in any of its
forms — is written inside a method named `HandleAsync` that has an `IMessageContext` parameter.

A handler receives the context of the message it is handling as a parameter. A follow-up message
dispatched without a context is linked to that message only on a host that registered the ambient context
accessor with `services.AddMessageContextAccessor()`. On any other host it starts a new root: it carries
none of the parent's correlation, causation, tenant or user. Nothing reports that at run time — the
follow-up is a well-formed message with the wrong identity.

The message reads:

> This dispatch names no context, so the message starts a new root unless the host registered the message
> context accessor. Pass 'context.CreateChildContext()' to make it a child of the message being handled.

The name in the message is the name of your handler's context parameter.

## Examples

### Non-compliant

```csharp
public sealed class PlaceOrderHandler(IDispatcher dispatcher) : IActionHandler<PlaceOrder>
{
    public async ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        // Warning DISP009: on a default host ReserveStock starts a new root.
        await dispatcher.DispatchAsync(new ReserveStock(action.Sku), cancellationToken);
    }
}
```

### Compliant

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

## How to Fix

Pass `context.CreateChildContext()` before the cancellation token. The code fix does this, using the name
of the handler's own context parameter, and adds `using Excalibur.Dispatch.Features;` when the file does
not already import it. It can be applied to a document, project or solution at once.

Do not pass `context` itself. `DispatchAsync(message, context, cancellationToken)` dispatches **on** the
context it is given, and the handler's context is still carrying the message being handled.

## What this diagnostic does not cover

- The check is lexical. It reports every context-free dispatch written inside the handler method,
  including one inside a lambda or a local function. It does not see a call made by a method the handler
  calls. A service beneath a handler that dispatches without a context starts a new root on a default
  host, and nothing reports it; pass the context down to that service.
- It applies to any method named `HandleAsync` with an `IMessageContext` parameter, which includes
  `IDispatchBehavior<TMessage, TResponse>.HandleAsync`.
- A context-free dispatch outside a handler, such as from a controller or a background service, is not
  reported. Starting a root is what that call is for.

## When to Suppress

Suppress when the follow-up is meant to be a new root with no link to the message being handled, or in an
application that calls `services.AddMessageContextAccessor()` and relies on the ambient context to link
nested dispatches. The explicit form works on both kinds of host.

## See Also

- [Handlers: how `DispatchAsync` behaves by context](../handlers.md#how-dispatchasync-behaves-by-context)
- [Message Context](../core-concepts/message-context.md)
