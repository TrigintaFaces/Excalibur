---
sidebar_position: 5
title: From ASP.NET Core Eventing Proposal
description: How Excalibur maps to the capabilities described in the ASP.NET Core Eventing Framework proposal (dotnet/aspnetcore#53219), including the ones it does not provide.
---

# From ASP.NET Core Eventing Proposal

In January 2024, the ASP.NET Core team proposed an [Eventing Framework Epic for .NET 9](https://github.com/dotnet/aspnetcore/issues/53219) to create a framework for processing messages from various queue providers. The proposal was **closed as "not planned"** in September 2025; the closing comment cites concerns about duplication, scope creep and ecosystem impact, and no first-party eventing framework is planned.

If you followed that proposal, this page maps each capability it described to the Excalibur API that
provides it, and says plainly where Excalibur does not provide one, so you can tell at a glance what
exists today and what it is called.

## Before You Start

- **.NET 10.0**
- Familiarity with [getting started](../getting-started/index.md) and [transports](../transports/choosing-a-transport.md)

---

## The Proposed API

The ASP.NET Core proposal outlined an API style like this:

```csharp  title="Proposed ASP.NET Core Eventing Framework (dotnet/aspnetcore#53219)"
var builder = Host.CreateApplicationBuilder();

builder.Services.AddEventQueues(queues => {
    queues.AddAzureStorageEventQueue("orders");
    queues.AddTimerEventQueue("cron", "*/5 * * * *");
});

var app = builder.Build();

app.UseRouting();
app.UseExceptionHandler();

var orders = app.WithEventQueue("orders");
orders.MapEvent("order-received", (Order order, ILogger<Program> logger) =>
{
    // Handler logic
});

var cron = app.WithEventQueue("cron");
cron.MapEvent((TimerInfo timer) =>
{
    // Cron handler logic
});

app.Run();
```

---

## Excalibur Equivalent

The proposal's example reads from an Azure Storage queue. Excalibur has no Azure Storage Queues
transport that sends or receives (see [the note below](#azure-storage-queues-and-event-hubs)), so this
example uses an Azure Service Bus queue, which it does receive from.

```csharp title="Excalibur.Dispatch"
var builder = Host.CreateApplicationBuilder();

// Azure Service Bus - fluent builder
builder.Services.AddAzureServiceBusTransport("orders", sb =>
{
    sb.ConnectionString(builder.Configuration.GetConnectionString("ServiceBus")!)
      .MapEntity<OrderReceived>("orders");
});

// Deliver what the transport receives to your handlers. Registering a transport
// does not do this by itself.
builder.Services.AddTransportInboundPump("orders");

// Cron timer - scheduled message generation with typed routing
public struct ScheduledJobTimer : ICronTimerMarker { }
builder.Services.AddCronTimerTransport<ScheduledJobTimer>("*/5 * * * *", options =>
{
    options.TimeZone = TimeZoneInfo.Utc;
    options.PreventOverlap = true;
});

// Register handlers and configure routing
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Route outgoing messages to the correct transport
    dispatch.UseRouting(routing =>
    {
        routing.Transport
            .Route<OrderReceived>().To("orders")
            .Default("orders");
    });
});

var app = builder.Build();
app.Run();

// Define your message type
public record OrderReceived(string OrderId) : IDispatchAction;

// Strongly-typed handler for queue messages
public sealed class OrderReceivedHandler : IActionHandler<OrderReceived>
{
    private readonly ILogger<OrderReceivedHandler> _logger;

    public OrderReceivedHandler(ILogger<OrderReceivedHandler> logger)
        => _logger = logger;

    public ValueTask HandleAsync(OrderReceived message, IMessageContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Order received: {OrderId}", message.OrderId);
        return ValueTask.CompletedTask;
    }
}

// Strongly-typed handler for timer triggers
public sealed class CronJobHandler : IEventHandler<CronTimerTriggerMessage<ScheduledJobTimer>>
{
    private readonly ILogger<CronJobHandler> _logger;

    public CronJobHandler(ILogger<CronJobHandler> logger)
        => _logger = logger;

    public ValueTask HandleAsync(CronTimerTriggerMessage<ScheduledJobTimer> timer, IMessageContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Timer {Name} fired at {Time}", timer.TimerName, timer.TriggerTimeUtc);
        return ValueTask.CompletedTask;
    }
}
```

The inbound pump is what delivers received messages to handlers. It settles each message after
dispatching it, delivery is at least once, so handlers must be idempotent, and it refuses to start over a
transport that reports no dead-letter destination. See
[Receiving messages: the inbound pump](../transports/index.md#receiving-messages-the-inbound-pump).

### Message Routing

Unlike the ASP.NET proposal's `MapEvent("name", handler)` approach, Excalibur routes messages by type. A received message is deserialized and dispatched through `IDispatcher`, which resolves the matching handler from DI.

For **multi-transport scenarios** (e.g., some messages go to Kafka, others to RabbitMQ), configure routing explicitly with `UseRouting`:

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    dispatch.UseRouting(routing =>
    {
        // Transport routing - which message bus handles each message type?
        routing.Transport
            .Route<OrderCreatedEvent>().To("kafka")
            .Route<PaymentProcessedEvent>().To("rabbitmq")
            .Default("rabbitmq");

        // Endpoint routing - which services receive the message?
        routing.Endpoints
            .Route<OrderCreatedEvent>()
                .To("billing-service", "inventory-service")
                .When(msg => msg.Amount > 1000).AlsoTo("fraud-detection");

        // Fallback for unmatched messages
        routing.Fallback.To("dead-letter-queue");
    });
});
```

Without `UseRouting`, every message is routed to the `"local"` transport: the dispatcher runs its handler in-process and nothing is sent to a broker.

---

## Feature-by-Feature Comparison

### Queue Provider Support

The receiving types are internal; you configure them through the registration method and its options,
and you do not reference them by name.

| Proposed Feature | Excalibur Equivalent | What it provides |
|------------------|----------------------|------------------|
| `AddAzureStorageEventQueue()` | **Not provided as a transport.** `AddAzureStorageQueueTransport()` exists and registers a keyed `QueueClient` only | No sender and no receiver. Use the `QueueClient` yourself, or use Azure Service Bus |
| `AddAzureServiceBusEventQueue()` | `AddAzureServiceBusTransport()` | Send and receive. Sessions (`RequiresSession`), peek-lock receive mode by default, `AutoCompleteMessages`, prefetch, dead-letter queue |
| `AddAwsSqsEventQueue()` | `AddAwsSqsTransport()` | Send and receive. Long polling, FIFO queues, visibility timeout with heartbeat extension, CloudEvents |
| `AddGooglePubSubEventQueue()` | `AddGooglePubSubTransport()` | Send and receive. Streaming pull, ack-deadline management, ordering keys, compression |
| `AddKafkaEventQueue()` | `AddKafkaTransport()` | Send and receive. Consumer groups, offset commits, dead-letter topic. **Delivery is at least once**; see [Kafka](../transports/kafka.md) |
| `AddRabbitMqEventQueue()` | `AddRabbitMQTransport()` | Send and receive. Prefetch, dead-letter exchange, publisher confirms |
| `AddTimerEventQueue()` | `AddCronTimerTransport<TTimer>()` | Cron scheduling, overlap prevention, time zones, typed handlers via `CronTimerTriggerMessage<TTimer>` |

Kafka offers an idempotent producer and a `TransactionalId` option on the producer. Those are
producer-side settings; they do not make handling a received message exactly-once. Treat every transport
on this page as at-least-once and make handlers idempotent.

#### Azure Storage Queues and Event Hubs

- **Azure Storage Queues:** `AddAzureStorageQueueTransport()` registers an Azure `QueueClient` for the
  queue you name. The framework does not send to it or receive from it.
- **Azure Event Hubs:** publish-only in this framework. `AddAzureEventHubsTransport()` sends events;
  there is no receive path.

### Handler Registration & Routing

| Proposed Approach | Excalibur Approach | Notes |
|-------------------|--------------------|-------|
| `MapEvent("name", lambda)` | `IActionHandler<T>` / `IEventHandler<T>` classes | Handlers are classes that implement an interface. **A delegate or minimal-API style registration is not provided** |
| String-based event names | Message types | A message is identified by its .NET type |
| Inline lambdas in Program.cs | Handler classes with constructor injection | No equivalent of the inline lambda |
| `WithEventQueue("orders").MapEvent(...)` | `UseRouting(r => r.Transport.Route<T>().To("kafka"))` | Two tiers: transport routing and endpoint routing |

### Framework Primitives

| Proposed Feature | Excalibur Status | Implementation |
|------------------|------------------|----------------|
| Middleware/Filters | **Provided** | `IDispatchMiddleware` pipeline |
| DI Support | **Provided** | Constructor injection in handlers |
| Serialization APIs | **Provided** | System.Text.Json by default; MemoryPack, MessagePack, Protobuf and Avro as separate `Excalibur.Dispatch.Serialization.*` packages. MessagePack and Avro are not available under Native AOT |
| Host Lifecycle | **Provided** | `ITransportAdapterLifecycle.StartAsync` / `StopAsync` |

---

## Community Requests

The GitHub issue received community feedback requesting features beyond the initial proposal. Here is where Excalibur stands on each.

### Outbox Pattern (46 upvotes)

> *"With outbox feature, please."*

**Provided**, across three places:

- `Excalibur.Dispatch.Abstractions` declares the contracts (`IOutboxStore`, `IOutboxPublisher`, `IOutboxWriter`), and `Excalibur.Dispatch` provides `OutboxStagingMiddleware`
- `Excalibur.Outbox` runs the background delivery
- `Excalibur.Outbox.*` provides the stores: SQL Server, PostgreSQL, Oracle, MongoDB, Cosmos DB, DynamoDB, Firestore, Redis, Elasticsearch, Marten and in-memory

```csharp
// dotnet add package Excalibur.Dispatch
// dotnet add package Excalibur.Outbox.SqlServer  # or your database provider

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});
services.AddSqlServerOutboxStore(options =>
{
    options.ConnectionString = connectionString;
    options.Processing.DefaultBatchSize = 100;
});
```

Registering a store does not by itself make your business write atomic with the outbox write. Read
[Outbox Pattern](../patterns/outbox.md) for what is and is not transactional before relying on it.

### Abstraction Layer Like ILogger (70 upvotes)

> *"Introduce a common abstraction layer that can be used by third party tools, much like the `ILogger` abstraction."*

**Provided.** The contracts live in `Excalibur.Dispatch.Abstractions` and `Excalibur.Dispatch.Transport.Abstractions`:

- `ITransportAdapter`, `ITransportSender`, `ITransportReceiver`, `ITransportSubscriber` - transport abstractions
- `IActionHandler<T>` / `IEventHandler<T>` - handler abstractions
- `IDispatcher` - dispatch abstraction
- `IMessageContext` - context abstraction

### Database-Backed Queues with SKIP LOCKED

> *"Support for database-backed queues with SKIP LOCKED in postgres."*

**Not provided.** There is no database queue transport: you cannot register a SQL Server or PostgreSQL
table as a queue that handlers consume from.

What exists is narrower. The outbox stores (`Excalibur.Outbox.SqlServer`, `Excalibur.Outbox.Postgres`,
`Excalibur.Outbox.Oracle`) and some saga and workflow stores claim their own rows with `SKIP LOCKED`
(`READPAST` on SQL Server) so that several instances can process one table concurrently. That is an
implementation detail of those stores, not a queue you can publish arbitrary messages to.

### Lightweight Handlers

> *"Don't force all existing handlers to use custom interfaces."*

**Not provided as requested.** A handler implements a framework interface. The interface has one method:

```csharp
public interface IActionHandler<in TAction>
    where TAction : IDispatchAction
{
    ValueTask HandleAsync(TAction action, IMessageContext context, CancellationToken cancellationToken);
}
```

### Source Generator Support (48 upvotes)

> *"I expect that this implementation will at least in part leverage source generation similar to how https://github.com/martinothamar/Mediator and https://github.com/JasperFx/wolverine do it."*

**Provided.** `Excalibur.Dispatch.SourceGenerators` ships with the `Excalibur.Dispatch` package and includes, among others:

- `HandlerRegistrySourceGenerator` and `HandlerInvokerSourceGenerator` - handler discovery and invocation
- `MessageTypeSourceGenerator` - message type registration
- `ServiceRegistrationSourceGenerator` - DI registrations
- `JsonSerializationSourceGenerator` - System.Text.Json serialization metadata

```csharp
// Generated registrations cover handlers the generator can see at compile time.
builder.Services.AddDispatch(dispatch => dispatch.AddHandlersFromAssembly(typeof(Program).Assembly));
```

Generated and explicit compiled invocation registrations serve managed and Native AOT execution; the
dispatch invocation path has no expression-compilation fallback. Assembly-scanning registration remains
available for managed hosts, and analyzer [DISP007](../diagnostics/DISP007.md) warns when a trimmed project
uses it. Other metadata-dependent paths still require preservation annotations. The projects under
`samples/10-aot` set `PublishAot`; publish and execute the selected application to verify its dependencies
and configured paths.

### Schema Registry Support (3 upvotes)

> *"Integration with schema registries for message validation."*

**Provided for Kafka** with Confluent Schema Registry, in the Kafka transport package:

```csharp
services.AddConfluentSchemaRegistry(options =>
{
    options.Url = "http://localhost:8081";
    options.Schema.AutoRegisterSchemas = true;
    options.Schema.DefaultCompatibility = CompatibilityMode.Backward;
});
```

### Health Checks

**Provided.** `ITransportHealthChecker` is implemented by the Kafka, RabbitMQ, Azure Service Bus, Azure
Event Hubs, AWS SQS, SNS and EventBridge, Google Pub/Sub, gRPC, cron timer and in-memory transport
adapters, and plugs into ASP.NET Core Health Checks:

```csharp
builder.Services.AddHealthChecks()
    .AddTransportHealthChecks();

app.MapHealthChecks("/health");
```

### Observability (Metrics/Tracing)

**Provided** through the `Excalibur.Dispatch.Observability` package, which supplies `AddDispatchMetrics()`
and the `Excalibur.Dispatch` activity source:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(b => b.AddSource("Excalibur.Dispatch"))
    .WithMetrics(b => b.AddDispatchMetrics());
```

---

## Why the Proposal Was Closed

The ASP.NET Core team closed the issue as "not planned" after community feedback raised concerns:

- *"Why not support existing OSS tools...instead of building from scratch?"* (83 upvotes)
- Concerns about complexity reminiscent of WCF
- Questions about supporting existing libraries (MediatR, Wolverine, MassTransit)
- Source generator chaining limitations

Excalibur is one of those existing open-source tools, not a replacement for the proposal. It takes its
own positions on the same questions: handlers are typed classes, the pipeline is explicit middleware, and
source generation is used so that the default paths work under Native AOT.

---

## What Receiving Looks Like Per Transport

Each transport below has a pull receiver and, where the broker pushes, a subscriber. Register the
transport, then call `AddTransportInboundPump(name)` to deliver received messages to handlers. The pump
needs the transport to have a dead-letter destination: Azure Service Bus always has one; SQS, Pub/Sub,
Kafka and RabbitMQ have one when you configure a dead-letter queue, policy, topic or exchange.

| Transport | Receiving features you can configure |
|-----------|--------------------------------------|
| Azure Service Bus | Sessions, peek-lock or receive-and-delete, auto-complete, prefetch, max concurrent calls |
| AWS SQS | Long polling (`WaitTimeSeconds`), FIFO queues with deduplication and message groups, visibility timeout and heartbeat, message attributes, CloudEvents, batch receive |
| Google Pub/Sub | Streaming pull, ack-deadline management, ordering keys, Gzip and Snappy compression |
| Kafka | Consumer groups, offset commits, partition assignment, dead-letter topic, Confluent Schema Registry |
| RabbitMQ | Prefetch, dead-letter exchange, publisher confirms on the sending side |

Azure Storage Queues and Azure Event Hubs are absent from this table because the framework does not
receive from either.

---

## Where Each Proposed Capability Lives

| Aspect | Proposed API | Excalibur |
|--------|--------------|-----------|
| **Queue Consumers** | Proposed only | Receive paths for Azure Service Bus, AWS SQS, Google Pub/Sub, Kafka and RabbitMQ (`Excalibur.Dispatch.Transport.*`), delivered to handlers by `AddTransportInboundPump`. No Azure Storage Queues transport |
| **Timer/Cron** | Proposed only | `AddCronTimerTransport<TTimer>()` with typed `CronTimerTriggerMessage<TTimer>` handlers |
| **Handlers** | Delegates mapped by string event name | Classes implementing `IActionHandler<T>` or `IEventHandler<T>`, selected by message type. No delegate registration |
| **Pipeline** | Planned | `IDispatchMiddleware` pipeline |
| **Health Checks** | Planned | `ITransportHealthChecker` with `AddTransportHealthChecks()` |
| **Observability** | Planned | OpenTelemetry tracing and metrics (`Excalibur.Dispatch.Observability`) |
| **Source Generators** | Community requested | `Excalibur.Dispatch.SourceGenerators`, shipped with `Excalibur.Dispatch` |
| **Schema Registry** | Community requested | Confluent Schema Registry for Kafka |
| **Outbox Pattern** | Community requested | Contracts in `Excalibur.Dispatch.Abstractions`, stores in `Excalibur.Outbox.*` |
| **Database Queues** | Community requested | Not provided. Outbox, saga and workflow stores claim their own rows with `SKIP LOCKED`; there is no database queue transport |
| **AOT Support** | Mentioned | Source generators cover the default paths and the framework publishes and runs under Native AOT. Reflection-based fallbacks remain for non-AOT hosts |

---

## Migration Path

If you were waiting for the ASP.NET Core Eventing Framework, here's how to adopt Excalibur:

### 1. Install Packages

```bash
# Core messaging (required)
dotnet add package Excalibur.Dispatch

# Add transport packages as needed (choose your provider)
dotnet add package Excalibur.Dispatch.Transport.AzureServiceBus  # Azure Service Bus; Event Hubs (publish-only)
dotnet add package Excalibur.Dispatch.Transport.AwsSqs           # AWS SQS
dotnet add package Excalibur.Dispatch.Transport.GooglePubSub     # Google Pub/Sub
dotnet add package Excalibur.Dispatch.Transport.Kafka            # Apache Kafka
dotnet add package Excalibur.Dispatch.Transport.RabbitMQ         # RabbitMQ

# For outbox pattern (optional)
dotnet add package Excalibur.Outbox.SqlServer   # or Postgres, MongoDB, etc.

# For OpenTelemetry metrics and tracing (optional)
dotnet add package Excalibur.Dispatch.Observability
```

:::note Azure Transport Package

`Excalibur.Dispatch.Transport.AzureServiceBus` contains the Azure Service Bus transport (send and
receive), the Azure Event Hubs transport (publish-only: there is no receive path) and
`AddAzureStorageQueueTransport()`, which registers a `QueueClient` and neither sends nor receives.
:::

### 2. Configure Transports

```csharp
builder.Services.AddAzureServiceBusTransport("orders", sb =>
{
    sb.ConnectionString(builder.Configuration.GetConnectionString("ServiceBus")!)
      .MapEntity<OrderCreated>("orders-queue");
});

// Deliver received messages to handlers
builder.Services.AddTransportInboundPump("orders");

// Register the dispatcher with handler discovery
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Optional: configure routing for multi-transport scenarios
    dispatch.UseRouting(routing =>
    {
        routing.Transport
            .Route<OrderCreated>().To("orders")
            .Default("orders");
    });
});
```

### 3. Create Handlers

```csharp
// Define your message type
public record MyMessage(string Content) : IDispatchAction;

// Implement the handler
public sealed class MyHandler : IActionHandler<MyMessage>
{
    public ValueTask HandleAsync(MyMessage message, IMessageContext context, CancellationToken cancellationToken)
    {
        // Your logic here
        return ValueTask.CompletedTask;
    }
}
```

### 4. Add Observability (Optional)

```csharp
builder.Services.AddHealthChecks().AddTransportHealthChecks();
builder.Services.AddOpenTelemetry()
    .WithTracing(b => b.AddSource("Excalibur.Dispatch"))
    .WithMetrics(b => b.AddDispatchMetrics());
```

### 5. Add Outbox Pattern (Optional)

```csharp
// Requires: dotnet add package Excalibur.Outbox.SqlServer
builder.Services.AddSqlServerOutboxStore(options =>
{
    options.ConnectionString = connectionString;
    options.Processing.DefaultBatchSize = 100;
});
```

---

## Package Architecture

Excalibur is organized into focused package families:

| Package Family | Responsibility |
|----------------|---------------|
| `Excalibur.Dispatch.*` | Messaging: dispatching, pipelines, handlers, middleware, transports |
| `Excalibur.Domain` | Domain modeling: aggregates, entities, value objects |
| `Excalibur.EventSourcing.*` | Event stores, snapshots, repositories |
| `Excalibur.Outbox.*` | Outbox stores and background delivery |
| `Excalibur.Saga.*` | Workflows: sagas, process managers |

**Start with `Excalibur.Dispatch`:**
- Message dispatching (alternative to MediatR)
- Scheduled jobs with cron expressions
- Pipeline middleware

**Add more packages as needed:**
- `Excalibur.Dispatch.Transport.*` for a broker
- `Excalibur.Outbox.*` for the outbox pattern
- `Excalibur.Domain` for domain-driven design patterns
- `Excalibur.EventSourcing` for event sourcing with aggregates
- `Excalibur.Saga` for multi-step workflows

---

## See Also

- [Transports Overview](../transports/index.md) -- All supported transports
- [Cron Timer Transport](../transports/cron-timer.md) -- Scheduled message triggering
- [Outbox Pattern](../patterns/outbox.md) -- Reliable message publishing
- [Middleware](../middleware/index.md) -- Pipeline behaviors
- [Health Checks](../observability/health-checks.md) -- Transport monitoring
