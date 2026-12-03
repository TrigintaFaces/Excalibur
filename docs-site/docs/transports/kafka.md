---
sidebar_position: 3
title: Kafka Transport
description: Apache Kafka transport for partitioned event streaming
---

# Kafka Transport
Apache Kafka transport for partitioned event streaming with configurable ordering and delivery guarantees.

## Before You Start

- **.NET 10.0**
- A running Apache Kafka cluster (or Docker: `docker run -p 9092:9092 confluentinc/cp-kafka`)
- Familiarity with [transport concepts](./index.md) and [choosing a transport](./choosing-a-transport.md)

## Installation
```bash
dotnet add package Excalibur.Dispatch.Transport.Kafka
```

:::tip One-Line Setup with Metapackage

For the fastest setup, use the **`Excalibur.Dispatch.Kafka`** experience metapackage. It bundles the Kafka transport with Polly resilience and OpenTelemetry observability in a single call:

```bash
dotnet add package Excalibur.Dispatch.Kafka
```

```csharp
services.AddDispatchKafka(kafka =>
{
    kafka.BootstrapServers("localhost:9092")
         .ConfigureConsumer(c => c.GroupId("order-service"));
});
```

`AddDispatchKafka` calls `AddDispatch` internally and configures `UseKafka`, `UseResilience`, and `UseObservability`. Pass an optional second parameter (`Action<IDispatchBuilder>`) for additional pipeline configuration. See [Package Guide](../package-guide.md#experience-metapackages) for details.

Note: `AddKafkaTransport` and `UseKafka` carry no trimming or AOT annotation. Enabling the schema registry
(`UseSchemaRegistry`, `UseConfluentSchemaRegistry`, `AddConfluentFormat`) does, because its serializers use
reflection-based JSON. `AddDispatchKafka` is annotated because, without `configureDispatch`, it scans the
entry assembly for handlers. The package does not declare `IsAotCompatible`: Confluent.Kafka 2.14.0 ships no
trimming metadata, so the toolchain cannot vouch for it.
:::

## Taking the broker address from a named connection string

Set `ConnectionStringName` instead of the address when the broker is provisioned for you and its
address arrives as a connection string. A .NET Aspire app host that adds a Kafka resource and
references your project writes `ConnectionStrings__messaging` into it, and this reads it:

```csharp
services.AddKafkaTransport("kafka", kafka => kafka.BootstrapServers("localhost:9092"));

// KafkaOptions is registered as named options under the transport name, so set it the standard
// way. Order does not matter: the name is resolved in a PostConfigure, which runs after every
// Configure delegate whoever registered it.
services.Configure<KafkaOptions>("kafka", options => options.ConnectionStringName = "messaging");
```

Three things to know about it:

- **The name wins.** If you set both, the resolved value replaces `BootstrapServers`. It has to:
  `BootstrapServers` defaults to `localhost:9092`, so there is no way to tell a value you chose from
  the default, and preferring the property would silently ignore your name on every default host.
- **A name that resolves to nothing is refused at startup.** You get an error naming the connection
  and the transport, not a transport quietly pointed at `localhost:9092` — which is the failure that
  looks like it is working.
- **Configuration is only required if you use this.** Registering the transport without a connection
  name needs no `IConfiguration`.

The same option exists on the RabbitMQ, Azure Service Bus and Azure Event Hubs transports, with the
same three rules. On RabbitMQ the resolved URI is still subject to every check a hand-written one
gets, including the refusal of default `guest` credentials.

## Quick Start

### Using the Dispatch Builder (Recommended)
```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    dispatch.UseKafka(kafka =>
    {
        kafka.BootstrapServers("localhost:9092")
             .RequireTls(false) // local broker has no TLS listener -- see Security below
             .ConfigureConsumer(consumer => consumer.GroupId("order-service"))
             .MapTopic<OrderCreatedEvent>("dispatch.events");
    });
});
```

### Receiving: the inbound pump

Registering the transport does not, by itself, deliver received records to your handlers. Add the
inbound pump for the transport name, and a dead-letter destination; the pump refuses to start without one,
because a record that fails for good would otherwise be lost:

```csharp
services.AddKafkaDeadLetterQueue("kafka", dlq => { /* dead-letter topic settings */ });
services.AddInMemoryInboxStore(); // Kafka counts no deliveries; the inbox keeps the attempt count
services.AddTransportInboundPump("kafka", consumer =>
{
    consumer.MaxConcurrentMessages = 4;   // records sharing a key still run one at a time
    consumer.MaxDeliveryAttempts = 5;     // then the record is dead-lettered
});
```

The pump receives through the transport's pull receiver, dispatches each record through the normal
pipeline, and settles it: a handled record is acknowledged; an unknown type, an undecodable payload or a
validation or authorization refusal is dead-lettered at once; any other failure is retried after a backoff
(1 s, doubling, capped at 60 s) and dead-lettered at the attempt limit. Delivery is at least once, so
handlers must be idempotent. Kafka keeps no delivery count, so the pump reads the attempt count from the
inbox store (the retry count the inbox records each time an attempt fails), and it refuses to start when no
inbox store is registered: register one (`AddInMemoryInboxStore`, or a durable store so the count survives
a restart). When a rebalance revokes a partition, handlers working
on its records are cancelled and their records are not settled. Only the receiver commits offsets, and only
up to the lowest offset still owed.

A `Reject` with no dead-letter destination is refused by the receiver and redelivered by the subscriber; a
rejected record is never committed past without a copy.

### Receiving directly: the subscriber

`ITransportSubscriber` is the direct-use API: it calls your handler on the consumer's poll loop, one record at a
time. The consumer does not poll while a handler runs, and a consumer that does not poll within
`MaxPollIntervalMs` (default 300 000 ms) is removed from its group, after which its partitions' records run on
another member. So each handler invocation gets a budget of 90% of `MaxPollIntervalMs`: its cancellation token
is cancelled when the budget runs out, and a handler that outlives it is treated as lost even if it returns an
acknowledgement. Its record is not committed; it is sought back at once and redelivered, so it may run twice. Each
overrun is logged (event 22955) and counted on `dispatch.transport.messages.handler_budget_exceeded`.

Handlers on the subscriber must finish inside `MaxPollIntervalMs`. For handlers that can run longer, use the
inbound pump, which runs handlers off the poll loop.

### Standalone Registration
```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("localhost:9092")
         .ConfigureConsumer(consumer => consumer.GroupId("order-service"))
         .MapTopic<OrderCreatedEvent>("dispatch.events");
});
```

Kafka registers a keyed `IMessageBus` named `kafka`:
```csharp
var bus = serviceProvider.GetRequiredKeyedService<IMessageBus>("kafka");
```

## Configuration

### Fluent Builder Configuration

:::tip Start simple

For most applications, the Quick Start above is all you need. The fluent builder below is for production tuning (acknowledgment levels, compression, partitioning strategy).
:::

Configure producer, consumer, CloudEvents, and topic settings using the fluent builder:

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("broker1:9093,broker2:9093")
         .UseSecurityProtocol(SecurityProtocol.SaslSsl)
         .ConfigureProducer(producer =>
         {
             producer.ClientId("dispatch-producer")
                     .Acks(KafkaAckLevel.All)
                     .CompressionType(KafkaCompressionType.Snappy)
                     .EnableIdempotence(true);
         })
         .ConfigureConsumer(consumer =>
         {
             consumer.GroupId("order-service")
                     .AutoOffsetReset(KafkaOffsetReset.Latest);
         })
         .ConfigureCloudEvents(ce =>
         {
             ce.PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId;
             ce.Producer.AcknowledgmentLevel = KafkaAckLevel.All;
             ce.Producer.EnableIdempotentProducer = true;
         })
         .MapTopic<OrderCreatedEvent>("dispatch.events");
});
```

### Security

The transport refuses to build any Kafka client -- producer, consumer, admin, or dead-letter client --
whose security protocol would carry credentials and message payloads in the clear. This is the default:
a deployment that configures nothing does not silently connect in plaintext, it fails where it is wired.

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("broker:9093")
         .UseSecurityProtocol(SecurityProtocol.SaslSsl);
});
```

| Setting | Default | Effect |
|---------|---------|--------|
| `UseSecurityProtocol(protocol)` | unset | The protocol every client for this transport connects with. |
| `RequireTls(bool)` | `true` | When set, a protocol that does not carry TLS is refused at client construction. |

`SecurityProtocol.Ssl` and `SecurityProtocol.SaslSsl` carry TLS; `Plaintext` and `SaslPlaintext` do not.
An unset protocol is plaintext at the wire and is treated as such.

#### Connecting to a broker without TLS

A local broker or a test container usually has no TLS listener. Turn the requirement off explicitly:

```csharp
kafka.BootstrapServers("localhost:9092").RequireTls(false);
```

:::warning
`RequireTls(false)` permits credentials and message payloads to travel in the clear. Use it for local
brokers and test fixtures, never for anything holding real data.
:::

#### Setting the protocol twice

The protocol has two spellings: `UseSecurityProtocol(...)` and the raw `security.protocol` key in
`AdditionalConfig`. Setting both to different values is **refused**, not resolved -- neither wins,
because a silent winner between two spellings of a security control is how an intended TLS posture
becomes a plaintext connection. Set one or the other. An unrecognized raw value is refused for the
same reason.

Credentials and certificate paths continue to travel through the raw configuration keys
(`sasl.username`, `sasl.password`, `ssl.ca.location`, ...):

```csharp
kafka.BootstrapServers("broker:9093")
     .UseSecurityProtocol(SecurityProtocol.SaslSsl)
     .ConfigureProducer(producer => producer
         .WithConfig("sasl.mechanism", "PLAIN")
         .WithConfig("sasl.username", username)
         .WithConfig("sasl.password", password));
```

### Consumer Options
Configure the underlying Kafka client via `KafkaOptions`:

```csharp
services.Configure<KafkaOptions>(options =>
{
    options.BootstrapServers = "broker1:9092,broker2:9092";
    options.ConsumerGroup = "order-service";
    options.Topic = "dispatch.events";

    options.Consumer.EnableAutoCommit = false;
    options.Consumer.AutoCommitIntervalMs = 5000;
    options.Consumer.SessionTimeoutMs = 30000;
    options.Consumer.MaxPollIntervalMs = 300000;
    options.Consumer.AutoOffsetReset = "latest";

    options.AdditionalConfig["client.rack"] = "us-east-1";

    // Consumer tuning (batching, offset management, partition assignment)
    options.Consumer.PartitionAssignmentStrategy =
        Confluent.Kafka.PartitionAssignmentStrategy.CooperativeSticky;
});
```

#### Partition Assignment Strategy

The consumer's partition assignment strategy is configurable via `options.Consumer.PartitionAssignmentStrategy` (type `Confluent.Kafka.PartitionAssignmentStrategy?`). It defaults to `CooperativeSticky`, which performs incremental rebalances so partitions that are not being reassigned keep consuming during a rebalance. The consumer commits offsets for partitions as they are revoked, so a cooperative rebalance does not lose committed progress. Set the value to `null` to defer to the broker/client default. This setting is ignored when the KIP-848 `consumer` group protocol is used, where assignment is performed server-side.

### CloudEvents by default

Every record the Kafka message bus publishes is a binary-mode CloudEvent under the CloudEvents Kafka
protocol binding, with no registration: the serialized payload is the record value and the required
attributes are headers — `ce_specversion` (`1.0`), `ce_id` (the message id), `ce_type` (the declared
`[MessageName]`, or the CLR type's full name when none is declared), `ce_source` (the topic) and `ce_time`.
Any CloudEvents-aware consumer can type and deduplicate these records, and this framework's own Kafka
receiver decodes them. The path uses no reflection.

To publish the plain record instead (key, payload and an optional `traceparent` header), opt out for the
named transport:

```csharp
services.Configure<KafkaOptions>("kafka", options => options.PublishCloudEventAttributes = false);
```

Registering CloudEvents for Kafka (below) replaces the default with the full envelope mapping in structured
or binary mode.

### CloudEvents Options
Configure CloudEvents via `ConfigureCloudEvents()` on the transport builder for delivery guarantees, partitioning, and topic creation:

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("localhost:9092")
         .ConfigureCloudEvents(ce =>
         {
             ce.DefaultTopic = "dispatch.events";
             ce.PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId;
             ce.Producer.AcknowledgmentLevel = KafkaAckLevel.All;
             ce.Producer.EnableIdempotentProducer = true;
             ce.Producer.EnableTransactions = true;
             ce.Producer.TransactionalId = "dispatch-orders";
             ce.AutoCreateTopics = true;
             ce.DefaultPartitionCount = 3;
             ce.DefaultReplicationFactor = 2;
         });
});
```

Alternatively, use the standalone extension method:

:::note Trimming and Native AOT
The CloudEvents mapper bundled with this transport serializes the message payload with
reflection-based JSON, so these registrations carry `[RequiresUnreferencedCode]` and
`[RequiresDynamicCode]`. A host that trims or publishes ahead of time gets a warning at the
call. To compose without the requirement, register your own `ICloudEventEncoder<TOutbound>`
backed by a source-generated serializer.
:::

```csharp
// Choose how CloudEvent payloads are serialized. This is required once, and the transport
// registration below reports it at startup if you leave it out.
//   - with a source-generated context: reflection-free, and safe to trim or publish ahead-of-time
//   - AddCloudEvents() with no argument: the reflective path, annotated so your build warns you
services.AddDispatch(dispatch => dispatch.AddCloudEvents(MyPayloadContext.Default));
services.AddCloudEventsForKafka(options =>
{
    options.PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId;
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.All;
});
```

### Transactions (Exactly-Once)
Enable transactional publishing for exactly-once semantics:

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("localhost:9092")
         .ConfigureProducer(producer =>
         {
             producer.Acks(KafkaAckLevel.All)
                     .EnableIdempotence(true)
                     .EnableTransactions("orders-producer");
         });
});
```

## Topic Resolution
Dispatch uses `KafkaOptions.Topic` when set; otherwise it falls back to
`KafkaCloudEventOptions.DefaultTopic`. Set one of them explicitly to avoid runtime
errors.

## Health Checks
When using transport adapters, register aggregate health checks (for message bus-only usage, implement a custom check around the Kafka client):

```csharp
services.AddHealthChecks()
    .AddTransportHealthChecks();
```

## Observability
```csharp
services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing.AddSource("Excalibur.Dispatch");
        // Spans for produce/consume operations
    })
    .WithMetrics(metrics =>
    {
        metrics.AddDispatchMetrics();
        // Metrics for produced/consumed counts and latency
    });
```

## Confluent Schema Registry Integration

Add schema validation, evolution, and Confluent wire format interoperability with `UseConfluentSchemaRegistry()`:

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport("events", kafka =>
{
    kafka.BootstrapServers("localhost:9092")
         .UseConfluentSchemaRegistry(registry =>
         {
             registry.SchemaRegistryUrl("http://localhost:8081")
                     .AutoRegisterSchemas(true)
                     .CacheSchemas(true);
         })
         .MapTopic<OrderCreated>("orders-topic");
});
```

Users who don't call `UseConfluentSchemaRegistry()` are unaffected -- standard JSON serialization is used.

See **[Kafka Schema Registry](./kafka-schema-registry.md)** for the full reference: builder API, subject naming strategies, compatibility modes, SSL/mTLS auth, wire format details, producer/consumer flows, and error handling.

## Production Checklist
- [ ] Set `KafkaCloudEventOptions.Producer.AcknowledgmentLevel` to `All` for durability
- [ ] Enable idempotent producer for exactly-once workflows
- [ ] Configure `TransactionalId` when `EnableTransactions` is true
- [ ] Set a default topic and partitioning strategy
- [ ] Evaluate compression using actual payload size, CPU cost and completed throughput
- [ ] Configure Schema Registry with `UseConfluentSchemaRegistry()` for Confluent interop
- [ ] Set appropriate `CompatibilityMode` for schema evolution
- [ ] Disable `AutoRegisterSchemas` in production (explicit schema management)
- [ ] Configure SSL/TLS for Schema Registry in production environments
- [ ] Set `UseSecurityProtocol()` to `Ssl` or `SaslSsl`, and leave `RequireTls` on

## Next Steps
- [RabbitMQ Transport](rabbitmq.md) -- Flexible routing patterns
- [Multi-Transport Routing](multi-transport.md) -- Combine Kafka with other transports

## See Also

- [Choosing a Transport](./choosing-a-transport.md) -- Compare Kafka against other transports to find the best fit
- [Message Mapping](./message-mapping.md) -- Configure how message types map to Kafka topics
- [Multi-Transport Routing](./multi-transport.md) -- Route different message types across Kafka and other transports
- [Metrics Reference](../observability/metrics-reference.md) -- Dispatch metrics for produce/consume throughput and latency
