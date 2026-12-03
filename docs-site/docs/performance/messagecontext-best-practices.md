---
sidebar_position: 2
title: MessageContext Best Practices
description: Performance best practices for IMessageContext usage
---

# MessageContext Best Practices

This guide covers performance optimization patterns for `IMessageContext` usage in high-throughput scenarios.

## Before You Start

- **.NET 10.0**
- Familiarity with [message context](../core-concepts/message-context.md) and [actions and handlers](../core-concepts/actions-and-handlers.md)

## Core Properties vs Features vs Items

`IMessageContext` has three levels of data access with different performance characteristics:

| Access Method | Measured | Use Case |
|---------------|----------|----------|
| Core property (`CorrelationId`, `MessageId`) | 0.01-0.22 ns — at the resolution limit | Properties on the interface itself |
| Feature extension (e.g., `GetTenantId()`) | 2.50-3.18 ns | Cross-cutting concerns via typed features |
| Items dictionary (`Items["key"]`) | 2.40-3.97 ns | Transport-specific and user-defined data |
| Typed item (`GetItem<T>()`) | 2.50-3.22 ns | The same storage, with a type check |

Measured 2026-12-02, `MessageContextBenchmarks`, BenchmarkDotNet 0.15.8 on .NET 10.0.15 /
SDK 10.0.404, i9-14900K. Each figure is the median of three independent processes, each of which
executed all 29 methods; the ranges span those three. **Every method allocated 0 B.** Per-process
figures, binary hashes and the exact commands are in the
[proof sheet](https://github.com/TrigintaFaces/Excalibur/blob/main/benchmarks/baselines/net10.0/message-context-20261202/README.md).

**Read the core-property figure as effectively free, not as a precise value.** At 3.2 GHz, 0.0088 ns
is far below one cycle and one process reported exactly 0.0000 ns — these are field reads the JIT can
hoist out of the measured loop. Do not compute a ratio against them.

**The three non-trivial tiers sit within about 1.6x of each other**, so none of them is the reason a
dispatch is slow. Choose features for type safety and intent, and the Items dictionary for
transport-specific or user-defined data, rather than for a speed difference these figures do not
support.

The previous snapshot here was 2026-09-04 on .NET 10.0.11, where the feature and Items tiers measured
5.7-7.7 ns and 5.7-6.9 ns. The runtime differs between the two epochs, so **the improvement is not
attributed to framework changes** — see the proof sheet for why the direction is suggestive but
unestablished.

### Core Properties (Direct on Interface)

These 7 properties are on the interface and use direct property access:

```csharp
context.MessageId           // string?
context.CorrelationId       // string?
context.CausationId         // string?
context.Message             // IDispatchMessage?
context.RequestServices     // IServiceProvider
context.Items               // IDictionary<string, object>
context.Features            // IDictionary<Type, object>
```

### Feature Extensions (Cross-Cutting Concerns)

Cross-cutting concerns are accessed via typed feature interfaces. Cache the feature reference when accessing multiple properties:

Retain a feature reference only while that feature is not replaced. Caching the reference can still
observe changes to its properties; caching a property value instead takes a snapshot. Hoist a tenant
value out of a loop only when it must remain unchanged for that operation.

```csharp
using Excalibur.Dispatch.Features;

// Good - cache the feature reference
var processing = context.GetOrCreateProcessingFeature();
processing.ProcessingAttempts++;
processing.IsRetry = processing.ProcessingAttempts > 1;
processing.FirstAttemptTime ??= DateTimeOffset.UtcNow;

// Good - single read via convenience extension
var isRetry = context.GetIsRetry();

// Avoid - repeated feature lookups in a loop
for (int i = 0; i < items.Count; i++)
{
    // Each call does a dictionary lookup
    Process(items[i], context.GetTenantId()); // Avoid in tight loops
}

// Better - cache outside the loop
var tenantId = context.GetTenantId();
for (int i = 0; i < items.Count; i++)
{
    Process(items[i], tenantId);
}
```

### Items Dictionary (Transport-Specific)

Use Items for transport-specific and user-defined data only:

```csharp
// Transport-specific (prefix with transport name)
context.Items["rabbitmq.exchange"] = exchange;
context.Items["rabbitmq.deliveryTag"] = deliveryTag;

// Framework-internal illustration; applications must not write reserved Dispatch: keys
context.Items["Dispatch:OriginalResult"] = result;

// CloudEvents (prefix with "ce.")
context.Items["ce.type"] = eventType;

// Custom application (prefix with app name)
context.Items["MyApp.CustomData"] = data;
```

## Middleware Patterns

### Short-Circuit Early

Check conditions before expensive operations:

Reuse `ValidationPassed` only for the same unchanged message and applicable validation rules.
If either changes, perform the required validation again.

```csharp
public async ValueTask<IMessageResult> InvokeAsync(
    IDispatchMessage message, IMessageContext context,
    DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
{
    // Fast check first via feature extension
    if (context.GetValidationPassed())
    {
        return await nextDelegate(message, context, cancellationToken);
    }

    // Expensive validation only if needed
    var isValid = await ValidateAsync(message);
    var validation = context.GetOrCreateValidationFeature();
    validation.ValidationPassed = isValid;
    validation.ValidationTimestamp = DateTimeOffset.UtcNow;

    if (isValid)
    {
        return await nextDelegate(message, context, cancellationToken);
    }

    return MessageResult.Failed("Validation failed");
}
```

### Cache Feature References

When a middleware reads and writes multiple feature properties, get the feature once:

```csharp
// Good - single feature lookup
var processing = context.GetOrCreateProcessingFeature();
processing.ProcessingAttempts++;
processing.IsRetry = processing.ProcessingAttempts > 1;
processing.FirstAttemptTime ??= DateTimeOffset.UtcNow;
```

## Context Propagation

### Automatic Propagation

`CreateChildContext()` automatically propagates cross-cutting concerns:

```csharp
var childContext = context.CreateChildContext();
// Propagated: CorrelationId, IMessageIdentityFeature, IMessageRoutingFeature.Source
// Set: CausationId = parent.MessageId, new MessageId
// NOT copied: Items, processing/validation/timeout features
```

### What's NOT Propagated

Feature state resets for each child context:
- Processing feature starts fresh (attempts = 0, isRetry = false)
- Validation feature starts fresh (passed = false)
- Transaction feature starts null

This is intentional -- each message tracks its own processing state.

## Memory Considerations

### Don't Store Large Objects in Items

Items dictionary values are stored by reference, but large object graphs:
- Increase memory pressure
- Extend the lifetime of referenced objects until the entry or context releases them
- May prevent objects from being collected

```csharp
// Bad - storing large objects
context.Items["FullResponse"] = largeResponseObject;

// Alternative - store an ID; account for lookup/I/O costs when fetching later
context.Items["ResponseId"] = responseId;
```

### Clear Temporary Data

If you add temporary Items, consider removing them. This example requires an exclusively owned,
previously absent key. If a caller already owns the key, preserve and restore its prior value instead;
unconditional removal would destroy caller state.

```csharp
try
{
    context.Items["temp.data"] = tempData;
    await ProcessAsync(context);
}
finally
{
    context.Items.Remove("temp.data");
}
```

## Benchmarks

Extrapolated from the September 2026 historical measurements above to 100K messages/second. These are arithmetic, not a
throughput benchmark; this extrapolation supplies no throughput measurement:

| Pattern | Illustrative sum of elapsed costs at 100K msg/s |
|---------|-----------------------------------|
| 1 core property read | Not reliably resolved |
| 1 feature extension read | ~0.7 ms |
| 1 Items dictionary read | ~0.6 ms |
| 10 core property reads | Not reliably resolved |
| 10 feature extension reads | ~7 ms |
| 10 Items dictionary reads | ~6 ms |

For those September inputs, at 100K messages/second, ten feature reads per message would cost single-digit
milliseconds of summed elapsed time per second; this is not measured CPU consumption or a current-release cost guarantee. Consider retaining a feature reference for repeated access; measure any performance benefit in the application.

## Summary

1. **Use core properties** for MessageId, CorrelationId, CausationId (direct on interface)
2. **Use feature extensions** for cross-cutting concerns (identity, processing, validation, etc.)
3. **Cache feature references** when accessing multiple properties from the same feature
4. **Use Items** for transport-specific and user-defined data only
5. **Prefix Items keys** to avoid collisions
6. **Short-circuit early** to avoid unnecessary work
7. **Don't store large objects** in Items

## See Also

- [Message Context](../core-concepts/message-context.md) - Core concepts and API reference for IMessageContext
- [Auto-Freeze](./auto-freeze.md) - Automatic FrozenDictionary cache optimization on startup
- [Performance Overview](./index.md) - Full performance guide and optimization strategies

## Next Steps

- [MessageContext Design](../architecture/messagecontext-design.md) - Architecture details
- [MessageContext Items Usage](../architecture/messagecontext-items-usage.md) - Items dictionary guidance
