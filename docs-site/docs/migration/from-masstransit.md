---
sidebar_position: 2
title: Migrate from MassTransit
description: Move a MassTransit codebase to Excalibur.Dispatch - consumer and saga mapping, outbox, transports, and a staged migration path.
---

# Migrating from MassTransit

A comprehensive guide for migrating from MassTransit to Excalibur.Dispatch, covering message bus patterns, sagas, outbox, and distributed messaging.

## Before You Start

- **.NET 10.0**
- An existing application using MassTransit
- Familiarity with [getting started](../getting-started/index.md) and [transports](../transports/choosing-a-transport.md)

## Overview

While MassTransit is a powerful distributed application framework, Excalibur offers a **simpler, more focused approach** for teams that need messaging, event sourcing, and DDD patterns without the complexity of full-featured service bus infrastructure.

## Consumer compatibility shim

For simple message consumers, the `Excalibur.Dispatch.Compat.MassTransit` package provides a
source-compatible `IConsumer<TMessage>` shape so consumer classes compile after a namespace swap,
then bridge onto Excalibur.Dispatch.

:::info Migration path, not a transport port
This shim covers the deterministic "consume the message" case only. Advanced
`ConsumeContext<TMessage>` capabilities (`Respond` / `Publish` / `Send` / `Redeliver`) are **not**
provided and require a manual migration step onto the canonical Dispatch/Outbox model.
:::

```bash
dotnet add package Excalibur.Dispatch.Compat.MassTransit
```

```csharp
using Excalibur.Dispatch.Compat.MassTransit;

public class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    public Task Consume(ConsumeContext<OrderCreated> context)
    {
        var message = context.Message;
        // handle the message
        return Task.CompletedTask;
    }
}
```

The consumed message type must be annotated with `IDispatchEvent` (the documented manual step) so it
is routable through the dispatch pipeline. Register the migrated consumer with the reflection-free,
AOT-safe entry point:

```csharp
builder.Services.AddMassTransitConsumer<OrderCreatedConsumer, OrderCreated>();
```

This registers the consumer (scoped) and bridges its `Consume(...)` onto an `IEventHandler<TMessage>`
so dispatched/published events of that type reach it.

## When to Migrate

Consider Excalibur if you:
- Want to reduce infrastructure complexity (no RabbitMQ/Azure Service Bus required)
- Need built-in event sourcing and outbox patterns
- Prefer direct database-backed messaging over message brokers
- Want simpler saga/process manager patterns
- Need lower operational overhead

**Keep MassTransit if you:**
- Heavily use distributed message brokers (RabbitMQ, Azure Service Bus)
- Need complex routing and topology
- Require publish/subscribe across multiple services

## Key Differences

| Feature | MassTransit | Excalibur |
|---------|-------------|-------------------|
| **License** | Version 9 is commercial and requires a paid licence, under Massient, Inc.; version 8 remains available under its permissive open-source licence, and commercial support for v8 is offered in the near term. See [MassTransit's site](https://masstransit.io/) for current terms | Your choice of the Excalibur License 1.1, AGPL-3.0-or-later, or SSPL-1.0. No licence key, no activation, and no per-message or per-endpoint metering; the restrictions are on reselling the framework itself, not on what you build with it. See [licensing](../legal/index.md) |
| **Message transport** | RabbitMQ, Azure Service Bus, Amazon SQS, Kafka and a SQL transport, among others | Nine broker transports — Azure Service Bus, Amazon SQS, RabbitMQ, Kafka, Google Pub/Sub, Pulsar, IBM MQ, MQTT, gRPC — plus in-memory, and a transactional outbox for database-mediated delivery |
| **Outbox** | Supported, with Entity Framework and MongoDB implementations (`AddEntityFrameworkOutbox`, `UseMongoDbOutbox`), plus an in-memory outbox | Built-in and first-class, over ten durable stores (SQL Server, PostgreSQL, Oracle, MongoDB, Cosmos DB, DynamoDB, Firestore, Marten, Redis, Elasticsearch) plus in-memory for development |
| **Sagas** | Saga state machines, registered with `AddSagaStateMachine<TStateMachine, TState>()`, with Entity Framework, NHibernate, Marten and MongoDB repositories | Saga state machines with durable timeouts and timer recovery, over seven stores (SQL Server, PostgreSQL, Oracle, MongoDB, Cosmos DB, DynamoDB, Firestore) |
| **Event sourcing** | Not included | Built-in, with `AggregateRoot` and a pluggable `IEventStore` |
| **Pub/Sub** | Native broker support | Native broker publish across the nine transports, or the transactional outbox when publication must commit with your data |
| **Request/Response** | Via the message broker | In-process through the dispatcher, or across a broker transport |
| **Trimming and Native AOT** | Not a documented capability. In a 2023 project discussion the maintainer said there were no near-term plans, citing heavy reliance on reflection. **We found nothing newer, so treat this as dated rather than current** — verify against their documentation and your own configuration before relying on it | Supported as a primary design goal: source-generated registration and dispatch, with [per-package AOT status](../advanced/aot-compatibility.md) and [measured AOT cost](../performance/competitor-comparison.md#native-aot-dispatch-cost-startup-and-size) published |

Competitor rows were checked against MassTransit's own current documentation, which is v9-era. MassTransit
is a mature, full-featured service bus with a far larger installed base and ecosystem than this framework;
the rows above are scope and licensing differences, not a quality ranking. Verify anything that bears on
your decision against [their documentation](https://masstransit.io/documentation/configuration) directly.

## Side-by-Side Comparison

### Publishing Messages

**MassTransit:**
```csharp
// Message contract
public record OrderCreated
{
    public string OrderId { get; init; }
    public string CustomerId { get; init; }
    public decimal TotalValue { get; init; }
}

// Publisher
public class OrderService
{
    private readonly IPublishEndpoint _publishEndpoint;

    public async Task CreateOrderAsync(CreateOrderRequest request)
    {
        // Create order
        var orderId = Guid.NewGuid().ToString();

        // Publish event via message broker
        await _publishEndpoint.Publish(new OrderCreated
        {
            OrderId = orderId,
            CustomerId = request.CustomerId,
            TotalValue = request.TotalValue
        });
    }
}
```

**Excalibur.Dispatch:**
<!-- ignore: a side-by-side fragment -- no usings, and it names types declared in sibling fences on this page -->
```csharp ignore
// Domain event
[MessageName("Contoso.Orders.OrderCreated")]
public record OrderCreatedEvent(
    string OrderId,
    string CustomerId,
    decimal TotalValue) : IDomainEvent
{
    public string EventId { get; init; } = Guid.NewGuid().ToString();
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public IDictionary<string, object>? Metadata { get; init; }
}

// Publisher (via event sourcing)
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly IEventSourcedRepository<Order> _repository;

    public async ValueTask HandleAsync(
        CreateOrderAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var order = Order.Create(action.OrderId, action.CustomerId);

        // Save aggregate (events published via outbox automatically)
        await _repository.SaveAsync(order, cancellationToken);
    }
}
```

**Key Differences:**
- MassTransit: Immediate broker publish (at-least-once via broker)
- Dispatch: Transactional outbox — the message is staged in the **same database transaction** as your state change, so it cannot be lost if the broker is unreachable. Delivery is still **at-least-once**: a dispatcher crash or a retry can deliver a message more than once, so consumers must be idempotent. Pair it with the [Inbox pattern](../patterns/inbox.md) for consumer-side deduplication.

### Consuming Messages

**MassTransit:**
```csharp
// Consumer
public class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    private readonly ILogger<OrderCreatedConsumer> _logger;

    public async Task Consume(ConsumeContext<OrderCreated> context)
    {
        var message = context.Message;

        _logger.LogInformation(
            "Order {OrderId} created for customer {CustomerId}",
            message.OrderId,
            message.CustomerId);

        // Process message
    }
}

// Registration
cfg.ReceiveEndpoint("order-created", e =>
{
    e.ConfigureConsumer<OrderCreatedConsumer>(context);
});
```

**Excalibur.Dispatch:**
<!-- ignore: a side-by-side fragment -- no usings, `builder` is the host builder, and a type declaration sits beside top-level statements -->
```csharp ignore
// Event handler
public sealed class OrderCreatedEventHandler : IEventHandler<OrderCreatedEvent>
{
    private readonly ILogger<OrderCreatedEventHandler> _logger;

    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Order {OrderId} created for customer {CustomerId}",
            @event.OrderId,
            @event.CustomerId);

        // Process event
    }
}

// Registration (automatic assembly scanning)
builder.Services.AddDispatch(typeof(Program).Assembly);

// MassTransit's ReceiveEndpoint is what starts delivery, and this is its counterpart. Handler
// discovery finds the handler; it does not deliver broker messages to it. The pump receives
// through the transport, runs each message through the pipeline, and settles it.
builder.Services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 8);
```

**Key Differences:**
- MassTransit: `IConsumer<T>` with `ConsumeContext<T>`
- Dispatch: `IEventHandler<T>` with direct event access
- MassTransit: `ReceiveEndpoint` both declares the queue and starts consuming
- Dispatch: handler *discovery* is automatic, but **receiving is a separate registration** —
  `AddTransportInboundPump(transportName, …)` for a long-running host, or
  `AddTransportInboundDispatcher` when a serverless trigger does the receiving. Registering a transport
  alone publishes but never consumes. See
  [Receiving messages: the inbound pump](../transports/index.md#receiving-messages-the-inbound-pump).

### Sagas / Process Managers

**MassTransit (Automatonymous):**
```csharp
// State machine
public class OrderStateMachine : MassTransitStateMachine<OrderState>
{
    public OrderStateMachine()
    {
        InstanceState(x => x.CurrentState);

        Event(() => OrderSubmitted);
        Event(() => PaymentProcessed);
        Event(() => OrderShipped);

        Initially(
            When(OrderSubmitted)
                .Then(context => context.Instance.OrderId = context.Data.OrderId)
                .TransitionTo(Submitted));

        During(Submitted,
            When(PaymentProcessed)
                .TransitionTo(Paid),
            When(PaymentFailed)
                .TransitionTo(Cancelled));

        During(Paid,
            When(OrderShipped)
                .TransitionTo(Shipped)
                .Finalize());
    }

    public State Submitted { get; private set; }
    public State Paid { get; private set; }
    public State Shipped { get; private set; }
    public State Cancelled { get; private set; }

    public Event<OrderSubmittedEvent> OrderSubmitted { get; private set; }
    public Event<PaymentProcessedEvent> PaymentProcessed { get; private set; }
    public Event<OrderShippedEvent> OrderShipped { get; private set; }
}

public class OrderState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; }
    public string OrderId { get; set; }
}
```

**Excalibur.Dispatch:**
```csharp
// Process manager (state machine)
public class OrderProcessManager : ProcessManager<OrderProcessData>
{
    public OrderProcessManager(
        OrderProcessData data,
        IDispatcher dispatcher,
        ILogger<OrderProcessManager> logger)
        : base(data, dispatcher, logger)
    {
        Initially(s => s
            .When<OrderSubmittedEvent>(h => h
                .TransitionTo("PaymentPending")
                .Then(ctx => ctx.Data.OrderId = ctx.Message.OrderId)));

        During("PaymentPending", s => s
            .When<PaymentProcessedEvent>(h => h
                .TransitionTo("Shipping"))
            .When<PaymentFailedEvent>(h => h
                .TransitionTo("Cancelled")));

        During("Shipping", s => s
            .When<OrderShippedEvent>(h => h
                .Complete()));
    }
}

public class OrderProcessData : SagaState
{
    public string OrderId { get; set; } = string.Empty;
    public string CurrentStateName { get; set; } = "Initial";
}
```

**Key Differences:**
- MassTransit: Declarative state machine (Automatonymous) with `State` properties
- Dispatch: Declarative state machine via `ProcessManager<TData>` with `Initially()`, `During()`, `Finally()` fluent API
- MassTransit: `CorrelationId`-based saga correlation
- Dispatch: Automatic correlation via event `AggregateId`

## Migration Strategies

### Strategy 1: Hybrid Approach (Recommended)

Keep MassTransit for inter-service communication, use Dispatch for domain logic:

```csharp
// MassTransit consumer bridges to Dispatch
public class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    private readonly IDispatcher _dispatcher;

    public async Task Consume(ConsumeContext<OrderCreated> context)
    {
        var message = context.Message;

        // Convert MassTransit message to Dispatch command
        var command = new ProcessOrderCommand(
            message.OrderId,
            message.CustomerId,
            message.TotalValue);

        // Process via Dispatch
        await _dispatcher.DispatchAsync(command, context.CancellationToken);
    }
}

// Dispatch handler processes domain logic
public sealed class ProcessOrderHandler
    : IActionHandler<ProcessOrderAction>
{
    private readonly IEventSourcedRepository<Order> _repository;

    public async ValueTask HandleAsync(
        ProcessOrderAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Domain logic with event sourcing
        var order = await _repository.GetByIdAsync(
            action.OrderId,
            cancellationToken);

        order.Process();

        await _repository.SaveAsync(order, cancellationToken);
    }
}
```

**Benefits:**
- Leverage MassTransit's distributed messaging
- Use Dispatch for domain logic and event sourcing
- Best of both worlds

### Strategy 2: Replace with Outbox + External Publisher

Remove MassTransit broker, use Dispatch outbox with custom publisher:

```csharp
// Use Dispatch outbox with external transport
builder.Services.AddDispatch(typeof(Program).Assembly);
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
    outbox.UseSqlServer(opts => opts.ConnectionString(connectionString))
          .WithProcessing(p => p.PollingInterval(TimeSpan.FromSeconds(5)));
}));

// For external broker integration, use the transport layer
// (RabbitMQ, Azure Service Bus, etc.) via transport packages
builder.Services.AddAzureServiceBusTransport(options =>
{
    options.ConnectionString = serviceBusConnectionString;
});
```

**Benefits:**
- Remove MassTransit dependency
- Keep existing message broker (Azure Service Bus, RabbitMQ)
- Simpler configuration

### Strategy 3: Database-Only Messaging

Remove message broker entirely, use database for messaging:

```csharp
// Database-backed messaging via outbox
builder.Services.AddDispatch(typeof(Program).Assembly);
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
    outbox.UseSqlServer(opts => opts.ConnectionString(connectionString))
          .WithProcessing(p => p.PollingInterval(TimeSpan.FromSeconds(5)))
          // The outbox processor requires an explicit dead-letter decision -- there is no default, so
          // that no deployment can silently discard a message it failed to deliver. A durable queue
          // keeps exhausted messages for inspection and replay. To discard them deliberately instead,
          // register NullDeadLetterQueue.Instance as IDeadLetterQueue.
          .WithSqlServerDeadLetterQueue(dlq => dlq.ConnectionString = connectionString);
}));

// Background service processes outbox
builder.Services.AddOutboxHostedService();
```

**Benefits:**
- Simplest deployment (no broker infrastructure)
- Transactional consistency via database
- Good for monoliths or simple distributed systems

## Step-by-Step Migration

### Step 1: Install Packages

```bash
dotnet remove package MassTransit
dotnet remove package MassTransit.RabbitMQ  # or Azure.ServiceBus, etc.

dotnet add package Excalibur.Dispatch
dotnet add package Excalibur.EventSourcing
dotnet add package Excalibur.EventSourcing.SqlServer
```

### Step 2: Update Configuration

**Before (MassTransit):**
```csharp
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<OrderCreatedConsumer>();

    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host("localhost", "/", h =>
        {
            h.Username("guest");
            h.Password("guest");
        });

        cfg.ReceiveEndpoint("order-created", e =>
        {
            e.ConfigureConsumer<OrderCreatedConsumer>(context);
        });
    });
});
```

**After (Dispatch):**
```csharp
builder.Services.AddDispatch(typeof(Program).Assembly);
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
    outbox.UseSqlServer(opts => opts.ConnectionString(connectionString))
          .WithProcessing(p => p.PollingInterval(TimeSpan.FromSeconds(5)))
          // The outbox processor requires an explicit dead-letter decision -- there is no default, so
          // that no deployment can silently discard a message it failed to deliver. A durable queue
          // keeps exhausted messages for inspection and replay. To discard them deliberately instead,
          // register NullDeadLetterQueue.Instance as IDeadLetterQueue.
          .WithSqlServerDeadLetterQueue(dlq => dlq.ConnectionString = connectionString);
}));
builder.Services.AddOutboxHostedService();
```

### Step 3: Migrate Message Contracts

**Before:**
```csharp
public record OrderCreated
{
    public string OrderId { get; init; }
    public decimal TotalValue { get; init; }
}
```

**After:**
```csharp
[MessageName("Contoso.Orders.OrderCreated")]
public record OrderCreatedEvent(
    string OrderId,
    decimal TotalValue) : IDomainEvent
{
    public string EventId { get; init; } = Guid.NewGuid().ToString();
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public IDictionary<string, object>? Metadata { get; init; }
}
```

### Step 4: Migrate Consumers

**Before:**
```csharp
public class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    public async Task Consume(ConsumeContext<OrderCreated> context)
    {
        var message = context.Message;
        // Process message
    }
}
```

**After:**
```csharp
public sealed class OrderCreatedEventHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Process event (same logic)
    }
}
```

### Step 5: Migrate Publishers

**Before:**
```csharp
public class OrderService
{
    private readonly IPublishEndpoint _publishEndpoint;

    public async Task CreateOrderAsync(CreateOrderRequest request)
    {
        // Create order
        await _publishEndpoint.Publish(new OrderCreated
        {
            OrderId = orderId,
            TotalValue = totalValue
        });
    }
}
```

**After:**
<!-- ignore: a side-by-side fragment -- no usings, and it names types declared in sibling fences on this page -->
```csharp ignore
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly IEventSourcedRepository<Order> _repository;

    public async ValueTask HandleAsync(
        CreateOrderAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        var order = Order.Create(action.OrderId, action.CustomerId);

        // Events published via outbox automatically
        await _repository.SaveAsync(order, cancellationToken);
    }
}

// Aggregate raises events
[StreamName("Order")]
public class Order : AggregateRoot
{
    public static Order Create(string orderId, string customerId)
    {
        var order = new Order { Id = orderId };
        order.RaiseEvent(new OrderCreatedEvent(orderId, customerId));
        return order;
    }
}
```

### Step 6: Migrate Sagas

**Before (MassTransit State Machine):**
```csharp
public class OrderStateMachine : MassTransitStateMachine<OrderState>
{
    // Complex state machine definition
}
```

**After (Dispatch Process Manager):**
```csharp
public class OrderProcessManager : ProcessManager<OrderProcessData>
{
    public OrderProcessManager(
        OrderProcessData data,
        IDispatcher dispatcher,
        ILogger<OrderProcessManager> logger)
        : base(data, dispatcher, logger)
    {
        Initially(s => s
            .When<OrderSubmittedEvent>(h => h
                .TransitionTo("PaymentPending")
                .Then(ctx => ctx.Data.OrderId = ctx.Message.OrderId)));

        During("PaymentPending", s => s
            .When<PaymentProcessedEvent>(h => h
                .Complete()));
    }
}
```

## Feature Mapping

### Request/Response

**MassTransit:**
```csharp
// Request
public record GetOrderStatus
{
    public string OrderId { get; init; }
}

// Response
public record OrderStatusResponse
{
    public string Status { get; init; }
}

// Client
var client = bus.CreateRequestClient<GetOrderStatus>();
var response = await client.GetResponse<OrderStatusResponse>(
    new GetOrderStatus { OrderId = orderId });
```

**Dispatch:**
```csharp
// Action with return value
public record GetOrderStatusAction(string OrderId)
    : IDispatchAction<OrderStatusResult>;

// Result
public record OrderStatusResult(string Status);

// Handler
public sealed class GetOrderStatusHandler
    : IActionHandler<GetOrderStatusAction, OrderStatusResult>
{
    public async ValueTask<OrderStatusResult> HandleAsync(
        GetOrderStatusAction action,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Get status
        return new OrderStatusResult(status);
    }
}

// Usage
var result = await _dispatcher.DispatchAsync<GetOrderStatusAction, OrderStatusResult>(
    new GetOrderStatusAction(orderId),
    cancellationToken);
```

### Publish/Subscribe

**MassTransit:**
```csharp
// Publisher
await _publishEndpoint.Publish(new OrderCreated { OrderId = orderId });

// Subscriber
public class OrderCreatedConsumer : IConsumer<OrderCreated>
{
    public async Task Consume(ConsumeContext<OrderCreated> context) { }
}
```

**Dispatch:**
```csharp
// Publisher (via aggregate)
var order = Order.Create(orderId);
await _repository.SaveAsync(order, cancellationToken);
// OrderCreatedEvent published via outbox

// Subscriber
public sealed class OrderCreatedEventHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken ct) { }
}
```

### Scheduling

**MassTransit:**
```csharp
await context.ScheduleSend(
    TimeSpan.FromHours(24),
    new SendOrderReminderEmail { OrderId = orderId });
```

**Dispatch:**
```csharp
// Use Hangfire or similar for scheduling
BackgroundJob.Schedule<SendOrderReminderEmailHandler>(
    x => x.SendAsync(orderId),
    TimeSpan.FromHours(24));
```

**Note:** Dispatch doesn't include built-in scheduling. Use external job scheduler (Hangfire, Quartz.NET).

## Common Migration Issues

### Issue 1: No Message Broker

**Problem:** Dispatch uses database-backed messaging by default.

**Solution:** Use the transport layer for external broker integration:

```csharp
// Use RabbitMQ transport package for broker-backed messaging
builder.Services.AddRabbitMQTransport(rabbit => rabbit
    .ConnectionString("amqps://guest:guest@localhost:5671"));

// Or use the outbox with transport integration
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
    outbox.UseSqlServer(opts => opts.ConnectionString(connectionString))
          .WithProcessing(p => p.PollingInterval(TimeSpan.FromSeconds(5)));
}));
```

### Issue 2: Complex Routing

**Problem:** MassTransit supports complex routing and topology.

**Solution:** Dispatch uses event handlers for routing. Register handlers for different event types:

```csharp
// Each event type is routed to its registered handlers automatically
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// Handler for order events
public sealed class OrderEventHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Route to orders service
    }
}

// Handler for payment events
public sealed class PaymentEventHandler : IEventHandler<PaymentProcessedEvent>
{
    public async ValueTask HandleAsync(
        PaymentProcessedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Route to payments service
    }
}
```

### Issue 3: Distributed Transactions

**Problem:** MassTransit supports distributed transactions via broker.

**Solution:** Use outbox pattern for local consistency. For idempotent handling, track processed event IDs in your own store:

```csharp
public sealed class IdempotentEventHandler : IEventHandler<OrderCreatedEvent>
{
    private readonly IProcessedEventTracker _tracker;

    public async ValueTask HandleAsync(
        OrderCreatedEvent @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Check if already processed (implement using your data store)
        if (await _tracker.HasBeenProcessedAsync(@event.EventId, cancellationToken))
        {
            return; // Idempotent - skip duplicate
        }

        // Process event
        // ...

        // Mark as processed
        await _tracker.MarkAsProcessedAsync(@event.EventId, cancellationToken);
    }
}
// Note: IProcessedEventTracker is your own interface — implement using
// your database to track processed event IDs for idempotency.
```

### Issue 4: Missing Scheduling

**Problem:** Dispatch doesn't include message scheduling.

**Solution:** Use Hangfire for background jobs:

```bash
dotnet add package Hangfire
dotnet add package Hangfire.SqlServer
```

```csharp
builder.Services.AddHangfire(config =>
    config.UseSqlServerStorage(connectionString));

builder.Services.AddHangfireServer();

// Schedule messages
BackgroundJob.Schedule<IDispatcher>(
    dispatcher => dispatcher.DispatchAsync(
        new SendReminderCommand(orderId),
        CancellationToken.None),
    TimeSpan.FromHours(24));
```

## Testing Migration

### Unit Tests

**Before (MassTransit Consumer):**
```csharp
[Fact]
public async Task Consume_ShouldProcessOrder()
{
    // Arrange
    var consumer = new OrderCreatedConsumer(_repository);
    var context = Mock.Of<ConsumeContext<OrderCreated>>(c =>
        c.Message == new OrderCreated { OrderId = "123" });

    // Act
    await consumer.Consume(context);

    // Assert
    // Verify
}
```

**After (Dispatch Event Handler):**
```csharp
[Fact]
public async Task HandleAsync_ShouldProcessOrder()
{
    // Arrange
    var handler = new OrderCreatedEventHandler(_repository);
    var @event = new OrderCreatedEvent("123", "customer-1");

    // Act
    await handler.HandleAsync(@event, CancellationToken.None);

    // Assert
    // Verify
}
```

### Integration Tests

**Before:**
```csharp
var harness = new InMemoryTestHarness();
var consumerHarness = harness.Consumer<OrderCreatedConsumer>();

await harness.Start();
try
{
    await harness.InputQueueSendEndpoint.Send(new OrderCreated { OrderId = "123" });

    Assert.True(await harness.Consumed.Any<OrderCreated>());
    Assert.True(await consumerHarness.Consumed.Any<OrderCreated>());
}
finally
{
    await harness.Stop();
}
```

**After:**
```csharp
var dispatcher = serviceProvider.GetRequiredService<IDispatcher>();

var @event = new OrderCreatedEvent("123", "customer-1");
await dispatcher.DispatchAsync(@event, CancellationToken.None);

// Verify handler processed event
```

## Migration Checklist

- [ ] Evaluate whether to keep MassTransit for inter-service messaging
- [ ] Install Dispatch packages
- [ ] Configure outbox with SQL Server
- [ ] Migrate message contracts to `IDomainEvent`, declaring a `[MessageName]` on each
- [ ] Migrate consumers to `IEventHandler<T>`
- [ ] Migrate publishers to event-sourced aggregates
- [ ] Migrate sagas to process managers
- [ ] Implement custom `IOutboxPublisher` if needed
- [ ] Replace MassTransit scheduling with Hangfire
- [ ] Update unit tests
- [ ] Update integration tests
- [ ] Remove MassTransit packages (if fully migrated)

## Performance Comparison

Compare performance using the same payloads, concurrency, batching, durability settings and completion boundary. Distinguish accepting a publish request, committing an outbox row and completing consumer processing; each measures different work.

The [benchmark results and evidence scope](../performance/competitor-comparison.md) describe the available local measurements. They do not establish RabbitMQ-versus-SQL-outbox throughput or latency. Measure the intended deployment before choosing infrastructure or setting capacity targets, and verify ordering, duplicate handling and failure recovery separately.

## Getting Help

- **Documentation**: [Dispatch Introduction](../intro.md)
- **GitHub Issues**: [Report Migration Issues](https://github.com/TrigintaFaces/Excalibur/issues)
- **Examples**: See [samples/](https://github.com/TrigintaFaces/Excalibur/tree/main/samples)

## Next Steps

1. Review [Outbox Pattern](../patterns/outbox.md)
2. Learn [Event Sourcing](../event-sourcing/index.md)
3. Implement [Sagas](../sagas/index.md)
4. Set up [Monitoring](../observability/health-checks.md)
5. Review [Deployment Options](../deployment/docker.md)

## See Also

- [Migration Overview](index.md) - All migration guides
- [From NServiceBus](from-nservicebus.md) - NServiceBus migration guide
- [Getting Started](../getting-started/index.md) - New project setup from scratch

