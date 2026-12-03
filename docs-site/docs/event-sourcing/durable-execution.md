---
sidebar_position: 17
title: Durable Execution
sidebar_label: Durable Execution (Workflows)
description: Run durable workflows over your existing event store with a deterministic replay executor and at-least-once activities.
keywords:
  - workflows
  - durable workflows
  - durable execution
  - replay
  - Excalibur.Workflows
---

# Durable Execution

`Excalibur.Workflows` is an **embedded durable-execution engine**: a deterministic replay executor that runs durable workflows over your existing [event store](./event-store.md) — no separate workflow server or sidecar. Every non-deterministic decision is recorded to an append-only workflow journal, and instance state is reconstructed by replaying that journal, so a crash mid-execution resumes from the last completed step and journaled activities are never re-applied. The contracts live in `Excalibur.Workflows.Abstractions`.

:::info The determinism surface
`IWorkflowContext` is the determinism boundary — every non-deterministic decision a workflow body makes goes through it, is journaled, and replays deterministically. The context exposes:

- **Activities** — `CallActivityAsync<TResult>(...)` schedules a registered at-least-once activity and journals its result.
- **Deterministic time** — `UtcNowAsync(...)` returns a journaled `DateTimeOffset` (never read the wall clock directly).
- **Deterministic identifiers** — `NewGuidAsync(...)` returns a journaled `Guid` (never call `Guid.NewGuid()` directly).
- **Durable timers** — `CreateTimerAsync(delay, ...)` fires the timer exactly once across replays (use instead of `Task.Delay`).
- **External signals** — `WaitForSignalAsync<TResult>(signalName, ...)` suspends until a signal is delivered via `IWorkflowExecutor.SignalAsync`.
- **Continue-as-new** — `ContinueAsNewAsync(input, useLatestDefinition, ...)` ends the instance and starts a successor with a fresh journal.

On the executor: `StartAsync`, `SignalAsync` (exactly-once external-signal delivery), `TerminateAsync`, `GetStatusAsync`, and `GetStateAsync`.
:::

:::info Instances run in episodes
Nothing waits in memory. An **episode** replays the journal, runs the body until it completes or must wait
(a timer that is not due, a signal not yet delivered, an activity retry whose backoff has not elapsed),
journals what it waits for, and ends. The **instance index** records when the instance is next due, and the
**pump** resumes it then, on any node. Every host runs this way; see
[Resumption](#resumption-the-instance-index-and-the-pump).
:::

## Before You Start

- **.NET 10.0**
- A registered [event store](./event-store.md) and event serializer (via `AddEventSourcing(...)`) — the engine uses these as the workflow journal
- Familiarity with [event sourcing](./index.md)

## Installation

```bash
dotnet add package Excalibur.Workflows
```

**Dependencies:** `Excalibur.Workflows.Abstractions`, `Excalibur.EventSourcing.Abstractions`, `Excalibur.Dispatch.Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Options`, `Microsoft.Extensions.Logging.Abstractions`

At runtime the engine also requires an `IEventStore` (the journal) and an `IEventSerializer` to be registered by your event-sourcing configuration.

The selected outer event store must expose `IEventStoreStreamReader` through `GetService`.
The in-memory provider, SQLite with a provisioned schema, the authoritative SQL Server/PostgreSQL reader profiles, MongoDB, Cosmos DB and Firestore support this capability;
SQL Server requires framework-owned primary connections rather than a borrowed connection.
SQLite URI filenames do not expose the capability; use ordinary connection-string filename/memory settings.
Cosmos DB reads require the account default consistency, and any client-level override, to be Session or stronger;
below Session a lagging replica is refused as an incomplete page rather than returned.
Decorators must mediate the capability themselves. An unsupported composition throws
`NotSupportedException` before executing the workflow body instead of falling back to an unbounded read.
The in-memory provider does not provide persistence across process termination.

## Registration

`AddWorkflows(payloadResolver)` registers the engine with explicit payload metadata (the `IWorkflowExecutor`, the workflow and activity registries, the in-process instance index, the `IWorkflowResumer`, the hosted pump, and validated `WorkflowOptions`). `AddWorkflow<TInput, TResult>(name, body)` registers a workflow body under a name, and `AddActivity<TActivity, TInput, TOutput>(name[, retryPolicy])` registers an at-least-once activity:

```csharp ignore
using Microsoft.Extensions.DependencyInjection;
using Excalibur.Workflows;

services
    .AddEventSourcing(/* your event store + serializer */)
    .AddWorkflows(WorkflowPayloadContext.Default);

// A workflow body: ordinary async logic whose only source of non-determinism is the context.
services.AddWorkflow<OrderInput, ReservationResult>("order-fulfilment", async (context, input, cancellationToken) =>
{
    var reservation = await context.CallActivityAsync<ReservationResult>(
        "reserve-inventory", input, cancellationToken);

    await context.CallActivityAsync<object?>(
        "charge-payment", reservation, cancellationToken);

    return reservation;
});

// An activity carries the side effects a workflow body must not perform directly.
services.AddActivity<ReserveInventoryActivity, OrderInput, ReservationResult>(
    "reserve-inventory",
    new ActivityRetryPolicy { MaxAttempts = 3, InitialInterval = TimeSpan.FromSeconds(5) });
```

A workflow body is a `WorkflowBody<TInput, TResult>` delegate —
`ValueTask<TResult> (IWorkflowContext context, TInput input, CancellationToken cancellationToken)`. The
registration is typed because an instance is resumed by a worker that has only its journal: the journaled
input is read back as `TInput` through the payload resolver, with no reflection over a stored type name.
`StartAsync` refuses an input that is not a `TInput`.

### Options

`WorkflowOptions` is validated at startup (`ValidateOnStart`):

| Property | Purpose | Default |
|----------|---------|---------|
| `MaxReplayEvents` | Maximum journal events a single instance may accumulate before replay is rejected, guarding against unbounded histories. | `10,000` |
| `PayloadTypeInfoResolver` | A source-generated `IJsonTypeInfoResolver` covering your activity input and result types. Composed after the framework-owned context. | none (reflection) |
| `LeaseDuration` | The lease an episode holds on its instance; renewed at half its period. An episode whose renewal fails is cancelled. | 1 minute |
| `PollInterval` | How often the hosted pump looks for due instances. | 1 second |
| `MaxConcurrentEpisodes` | How many episodes the pump runs at once. | 16 |
| `EngineErrorRetryDelay` | How long an instance waits before it is retried after an engine condition. | 30 seconds |

**For trimming and Native AOT, use the explicit resolver overload.** It has no reflection fallback;
the generated context must cover every activity, workflow result and signal payload type. For example:

```csharp
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

// Application-owned payloads; adapt these declarations to the actual activity contract.
public sealed record ChargeCardInput(string PaymentId, decimal Amount);
public sealed record ChargeCardResult(string ReceiptId);

[JsonSerializable(typeof(ChargeCardInput))]
[JsonSerializable(typeof(ChargeCardResult))]
internal sealed partial class WorkflowPayloadContext : JsonSerializerContext;

public static class WorkflowPayloadRegistration
{
    // The host must first register its real event store and event serializer journal.
    public static void Configure(IServiceCollection services)
        => services.AddWorkflows(WorkflowPayloadContext.Default);
}
```

Adapt that context to the actual types in your workflow (the registration example above uses
`OrderInput` and `ReservationResult`). Missing metadata fails naming the uncovered type. Payload options
are frozen once per service provider and reused by executor scopes for serialization and replay.

The parameterless `AddWorkflows()` preserves ordinary JIT reflection behavior and still honors the last
`WorkflowOptions.PayloadTypeInfoResolver` configuration. It is now explicitly marked with trimming and
dynamic-code requirements. A consumer using that old entry and later configuring generated metadata can
see the warning too: migrate the call itself to `AddWorkflows(WorkflowPayloadContext.Default)` instead of
suppressing it. The safe overload carries neither requirement.

An explicit resolver is authoritative over unspecified parameterless calls in either order. Repeating the
same resolver instance is idempotent. A different explicit resolver is refused at registration; a different
non-null resolver from options is refused at options resolution. Null options metadata remains unspecified,
not a request to downgrade an explicit choice to reflection. Other workflow options are unchanged.

## The workflow body and `IWorkflowContext`

Inside a workflow body, the `IWorkflowContext` is the **determinism boundary** — the only legal surface for non-deterministic work. It records each call to the journal and, on replay, returns the previously recorded result instead of re-performing the operation.

The context exposes these operations, each journaled so replay returns the recorded result instead of re-performing the work:

| Member | What it does |
|--------|--------------|
| `ValueTask<TResult> CallActivityAsync<TResult>(string activityName, object input, CancellationToken cancellationToken)` | Schedules a registered activity for at-least-once execution and awaits its result. Scheduling and completion are journaled, so on replay the recorded result is returned **without** re-invoking the activity. |
| `ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken)` | Returns the current time as a journaled `DateTimeOffset`. Use this instead of `DateTimeOffset.UtcNow` so the value is stable across replays. |
| `ValueTask<Guid> NewGuidAsync(CancellationToken cancellationToken)` | Returns a journaled `Guid`. Use this instead of `Guid.NewGuid()` so the identifier is stable across replays. |
| `ValueTask CreateTimerAsync(TimeSpan delay, CancellationToken cancellationToken)` | Schedules a durable timer that fires exactly once, surviving crashes and replay. Use this instead of `Task.Delay` or a wall-clock deadline. |
| `ValueTask<TResult> WaitForSignalAsync<TResult>(string signalName, CancellationToken cancellationToken)` | Suspends the workflow until an external signal of `signalName` is delivered (via `IWorkflowExecutor.SignalAsync`), then returns its payload. |
| `ValueTask ContinueAsNewAsync(object input, bool useLatestDefinition, CancellationToken cancellationToken)` | Ends this instance and starts a successor with a fresh journal, so a long-running workflow stays under `MaxReplayEvents`. |

**A wait parks; it never throws.** When `CreateTimerAsync`, `WaitForSignalAsync` or a retry must wait, the
call journals the wait and returns a task that does not complete in this episode. The episode ends, and a
`finally` block in the body does not run then. Do not wrap context calls in code that relies on `finally`
running before the instance is resumed.

A workflow body that performs non-deterministic work directly — reading the clock with `DateTimeOffset.UtcNow`, generating a GUID with `Guid.NewGuid()`, sleeping with `Task.Delay`, or calling a remote service — instead of through the context (or a journaled activity) will diverge on replay. Use the context member for time, identifiers, timers, and signals; route external calls **inside an activity**, whose result is journaled.

:::tip Non-determinism analyzer
A Roslyn analyzer flags non-deterministic calls (`DateTimeOffset.UtcNow`, `Guid.NewGuid()`, `Task.Delay`, and similar) inside a workflow body, and a companion code-fix redirects each to the corresponding `IWorkflowContext` member — so divergence is caught at build time rather than on replay. Both ship inside `Excalibur.Workflows.Abstractions` and so arrive with `Excalibur.Workflows` too; there is nothing extra to install.
:::

### Activities

An `IActivity<TInput, TOutput>` is an at-least-once unit of side-effecting work invoked through `CallActivityAsync`:

```csharp ignore
using Excalibur.Workflows;

public sealed class ReserveInventoryActivity : IActivity<OrderInput, ReservationResult>
{
    public async ValueTask<ReservationResult> ExecuteAsync(
        OrderInput input, WorkflowActivityContext context, CancellationToken cancellationToken)
    {
        // The key is the same for every attempt of this step, and differs between tenants.
        return await _inventory.ReserveAsync(input, idempotencyKey: context.IdempotencyKey, cancellationToken);
    }
}
```

An activity runs **at least once**: a crash, a lost lease or a retry between its execution and the journaling
of its completion runs it again. `WorkflowActivityContext` carries `TenantId`, `InstanceId`, `StepOrdinal`,
`Attempt` and `IdempotencyKey`. The key is the tenant, the instance id and the step ordinal, composed as
escaped colon-separated segments (`SegmentedKey.Compose`); it is stable across attempts and never shared by
two tenants that use the same instance id. Pass it to the system the activity changes (an idempotency key,
a conditional write, a unique constraint) so a repeated attempt is a no-op there.

**Retries.** `ActivityRetryPolicy` sets `MaxAttempts` (default 1: the first failure is terminal),
`InitialInterval`, `BackoffCoefficient` and `MaxInterval`. A failure below the limit journals
`ActivityAttemptFailed` with the instant the next attempt is due and the episode ends; the instance is resumed
when that instant is reached by the store's clock, and an episode that runs earlier (for example after a
signal) does not start the attempt early. The failure of the last attempt journals `ActivityFailed` and
surfaces in the body as `WorkflowActivityException`.

**Attempt timeout.** `ActivityRetryPolicy.AttemptTimeout` cancels an attempt's cancellation token when it has
run that long on the registered `TimeProvider`; the attempt then counts as failed (a `TimeoutException`) and
is retried or, on the last attempt, fails the step. An activity must observe its token for this to stop it,
and an attempt that timed out may still land its effect, so the effect must stay idempotent.

## Replay, journaling, and exactly-once semantics

The engine records each step to an append-only journal and reconstructs instance state by replaying it.
The journal is the single source of truth; the instance index only says when to run an instance next.

- **Safety rests on the journal, not the lease.** Every append is conditional on the version the episode
  observed, and an activity's `ActivityScheduled` (first attempt) or `ActivityAttemptStarted` (later attempts)
  is appended **before** the activity is invoked. Of two episodes holding the same journal prefix, one wins
  that append and invokes; the other gets `WorkflowConcurrencyException` without invoking. Both records carry
  the episode's fencing token, and a later episode always holds a higher one.
- **Journal-native deduplication.** A journaled `ActivityCompleted` at a step short-circuits re-execution and
  returns the recorded result.
- **Bounded histories.** The engine captures the tenant, replay limit and authoritative journal head. A journal
  larger than `WorkflowOptions.MaxReplayEvents` is not replayed: the instance reports `Unreplayable`. Bounded
  pages must provide the complete prefix through the head. The limit bounds row count, not bytes. Use
  continue-as-new to keep a long-running workflow under it.

**Only business outcomes end an instance.** `WorkflowFailed` is journaled when the body throws (other than
for an engine condition), including when it does not handle a `WorkflowActivityException`. Engine conditions
— a journal conflict, a store or serialization fault, a definition version that is no longer registered, a
body that diverges from its journal after a deploy, cancellation on shutdown — release the instance for retry
after `EngineErrorRetryDelay` and never terminate it, so a fix deploy resumes it. A fault after an activity
returned (the event store rejects the completion append) is such a condition: it is not journaled as an
activity failure, every later context call in that episode throws, and the step is attempted again. A result
type the payload resolver cannot serialize is refused before the activity runs, as an engine condition.

**Status** is derived from the journal's last event: `Completed`, `Faulted` (`WorkflowFailed`), `Terminated`,
`ContinuedAsNew`, or `Running` otherwise — including a running instance whose body handled an
`ActivityFailed`. A journal that cannot be replayed (an erased entry, an unknown entry type, or more than
`MaxReplayEvents` entries) reports `Unreplayable` from `GetStatusAsync`/`GetStateAsync` instead of throwing,
with the reason in `WorkflowState.FailureReason`, and can be terminated.

**`StartAsync` is create-and-claim.** It creates the instance's index entry, owned by the caller, before
journaling `WorkflowStarted`, so no worker runs the instance concurrently with its starter, and then runs the
first episode. When the instance already exists, `StartAsync` does nothing: the instance runs when it is due.
An engine condition in the first episode is rethrown after the instance is released for retry. Starting an
existing instance id under a different workflow name throws `InvalidOperationException`. A resume runs the
body on the journaled input; treat the input with the same care as activity results.

**Terminate.** `TerminateAsync(instanceId, reason, ct)` journals `WorkflowTerminated` against a history read as
non-terminal, retrying on a conflict, then wakes the instance so its index entry is released terminal. It
returns `false` when no instance exists or it had already ended.

**Continue-as-new.** `ContinueAsNewAsync` journals `WorkflowContinuedAsNew` with the successor's id (derived
from this one: `order-1~1`, then `order-1~2`), its input, and the definition version it binds (this instance's,
or the latest when asked). The episode writes the successor's `WorkflowStarted`, then its index entry, and
only then releases this instance terminal; a crash between leaves this instance due, and its next episode
repeats the steps.

**Orphans.** An instance whose starter ended after creating its index entry but before journaling
`WorkflowStarted` is claimed after one lease period, fenced with a `WorkflowTerminated` tombstone appended to
its empty journal, and released terminal; the late starter's append then fails.

## Journal event names

Each journal entry type declares the permanent name it is stored and transmitted under with
`[MessageName]`, exactly as any other domain event does — see
[Stable Message Names](domain-events.md#stable-message-names). The declared name, not the CLR type
name, is what the event store writes to its event-type column, so it is the wire and storage
identity of every workflow journal entry:

| Journal entry type | Declared name |
|--------------------|---------------|
| `WorkflowStarted` | `Excalibur.Workflows.WorkflowStarted` |
| `ActivityScheduled` | `Excalibur.Workflows.ActivityScheduled` |
| `ActivityAttemptStarted` | `Excalibur.Workflows.ActivityAttemptStarted` |
| `ActivityAttemptFailed` | `Excalibur.Workflows.ActivityAttemptFailed` |
| `ActivityCompleted` | `Excalibur.Workflows.ActivityCompleted` |
| `ActivityFailed` | `Excalibur.Workflows.ActivityFailed` |
| `TimerCreated` | `Excalibur.Workflows.TimerCreated` |
| `TimerFired` | `Excalibur.Workflows.TimerFired` |
| `WorkflowTimeRead` | `Excalibur.Workflows.WorkflowTimeRead` |
| `WorkflowGuidCreated` | `Excalibur.Workflows.WorkflowGuidCreated` |
| `SignalAwaited` | `Excalibur.Workflows.SignalAwaited` |
| `SignalReceived` | `Excalibur.Workflows.SignalReceived` |
| `WorkflowCompleted` | `Excalibur.Workflows.WorkflowCompleted` |
| `WorkflowFailed` | `Excalibur.Workflows.WorkflowFailed` |
| `WorkflowTerminated` | `Excalibur.Workflows.WorkflowTerminated` |
| `WorkflowContinuedAsNew` | `Excalibur.Workflows.WorkflowContinuedAsNew` |
| `WorkflowSuspended` | `Excalibur.Workflows.WorkflowSuspended` |
| `WorkflowResumed` | `Excalibur.Workflows.WorkflowResumed` |
| `ChildWorkflowScheduled` | `Excalibur.Workflows.ChildWorkflowScheduled` |
| `ChildWorkflowCompleted` | `Excalibur.Workflows.ChildWorkflowCompleted` |

:::warning These names are permanent
They are the identity of already-journaled data. Do not redeclare them with a different
`[MessageName]` in your own build: a renamed journal entry can no longer be resolved on replay, and
every in-flight workflow instance whose journal contains the old name becomes unreadable. Renaming
the C# types is safe — the declared name is what must not change.
:::

## External signals

A workflow body can suspend on `context.WaitForSignalAsync<TPayload>("approval", cancellationToken)` and resume when a producer delivers that signal:

```csharp
ValueTask SignalAsync(
    string instanceId,
    string signalName,
    string signalId,     // stable, producer-supplied — used to deduplicate redelivery
    object payload,
    CancellationToken cancellationToken);
```

Delivery is **exactly-once into the journal**: the signal is admitted to a dedup-keyed inbox on `signalId`, so re-delivering the same `signalId` is a no-op. The producer MUST supply a **stable** `signalId` — a freshly generated one each call would defeat deduplication. After admitting the signal, `SignalAsync` wakes the instance in the instance index, so a worker on any node resumes it; the instance drains the inbox into its journal at a deterministic step. A producer that does not see `SignalAsync` complete must retry it with the same `signalId`. A wake that arrives while an episode is running is not lost: that episode's release leaves the instance due.

A signal to an instance that has completed, failed, been terminated or continued as new is refused with
`WorkflowNotRunningException` rather than admitted and never read.

The inbox holds only signals not yet consumed. A signal is deleted once its `SignalReceived` is in the
journal, and an instance's remaining signals are deleted when its journal becomes terminal. A process that
ends between the journal append and the delete leaves the row behind; the next episode that drains the
inbox deletes it, and the journal keeps it from being consumed a second time. Once deleted, a `signalId`
no longer deduplicates in the inbox, so a late redelivery is admitted again; the journal still consumes
each `signalId` at most once.

### Persist signals in SQL Server

Install `Excalibur.Workflows.SqlServer` and register the inbox after the workflow engine:

```csharp ignore
services.AddWorkflows(WorkflowPayloadContext.Default);
services.AddSqlServerWorkflowSignalInbox(options =>
    options.ConnectionString = configuration.GetConnectionString("Workflows")!);
services.RequireDurableSignalInbox();
```

Provision the package's `Scripts/001_CreateWorkflowSignalInboxSchema.sql` before starting the host.
The script creates a new table; it does not upgrade an existing prerelease table. Its physical unique
key is `(TenantId, TenantIdLength, InstanceId, SignalId)`, where `TenantIdLength` is the persisted
`DATALENGTH(TenantId)`. Tenant IDs are ordinal: `tenant` and `tenant ` remain separate, including when
both deliver the same instance and signal IDs. An untenanted host uses its own canonical partition.

Startup and every inbox operation validate the schema on the actual SQL connection. The application
principal needs metadata visibility, and `DELETE` on the table to remove consumed signals. Missing, filtered, disabled, or incorrectly widened keys are
rejected before signals are admitted or read. Keep the schema stable during operations. Re-provision
older prerelease tables with the required schema before adopting this version.

A fresh inbox instance retains admitted signals and their deduplication identities. Duplicate admission
returns `false` only after verifying that the same tenant already owns the signal identity. An unrelated
unique-index conflict is an error, not evidence that the signal was delivered. This inbox guarantee does
not make activity side effects exactly-once; those still require application idempotency.

:::warning Sensitive data in failure records
A failed activity's exception message is persisted to the journal. If your activities can throw exceptions whose messages carry PII or secrets, sanitize or redact those messages before they propagate out of the activity — the journal is durable storage and is read back on replay.
:::

## Resumption: the instance index and the pump

`IWorkflowInstanceIndex` holds one entry per (tenant, instance): its status, when it is next due, and the
lease (owner, fencing token) of the episode running it. Every write is a conditional write against the
**store's** clock: a claim increments the token and takes the lease; renew and release succeed only for the
(owner, token) that holds it; a wake increments a wake sequence, and a release writes "due now" instead of its
own next wake time when a wake arrived during the episode. No caller ever supplies a token.

- **Default: in-process.** `AddWorkflows` registers an in-memory index over the registered `TimeProvider`, so
  tests and single-process hosts run the same driver as production. Its entries end with the process: a
  waiting instance is not resumed by a later process.
- **Durable: SQL Server.** `services.AddSqlServerWorkflowInstanceIndex(o => o.ConnectionString = ...)` from
  `Excalibur.Workflows.SqlServer`. Provision `Scripts/002_CreateWorkflowInstanceIndexSchema.sql` first; the
  index never creates its table. Claims take `UPDLOCK, READPAST` row locks, so concurrent pumps skip each
  other's rows.
- **Durable: PostgreSQL.** `services.AddPostgresWorkflowInstanceIndex(o => o.ConnectionString = ...)` from
  `Excalibur.Workflows.Postgres`. Provision `Scripts/001_CreateWorkflowInstanceIndexSchema.sql` first; the
  index never creates its table. Claims lock their rows `FOR UPDATE SKIP LOCKED` and compare against the
  server's `now()`.
- **Durable: MongoDB.** `services.AddMongoDbWorkflowInstanceIndex(o => { o.ConnectionString = ...;
  o.DatabaseName = ...; })` from `Excalibur.Workflows.MongoDB`. The collection and its index are created on
  first use. Each claim is one `findOneAndUpdate` compared against the server's `$$NOW`, so MongoDB 4.2 or
  later is required.
- **The pump.** `AddWorkflows` registers a hosted service that, every `PollInterval`, claims up to
  `MaxConcurrentEpisodes` due instances and runs one episode of each, each in its own service scope under the
  tenant recorded in its index entry.
- **Serverless.** Without a host, call `IWorkflowResumer.ResumeDueAsync(max, cancellationToken)` from a timer
  trigger; it is the pump's loop body.

The pump establishes each episode's tenant with `TenantContextHolder.BeginScope(tenant)`. A host whose
`ITenantContext` does not read that ambient scope (for example one that reads the tenant only from an HTTP
request) cannot run the pump: the episode refuses to run under a tenant other than the entry's and is retried.

No index provider ships for Cosmos DB or Firestore.

## Child workflows

```csharp ignore
var receipt = await context.CallChildWorkflowAsync<Receipt>(
    "ship-order", order, ParentClosePolicy.Terminate, cancellationToken);
```

The call journals `ChildWorkflowScheduled` before the child exists and ends the episode. The child's
instance id is the parent's id, `!`, and the step ordinal (`order-17!2`), so every replay names the same
child. The child's journal is written first, then its index entry, so a pump never claims a child with an
empty journal. When the child ends, it wakes its parent before its own terminal release, and the parent
journals `ChildWorkflowCompleted`. A child that failed or was terminated surfaces in the parent as
`WorkflowActivityException`. If the parent ends while a child runs, `ParentClosePolicy.Terminate` terminates
the child before the parent's terminal release; `Abandon` leaves it running. Register the child workflow in
the same host.

## Suspend, resume and queries

`IWorkflowInstanceControl` (registered by `AddWorkflows`) adds three operator controls:

- `SuspendAsync(instanceId, reason, ct)` journals `WorkflowSuspended` and wakes the instance once: that
  episode runs no body code and releases the index entry `Suspended`. A suspended entry is never claimed.
  Signals sent meanwhile are admitted and wait without making it due. An episode already running finds the
  suspension at its next journal write and releases.
- `ResumeAsync(instanceId, reason, ct)` journals `WorkflowResumed`, then returns the entry to active, due now.
  Retrying it after a failure is safe: if the journal is already resumed it still lifts the entry and returns
  `false`. `TerminateAsync` also lifts a suspension, so a suspended instance can be terminated.
- `QueryAsync<TResult>(instanceId, queryName, ct)` answers from replayed state: the body registers handlers
  with `context.SetQueryHandler(name, () => value)`, and the query replays the journal read-only, stopping at
  the first operation that would journal anything or run an activity. Nothing is appended, no activity runs and
  no signal is consumed. A handler must only read state.

## Heartbeats and timeouts

`ActivityRetryPolicy.HeartbeatTimeout` cancels an attempt that goes that long without calling
`WorkflowActivityContext.Heartbeat()`, and counts the attempt as failed, so a long activity that stops making
progress is retried instead of holding its instance. Each heartbeat restarts the period on the registered
`TimeProvider`. `AttemptTimeout` bounds the whole attempt.

## Visibility

`IWorkflowStoreAdmin` lists, summarizes and counts instances of the calling tenant from the instance index:
`QueryWorkflowsAsync` by status and workflow name, newest first, paged (50 by default, at most 1000);
`GetSummaryAsync` for one instance; `GetStatisticsAsync` for counts. The in-process, SQL Server, PostgreSQL and
MongoDB indexes implement it, and the operations dashboard's workflow panel reads it. A suspended instance is
listed as `Suspended` once its parking episode has run.

The SQL Server and PostgreSQL scripts are idempotent and also migrate: re-running the current script against an
index table created by an earlier version adds the visibility columns and the listing index and keeps every
row. Rows that predate the migration report the migration instant as their start and no recorded outcome.

## What's Next

- [Event Store](./event-store.md) — The journal the engine runs over
- [Event Sourcing Overview](./index.md) — Aggregates, repositories, and stores
- [Outbox Pattern](../patterns/outbox.md) — Reliable messaging for activity side effects
