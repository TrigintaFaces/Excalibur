---
sidebar_position: 4.5
title: Migrate from Brighter
description: Move a Paramore Brighter codebase to Excalibur.Dispatch - commands and events, RequestHandlerAsync to handler interfaces, the command processor to IDispatcher, handler attributes to middleware, and the outbox.
---

# Migrating from Brighter

This guide maps the Paramore Brighter concepts you use most to their Excalibur.Dispatch equivalents. It
covers commands, events, handlers, the command processor, the handler pipeline and the outbox. For
transports it links to the Dispatch pages instead of mapping them line by line.

The Brighter snippets follow the tutorials in the
[Brighter documentation](https://brightercommand.gitbook.io/paramore-brighter-documentation).

## Before You Start

- **.NET 10.0**
- An existing application using Brighter
- Familiarity with [getting started](../getting-started/index.md)

## Concept map

| Brighter | Excalibur.Dispatch |
|----------|--------------------|
| `Command` base class, `Id.Random()` | A record implementing `IDispatchAction` |
| `Event` base class | A record implementing `IDispatchEvent` |
| A query handled through Darker | A record implementing `IDispatchAction<TResult>` |
| `RequestHandlerAsync<T>` overriding `HandleAsync` | `IActionHandler<T>` / `IEventHandler<T>` |
| `return await base.HandleAsync(...)` to continue the pipeline | Nothing: the handler is the end of the pipeline |
| `IAmACommandProcessor.SendAsync` | `IDispatcher.DispatchAsync` of an action |
| `Publish` to every handler of an event | `IDispatcher.DispatchAsync` of an event |
| `Post` / `DepositPostAsync` + `ClearOutboxAsync` | `IOutboxWriter.WriteAsync`, or an `ICascade` result, with `UseOutbox()` |
| Handler attributes such as `[RequestLogging(...)]` | `IDispatchMiddleware` registered with `UseMiddleware<T>()` |
| `AddBrighter().AutoFromAssemblies()` | `AddDispatch(dispatch => dispatch.AddDiscoveredHandlers())` |

## Messages

**Brighter:**

```csharp
public sealed class GreetingCommand(string name) : Command(Id.Random())
{
    public string Name { get; } = name;
}

public class GreetingEvent : Event
{
    public GreetingEvent(string greeting) : base(Id.Random())
    {
        Greeting = greeting;
    }

    public string Greeting { get; }
}
```

**Dispatch:**

```csharp
using Excalibur.Dispatch;

public sealed record GreetingCommand(string Name) : IDispatchAction;

public sealed record GreetingEvent(string Greeting) : IDispatchEvent;
```

A Dispatch message does not carry its own id. The framework assigns the message id and the correlation id
on the `IMessageContext` that travels with it.

## Handlers

**Brighter:**

```csharp
public class GreetingCommandHandlerAsync : RequestHandlerAsync<GreetingCommand>
{
    public override async Task<GreetingCommand> HandleAsync(
        GreetingCommand command, CancellationToken cancellationToken = default)
    {
        Console.WriteLine($"Hello {command.Name}");
        return await base.HandleAsync(command, cancellationToken);
    }
}
```

**Dispatch:**

```csharp
using Excalibur.Dispatch;

public sealed class GreetingCommandHandler : IActionHandler<GreetingCommand>
{
    public ValueTask HandleAsync(GreetingCommand action, IMessageContext context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Hello {action.Name}");
        return ValueTask.CompletedTask;
    }
}

public sealed class GreetingEventHandler : IEventHandler<GreetingEvent>
{
    public ValueTask HandleAsync(GreetingEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
    {
        Console.WriteLine(eventMessage.Greeting);
        return ValueTask.CompletedTask;
    }
}
```

A Brighter handler is a link in a chain and passes the request on with `base.HandleAsync`. A Dispatch
handler is the last step of the pipeline and returns nothing to pass on. Behaviour that ran in the chain
before or after the handler moves to middleware (see [The handler pipeline](#the-handler-pipeline)).

Where Brighter uses Darker for queries, Dispatch uses an action with a result:

```csharp
using Excalibur.Dispatch;

public sealed record GetGreeting(string Name) : IDispatchAction<string>;

public sealed class GetGreetingHandler : IActionHandler<GetGreeting, string>
{
    public ValueTask<string> HandleAsync(GetGreeting action, IMessageContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult($"Hello {action.Name}");
}
```

## Registration

**Brighter:**

```csharp
builder.Services.AddBrighter().AutoFromAssemblies();
```

**Dispatch:**

```csharp
builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

`AutoFromAssemblies()` scans assemblies at startup. `AddDiscoveredHandlers()` is emitted by the
`Excalibur.Dispatch` source generator into your project and registers every handler by name at compile
time, so the application stays trimmable and compatible with Native AOT. It exists only once the project
contains at least one handler.

## Sending messages

**Brighter:**

```csharp
await commandProcessor.SendAsync(new GreetingCommand("Ada"));
```

**Dispatch:**

```csharp
using Excalibur.Dispatch;

var sent = await dispatcher.DispatchAsync(new GreetingCommand("Ada"), cancellationToken);

var greeting = await dispatcher.DispatchAsync(new GetGreeting("Ada"), cancellationToken);
if (greeting.Succeeded)
{
    Console.WriteLine(greeting.ReturnValue);
}

await dispatcher.DispatchAsync(new GreetingEvent("Hello, everyone"), cancellationToken);
```

Brighter has separate verbs for one handler (`Send`) and every handler (`Publish`). Dispatch has one verb,
and the message type decides: an action has exactly one handler, and an event has any number.
`DispatchAsync` returns an `IMessageResult` with `Succeeded`, `ErrorMessage` and `ProblemDetails`, so read
the result where your Brighter code caught an exception.

## The handler pipeline

Brighter adds steps around a handler with attributes such as
`[RequestLogging(step: 1, timing: HandlerTiming.Before)]`. In Dispatch, each step is a middleware class,
registered once for the whole pipeline instead of on each handler:

```csharp
using Excalibur.Dispatch;

public sealed class RequestLoggingMiddleware : IDispatchMiddleware
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Logging;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"Handling {message.GetType().Name}");
        return await nextDelegate(message, context, cancellationToken);
    }
}
```

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.UseMiddleware<RequestLoggingMiddleware>();
});
```

`Stage` sets the order, which replaces Brighter's `step` number. A middleware can limit itself to actions,
events or documents by implementing `ApplicableMessageKinds`. See
[built-in middleware](../middleware/built-in.md) for the middleware the framework ships.

## The outbox

Brighter's `DepositPostAsync` stores a message in the outbox on the caller's transaction, and
`ClearOutboxAsync` sends it. In Dispatch, a handler stages outbound messages with
`IOutboxWriter.WriteAsync` (namespace `Excalibur.Dispatch.Outbox`) or returns a result implementing
`ICascade`. The outbox step stages them after the handler completes, and the outbox processor delivers
them:

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.UseOutbox(); // outbox staging and the cascade step
});
```

`UseOutbox()` requires an outbox store. If none is registered, the host refuses to start and names the
missing registration. A write through `IOutboxWriter` does not enlist in a transaction you open yourself.
See [Outbox](../patterns/outbox.md) for registering the store, and for the consistency each option gives,
before you rely on it in place of `DepositPostAsync`.

## A staged migration

1. Add `Excalibur.Dispatch` next to Brighter and call `AddDispatch(dispatch => dispatch.AddDiscoveredHandlers())`.
2. Move one message family at a time. Turn the `Command` or `Event` class into a record implementing
   `IDispatchAction` or `IDispatchEvent`, implement the handler interface, and switch the call sites from
   `IAmACommandProcessor` to `IDispatcher`.
3. Replace handler attributes with middleware.
4. Replace `DepositPostAsync` with `IOutboxWriter` or an `ICascade` result, and add `UseOutbox()` with an
   outbox store.
5. Move transports last. See [Choosing a transport](../transports/choosing-a-transport.md).
6. Remove Brighter once no handler or call site uses it.
