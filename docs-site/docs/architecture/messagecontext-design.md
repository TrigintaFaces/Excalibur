---
sidebar_position: 2
title: MessageContext Design
description: Architectural design of the IMessageContext interface and its evolution
---

# MessageContext Design

This document explains the architectural design of `IMessageContext`, its evolution, and the rationale behind the feature-based decomposition.

## Overview

`IMessageContext` is the central context object that flows through the entire message processing pipeline. It follows the pattern of `Microsoft.AspNetCore.Http.HttpContext`: a minimal set of core properties plus a typed feature collection for extensibility.

It serves as:

1. **Metadata Container** - Core message IDs (MessageId, CorrelationId, CausationId)
2. **Middleware Communication** - Sharing data within the pipeline via Items dictionary
3. **Feature Collection** - Typed access to cross-cutting concerns (identity, routing, processing state, validation, timeout, rate limiting, transactions) via `Features` dictionary

## Design Principles

### 1. Microsoft-First: Minimal Core Interface

Following the `HttpContext` pattern, `IMessageContext` exposes only 7 properties. All cross-cutting concerns are accessed through typed feature interfaces, keeping the core interface stable as new concerns are added.

**Before:** 40 direct properties on `IMessageContext`
**After:** 7 core properties + 7 feature interfaces

### 2. Type Safety via Feature Interfaces

Feature interfaces provide:
- Compile-time type checking
- IntelliSense support
- No runtime casting or type errors
- Self-documenting API
- Independent testability and mockability

### 3. Separation of Core vs Features vs Items

**Core Properties (8)** - Data needed by the framework on every message:
- Identity: `MessageId`, `CorrelationId`, `CausationId`
- Payload: `Message`, `Result`
- Infrastructure: `RequestServices`, `Items`, `Features`

**Feature Interfaces** - Typed cross-cutting concerns:
- `IMessageIdentityFeature` - UserId, TenantId, SessionId, WorkflowId, ExternalId, TraceParent
- `IMessageProcessingFeature` - ProcessingAttempts, IsRetry, FirstAttemptTime, DeliveryCount
- `IMessageValidationFeature` - ValidationPassed, ValidationTimestamp
- `IMessageTimeoutFeature` - TimeoutExceeded, TimeoutElapsed
- `IMessageRateLimitFeature` - RateLimitExceeded, RateLimitRetryAfter
- `IMessageRoutingFeature` - RoutingDecision, PartitionKey, Source
- `IMessageTransactionFeature` - Transaction, TransactionId

**Items Dictionary** - Data that varies by transport or is user-defined:
- RabbitMQ headers, SQS attributes
- HTTP headers, CloudEvents attributes
- Custom user data

## Core Properties

```csharp
string? MessageId           // Unique message identifier
string? CorrelationId       // Groups related messages
string? CausationId         // Links to parent message
IDispatchMessage? Message   // The message payload
IServiceProvider RequestServices // Scoped DI container
IDictionary<string, object> Items    // Transport metadata, custom data
IDictionary<Type, object> Features   // Typed feature collection
```

The handler's response is not on the context: it travels on the `IMessageResult` a dispatch, and each
middleware's next delegate, returns.

## Feature Access Patterns

Three levels of feature access are available:

```csharp
using Excalibur.Dispatch.Features;

// 1. Generic feature access
var identity = context.GetFeature<IMessageIdentityFeature>();
context.SetFeature<IMessageIdentityFeature>(new MessageIdentityFeature { TenantId = "acme" });

// 2. Typed convenience (get or create with default implementation)
var processing = context.GetOrCreateProcessingFeature();
processing.ProcessingAttempts++;

// 3. Property-level convenience (read-only shortcuts)
var tenantId = context.GetTenantId();
var isRetry = context.GetIsRetry();
```

## Items Dictionary

The Items dictionary is for data that:

1. **Varies by transport** - RabbitMQ has delivery tags; SQS has receipt handles
2. **Has unpredictable keys** - HTTP headers, CloudEvents attributes
3. **Is accessed infrequently** - Setup once, read once

### Transport-Specific Examples

```csharp
// RabbitMQ
context.Items["rabbitmq.exchange"] = exchange;
context.Items["rabbitmq.deliveryTag"] = deliveryTag;

// HTTP Headers (captured by name — see RequestHeaderCaptureOptions)
context.Items["header.X-Custom-Header"] = value;

// CloudEvents
context.Items["ce.type"] = "com.example.event";
context.Items["ce.source"] = "/my-service";
```

:::danger Never put a credential in `Items`
An item is **not** request-scoped bookkeeping. Every remote transport copies `Items` onto the outbound
message, the CloudEvents encoders emit each one as an extension attribute, and the SQL Server outbox
provider serializes the whole collection into a persisted `Headers` column. Anything you put here is
forwarded to every downstream system and stored.

This example previously read `context.Items["Authorization"] = bearerToken`, which is exactly the
pattern to avoid. If a downstream service needs to act on the caller's identity, carry a claim or a
token you minted for that hop — not the inbound credential.
:::

See [MessageContext Items Usage](./messagecontext-items-usage.md) for complete documentation.

The concrete `MessageContext` defers its item dictionary until it is needed.
`ContainsItem`, both `GetItem<T>` overloads and `RemoveItem` can use the deferred
representation without creating that dictionary. Reading `Items` materializes it.
Custom implementations and derived contexts retain their own dictionary behavior.

Message-type metadata belongs to the same logical item bag. Calling
`SetMessageType(null)` creates a present entry with a null value; use `ContainsItem`
to distinguish that from an absent entry. Once materialized, `Items` is authoritative:
removing or clearing metadata does not restore an earlier value from a backing field.
Message type and its routing-default marker are independent entries. `Reset` clears
the concrete context's metadata and item state for reuse.

## Context Propagation

When dispatching child messages, cross-cutting concerns propagate automatically:

```csharp
var childContext = context.CreateChildContext();
// Propagated: CorrelationId, IMessageIdentityFeature, IMessageRoutingFeature.Source, Items entries
// Set automatically: CausationId = parent.MessageId, new MessageId
// Items entries are shallow-copied into an independent dictionary.
// NOT copied: processing/validation/timeout features
```

This enables distributed tracing without manual plumbing.

## Thread Safety

The same context can flow across asynchronous continuations. Its `Items` and
`Features` collections are ordinary dictionaries; do not mutate them concurrently.
Coordinate parallel work or create child contexts. Child dictionaries are independent,
but their values are shallow copies and can still refer to shared mutable objects.
Return a pooled context only after all work using it has finished.

## Lifetime & Pooling

Message contexts are pooled for performance:

1. **Acquired** from pool when message enters pipeline
2. **Used** throughout message processing
3. **Cleared** when processing completes (features and items cleared)
4. **Returned** to pool for reuse

## Evolution History

| Stage | Change |
|--------|--------|
| Initial | IMessageContext with 40 direct properties |
| Current | Decomposed to 8 core + 7 feature interfaces |

The decomposition follows the Microsoft-First design guidelines, splitting a large interface into focused, segregated capabilities accessed through typed feature interfaces.

## Next Steps

- [MessageContext Items Usage](./messagecontext-items-usage.md) - When to use Items vs features
- [MessageContext Best Practices](../performance/messagecontext-best-practices.md) - Performance optimization

## See Also

- [Core Concepts: Message Context](../core-concepts/message-context.md) - User-facing message context guide
- [Pipeline Overview](../pipeline/index.md) - How messages flow through the pipeline
- [Architecture Overview](./index.md) - All architecture documentation
