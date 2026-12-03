---
sidebar_position: 9
title: Dispatcher Returns ValueTask
description: IDispatcher.DispatchAsync returns ValueTask, and a typed dispatch returns the MessageResult<T> value type. What stops compiling and the mechanical change that fixes it.
---

# The dispatcher returns `ValueTask` and `MessageResult<T>`

**What changed.** The two `IDispatcher` methods and every convenience overload built on them return a
`ValueTask`, and a typed dispatch returns the `readonly struct MessageResult<T>` instead of the
`IMessageResult<T>` interface:

| call | before | now |
|---|---|---|
| `DispatchAsync<TMessage>(message, context, ct)` | `Task<IMessageResult>` | `ValueTask<IMessageResult>` |
| `DispatchAsync<TMessage, TResponse>(message, context, ct)` | `Task<IMessageResult<TResponse>>` | `ValueTask<MessageResult<TResponse>>` |
| `DispatchAsync(message, ct)` and the other `DispatcherContextExtensions` overloads | `Task<...>` | `ValueTask<...>`, as above |
| `ControllerBase.DispatchMessageAsync` / `DispatchEventAsync` (ASP.NET Core) | `Task<...>` | `ValueTask<...>`, as above |
| source-generated `DispatchAsync` overloads for your actions | `Task<IMessageResult<T>>` | `ValueTask<MessageResult<T>>` |

**Why.** A typed query whose handler completes synchronously used to allocate the response box, a result
object and the `Task` wrapping it, on every dispatch. `MessageResult<T>` carries the response typed and
inline, so that dispatch allocates no result object and does not box a value-type response. Failure,
cache and validation details travel on an optional `IMessageResult<T>` inside the struct, which is `null`
on the success path. The dispatcher contract is the one every caller writes against, so it changes before
the API freezes at the release candidate.

`MessageResult<T>` implements `IMessageResult<T>`, so code that reads `Succeeded`, `ReturnValue`,
`ErrorMessage`, `ProblemDetails` or `Disposition` is unchanged, and the `Map`, `Bind`, `Match`, `Tap` and
`GetValueOrThrow` extensions accept it. Converting it to the interface boxes it.

## What stops compiling, and the fix

| code | fix |
|---|---|
| `var result = await dispatcher.DispatchAsync(...);` | nothing; compiles unchanged |
| `Task<IMessageResult> t = dispatcher.DispatchAsync(...);` or `Task.WhenAll(...)` over dispatches | call `.AsTask()` on each dispatch: a `ValueTask` may be awaited only once, which `CA2012` enforces |
| `Should.ThrowAsync(() => dispatcher.DispatchAsync(...))` and other `Func<Task>` callers | `() => dispatcher.DispatchAsync(...).AsTask()` |
| a class implementing `IDispatcher` | change both return types; return `new ValueTask<IMessageResult>(result)` and `new ValueTask<MessageResult<T>>(new MessageResult<T>(result))`, or `async ValueTask<...>` |
| a fake `IDispatcher`: `.Returns(Task.FromResult(result))` | `.Returns(new ValueTask<IMessageResult>(result))`, or for a typed call `.Returns(new ValueTask<MessageResult<T>>(new MessageResult<T>(result)))` |
| `result.ShouldNotBeNull()` on a typed result | delete it: a value type is never null; assert `Succeeded` |
| `result.ShouldBeSameAs(expected)` on a typed result | `result.ShouldBe(new MessageResult<T>(expected))`: the struct equals another that carries the same details object and value |

`new MessageResult<T>(value)` is a successful, handled result. `new MessageResult<T>(result)` carries any
`IMessageResult<T>` (a failure, a cached result, one with validation details). `default(MessageResult<T>)`
is a failed result with no error message.

## `IMessageContext.Result` is removed

The context no longer carries the handler's response. The response travels only on the result: a dispatch
returns it, and middleware reads it from the result its next delegate returns, the shape ASP.NET Core
middleware and endpoint filters use. A typed dispatch and an untyped one report it the same way whether or not
the dispatch ran through middleware.

| code | fix |
|---|---|
| `var value = context.Result;` after `await dispatcher.DispatchAsync(action, context, ct)` | `var result = await dispatcher.DispatchAsync(action, context, ct); var value = result.UntypedReturnValue;`, or dispatch typed and read `ReturnValue` |
| middleware reading `context.Result` after `await nextDelegate(...)` | `var result = await nextDelegate(message, context, ct);` then `result.UntypedReturnValue`, or `result is IMessageResult<T> typed ? typed.ReturnValue : default` |
| middleware setting `context.Result = value` to replace the response | return a result that carries it, for example `MessageResult.Success<T>(value)` |
| a class implementing `IMessageContext` | delete its `Result` property |
| a class implementing `IMessageBus` | each `PublishAsync` returns `ValueTask<IMessageResult>`: return `MessageResult.Success()` once the transport has accepted the message, or a failed result, which becomes the dispatch result |
| a custom `IMessageBus` that handed a reply back by setting `context.Result` | return it: `MessageResult.Success(reply)` from `PublishAsync(IDispatchAction, ...)`; the dispatch result carries it |
| code awaiting `bus.PublishAsync(...)` | compiles unchanged; a `Task` variable, `Task.WhenAll` or `Func<Task>` caller needs `.AsTask()`, and a failed result is now returned instead of thrown by a bus that chooses to |
| `Result = ...` in a `MessageEnvelope` or `MessageContext` object initializer | delete the line |
| a middleware serving a cached response without calling the handler, by setting `context.Items["Dispatch:Result"]` and `context.Items["Dispatch:CacheHit"] = true` and calling on | call `context.SetCacheHit(response)` (namespace `Excalibur.Dispatch.Features`) and call on, or return the cached result without calling on. The two string items are ordinary items now and stage nothing; `context.TryGetCacheHit(out var response)` reads a staged hit |

See also [handlers return `ValueTask`](handlers-return-valuetask.md), the companion change to the handler
contracts.
