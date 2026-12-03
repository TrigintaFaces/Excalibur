---
sidebar_position: 15
title: Aggregate Handlers & Cascading
description: Route dispatched commands to event-sourced aggregates with the Decider pattern, and stage follow-up messages with cascading.
---

# Aggregate Handlers & Cascading

`Excalibur.EventSourcing.Handlers` provides a **Decider** registration that wires a dispatched command straight to an event-sourced aggregate — load, decide, save with optimistic concurrency — without hand-writing a handler class. An optional **cascading** convention lets a handler return follow-up messages that `UseOutbox()` stages to the outbox.

## Before You Start

- **.NET 10.0**
- Familiarity with [aggregates](./aggregates.md), [repositories](./repositories.md), and [handlers](../handlers.md)

## The Decider

`AddAggregateHandler` registers a handler that, for a given command type, resolves the target aggregate's identity, loads it, applies a domain decision, and saves it back with optimistic concurrency:

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddAggregateHandler<Order, OrderId, ShipOrder>(
    resolveId: command => command.OrderId,
    decide: (order, command, cancellationToken) =>
    {
        order.Ship(command.Carrier, command.TrackingNumber);
        return Task.CompletedTask;
    });
```

- **`resolveId`** extracts the aggregate identifier from the command.
- **`decide`** invokes the aggregate's own domain methods, which raise the aggregate's events. It does **not** persist directly — the handler saves the aggregate after the decision.

The command type must implement `IDispatchAction`, and the aggregate must be an `IAggregateRoot<TKey>` with snapshot support. The handler resolves its `IEventSourcedRepository<TAggregate, TKey>` from the container.

The identity resolver and decision are supplied explicitly (not reflected off the message), so the registration is **AOT-safe** — no runtime code generation.

### Error semantics

| Situation | Surfaces as |
|-----------|-------------|
| Command targets a missing aggregate | `ResourceNotFoundException` |
| A concurrent write raced the save | `ConcurrencyException` |

## Returning the commit result

Use `AddAggregateHandlerWithResult` when the command must return the repository's `SaveResult`:

```csharp
public sealed record RenameOrder(Guid OrderId, string Name) : IDispatchAction<SaveResult>;

services.AddAggregateHandlerWithResult<Order, Guid, RenameOrder>(
    command => command.OrderId,
    (order, command, cancellationToken) =>
    {
        order.Rename(command.Name);
        return Task.CompletedTask;
    });

var response = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
    new RenameOrder(orderId, "New name"), context, cancellationToken);
var receipt = response.ReturnValue;
```

The handler preserves the committed version, optional session token, projection freshness and
attestation. A no-event decision returns the repository's no-write result without inventing a token.
Pass the receipt to `IProjectionSessionReader` for a read that must observe the commit; a successful
event commit does not itself prove a projection is fresh. Missing aggregates, concurrency conflicts
and cancellation retain repository behavior.

Register one handler shape per command. Registration rejects an already registered closed handler
with the opposite void/result shape. It does not validate descriptors added later or the applicability
of open generic registrations. Both aggregate-handler forms use compiled invocation; native consumers
also need generated event serialization metadata and the Dispatch source generator for result wrapping.

The runnable [aggregate-handler sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/02-event-sourcing/AggregateHandlers)
checks typed dispatch, persisted replay, no-write results and missing aggregates. The CQRS template's
shipping command uses this registration and returns the receipt to its HTTP caller.

`SaveResult` does not implement `ICascade`. This registration does not stage follow-up messages or
promise an atomic event-store/outbox transaction. Cascading below applies to handlers returning an
appropriate cascade result, with the required pipeline and persistence configuration.

## Cascading follow-up messages

A handler can emit follow-up messages that are staged to the outbox by returning a result that implements `ICascade`. **Two conditions must both hold, and the return type is only one of them:**

1. The handler's result implements `ICascade` — a result that does not produces no cascade.
2. The pipeline includes the cascade step, which `UseOutbox()` adds.

**The cascade step is not part of any shipped pipeline profile.** A host that configures its pipeline from a profile alone stages no cascades, even though those profiles do stage the handler's own outbox messages — so the follow-up messages are silently dropped rather than reported as an error. Call `UseOutbox()` explicitly:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseOutbox(); // outbox staging and the cascade step
});
```

This call also states that the host stages, so it **requires an `IOutboxStore`** — register one for your provider alongside it, or the host refuses to start and names the registration it is missing. An event-sourced host that cascades needs a store in any case, since that is where the follow-up messages go.

The cascade step costs nothing when you are not using it: it returns immediately for any result that does not implement `ICascade`.

**How to tell whether cascading is live.** Dispatch a message whose handler returns a non-empty `ICascade` result and read the logs:

| what you see | what it means |
|---|---|
| `Cascade: staged N follow-up message(s)` (Debug) | Staging ran; verify the outbox commit and eventual delivery separately |
| `Cascade: handler ... returned N cascaded message(s) but no outbox is staged` (Warning) | the cascade step is in the pipeline but no outbox staging is — the messages were **not** dispatched |
| neither line | the cascade step is not in your pipeline at all — call `UseOutbox()` |

The third row is the silent case, and it is the one to check first: nothing is logged because the middleware never runs.

```csharp
using Excalibur.Dispatch;

public sealed record OrderShipped(IReadOnlyList<IDispatchMessage> Messages) : ICascade;
```

Cascaded messages are enqueued to the **same outbox the handler already writes to**, so they inherit its delivery semantics: atomic when a transactional writer participates in the handler's unit of work, otherwise eventually-consistent **at-least-once** (handlers must be idempotent). An empty `Messages` list produces no cascade.

Because the signal is the return type — not an attribute or reflection — cascading composes with the compile-time dispatch pipeline and stays AOT-safe.

## What's Next

- [Aggregates](./aggregates.md) — Modeling event-sourced aggregates
- [Repositories](./repositories.md) — Loading and saving aggregates
- [Outbox Pattern](../patterns/outbox.md) — How staged messages are delivered

### Retrying an eventually-consistent save

The repository retains immutable outbox submissions and the original commit session token while an
integration-event save remains unresolved. Retry with the same repository, aggregate, tenant and event
identities. Accepted messages are remembered and skipped; an uncertain acknowledgement is reconciled
through the original handle. All messages are prepared before append, and unsupported outer-store
preparation or missing tenant provenance fails before append.

`EventSourcedRepositoryOptions.OutboxAdmissionWindow` defaults to 24 hours. It is fixed for the operation,
not renewed by retries. After observed expiry, an uncertain append cannot be retried through an
append-capable API; preserve and inspect the original operation. This process-local mechanism does not
provide recovery after producer termination. See [aggregate recovery admission](../patterns/outbox.md#aggregate-recovery-admission)
and the runnable `samples/02-event-sourcing/AggregateHandlers` consumer for the exact limits.
