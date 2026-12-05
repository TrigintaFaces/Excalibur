---
sidebar_position: 12
title: Apache Pulsar
description: Apache Pulsar transport primitives — keyed sender/receiver over DotPulsar for direct send, receive, and acknowledge.
---

# Apache Pulsar Transport

`Excalibur.Dispatch.Transport.Pulsar` registers the **transport primitives** for [Apache Pulsar](https://pulsar.apache.org/): a keyed [`ITransportSender`](./index.md) and [`ITransportReceiver`](./index.md) that send, receive, and acknowledge messages against a Pulsar broker over the [DotPulsar](https://github.com/apache/pulsar-dotpulsar) client.

:::info Scope of this package
This package provides the keyed **transport primitives** (`ITransportSender`/`ITransportReceiver` for direct byte-level send/receive) **plus a keyed [`IMessageBus`](#publishing-typed-dispatch-messages) publisher** — so you can publish typed dispatch messages (actions, events, documents) to Pulsar through the pipeline's serialization. Full pipeline-integrated **consumption** (a receive-side adapter that dispatches inbound Pulsar messages end-to-end through middleware and routing) is **not** part of this package. Request/reply is not natively supported by Pulsar.

If you need full pipeline-integrated send **and** receive today, use one of the [pipeline-integrated transports](./index.md) (Kafka, RabbitMQ, Azure Service Bus, AWS SQS, Google Pub/Sub).
:::

## Before You Start

- **.NET 10.0**
- A running Apache Pulsar broker (local or hosted)
- Familiarity with [transports](./index.md)

## Installation

```bash
dotnet add package Excalibur.Dispatch.Transport.Pulsar
```

**Dependencies:** `Excalibur.Dispatch.Abstractions`, `Excalibur.Dispatch.Transport.Abstractions`, `DotPulsar`

## Registration

Register a named transport with `AddPulsarTransport`. The name is used for multi-transport routing and to resolve the keyed sender/receiver.

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddPulsarTransport("events", pulsar =>
{
    pulsar.ServiceUrl("pulsar+ssl://pulsar.internal:6651")
          .Topic("orders")
          .SubscriptionName("order-processors")
          .SubscriptionType(PulsarSubscriptionType.Shared);
});
```

To register with the default name (`pulsar`), omit the name argument:

```csharp
services.AddPulsarTransport(pulsar =>
{
    pulsar.ServiceUrl("pulsar+ssl://pulsar.internal:6651")
          .Topic("orders")
          .SubscriptionName("order-processors");
});
```

### Transport security

The broker can be reached in the clear, so an unencrypted connection is refused by default. The
refusal happens when the transport is resolved -- while the host is starting -- rather than on the
first message, and it raises `TransportSecurityException`.

The scheme is the whole posture: `pulsar://` and `http://` are plaintext, `pulsar+ssl://` and
`https://` are not. For a local broker, opt out explicitly with `RequireTls(false)`:

```csharp
services.AddPulsarTransport("local-dev", pulsar =>
{
    pulsar.ServiceUrl("pulsar://localhost:6650")
          .RequireTls(false)   // Local brokers only: the auth token travels in the clear
          .Topic("orders")
          .SubscriptionName("order-processors");
});
```

### Builder options

| Method | Purpose |
|--------|---------|
| `ServiceUrl(string)` | The Pulsar broker service URL (e.g. `pulsar://localhost:6650`). |
| `Topic(string)` | The topic to produce to and consume from. |
| `SubscriptionName(string)` | The consumer subscription name. |
| `SubscriptionType(PulsarSubscriptionType)` | The subscription mode (see below). Defaults to `Shared`. |

### Subscription types

`PulsarSubscriptionType` maps to Pulsar's native subscription modes:

| Value | Semantics |
|-------|-----------|
| `Shared` (default) | Competing consumers — messages are delivered round-robin across all consumers on the subscription. Matches consumer-group transport semantics. |
| `Exclusive` | Only one consumer may attach to the subscription. |
| `Failover` | One active consumer with standby consumers that take over on failure. |
| `KeyShared` | Messages with the same key are delivered to the same consumer. |

Options are validated at startup (`ValidateOnStart`), so a missing service URL or topic fails fast with `OptionsValidationException`.

:::note Receiving messages takes one more call

Registering the transport registers its sender and receiver; it does not deliver received messages to your
handlers. Add the inbound pump for that, and it runs each message through the normal pipeline — inbox,
validation, authorization, tenancy — then settles it:

<!-- ignore: a one-call fragment -- `services` is the host's collection, declared by the Registration section above -->
```csharp ignore
services.AddTransportInboundPump("pulsar", consumer => consumer.MaxConcurrentMessages = 8);
```

The pump refuses to start over a transport that reports no dead-letter destination, so configure a
[dead-letter topic](#dead-letter-topic) first. Driving the receiver yourself, as the next section shows,
leaves retry, dead-lettering and inbox deduplication to you. See
[Receiving messages: the inbound pump](index.md#receiving-messages-the-inbound-pump).
:::

## Using the sender and receiver

The sender and receiver are registered as **keyed** singletons under the transport name. Resolve them with `GetRequiredKeyedService`:

```csharp
using Excalibur.Dispatch.Transport;

var sender = provider.GetRequiredKeyedService<ITransportSender>("events");
var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("events");

// Send
await sender.SendAsync(
    new TransportMessage
    {
        Body = JsonSerializer.SerializeToUtf8Bytes(order),
        ContentType = "application/json",
        MessageType = "OrderPlaced",
    },
    cancellationToken);

// Receive and acknowledge
var messages = await receiver.ReceiveAsync(maxMessages: 10, cancellationToken);
foreach (var message in messages)
{
    Process(message);
    await receiver.AcknowledgeAsync(message, cancellationToken);
}
```

## Publishing typed dispatch messages

`AddPulsarTransport` also registers a keyed [`IMessageBus`](./index.md) under the transport name, so you can publish typed dispatch messages (actions, events, documents) through the framework's serialization rather than hand-building `TransportMessage` bodies:

```csharp
using Excalibur.Dispatch.Transport;

var bus = provider.GetRequiredKeyedService<IMessageBus>("events");

await bus.PublishAsync(new OrderPlaced(orderId), context, cancellationToken);
```

`PublishAsync` has overloads for `IDispatchAction`, `IDispatchEvent`, and `IDispatchDocument`. The message is serialized with the configured `IEventSerializer` and produced to the configured topic.

## CloudEvents by default

With no CloudEvents registration, every message the message bus publishes is a binary-mode CloudEvent under the house convention: `ce-` properties, with the data content type in the `content-type` property. The receiver decodes both binary and structured mode.
The serialized payload is the body; the message id is the event id, the message name is the type and the
destination is the source. Any CloudEvents-aware consumer can type and deduplicate it. To publish the plain
message instead, opt out:

```csharp
services.Configure<PulsarOptions>("pulsar", options => options.PublishCloudEventAttributes = false);
```

See [CloudEvents on transports](./index.md#transport-interfaces) for every transport.

## Payload-size guard

The receiver enforces a payload-size limit measured before deserialization. It defaults to the standard transport-ingress bound and is tuned via `PulsarOptions.Receive.MaxPayloadBytes` — set it to `null` to opt out. A non-positive value is rejected at startup.

## Dead-letter topic

The Pulsar client has no dead-letter policy, so the receiver produces a rejected message to a topic you
name, and only then acknowledges the original:

```csharp
services.AddPulsarTransport("pulsar", pulsar => pulsar
    .ServiceUrl("pulsar+ssl://broker:6651")
    .Topic("persistent://public/default/orders")
    .ConfigureReceive(receive => receive.DeadLetterTopic = "persistent://public/default/orders-dlq"));
```

The copy carries the original properties plus `dead-letter-reason` and `dead-letter-source-message-id`.
Without a dead-letter topic, `RejectAsync(message, reason, requeue: false, ...)` throws
`TransportSettlementException` and leaves the message unacknowledged; acknowledge or requeue it instead.
`TransportReceivedMessage.DeliveryCount` is Pulsar's redelivery count plus one.

## What's Next

- [Transports Overview](./index.md) — All transports and pipeline integration
- [Choosing a Transport](./choosing-a-transport.md) — Decision guide
