# Excalibur.Dispatch.Transport.Kafka

Apache Kafka transport implementation for the Excalibur framework, providing partitioned, distributed event streaming with at-least-once delivery and CloudEvents publishing and decoding.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.Dispatch.Kafka` | Starter | + Resilience (Polly) + Observability |

> **Tip:** If you are getting started, install `Excalibur.Dispatch.Kafka` instead of this package directly. It includes production-ready defaults.

## Overview

This package provides Apache Kafka integration for Excalibur.Dispatch, enabling:

- **Partitioned Messaging**: Distributed streaming with partitioning and consumer groups
- **At-Least-Once Delivery**: A received message can be delivered more than once, so handlers must be idempotent. The idempotent producer and the transactional id are producer-side settings; they do not make handling a received message exactly-once
- **CloudEvents Support**: Standards-compliant structured event formatting on outbound messages. Inbound messages are decoded automatically. On the send path, registering the bundled encoder is annotated for trimming and ahead-of-time builds (it serializes payloads with reflection-based JSON); supply your own `ICloudEventEncoder<TOutbound>` over a source-generated serializer to avoid the requirement. Inbound decoding is trim-safe and ahead-of-time-safe, attaches the decoded event to the message rather than replacing it, and delivers every message in the batch — a malformed one arrives carrying a decode error instead of a decoded event, never dropped.
- **Flexible Partitioning**: Multiple strategies including correlation ID, tenant ID, and round-robin
- **Compression**: Multiple algorithms (Snappy, LZ4, ZSTD, GZIP)
- **TLS Security**: Secure connections with SSL/SASL authentication

This package does not declare NativeAOT compatibility. With the pinned Confluent.Kafka 2.14.0 dependency,
a strict publish of the shared-consumer probe reports IL2091 in `Internal.Util.Marshal.PtrToStructure<T>`
and IL2067 in `Impl.Librdkafka.SetDelegates` for missing interop metadata annotations. Source-generated
payload serialization does not remove those dependency requirements. The managed receive path and the
native publish gate are validated separately.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Transport.Kafka
```

## Quick Start

Register the transport with the fluent builder. This is the primary entry point: it wires the
producer, consumer, subscriber and transport adapter, and populates `KafkaOptions` and
`KafkaCloudEventOptions` from what you configure here.

```csharp
using Confluent.Kafka;

services.AddDispatch(dispatch =>
{
    dispatch.UseKafka(kafka =>
    {
        kafka.BootstrapServers("kafka.example.com:9093")
             .UseSecurityProtocol(SecurityProtocol.SaslSsl)
             .ConfigureConsumer(consumer => consumer.GroupId("my-consumer-group"))
             .ConfigureProducer(producer => producer.Acks(KafkaAckLevel.All))
             .MapTopic<OrderCreated>("orders-events");
    });
});
```

Without the dispatch builder, register the transport directly:

```csharp
using Confluent.Kafka;
using Excalibur.Dispatch;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddKafkaTransport(kafka =>
{
    kafka.BootstrapServers("kafka.example.com:9093")
         .UseSecurityProtocol(SecurityProtocol.SaslSsl)
         .ConfigureConsumer(consumer => consumer.GroupId("my-consumer-group"))
         .MapTopic<OrderCreated>("orders-events");
});

public sealed record OrderCreated(Guid Id) : IDispatchEvent;
```

Pass a name to identify the transport configuration:

```csharp
services.AddKafkaTransport("analytics", kafka =>
{
    kafka.BootstrapServers("analytics-cluster:9093")
         .UseSecurityProtocol(SecurityProtocol.SaslSsl)
         .MapTopic<MetricEvent>("metrics-events");
});
```

> **TLS is required by default.** `KafkaOptions.RequireTls` defaults to `true`, and building a
> client against a broker whose effective security protocol is not `Ssl` or `SaslSsl` throws
> `TransportSecurityException` rather than connecting in the clear. For a local broker, opt out
> explicitly with `kafka.RequireTls(false)` on the builder, or `options.RequireTls = false` on
> `KafkaOptions`. See [Security Best Practices](#security-best-practices).

## Receive lifecycle

Receive topics come from `MapTopic<T>()` and the named `KafkaOptions.Topic` setting.
The consumer group identifies group membership; it is not a topic fallback. Configure
at least one topic before receiving or subscribing. Each received message's `Source`
identifies its actual Kafka topic.

The receiver and subscriber for each transport name share one consumer and its offset progress.
Different names have independent receive sessions, subscriptions, and settlement authority.
If both run, they compete for records; they do not each receive a copy. Stopping or disposing
the subscriber drains its own work without closing the consumer used by the receiver.
Service-provider disposal drains entered receive operations and subscriptions before closing
the consumer created by the framework. It does not wait for acknowledgements of every message
already returned to a receiver caller; unsettled messages remain eligible for broker redelivery.

If you register your own native consumer, the framework drains its receive operations without
calling `Close()` on that supplied handle. DI still disposes results of your service factories;
preconstructed singleton instances remain caller-owned. Your native consumer's graceful close
behavior is your responsibility.

The first registered transport uses the unkeyed `IConsumer<string, byte[]>` service for
compatibility. Later transports use that service keyed by their exact, case-sensitive name.
Register native overrides in those slots. Within one provider, a native handle can belong to
only one transport name; resolving a second name with the same handle fails before it receives.
Topic and receive-limit settings are captured before an application-supplied native factory runs.

Subscription cancellation lets an active handler finish its decision. Explicit asynchronous
disposal also signals cancellation to active handler and dead-letter work, then waits for them
to finish. This requires cooperative cancellation: a handler that ignores its token can delay
disposal. Call disposal from outside the active handler. A handler that needs to stop its
subscription should cancel the subscription token instead of awaiting its own disposal.

`GetService(typeof(IConsumer<string, byte[]>))` exposes the native client for interoperability.
Native subscription, polling, offset and lifetime calls bypass the framework's progress and
ownership rules; do not interleave them with framework receiving.

## Dead-letter inspection and replay

Kafka DLQ reads and statistics preserve records for later inspection on the same manager. Each
read returns fresh message/body copies; editing or dropping one returned list does not change the
retained snapshot. Statistics sample the bounded local inventory and are not a complete broker count.

`ReprocessOptions.RemoveFromDlq = false` publishes while retaining the source record. With `true`,
removal requires a receipt issued by the current manager and partition assignment. Keep the returned
metadata when cloning a message. Constructed, imported or stale messages can still be published, but
unconfirmed removal produces one `ReprocessFailure`: the destination copy may exist, and retrying can
publish a duplicate. The same partial outcome applies to a successfully published record behind an
earlier unresolved record in its partition. Results are classified after the batch's prefix commit;
reordered input can therefore succeed when the complete prefix is confirmed before return.

Each explicit reprocess call is a new publication request, even for a previously used receipt.
Internal commit recovery does not publish again. Failed, filtered, unselected, retained and malformed
records prevent a later success from committing past them. Different partitions can progress independently.

`KafkaDeadLetterOptions` bounds retained content with `MaxTrackedRecords` (10,000), `MaxRetainedBytes`
(64 MiB), and `MaxRetainedRecordBytes` (4 MiB). Accounting includes fixed record/header charges,
UTF-16 string content and byte arrays; it is not an exact process-heap, native-buffer or caller-owned
DTO limit. Existing snapshots remain readable at capacity. An oversized record is refused without
committing it; raise the configured limit before constructing a new manager, or explicitly purge it.
The record limit must be at least 1,024 bytes and fit within the aggregate budget.

Holding snapshots does not maintain Kafka group membership. After a commit failure, the next read
can retry only the previously earned prefix. If that fails or the assignment changed, the manager
retires its old assignment before rejoining from broker-confirmed offsets. A retirement timeout or
native poll error leaves recovery pending; retry the read on the same manager. `ConsumeTimeout` must
be positive and fit in 32-bit milliseconds, and bounds each retirement-drain attempt.

Explicit purge accepts raw records with usable source coordinates, including malformed or oversized
records, and advances this DLQ consumer group's offsets. A decode failure without usable coordinates
requires retiring the assignment before further progress. Purge does not physically delete the Kafka
topic's records. It streams batches until an empty poll or cancellation, so it is not an atomic
fixed-horizon clear when producers continue to append.

Register `AddKafkaDeadLetterQueue("kafka", ...)` with the exact, case-sensitive transport name.
Each keyed manager owns a private reader and writer and captures the matching named `KafkaOptions`,
`KafkaCloudEventOptions`, and `KafkaDeadLetterOptions` before constructing either native client.
Set `Configure<KafkaOptions>("kafka", options => options.Topic = "orders")` to select
`orders.dead-letter` for administration; `MapTopic<T>` alone does not select that topic.
Resolve the manager with `GetRequiredKeyedService<IDeadLetterQueueManager>("kafka")`.
Use distinct DLQ consumer group IDs for independent progress on the same broker and topic.

**Named-options migration:** named DLQ callbacks now affect only the matching named options.
Move unnamed configuration to that name. The no-name overload retains unnamed options under the
service key `"default"` for direct administration. An inbound transport literally named `"default"`
requires the explicit named overload; it refuses a framework legacy unnamed manager before receiving.
Framework registration preserves an existing custom manager for the exact key. Later custom
registrations follow normal DI precedence and remain a trusted boundary.

The DLQ writer uses a private, nontransactional producer for both dead-letter copies and
reprocessing. It inherits its manager's `KafkaOptions` connection/security settings and
`KafkaCloudEventOptions` producer settings, then forces `acks=all`, delivery reports with persistence
status, and background polling. It removes the inherited transaction ID and accepts only a
`PersistenceStatus.Persisted` result. Business transaction aborts therefore do not undo these copies.
Unconfirmed results, native failures and cancellation leave the source unsettled; an unknown
acknowledgement can still mean a copy exists, so retries can duplicate it.

**Migration:** a globally registered `IProducer<string, byte[]>` no longer supplies the default DLQ
writer. Configure its broker and credentials through the matching named Kafka options. Business-bus producer
overrides retain their existing behavior. An internally supplied producer remains borrowed and trusted:
it must provide reliable acknowledgements and must not return a delivery subject to an open
transaction. `Persisted` alone cannot prove an external transaction committed. The wrapper disposes its
private native producer once; this is not an in-flight operation drain guarantee.

For poison records, a permanent size refusal triggers a body-less tombstone. Only the
tombstone's own permanent size refusal permits deliberate discard. Missing topics, ACL failures and
unconfirmed tombstone writes keep the source owed. The NativeAOT dependency limitation above is unchanged.

## Configuration

The fluent builder above is the supported way to configure the transport. `services.Configure<T>`
is available for settings the builder does not expose, and for binding from `IConfiguration`.
The examples below configure the default transport name, `"kafka"`; substitute the exact name used
in your `AddKafkaTransport` registration when configuring another transport.

> **Ordering matters.** `AddKafkaTransport` registers its own `KafkaOptions` configuration
> delegate, which sets `BootstrapServers`, `SecurityProtocol`, `RequireTls` and the consumer
> settings. Options delegates run in registration order, so a `services.Configure<KafkaOptions>`
> call must come **after** `AddKafkaTransport` for those properties to survive.

### Connection Options

#### Basic Configuration

```csharp
using Confluent.Kafka;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "localhost:9092";
    options.Topic = "my-events";
    options.ConsumerGroup = "my-consumer-group";
    options.GroupProtocol = GroupProtocol.Consumer;

    // A plaintext local broker is refused unless TLS is waived explicitly.
    options.RequireTls = false;
});
```

#### Multiple Brokers

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "broker1:9092,broker2:9092,broker3:9092";
    options.Topic = "my-events";
    options.ConsumerGroup = "my-consumer-group";
});
```

#### Environment Variables

Configure via environment variables for containerized deployments:

```bash
KAFKA__BOOTSTRAPSERVERS=broker1:9093,broker2:9093
KAFKA__TOPIC=my-events
KAFKA__CONSUMERGROUP=my-consumer-group
KAFKA__CONSUMER__MAXBATCHSIZE=100
```

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.Configure<KafkaOptions>("kafka", builder.Configuration.GetSection("Kafka"));
```

### Authentication

#### SASL/PLAIN (Username/Password)

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "kafka.example.com:9093";
    options.AdditionalConfig["security.protocol"] = "SASL_SSL";
    options.AdditionalConfig["sasl.mechanism"] = "PLAIN";
    options.AdditionalConfig["sasl.username"] = "your-api-key";
    options.AdditionalConfig["sasl.password"] = "your-api-secret";
});
```

#### SASL/SCRAM (Recommended for Production)

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "kafka.example.com:9093";
    options.AdditionalConfig["security.protocol"] = "SASL_SSL";
    options.AdditionalConfig["sasl.mechanism"] = "SCRAM-SHA-512";
    options.AdditionalConfig["sasl.username"] = "your-username";
    options.AdditionalConfig["sasl.password"] = "your-password";
});
```

#### TLS/SSL Only (No SASL)

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "kafka.example.com:9093";
    options.AdditionalConfig["security.protocol"] = "SSL";
    options.AdditionalConfig["ssl.ca.location"] = "/path/to/ca.crt";
    options.AdditionalConfig["ssl.certificate.location"] = "/path/to/client.crt";
    options.AdditionalConfig["ssl.key.location"] = "/path/to/client.key";
    options.AdditionalConfig["ssl.key.password"] = "key-password";
});
```

#### AWS MSK with IAM Authentication

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "b-1.mycluster.abc123.kafka.us-east-1.amazonaws.com:9098";
    options.AdditionalConfig["security.protocol"] = "SASL_SSL";
    options.AdditionalConfig["sasl.mechanism"] = "AWS_MSK_IAM";
    options.AdditionalConfig["sasl.jaas.config"] =
        "software.amazon.msk.auth.iam.IAMLoginModule required;";
});
```

### Message Configuration

#### Consumer Settings

```csharp
using Confluent.Kafka;
using Excalibur.Dispatch.Delivery.BatchProcessing;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    // Connection
    options.BootstrapServers = "localhost:9092";
    options.Topic = "my-events";
    options.ConsumerGroup = "my-consumer-group";

    // Offset management
    options.Consumer.EnableAutoCommit = false;       // Manual commits (recommended)
    options.Consumer.AutoCommitIntervalMs = 5000;    // If auto-commit is enabled
    options.Consumer.AutoOffsetReset = "latest";     // "earliest", "latest", or "none"

    // Batching
    options.Consumer.MaxBatchSize = 100;             // Messages per batch
    options.Consumer.MaxBatchWaitMs = 1000;          // Max wait for batch (ms)

    // Performance
    options.Consumer.QueuedMinMessages = 1000;       // Prefetch per partition
    options.Consumer.MaxConcurrentCommits = 10;      // Concurrent offset commits

    // Session management
    options.Consumer.SessionTimeoutMs = 30000;       // Consumer session timeout
    options.Consumer.MaxPollIntervalMs = 300000;     // Max time between polls

    // Partition handling
    options.Consumer.EnablePartitionEof = false;     // EOF detection
    options.Consumer.PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky;

    // Payload guard
    options.Consumer.MaxPayloadBytes = 4 * 1024 * 1024;

    // Security
    options.RequireTls = true;                       // Refuse a non-TLS broker connection
});
```

#### Producer Settings

Broker/consumer settings live on `KafkaOptions`; CloudEvent publishing settings
(acknowledgment, compression, partitioning) live on `KafkaCloudEventOptions` and its
nested `Producer` object.

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.BootstrapServers = "kafka.example.com:9093";
    options.ConsumerGroup = "my-consumer-group";
});
```

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    // Partitioning
    options.PartitioningStrategy = KafkaPartitioningStrategy.RoundRobin;

    // Producer publishing settings
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.All;      // All, Leader, or None
    options.Producer.CompressionType = KafkaCompressionType.Snappy;
});
```

#### CloudEvents Configuration

```csharp
using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    // Topic settings
    options.DefaultTopic = "cloud-events";
    options.DefaultPartitionCount = 3;
    options.DefaultReplicationFactor = 3;
    options.AutoCreateTopics = false;

    // Partitioning strategy
    options.PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId;

    // Producer idempotence (producer-side only; delivery to handlers is at least once)
    options.Producer.EnableIdempotentProducer = true;
    options.Producer.EnableTransactions = false;
    options.Producer.TransactionalId = null;

    // Acknowledgment
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.All;

    // Message size
    options.Producer.MaxMessageSizeBytes = 1048576;     // 1 MB

    // Compression
    options.Producer.EnableCompression = true;
    options.Producer.CompressionType = KafkaCompressionType.Snappy;
    options.Producer.CompressionThreshold = 1024;       // Compress messages > 1 KB

    // Retry settings
    options.Producer.RetrySettings = new KafkaRetryOptions
    {
        MaxRetryAttempts = 3,
        RetryDelay = TimeSpan.FromMilliseconds(100),
        MaxRetryDelay = TimeSpan.FromSeconds(30),
        UseExponentialBackoff = true,
        BackoffMultiplier = 2.0,
        UseJitter = true
    };
});
```

### Partitioning Strategies

| Strategy | Use Case |
|----------|----------|
| `CorrelationId` | Order preservation per correlation |
| `TenantId` | Multi-tenant isolation |
| `UserId` | User-scoped ordering |
| `Source` | Source-based routing |
| `Type` | Event type-based routing |
| `EventId` | Unique event distribution |
| `RoundRobin` | Even distribution |
| `Custom` | Custom partition key from extensions |

The default is `CorrelationId`.

### Compression Types

| Type | Characteristics |
|------|-----------------|
| `None` | Sends uncompressed payloads |
| `Gzip` | Gzip compression |
| `Snappy` | Snappy compression |
| `Lz4` | LZ4 compression |
| `Zstd` | Zstandard compression |

Measure CPU use, payload size, and throughput with your messages before selecting a compression algorithm.

### Retry Policies

```csharp
using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    options.Producer.RetrySettings = new KafkaRetryOptions
    {
        MaxRetryAttempts = 3,                         // Retry attempts
        RetryDelay = TimeSpan.FromMilliseconds(100),  // Initial delay
        MaxRetryDelay = TimeSpan.FromSeconds(30),     // Maximum delay
        UseExponentialBackoff = true,                 // Exponential backoff
        BackoffMultiplier = 2.0,                      // Backoff factor
        UseJitter = true                              // Add randomization
    };
});
```

## Health Checks

The package ships a broker-connectivity probe. Register it on the standard health checks builder;
it reuses the producer already registered by `AddKafkaTransport`, so there is nothing further to
configure.

```csharp
services.AddHealthChecks()
    .AddKafkaTransportHealthCheck();
```

Override the name, failure status, or tags:

```csharp
using Microsoft.Extensions.Diagnostics.HealthChecks;

services.AddHealthChecks()
    .AddKafkaTransportHealthCheck(
        name: "kafka-transport",
        failureStatus: HealthStatus.Degraded,
        tags: ["ready", "messaging"]);
```

The check reports unhealthy when no producer has been established, and otherwise probes broker
metadata. Register the transport before the health check so that a producer exists to probe.

## Production Considerations

### Scaling

#### Partition Strategy

- **Partitions = Parallelism**: More partitions allow more concurrent consumers
- **Consumer Group Size**: Max consumers = number of partitions
- **Partition Key**: Choose keys that distribute load evenly

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
// Partitioning configuration example
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    options.DefaultPartitionCount = 12;          // More partitions for parallelism
    options.DefaultReplicationFactor = 3;        // High availability
    options.PartitioningStrategy = KafkaPartitioningStrategy.RoundRobin;
});
```

#### Consumer Scaling

- Each partition can have only ONE consumer per consumer group
- Scale consumers up to partition count
- Use multiple consumer groups for different processing needs

### Performance Tuning

#### Batch and Prefetch Configuration Examples

These settings are illustrations, not measured throughput recommendations. Evaluate completed processing, memory use and recovery under the application's ordering requirements before changing batch or prefetch sizes.

```csharp
using Excalibur.Dispatch.Channels;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.Consumer.MaxBatchSize = 500;          // Larger batches
    options.Consumer.MaxBatchWaitMs = 50;         // Batch wait setting
    options.Consumer.QueuedMinMessages = 5000;    // More prefetch
});
```

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.Leader;  // Weaker acknowledgment requirement
    options.Producer.EnableCompression = true;
    options.Producer.CompressionType = KafkaCompressionType.Lz4;  // Measure with representative payloads
    options.Producer.EnableIdempotentProducer = false;            // Does not request producer idempotence
});
```

The producer example above weakens delivery guarantees. It is not a behavior-preserving optimization or a recommendation to disable idempotence. Keep the acknowledgment, idempotency and transaction settings required by the application when measuring performance.

#### Consumer Timing Configuration Example

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.Consumer.MaxBatchSize = 1;            // One record per batch
    options.Consumer.MaxBatchWaitMs = 0;          // No batching delay
    options.Consumer.SessionTimeoutMs = 10000;    // Session timeout setting
    options.Consumer.MaxPollIntervalMs = 60000;   // Maximum allowed poll interval
});
```

These values do not establish an end-to-end latency bound. Ensure poll and session settings accommodate the actual processing duration and recovery behavior.

#### Transaction-Related Configuration

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    options.Producer.EnableIdempotentProducer = true;    // Idempotent writes
    options.Producer.EnableTransactions = true;          // Enable producer transactions
    options.Producer.TransactionalId = "my-service-txn"; // Unique transaction ID
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.All;
});
```

```csharp
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    options.Consumer.EnableAutoCommit = false;    // Manual offset commits
});
```

Configuration alone does not establish exactly-once application effects. Verify how the actual processing path coordinates produced records, consumed offsets and external side effects, including crash recovery. Disabling automatic commits does not itself commit offsets atomically with application work.

### Monitoring and Alerting

Key Kafka metrics to monitor:

| Metric | Description | Alert Threshold |
|--------|-------------|-----------------|
| Consumer Lag | Messages behind latest offset | > 10,000 |
| Under-Replicated Partitions | Partitions with insufficient replicas | > 0 |
| Request Rate | Requests per second | Baseline deviation |
| Network Throughput | Bytes in/out per second | Approaching network limit |
| Disk Usage | Broker disk utilization | > 80% |
| ISR Shrink Rate | In-sync replica changes | > 0 (investigate) |

### Security Best Practices

1. **Use TLS** for all connections in production
2. **Use SASL/SCRAM** instead of PLAIN for authentication
3. **Enable ACLs** to restrict topic access per client
4. **Rotate credentials** regularly
5. **Use separate credentials** per service/environment
6. **Enable audit logging** for compliance

### Cost Optimization (Cloud Providers)

1. **Right-size partitions**: More partitions = higher cost
2. **Set retention policies**: Don't retain data longer than needed
3. **Evaluate compression** using actual payload size, CPU cost and network/storage charges
4. **Use tiered storage**: Move cold data to cheaper storage (Confluent Cloud)
5. **Monitor throughput**: Pay for what you use

## Troubleshooting

### Common Issues

#### Connection Refused

```
Confluent.Kafka.KafkaException: Local: Broker transport failure
```

**Solutions:**
- Verify bootstrap servers are correct and reachable
- Check firewall allows port 9092 (or 9093 for TLS)
- Verify Kafka broker is running: `kafka-broker-api-versions --bootstrap-server localhost:9092`
- Check DNS resolution for broker hostnames

#### Authentication Failed

```
Confluent.Kafka.KafkaException: SASL authentication failed
```

**Solutions:**
- Verify username/password are correct
- Check SASL mechanism matches broker configuration
- Ensure security protocol is correct (SASL_SSL vs SASL_PLAINTEXT)
- Verify SSL certificates if using TLS

#### Consumer Group Rebalancing

```
Confluent.Kafka.KafkaException: Group coordinator not available
```

**Solutions:**
- Increase `SessionTimeoutMs` for slow-processing consumers
- Reduce `MaxPollIntervalMs` if processing takes too long
- Check broker logs for coordinator issues
- Verify consumer group ID is unique per application instance

#### Message Too Large

```
Confluent.Kafka.KafkaException: Message size too large
```

**Solutions:**
- Increase `message.max.bytes` on broker
- Increase `max.request.size` on producer
- Enable compression to reduce message size
- Split large messages into smaller chunks

#### Offset Out of Range

```
Confluent.Kafka.KafkaException: Offset out of range
```

**Solutions:**
- Set appropriate `AutoOffsetReset` policy
- Check topic retention settings
- Verify consumer group hasn't been idle too long
- Reset consumer group offsets if needed

### Logging Configuration

Enable detailed logging for troubleshooting:

```json
{
  "Logging": {
    "LogLevel": {
      "Excalibur.Dispatch.Transport.Kafka": "Debug",
      "Confluent.Kafka": "Warning"
    }
  }
}
```

### Debug Tips

1. **Use Kafka CLI tools**:
   ```bash
   # List topics
   kafka-topics --bootstrap-server localhost:9092 --list

   # Describe consumer group
   kafka-consumer-groups --bootstrap-server localhost:9092 --describe --group my-group

   # View topic messages
   kafka-console-consumer --bootstrap-server localhost:9092 --topic my-topic --from-beginning
   ```

2. **Enable librdkafka debug**:
   ```csharp
   options.AdditionalConfig["debug"] = "broker,topic,msg";
   ```

3. **Check consumer lag**:
   ```bash
   kafka-consumer-groups --bootstrap-server localhost:9092 --describe --group my-group
   ```

4. **Monitor with JMX** or use Kafka UI tools like AKHQ, Conduktor, or Confluent Control Center

5. **Use Docker for local development**:
   ```yaml
   # docker-compose.yml
   services:
     kafka:
       image: confluentinc/cp-kafka:latest
       ports:
         - "9092:9092"
       environment:
         KAFKA_BROKER_ID: 1
         KAFKA_ZOOKEEPER_CONNECT: zookeeper:2181
         KAFKA_ADVERTISED_LISTENERS: PLAINTEXT://localhost:9092
         KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR: 1
   ```

## Complete Configuration Reference

Two options types cover the surface. `KafkaOptions` carries the broker connection, the security
posture and the consumer tuning; `KafkaCloudEventOptions` carries the CloudEvent topic,
partitioning and producer settings.

```csharp
using Confluent.Kafka;
using Excalibur.Dispatch.Delivery.BatchProcessing;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaOptions>("kafka", options =>
{
    // Connection
    options.BootstrapServers = "kafka.example.com:9093";
    options.Topic = "my-events";
    options.ConsumerGroup = "my-consumer-group";
    options.GroupProtocol = GroupProtocol.Consumer;

    // Security posture
    options.SecurityProtocol = SecurityProtocol.SaslSsl;
    options.RequireTls = true;

    // Offset management
    options.Consumer.EnableAutoCommit = false;
    options.Consumer.AutoCommitIntervalMs = 5000;
    options.Consumer.AutoOffsetReset = "latest";

    // Batching
    options.Consumer.MaxBatchSize = 100;
    options.Consumer.MaxBatchWaitMs = 1000;

    // Performance
    options.Consumer.QueuedMinMessages = 1000;
    options.Consumer.MaxConcurrentCommits = 10;

    // Session management
    options.Consumer.SessionTimeoutMs = 30000;
    options.Consumer.MaxPollIntervalMs = 300000;

    // Partitions
    options.Consumer.EnablePartitionEof = false;
    options.Consumer.PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky;

    // Payload guard
    options.Consumer.MaxPayloadBytes = 4 * 1024 * 1024;

    // Additional librdkafka config
    options.AdditionalConfig["socket.keepalive.enable"] = "true";
});
```

```csharp
using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.Configure<KafkaCloudEventOptions>("kafka", options =>
{
    // Topics
    options.DefaultTopic = "cloud-events";
    options.DefaultPartitionCount = 3;
    options.DefaultReplicationFactor = 1;
    options.AutoCreateTopics = false;

    // Partitioning
    options.PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId;

    // Producer idempotence (producer-side only)
    options.Producer.EnableIdempotentProducer = true;
    options.Producer.EnableTransactions = false;
    options.Producer.TransactionalId = null;

    // Message settings
    options.Producer.AcknowledgmentLevel = KafkaAckLevel.All;
    options.Producer.MaxMessageSizeBytes = 1048576;

    // Compression
    options.Producer.EnableCompression = true;
    options.Producer.CompressionType = KafkaCompressionType.Snappy;
    options.Producer.CompressionThreshold = 1024;

    // Retry
    options.Producer.RetrySettings = new KafkaRetryOptions
    {
        MaxRetryAttempts = 3,
        RetryDelay = TimeSpan.FromMilliseconds(100),
        MaxRetryDelay = TimeSpan.FromSeconds(30),
        UseExponentialBackoff = true,
        BackoffMultiplier = 2.0,
        UseJitter = true
    };
});
```

## See Also

- [Apache Kafka Documentation](https://kafka.apache.org/documentation/)
- [Confluent Kafka .NET Client](https://docs.confluent.io/kafka-clients/dotnet/current/overview.html)
- [CloudEvents Specification](https://cloudevents.io/)

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
