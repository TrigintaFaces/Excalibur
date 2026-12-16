# Kafka Transport Sample

This sample demonstrates how to use `Excalibur.Dispatch.Transport.Kafka` for publishing and consuming messages via Apache Kafka.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), using the version pinned in the repository's `global.json`
- [Docker](https://www.docker.com/products/docker-desktop) (for running Kafka)

## Quick Start

### 1. Start Kafka

```bash
docker-compose up -d
```

The compose file configures `confluentinc/cp-kafka:7.5.0` in KRaft mode (no ZooKeeper required).

### 2. Verify Kafka is Running

Wait for the container to be healthy:
```bash
docker-compose ps
```

You can also check the logs:
```bash
docker-compose logs -f kafka
```

Look for "Kafka Server started" in the output.

### 3. Run the Sample

```bash
dotnet run
```

## What This Sample Demonstrates

### Message Publishing

The sample publishes `SensorReadingEvent` messages to Kafka:

```csharp
var reading = new SensorReadingEvent(
    SensorId: "SENSOR-001",
    Temperature: 22.5,
    Humidity: 45.0,
    Timestamp: DateTimeOffset.UtcNow);

await dispatcher.DispatchAsync(reading, context, cancellationToken: default);
```

### Kafka Configuration

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var bootstrapServers = builder.Configuration["Kafka:BootstrapServers"] ?? "localhost:9092";
builder.Services.AddKafkaTransport("kafka", kafka =>
{
    kafka.BootstrapServers(bootstrapServers)
        // The local compose broker has no TLS listener. Keep TLS required for a production cluster.
        .RequireTls(false)
        .ConfigureProducer(producer =>
        {
            producer.ClientId("dispatch-sensor-producer")
                .Acks(KafkaAckLevel.All)
                .CompressionType(KafkaCompressionType.Snappy);
        })
        .ConfigureConsumer(consumer =>
        {
            consumer.GroupId("dispatch-sensor-consumer");
        })
        .MapTopic<SensorReadingEvent>("sensor-readings");
});

public sealed record SensorReadingEvent(Guid Id) : IDispatchEvent;
```

### Dead-letter publication

The transport, pump, and DLQ manager share the exact name `"kafka"`. The sample also sets
`Configure<KafkaOptions>("kafka", options => options.Topic = "sensor-readings")`, so administrative
reads target `sensor-readings.dead-letter`, and uses the DLQ group `dispatch-sensor-dlq`.
`MapTopic<SensorReadingEvent>` alone does not select this administrative topic. Resolve the manager
with `GetRequiredKeyedService<IDeadLetterQueueManager>("kafka")`. For independent DLQ administration,
register each DLQ and configure its options under its exact name; use different DLQ group IDs for
independent progress on the same broker and topic. Multiple Kafka receive names in one service
provider are not yet isolated; use a separate service provider for each receive endpoint.

The configured Kafka dead-letter queue uses a private, nontransactional producer for rejection copies
and reprocessing. It inherits the matching named Kafka connection/security settings, forces `acks=all`,
and requires a persisted delivery report before settling the source. Business transaction aborts do
not undo those copies. An unconfirmed write leaves the source owed, but a retry may duplicate a copy
whose acknowledgement was lost.

If adapting this sample, a global `IProducer<string, byte[]>` override no longer redirects the default
DLQ writer. Configure broker credentials through Kafka options; business publishing overrides retain
their existing behavior. This does not change the Kafka 2.x NativeAOT dependency limitation.

### Routing Rules

Messages are routed to Kafka based on type:

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    dispatch.UseRouting(routing =>
        routing.Transport.Route<SensorReadingEvent>().To("kafka"));
});
```

### Consumer Groups

Kafka uses consumer groups for message distribution:
- Multiple instances with the same consumer group ID share the workload
- Each partition is consumed by exactly one consumer in the group
- Enables horizontal scaling of message processing

## Project Structure

```
Kafka/
├── Messages/
│   └── SensorReadingEvent.cs     # Event definition
├── Handlers/
│   └── SensorReadingHandler.cs # Message handler
├── Program.cs                     # Application entry point
├── appsettings.json              # Configuration
├── docker-compose.yml            # Kafka container (KRaft mode)
└── README.md                     # This file
```

## Configuration Options

| Setting | Description | Default |
|---------|-------------|---------|
| `Kafka:BootstrapServers` | Kafka broker addresses | `localhost:9092` |

The sample maps `SensorReadingEvent` to `sensor-readings` and sets the consumer group to
`dispatch-sensor-consumer` in `Program.cs`. Change those registrations to choose another topic or group;
the topic and group entries in `appsettings.json` are not bound by this sample. A group identifies
consumers sharing work; the receive subscription uses the explicitly mapped topic.

## Key Concepts

### Partitioning

Kafka partitions topics for parallel processing. Messages with the same key (e.g., SensorId) go to the same partition, ensuring ordered processing per sensor.

### Consumer Groups

Multiple application instances can share message processing:
- Same consumer group ID = workload distributed across instances
- Different consumer group ID = each group gets all messages

### Compression

The sample uses Snappy compression (`KafkaCompressionType.Snappy`). Measure compressed size, CPU cost and completed throughput with the actual payloads.

### Acknowledgments

With `KafkaAckLevel.All`:
- Messages are acknowledged only after all replicas confirm
- Provides strongest durability guarantee
- Acknowledgment latency depends on replication and deployment; measure it with the required durability settings.

## Scaling

Run multiple instances to demonstrate consumer group rebalancing:

```bash
# Terminal 1
dotnet run

# Terminal 2 (in another terminal)
dotnet run
```

Watch the logs to see how partitions are distributed between consumers.

## Cleanup

```bash
docker-compose down -v  # Stop and remove volumes
```

## Troubleshooting

### Connection Refused

Ensure Kafka is running and healthy:
```bash
docker-compose ps
docker-compose logs kafka
```

### Topic Not Found

Enable auto-create topics or create manually:
```bash
docker exec kafka-sample kafka-topics --bootstrap-server localhost:9092 --create --topic sensor-readings --partitions 3 --replication-factor 1
```

### Consumer Not Receiving Messages

Check consumer group status:
```bash
docker exec kafka-sample kafka-consumer-groups --bootstrap-server localhost:9092 --describe --group dispatch-sensor-consumer
```

## Related Samples

- [RabbitMQ](../RabbitMQ/) - RabbitMQ transport
- [MultiBusSample](../MultiBusSample/) - Multiple transports in one application

## Learn More

- [Apache Kafka Documentation](https://kafka.apache.org/documentation/)
- [Confluent Kafka .NET Client](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html)
- [Excalibur.Dispatch.Transport.Kafka Package](../../../src/Dispatch/Excalibur.Dispatch.Transport.Kafka/)
- [CloudEvents Specification](https://cloudevents.io/)
