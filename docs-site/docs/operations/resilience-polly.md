---
sidebar_position: 3
title: Polly Resilience
description: Full Excalibur.Dispatch.Resilience.Polly API — circuit breakers, retry, timeout, bulkhead, and graceful degradation.
---

# Polly Resilience

`Excalibur.Dispatch.Resilience.Polly` provides retry, circuit breaker, timeout, bulkhead, and graceful degradation services built on [Polly](https://github.com/App-vNext/Polly). Register policies, then execute them at the dependency boundary that needs protection. Service registration alone does not install retry middleware or wrap every handler.

For provider-level operational resilience (transient error handling per database), see [Operational Resilience](./resilience.md).

## Before You Start

- Install `Excalibur.Dispatch.Resilience.Polly` (see [Installation](#installation))
- Register the Dispatch pipeline with `AddDispatch()` (see [Getting Started](../getting-started/index.md))
- Understand the three circuit breaker states: **Closed** (normal), **Open** (rejecting), **Half-Open** (testing recovery)

## Installation

```bash
dotnet add package Excalibur.Dispatch.Resilience.Polly
```

## Quick Start

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Register resilience services; consume policies explicitly where needed.
    dispatch.UseResilience();
});
```

## Registration Options

### Pipeline Integration

```csharp
using Microsoft.Extensions.DependencyInjection;

// Register resilience services
dispatch.UseResilience();

// Replace default implementations with Polly adapters
dispatch.UsePollyResilienceAdapters(options =>
{
    // Configure retry
    options.RetryOptions = new PollyRetryOptions
    {
        MaxRetryAttempts = 3,
    };
});
```

### Standalone Service Collection Registration

These methods are also available for registering Polly services outside the builder:

```csharp
using Microsoft.Extensions.DependencyInjection;

// Add all Polly resilience services (standalone)
services.AddPollyResilience(configuration);

// Add named circuit breaker
services.AddPollyCircuitBreaker("orders-cb", options =>
{
    options.MinimumThroughput = 5;
    options.BreakDuration = TimeSpan.FromSeconds(60);
    options.OperationTimeout = TimeSpan.FromSeconds(5);
});

// Add named retry policy
services.AddPollyRetryPolicy("transient-retry", options =>
{
    options.MaxRetryAttempts = 3;
    options.BaseDelay = TimeSpan.FromMilliseconds(200);
    options.BackoffStrategy = BackoffStrategy.Exponential;
    options.UseJitter = true;
});
```

The name is not decorative. Each named policy is registered as a **keyed** service and carries its own
options, so you resolve it by the same name — exactly as you would a named circuit breaker:

```csharp
// Constructor injection
public sealed class OrderHandler(
    [FromKeyedServices("transient-retry")] IRetryPolicy retryPolicy)
{
    // ...
}

// Or from a provider
var retry = serviceProvider.GetRequiredKeyedService<IRetryPolicy>("transient-retry");
```

Named registration preserves any separately registered **unkeyed** `IRetryPolicy`; it does not create or
replace that default. Resolve the policy by its configured key. Different names have independent options.

`MaxRetryAttempts` counts retries after the initial attempt. Set it to `0` to execute once without a
retry strategy; delay, jitter, and the retry predicate are then unused.

The Polly retry adapter maps `Fixed`, `Linear`, and `Exponential` to Polly's corresponding delay types.
Each `BackoffStrategy` member maps one-to-one onto Polly's `DelayBackoffType`, and the mapping is
exhaustive — an unmapped value is refused rather than reinterpreted. It previously fell back to
exponential, which meant a configured strategy could be silently replaced with a different curve.
Polly's exponential jitter uses DecorrelatedJitterBackoffV2, so this adapter does not promise the AWS
uniform full-jitter formula. See [Polly retry strategies](https://www.pollydocs.org/strategies/retry).

```csharp
options.BackoffStrategy = BackoffStrategy.Exponential;
options.UseJitter = true;
options.MaxDelay = TimeSpan.FromSeconds(10);
```

The default retry predicate excludes cancellation. An explicit `ShouldRetry` predicate may select an
attempt-local cancellation while the caller remains active; caller cancellation still stops the pipeline.
Tenant-isolation violations remain excluded even when a custom predicate selects them.

### Named Polly pipelines

`AddDispatchResilience` registers a Polly v8 pipeline under a name in Polly's pipeline registry
(`AddResiliencePipeline` from `Polly.Extensions`). Resolve it with `ResiliencePipelineProvider<string>`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Registry;
using Polly.Retry;

services.AddDispatchResilience("inventory-api", builder =>
{
    builder.AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 3 });
    builder.AddTimeout(TimeSpan.FromSeconds(10));
});

var pipeline = serviceProvider
    .GetRequiredService<ResiliencePipelineProvider<string>>()
    .GetPipeline("inventory-api");
```

The registry builds the pipeline on first resolution. It uses the `TimeProvider` registered in the
container, if any, and attaches Polly's telemetry: the `Polly` meter publishes
`resilience.polly.strategy.events`, `resilience.polly.strategy.attempt.duration` and
`resilience.polly.pipeline.duration`, tagged with `pipeline.name`, and strategy events are logged through
the registered `ILoggerFactory`. To export the metrics, add the `Polly` meter to your OpenTelemetry
configuration (`metrics.AddMeter("Polly")`). `GetPipeline` throws `KeyNotFoundException` for a name that
was never registered. See [Polly telemetry](https://www.pollydocs.org/advanced/telemetry).

The policies this package registers are built the same way. `AddPollyResilience`, `AddPollyRetryPolicy`,
`AddRetryPolicyWithJitter`, `AddPollyCircuitBreaker`, `AddBulkhead`, `AddHedgingPolicy` and
`AddPollyResilienceAdapters` build each pipeline from Polly's registry builder, so retry delays, circuit
break durations, bulkhead timeouts, hedging delays, `LastOpenedAt` and state-change timestamps all read the
container's `TimeProvider`, and each strategy event is published on the `Polly` meter under these
`pipeline.name` values, with the policy, circuit, transport or bulkhead name as `pipeline.instance`:

| Policy | `pipeline.name` |
|---|---|
| `PollyRetryPolicyAdapter` | `Excalibur.Dispatch.Retry` |
| `PollyCircuitBreakerPolicyAdapter`, including each circuit of `PollyTransportCircuitBreakerRegistry` | `Excalibur.Dispatch.CircuitBreaker` |
| `BulkheadPolicy` | `Excalibur.Dispatch.Bulkhead` |
| `HedgingPolicy` | `Excalibur.Dispatch.Hedging` |

A policy you construct yourself with `new` has no container, so it uses Polly's defaults: the system clock
and no telemetry.

## Circuit Breaker

### CircuitState

A single canonical `CircuitState` enum is defined in `Excalibur.Dispatch.Resilience`:

```csharp
namespace Excalibur.Dispatch.Resilience;

public enum CircuitState
{
    Closed = 0,   // Normal operation, requests flow through
    Open = 1,     // Failure threshold exceeded, requests rejected
    HalfOpen = 2  // Testing recovery, limited requests allowed
}
```

### ICircuitBreakerPolicy

The local circuit breaker policy interface (5 members):

```csharp
using Excalibur.Dispatch.Resilience;

public interface ICircuitBreakerPolicy
{
    CircuitState State { get; }

    Task<TResult> ExecuteAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken);

    void RecordSuccess();
    void RecordFailure(Exception? exception = null);
    void Reset();
}
```

**Usage:**

```csharp
using Excalibur.Dispatch.Resilience;

using Dapper;
var result = await circuitBreaker.ExecuteAsync(
    async ct => await httpClient.GetStringAsync("/api/orders", ct),
    cancellationToken);
```

### Diagnostics and Events via GetService()

Diagnostic properties and state-change events are accessed through sub-interfaces using the `GetService()` pattern, keeping the core interface minimal:

Test the policy for the optional interfaces directly. A policy that measures nothing does not
implement `ICircuitBreakerDiagnostics`, so a failed test means no breaker is installed — which is a
different thing from a breaker that is installed and closed:

```csharp
using Excalibur.Dispatch.Resilience;

if (circuitBreaker is ICircuitBreakerDiagnostics diagnostics)
{
    Console.WriteLine($"Consecutive failures: {diagnostics.ConsecutiveFailures}");
    Console.WriteLine($"Last opened: {diagnostics.LastOpenedAt}");
}
else
{
    Console.WriteLine("No circuit breaker is installed; nothing is being measured.");
}

if (circuitBreaker is ICircuitBreakerEvents events)
{
    events.StateChanged += (sender, args) =>
        Console.WriteLine($"Circuit state changed: {args}");
}
```

**ICircuitBreakerDiagnostics:**

| Member | Type | Description |
|--------|------|-------------|
| `ConsecutiveFailures` | `int` | Failures since the last success |
| `LastOpenedAt` | `DateTimeOffset?` | When the circuit was last opened |

**ICircuitBreakerEvents:**

| Member | Type | Description |
|--------|------|-------------|
| `StateChanged` | `EventHandler<CircuitStateChangedEventArgs>?` | Raised on circuit state transitions |

### Named Circuit Breakers

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddPollyCircuitBreaker("payment-service", options =>
{
    options.MinimumThroughput = 5;
    options.FailureRatio = 0.5;
    options.SamplingDuration = TimeSpan.FromSeconds(30);
    options.BreakDuration = TimeSpan.FromSeconds(60);
    options.OperationTimeout = TimeSpan.FromSeconds(5);
});
```

This breaker opens on a **failure proportion measured over a rolling window**, not on a run of
consecutive failures:

| Setting | Default | Meaning on this breaker |
| --- | --- | --- |
| `MinimumThroughput` | `5` | Minimum calls that must be observed within `SamplingDuration` before `FailureRatio` is evaluated at all. Must be at least 2 — a proportion needs two calls to exist, and a lower value is rejected at construction. |
| `FailureRatio` | `0.5` | Proportion of observed calls that must have failed for the circuit to open. |
| `SamplingDuration` | 30s | The rolling window the proportion is measured over. Minimum 500 ms. |

The practical consequence is worth stating plainly: a run of failures that is diluted by enough
successes inside the same window keeps the proportion below `FailureRatio`, and the circuit stays
closed. If you want the circuit to open on a run of consecutive failures regardless of surrounding
traffic, use the count-based circuit breaker policy rather than this one — it opens on
`ConsecutiveFailureThreshold` consecutive failures and accepts a threshold of 1.

The named circuit breaker admits **one** trial call while half-open and closes if it succeeds. That
is not configurable, and it is a different type from `DistributedCircuitBreakerOptions` below, which
*does* expose `SuccessThresholdToClose` because it implements consecutive-success closing itself.

```csharp
```

### Distributed Circuit Breaker

For multi-instance deployments, `IDistributedCircuitBreaker` shares circuit state across instances
(5 members):

```csharp
using Excalibur.Dispatch.Resilience.Polly;

public interface IDistributedCircuitBreaker
{
    Task<CircuitState> GetStateAsync(CancellationToken cancellationToken);

    Task<T> ExecuteAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken);

    Task RecordSuccessAsync(CancellationToken cancellationToken);
    Task RecordFailureAsync(CancellationToken cancellationToken, Exception? exception = null);
    Task ResetAsync(CancellationToken cancellationToken);
}
```

**Registration.** Register a cross-instance cache *before* the breaker, and resolve the breaker by
name:

Register `AddDistributedCircuitBreaker` to enable this service. Its options have no `Enabled` switch;
omit the registration when the application does not need a distributed breaker.

```csharp
builder.Services.AddStackExchangeRedisCache(options =>
    options.Configuration = builder.Configuration.GetConnectionString("Redis"));

builder.Services.AddDistributedCircuitBreaker("payments", options =>
{
    options.ConsecutiveFailureThreshold = 5;
    options.BreakDuration = TimeSpan.FromSeconds(30);
});

// ...
var breaker = serviceProvider.GetRequiredKeyedService<IDistributedCircuitBreaker>("payments");
```

`AddDistributedCircuitBreaker` does not register a cache of its own. If no `IDistributedCache` is
registered, or the one registered is the in-process `AddDistributedMemoryCache()`, the host **fails at
startup** and the message names the remedy. That is deliberate: an in-process cache is not shared
between instances, so every replica would trip its own circuit and never observe another's — a
per-instance breaker behind a name that promises coordination, with nothing at runtime to reveal it.
For a deliberately per-instance breaker, use `AddPollyCircuitBreaker` instead.

:::info What is shared, and what is not
**Shared:** the circuit state. When any instance trips, it writes `Open` to the store and every other
instance short-circuits on its next call, so a failing dependency is shed fleet-wide rather than by each
replica in turn. Recovery is shared the same way — the first instance past `BreakDuration` moves the
shared state to half-open, and the successes that close it are visible to all.

**Not shared:** the counting that decides *when* to trip. Each instance evaluates `FailureRatio`,
`MinimumThroughput`, `SamplingDuration` and `ConsecutiveFailureThreshold` over its own traffic, so those
thresholds are **per-instance, not fleet-wide totals**. Size them against the traffic one replica sees,
not the traffic all of them see together.

This is a property of the store, not an omission. `IDistributedCache` exposes only Get, Set and Remove —
no atomic increment and no compare-and-swap — so a shared counter could only be maintained by a
read-modify-write that loses updates between instances. Under that scheme the breaker under-counts and
opens late or never, which is the failure it exists to prevent. A per-instance count is exact and its
meaning is stated; a shared count over this abstraction would be neither.
:::

**Configuration:**

```json
{
  "Resilience": {
    "DistributedCircuitBreaker": {
      "SyncInterval": "00:00:05",
      "FailureRatio": 0.5,
      "MinimumThroughput": 10,
      "SamplingDuration": "00:00:30",
      "BreakDuration": "00:00:30",
      "ConsecutiveFailureThreshold": 5,
      "SuccessThresholdToClose": 3
    }
  }
}
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `FailureRatio` | `double` | `0.5` | Failure ratio (0.0–1.0) within the rolling `SamplingDuration` window that trips the circuit to **Open** |
| `MinimumThroughput` | `int` | `10` | Minimum number of attempts that must accrue **within the `SamplingDuration` window** before the failure ratio is evaluated. Below this throughput the circuit never opens on ratio (avoids tripping on a handful of early failures) |
| `SamplingDuration` | `TimeSpan` | 30s | Rolling window over which the failure ratio is measured |
| `BreakDuration` | `TimeSpan` | 30s | How long the circuit stays **Open** before the next call is allowed through as a probe (transition to **Half-Open**) |
| `ConsecutiveFailureThreshold` | `int` | `5` | Consecutive failures that trip the circuit to **Open**, independent of the windowed ratio |
| `SuccessThresholdToClose` | `int` | `3` | Consecutive successes required while **Half-Open** to recover to **Closed** |

:::info Failure ratio is windowed, not lifetime-cumulative
The circuit opens when, **within the rolling `SamplingDuration` window**, at least `MinimumThroughput`
attempts have accumulated **and** the failure ratio meets or exceeds `FailureRatio` (mirroring Polly v8's
`CircuitBreakerStrategyOptions`). Lifetime-cumulative counts do not trip the ratio path — only attempts
inside the current window count. The `ConsecutiveFailureThreshold` path is independent and trips on a run
of consecutive failures regardless of throughput.
:::

:::info Half-Open → Closed recovery
After `BreakDuration` elapses the breaker admits a probe call (**Half-Open**). Each
`RecordSuccessAsync` increments a consecutive-success counter and resets it to zero on any failure;
once `SuccessThresholdToClose` **consecutive** successes are recorded while Half-Open, the circuit
transitions back to **Closed** automatically. (A single in-flight failure during Half-Open resets the
counter and re-opens the circuit.) Recovery is keyed off the breaker's own `ConsecutiveSuccesses`
metric, so a long-running service recovers correctly rather than getting stuck Half-Open.
:::

### Transport Circuit Breaker Registry

`ITransportCircuitBreakerRegistry` manages per-transport circuit breakers so that failures in one transport do not affect others (3 members):

```csharp
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Options.Resilience;

public interface ITransportCircuitBreakerRegistry
{
    ICircuitBreakerPolicy GetOrCreate(string transportName);
    ICircuitBreakerPolicy GetOrCreate(string transportName, CircuitBreakerOptions options);
    ICircuitBreakerPolicy? TryGet(string transportName);
}
```

:::caution The registry holds at most 1024 distinct circuits

Once 1024 circuits exist, the registry makes room for a new key by evicting an existing circuit, so the
map cannot grow without bound. Every key still gets its own circuit: a circuit is never shared between
keys, and a key `GetOrCreate(...)` returned a circuit for is stored, so `TryGet(...)` finds that same circuit until it is evicted.

It evicts the least recently used circuit that is **idle** — closed and carrying no consecutive
failures. **If no circuit is idle, it evicts the least recently used one whatever its state**, including
one that is open or half-open. The key that loses its circuit gets a fresh, closed one next time, so its
failure history is lost and it can be called again before its dependency has recovered. Keeping the
number of keys well under the cap is what prevents that.

This matters when the key is derived from the message. `CircuitBreakerOptions.CircuitKeySelector` is
a `Func<IDispatchMessage, string>` you supply, so a selector returning a tenant id, a route or any
other high-cardinality value can exceed the cap. **Return a bounded set of keys** — bucket by route
family or tenant tier rather than by identity. Transport names, the intended use of this registry,
are naturally far below the cap.

`GetAllStates()` reports one entry per key currently held. An evicted key simply disappears from it
until it is used again.

:::

**Usage:**

```csharp
using Excalibur.Dispatch.Resilience;

// Get or create a circuit breaker for a specific transport
var breaker = registry.GetOrCreate("RabbitMQ");
var state = breaker.State; // Closed, Open, or HalfOpen

// With custom options
var customBreaker = registry.GetOrCreate("AzureServiceBus", new CircuitBreakerOptions
{
    MinimumThroughput = 3,
    BreakDuration = TimeSpan.FromSeconds(30)
});
```

**Diagnostics via GetService():**

Administrative operations are on a separate `ITransportCircuitBreakerDiagnostics` interface:

```csharp
using Excalibur.Dispatch.Resilience;

// A registry is not obliged to expose diagnostics, so test the instance for the facet.
// The registries shipped in the box implement it.
if (registry is ITransportCircuitBreakerDiagnostics diagnostics)
{
    var count = diagnostics.Count;
    var states = diagnostics.GetAllStates();
    var names = diagnostics.GetTransportNames();

    await diagnostics.ResetAllAsync(cancellationToken);
    diagnostics.Remove("OldTransport");
}
```

| Member | Return Type | Description |
|--------|-------------|-------------|
| `Count` | `int` | Number of registered circuit breakers |
| `Remove(string)` | `bool` | Remove a transport's circuit breaker |
| `ResetAllAsync(CancellationToken)` | `Task` | Reset all circuit breakers to Closed |
| `GetAllStates()` | `IReadOnlyDictionary<string, CircuitState>` | States of all registered breakers |
| `GetTransportNames()` | `IEnumerable<string>` | Names of all registered transports |

## Policy Types

### Retry

Automatic retry with configurable backoff for transient failures:

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddPollyRetryPolicy("my-retry", options =>
{
    options.MaxRetryAttempts = 3;
    options.BaseDelay = TimeSpan.FromMilliseconds(200);
    options.BackoffStrategy = BackoffStrategy.Exponential;  // nominal 200ms, 400ms, 800ms before jitter
    options.UseJitter = true;                               // Decorrelated jitter
});
```

Resolve this named policy with `GetRequiredKeyedService<IRetryPolicy>("my-retry")`.
To replace the unkeyed default instead, use `AddPollyResilienceAdapters` on the service collection or
`UsePollyResilienceAdapters` on the Dispatch builder.

### Timeout

Prevent operations from blocking indefinitely:

```json
{
  "Resilience": {
    "Timeouts": {
      "DefaultTimeout": "00:00:30",
      "OperationTimeouts": {
        "database-query": "00:00:10",
        "external-api": "00:01:00"
      }
    }
  }
}
```

`ITimeoutManager` and `TimeoutManager` manage named timeout policies per operation type.

### Bulkhead

Limit concurrent executions to prevent resource exhaustion. A bulkhead admits up to `MaxConcurrency`
operations to run simultaneously; additional callers wait in a bounded queue of up to `MaxQueueLength`
waiters, and callers beyond that are rejected immediately with a `BulkheadRejectedException`.

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddBulkhead("external-api", options =>
{
    options.MaxConcurrency = 10;  // concurrent executions allowed (default 10)
    options.MaxQueueLength = 50;  // additional callers allowed to wait (default 50)
    options.OperationTimeout = TimeSpan.FromSeconds(5);
});
```

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `MaxConcurrency` | `int` | `10` | Maximum operations executing concurrently (must be ≥ 1) |
| `MaxQueueLength` | `int` | `50` | Maximum callers allowed to wait for a slot (must be ≥ 0) |
| `AllowQueueing` | `bool` | `true` | Whether callers may wait at all. Set `false` to reject immediately once `MaxConcurrency` is reached, ignoring `MaxQueueLength` |
| `OperationTimeout` | `TimeSpan` | `00:00:30` | Timeout for an admitted operation; queue waiting is governed by the caller token |

:::info `MaxQueueLength` is a hard admission bound, and the queue is FIFO
Admission is handled by `System.Threading.RateLimiting.ConcurrencyLimiter`, so the bound holds under
contention rather than depending on a check-then-act gate: a caller arriving when the queue is full is
rejected immediately with `BulkheadRejectedException`, and the waiter count surfaced through
`BulkheadMetrics.QueueLength` and `HasCapacity` reflects the limiter's own accounting.

Waiters are admitted oldest-first, so the queue is FIFO. A caller already waiting is never evicted to
make room for one that arrives later — the newcomer is rejected instead.
:::

Resolve the public policy by key and pass its execution token to the downstream operation:

```csharp
var bulkhead = serviceProvider.GetRequiredKeyedService<IBulkheadPolicy>("external-api");
var response = await bulkhead.ExecuteAsync(
    ct => httpClient.GetStringAsync("https://example.com/catalog", ct), callerToken);
```

The callback must honor that token for cooperative timeout cancellation. The legacy `Func<Task<T>>`
overload cannot supply the timeout token to the operation. Cancellation does not forcibly stop code that
ignores its token.

### Graceful Degradation

Graceful degradation returns reduced or cached responses when dependencies are unavailable. Configuration uses a collection-based `Levels` pattern (following Polly v8 `RetryStrategyOptions` as reference):

```csharp
using Excalibur.Dispatch.Resilience.Polly;

public sealed class GracefulDegradationOptions
{
    public bool EnableAutoAdjustment { get; set; } = true;
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan MinimumLevelDuration { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan ErrorRateWindow { get; set; } = TimeSpan.FromMinutes(1);
    public int ErrorRateWindowBuckets { get; set; } = 6;
    public List<DegradationLevelConfig> Levels { get; set; } = DefaultLevels();
}

public record DegradationLevelConfig(
    string Name,
    int PriorityThreshold,
    double ErrorRateThreshold,
    double CpuThreshold,
    double MemoryThreshold);
```

**Core properties:**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `EnableAutoAdjustment` | `bool` | `true` | Allow automatic level changes based on health |
| `HealthCheckInterval` | `TimeSpan` | 30s | Cadence between health evaluation cycles |
| `MinimumLevelDuration` | `TimeSpan` | 1m | Minimum time before a level can be reevaluated |
| `ErrorRateWindow` | `TimeSpan` | 1m | Sliding window over which the auto-degradation error rate is measured |
| `ErrorRateWindowBuckets` | `int` | `6` | Number of buckets the `ErrorRateWindow` is divided into (rollover granularity) |
| `Levels` | `List<DegradationLevelConfig>` | 5 defaults | Ordered degradation level configurations |

:::info Error rate is windowed, not lifetime-cumulative
Auto-degradation evaluates the error rate over a **sliding `ErrorRateWindow`** (a Polly v8-style
rolling-health window divided into `ErrorRateWindowBuckets` buckets), not a lifetime-cumulative
ratio. Previously the error rate was computed from process-lifetime totals, so in a long-running
service the ever-growing denominator meant a recent burst of failures could no longer move the ratio
and error-rate auto-degradation effectively stopped firing after warm-up. With the rolling window, a
recent burst of failures triggers degradation regardless of process uptime, while old failures age
out as the window advances. CPU and memory signals are unchanged.

Tuning: a larger `ErrorRateWindow` smooths the signal (slower to react, slower to recover); more
`ErrorRateWindowBuckets` ages out old samples more granularly. It is **recommended** (but not
required) that `ErrorRateWindow >= HealthCheckInterval` so each health check sees a fully-covered
window — a shorter window is valid but leaves an inter-check blind spot.
:::

:::note Startup validation (`ValidateOnStart`)
When you bind `GracefulDegradationOptions` from configuration or via `ConfigureGracefulDegradation`,
an `IValidateOptions<GracefulDegradationOptions>` runs at host startup and fails fast if
`HealthCheckInterval <= TimeSpan.Zero`, `ErrorRateWindow <= TimeSpan.Zero`, or
`ErrorRateWindowBuckets < 1`.
:::

**Default levels:**

| Name | Priority Threshold | Error Rate | CPU | Memory |
|------|-------------------|------------|-----|--------|
| Minor | 10 | 1% | 60% | 60% |
| Moderate | 30 | 5% | 70% | 70% |
| Major | 50 | 10% | 80% | 80% |
| Severe | 70 | 25% | 90% | 90% |
| Emergency | 100 | 50% | 95% | 95% |

**Configuration via appsettings.json:**

```json
{
  "Resilience": {
    "GracefulDegradation": {
      "EnableAutoAdjustment": true,
      "HealthCheckInterval": "00:00:30",
      "MinimumLevelDuration": "00:01:00",
      "ErrorRateWindow": "00:01:00",
      "ErrorRateWindowBuckets": 6
    }
  }
}
```

`IGracefulDegradationService` provides fallback behavior when primary operations fail, returning cached or default responses.

## Polly Adapter Replacements

`AddPollyResilienceAdapters()` replaces default implementations with Polly-based adapters:

| Interface | Default | Polly Adapter |
|-----------|---------|---------------|
| `IRetryPolicy` | Built-in | `PollyRetryPolicyAdapter` |
| `ICircuitBreakerPolicy` | Built-in | `PollyCircuitBreakerPolicyAdapter` |
| `IBackoffCalculator` | Built-in | Polly adapter (internal, resolved via DI) |
| `ITransportCircuitBreakerRegistry` | Built-in | `PollyTransportCircuitBreakerRegistry` |

## Configuration

```json
{
  "Resilience": {
    "Timeouts": {
      "DefaultTimeout": "00:00:30"
    },
    "GracefulDegradation": {
      "EnableAutoAdjustment": true,
      "HealthCheckInterval": "00:00:30",
      "ErrorRateWindow": "00:01:00",
      "ErrorRateWindowBuckets": 6
    },
    "DistributedCircuitBreaker": {
      "SyncInterval": "00:00:05",
      "FailureRatio": 0.5,
      "MinimumThroughput": 10,
      "SamplingDuration": "00:00:30",
      "BreakDuration": "00:00:30",
      "ConsecutiveFailureThreshold": 5,
      "SuccessThresholdToClose": 3
    }
  }
}
```

## Policy Composition

Compose policies at the dependency boundary that owns the operation:

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

    // Add Polly with all adapters
    dispatch.UsePollyResilienceAdapters(options =>
    {
        options.RetryOptions = new PollyRetryOptions
        {
            MaxRetryAttempts = 3,
        };
    });
});

// Named policies for specific operations
services.AddPollyCircuitBreaker("external-api", options =>
{
    options.MinimumThroughput = 3;
    options.BreakDuration = TimeSpan.FromSeconds(30);
});

services.AddPollyRetryPolicy("idempotent-ops", options =>
{
    options.MaxRetryAttempts = 5;
    options.BackoffStrategy = BackoffStrategy.Exponential;
    options.UseJitter = true;
});
```

### Retry ownership

When `RetryMiddleware` owns a dispatch, the final bus invocation does not add its own retry budget.
Standalone bus policies retain their configured retries. Fanout remembers successful destinations within
that logical retry sequence and retries only transient failures; permanent failures remain in the final
aggregate outcome. A new dispatch starts a new sequence, even when the same context is reused.

At retry exhaustion, `RetryMiddleware` preserves the final attempt's outcome. A returned failed result
is returned unchanged, even if an earlier attempt threw; a final thrown exception propagates as the same
exception instance, even if an earlier attempt returned a failed result. An earlier exception does not
replace the final returned result.

This does not establish whether a remote write committed before a timeout. Use an idempotency key or a
dependency-specific outcome check before replaying operations with ambiguous effects. Independently
cloning a failed result can lose its classification provenance, although completed or permanent fanout
destinations remain protected from another publication within the sequence.

The [RetryAndCircuitBreaker sample](https://github.com/TrigintaFaces/Excalibur/blob/main/samples/04-reliability/RetryAndCircuitBreaker/README.md)
executes the named policies against controlled downstream calls. Its `--verify` mode checks retry budgets,
breaker refusal, explicit reset recovery, timeout cancellation, and actual effect counts.

## See Also

- [Operational Resilience](./resilience.md) -- Provider-level transient error handling
- [Observability](../observability/index.md) -- Monitor resilience metrics
- [Middleware Pipeline](../middleware/index.md) -- How resilience integrates with the pipeline
- [Health Checks](../observability/health-checks.md) -- Monitor circuit breaker and service health
