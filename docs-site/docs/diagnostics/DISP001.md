---
description: Why the source generator cannot register an open generic handler class, and what to register instead.
title: DISP001 — Handler may not be discoverable
---

# DISP001: Handler Not Discoverable

| Property | Value |
|----------|-------|
| **Diagnostic ID** | DISP001 |
| **Title** | Handler may not be discoverable |
| **Category** | Excalibur.Dispatch.Handlers |
| **Severity** | Warning |
| **Enabled by default** | Yes |

## Cause

An open generic class implements a handler interface (`IActionHandler<T>`, `IActionHandler<T, TResult>`,
`IEventHandler<T>`, `IDocumentHandler<T>`, or one of the streaming and progress handler interfaces).

The source generator registers every closed handler class it finds, with or without `[AutoRegister]`.
It cannot register an open generic one, because the generated registration names the class in a
`typeof(...)` and needs its type arguments. `AddDiscoveredHandlers()` therefore does not register it, and a
message it was meant to handle has no handler.

## Example

```csharp
using Excalibur.Dispatch;

public sealed record CreateOrder(string OrderId) : IDispatchAction;

// Warning DISP001: Handler 'AuditingHandler' implements IActionHandler<CreateOrder>
// but may not be discovered by source generators
public sealed class AuditingHandler<TAudit> : IActionHandler<CreateOrder>
{
    public ValueTask HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
```

## How to Fix

Declare a closed handler class, which the generator registers:

```csharp
public sealed class CreateOrderHandler : IActionHandler<CreateOrder>
{
    public ValueTask HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
```

Or register a closed construction yourself:

```csharp
services.AddTransient<IActionHandler<CreateOrder>, AuditingHandler<DefaultAudit>>();
```

## When to Suppress

Suppress it only when you register every closed construction of the class yourself.

## See Also

- [Source Generators Getting Started](../source-generators/getting-started.md)
