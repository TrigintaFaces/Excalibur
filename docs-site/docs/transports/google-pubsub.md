---
sidebar_position: 7
title: Google Pub/Sub Transport
description: Google Cloud Pub/Sub transport for GCP-native cloud messaging
---

# Google Pub/Sub Transport
Google Cloud Pub/Sub transport for scalable, GCP-native messaging with global availability.

## Before You Start

- **.NET 10.0**
- A Google Cloud project with Pub/Sub API enabled
- Familiarity with [choosing a transport](./choosing-a-transport.md) and [dependency injection](../core-concepts/dependency-injection.md)

## Installation
```bash
dotnet add package Excalibur.Dispatch.Transport.GooglePubSub
```

## Quick Start

### Using the Dispatch Builder (Recommended)
```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    dispatch.UseGooglePubSub(pubsub =>
    {
        pubsub.ProjectId("my-gcp-project")
              .TopicId("dispatch-events")
              .SubscriptionId("dispatch-events-sub");
    });
});
```

### Standalone Registration
```csharp
services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

services.AddGooglePubSubTransport("dispatch-events", pubsub =>
{
    pubsub.ProjectId("my-gcp-project")
          .TopicId("dispatch-events")
          .SubscriptionId("dispatch-events-sub")
          .MapTopic<OrderCreated>("orders-topic");
});
```

Google Pub/Sub registers a keyed `IMessageBus` named `GooglePubSub` or
`GooglePubSub:{TopicId}` when `TopicId` is set:
```csharp
var bus = serviceProvider.GetRequiredKeyedService<IMessageBus>("GooglePubSub:dispatch-events");
```

:::note Receiving messages takes one more call

Registering the transport registers its sender and receiver; it does not deliver received messages to your
handlers. Add the inbound pump for that:

<!-- ignore: a one-call fragment -- `services` is the host's collection, declared by the Quick Start above -->
```csharp ignore
services.AddTransportInboundPump("GooglePubSub", consumer => consumer.MaxConcurrentMessages = 8);
```

The pump refuses to start over a transport that reports no dead-letter destination, so configure a
[dead-letter topic](#dead-letter-topics) first. See
[Receiving messages: the inbound pump](index.md#receiving-messages-the-inbound-pump).
:::

## Configuration

### Pub/Sub Options
Configure core transport settings with `GooglePubSubOptions`:

```csharp
services.Configure<GooglePubSubOptions>("google-pubsub", options =>
{
    options.Connection.ProjectId = "my-gcp-project";
    options.Connection.TopicId = "dispatch-events";
    options.Connection.SubscriptionId = "dispatch-events-sub";

    options.Subscriber.MaxPullMessages = 100;
    options.Subscriber.MaxPayloadBytes = 10 * 1024 * 1024;
    options.Subscriber.EnableMessageOrdering = true;
    options.Subscriber.EnableExactlyOnceDelivery = true;
});
```

### CloudEvents by default

With no CloudEvents registration, every message the message bus publishes is a binary-mode CloudEvent under the Pub/Sub binding: `ce-` attributes, with the data content type in the `content-type` attribute.
The serialized payload is the body; the message id is the event id, the message name is the type and the
destination is the source. Any CloudEvents-aware consumer can type and deduplicate it. To publish the plain
message instead, opt out:

```csharp
services.Configure<GooglePubSubOptions>("google-pubsub", options => options.PublishCloudEventAttributes = false);
```

See [CloudEvents on transports](./index.md#transport-interfaces) for every transport.

### CloudEvents Configuration

#### Via Transport Builder
Configure CloudEvents settings directly on the transport builder:

```csharp
services.AddGooglePubSubTransport("events", pubsub =>
{
    pubsub.ProjectId("my-gcp-project")
          .TopicId("dispatch-events")
          .SubscriptionId("dispatch-events-sub")
          .ConfigureOptions(options => options.Subscriber.EnableExactlyOnceDelivery = true)
          .ConfigureCloudEvents(ce =>
          {
              ce.UseOrderingKeys = true;
              ce.Transport.EnableCompression = true;
              ce.Transport.CompressionThreshold = 1024 * 1024; // 1MB
          });
});
```

Bodies over `CompressionThreshold` are gzipped on publish and the algorithm is recorded in a message
attribute, which the receive path reads to decompress them again.

`Subscriber.MaxPayloadBytes` on `GooglePubSubOptions` bounds the body twice: as it arrives, and again
once decompressed. The second check matters because the compression ratio is chosen by whoever sent the
message, so a payload small enough to accept on the wire can still expand to an arbitrarily large buffer.
An over-limit message is rejected, never truncated: it is nacked so that it dead-letters when the
subscription has a dead-letter policy, and acknowledged and dropped when it has none. The limit defaults
to 10 MiB; set it through `ConfigureOptions(options => options.Subscriber.MaxPayloadBytes = ...)` if your
decompressed bodies are legitimately larger than that.

> **Fixed:** inbound decompression was previously not wired into the receive path, so a consumer who
> enabled compression published messages this framework could not read back — the body reached
> deserialization still compressed. If you had `EnableCompression` on with Dispatch on both ends,
> messages over the threshold failed to decode; they decode correctly now.

#### Standalone CloudEvents Registration
Use `AddCloudEventsForPubSub` for standalone CloudEvents configuration:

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
services.AddCloudEventsForPubSub(options => options.UseOrderingKeys = true);
```

When `UseOrderingKeys` is enabled, CloudEvents use the partition key as the Pub/Sub
ordering key to preserve ordering for related messages.

## Dead Letter Topics

Configure dead letter handling via the transport options:

```csharp
services.AddGooglePubSubTransport("events", pubsub =>
{
    pubsub.ProjectId("my-gcp-project")
          .TopicId("dispatch-events")
          .EnableDeadLetter("dispatch-events-dlq");
});
```

### Auto-Apply Dead Letter Policy

By default the transport only references the dead letter topic; attaching the dead letter policy to the subscription is normally an infrastructure-as-code concern. You can opt in to having the transport automatically apply the policy to the subscription at startup (a `GetSubscription` + `UpdateSubscription`) so it is actually honored rather than configured but never attached:

```csharp
services.AddGooglePubSubTransport("events", pubsub =>
{
    pubsub.ProjectId("my-gcp-project")
          .TopicId("dispatch-events")
          .SubscriptionId("dispatch-events-sub")
          .EnableDeadLetter("dispatch-events-dlq")
          .ConfigureOptions(options =>
          {
              options.Subscriber.DeadLetter.AutoApplyPolicy = true;      // attach at startup
              options.Subscriber.DeadLetter.MaxDeliveryAttempts = 5;     // attempts before DLQ
          });
});
```

The policy is applied only when `Subscriber.DeadLetter.AutoApplyPolicy` is enabled, a dead letter topic is configured, and a subscription id is set. `Subscriber.DeadLetter.MaxDeliveryAttempts` controls how many delivery attempts occur before a message is dead-lettered.

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `Subscriber.DeadLetter.AutoApplyPolicy` | `bool` | `false` | Attaches the configured dead letter policy to the subscription at startup. |
| `Subscriber.DeadLetter.MaxDeliveryAttempts` | `int` | `5` | Delivery attempts before a message is dead-lettered (applies when auto-apply is enabled). |

## Publish Failures and Retryability

When a publish fails, the returned `SendError.IsRetryable` tells you whether trying again can succeed.
It is classified from the gRPC status code the Pub/Sub service returned, so you do not have to
interpret status codes yourself:

| Status code | `IsRetryable` | Why |
|---|---|---|
| `UNAVAILABLE` | `true` | Transient. Retry with exponential backoff. |
| `DEADLINE_EXCEEDED` | `true` | The deadline passed; the outcome is unknown. |
| `INTERNAL` | `true` | Transient server-side condition. |
| `RESOURCE_EXHAUSTED` | `true` | A traffic spike; backoff is the correct response. |
| `CANCELLED` | `true` | Transient, unless *you* cancelled — see below. |
| `INVALID_ARGUMENT` | `false` | The message is malformed; it will fail again unchanged. |
| `PERMISSION_DENIED` / `UNAUTHENTICATED` | `false` | Fix the credentials, not the retry policy. |
| `FAILED_PRECONDITION` / `ALREADY_EXISTS` | `false` | Retrying cannot change the condition. |
| `NOT_FOUND` | `false` | Treated as permanent for a configured topic. |
| anything else | `false` | Unrecognised codes are conservatively non-retryable. |

```csharp
var result = await sender.SendAsync(message, cancellationToken);

if (!result.IsSuccess && result.Error?.IsRetryable == true)
{
    // Safe to retry with backoff.
}
```

:::warning Retryable does not mean the publish did not happen
`CANCELLED` and `DEADLINE_EXCEEDED` are **ambiguous** outcomes: the service may already have accepted
the message before the call ended. Retrying one of these can therefore deliver the message twice. That
is consistent with the at-least-once delivery this transport provides — your consumers must be
idempotent regardless.
:::

**Cancellation you requested is never reported as retryable.** If the cancellation token you passed is
already cancelled, whether to try again is a decision you have made, and the token would still be
cancelled on a retry — so the failure is reported as non-retryable rather than inviting a loop.

## Health Checks
When using transport adapters, register aggregate health checks:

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
        tracing.AddGoogleCloudTraceExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics.AddDispatchMetrics();
    });
```

Configure telemetry options via `GooglePubSubOptions`:
```csharp
services.Configure<GooglePubSubOptions>("google-pubsub", options =>
{
    options.Telemetry.EnableOpenTelemetry = true;
    options.Telemetry.ExportToCloudMonitoring = true;
    options.Telemetry.TelemetryExportIntervalSeconds = 60;
    options.Telemetry.TelemetryResourceLabels["service.namespace"] = "orders";
});
```

## Production Checklist
- [ ] Use Workload Identity or managed credentials
- [ ] Configure `Subscriber.EnableExactlyOnceDelivery` for critical streams
- [ ] Enable ordering keys for strict ordering requirements
- [ ] Configure dead letter topics for failed messages
- [ ] Enable OpenTelemetry and Cloud Monitoring

## Next Steps
- [Multi-Transport Routing](multi-transport.md) — Combine Pub/Sub with other transports
- [In-Memory Transport](in-memory.md) — For local development

## See Also

- [Choosing a Transport](./choosing-a-transport.md) — Compare Google Pub/Sub against other transports
- [Google Cloud Functions Deployment](../deployment/google-cloud-functions.md) — Run Dispatch handlers in Cloud Functions with Pub/Sub triggers
- [Multi-Transport Routing](./multi-transport.md) — Route different message types across Pub/Sub and other transports
- [Google Cloud Monitoring](../observability/google-cloud-monitoring.md) — Configure GCP-native observability for Dispatch
