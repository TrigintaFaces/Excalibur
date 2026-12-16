---
sidebar_position: 1
title: Transports
description: Configure message transports for Kafka, RabbitMQ, Azure Service Bus, AWS SQS, and Google Pub/Sub.
---

# Transports

Dispatch supports multiple message transports for distributed messaging. You can use a single transport or route messages to different transports based on rules.

## Before You Start

- **.NET 10.0**
- Install the core package plus your transport:
  ```bash
  dotnet add package Excalibur.Dispatch
  dotnet add package Excalibur.Dispatch.Transport.Kafka  # or RabbitMQ, AzureServiceBus, etc.
  ```
- Familiarity with [handlers](../handlers.md) and [pipeline concepts](../pipeline/index.md)

:::tip Not sure which transport to use?

Start with the **[Choosing a Transport](choosing-a-transport.md)** guide for a decision matrix and trade-off comparison across all five production transports.
:::

## Supported Transports

| Transport | Package | Use Case |
|-----------|---------|----------|
| [In-Memory](in-memory.md) | Built-in | Testing, development |
| [Cron Timer](cron-timer.md) | Built-in | Scheduled jobs, background tasks |
| [Kafka](kafka.md) | `Excalibur.Dispatch.Transport.Kafka` | Partitioned event streaming and replay |
| [RabbitMQ](rabbitmq.md) | `Excalibur.Dispatch.Transport.RabbitMQ` | Traditional messaging, routing patterns |
| [Azure Service Bus](azure-service-bus.md) | `Excalibur.Dispatch.Transport.AzureServiceBus` | Azure-native messaging |
| [AWS SQS](aws-sqs.md) | `Excalibur.Dispatch.Transport.AwsSqs` | AWS-native messaging |
| [Google Pub/Sub](google-pubsub.md) | `Excalibur.Dispatch.Transport.GooglePubSub` | GCP-native messaging |
| [gRPC](grpc.md) | `Excalibur.Dispatch.Transport.Grpc` | Service-to-service messaging over gRPC — unary send/receive, server-streaming subscribe, TLS required by default |
| [Apache Pulsar](pulsar.md) | `Excalibur.Dispatch.Transport.Pulsar` | Pulsar messaging — **transport primitives only** (keyed sender/receiver; not yet pipeline-integrated) |
| [MQTT](mqtt.md) | `Excalibur.Dispatch.Transport.Mqtt` | IoT / device messaging — **transport primitives only** (keyed sender/receiver; QoS + shared subscriptions) |
| [IBM MQ](ibm-mq.md) | `Excalibur.Dispatch.Transport.IbmMq` | Enterprise queue messaging — **transport primitives only** (keyed sender/receiver; unit-of-work per message) |

## Quick Start

### Single Transport

Configure transports through the `AddDispatch()` builder using `Use{Transport}()` methods:

```csharp
// Install the transport package
// dotnet add package Excalibur.Dispatch.Transport.RabbitMQ

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Configure transport through the builder (recommended)
    dispatch.UseRabbitMQ(rmq => rmq.HostName("localhost"));
});
```

All five transports follow the same `Use` prefix pattern:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseKafka(kafka => kafka.BootstrapServers("localhost:9092"));
    dispatch.UseRabbitMQ(rmq => rmq.HostName("localhost"));
    dispatch.UseAzureServiceBus(asb => asb.ConnectionString("..."));
    dispatch.UseAwsSqs(sqs => sqs.UseRegion("us-east-1"));
    dispatch.UseGooglePubSub(pubsub => pubsub.ProjectId("my-project"));
});
```

### Multi-Transport Routing

Route different message types to different transports:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Register transports through the builder
    dispatch.UseKafka(kafka => kafka.BootstrapServers("localhost:9092"));
    dispatch.UseRabbitMQ(rmq => rmq.HostName("localhost"));

    dispatch.UseRouting(routing =>
    {
        routing.Transport
            // High-volume events to Kafka
            .Route<OrderCreatedEvent>().To("kafka")
            // Payment events to RabbitMQ
            .Route<PaymentProcessedEvent>().To("rabbitmq")
            // Default transport
            .Default("rabbitmq");
    });
});
```

## Receiving messages: the inbound pump

Registering a transport registers its sender and receiver; it does not deliver received messages to your
handlers. `AddTransportInboundPump(transportName, configure)` does: it receives through the transport's
pull receiver, dispatches each message through the normal pipeline (inbox, validation, authorization,
tenancy), and settles it. Handled messages are acknowledged; a message the inbox reports in flight elsewhere
is requeued, never acknowledged; an unknown type, an undecodable payload or a validation or authorization
refusal is dead-lettered at once; a received message that no handler is registered for is dead-lettered at
once too, unless the endpoint sets `AcknowledgeUnhandledMessages` because it expects message types it does
not handle; other failures are retried after a backoff and dead-lettered at `MaxDeliveryAttempts`. Messages sharing an ordering key run one at a time. The pump refuses to start over a
transport that reports no dead-letter destination. Azure Service Bus always reports one. AWS SQS, Google
Pub/Sub, Kafka, Pulsar, RabbitMQ and IBM MQ report one only when you configure it: a dead-letter queue
(SQS), a dead-letter policy (Pub/Sub), a dead-letter topic (Kafka, Pulsar), a dead-letter exchange
(RabbitMQ) or a backout queue (IBM MQ). MQTT and gRPC never report one, so the pump does not start over
them. Delivery is at least once: handlers must be idempotent.

**Azure Event Hubs is publish-only in this framework today: it produces conformant CloudEvents and has no
receive path.** `AddAzureEventHubsTransport` registers no receiver and no subscriber, so a pump registered
over an Event Hubs transport refuses to start, naming the missing receiver. To consume from an Event Hub,
read it with the Azure SDK or an Azure Functions trigger and dispatch from your own code.

```csharp
services.AddTransportInboundPump("orders", consumer =>
{
    consumer.MaxConcurrentMessages = 8;
    consumer.Tenancy = EndpointTenancy.FromMessage; // the tenant comes from the message's tenantid
});
```

The decoded CloudEvent of a message, when there is one, is placed where `CloudEventMiddleware` reads it.

### Envelope admission before payload restoration

With the standard outer protected receiver, the pump checks CloudEvent decode errors, the registered
message type, and endpoint tenancy before decrypting or deserializing the payload. Structured
CloudEvents still require envelope parsing. Direct receiver calls retain their restoration behavior;
a custom outer receiver decorator may already have restored the body before these checks.

A standard local endpoint can also settle a message with no handler without opening its body, but only
with no router, operative/custom middleware, local retries, upcasting, or dispatch behaviors, and with
the standard dispatcher, local bus, and registry. Its declared type must be sealed or a value type with
exactly one supported action/event/document kind. Base/interface event handlers count as handlers;
nonsealed declarations and uncertain compositions continue through normal deserialization and dispatch.
Inbox and routing pipelines therefore retain their normal body-dependent processing.

Register required handlers before admission. Absence is judged from the live registry at that point,
using registry-owned lookup data kept current by handler registration. A completed registration is
visible to a subsequent admission. Side effects of skipped deserialization, converters, or message
constructors—including registering a handler—are not preserved. Custom serializers must honor the
existing contract of returning an object assignable to the requested type.

The existing `AcknowledgeUnhandledMessages` option still decides whether an unhandled message is
dead-lettered or acknowledged. When early absence is proved, that decision can precede payload
validation: enabling the option can acknowledge an unused malformed or unreadable body. This does not
prove those bytes were valid or authenticated, and it does not mark an inbox record processed.

After valid envelope checks, the selected dispatcher is resolved once in the message's scope, before
payload validation. DI constructors and factories can therefore run earlier. Continuing messages reuse
that dispatcher/scope and retain the receiver's original body, CloudEvent, and restoration markers.
Deferred restoration is serialized per receiver wrapper and counts toward the message's processing
timeout and delivery-lost cancellation; the whole batch need not be restored before a handler starts.
Scope initialization/disposal failures retain retry handling and are not treated as handler absence.

Preparation can overlap an earlier message's handler. Outstanding deliveries and preparation scopes
are bounded by twice `MaxConcurrentMessages`; payload deserialization, fallback protection, handlers,
and settlement keep the configured concurrency limit. Preparation and processing share one timeout
budget, excluding time waiting for a processing turn or permit. Messages with the same ordering key retain
their key through settlement, and successful shutdown waits for their queued successors too.

With `MaxConcurrentMessages = 1`, deliveries enter payload processing and settlement in admitted receive
order, including deliveries without an ordering key. A later delivery can prepare first, but it cannot
deserialize, invoke a handler, or settle before an earlier live admission finishes. This also orders
early envelope refusals. Preparation and decryption themselves need not follow receive order. Shutdown
still waits for ordered settlement; losing a delivery releases its place and buffer capacity without
allowing later work to pass an earlier live delivery. This guarantee is about deliveries admitted by one
pump, not original publication order across retries or redelivery. At greater concurrency, only matching
ordering keys impose an order.

Avoided payload work does not guarantee lower latency for every workload. Accepted traffic and a large
handler registry can cost more; measure your endpoint's message sizes, registry, and concurrency.

### Serverless triggers

On AWS Lambda and Azure Functions the platform receives the messages, so there is no pump. Register an
inbound dispatcher for the endpoint and hand it the trigger's batch; it applies the same dispatch and
settlement rules and tells the trigger what to do with each message:

```csharp
services.AddTransportInboundDispatcher("orders", consumer => consumer.MaxDeliveryAttempts = 5);

// AWS Lambda, SQS trigger (the event source mapping reports batch item failures)
public Task<SQSBatchResponse> Handle(SQSEvent sqsEvent, ILambdaContext context) =>
    _services.GetRequiredKeyedService<ITransportInboundDispatcher>("orders")
        .DispatchAsync(sqsEvent, CancellationToken.None);

// Azure Functions, Service Bus trigger
[Function("Orders")]
public Task Run(
    [ServiceBusTrigger("orders", Connection = "ServiceBus", IsBatched = true, AutoCompleteMessages = false)]
    ServiceBusReceivedMessage[] messages,
    ServiceBusMessageActions actions,
    CancellationToken cancellationToken) =>
    _dispatcher.DispatchAsync(messages, actions, cancellationToken);
```

Messages that share an SQS FIFO group or a Service Bus session are dispatched in order, and once one fails
the rest of that group is handed back without being dispatched.

## Transport Interfaces

Dispatch provides minimal transport interfaces inspired by [Microsoft.Extensions.AI](https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.ai.ichatclient) (`IChatClient`), [Azure.Messaging.ServiceBus](https://learn.microsoft.com/en-us/dotnet/api/azure.messaging.servicebus.servicebusclient) (`ServiceBusClient`), and `HttpClientFactory` (`DelegatingHandler`).

### ITransportSender / ITransportReceiver

Each transport implements two minimal interfaces — 3 methods each plus `GetService()` for raw SDK access:

```csharp
public interface ITransportSender : IAsyncDisposable
{
    string Destination { get; }
    Task<SendResult> SendAsync(TransportMessage message, CancellationToken cancellationToken);
    Task<BatchSendResult> SendBatchAsync(IReadOnlyList<TransportMessage> messages, CancellationToken cancellationToken);
    Task FlushAsync(CancellationToken cancellationToken);
    object? GetService(Type serviceType) => null;
}

public interface ITransportReceiver : IAsyncDisposable
{
    string Source { get; }
    Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken);
    Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken);
    Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken);
    object? GetService(Type serviceType) => null;
}
```

### Settlement: acknowledge and reject

`AcknowledgeAsync` and `RejectAsync` request a settlement for a received message. Normal return means the
provider completed the supported requested operation without reporting failure or refusal through its
available response. Confirmation depends on the transport; completion does not guarantee durable broker
acceptance or prevent future redelivery.

When settlement fails or its outcome is uncertain, converted receivers raise `TransportSettlementException`. Read
`RedeliveryExpectation` on it to decide what to do — `Expected` means the message is expected to arrive again and
your handler's work may run again, so handlers must be idempotent. Treat `Unspecified` the same way: it
means the transport could not determine the outcome, and assuming the work returns is the safe direction.

`requeue` states the outcome you require rather than a hint: `true` asks the broker to deliver the message
again, `false` asks it not to. An implementation must throw on a known failure, explicit refusal, or
unsupported requested disposition; it must not silently substitute a different operation.

`requeue: false` is the **dead-letter** outcome. Where the transport has a dead-letter destination
configured, the message goes there; a receiver never removes a message its dead-letter destination would
have kept. Where none is configured, the message is discarded and the receiver logs a warning naming it.

| Transport | `requeue: false` with a dead-letter destination | without one |
|-----------|------------------------------------------------|-------------|
| Azure Service Bus | Dead-letters to the entity's `$DeadLetterQueue` | (always present) |
| RabbitMQ | Nack without requeue; the broker routes to the queue's dead-letter exchange | Broker discards |
| AWS SQS | Leaves the message; the redrive policy moves it once `maxReceiveCount` is exceeded | Deleted |
| Google Pub/Sub | Nacks; the subscription's dead-letter policy routes it after `maxDeliveryAttempts` | Acknowledged (discarded) |
| IBM MQ | Moves to the configured backout queue | Throws |
| Kafka | With the dead-letter decorator applied (`UseDeadLetterQueue`), writes to the dead-letter topic before committing | Offset committed (skipped) |
| Pulsar | No dead-letter destination is supported by the client | Acknowledged (discarded) |

An SQS or Pub/Sub dead-letter destination is driven by the delivery count, so a rejected message is
redelivered until that count is exceeded; handlers must be idempotent.

:::caution This contract is newly stated and not every transport meets it yet
Catch `TransportSettlementException` where conversion is implemented. Unconverted receivers may expose
native exceptions; catching its base, `InvalidOperationException`, alone does not catch arbitrary broker
SDK failures. Treat other settlement failures as unknown outcomes. Handle caller-owned cancellation
according to each transport's token behavior; an internal timeout does not establish caller cancellation
or broker acceptance.

IBM MQ supports rejection without requeue through a configured backout queue and throws when that
required destination is unavailable. MQTT's rejection behavior depends on its protocol and delivery QoS;
see [MQTT settlement](./mqtt.md). If a dead-letter write succeeds before rejection fails, make that write
idempotent — see
[dead-letter queues](../patterns/dead-letter.md#a-rejection-that-fails-after-the-dead-letter-write).
:::

### Batch results and selective retry

`SendBatchAsync` returns one result per input, in the order the inputs were given: `Results[i]` is the
outcome of `messages[i]`, and `Results.Count` always equals the number of messages you passed. That holds
however the provider actually sent them — including when it splits the batch across several calls to the
broker, or cannot fit every message into one native batch and sends the remainder individually. Results
are never grouped into successes followed by failures.

This is what makes a partial failure recoverable. Resend only the inputs whose result failed:

```csharp
var result = await sender.SendBatchAsync(messages, cancellationToken);

if (!result.IsCompleteSuccess)
{
    var retry = new List<TransportMessage>();
    for (var i = 0; i < messages.Count; i++)
    {
        if (!result.Results[i].IsSuccess && result.Results[i].Error?.IsRetryable == true)
        {
            retry.Add(messages[i]);
        }
    }

    await sender.SendBatchAsync(retry, cancellationToken);
}
```

Without index alignment the only safe recovery would be resending the whole batch, which on an
at-least-once transport duplicates every message that was already delivered.

:::note
`SendResult.MessageId` is not yet a portable way to confirm which input a result belongs to — providers
differ over whether they report the broker's identifier or the message's own `Id`. Use the index, as
above, rather than matching on `MessageId`.
:::

### ITransportSubscriber (Push-Based)

For transports with native push semantics (Kafka consumer groups, RabbitMQ `BasicConsume`, Google Pub/Sub streaming pull), `ITransportSubscriber` provides a push-based alternative to the pull-based `ITransportReceiver`:

```csharp
public interface ITransportSubscriber : IAsyncDisposable
{
    string Source { get; }
    Task SubscribeAsync(
        Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
        CancellationToken cancellationToken);
    object? GetService(Type serviceType) => null;
}

public enum MessageAction { Acknowledge, Reject, Requeue }
```

The handler callback returns a `MessageAction` telling the transport what to do with the message. `DelegatingTransportSubscriber` provides the decorator base class.

| Interface | Pattern | Use When |
|-----------|---------|----------|
| `ITransportReceiver` | Pull | You control the polling loop, batch receive |
| `ITransportSubscriber` | Push | Transport drives delivery, handler reacts |

All 5 transports implement `ITransportSubscriber`:

| Transport | Push Model | SDK API |
|-----------|------------|---------|
| Azure Service Bus | Native push | `ServiceBusProcessor` events |
| RabbitMQ | Native push | `AsyncEventingBasicConsumer` + `BasicConsumeAsync` |
| Google Pub/Sub | Native push | `SubscriberClient.StartAsync()` streaming pull |
| Kafka | Continuous poll | `IConsumer<string,byte[]>.Consume()` in loop |
| AWS SQS | Long poll | `ReceiveMessageAsync` with 20s wait |

**MessageAction settlement** maps to transport-native operations:

| MessageAction | Azure SB | RabbitMQ | Kafka | AWS SQS | Google Pub/Sub |
|---------------|----------|----------|-------|---------|----------------|
| `Acknowledge` | Complete | BasicAck | Commit offset | Delete | Ack |
| `Reject` | Dead-letter | Nack (no requeue) | Commit (DLQ via decorator) | Left for redrive with a DLQ, else delete | Nack with a dead-letter policy, else Ack |
| `Requeue` | Abandon | Nack (requeue) | Seek back | Visibility timeout = 0 | Nack |

**GetService** exposes the underlying subscriber client:

| Transport | Subscriber Returns |
|-----------|-------------------|
| Azure Service Bus | `ServiceBusProcessor` |
| RabbitMQ | `IChannel` |
| Kafka | `IConsumer<string, byte[]>` |
| AWS SQS | `IAmazonSQS` |
| Google Pub/Sub | `SubscriberClient` |

### TransportMessage (Slim)

`TransportMessage` is a slim message type (9 properties). Transport-specific hints flow via the `Properties` dictionary with well-known keys:

```csharp
var message = new TransportMessage
{
    Body = Encoding.UTF8.GetBytes(payload),
    ContentType = "application/json",
    MessageType = "OrderCreated",
    CorrelationId = correlationId,
};

// Transport hints via Properties dictionary
message.Properties[TransportTelemetryConstants.PropertyKeys.OrderingKey] = orderId;
message.Properties[TransportTelemetryConstants.PropertyKeys.PartitionKey] = customerId;
```

### Decorator Pattern

Cross-cutting concerns — telemetry, ordering, deduplication, scheduling, dead-letter routing — are added by
composing a sender or receiver through a builder. You compose them by calling the `Use…` methods below; the
decorator types themselves are an implementation detail and are not part of the public surface.

```csharp
var sender = new TransportSenderBuilder(nativeSender)
    .UseTelemetry("Kafka", meter, activitySource)
    .UseOrdering(msg => msg.Subject)
    .Build();

var receiver = new TransportReceiverBuilder(nativeReceiver)
    .UseTelemetry("Kafka", meter, activitySource)
    .UseDeadLetterQueue("Kafka", (message, reason, ct) => RouteToDlqAsync(message, reason, ct))
    .Build();
```

| Call | Direction | What it adds |
|------|-----------|--------------|
| `UseTelemetry(transportName, meter, activitySource)` | Send | OpenTelemetry metrics and traces around each send |
| `UseTelemetry(transportName, meter, activitySource)` | Receive | OpenTelemetry metrics and traces around each receive |
| `UseOrdering(keySelector)` | Send | Sets the ordering key on each message from the selector |
| `UseDeduplication(idSelector)` | Send | Sets the deduplication id on each message from the selector |
| `UseScheduling(timeSelector)` | Send | Sets a scheduled delivery time on each message from the selector |
| `UseDeadLetterQueue(transportName, handler, meter?)` | Receive | Routes a failed message to your dead-letter handler |

Each returns the builder, so they compose in any order; `Build()` returns an `ITransportSender` or
`ITransportReceiver` you can register or pass on. If you need a decorator of your own, derive from
`DelegatingTransportSender` or `DelegatingTransportReceiver` — both are public — and add it with `Use(...)`.

:::note CloudEvents
**CloudEvents ships as its own package.** Install it alongside the transport you publish through:

```bash
dotnet add package Excalibur.Dispatch.CloudEvents
```

`Excalibur.Dispatch` itself carries no CloudEvents dependency, so a consumer using it as an in-process
mediator pays nothing for an encoding they do not use — neither in deployed size nor in the startup cost
of rooted serialization metadata, which matters most on a serverless or edge instance that pays startup
on every scale-out. Nothing else changes: `UseCloudEvents()` is still one call on the transport's
registration, and the attribute names on the wire are unchanged.

The two directions are not symmetric.

**Inbound decoding is applied for you, on both receive paths.** Each transport's own registration wraps its
pull receiver and, where it registers one, its push subscriber with CloudEvent decoding for that transport's
binding, so there is no call to make and no registration that can be missing. The message body is not
replaced, so code that reads the raw body is unaffected and settlement still addresses the original message.
Read the outcome from the received message:

```csharp
if (message.TryGetCloudEvent(out var cloudEvent))
{
    // Arrived as a well-formed CloudEvent.
}
else if (message.TryGetCloudEventDecodeError(out var error))
{
    // Carried CloudEvents markers but was malformed. It is still delivered; reject or dead-letter it.
}
```

A message for which neither call succeeds is ordinary traffic. If you compose a subscriber yourself, apply
the same decoding with `subscriber.WithCloudEventDecoding(binding)`.

**Outbound has two paths, and which one applies depends on what you send through.**

- *Dispatching through the pipeline:* with no CloudEvents registration, the message bus publishes every
  message as a **binary-mode CloudEvent** under its transport's protocol binding. The serialized payload is
  the body, the message id is the event id (one id, the same one the receiver reads), the message name is the
  type, the destination is the source, and the payload's media type is the data content type
  (`application/octet-stream` when the payload is protected, with the protection marker as the
  `dispatchencryption` extension). No payload serializer and no reflection are involved. Each transport's
  options opt out with `PublishCloudEventAttributes = false`:

  | Message bus | Binding | Attributes | Opt out |
  |---|---|---|---|
  | Kafka (and the Confluent wire format) | Kafka | `ce_` headers, `content-type` | `KafkaOptions` |
  | RabbitMQ | house convention | `ce-` headers, AMQP `content_type` | `RabbitMqOptions` |
  | Azure Service Bus | AMQP 1.0 | `cloudEvents_` application properties, `ContentType` | `AzureServiceBusOptions` |
  | Azure Event Hubs | AMQP 1.0 | `cloudEvents_` properties, `ContentType` | `AzureEventHubsTransportOptions` |
  | Google Pub/Sub | Pub/Sub | `ce-` attributes, `content-type` | `GooglePubSubOptions` |
  | Pulsar | house convention | `ce-` properties, `content-type` | `PulsarOptions` |

  **AWS SQS and SNS do not carry the default envelope.** Neither has a CloudEvents protocol binding, both
  allow ten message attributes, and a traced, correlated publish already carries most of them, so four more
  would make ordinary publishes fail. **EventBridge** is not a CloudEvents binding either: its entries carry
  their own source and detail type. On these, call `AddCloudEventsFor…` to publish CloudEvents.

  **Azure Event Hubs is publish-only in this framework today: it produces conformant CloudEvents and has
  no receive path.** The table above is its whole CloudEvents capability; nothing in this framework reads
  an Event Hub.

  Registering CloudEvents for a transport with `AddCloudEvents(...)` and its `AddCloudEventsFor…` method
  replaces the default with the full envelope-to-CloudEvent mapping on publish, structured or binary,
  through the CloudEvents bridge and that transport's CloudEvent adapter. The adapter encodes only; a
  received CloudEvent is decoded by the transport's receiver.
- *Sending through the keyed `ITransportSender`:* attach the event to the message with
  `message.WithCloudEvent(cloudEvent)`. The keyed sender registered by Kafka, RabbitMQ, Azure Service Bus,
  AWS SQS, Google Pub/Sub, gRPC, IBM MQ and Pulsar publishes it in CloudEvents **structured mode** — the
  event as a JSON document in the body, under the `application/cloudevents+json` content type — and the
  same transport's receiver and subscriber decode it. MQTT uses its own binding when you have called
  `AddCloudEventsForMqtt(...)`, and structured mode otherwise. A message you do not call `WithCloudEvent` on
  is sent unchanged.

The Event Grid sender publishes an attached event as given, every attribute and extension preserved, when
`SchemaMode` is `CloudEvents`; a message without one is published as a CloudEvent built from its own fields.
With `SchemaMode = EventGridSchema` an attached event cannot be expressed, and sending one throws.
:::

### GetService() — Raw SDK Access

Access the underlying transport SDK client for advanced scenarios:

```csharp
// Kafka: get the native IProducer
var producer = sender.GetService(typeof(IProducer<string, byte[]>))
    as IProducer<string, byte[]>;

// Azure Service Bus: get the native ServiceBusSender
var sbSender = sender.GetService(typeof(ServiceBusSender))
    as ServiceBusSender;
```

| Transport | Sender Returns | Receiver Returns | Subscriber Returns |
|-----------|---------------|-----------------|-------------------|
| Kafka | `IProducer<string, byte[]>` | `IConsumer<string, byte[]>` | `IConsumer<string, byte[]>` |
| RabbitMQ | `IChannel` | `IChannel` | `IChannel` |
| Azure Service Bus | `ServiceBusSender` | `ServiceBusReceiver` | `ServiceBusProcessor` |
| AWS SQS | `IAmazonSQS` | `IAmazonSQS` | `IAmazonSQS` |
| Google Pub/Sub | `PublisherServiceApiClient` | `SubscriberServiceApiClient` | `SubscriberClient` |

## Transport Selection Guide

These are architectural selection considerations, not measured framework capacity
guarantees. Evaluate brokers with the actual payloads, durability, topology and load;
transport message microbenchmarks do not establish sustained broker throughput.

| Requirement | Recommended Transport |
|-------------|----------------------|
| Partitioned log workloads requiring throughput evaluation | Evaluate Kafka with the actual workload |
| Complex routing patterns | RabbitMQ |
| Azure-native integration | Azure Service Bus |
| AWS-native integration | AWS SQS |
| GCP-native integration | Google Pub/Sub |
| Scheduled jobs / cron tasks | Cron Timer |
| Local development/testing | In-Memory |

## Common Configuration

### Connection Resilience

Configure resilience per transport via the options classes:

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddRabbitMQTransport(rmq =>
{
    rmq.HostName("rabbitmq")
       .AutomaticRecovery(enabled: true, networkRecoveryInterval: TimeSpan.FromSeconds(10));
});
```

### Health Checks

Register health checks for monitoring transport adapters:

```csharp
services.AddHealthChecks()
    .AddTransportHealthChecks();

app.MapHealthChecks("/health");
```

### Observability

All transports emit OpenTelemetry traces and metrics once telemetry is composed onto the sender and receiver (`UseTelemetry(...)`, above):

```csharp
services.AddOpenTelemetry()
    .WithTracing(builder =>
    {
        builder.AddSource("Excalibur.Dispatch");
        // Transport-specific traces: Excalibur.Dispatch.Transport.{Name}
        builder.AddSource("Excalibur.Dispatch.Transport.Kafka");
        builder.AddSource("Excalibur.Dispatch.Transport.RabbitMQ");
    })
    .WithMetrics(builder =>
    {
        builder.AddDispatchMetrics();
    });
```

Message counts and processing duration use the OpenTelemetry messaging metric names; the remaining transport
metrics follow the `dispatch.transport.*` convention:

| Metric | Type | Description |
|--------|------|-------------|
| `messaging.client.sent.messages` | Counter | Messages the producer attempted to send (`error.type` on a failure) |
| `messaging.client.consumed.messages` | Counter | Messages delivered to the application |
| `messaging.process.duration` | Histogram | Subscriber handler processing duration (s) |
| `dispatch.transport.messages.acknowledged` | Counter | Messages acknowledged |
| `dispatch.transport.messages.rejected` | Counter | Messages rejected |
| `messaging.client.operation.duration` | Histogram | Send and receive duration in seconds (`messaging.operation.name` = `send` or `receive`) |
| `dispatch.transport.batch.size` | Histogram | Batch operation message count |

## Message Serialization

By default, messages are serialized using JSON (System.Text.Json). You can configure different serializers:

```csharp
// Use MemoryPack for a .NET-oriented binary format
services.AddMemoryPackSerializer();

// Or MessagePack for compact binary format
services.AddMessagePackSerializer();
```

| Serializer | Package | Format characteristics |
|------------|---------|----------|
| System.Text.Json (default) | Built-in | General purpose, cross-language, debugging |
| MemoryPack | `Excalibur.Dispatch.Serialization.MemoryPack` | .NET-oriented binary format |
| MessagePack | `Excalibur.Dispatch.Serialization.MessagePack` | Cross-language, compact |
| Protobuf | `Excalibur.Dispatch.Serialization.Protobuf` | Schema-based, cross-language |

This table describes format choices, not a measured speed ranking. Compare serializers using the
same payloads, wire-compatibility requirements, runtime and deployment configuration; include the
complete transport path when reporting allocations or throughput.

## Dead Letter Queue Support

Each transport can implement `IDeadLetterQueueManager` from `Excalibur.Dispatch.Transport.Abstractions` for transport-native dead letter handling:

| Transport | DLQ Support | Mechanism | Registration |
|-----------|:-----------:|-----------|--------------|
| Google Pub/Sub | Yes | Subscription-based | Built-in |
| AWS SQS | Yes | Queue-based (native redrive) | Built-in |
| Kafka | Yes | Topic-based (`{topic}.dead-letter`) | `services.AddKafkaDeadLetterQueue()` |
| Azure Service Bus | Yes | Native `$DeadLetterQueue` subqueue | `services.AddServiceBusDeadLetterQueue()` |
| RabbitMQ | Yes | Dead letter exchange (DLX) | `services.AddRabbitMqDeadLetterQueue()` |

### IDeadLetterQueueManager Interface

All transport DLQ implementations share the same base interface:

```csharp
public interface IDeadLetterQueueManager
{
    Task<string> MoveToDeadLetterAsync(
        TransportMessage message, string reason,
        Exception? exception,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(
        int maxMessages,
        CancellationToken cancellationToken);

    Task<ReprocessResult> ReprocessDeadLetterMessagesAsync(
        IEnumerable<DeadLetterMessage> messages,
        ReprocessOptions options,
        CancellationToken cancellationToken);

    Task<DeadLetterStatistics> GetStatisticsAsync(
        CancellationToken cancellationToken);

    Task<int> PurgeAllTenantsDeadLetterQueueAsync(
        CancellationToken cancellationToken);
}
```

### Kafka DLQ Example

```csharp
services.AddPluggableSerialization(); // Transports don't seat a default serializer
services.AddKafkaTransport("events", kafka => { /* ... */ });

services.AddKafkaDeadLetterQueue(dlq =>
{
    dlq.TopicSuffix = ".dead-letter";       // Default
    dlq.ConsumerGroupId = "dlq-processor";  // Default
    dlq.MaxDeliveryAttempts = 5;            // Default
    dlq.MessageRetentionPeriod = TimeSpan.FromDays(14);
    dlq.AutoCreateTopics = true;
});
```

### AWS SQS DLQ

AWS SQS uses its own native **redrive policy**: attach a dead-letter queue to the source queue and SQS moves a message there automatically once it exceeds the maximum receive count. Configure it on the queue builder:

```csharp
queue.DeadLetterQueue(dlq => dlq
    .QueueArn("arn:aws:sqs:us-east-1:123456789012:orders-dlq")
    .MaxReceiveCount(5));
```

### Azure Service Bus DLQ

Azure Service Bus uses the native `$DeadLetterQueue` subqueue. The manager accesses it via `ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }` — no admin API package required.

```csharp
services.AddServiceBusDeadLetterQueue(dlq =>
{
    dlq.EntityPath = "orders";           // Queue or subscription path
    dlq.MaxBatchSize = 100;              // Batch size for purge/retrieve (default: 100)
    dlq.ReceiveWaitTime = TimeSpan.FromSeconds(5);  // Wait time (default: 5s)
    dlq.StatisticsPeekCount = 1000;      // Max messages to peek for stats (default: 1000)
    dlq.IncludeStackTrace = true;        // Include stack traces (default: true)
});
```

### RabbitMQ DLQ

RabbitMQ uses dead letter exchanges (DLX). Messages are published to the DLX exchange with `dlq_reason` and `dlq_original_source` headers. Peek semantics use `BasicGet(autoAck: false)` + `Nack(requeue: true)`.

```csharp
services.AddRabbitMqDeadLetterQueue(dlq =>
{
    dlq.Exchange = "dead-letters";         // DLX exchange name (default: "dead-letters")
    dlq.QueueName = "dead-letter-queue";   // DLQ queue name (default: "dead-letter-queue")
    dlq.RoutingKey = "#";                  // Routing key (default: "#")
    dlq.IncludeStackTrace = true;          // Include stack traces (default: true)
    dlq.MaxBatchSize = 100;               // Batch size for stats (default: 100)
});
```

For more details, see [Dead Letter Handling](../patterns/dead-letter.md).

### Poison Message Handling

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UsePoisonMessageHandling(options =>
    {
        options.MaxRetryAttempts = 5;
        options.Alerting.EnableAlerting = true;
        options.Alerting.AlertThreshold = 10;
    });
});
```

## In This Section

- [In-Memory](in-memory.md) — Built-in transport for testing
- [Cron Timer](cron-timer.md) — Scheduled jobs and recurring tasks
- [Kafka](kafka.md) — Apache Kafka transport
- [RabbitMQ](rabbitmq.md) — RabbitMQ transport
- [Azure Service Bus](azure-service-bus.md) — Azure Service Bus transport
- [AWS SQS](aws-sqs.md) — AWS SQS transport
- [Google Pub/Sub](google-pubsub.md) — Google Pub/Sub transport
- [Multi-Transport Routing](multi-transport.md) — Route to multiple transports

## See Also

- [Patterns](../patterns/index.md) - Outbox, inbox, and dead-letter patterns for reliable messaging
- [Middleware](../middleware/index.md) - Transport-aware middleware components
- [Deployment](../deployment/index.md) - Deploy transport-backed applications
