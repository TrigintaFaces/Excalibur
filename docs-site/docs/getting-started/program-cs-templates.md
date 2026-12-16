---
sidebar_position: 4
title: "Program.cs Templates"
description: Copy-paste-ready Program.cs files for the most common Excalibur scenarios -- just paste, install packages, and run.
---

# Program.cs Templates

Copy-paste-ready starting points for the most common scenarios. Each template is a complete, working `Program.cs` that you can paste into a new project and run immediately.

:::tip How to use

1. Create a new project: `dotnet new web -n MyProject`
2. Install the listed packages
3. Replace the generated `Program.cs` with the template below
4. Run: `dotnet run`
:::

## Dispatch Only (MediatR Replacement)

In-process messaging with commands, queries, and events. No infrastructure dependencies.

**Packages:**
```bash
dotnet add package Excalibur.Dispatch
```

```csharp title="Program.cs"
using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

// Zero-config: auto-discovers handlers from the entry assembly
builder.Services.AddDispatch();

var app = builder.Build();

// Command endpoint (no return value)
app.MapPost("/greet", async (GreetAction action, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync(action, ct);
    return result.Succeeded
        ? Results.Ok("Greeted!")
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

// Query endpoint (with return value)
app.MapGet("/greet/{name}", async (string name, IDispatcher dispatcher, CancellationToken ct) =>
{
    // Name both type arguments to get a typed IMessageResult<string>, which carries ReturnValue.
    var result = await dispatcher.DispatchAsync<GetGreetingQuery, string>(new GetGreetingQuery(name), ct);
    return result.Succeeded
        ? Results.Ok(result.ReturnValue)
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

app.Run();

// --- Messages ---
public record GreetAction(string Name) : IDispatchAction;
public record GetGreetingQuery(string Name) : IDispatchAction<string>;
[MessageName("Contoso.Greetings.Greeted")]
public record GreetedEvent(string Name) : IDispatchEvent;

// --- Handlers ---
public sealed class GreetHandler(IDispatcher dispatcher) : IActionHandler<GreetAction>
{
    public async ValueTask HandleAsync(GreetAction action, IMessageContext context, CancellationToken ct)
    {
        Console.WriteLine($"Hello, {action.Name}!");
        await dispatcher.DispatchAsync(new GreetedEvent(action.Name), context.CreateChildContext(), ct);
    }
}

public sealed class GetGreetingHandler : IActionHandler<GetGreetingQuery, string>
{
    public ValueTask<string> HandleAsync(GetGreetingQuery action, IMessageContext context, CancellationToken ct)
        => ValueTask.FromResult($"Hello, {action.Name}!");
}

public sealed class GreetedEventHandler : IEventHandler<GreetedEvent>
{
    public ValueTask HandleAsync(GreetedEvent @event, IMessageContext context, CancellationToken ct)
    {
        Console.WriteLine($"[Event] {DateTime.UtcNow}: {@event.Name} was greeted");
        return ValueTask.CompletedTask;
    }
}
```

:::caution Do not map a failed result to 400

A failed `IMessageResult` means your handler **ran** and reported a failure — not, by default, that
the caller sent a bad request. Hard-coding `Results.BadRequest(...)` reports a server-side fault to
the caller as their own mistake, so they retry a request that can never succeed, or abandon one that
would have.

`result.ProblemDetails.Status` carries the status the framework determined for that failure. With
the pipeline's exception mapping configured (`UseExceptionMapping()`), a validation failure arrives
as **400** and an authorization failure as **403**; a handler that threw with nothing mapping it
arrives as **500**. When no status was determined, `ProblemDetails` is `null` and `Results.Problem`
falls back to 500 — the safe direction, and never the caller's fault by accident.

The `Excalibur.Dispatch.Hosting.AspNetCore` package does the whole mapping in one call:
`return result.ToHttpResult();` — it honours an authorization failure (403) and a validation failure
(400) first, then `ProblemDetails.Status`, then falls back to 500. `ToNoContentResult()`,
`ToCreatedResult(location)` and the `Task`-chaining `ToApiResult()` cover the other success shapes.
:::

---

## Event Sourcing with SQL Server

Aggregates, event store, projections, and read models backed by SQL Server.

**Packages:**
```bash
dotnet add package Excalibur.Dispatch.SqlServer
```

One metapackage includes Dispatch + EventSourcing + SqlServer + Hosting.

```csharp title="Program.cs"
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("EventStore")
    ?? "Server=(localdb)\\MSSQLLocalDB;Database=MyApp;Trusted_Connection=true;";

// Single call: registers Dispatch + SQL Server event sourcing + outbox
builder.Services.AddDispatchWithSqlServer(connectionString);

// Register aggregate repository
builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.AddRepository<CounterAggregate, Guid>(id => new CounterAggregate(id));
}));

var app = builder.Build();

// Create a counter
app.MapPost("/counters", async (IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync<CreateCounterAction, Guid>(new CreateCounterAction(), ct);
    return result.Succeeded
        ? Results.Created($"/counters/{result.ReturnValue}", new { Id = result.ReturnValue })
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

// Increment a counter
app.MapPost("/counters/{id:guid}/increment", async (
    Guid id, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync(new IncrementCounterAction(id), ct);
    return result.Succeeded
        ? Results.NoContent()
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

// Get counter value
app.MapGet("/counters/{id:guid}", async (
    Guid id, IEventSourcedRepository<CounterAggregate, Guid> repo, CancellationToken ct) =>
{
    var counter = await repo.GetByIdAsync(id, ct);
    return counter is null
        ? Results.NotFound()
        : Results.Ok(new { counter.Id, counter.Value });
});

app.Run();

// --- Messages ---
public record CreateCounterAction() : IDispatchAction<Guid>;
public record IncrementCounterAction(Guid CounterId) : IDispatchAction;
[MessageName("Contoso.Counters.CounterCreated")]
public record CounterCreated(Guid CounterId) : DomainEvent;

[MessageName("Contoso.Counters.CounterIncremented")]
public record CounterIncremented(Guid CounterId) : DomainEvent;

// --- Aggregate ---
[StreamName("CounterAggregate")]
public class CounterAggregate : AggregateRoot<Guid>
{
    public int Value { get; private set; }

    public CounterAggregate() { }
    public CounterAggregate(Guid id) : base(id) { }

    public void Create() => RaiseEvent(new CounterCreated(Id));
    public void Increment() => RaiseEvent(new CounterIncremented(Id));

    protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
    {
        CounterCreated => true,
        CounterIncremented => ApplyIncrement(),
        _ => false
    };

    private bool ApplyIncrement() { Value++; return true; }
}

// --- Handlers ---
public sealed class CreateCounterHandler(
    IEventSourcedRepository<CounterAggregate, Guid> repo) : IActionHandler<CreateCounterAction, Guid>
{
    public async ValueTask<Guid> HandleAsync(CreateCounterAction action, IMessageContext context, CancellationToken ct)
    {
        var counter = new CounterAggregate(Guid.NewGuid());
        counter.Create();
        await repo.SaveAsync(counter, ct);
        return counter.Id;
    }
}

public sealed class IncrementCounterHandler(
    IEventSourcedRepository<CounterAggregate, Guid> repo) : IActionHandler<IncrementCounterAction>
{
    public async ValueTask HandleAsync(IncrementCounterAction action, IMessageContext context, CancellationToken ct)
    {
        var counter = await repo.GetByIdAsync(action.CounterId, ct)
            ?? throw new InvalidOperationException($"Counter {action.CounterId} not found.");
        counter.Increment();
        await repo.SaveAsync(counter, ct);
    }
}
```

---

## Dispatch with Middleware Pipeline

Commands and queries with validation, resilience, and observability middleware.

**Packages:**
```bash
dotnet add package Excalibur.Dispatch
dotnet add package Excalibur.Dispatch.Observability
dotnet add package Excalibur.Dispatch.Resilience.Polly
```

```csharp title="Program.cs"
using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

// Dispatch with middleware (auto-discovers handlers from entry assembly)
builder.Services.AddDispatch(dispatch =>
{
    dispatch.UseResilience(); // Retry + circuit breaker
    dispatch.UseObservability(); // Tracing + metrics
});

// OpenTelemetry (optional -- export to your collector)
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("Dispatch.*"))
    .WithMetrics(metrics => metrics.AddMeter("Dispatch.*"));

var app = builder.Build();

app.MapPost("/process", async (ProcessRequest req, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync(new ProcessDataAction(req.Data), ct);
    return result.Succeeded
        ? Results.Accepted()
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

app.Run();

// --- Messages ---
public record ProcessRequest(string Data);
public record ProcessDataAction(string Data) : IDispatchAction;
[MessageName("Contoso.Processing.DataProcessed")]
public record DataProcessedEvent(string Data) : IDispatchEvent;

// --- Handler ---
public sealed class ProcessDataHandler(IDispatcher dispatcher) : IActionHandler<ProcessDataAction>
{
    public async ValueTask HandleAsync(ProcessDataAction action, IMessageContext context, CancellationToken ct)
    {
        // Your business logic -- retries and circuit breaking handled by middleware
        Console.WriteLine($"Processing: {action.Data}");
        await dispatcher.DispatchAsync(new DataProcessedEvent(action.Data), context.CreateChildContext(), ct);
    }
}

public sealed class DataProcessedHandler : IEventHandler<DataProcessedEvent>
{
    public ValueTask HandleAsync(DataProcessedEvent @event, IMessageContext context, CancellationToken ct)
    {
        Console.WriteLine($"[Event] Processed: {@event.Data}");
        return ValueTask.CompletedTask;
    }
}
```

---

## CQRS with Event Sourcing and Projections

Full Command Query Responsibility Segregation: write via aggregates, read via projections.

**Packages:**
```bash
dotnet add package Excalibur.Dispatch.SqlServer
```

```csharp title="Program.cs"
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;

using Microsoft.AspNetCore.Builder;
using Dapper;
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("EventStore")
    ?? "Server=(localdb)\\MSSQLLocalDB;Database=CqrsApp;Trusted_Connection=true;";

// Single call: Dispatch + SQL Server event sourcing (auto-discovers handlers)
builder.Services.AddDispatchWithSqlServer(connectionString);

builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UseSqlServer(opts => opts.ConnectionString(connectionString));
    es.AddRepository<TodoAggregate, Guid>(id => new TodoAggregate(id));

    // Stored projection: applied by the projection host, not by SaveAsync()
    es.AddProjection<TodoView>(p => p
        .Async()
        .When<TodoCreated>((view, e) =>
        {
            view.Id = e.TodoId;
            view.Title = e.Title;
            view.IsComplete = false;
        })
        .When<TodoCompleted>((view, _) => { view.IsComplete = true; }));

    // Without this, the projection above is registered and nothing ever writes it.
    es.EnableProjectionProcessing(options => options.SubscriptionScope = "orders/events/read-models");
}));

builder.Services.AddSqlServerProjectionStore<TodoView>(opts =>
{
    opts.ConnectionString = connectionString;
});

var app = builder.Build();

// Write side: commands go through aggregate
app.MapPost("/todos", async (CreateTodoRequest req, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync<CreateTodoAction, Guid>(new CreateTodoAction(req.Title), ct);
    return result.Succeeded
        ? Results.Created($"/todos/{result.ReturnValue}", new { Id = result.ReturnValue })
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

app.MapPost("/todos/{id:guid}/complete", async (
    Guid id, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync(new CompleteTodoAction(id), ct);
    return result.Succeeded
        ? Results.NoContent()
        : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
});

// Read side: queries read from projection store (denormalized, fast)
app.MapGet("/todos/{id:guid}", async (
    Guid id, IProjectionStore<TodoView> store, CancellationToken ct) =>
{
    var todo = await store.GetByIdAsync(id.ToString(), ct);
    return todo is null ? Results.NotFound() : Results.Ok(todo);
});

app.MapGet("/todos", async (IProjectionStore<TodoView> store, CancellationToken ct) =>
{
    var todos = await store.QueryAsync(null, null, ct);
    return Results.Ok(todos);
});

app.Run();

// --- Messages ---
public record CreateTodoRequest(string Title);
public record CreateTodoAction(string Title) : IDispatchAction<Guid>;
public record CompleteTodoAction(Guid TodoId) : IDispatchAction;
[MessageName("Contoso.Todos.TodoCreated")]
public record TodoCreated(Guid TodoId, string Title) : DomainEvent;

[MessageName("Contoso.Todos.TodoCompleted")]
public record TodoCompleted(Guid TodoId) : DomainEvent;

// --- Read Model (Projection) ---
public class TodoView
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public bool IsComplete { get; set; }
}

// --- Aggregate ---
[StreamName("TodoAggregate")]
public class TodoAggregate : AggregateRoot<Guid>
{
    public string Title { get; private set; } = string.Empty;
    public bool IsComplete { get; private set; }

    public TodoAggregate() { }
    public TodoAggregate(Guid id) : base(id) { }

    public void Start(string title) => RaiseEvent(new TodoCreated(Id, title));
    public void Complete()
    {
        if (IsComplete) throw new InvalidOperationException("Already complete.");
        RaiseEvent(new TodoCompleted(Id));
    }

    protected override bool ApplyEventInternal(IDomainEvent @event) => @event switch
    {
        TodoCreated e => ApplyCreated(e),
        TodoCompleted => ApplyCompleted(),
        _ => false
    };

    private bool ApplyCreated(TodoCreated e) { Title = e.Title; return true; }
    private bool ApplyCompleted() { IsComplete = true; return true; }
}

// --- Command Handlers ---
public sealed class CreateTodoHandler(
    IEventSourcedRepository<TodoAggregate, Guid> repo) : IActionHandler<CreateTodoAction, Guid>
{
    public async ValueTask<Guid> HandleAsync(CreateTodoAction action, IMessageContext context, CancellationToken ct)
    {
        var todo = new TodoAggregate(Guid.NewGuid());
        todo.Start(action.Title);
        await repo.SaveAsync(todo, ct);
        return todo.Id;
    }
}

public sealed class CompleteTodoHandler(
    IEventSourcedRepository<TodoAggregate, Guid> repo) : IActionHandler<CompleteTodoAction>
{
    public async ValueTask HandleAsync(CompleteTodoAction action, IMessageContext context, CancellationToken ct)
    {
        var todo = await repo.GetByIdAsync(action.TodoId, ct)
            ?? throw new InvalidOperationException($"Todo {action.TodoId} not found.");
        todo.Complete();
        await repo.SaveAsync(todo, ct);
    }
}
```

## What's Next

- [Getting Started](./index.md) -- Step-by-step tutorial walkthrough
- [Dispatch Only](./dispatch-only.md) -- Full reference for dispatch-only scenarios
- [Order System Tutorial](./order-system-tutorial.md) -- Build a complete order management API
- [Event-Sourced Tutorial](./event-sourcing-tutorial.md) -- Add event sourcing to the order system
