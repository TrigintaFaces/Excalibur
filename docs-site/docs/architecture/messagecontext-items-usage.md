---
sidebar_position: 1
title: MessageContext Items Usage
description: Guidelines for when to use the Items dictionary vs direct properties
---

# MessageContext Items Dictionary Usage

This document explains when to use the `IMessageContext.Items` dictionary versus direct properties, and catalogs legitimate Items dictionary usage across the Excalibur framework.

## Items is request-local. Read this before using it to carry anything

**Nothing in this framework serializes, persists, transmits or emits `context.Items`.** An entry you put
there is visible to your handlers and middleware for the life of the request, and it stops at the process
boundary.

To carry a value with the message, mark it:

```csharp
// Travels: staged into the outbox headers, emitted as a CloudEvents extension attribute, and
// carried on every transport that publishes CloudEvents.
context.SetPropagatedItem("order-region", "eu-west");

// Request-local: your own code can read it, and it goes nowhere.
context.Items["cachedCustomerRecord"] = record;
```

```csharp
foreach (var (key, value) in context.GetPropagatedItems())
{
    // the values marked on this context, string-keyed and string-valued
}
```

Use `RemovePropagatedItem` to remove one marked value. Keys match exactly, and the method returns
`true` when it removes an existing value. Child contexts have their own propagated collection, so
removing a value from a child preserves the parent's values for retries and other children:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

public static class ChildPropagatedItemExample
{
    public static bool RemoveFromChild(IMessageContext context)
    {

        context.SetPropagatedItem("request-label", "incoming");
        var child = context.CreateChildContext();

        return child.RemovePropagatedItem("request-label"); // true
        // context.GetPropagatedItem("request-label") still returns "incoming".
    }
}
```

Removal changes only the selected context's marked values. Request-local `Items`, including an item
with the same key, remain unchanged.

This is the split `System.Diagnostics.Activity` already makes, for the same reason: `Activity.Tags` stay
in the process and `Activity.Baggage` is propagated, and they are two collections rather than one
collection with a naming convention. Whether a write crosses a trust boundary is decided by **which
method you call**, never by how you spell a key — so reading a line of your own code tells you where the
value goes.

**Marked values are `string`.** They are already their own wire form, which is what W3C baggage, broker
headers and CloudEvents extension attributes each require. There is no total way to render an arbitrary
object onto a wire: a dictionary rendered to its own type name, reported as success, is a loss and not a
rendering.

CloudEvents extension names are normalized to lowercase ASCII letters and digits. A final name that
collides with a reserved attribute, including the payload name `data`, is omitted while the payload and
ordinary extensions are preserved. This check applies after any encoder prefix is composed: a legal
prefixed name such as `routedata` remains valid.

**There is no option that propagates `Items` wholesale, and that absence is deliberate.** A switch would
make the meaning of a write to `Items` depend on deployment configuration, so you could not tell what
your own handler does without also knowing how it was deployed.

> **If you are upgrading:** previously, entries in `Items` reached the broker on some paths. Replace any
> entry you relied on travelling with `SetPropagatedItem`, using the same key. CloudEvents applies the extension-name
> projection described above. An entry left in `Items` no longer travels, and nothing fails: it is simply absent on the far
> side, so a reader that tolerates a missing key will silently see one.

## Overview

`IMessageContext` provides two mechanisms for request-local contextual data, plus the propagation surface
above for values that must travel:

1. **Direct Properties** - Direct typed access
2. **Items Dictionary** - Flexible request-local key-value storage; measured 2.40-3.97 ns per read, 0 B

### When to Use Direct Properties

Use direct properties for data that:

- Is accessed on **every message dispatch** (hot path)
- Has a **known, fixed schema** across all transports
- Is **core to the messaging framework** (correlation, validation, retry tracking)

Examples of direct properties:
- `CorrelationId`, `CausationId`, `TenantId`
- `ProcessingAttempts`, `IsRetry`, `FirstAttemptTime`
- `ValidationPassed`, `ValidationTimestamp`
- `TimeoutExceeded`, `RateLimitExceeded`

### When to Use Items Dictionary

Use the Items dictionary for data that:

- Stays **inside this process** — if it must reach another service, mark it with `SetPropagatedItem`
- Is **transport-specific** (only relevant to RabbitMQ, SQS, etc.)
- Has **unpredictable keys** (custom headers, user-defined attributes)
- Is accessed **infrequently** (once during message setup, not on every dispatch)
- Would **bloat the interface** with transport-specific concerns

## Transport-Specific Items Usage

The following sections document legitimate Items dictionary usage by transport.

:::danger A transport never copies its inbound headers into Items, and neither should you
An `Items` entry is put on the wire by every remote transport, written into message metadata, and
persisted by at least one outbox provider. Copying an inbound header bag into `Items` under raw keys
therefore forwards the caller's `Authorization` and `Cookie` to every downstream system and stores
them. This framework did that once, in both the HTTP bridge and the header factory, and **the
behaviour was removed.**

Earlier revisions of this page showed that copy loop three times — for RabbitMQ, Google Pub/Sub and
ASP.NET Core — each with a rationale defending it on the grounds that the keys are unpredictable. That
is the reason it is *not* done: an unpredictable key is one nobody allowlisted. The sections below are
what the transports actually write.
:::

### Inbound transport metadata

The pump writes exactly three entries, whatever the transport, and the whole inbound header bag goes
under **one** key rather than being flattened into `Items`:

```csharp
using Excalibur.Dispatch;

// What the pump writes, for every transport. The keys are shown as literals because that is how a
// consumer reads them: the constant the framework assigns from is internal to the transport assembly.
public static class InboundTransportMetadata
{
    public static void Write(
        IMessageContext context,
        object cloudEvent,
        IReadOnlyDictionary<string, object> arrivalHeaders,
        object protectionMarker)
    {
        context.Items["cloudevent"] = cloudEvent;                        // when the payload was a CloudEvent
        context.Items["transport.properties"] = arrivalHeaders;          // the arrival headers, as one dictionary
        context.Items["transport.payload-protected"] = protectionMarker; // when the payload was protected
    }
}
```

Read a single arrival header through that one key:

```csharp
using Excalibur.Dispatch;

public static class ArrivalHeaders
{
    public static bool TryRead(IMessageContext context, string name, out object? value)
    {
        if (context.Items.TryGetValue("transport.properties", out var raw)
            && raw is IReadOnlyDictionary<string, object> properties
            && properties.TryGetValue(name, out var header))
        {
            value = header;
            return true;
        }

        value = null;
        return false;
    }
}
```

RabbitMQ and Google Pub/Sub write **no** `Items` entries of their own. The RabbitMQ receiver collects
headers into the `Properties` dictionary of the `TransportReceivedMessage` it returns, and the pump is
what surfaces that as `transport.properties`.

### AWS SQS Transport

SQS is the one transport that adds entries, because its receipt handle is needed to acknowledge:

```csharp
using System.Globalization;

using Excalibur.Dispatch;

// What the SQS envelope writes. ReceiptHandle, MessageId and MD5OfBody arrive from the AWS SDK's own
// message type, so they are shown here as the strings they already are.
public static class SqsMessageMetadata
{
    public static void Write(
        IMessageContext messageContext,
        IReadOnlyDictionary<string, string> attributes,
        string? receiptHandle,
        string? messageId,
        string? md5OfBody,
        int pollerId)
    {
        foreach (var attr in attributes)
        {
            messageContext.Items[$"SQS.{attr.Key}"] = attr.Value;   // message attributes, SQS-prefixed
        }

        messageContext.Items["SQS.ReceiptHandle"] = receiptHandle ?? string.Empty;
        messageContext.Items["SQS.MessageId"] = messageId ?? string.Empty;
        messageContext.Items["SQS.MD5OfBody"] = md5OfBody ?? string.Empty;
        messageContext.Items["SQS.PollerId"] = pollerId.ToString(CultureInfo.InvariantCulture);
    }
}
```

**Rationale**: the keys are namespaced with an `SQS.` prefix rather than taken raw, so an attribute
cannot collide with a framework key or with another transport's.

### ASP.NET Core Integration

`CreateDispatchMessageContext` captures request headers **by allowlist**, not wholesale:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AspNetCore;

using Microsoft.AspNetCore.Http;

public static class RequestContextFactory
{
    public static IMessageContext FromRequest(HttpContext httpContext) =>
        httpContext.CreateDispatchMessageContext();
}
```

**Default-deny**: no registration, or an empty allowlist, copies nothing — the two are deliberately the
same answer, because an unconfigured capture surface has expressed no opt-in. A value over its
configured cap is **dropped, never truncated**, since a truncated value reads downstream as though it
were whole and nothing there can tell that it is not.

### CloudEvents Integration

```csharp
// Set by CloudEventMiddleware for CloudEvents attributes
context.Items["cloudevent.outgoing"] = outgoingCloudEvent;
context.Items[$"ce.{attr.Name}"] = cloudEvent[attr.Name];
```

**Rationale**: CloudEvents extension attributes are defined by the CloudEvents spec and vary by event type.

### Service Mesh Integration

These are written by the framework for **your code to read**. They are request-local, like every other
entry below — a mesh header in `Items` does not reach the next hop. If you need one to travel, mark it.

```csharp
// Set by ServiceMeshMiddleware for Envoy/Istio integration
context.Items["X-Envoy-Available"] = isAvailable.ToString();
context.Items["X-Service-Mesh"] = "true";
context.Items["X-Service-Mesh-Version"] = "1.0";
context.Items["X-Service-Name"] = serviceName;
context.Items["X-Instance-MessageId"] = instanceId;
context.Items["X-Mesh-Timestamp"] = timestamp;
context.Items["X-Service-Endpoints"] = endpointCount;
context.Items["X-Service-Healthy"] = healthyCount;
context.Items["X-Processing-Time-Ms"] = elapsedMs;
context.Items["X-Processing-Success"] = success;
```

**Rationale**: Service mesh headers follow Envoy/Istio conventions and are only relevant when service mesh is enabled.

### Routing and Scheduling

```csharp
// Set by RoutingMiddleware on strongly-typed context property
context.RoutingDecision = decision; // RoutingDecision (Transport, Endpoints, metadata)

// Legacy transport metadata (set by transport adapters)
context.Items["queue"] = meta.QueueName;
context.Items["topic"] = meta.TopicName;
context.Items["routing-key"] = meta.RoutingKey;

// Set by EnhancedScheduledMessageService
context.Items["ScheduleTimeZone"] = item.TimeZoneId;

// Set by TransportAdapterRouter
context.Items["TransportAdapterId"] = adapterId;
context.Items["RoutedTimestamp"] = DateTimeOffset.UtcNow;
```

**Rationale**: Routing decision is now strongly typed (`IMessageContext.RoutingDecision`) while transport-specific legacy metadata can still vary by adapter.

### Distributed Tracing Context

```csharp
// Set by DispatchContextInitializer — only for keys the application allowed by name
context.Items[$"baggage.{key}"] = value;
```

**Rationale**: W3C Baggage entries are user-defined with unpredictable keys.

**Nothing is copied unless you opt the key in.** The runtime parses an inbound `baggage` header into the ambient activity without being asked, so on a publicly reachable endpoint those keys and values are chosen by the caller. Copying them here would put caller-supplied data onto the wire for remote transports and into every downstream log, telemetry sink and store. Name the keys you want:

```csharp
services.Configure<BaggagePropagationOptions>(o =>
{
    o.AllowedKeys.Add("tenant-hint");   // copied as context.Items["baggage.tenant-hint"]
    o.MaxEntries = 8;                   // caps apply after the allowlist
    o.MaxValueLength = 256;             // an oversized value is DROPPED, never truncated
    o.MaxTotalLength = 1024;
});
```

The allowlist and the caps solve different problems and neither substitutes for the other: the allowlist keeps untrusted values out of trusted sinks, and the caps bound how much a *permitted* key can amplify — one cheap request riding every downstream message.

## Internal Framework Usage

Some Items usage is internal to the framework and may be migrated to direct properties in future versions:

### Caching Middleware

```csharp
// Used internally by CachingMiddleware
context.Items["Dispatch:OriginalResult"] = messageResult;
```

### Upcasting

```csharp
// Used by UpcastingMessageBusDecorator for event versioning
context.Items["Dispatch:OriginalMessageType"] = evt.GetType();
context.Items["Dispatch:UpcastedMessageType"] = upcasted.GetType();
context.Items["Dispatch:OriginalVersion"] = versioned.Version;
context.Items["Dispatch:UpcastedVersion"] = latestVersion;
```

### Poison Message Handling

```csharp
// Some Items still used by PoisonMessageMiddleware
// Note: ProcessingAttempts, FirstAttemptTime, IsRetry are now direct properties
context.Items["CurrentAttemptTime"] = DateTimeOffset.UtcNow;
context.Items["ProcessingHistory"] = history;
context.Items["IsReplay"] = true;
context.Items["OriginalDeadLetterId"] = deadLetterMessage.Id;
```

### Validation

```csharp
// Used by InputValidationMiddleware and profile validation
context.Items["PayloadSizeWarning"] = warningMessage;
// Note: ValidationPassed and ValidationTimestamp are now direct properties
```

## Best Practices

### DO

- Use `SetPropagatedItem` for every value that must reach another service
- Use Items for request-local state your own handlers and middleware read
- Use Items for transport-specific metadata that varies by transport
- Use Items for user-defined headers/attributes with unpredictable keys
- Prefix internal framework keys with `Dispatch:` to avoid collisions
- Prefix transport-specific keys with the transport name (e.g., `rabbitmq.`)

### DON'T

- Put a credential, cookie or bearer token in either collection. A marked value leaves the process by
  design, and a request-local one still reaches your logs and any diagnostic snapshot you enable
- Expect an entry in Items to arrive at the far side — mark it instead
- Use Items for data accessed on every dispatch (use direct properties)
- Use Items for cross-cutting concerns like correlation or tenancy
- Store large objects in Items (impacts memory and pooling)

## Migration from Items to Direct Properties

If you previously used Items for hot-path data, migrate to the new direct properties:

```csharp
// Before (Items dictionary - 2.40-3.97 ns per read, 0 B)
context.Items["ValidationPassed"] = true;
var passed = (bool)context.Items["ValidationPassed"];

// After (Direct typed access; no current timing claim)
context.ValidationPassed = true;
var passed = context.ValidationPassed;
```

### Available Direct Properties

| Property | Type | Purpose |
|----------|------|---------|
| `ProcessingAttempts` | `int` | Retry tracking |
| `FirstAttemptTime` | `DateTimeOffset?` | First processing timestamp |
| `IsRetry` | `bool` | Retry flag |
| `ValidationPassed` | `bool` | Validation result |
| `ValidationTimestamp` | `DateTimeOffset?` | Validation completion time |
| `Transaction` | `object?` | Active transaction |
| `TransactionId` | `string?` | Transaction identifier |
| `TimeoutExceeded` | `bool` | Timeout flag |
| `TimeoutElapsed` | `TimeSpan?` | Elapsed time before timeout |
| `RateLimitExceeded` | `bool` | Rate limit flag |
| `RateLimitRetryAfter` | `TimeSpan?` | Retry-after duration |

## Performance Comparison

| Access Method | Measured | Allocated | Notes |
|---------------|----------|-----------|-------|
| Direct property (`CorrelationId`, `MessageId`) | 0.01-0.22 ns | 0 B | A field read. See the note below. |
| Feature extension (`GetTenantId()`, `GetUserId()`) | 2.50-3.18 ns | 0 B | Feature lookup then field read |
| Items dictionary (`Items["key"]`) | 2.40-3.97 ns | 0 B | Dictionary lookup + boxing |
| `GetItem<T>()` | 2.50-3.22 ns | 0 B | Dictionary + type check |

Measured 2026-12-02, `MessageContextBenchmarks`, BenchmarkDotNet 0.15.8 on .NET 10.0.15 /
SDK 10.0.404 (i9-14900K). Median of three independent processes, each executing all 29 methods;
ranges span those three. Reported errors 0.0002-0.105 ns. Per-process figures, binary hashes and
exact commands: [proof sheet](https://github.com/TrigintaFaces/Excalibur/blob/main/benchmarks/baselines/net10.0/message-context-20261202/README.md).

The previous rows here were measured 2026-09-04 on .NET 10.0.11, where the feature and Items tiers
were 5.7-7.7 ns and 5.7-6.9 ns. The runtime differs between the epochs, so that difference is **not
attributed** to framework changes.

:::note What these numbers do and do not say

**The direct-property figure is at the resolution limit.** ~0.2 ns is well under one cycle on this
CPU, which is what a field read the JIT can hoist looks like. Treat it as below reliable measurement resolution; it does not establish zero cost.

**The three non-trivial tiers sit within about 1.6x of each other** — 2.40 to 3.97 ns, all allocating
nothing. None of them is where dispatch cost lives, so choose an access method for type safety and
intent rather than for speed.

**No speedup ratio against the direct property is stated, and none should be.** Its denominator is
below what this benchmark can resolve, so any ratio computed from it is an artifact of the resolution
limit rather than a measurement. A 10-20x figure previously appeared here and was never verified.
:::

## Next Steps

- [MessageContext Design](./messagecontext-design.md) - Architecture and design rationale
- [Performance Best Practices](../performance/messagecontext-best-practices.md) - Optimization guidance
- [Middleware Pipeline](../pipeline/) - Pipeline architecture

## See Also

- [Core Concepts: Message Context](../core-concepts/message-context.md) - User-facing message context guide
- [Auto-Freeze](../performance/auto-freeze.md) - Automatic message context freezing for performance
- [Architecture Overview](./index.md) - All architecture documentation
