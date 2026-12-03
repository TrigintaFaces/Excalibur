---
title: Transport metrics follow the OpenTelemetry conventions, and TransportMeter is no longer a static recorder
sidebar_label: Transport metrics are OTel-conventional
description: Four transport instruments were replaced by one OTel semantic-convention histogram measured in seconds, and TransportMeter's nine public static Record methods are gone. Dashboards and alerts on the old instrument names go blank rather than wrong. Read this if you query transport metrics or recorded them yourself.
---

# Transport metrics follow the OpenTelemetry conventions

Two changes landed together. The second only affects you if you called `TransportMeter` directly; **the
first affects every deployment that charts or alerts on transport metrics**, whether or not you touched
any of our code.

## 1. Four instruments were replaced by one, and the unit changed

| before | now |
|---|---|
| `dispatch.transport.messages_sent_total` | *(removed)* |
| `dispatch.transport.messages_received_total` | *(removed)* |
| `dispatch.transport.send.duration` — **milliseconds** | `messaging.client.operation.duration` — **seconds**, tagged `messaging.operation.name=send` |
| `dispatch.transport.receive.duration` — **milliseconds** | `messaging.client.operation.duration` — **seconds**, tagged `messaging.operation.name=receive` |

These are unchanged and need no action:

```
dispatch.transport.errors_total
dispatch.transport.pending_messages
dispatch.transport.connection_status
dispatch.transport.starts_total
dispatch.transport.stops_total
```

**Why it changed.** `messaging.client.operation.duration` is the OpenTelemetry messaging semantic
convention, which specifies seconds and carries the operation as a dimension rather than baking it into
the instrument name. Emitting the conventional name means a stock dashboard, an OTel collector
processor, or an APM vendor's messaging view reads our metrics without per-field mapping.

**What to change.** Repoint any panel, recording rule or alert that names one of the four removed
instruments:

- A *send throughput* or *receive throughput* panel built on the two `_total` counters should be rebuilt
  as a rate over the new histogram's count, split by `messaging.operation.name`.
- A *latency* panel on `send.duration` or `receive.duration` becomes one panel on
  `messaging.client.operation.duration` filtered by `messaging.operation.name`, **and its thresholds
  must be divided by 1000** — the old instruments recorded milliseconds and the new one records seconds.

:::warning The old names go blank, they do not go wrong
Because the instrument was renamed rather than redefined, a dashboard on a removed name shows **no
data** instead of an incorrect number. That is the safer failure, but it is also silent: nothing errors,
and a panel that has quietly stopped reporting looks the same as a transport that has quietly stopped
sending. Check your transport dashboards after upgrading rather than waiting for an alert that can no
longer fire.
:::

A third dimension, `messaging.system.name`, is also emitted (`azure.servicebus`, `aws.sqs`,
`aws.sns`, `azure.eventhubs`, and so on), so one panel can break down by broker.

## 2. `TransportMeter` records through `IMeterFactory` and no longer exposes static recorders

`TransportMeter` was a `public static class` with nine `public static` recording methods. It is now a
`public sealed class` constructed from `IMeterFactory`, and those nine methods are no longer part of the
public surface:

```
RecordMessageSent        RecordMessageReceived     RecordSendDuration
RecordReceiveDuration    RecordError               RecordTransportStarted
RecordTransportStopped   UpdateTransportState      RemoveTransport
```

Two members are still public, and they are the two a consumer needs:

```csharp
TransportMeter.MeterName      // "Excalibur.Dispatch.Transport"
TransportMeter.MeterVersion   // "1.0.0"
```

**What to change.** Recording transport metrics is the framework's job, so there is no replacement
static method to call. Subscribe to the meter instead:

```csharp
// Register the transport instruments with your OpenTelemetry pipeline
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddTransportMetrics());
```

`AddTransportMetrics()` has overloads on both `IOpenTelemetryBuilder` and `MeterProviderBuilder`. If you
subscribe by name rather than through our extension, use the `MeterName` constant above so a future
rename reaches you as a compile error rather than an empty panel.

For per-transport traces and metrics wired at the transport itself, the builders take an explicit
`Meter` and `ActivitySource`:

```csharp
senderBuilder.UseTelemetry("orders-sender", meter, activitySource);
receiverBuilder.UseTelemetry("orders-receiver", meter, activitySource);
subscriberBuilder.UseTelemetry("orders-subscriber", meter, activitySource);
```

**Why the static methods went.** A static recorder cannot participate in `IMeterFactory`, so it could
not be scoped to a host, substituted in a test, or disposed with the provider that owns it — and it
reached every consumer as public surface even though only the framework ever had the data to record.
Moving to an `IMeterFactory`-constructed instance is the first-party pattern and keeps the
consumer-facing surface to the two identifiers you actually need.
