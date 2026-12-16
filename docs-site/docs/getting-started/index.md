---
sidebar_position: 2
title: Getting Started
description: Install Excalibur.Dispatch and create your first message handler in 5 minutes
---

# Getting Started with Excalibur

This guide gets you up and running with Excalibur.Dispatch in under 5 minutes. By the end, you'll have a working message handler processing commands through the messaging pipeline.

## Before You Start

- **.NET 10.0**
- An IDE (Visual Studio, VS Code, or Rider)
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```

## Step 1: Define an Action

Actions are messages that trigger handlers. They can be commands (no return value) or queries (with return value).

```csharp
using Excalibur.Dispatch;

// Action without return value
public record CreateOrderAction(string CustomerId, List<string> Items) : IDispatchAction;

// Action with return value
public record GetOrderAction(Guid OrderId) : IDispatchAction<Order>;
```

## Step 2: Create a Handler

Handlers process actions. Use `IActionHandler<TAction>` for commands or `IActionHandler<TAction, TResult>` for queries.

```csharp
using Excalibur.Dispatch;

// Handler for action without return value
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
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
            Items = action.Items
        };

        await _repository.SaveAsync(order, cancellationToken);
    }
}

// Handler for action with return value
public sealed class GetOrderHandler : IActionHandler<GetOrderAction, Order>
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

## Step 3: Register Services

Configure Excalibur.Dispatch in your `Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Register Dispatch — auto-discovers handlers from the entry assembly
builder.Services.AddDispatch();

// Register your dependencies
builder.Services.AddScoped<IOrderRepository, OrderRepository>();

var app = builder.Build();
```

:::note A missing handler throws, it is not a failed result
Dispatching an action with no registered handler is a configuration fault, not a request outcome, so it
throws a `HandlerNotRegisteredException` naming the action's full type name and both ways to register it —
the same way `IServiceProvider.GetRequiredService` behaves for an unregistered service. It never arrives
as a failed `IMessageResult`, so branching on `Succeeded` cannot mistake your missing registration for a
bad request from your caller. Let it reach your error handler: unhandled, it surfaces as a 500 in
development with the fix in the message.

It derives from `InvalidOperationException`, so an existing `catch` for that still catches it. It also
passes through `UseRetry()`, `UseExceptionMapping()` and `UseCircuitBreaker()` untouched, so adding
resilience to your pipeline does not turn the fault back into a failed result.

A failed `IMessageResult` therefore always means your handler ran and reported a failure.
:::

:::note Where handlers are discovered
`AddDispatch()` discovers handlers from your **entry assembly** — the project that contains `Program.cs`.
If you keep handlers in a separate class library, name it explicitly:
`builder.Services.AddDispatch(typeof(CreateOrderHandler).Assembly);`
:::

## Step 4: Dispatch Messages

Inject `IDispatcher` and send messages. No explicit context is needed — the framework manages context automatically:

```csharp
using Excalibur.Dispatch;

using Microsoft.AspNetCore.Mvc;
public class OrderController : ControllerBase
{
    private readonly IDispatcher _dispatcher;

    public OrderController(IDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    [HttpPost]
    public async Task<IActionResult> CreateOrder(
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        var action = new CreateOrderAction(request.CustomerId, request.Items);

        // No context needed - Dispatch creates one automatically
        var result = await _dispatcher.DispatchAsync(action, cancellationToken);

        if (result.Succeeded)
            return Ok();

        // A failed result means the handler ran and reported a failure. Do not map it to 400 by
        // default: `result.ProblemDetails.Status` carries the status the framework determined.
        return Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
    }

    [HttpGet("{orderId}")]
    public async Task<IActionResult> GetOrder(
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var action = new GetOrderAction(orderId);

        // Name both type arguments to get a typed IMessageResult<Order>, which carries ReturnValue.
        var result = await _dispatcher.DispatchAsync<GetOrderAction, Order>(action, cancellationToken);

        if (result.Succeeded)
            return Ok(result.ReturnValue);

        return Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
    }
}
```

## Complete Example

Here's a complete minimal example. The one-line `DispatchPostAction` maps your action straight to an HTTP endpoint and converts the `IMessageResult` to the correct HTTP status for you — **200** on success, **400/403/500** on failure — so there is no manual `Succeeded` branching:

```bash
dotnet add package Excalibur.Dispatch.Hosting.AspNetCore
```

```csharp title="Program.cs"
using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AspNetCore;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDispatch();

var app = builder.Build();

// Bind the request, dispatch the action, and map the result to the
// right HTTP status — all in one line. No manual result handling.
app.DispatchPostAction<GreetRequest, GreetAction, string>(
    "/greet",
    (request, _) => new GreetAction(request.Name));

app.Run();

// Action with return value
public record GreetAction(string Name) : IDispatchAction<string>;

// Handler
public sealed class GreetHandler : IActionHandler<GreetAction, string>
{
    public ValueTask<string> HandleAsync(GreetAction action, IMessageContext context, CancellationToken ct)
    {
        return ValueTask.FromResult($"Hello, {action.Name}!");
    }
}

// Request DTO
public record GreetRequest(string Name);
```

This is the differentiator over the hand-rolled `MapPost` + `DispatchAsync` + manual `Results.Ok/BadRequest` branch shown in Step 4 — same behavior, one line, correct HTTP contract by default.

:::tip You Have a Working App — Stop Here Unless You Need More

The example above is a complete Dispatch application. **You don't need anything else to start building.**

| If you need... | Next step |
|----------------|-----------|
| A hands-on walkthrough? | Try the [Order System Tutorial](./order-system-tutorial.md) — build a complete API in 15 minutes. |
| Event sourcing? | Continue to [Event-Sourced Order System](./event-sourcing-tutorial.md) — add aggregates, event store, and projections. |
| Security and compliance? | Continue to [Secure Order System](./secure-order-tutorial.md) — add authorization, audit logging, and structured commands. |
| Just dispatching? | **You're done.** See [Dispatch Only](./dispatch-only.md) for a focused reference. |
| Input validation? | Add [FluentValidation middleware](../middleware/validation.md) |
| Event sourcing? | Continue to [Event Sourcing](../event-sourcing/index.md) |
| Domain aggregates? | Continue to [Domain Modeling](../domain-modeling/index.md) |
| Multi-step workflows? | Continue to [Sagas](../sagas/index.md) |
| Message broker? | Continue to [Transports](../transports/index.md) |
:::

## Key Concepts

| Concept | Description |
|---------|-------------|
| `IDispatchAction` | Base interface for actions (commands without return value) |
| `IDispatchAction<TResult>` | Base interface for actions with return value |
| `IActionHandler<TAction>` | Handler for actions without return value |
| `IActionHandler<TAction, TResult>` | Handler for actions with return value |
| `IDispatcher` | Central dispatcher for sending messages |
| `IMessageContext` | Context for message metadata (correlation, tenant, etc.) - managed automatically |
| `IMessageResult` | Result wrapper containing success/failure and errors |

## Context Management

Excalibur.Dispatch automatically manages message context for you:

- **Top-level dispatch**: A new root context is created with a unique `CorrelationId`
- **Nested dispatch**: Inside a handler, pass `context.CreateChildContext()` to `DispatchAsync` — the follow-up is a child that carries the parent's correlation, tenant and user. A `DispatchAsync(message, ct)` with no context starts a new root on a default host
- **Ambient context**: Opt-in. Call `services.AddMessageContextAccessor()` to read the current context through `IMessageContextAccessor` from code that cannot be handed it

```csharp
// From a controller (top-level) - fresh root context created automatically
await _dispatcher.DispatchAsync(action, cancellationToken);

// From within a handler (nested) - a child of the message being handled
await _dispatcher.DispatchAsync(action, context.CreateChildContext(), cancellationToken);
```

See [Handlers](../handlers.md#context-propagation) for more details on nested dispatch patterns.

## Excalibur.Dispatch vs MediatR

If you're coming from MediatR, here's how concepts map:

| MediatR | Excalibur.Dispatch |
|---------|----------|
| `IRequest` | `IDispatchAction` |
| `IRequest<TResponse>` | `IDispatchAction<TResult>` |
| `IRequestHandler<TRequest>` | `IActionHandler<TAction>` |
| `IRequestHandler<TRequest, TResponse>` | `IActionHandler<TAction, TResult>` |
| `INotification` | `IDispatchEvent` |
| `INotificationHandler<T>` | `IEventHandler<TEvent>` |
| `IMediator` | `IDispatcher` |

## Adding More Packages

`Excalibur.Dispatch` is the messaging core. Add more Excalibur packages as your architecture grows:

| Need | Package |
|------|---------|
| Unified Excalibur builder (`AddExcalibur`) | `Excalibur.Hosting` |
| Domain modeling (aggregates, entities) | `Excalibur.Domain` |
| Event sourcing with persistence | `Excalibur.EventSourcing` |
| SQL Server event store | `Excalibur.EventSourcing.SqlServer` |
| Outbox pattern | `Excalibur.Outbox` |
| Change data capture | `Excalibur.Cdc` |
| Sagas/process managers | `Excalibur.Saga` |
| Leader election | `Excalibur.LeaderElection` |
| ASP.NET Core hosting integration | `Excalibur.Hosting` |

```bash
# Add hosting (includes unified entry point for all subsystems)
dotnet add package Excalibur.Hosting

# Add domain modeling
dotnet add package Excalibur.Domain

# Add event sourcing
dotnet add package Excalibur.EventSourcing
dotnet add package Excalibur.EventSourcing.SqlServer

# Optional subsystems used by AddExcalibur(...).AddXxx(...)
dotnet add package Excalibur.Outbox
dotnet add package Excalibur.Cdc
dotnet add package Excalibur.Saga
dotnet add package Excalibur.LeaderElection
```

### Unified Registration

Use `AddExcalibur()` as the single entry point. Messaging, event sourcing, the outbox and the other
subsystems all compose inside one block, with a single messaging pipeline — including when you
publish with trimming or Native AOT, when you register handlers explicitly or with the generated `AddDiscoveredHandlers()`.

Feature methods are provided by their feature packages:
- `.AddDispatch(...)` => `Excalibur.Hosting` (bridges to the Dispatch pipeline)
- `.AddEventSourcing(...)` => `Excalibur.EventSourcing`
- `.AddOutbox(...)` => `Excalibur.Outbox`
- `.AddCdc(...)` => `Excalibur.Cdc`
- `.AddSagas(...)` => `Excalibur.Saga`
- `.AddLeaderElection(...)` => `Excalibur.LeaderElection`

Messaging is configured in the same block: `AddDispatch` is available **on the Excalibur builder**, so
transports, pipeline and middleware compose alongside the other subsystems.

```csharp
using Excalibur.Dispatch;
using Excalibur.EventSourcing.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var connectionString = Environment.GetEnvironmentVariable("DATABASE_CONNECTION")
    ?? throw new InvalidOperationException("Set DATABASE_CONNECTION.");
// Register one handler explicitly. For generated discovery instead, replace this
// line with .AddDiscoveredHandlers() before .UseRabbitMQ() below.
builder.Services.AddActionHandler<PrintOrder, PrintOrderHandler>();
builder.Services.AddExcalibur(excalibur =>
{
    excalibur
        .AddDispatch(dispatch => dispatch
            .UseRabbitMQ(rmq => rmq.HostName("localhost"))
            .UseObservability())
        .AddEventSourcing(es => es.UseEventStore<SqlServerEventStore>())
        .AddOutbox(outbox => outbox
            .UseSqlServer(sql => sql.ConnectionString(connectionString))
            // REQUIRED to deliver. Without it the outbox stages messages durably and
            // nothing ever drains them — see the warning below.
            .EnableBackgroundProcessing())
        .AddCdc(cdc => cdc.TrackTable<Order>())
        .AddSagas(saga => saga.WithCoordination().WithTimeouts())
        .AddLeaderElection(le => le
            .UseSqlServer(sql => sql.ConnectionString(connectionString))
            .WithOptions(o => o.LeaseDuration = TimeSpan.FromSeconds(30)));
});

public sealed record Order(Guid Id);

public sealed record PrintOrder(Guid OrderId) : IDispatchAction;

public sealed class PrintOrderHandler : IActionHandler<PrintOrder>
{
    public ValueTask HandleAsync(PrintOrder action, IMessageContext context, CancellationToken ct)
    {
        Console.WriteLine(action.OrderId);
        return ValueTask.CompletedTask;
    }
}
```

`AddDiscoveredHandlers()` does not ship in a package — the analyzer that comes with
`Excalibur.Dispatch` **generates it into your own project** from the handlers it finds at compile time.
Three consequences worth knowing before you call it:

- **It appears only once your project contains at least one handler.** Call it in a project with none and
  the compiler reports no such method, because there was nothing to generate. Write a handler first.
- **It is generated per project, and is internal to that project.** If your handlers live in a class
  library, the method is generated *there*; call it from that library's own registration code rather than
  from the host.
- **You need no `using` for it.** It is generated into the global namespace, so it is in scope wherever
  the dispatch builder is. Earlier versions put it in `Excalibur.Dispatch.Configuration`, which meant a
  consumer composing through a lambda — who never names `IDispatchBuilder` and so has no import for its
  namespace — got "no such method" with nothing explaining why.
- **It needs no attribute, no partial class and no MSBuild switch.** Any `class` or `record` implementing
  `IActionHandler<>`, `IActionHandler<,>`, `IEventHandler<>`, `IDocumentHandler<>`,
  `IStreamConsumerHandler<>` or `IProgressDocumentHandler<>` is discovered automatically.

#### The assembly-scanning alternative, and what it costs

If you would rather not rely on generated code, `AddHandlersFromAssembly` finds handlers at run time:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDispatch(dispatch => dispatch
    .AddHandlersFromAssembly(typeof(Program).Assembly)
    .UseRabbitMQ(rmq => rmq.HostName("localhost")));
```

This is the convenience path, and it is **not** equivalent. It scans the assembly reflectively and
constructs typed invokers at run time, so it is annotated as unsuitable for trimmed or
Native-AOT-published applications: trimming can remove the very handler types it expects to find. Prefer
it only where you are publishing for the managed runtime and have decided you do not need AOT.

:::danger An outbox without background processing never delivers
`AddOutbox(...)` registers the store and the staging path. It does **not** start a delivery loop. Omit
`EnableBackgroundProcessing()` and your messages are written durably and then sit there: no error, no
warning, and a `SELECT` against the outbox table looks healthy because the rows really are saved. The
failure is silent and indistinguishable from success until someone notices the messages never arrived.

The same applies to the `AddExcaliburSqlServer` stack preset, which registers an outbox and leaves the
background drain opt-in. If you take that preset and need delivery, enable background processing
explicitly. Your alternative is to drain it yourself on a schedule through `IOutboxProcessor`, which is
the supported path for serverless hosts that cannot run a background service.
:::

:::note Publishing with trimming or Native AOT? The single block above is the right shape
The composition above publishes clean. Supply the configuration action and register handlers with
`AddDiscoveredHandlers()`, and nothing on that path reflects over anything: `AddDispatch` on the
Excalibur builder carries no trimming or AOT annotation in that form, because there is nothing to warn
about.

What *is* annotated is the overload that scans: call `AddDispatch()` with no action and it discovers
handlers from the entry assembly, which trimming can remove and AOT has no metadata to find. That one
reports, and it should. The annotation is on the call that does the scanning rather than on the pipeline
as a whole, so the diagnostic you get names the thing that actually cost you the guarantee.

Two consequences worth keeping:

- **What you configure *inside* the block still reports for itself.** Naming an assembly with
  `AddHandlersFromAssembly(...)` reaches an annotated method and is reported there, as it should be —
  supplying a configuration action does not launder what you put in it.
- **Serialization, your transport, and every other component carry their own requirements.** Check
  [AOT compatibility](../advanced/aot-compatibility.md) per package, and verify by publishing — a clean
  build is not a clean publish.
:::

> **Changed:** this page previously told you to split Dispatch into its own `services.AddDispatch(...)`
> call for trimmed and AOT-published applications, because the builder bridge was annotated
> unconditionally and so warned even when you reflected over nothing. The overload is now split, that
> workaround is no longer needed, and the single block is what to write.

If you are replacing a mediator library and want nothing else, the standalone `services.AddDispatch()`
remains available as a shortcut; with no arguments it discovers handlers from the entry assembly.

### Which subsystems take a builder, and which do not

There are two registration shapes, and the rule behind them is simple:

- **A subsystem you choose a backend for is configured through a builder**, because the builder exists to
  host that choice: `AddOutbox(o => o.UseSqlServer(...))`, `AddLeaderElection(le => le.UseSqlServer(...))`,
  `AddEventSourcing(es => es.UseEventStore<...>())`.
- **A subsystem with no backend to choose is a plain registration**: `services.AddCompliance()`,
  `services.AddDispatchCaching()`, `services.AddDispatchResilience()`.

This is the shape the .NET libraries use for the same reason — `AddAuthentication().AddJwtBearer()`,
`AddLogging(b => b.AddConsole())`, `AddDbContext(o => o.UseSqlServer(cs))`.

Ten subsystems compose directly inside `AddExcalibur(...)`: `AddDispatch`, `AddEventSourcing`,
`AddOutbox`, `AddSagas`, `AddCdc`, `AddLeaderElection`, `AddIdentityMap`, `AddAudit`, `AddJobs` and
`AddDataProcessing`. Others that take a backend have their own entry point rather than hanging off the
Excalibur builder — the inbox is configured through `services.AddInbox(...)`, and `UseInbox()` on the
dispatch builder is what puts its deduplication middleware in the pipeline.

Each subsystem binds its own options type from configuration, so you bind the section the
subsystem actually reads rather than a single root object:

```csharp
builder.Services.Configure<OutboxProcessingOptions>(
    builder.Configuration.GetSection("Excalibur:Outbox"));
```

See the **[Package Guide](../package-guide.md)** for the complete package selection framework with migration paths and code examples.

## Step 5: Add a Transport (Optional)

The examples above dispatch messages **in-process** (no broker needed). When you're ready to send messages to a real broker, add a transport package and configure routing:

```bash
dotnet add package Excalibur.Dispatch.Transport.RabbitMQ
```

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Register the transport with destination mapping
    dispatch.UseRabbitMQ("rabbitmq", rmq =>
    {
        rmq.ConnectionString("amqps://orders:orders@localhost:5671/")
           .MapQueue<CreateOrderAction>("orders-queue");
    });

    // Configure routing rules
    dispatch.UseRouting(routing =>
    {
        routing.Transport
            .Route<CreateOrderAction>().To("rabbitmq")
            .Default("local");  // Keep unmatched messages in-process
    });
});
```

The RabbitMQ, Kafka, Azure Service Bus, Amazon SQS and Google Pub/Sub transports are registered through
the dispatch builder (`dispatch.UseRabbitMQ(...)`, `dispatch.UseKafka(...)`, and so on). Each is a thin
wrapper over the transport's service-collection method (`services.AddRabbitMQTransport(...)`) and
registers exactly the same thing; these docs use the builder form so that transports, routing and
handlers are configured in one place.

:::tip Planning to publish Native AOT or trimmed?

`AddHandlersFromAssembly` finds handlers by scanning the assembly with reflection
(`Assembly.GetTypes()`, then interface inspection). The trimmer cannot see a type that is only ever
reached that way, so under `PublishTrimmed=true` or `PublishAot=true` a handler with no other static
reference can be trimmed out of the app — and the failure is silent: the scan simply finds fewer
handlers, and the messages they would have handled go unhandled at run time.

Every `AddHandlersFromAssembly` overload is annotated `[RequiresUnreferencedCode]`, so a project with
`PublishAot`, `PublishTrimmed` or `IsAotCompatible` set gets trim warning `IL2026` at the call, and the
bundled analyzer `DISP007` reports the same call with a code fix to the generated registration.

The AOT-safe equivalent registers the same handlers explicitly, discovered at compile time by the
source generator bundled in the `Excalibur.Dispatch` package — no reflection, and nothing for the
trimmer to remove:

```csharp
builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
```

Assembly scanning stays a fine choice for JIT-compiled apps, and it is the only option when handlers
live in an assembly the generator does not compile (a third-party or dynamically loaded plugin). See
[Native AOT](../advanced/native-aot.md).
:::

Your handlers don't change — only the registration code changes. See [Choosing a Transport](../transports/choosing-a-transport.md) to pick the right broker and [Message Routing](../patterns/routing.md) for the full routing API.

:::caution The code above only *sends*

Routing `CreateOrderAction` to `"rabbitmq"` stops handling it in-process and publishes it to the broker
instead. Something still has to receive it, and registering the transport does not: it registers a sender
and a receiver, not a delivery loop. Whichever service handles the message — this one or another — adds the
inbound pump:

<!-- ignore: a one-call fragment -- `services` is the host's collection, declared by Step 3 above -->
```csharp ignore
services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 8);
```

The pump receives, runs each message through the normal pipeline, and settles it. It refuses to start over
a transport with no dead-letter destination configured, so set up a dead-letter exchange with it. Full
behaviour, including the serverless equivalent, is in
[Receiving messages: the inbound pump](../transports/index.md#receiving-messages-the-inbound-pump).
:::

## Recommended Learning Path

| Step | Page | What You'll Learn |
|------|------|-------------------|
| 1 | **You are here** | Install Dispatch and create your first handler |
| 2 | [Your First Event](./first-event.md) | Events with multiple handlers |
| 3 | [Samples](./samples.md) | Browse working examples for your use case |
| 4 | [Core Concepts](../core-concepts/index.md) | Pipelines, middleware, and context |

Looking for a focused reference? See [Dispatch Only](./dispatch-only.md) for Dispatch without event sourcing or sagas.

## What's Next

- [Your First Event](./first-event.md) - Create and handle domain events
- [Dispatch Only](./dispatch-only.md) - Focused reference for using Dispatch as a standalone MediatR replacement
- [Choosing a Transport](../transports/choosing-a-transport.md) - Pick a broker and configure destinations
- [Message Routing](../patterns/routing.md) - Understand the three-layer routing model
- [Project Templates](./project-templates.md) - Scaffold new projects
- [Samples](./samples.md) - Browse working examples
- [Handlers](../handlers.md) - Learn about action and event handlers
- [Pipeline](../pipeline/index.md) - Understand middleware and behaviors

## Coming from Another Framework?

If you're migrating from an existing messaging framework, start here:

- [Migrating from MediatR](../migration/from-mediatr.md) -- Direct replacement with enhanced pipeline
- [Migrating from MassTransit](../migration/from-masstransit.md) -- Transport-aware migration path
- [Migrating from NServiceBus](../migration/from-nservicebus.md) -- Enterprise messaging migration
- [Version Upgrades](../migration/version-upgrades.md) -- Upgrading between Excalibur versions

## See Also

- [Program.cs Templates](./program-cs-templates.md) -- Copy-paste-ready starting points for common scenarios
- [Project Templates](./project-templates.md) -- Scaffold new Excalibur projects with dotnet new templates
- [Actions and Handlers](../core-concepts/actions-and-handlers.md) -- Deep dive into action types, handler patterns, and result handling
- [Dependency Injection](../core-concepts/dependency-injection.md) -- Configure Dispatch services and handler registration in the DI container
