---
sidebar_position: 8
title: Handlers Return ValueTask
description: IActionHandler and IEventHandler now return ValueTask, and a typed handler its generic form. What stops compiling and the mechanical change that fixes it.
---

# Handlers return `ValueTask`

**What changed.** `HandleAsync` on the three handler contracts returns `ValueTask` instead of `Task`:

| contract | before | now |
|---|---|---|
| `IActionHandler<TAction>` | `Task HandleAsync(TAction, CancellationToken)` | `ValueTask HandleAsync(TAction, IMessageContext, CancellationToken)` |
| `IActionHandler<TAction, TResult>` | `Task<TResult> HandleAsync(TAction, CancellationToken)` | `ValueTask<TResult> HandleAsync(TAction, IMessageContext, CancellationToken)` |
| `IEventHandler<TEvent>` | `Task HandleAsync(TEvent, CancellationToken)` | `ValueTask HandleAsync(TEvent, IMessageContext, CancellationToken)` |

**The parameter list changed in the same release.** Every dispatch handler also gains an
`IMessageContext context` parameter immediately before the cancellation token, so the return type is
only half of what a handler must change. The parameter is covered in
[what changes between versions](version-upgrades.md#pending-changes-after-alpha21); this page
covers the return type. The `now` column above is the full signature, both changes applied.

**Why.** A handler that completes synchronously, which most query handlers do, used to allocate a
`Task<TResult>` on every dispatch. A `ValueTask<TResult>` carries the result inline and allocates
nothing. The handler contract is the one every consumer writes against, so it changes before the API
freezes at the release candidate. `IDocumentHandler<TDocument>` still returns `Task` -- but it takes
the new context parameter like every other handler. The dispatcher's
own `DispatchAsync` changed separately: see [the dispatcher returns `ValueTask`](dispatcher-returns-valuetask.md).

## What stops compiling

Every handler class reports `CS0738` (or `CS9334` for an explicit interface implementation) naming the
`ValueTask` return type it must have. Nothing compiles and behaves differently: the break is at build time.

## The fix

Change the return type. An `async` method needs nothing else:

```csharp
// before
public async Task<Order> HandleAsync(GetOrder action, CancellationToken cancellationToken)
// after
public async ValueTask<Order> HandleAsync(GetOrder action, IMessageContext context, CancellationToken cancellationToken)
```

A method that returns without `await` swaps the `Task` helpers for their `ValueTask` equivalents:

| before | after |
|---|---|
| `return Task.CompletedTask;` | `return ValueTask.CompletedTask;` |
| `return Task.FromResult(value);` | `return ValueTask.FromResult(value);` |
| `return SomeTaskReturningCall();` | `return new ValueTask(SomeTaskReturningCall());` |

Code that calls a handler directly and awaits it once compiles unchanged. Code that stores the result,
passes it to `Task.WhenAll`, or awaits it twice calls `.AsTask()` first: a `ValueTask` may be awaited only
once, which analyzer `CA2012` enforces.

A hand-written `HandlerInvokerRegistry.RegisterInvoker` lambda over one of these handlers now binds to the
`ValueTask` overload without change; the `Task` overloads remain for `IDocumentHandler<TDocument>`.
