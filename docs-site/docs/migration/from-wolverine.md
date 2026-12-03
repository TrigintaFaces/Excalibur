---
sidebar_position: 4
title: Migrate from Wolverine
description: Move a Wolverine codebase to Excalibur.Dispatch - handler conventions to interfaces, IMessageBus to IDispatcher, cascading messages, middleware, the outbox, and Native AOT.
---

# Migrating from Wolverine

This guide maps the Wolverine concepts you use most to their Excalibur.Dispatch equivalents. It covers
in-process handling, request/response, events, cascading messages, middleware, the outbox and Native AOT.
For sagas and transports it links to the Dispatch pages instead of mapping them line by line.

The Wolverine snippets follow the Wolverine documentation at [wolverinefx.net](https://wolverinefx.net/guide/handlers/).

## Before You Start

- **.NET 10.0**
- An existing application using Wolverine
- Familiarity with [getting started](../getting-started/index.md)

## The main difference: interfaces instead of conventions

Wolverine finds handlers by convention: a class whose name ends in `Handler` or `Consumer`, with a method
named `Handle`, `HandleAsync`, `Consume` or `ConsumeAsync`, and extra parameters injected into the method.
Unless you pre-generate it, Wolverine compiles the adapter code with Roslyn at runtime.

Dispatch finds handlers by **interface**. A handler implements `IActionHandler<T>`,
`IActionHandler<T, TResult>` or `IEventHandler<T>` and takes its dependencies through the constructor. The
`Excalibur.Dispatch` package's source generator emits `AddDiscoveredHandlers()`, which registers every
handler in your project by name at compile time. Dispatch does no runtime code generation, and you have no
extra build step to run.

| Wolverine | Excalibur.Dispatch |
|-----------|--------------------|
| `Handle(Message)` method found by naming convention | `IActionHandler<TAction>` / `IEventHandler<TEvent>` |
| Handler returning a value to `InvokeAsync<T>` | `IActionHandler<TAction, TResult>`, where `TAction : IDispatchAction<TResult>` |
| Method injection of extra parameters | Constructor injection |
| `IMessageBus.InvokeAsync(...)` | `IDispatcher.DispatchAsync(...)` |
| `IMessageBus.InvokeAsync<T>(...)` | `IDispatcher.DispatchAsync(...)` returning `IMessageResult<T>` |
| `IMessageBus.PublishAsync(...)` | `IDispatcher.DispatchAsync(...)` of an `IDispatchEvent` |
| Cascading messages returned from a handler | A handler result implementing `ICascade`, staged to the outbox |
| `opts.Policies.AddMiddleware<T>()` | `dispatch.UseMiddleware<T>()` with an `IDispatchMiddleware` |
| `AutoApplyTransactions()` + durable outbox | `dispatch.UseOutbox()` + an outbox store |
| `Saga` base class | [Sagas](../sagas/index.md) |
| `dotnet run -- codegen write` + `TypeLoadMode.Static` for Native AOT | No extra step: the generator runs in the normal build |

## Messages

Wolverine messages are plain classes or records. Dispatch messages are records too. Each one implements an
interface that says what kind of message it is:

```csharp
using Excalibur.Dispatch;

// A command with no result.
public sealed record DebitAccount(int AccountId, decimal Amount) : IDispatchAction;

// A request with a result.
public sealed record GetAccountStatus(int AccountId) : IDispatchAction<AccountStatus>;

public sealed record AccountStatus(int AccountId, decimal Balance);

// An event: any number of handlers may react to it.
public sealed record AccountDebited(int AccountId, decimal Amount) : IDispatchEvent;
```

## Handlers

**Wolverine:**

```csharp
public static class DebitAccountHandler
{
    public static Task Handle(DebitAccount command, IAccountRepository accounts)
        => accounts.DebitAsync(command.AccountId, command.Amount);
}
```

**Dispatch:**

```csharp
using Excalibur.Dispatch;

public sealed class DebitAccountHandler(IAccountRepository accounts) : IActionHandler<DebitAccount>
{
    public ValueTask HandleAsync(DebitAccount action, IMessageContext context, CancellationToken cancellationToken)
        => accounts.DebitAsync(action.AccountId, action.Amount, cancellationToken);
}

public sealed class GetAccountStatusHandler(IAccountRepository accounts)
    : IActionHandler<GetAccountStatus, AccountStatus>
{
    public ValueTask<AccountStatus> HandleAsync(GetAccountStatus action, IMessageContext context, CancellationToken cancellationToken)
        => accounts.GetStatusAsync(action.AccountId, cancellationToken);
}

public sealed class AccountDebitedHandler : IEventHandler<AccountDebited>
{
    public ValueTask HandleAsync(AccountDebited eventMessage, IMessageContext context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Account {eventMessage.AccountId} debited {eventMessage.Amount}.");
        return ValueTask.CompletedTask;
    }
}
```

`IAccountRepository` stands for your own service. In Wolverine you inject the `CancellationToken` as a
parameter. In Dispatch it is always the second argument of `HandleAsync`.

## Registration

**Wolverine:**

```csharp
builder.Host.UseWolverine(opts =>
{
    // handlers are discovered by convention
});
```

**Dispatch:**

```csharp
builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

`AddDiscoveredHandlers()` is generated into your project, so it exists only once the project contains at
least one handler. Registering handlers by name keeps the application trimmable and compatible with
Native AOT. `AddHandlersFromAssembly(...)` also exists, but it scans with reflection, and the shipped
analyzer warns about it in a project that publishes with Native AOT.

## Sending messages

**Wolverine:**

```csharp
await bus.InvokeAsync(new DebitAccount(1111, 100));
var status = await bus.InvokeAsync<AccountStatus>(new GetAccountStatus(1111));
await bus.PublishAsync(new AccountDebited(1111, 100));
```

**Dispatch:**

```csharp
using Excalibur.Dispatch;

var debit = await dispatcher.DispatchAsync(new DebitAccount(1111, 100), cancellationToken);

var status = await dispatcher.DispatchAsync(new GetAccountStatus(1111), cancellationToken);
if (status.Succeeded)
{
    Console.WriteLine(status.ReturnValue?.Balance);
}

await dispatcher.DispatchAsync(new AccountDebited(1111, 100), cancellationToken);
```

Two behaviours differ from Wolverine. Check your code for both:

- **The result carries the outcome.** `DispatchAsync` returns an `IMessageResult` with `Succeeded`,
  `ErrorMessage` and `ProblemDetails`. Wherever your Wolverine code caught an exception from `InvokeAsync`,
  read the result instead.
- **There is one verb.** In Wolverine, `SendAsync` throws when no subscriber exists and `PublishAsync`
  does not. In Dispatch, the message type decides: an action has exactly one handler, and an event has any
  number.

## Cascading messages

Wolverine publishes whatever a handler returns. Dispatch cascades only when the handler's result
implements `ICascade`. It stages the follow-up messages to the outbox, so the pipeline needs the outbox
step:

```csharp
using Excalibur.Dispatch;

public sealed record AccountDebitResult(IReadOnlyList<IDispatchMessage> Messages) : ICascade;

public sealed record DebitAndNotify(int AccountId, decimal Amount) : IDispatchAction<AccountDebitResult>;

public sealed class DebitAndNotifyHandler(IAccountRepository accounts)
    : IActionHandler<DebitAndNotify, AccountDebitResult>
{
    public async ValueTask<AccountDebitResult> HandleAsync(DebitAndNotify action, IMessageContext context, CancellationToken cancellationToken)
    {
        await accounts.DebitAsync(action.AccountId, action.Amount, cancellationToken);
        return new AccountDebitResult([new AccountDebited(action.AccountId, action.Amount)]);
    }
}
```

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.UseOutbox(); // outbox staging and the cascade step
});
```

`UseOutbox()` requires an outbox store. If none is registered, the host refuses to start and names the
missing registration. A handler can also stage follow-up messages explicitly with `IOutboxWriter.WriteAsync`
(namespace `Excalibur.Dispatch.Outbox`). See [Outbox](../patterns/outbox.md) for registering the store and
for the consistency each option gives. See
[aggregate handlers](../event-sourcing/aggregate-handlers.md#cascading-follow-up-messages) for how to tell
whether cascading is live.

## Middleware

Wolverine middleware is a class with `Before`, `After` and `Finally` methods that Wolverine weaves into
generated code. Dispatch middleware implements one method and calls the next step itself:

```csharp
using System.Diagnostics;

using Excalibur.Dispatch;

public sealed class StopwatchMiddleware : IDispatchMiddleware
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Logging;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await nextDelegate(message, context, cancellationToken);
        }
        finally
        {
            Console.WriteLine($"{message.GetType().Name}: {Stopwatch.GetElapsedTime(started)}");
        }
    }
}
```

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.UseMiddleware<StopwatchMiddleware>();
});
```

`Stage` sets the order of the middleware, whatever order you register it in. Wolverine filters middleware by
message type. In Dispatch, a middleware narrows itself by implementing `ApplicableMessageKinds`, a
`[Flags]` `MessageKinds` value (`Action`, `Event`, `Document`) that defaults to `All`. See [built-in middleware](../middleware/built-in.md) for the middleware the framework
ships.

## Native AOT

Wolverine's AOT path pre-generates handler code with `dotnet run -- codegen write`, then sets
`opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static`. Its [AOT guide](https://wolverinefx.net/guide/aot)
says that work is in progress. The Dispatch source generator runs during the normal build, so you only
register handlers with `AddDiscoveredHandlers()`, give Dispatch a source-generated `JsonSerializerContext`
for your events, and set `PublishAot`:

```csharp
using System.Text.Json.Serialization;

using Excalibur.Dispatch;

builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
builder.Services.AddAotEventSerializer(AppJsonContext.Default);

[JsonSerializable(typeof(AccountDebited))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
```

For the full checklist, see [Native AOT](../advanced/native-aot.md). For a complete application, see the
`samples/10-aot/HelloAot` sample.

## A staged migration

1. Add `Excalibur.Dispatch` next to Wolverine and call `AddDispatch(dispatch => dispatch.AddDiscoveredHandlers())`.
2. Move one message family at a time. Mark the message with `IDispatchAction`, `IDispatchAction<T>` or
   `IDispatchEvent`, implement the handler interface, and switch the call sites from `IMessageBus` to
   `IDispatcher`.
3. Replace each returned cascade with an `ICascade` result. Before the first one ships, add `UseOutbox()`
   and an outbox store.
4. Port middleware to `IDispatchMiddleware`.
5. Move transports and sagas last. See [Choosing a transport](../transports/choosing-a-transport.md) and
   [Sagas](../sagas/index.md).
6. Remove Wolverine once no handler or call site uses it.
