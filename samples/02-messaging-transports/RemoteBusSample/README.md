# Remote Bus Sample (RabbitMQ)

This sample demonstrates how to configure Dispatch with a RabbitMQ transport and the Excalibur outbox/inbox processors for reliable remote messaging.

## Prerequisites

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- [Docker](https://www.docker.com/products/docker-desktop) (for running RabbitMQ)

## Quick Start

### 1. Start RabbitMQ

```bash
docker run -d -p 5672:5672 -p 15672:15672 -e RABBITMQ_DEFAULT_USER=dispatch -e RABBITMQ_DEFAULT_PASS=dispatch rabbitmq:4-management
```

### 2. Verify RabbitMQ is Running

Open the management UI at [http://localhost:15672](http://localhost:15672)
- Username: `dispatch`
- Password: `dispatch`

### 3. Run the Sample

```bash
dotnet run
```

## What This Sample Demonstrates

### RabbitMQ Transport Configuration

The sample uses `AddRabbitMQTransport` with a fluent builder API:

```csharp
builder.Services.AddRabbitMQTransport("rabbitmq", rmq =>
{
    rmq.ConnectionString(connectionString)
        .ConfigureExchange(exchange =>
        {
            exchange.Name("dispatch.remote")
                .Type(RabbitMQExchangeType.Topic)
                .AutoDelete(true);
        })
        .ConfigureCloudEvents(ce =>
        {
            ce.Exchange.Persistence = RabbitMqPersistence.Persistent;
        });
});
```

### Routing Rules

Messages are routed to RabbitMQ using the `UseRouting` fluent API:

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    // JSON is the default -- no serialization config needed
    dispatch.UseRouting(routing =>
        routing.Transport.Route<PingEvent>().To("rabbitmq"));
});
```

### Outbox and Inbox Pattern

The sample uses the outbox and inbox patterns for reliable messaging:

```csharp
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
	outbox.UseInMemory().EnableBackgroundProcessing()));
builder.Services.AddInbox<InMemoryInboxStore>();
// The inbox/outbox processors require an explicit dead-letter decision -- there is no default, so no
// deployment can silently discard a message it failed to deliver. This sample has no durable store to
// dead-letter into, so it chooses discard; a real deployment registers a durable queue instead, for
// example WithSqlServerDeadLetterQueue(...) on the outbox builder.
builder.Services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
builder.Services.AddInboxHostedService();
```

When a retry handler succeeds during shutdown or at the batch deadline, the inbox processor still gives
its completion writes an independent `BatchProcessingTimeout` window. Keep handlers idempotent: a process
crash or storage failure can still require redelivery. See
[cancellation after a retry succeeds](../../../docs-site/docs/patterns/inbox.md#cancellation-after-a-retry-succeeds)
for the completion and shutdown behavior; the existing registration above enables it automatically.

If replacing the in-memory inbox with Redis, stage the message before relying on background retries.
The lease path preserves an already-stored message through acquisition, failure and readmission;
claiming an absent identity alone does not store its payload. See the
[Redis inbox guidance](../../../docs-site/docs/patterns/inbox.md#redis).

### Integration Events

`PingEvent` implements `IIntegrationEvent`, which signals that the event is intended for cross-service communication via a transport like RabbitMQ.

### Command Handlers

`PingCommand` demonstrates in-process command handling that does not route through the transport.

## Project Structure

```
RemoteBusSample/
├── PingCommand.cs           # Command definition (in-process)
├── PingCommandHandler.cs    # Command handler
├── PingEvent.cs             # Integration event (routed to RabbitMQ)
├── PingHandler.cs           # Event handler
├── Program.cs               # Application entry point
├── appsettings.json         # Configuration
└── README.md                # This file
```

## Configuration Options

| Setting | Description | Default |
|---------|-------------|---------|
| `RabbitMq:ConnectionString` | AMQP connection string | `amqp://dispatch:dispatch@localhost:5672/` |

The broker these samples run against is plaintext, so the registration calls `RequireTls(false)`.
The transport otherwise refuses an unencrypted connection; a real deployment uses an `amqps://`
connection string and leaves that alone.

Connection settings can be overridden in `appsettings.json` or via environment variables.

## Cleanup

```bash
docker stop <container-id>
```

## Related Samples

- [RabbitMQ](../RabbitMQ/) - Dedicated RabbitMQ transport sample
- [Kafka](../Kafka/) - Apache Kafka transport
- [MultiBusSample](../MultiBusSample/) - Multiple transports in one application
