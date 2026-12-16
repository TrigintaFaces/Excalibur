---
sidebar_position: 3
title: Error Handling & Recovery Guide
description: Understanding how message failures are handled through retries, circuit breakers, dead letter queues, and recovery
---

# Error Handling & Recovery Guide

Every message in a distributed system can fail. Networks drop, databases lock, external APIs time out, and services crash. The question is not whether failures will happen, but what happens to the message when they do.

This guide explains the complete failure lifecycle in Excalibur.Dispatch: from the first failed attempt, through retries and circuit breakers, into the dead letter queue, and back out via recovery. Understanding how these features compose is the key to building a system that handles failure gracefully.

## Before You Start

- **.NET 10.0**
- Install the required package:
  ```bash
  dotnet add package Excalibur.Dispatch
  ```
- Familiarity with [pipeline concepts](../pipeline/index.md) and [dead letter queues](./dead-letter.md)

## Why Messages Fail

Message processing failures fall into two categories, and the distinction matters because it determines the correct response.

### Transient Failures

Temporary problems that resolve on their own. Retrying is the correct response.

- Database connection timeout
- Network blip to an external API
- SQL deadlock between concurrent transactions
- Cloud service throttling (HTTP 429)
- Temporary resource exhaustion

### Permanent Failures

Problems that will never resolve by retrying. Continuing to retry wastes resources and delays other messages.

- Message payload cannot be deserialized (corrupt or wrong schema)
- No handler registered for the message type — this one is not retried at all: it throws
  `HandlerNotRegisteredException`, which `UseRetry()`, `UseExceptionMapping()` and `UseCircuitBreaker()`
  deliberately let through rather than converting to a failed result
- Business rule violation (order amount is negative)
- Authorization failed (invalid credentials)
- External resource permanently gone (HTTP 404/410)

The framework's job is to retry transient failures, stop retrying permanent failures quickly, and capture everything that fails for later analysis.

## The Failure Lifecycle

When a message fails processing, it moves through up to four layers of protection. Each layer operates independently, and you configure each one based on your needs.

```mermaid
flowchart TD
    M[Message arrives] --> H[Handler executes]
    H -->|Success| Done[Done]
    H -->|Failure| CB{Circuit breaker<br/>open?}
    CB -->|Yes| DLQ[Dead letter queue]
    CB -->|No| R{Retry policy}
    R -->|Retry| H
    R -->|Exhausted| PD{Poison message<br/>detection}
    PD -->|Poison| DLQ
    PD -->|Not poison| DLQ
    DLQ --> Review[Review & analyze]
    Review --> Replay[Replay when fixed]
    Replay --> M
```

### Layer 1: Retry Policy

The first line of defense. When a handler throws, the retry policy determines whether and how to retry.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration74
{
    public static void Run(IServiceCollection services)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.UseRetry()
                    .UseCircuitBreaker();
        });

        // Named retry policies for specific operations
        services.AddPollyRetryPolicy("transient-retry", options =>
        {
            options.MaxRetryAttempts = 3;
            options.BaseDelay = TimeSpan.FromMilliseconds(200);
            options.BackoffStrategy = BackoffStrategy.Exponential;  // 200ms, 400ms, 800ms
            options.UseJitter = true;             // Spreads retry timing; does not guarantee collision avoidance
        });
    }
}
```

Dispatch supports two retry strategies:

| Strategy | Delay Pattern | Best For |
|----------|--------------|----------|
| `BackoffStrategy.Constant` | Same delay each time (e.g., 1s, 1s, 1s) | Predictable backoff, simple scenarios |
| `BackoffStrategy.Exponential` | Increasing delay (e.g., 200ms, 400ms, 800ms) | Network/API failures, database contention |

**Jitter** adds randomness to the delay. Synchronized retries can increase contention or overload a dependency. Jitter spreads retries across a time window but does not guarantee collision avoidance.

You can also classify exceptions to control retry behavior:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration102
{
    public static void Run(IServiceCollection services)
    {
        services.AddPoisonMessageHandling(options =>
        {
            // Classify these exception types as poison
            options.PoisonExceptionTypes.Add(typeof(InvalidOperationException));
            options.PoisonExceptionTypes.Add(typeof(ArgumentNullException));

            // Exclude these transient exception types from poison classification
            options.TransientExceptionTypes.Add(typeof(TimeoutException));
            options.TransientExceptionTypes.Add(typeof(HttpRequestException));
        });
    }
}
```

### Layer 2: Circuit Breaker

The circuit breaker prevents your system from hammering a failing dependency. If a service is down, retrying every message against it wastes resources and can cascade the failure.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration119
{
    public static void Run(IServiceCollection services)
    {
        services.AddPollyCircuitBreaker("payment-service", options =>
        {
            options.FailureRatio = 0.5;              // Open when at least half the sampled requests fail
            options.SamplingDuration = TimeSpan.FromSeconds(30);
            options.MinimumThroughput = 10;        // Need 10 requests in window
            options.BreakDuration = TimeSpan.FromSeconds(60);
        });
    }
}
```

The circuit breaker has three states:

```mermaid
stateDiagram-v2
    [*] --> Closed
    Closed --> Open: Failure threshold exceeded
    Open --> HalfOpen: Break duration elapsed
    HalfOpen --> Closed: Test requests succeed
    HalfOpen --> Open: Test request fails
```

| State | Behavior |
|-------|----------|
| **Closed** | Normal operation. Requests flow through. Failures are counted. |
| **Open** | All requests are rejected immediately without calling the handler (a `CircuitBreakerOpenException`). This short-circuit is **transient, not a delivery failure** — the message never reached the handler/transport — so the inbox and outbox processors **leave the message for retry with its attempt count unchanged** (no attempt is consumed) and re-process it once the breaker recovers. An open breaker does **not** dead-letter the message; only genuine retry-exhaustion (`MaxRetriesExceeded`) does. |
| **Half-Open** | A limited number of test requests are allowed through. If they succeed, the circuit closes. If they fail, it opens again. |

**Transport isolation** is built in. Each transport gets its own circuit breaker, so a Kafka failure doesn't affect RabbitMQ processing:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;
using Microsoft.Extensions.Logging;

public static class CircuitInspection148
{
    public static void Run(IServiceProvider serviceProvider)
    {
        // Per-transport circuit breaker registry
        var registry = serviceProvider.GetRequiredService<ITransportCircuitBreakerRegistry>();

        // Check state
        var diagnostics = registry as ITransportCircuitBreakerDiagnostics
            ?? throw new InvalidOperationException("Transport registry lacks diagnostic support.");
        var states = diagnostics.GetAllStates();
        // { "kafka": Closed, "rabbitmq": Open, "azure-service-bus": Closed }

        // Look up a specific transport
        var cb = registry.TryGet("rabbitmq");
    }
}
```

### Layer 3: Poison Message Detection

After retries are exhausted, the `PoisonMessageMiddleware` evaluates whether the message is a poison message -- one that will always fail regardless of how many times you retry it.

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UsePoisonMessageHandling(options =>
    {
        options.MaxRetryAttempts = 5;
        options.MaxProcessingTime = TimeSpan.FromMinutes(5);
        options.PoisonExceptionTypes.Add(typeof(JsonException));
    });
});
```

Dispatch includes four built-in detectors:

| Detector | Triggers When |
|----------|--------------|
| `RetryCountPoisonDetector` | Message has exceeded the max retry count |
| `ExceptionTypePoisonDetector` | Exception type is in the poison list (e.g., `JsonException`, `ArgumentNullException`) |
| `TimespanPoisonDetector` | Message has been in processing for longer than the max age |
| `CompositePoisonDetector` | Any of the above detectors triggers |

The default middleware aggregates the registered detectors in registration order and uses the first poison result. Custom detectors added with `AddPoisonMessageDetector<TDetector>()` participate whether registered before or after `AddPoisonMessageHandling()`. The default detectors and aggregate are singletons; detectors must be safe for concurrent use.

You can add custom detectors for domain-specific logic:

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Microsoft.Extensions.DependencyInjection;

// Application-owned exception: classify only this non-retryable domain failure.
public sealed class BusinessRuleViolationException(string message) : Exception(message);

public class BusinessRulePoisonDetector : IPoisonMessageDetector
{
    public Task<PoisonDetectionResult> IsPoisonMessageAsync(
        IDispatchMessage message,
        IMessageContext context,
        MessageProcessingInfo processingInfo,
        Exception? exception = null)
    {
        // Non-retryable business exception
        if (exception is BusinessRuleViolationException)
        {
            return Task.FromResult(PoisonDetectionResult.Poison(
                reason: "Business rule violation - will never succeed on retry",
                detectorName: nameof(BusinessRulePoisonDetector)));
        }

        return Task.FromResult(PoisonDetectionResult.NotPoison());
    }
}


public static class BusinessPoisonRegistration
{
    public static void Run(IServiceCollection services)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.UsePoisonDetector<BusinessRulePoisonDetector>();
        });
    }
}
```

### Layer 4: Dead Letter Queue

When a message cannot be processed -- either because retries are exhausted, the circuit breaker is open, or it's been detected as poison -- it moves to the dead letter queue.

The DLQ preserves the full context of the failure: the original message, the exception, the number of delivery attempts, the reason, and any metadata. Nothing is lost.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration224
{
    public static void Run(IServiceCollection services)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.UsePoisonMessageHandling(options =>
            {
                options.MaxRetryAttempts = 3;
                options.Cleanup.DeadLetterRetentionPeriod = TimeSpan.FromDays(30);
                options.Cleanup.EnableAutoCleanup = true;
            });
        });
    }
}
```

Every message that enters the DLQ is tagged with a `DeadLetterReason`. **The framework itself assigns
only two of them:** `MaxRetriesExceeded`, when a handler fails on every retry attempt, and
`DeserializationFailed`, when the outbox processor cannot read a stored message. The remaining values —
`CircuitBreakerOpen`, `HandlerNotFound`, `ValidationFailed`, `AuthorizationFailed`, `MessageExpired`
(defined but never produced -- see the dead-letter page),
`ManualRejection`, `PoisonMessage`, `UnhandledException` and `Unknown` — are for your own code to use
when it enqueues entries. Poison-message detection records its entries separately, with a free-text
reason. See [Dead Letter Reasons](./dead-letter.md#dead-letter-reasons).

## Two Levels of Dead Letter Handling

Dispatch provides dead letter handling at two independent levels. They can be used separately or together.

### Application-Level DLQ

The `IDeadLetterQueue` interface provides a transport-agnostic DLQ that works with any transport. Messages are captured at the Dispatch pipeline level.

```csharp
// Query dead letter entries
var entries = await dlq.GetEntriesAsync(
    cancellationToken,
    DeadLetterQueryFilter.ByReason(DeadLetterReason.MaxRetriesExceeded),
    limit: 50);

// Replay a single entry after fixing the issue
await dlq.ReplayAsync(entryId, cancellationToken);

// Batch replay and purge require IDeadLetterQueueAdmin -- an estate-wide operator surface
var dlqAdmin = serviceProvider.GetRequiredService<IDeadLetterQueueAdmin>();

// Batch replay all validation failures after updating validation logic.
// Estate-wide: the filter is not narrowed by the ambient tenant.
var replayResult = await dlqAdmin.ReplayBatchAsync(
    DeadLetterQueryFilter.ByReason(DeadLetterReason.ValidationFailed),
    limit: 500,
    cancellationToken);
// replayResult.Truncated is true when more entries still match -- loop until it is false.

// Purge old entries. Estate-wide and irreversible: deletes in EVERY tenant on age alone.
await dlqAdmin.PurgeAllTenantsEntriesOlderThanAsync(TimeSpan.FromDays(30), cancellationToken);
```

:::danger `IDeadLetterQueueAdmin` crosses tenant boundaries

**`IDeadLetterQueueAdmin` addresses entries in every tenant**, and `PurgeAllTenantsEntriesOlderThanAsync` selects on an age predicate with no tenant term at all, deleting matching entries estate-wide and irreversibly.

**`IDeadLetterQueue` resolves its tenant-facing operations within the ambient tenant.** The shipped SQL Server implementation carries the ambient tenant scope into `GetEntriesAsync`, `GetEntryAsync` and `ReplayAsync`, so an entry stored under another tenant is not listed, not fetched, and not replayable from a caller's own context; replay continues to re-enter the tenant the entry was *stored* under. **`IDeadLetterQueueAdmin` is different** — its purge operations resolve across every tenant deliberately, because an operator must be able to address any tenant's entry. Keep the admin interface out of tenant-reachable code paths, and treat a custom `IDeadLetterQueue` implementation as scoped only insofar as you scope it. See [Dead Letter Handling](./dead-letter.md) for the full contract.

Resolve it only in operator tooling authorized across the estate. A multi-tenant host that reaches it from a tenant-facing request path lets one tenant purge another's failed messages. See [Dead Letter Queue](./dead-letter.md) for the full contract.

**`ReplayBatchAsync` reports its own incompleteness.** The result carries `Enumerated`, `Replayed`, and `Truncated`; `Truncated` is `true` when the caller's limit was reached and further entries may still match. Loop while `Truncated` is `true` rather than inferring completion from a count — a batch returning exactly the limit is indistinguishable by count alone from one that drained the queue.

:::

Providers for persistent storage:

| Provider | Package | Use Case |
|----------|---------|----------|
| In-Memory | Built-in | Testing, development |
| SQL Server | `Excalibur.Data.SqlServer` | SQL Server production |
| Elasticsearch | `Excalibur.Data.ElasticSearch` | Analytics, search, audit |

### Transport-Level DLQ

Each transport can also implement `IDeadLetterQueueManager` for native DLQ support. Transport-level DLQs use the broker's own infrastructure, which is important when messages fail before they even reach the Dispatch pipeline (e.g., deserialization failures in the transport adapter).

| Transport | Mechanism | Status |
|-----------|----------|--------|
| Kafka | Topic-based (`{topic}.dead-letter`) | Available |
| AWS SQS | Queue-based (native redrive via `IAmazonSQS`) | Available |
| Google Pub/Sub | Subscription-based | Available |
| Azure Service Bus | Subqueue-based | Planned |
| RabbitMQ | Exchange-based | Planned |

The transport-level interface supports the same operations -- move, retrieve, reprocess, statistics, purge:

```csharp
// Get statistics about failed messages
var stats = await dlqManager.GetStatisticsAsync(cancellationToken);
// stats.MessageCount, stats.ReasonBreakdown, stats.OldestMessageAge

// Reprocess messages back to their original queue
var result = await dlqManager.ReprocessDeadLetterMessagesAsync(
    messages,
    new ReprocessOptions
    {
        RemoveFromDlq = true,
        ProcessInParallel = true,
        MaxDegreeOfParallelism = 4
    },
    cancellationToken);
// result.SuccessCount, result.FailureCount, result.ProcessingTime
```

## How Retries and Idempotency Work Together

A common question: if a message is retried 3 times, does the inbox see 3 different messages or the same message 3 times?

The answer depends on who is doing the retrying:

| Retry Source | Same MessageId? | Inbox Behavior |
|-------------|----------------|----------------|
| **Pipeline retry** (Polly/built-in) | Yes -- same pipeline invocation | Inbox is not consulted during retries within one pipeline execution |
| **Broker redelivery** | Yes -- same transport message | Inbox detects duplicate and skips |
| **Publisher retry** (outbox re-publish) | Depends on outbox implementation | Carry a business key on the message id for safety |

Pipeline retries happen inside a single message processing attempt. The inbox operates at the pipeline boundary -- it checks on message arrival and records on completion. So pipeline retries don't conflict with idempotency; they complement it.

**Reference:** [Idempotent Consumer Guide](idempotent-consumer.md) for the full inbox pattern.

## Monitoring Failed Messages

### Health Checks

Monitor DLQ depth as a health indicator:

```csharp
using Microsoft.Extensions.Diagnostics.HealthChecks;

public class DeadLetterHealthCheck : IHealthCheck
{
    private readonly IDeadLetterQueue _dlq;

    public DeadLetterHealthCheck(IDeadLetterQueue dlq) => _dlq = dlq;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken ct)
    {
        var count = await _dlq.GetCountAsync(
            ct, DeadLetterQueryFilter.PendingOnly());

        return count switch
        {
            > 100 => HealthCheckResult.Degraded(
                $"Dead letter queue has {count} pending entries"),
            > 0 => HealthCheckResult.Healthy(
                $"{count} entries in DLQ"),
            _ => HealthCheckResult.Healthy()
        };
    }
}
```

### Alerting on Thresholds

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration379
{
    public static void Run(IServiceCollection services)
    {
        services.AddPoisonMessageHandling(options =>
        {
            options.Alerting.EnableAlerting = true;
            options.Alerting.AlertThreshold = 10;                      // Alert if 10+ failures
            options.Alerting.AlertTimeWindow = TimeSpan.FromMinutes(15); // Within 15 minutes
        });
    }
}
```

### Circuit Breaker State

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;
using Microsoft.Extensions.Logging;

public static class CircuitInspection390
{
    public static void Run(IServiceProvider serviceProvider, Microsoft.Extensions.Logging.ILogger logger)
    {
        var registry = serviceProvider.GetRequiredService<ITransportCircuitBreakerRegistry>();
        var diagnostics = registry as ITransportCircuitBreakerDiagnostics
            ?? throw new InvalidOperationException("Transport registry lacks diagnostic support.");
        var states = diagnostics.GetAllStates();

        foreach (var (transport, state) in states)
        {
            if (state == CircuitState.Open)
            {
                logger.LogWarning("Circuit breaker OPEN for transport {Transport}", transport);
            }
        }
    }
}
```

## Recovery Strategies

When messages land in the DLQ, the recovery approach depends on the failure category.

### Transient Failures (MaxRetriesExceeded)

These usually resolve on their own. Wait for the underlying issue to clear, then replay:

```csharp
// After the database/service recovers, replay all transient failures (admin operation)
var dlqAdmin = serviceProvider.GetRequiredService<IDeadLetterQueueAdmin>();
var result = await dlqAdmin.ReplayBatchAsync(
    DeadLetterQueryFilter.ByReason(DeadLetterReason.MaxRetriesExceeded),
    limit: 500,
    cancellationToken);

logger.LogInformation(
    "Replayed {Replayed} of {Enumerated} messages after service recovery (more pending: {Truncated})",
    result.Replayed, result.Enumerated, result.Truncated);
```

### Validation Failures

Fix the validation logic or data, then replay:

```csharp
var failures = await dlq.GetEntriesAsync(
    ct,
    DeadLetterQueryFilter.ByReason(DeadLetterReason.ValidationFailed));

// Review each entry
foreach (var entry in failures)
{
    logger.LogInformation(
        "Validation failure: {Type} at {Time} - {Exception}",
        entry.MessageType,
        entry.EnqueuedAt,
        entry.ExceptionMessage);
}

// After updating validation rules, replay the batch (admin operation)
var dlqAdmin = serviceProvider.GetRequiredService<IDeadLetterQueueAdmin>();
await dlqAdmin.ReplayBatchAsync(
    DeadLetterQueryFilter.ByReason(DeadLetterReason.ValidationFailed), limit: 500, ct);
```

### Deserialization Failures

These are permanent. The message payload is corrupt or the schema has changed. Review, fix the data or schema, then decide whether to replay or purge:

```csharp
var deserializationFailures = await dlq.GetEntriesAsync(
    ct,
    DeadLetterQueryFilter.ByReason(DeadLetterReason.DeserializationFailed));

// These rarely succeed on replay -- purge after investigation (admin operation).
// Estate-wide and irreversible: this deletes every tenant's entries older than 7 days,
// not only the deserialization failures you just reviewed. Scope the investigation
// narrowly, but expect the purge to be broad.
var dlqAdmin = serviceProvider.GetRequiredService<IDeadLetterQueueAdmin>();
await dlqAdmin.PurgeAllTenantsEntriesOlderThanAsync(TimeSpan.FromDays(7), ct);
```

### Transport-Level Recovery (Reprocessing)

For transport-native DLQs, use `ReprocessOptions` for fine-grained control:

```csharp
using Excalibur.Dispatch.Transport;
using Microsoft.Extensions.Logging;

public static class TransportRecoveryExample
{
    public static async Task Run(Excalibur.Dispatch.Transport.IDeadLetterQueueManager dlqManager,
        IEnumerable<Excalibur.Dispatch.Transport.DeadLetterMessage> messages,
        Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
    {
        var result = await dlqManager.ReprocessDeadLetterMessagesAsync(
            messages,
            new ReprocessOptions
            {
                // Only reprocess messages from the last hour
                MessageFilter = msg => msg.DeadLetteredAt > DateTimeOffset.UtcNow.AddHours(-1),
                // Transform messages before replay (e.g., fix headers)
                MessageTransform = msg =>
                {
                    msg.Properties["RetrySource"] = "manual-recovery";
                    return msg;
                },
                RemoveFromDlq = true,
                RetryDelay = TimeSpan.FromMilliseconds(100),
                MaxMessages = 100
            },
            cancellationToken);

        logger.LogInformation(
            "Reprocessed {Success}/{Total} messages in {Duration}",
            result.SuccessCount, result.TotalCount, result.ProcessingTime);
    }
}
```

For Kafka, inspect `result.Failures` even when publication reached the destination. With
`RemoveFromDlq = true`, an imported/stale DTO or a record blocked behind earlier unresolved work can
report that the destination copy may exist while DLQ removal remains unconfirmed. It counts as one
failure, not both success and failure. A new reprocess call publishes again, so destination handling
must tolerate duplicates. `RemoveFromDlq = false` explicitly requests publication with source retention.
Preserve the metadata returned by the current manager when cloning messages for removal; arbitrary DTO
publication remains supported. See [Kafka dead-letter inspection and replay](../transports/kafka.md#dead-letter-inspection-and-replay)
for prefix ordering, bounded replay, recovery after group expiry, and purge semantics.

The default Kafka DLQ writer uses its own nontransactional producer and requires a persisted delivery
report before source settlement. A global business `IProducer<string, byte[]>` override no longer
redirects this writer; configure its connection through Kafka options. Unconfirmed copies and
cancellation leave the source owed, with possible duplicate destination copies on retry. For poison
records, a body size refusal attempts a tombstone; only that tombstone's own permanent size
refusal permits deliberate discard. An internally supplied producer remains trusted and must not
report success for a delivery that an open transaction could later abort.

## Decision Guide: What Level of Protection Do You Need?

Not every handler needs every layer. Match the protection to the consequence of failure.

```
Is the message from an external system (broker redelivery possible)?
  NO  --> Internal pipeline only? Basic retry is usually sufficient.
  YES --> What happens if processing fails permanently?
            Nothing (metrics, logs) --> Retry only, no DLQ needed
            Minor issue (duplicate email) --> Retry + DLQ for monitoring
            Data loss or corruption --> Retry + Circuit breaker + DLQ + Idempotent inbox
            Financial impact --> All layers + transport-level DLQ
```

### Recommended Configurations

**Minimal** -- Internal messages, low consequence:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseRetry();
});
```

**Standard** -- External messages, moderate consequence:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;

public static class ErrorHandlingConfiguration523
{
    public static void Run(IServiceCollection services)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.UseRetry()
                    .UseCircuitBreaker();

            dispatch.UsePoisonMessageHandling(options =>
            {
                options.MaxRetryAttempts = 3;
                options.Cleanup.DeadLetterRetentionPeriod = TimeSpan.FromDays(30);
                options.Cleanup.EnableAutoCleanup = true;
            });
        });
    }
}
```

**Full protection** -- Financial transactions, critical business processes:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;
using System.Text.Json;

public static class ErrorHandlingConfiguration540
{
    public static void Run(IServiceCollection services, string connectionString)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.AddHandlersFromAssembly(typeof(ErrorHandlingConfiguration540).Assembly);

            // Resilience: timeout + retry + circuit breaker.
            // UseResilienceStack() composes the three in the core package; UseResilience()
            // (Excalibur.Dispatch.Resilience.Polly) takes no arguments - configure the
            // individual middleware through their own options.
            dispatch.UseResilienceStack();

            // Poison message detection AND its dead-letter behaviour are one feature with one
            // options type. Detection thresholds sit on the options; retention and alerting sit
            // on the nested Cleanup and Alerting objects.
            dispatch.UsePoisonMessageHandling(options =>
            {
                options.MaxRetryAttempts = 5;
                options.MaxProcessingTime = TimeSpan.FromMinutes(5);
                options.PoisonExceptionTypes.Add(typeof(JsonException));

                options.Cleanup.DeadLetterRetentionPeriod = TimeSpan.FromDays(90);
                options.Alerting.EnableAlerting = true;
                options.Alerting.AlertThreshold = 5;
            });
        });

        // Transport-specific DLQ (e.g., Kafka)
        services.AddKafkaDeadLetterQueue(options =>
        {
            options.MaxDeliveryAttempts = 3;
        });

        // Named policies for critical operations
        services.AddPollyRetryPolicy("payment-retry", options =>
        {
            options.MaxRetryAttempts = 5;
            options.BackoffStrategy = BackoffStrategy.Exponential;
            options.UseJitter = true;
        });

        services.AddPollyCircuitBreaker("payment-cb", options =>
        {
            options.FailureRatio = 0.5;
            options.BreakDuration = TimeSpan.FromSeconds(60);
        });

        // Persistent DLQ store
        services.AddSqlServerDeadLetterStore(opts => opts.ConnectionString = connectionString);

        // Idempotent consumer for critical handlers
        services.AddSqlServerInboxStore(options =>
        {
            options.ConnectionString = connectionString;
        });
    }
}
```

## Summary

| Layer | Purpose | Handles | Reference |
|-------|---------|---------|-----------|
| **Retry** | Recover from transient failures | Timeouts, deadlocks, throttling | [Polly Resilience](../operations/resilience-polly.md) |
| **Circuit Breaker** | Stop cascading failures | Downstream service outages | [Polly Resilience](../operations/resilience-polly.md) |
| **Poison Detection** | Identify permanent failures early | Bad payloads, missing handlers | [Dead Letter](dead-letter.md) |
| **Dead Letter Queue** | Preserve failed messages for analysis | All failures after retry exhaustion | [Dead Letter](dead-letter.md) |
| **Recovery/Replay** | Reprocess after fixing the issue | DLQ entries | [Dead Letter](dead-letter.md) |
| **Idempotent Consumer** | Prevent duplicate processing on replay | Redelivered messages | [Idempotent Consumer](idempotent-consumer.md) |

These layers are independent. You can use retry without a DLQ, a DLQ without circuit breakers, or all of them together. Start with retry and DLQ, then add circuit breakers and poison detection as your system grows.

## Next Steps

- [Polly Resilience](../operations/resilience-polly.md) -- Full retry, circuit breaker, timeout, and bulkhead configuration
- [Dead Letter Handling](dead-letter.md) -- DLQ interface, providers, filtering, and replay
- [Operational Resilience](../operations/resilience.md) -- Provider-level retry policies for SQL Server, PostgreSQL, cloud databases
- [Idempotent Consumer Guide](idempotent-consumer.md) -- Ensure replay doesn't cause duplicate processing

## See Also

- [Dead Letter Handling](dead-letter.md) -- DLQ interface reference, filtering, replay, and provider configuration
- [Polly Resilience](../operations/resilience-polly.md) -- Detailed retry, circuit breaker, timeout, and bulkhead policy setup
- [Recovery Runbooks](../operations/recovery-runbooks.md) -- Step-by-step operational procedures for production incident recovery
- [Validation Middleware](../middleware/validation.md) -- Configure message validation that feeds into the error handling pipeline
