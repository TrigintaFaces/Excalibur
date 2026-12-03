# MultiProviderQueueProcessor

Demonstrates consuming messages from multiple cloud providers with event sourcing and projections.

## Purpose

This sample shows a production-style setup combining:
- Multiple message transport providers (Azure Service Bus, Kafka, RabbitMQ, AWS SQS, Google Pub/Sub)
- SQL Server event store for persistence
- Elasticsearch projections for read models
- Domain-driven design patterns

## What This Sample Demonstrates

- **Multi-Provider Transport** Consuming from multiple cloud message brokers via single entry points
- **Event Sourcing** - Using SQL Server as the event store
- **Projections** - Updating Elasticsearch read models
- **Handler Discovery** - Automatic handler registration via assembly scanning
- **Configuration** - Environment-based provider setup with conditional registration

## Prerequisites

- SQL Server (for event store)
- Elasticsearch (for projections)
- One or more message brokers (Azure Service Bus, Kafka, RabbitMQ, AWS SQS, Google Pub/Sub)

## Configuration

Create `appsettings.json` with your infrastructure settings:

```json
{
  "ConnectionStrings": {
    "EventStore": "Server=localhost;Database=Dispatch_Events;Trusted_Connection=True;TrustServerCertificate=True"
  },
  "ElasticSearch": {
    "Url": "http://localhost:9200"
  },
  "CloudMessaging": {
    "Providers": {
      "azure-servicebus": {
        "ConnectionString": "Endpoint=sb://...",
        "QueueName": "dispatch-events",
        "MaxConcurrentCalls": 10,
        "PrefetchCount": 20
      },
      "kafka": {
        "BootstrapServers": "localhost:9092",
        "GroupId": "processor-group",
        "Topic": "events"
      },
      "rabbitmq": {
        "ConnectionString": "amqp://dispatch:dispatch@localhost:5672",
        "QueueName": "dispatch-events",
        "PrefetchCount": 10
      },
      "aws-sqs": {
        "QueueUrl": "https://sqs.us-east-1.amazonaws.com/...",
        "MaxNumberOfMessages": 10,
        "WaitTimeSeconds": 20,
        "VisibilityTimeout": 30
      },
      "google-pubsub": {
        "ProjectId": "my-gcp-project",
        "TopicId": "dispatch-events",
        "SubscriptionId": "dispatch-processor"
      }
    }
  }
}
```

The broker these samples run against is plaintext, so the registration calls `RequireTls(false)`.
The transport otherwise refuses an unencrypted connection; a real deployment uses an `amqps://`
connection string and leaves that alone.

Each provider is conditionally registered -- only providers with non-empty connection strings are activated.

## Provisioning SQL Server

Create a fresh database matching `ConnectionStrings:EventStore` before starting the processor.
Startup logs provisioning instructions; it does not create or upgrade SQL tables.
From the repository root, run SQLCMD against that database (supply authentication appropriate to
your server, for example `SQLCMDPASSWORD` with `-U` for SQL authentication):

```bash
cd src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts
sqlcmd -S localhost -d Dispatch_Events -E -b -i ../../../../samples/02-messaging-transports/MultiProviderQueueProcessor/sql/create-schema.sql
```

The command above uses integrated authentication. The working directory matters: SQLCMD resolves
`:r` includes there. The driver imports [canonical scripts](../../../src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/)
001–004 and 006 with the SQL SET options required by their indexes. Its CREATE statements require a fresh schema;
they are not rerunnable and do not upgrade an older schema. Script 005 is a per-projection template and is omitted because
this sample uses Elasticsearch projections. If you configure SQL projections, provision their named
tables with `SqlServerProjectionSchema.CreateTableScript(configuredTableName)`.

The sample does not use an outbox. Adding one requires its package's complete provisioning script;
event-store provisioning alone does not create outbox tables.

## Running the Sample

Start SQL Server, Elasticsearch and the configured brokers using your infrastructure deployment.
This sample does not include a Docker Compose file. Provision SQL as described above, then run
from the repository root:

```bash
dotnet run --project samples/02-messaging-transports/MultiProviderQueueProcessor -p:BuildExamplesAndTests=true
```

This is a long-running processor; stop it with Ctrl+C. Schema provisioning and a successful build
do not establish transport delivery guarantees or NativeAOT compatibility.

## Project Structure

```
MultiProviderQueueProcessor/
├── MultiProviderQueueProcessor.csproj
├── Program.cs                      # Main configuration
├── appsettings.json                # Provider configuration
├── Domain/
│   └── Order.cs                    # Aggregate root
├── Events/
│   └── OrderEvents.cs              # Domain events
├── Handlers/
│   └── OrderHandlers.cs            # Event handlers
├── Infrastructure/
│   ├── DatabaseInitializer.cs      # SQL guidance and Elasticsearch setup
│   └── OrderRepository.cs          # Event-sourced repository
└── Projections/
    ├── IOrderProjectionUpdater.cs        # Projection interface
    └── ElasticOrderProjectionUpdater.cs  # Read model updates
```

## Architecture

```
┌─────────────────┐    ┌─────────────────┐    ┌─────────────────┐
│ Azure Service   │    │     Kafka       │    │    RabbitMQ     │
│      Bus        │    │                 │    │                 │
└────────┬────────┘    └────────┬────────┘    └────────┬────────┘
         │                      │                      │
         └──────────────────────┼──────────────────────┘
                                │
               ┌────────────────┼────────────────┐
               │                │                │
      ┌────────┴────────┐      │       ┌────────┴────────┐
      │    AWS SQS      │      │       │  Google Pub/Sub │
      └────────┬────────┘      │       └────────┬────────┘
               │               │                │
               └───────────────┼────────────────┘
                               │
                   ┌───────────▼───────────┐
                   │   Dispatch Pipeline   │
                   │  (Handler Discovery)  │
                   └───────────┬───────────┘
                               │
        ┌──────────────────────┼──────────────────────┐
        │                      │                      │
┌───────▼─────────┐   ┌───────▼─────────┐   ┌───────▼─────────┐
│  Event Store    │   │   Projections   │   │  Domain Logic   │
│  (SQL Server)   │   │ (Elasticsearch) │   │   (Handlers)    │
└─────────────────┘   └─────────────────┘   └─────────────────┘
```

## Key Configuration

### Dispatch and Handler Setup

```csharp
builder.Services.AddDispatch(dispatch =>
{
    _ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});
```

### Transport Setup (Single Entry Points)

Each transport is registered directly on `IServiceCollection` using its dedicated `AddXxxTransport()` extension method with a fluent builder API:

```csharp
// Azure Service Bus
builder.Services.AddAzureServiceBusTransport("azure-servicebus", asb =>
{
    _ = asb.ConnectionString(azureConnectionString)
        .ConfigureProcessor(processor =>
        {
            processor.MaxConcurrentCalls = 10;
            processor.PrefetchCount = 20;
        })
        .MapEntity<object>(azureConfig["QueueName"] ?? "dispatch-events");
});

// Kafka
builder.Services.AddKafkaTransport("kafka", kafka =>
{
    _ = kafka.BootstrapServers(kafkaServers)
        .ConfigureConsumer(consumer =>
        {
            _ = consumer.GroupId("processor-group");
        })
        .MapTopic<object>("events");
});

// RabbitMQ
builder.Services.AddRabbitMQTransport("rabbitmq", rmq =>
{
    _ = rmq.ConnectionString(rabbitConnectionString)
        .ConfigureQueue(queue =>
        {
            _ = queue.Name("dispatch-events")
                .PrefetchCount(10);
        });
});

// AWS SQS
builder.Services.AddAwsSqsTransport("aws-sqs", sqs =>
{
    _ = sqs.ConfigureQueue(queue =>
        {
            _ = queue.ReceiveWaitTimeSeconds(20)
                .VisibilityTimeout(TimeSpan.FromSeconds(30));
        })
        .MapQueue<object>(awsQueueUrl);
});

// Google Pub/Sub
builder.Services.AddGooglePubSubTransport("google-pubsub", pubsub =>
{
    _ = pubsub.ProjectId("my-gcp-project")
        .TopicId("dispatch-events")
        .SubscriptionId("dispatch-processor");
});
```

### Event Store Setup

```csharp
builder.Services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es => es.UseSqlServer(sql =>
    {
        sql.ConnectionString(connectionString)
           .EventStoreTable("EventStoreEvents")
           .SnapshotStoreTable("EventStoreSnapshots");
    })));
```

## Related Packages

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Transport.AzureServiceBus` | Azure Service Bus |
| `Excalibur.Dispatch.Transport.Kafka` | Apache Kafka |
| `Excalibur.Dispatch.Transport.RabbitMQ` | RabbitMQ |
| `Excalibur.Dispatch.Transport.AwsSqs` | AWS SQS |
| `Excalibur.Dispatch.Transport.GooglePubSub` | Google Pub/Sub |
| `Excalibur.EventSourcing.SqlServer` | SQL Server event store |
| `Excalibur.Data.ElasticSearch` | Elasticsearch projections |

## Next Steps

- [MultiBusSample](../MultiBusSample/) - Simpler multi-bus example
- [SagaOrchestration](../../04-reliability/SagaOrchestration/) - Distributed transactions

---

*Category: Messaging Transports*


## Projection error persistence resilience

The sample configures `ElasticSearch:ProjectionManagement:RetryPolicy`: three total
single-record attempts and two total bulk attempts, bounded exponential delay and 20% jitter.
`AddElasticSearchProjectionManagement` owns those retries through Polly and disables SDK write
retries for error records. It uses create-only stable IDs and pins a concrete error index per call;
provide `view_index_metadata` privileges and retain records through the retry window.
Mixed bulk responses retry only their failed transient records. Caller cancellation propagates.
This policy does not retry read-model updates or rebuild state overwrites. Configure broker and
handler retries independently by failure class; this error-record budget is not a global message
retry budget. The sample uses the current `ProjectionManagement` section; the older `Projections`
section remains accepted, with explicit `ProjectionManagement` values taking precedence.
