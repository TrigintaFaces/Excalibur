---
sidebar_position: 4
title: Inbox Pattern
description: Idempotent message processing with deduplication
---

# Inbox Pattern

:::tip New to idempotent messaging?

Start with the [Idempotent Consumer Guide](idempotent-consumer.md) to understand why messages get duplicated and how the Outbox and Inbox patterns work together.
:::

The inbox pattern deduplicates redelivered messages with an atomic claim-before-execute protocol. The guarantee it provides is precise:

- **Exactly-once for *concurrent* redelivery** — when duplicates race, the atomic claim lets exactly one win; the others are skipped.
- **At-least-once across a *process crash*** — the claim is persisted before the handler runs, but the claim and the post-handler "mark processed" are two steps, not one transaction. A crash mid-handler leaves the claim to expire and the message to be reclaimed and re-run. **Your handler must be idempotent** to be safe across this boundary.

## Before You Start

When using the default inbox processor, explicitly register an `IDeadLetterQueue` for
terminal failures. `AddInboxHostedService` does not provide a recovery queue. Missing
registration fails when the default processor is resolved; custom processors and direct
store administration retain their own composition contracts. Registering
`NullDeadLetterQueue.Instance` explicitly chooses discard and emits a warning. See
[outbox dead-letter setup](outbox.md#dead-letter-handling) for the SQL Server registration
and [recovery operations](dead-letter.md) for inspection and replay requirements. Queue
presence does not by itself certify durable or atomic recovery.

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Dispatch.Patterns
  dotnet add package Excalibur.EventSourcing.SqlServer  # or your provider
  ```
- Familiarity with [Dispatch pipeline](../pipeline/index.md) and the [Outbox Pattern](./outbox.md)
- A SQL Server or PostgreSQL database for inbox storage

## The Problem

Message transports may deliver the same message multiple times:

```mermaid
sequenceDiagram
    participant T as Transport
    participant H as Handler
    participant DB as Database

    T->>H: OrderCreated (attempt 1)
    H->>DB: Create Order
    Note over H: Handler succeeds
    Note over T: Ack lost!
    T->>H: OrderCreated (attempt 2)
    H->>DB: Create Order
    Note over H: Duplicate order created!
```

## The Solution

Track processed messages and skip duplicates:

```mermaid
sequenceDiagram
    participant T as Transport
    participant I as Inbox
    participant H as Handler
    participant DB as Database

    T->>I: OrderCreated (attempt 1)
    I->>I: Check: Not processed
    I->>H: Handle message
    H->>DB: Create Order
    I->>I: Mark processed

    T->>I: OrderCreated (attempt 2)
    I->>I: Check: Already processed
    Note over I: Skip duplicate
```

## Quick Start

### Configuration

```csharp
using Microsoft.Extensions.DependencyInjection;

public static class InboxRegistration
{
    public static void Configure(IServiceCollection services, string connectionString)
    {
        services.AddDispatch(dispatch =>
        {
            dispatch.AddHandlersFromAssembly(typeof(InboxRegistration).Assembly);

            // Required. Registering a store does not place the middleware, so without this call nothing
            // deduplicates -- see "Pipeline Mode" below for why, and for where to put it among the others.
            dispatch.UseInbox();
        });

        // Add SQL Server inbox store
        services.AddSqlServerInboxStore(options =>
        {
            options.ConnectionString = connectionString;
            // Optional: defaults to schema "dbo", table "inbox_messages"
            options.SchemaName = "dbo";
            options.TableName = "inbox_messages";
        });
    }
}
```

:::note Deduplicating without a store
If you register **no** `IInboxStore`, the inbox stage deduplicates in memory instead — same key, same
claim-before-execute protocol, no persistence. `dispatch.WithLightMode()` selects it in one call: it
seats the stage and declines to register a store, and a host that uses it starts without the store the
durable mode requires.

In-memory deduplication is bounded by the process: every mark is lost on restart, so it suppresses a
redelivery that arrives while the host is still up and nothing more. Use it for a single-instance host
or for development; a host that must deduplicate across a restart, or across instances, needs a store.
:::

:::note What drains the inbox, and when start-up refuses without it
`AddExcaliburInbox` registers the store and its start-up checks. It does **not** register the drain:
`AddInboxHostedService()`, `MessageInbox` and `InboxProcessor` are in **`Excalibur.Outbox`**. The two
ship separately so a host that only needs deduplication does not take the drain's dependencies.

You do not need the drain to deduplicate — the middleware plus a store is enough, and that is the
configuration above. What the drain adds is proactive retry of failed entries and dead-lettering at the
attempt ceiling.

**Whether a missing drain is refused at start-up depends on your store's protocol:**

- **A store that leases** (every first-party store except Cosmos DB) **starts with a warning.** A failed
  entry is re-admitted when the transport redelivers it, so the handler still retries; only the proactive
  drain is absent.
- **A store that can claim but not lease** (Cosmos DB) **refuses to start.** On the claim protocol a claim
  is refused for an entry in *any* state, a failed one included, and retry is reached only by the drain —
  so without it a message whose handler fails is stranded permanently and every later redelivery is
  refused against the row left behind. Nothing the host does recovers it.

Both messages name the method and the package, because a consumer who installed only `Excalibur.Inbox`
cannot act on an error naming `AddInboxHostedService` alone.
:::

:::note Deduplicating messages received from a transport
The two calls above deduplicate whatever reaches the pipeline. They do not themselves receive anything:
registering a transport registers its sender and receiver, and delivering received messages to your
handlers is the inbound pump's job. Add `services.AddTransportInboundPump("orders")` for a long-running
host, or `AddTransportInboundDispatcher("orders")` behind a serverless trigger, and each received message
flows through this pipeline — inbox included. See
[Receiving messages: the inbound pump](../transports/index.md#receiving-messages-the-inbound-pump).
:::

### Deduplication, once the middleware is placed

With `UseInbox()` in the pipeline, a message that has already been handled is suppressed before it
reaches your handler:

```csharp
using Dapper; // ExecuteAsync is a Dapper extension on IDbConnection

using System.Data;
// Handler is called at most once per message ID
public sealed class CreateOrderHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken ct)
    {
        // This code runs at most once per event
        await _db.ExecuteAsync(
            "INSERT INTO Orders ...",
            new { @event.OrderId, @event.CustomerId });
    }
}
```

### Envelope admission and inbox ownership

[Transport envelope admission](../transports/index.md#envelope-admission-before-payload-restoration)
does not deduplicate or mutate inbox records. An operative inbox pipeline continues through payload
restoration and deserialization before resolving identity and ownership; an envelope message ID alone
cannot decide whether a delivery is a completed duplicate. A domain event's `EventId` can differ from
that envelope ID and remains the inbox's preferred identity.

A completed duplicate is acknowledged. A delivery still owned elsewhere is requeued, not acknowledged
as completed. Enabling `AcknowledgeUnhandledMessages` changes how the transport settles an unhandled
message; it does not authorize an inbox processed mark. Invalid envelope metadata can still be refused
before payload restoration without touching the inbox.

## Inbox Stores

SQL Server, PostgreSQL and Oracle return persisted metadata through both entry reads and retry/admin
queries. JSON values are returned as `JsonElement` values (with JSON null returned as null), so use
the JSON accessors rather than casting a value back to its original application type. Missing metadata
returns an empty dictionary; malformed stored JSON is reported as a read failure.

Firestore and Elasticsearch store the selected tenant with newly staged messages, claims, lease
placeholders and processed identities. Estate-wide retry reads carry that tenant into the retry scope.
Acquiring an existing entry preserves its stored tenant. Previously stored documents missing tenant
identity need explicit repair; new-write stamping does not migrate them.

### SQL Server

```csharp
services.AddSqlServerInboxStore(options =>
{
    options.ConnectionString = connectionString;
    options.SchemaName = "dbo";              // default
    options.TableName = "inbox_messages";    // default
    options.CommandTimeoutSeconds = 30;
    options.MaxRetryCount = 3;
});
```

### Redis

When a message is already staged in Redis, lease acquisition, failure and readmission retain its
stored type, payload and metadata so a transient failure can be retried with the same message.
Acquiring an absent message identity creates a placeholder; the identity-only lease API does not
stage a payload. Use the staging API when the inbox must retain the message for background retries.

```csharp
services.AddExcaliburInbox(inbox =>
{
    inbox.UseRedis(redis =>
    {
        redis.ConnectionString("localhost:6379")
             .KeyPrefix("inbox")
             .Database(0);
    });
});
```

### In-Memory (Testing)

```csharp
services.AddInMemoryInboxStore();
```

## Database Schema

### SQL Server

The store does **not** auto-create the table — create it before starting the application. The default table is `[dbo].[inbox_messages]`; override the schema/table via `SchemaName` / `TableName`.

The physical schema is **column-agnostic by deployment mode**:

- **Single-tenant (the default)** — the dedup/claim key is the pair `(MessageId, HandlerType)` and there is **no `TenantId` column**. A single-tenant consumer pays nothing for a tenant discriminator it never uses; isolation is trivial because there are no other tenants' rows to collide with. Use the schema shown below.
- **Multi-tenant** — when you register multi-tenancy (`AddMultiTenancy()`), logical identity includes `TenantId`. The framework refuses a tenant identifier with leading or trailing whitespace before it reaches the store; the physical key also includes a persisted `TenantIdLength` column, so a row written to the table directly under such an identifier still cannot be merged with its unpadded form by SQL Server. Use the multi-tenant variant below.

The store **verifies the physical key against the registered mode at startup and fails fast on a mismatch** — a multi-tenant store can never silently run against the single-tenant (column-absent) schema, and vice versa.

```sql
-- SINGLE-TENANT (the default). Use this UNLESS you register multi-tenancy.
CREATE TABLE [dbo].[inbox_messages] (
    [MessageId]         NVARCHAR(255)  NOT NULL,
    [HandlerType]       NVARCHAR(500)  NOT NULL,
    [MessageType]       NVARCHAR(500)  NOT NULL,
    [Payload]           VARBINARY(MAX) NOT NULL,
    [Metadata]          NVARCHAR(MAX)  NULL,            -- JSON
    [ReceivedAt]        DATETIMEOFFSET NOT NULL,
    [ProcessedAt]       DATETIMEOFFSET NULL,
    [Status]            INT            NOT NULL DEFAULT 0,
    [RetryCount]        INT            NOT NULL DEFAULT 0,
    [RecoveryDisposition] INT         NOT NULL DEFAULT 0, -- 0 pending, 1 dead-letter acknowledged, 2 discarded
    [LastError]         NVARCHAR(MAX)  NULL,
    [LastAttemptAt]     DATETIMEOFFSET NULL,
    [NextAttemptAt]     DATETIMEOFFSET NULL,            -- retry backoff: failed entry not re-admitted until this time
    [LeaseExpiresAtUtc] DATETIMEOFFSET NULL,            -- REQUIRED: backs the atomic lease-based claim (claim-before-execute)
    [LeaseToken]        VARCHAR(32) COLLATE Latin1_General_BIN2 NULL, -- ownership identity, independent of expiry
    [CorrelationId]     NVARCHAR(255)  NULL,
    [Source]            NVARCHAR(255)  NULL,

    -- Single-tenant: the dedup/claim key is the pair. No TenantId column.
    CONSTRAINT [PK_inbox_messages] PRIMARY KEY ([MessageId], [HandlerType])
);

-- Backs the failed-entry re-admission claim and the received-order scan.
CREATE INDEX [IX_inbox_messages_Status_ReceivedAt]
ON [dbo].[inbox_messages] ([Status], [ReceivedAt]);
```

:::info Multi-tenant variant
Register multi-tenancy with `AddMultiTenancy()` and provision the table with the **multi-tenant** key. Preserve the column names, binary collation and computed expression shown here:

```sql
-- MULTI-TENANT. Use this ONLY when multi-tenancy is registered.
CREATE TABLE [dbo].[inbox_messages] (
    [MessageId]         NVARCHAR(255)  NOT NULL,
    [HandlerType]       NVARCHAR(500)  NOT NULL,
    -- ... same columns as above ...
    [TenantId]          NVARCHAR(64) COLLATE Latin1_General_BIN2  NOT NULL,
    [TenantIdLength]    AS DATALENGTH([TenantId]) PERSISTED,

    -- The length component preserves trailing spaces as part of tenant identity.
    CONSTRAINT [PK_inbox_messages] PRIMARY KEY NONCLUSTERED
        ([MessageId], [HandlerType], [TenantId], [TenantIdLength])
);
```

A genuinely untenanted system row (or a row anchored during a single-tenant→multi-tenant migration) binds the reserved sentinel `'__untenanted__'`. The framework rejects that exact identifier as a tenant id, so the sentinel can never collide with a tenant literal.

SQL Server pads strings for equality comparisons even under binary collation. The store compares tenant bytes and lengths, and the computed key component allows `tenant` and `tenant ` to own separate rows. Do not trim tenant identifiers. The nonclustered primary key accommodates the declared maximum message, handler and tenant lengths.

Provision the complete table from the package's `001_CreateInboxSchema.MultiTenant.sql`. Inbox operations and atomic outbox completion reject older three-column tenant keys and unverified computed-column substitutes before writing. Re-running the create script does not upgrade an existing table; provision the required schema before starting the application. Successful verification is cached, so keep the schema stable while the application runs.
:::

:::warning Lease expiry and ownership columns are required
SQL Server uses `LeaseExpiresAtUtc` for the deadline and `LeaseToken` for independent ownership.
PostgreSQL uses `lease_expires_at` and `lease_token`; Oracle uses its corresponding deadline and token
columns. Provision the complete shipped create script for a new database. For an existing inbox table,
stop old writers and apply the package's `002_AddLeaseToken.sql` migration before starting the upgraded
application. Startup schema validation rejects the missing-token shape; re-running the create script
does not migrate an existing table.
:::

## Retry Backoff Schedule

On a provider supporting durable schedules, the inbox processor records a failure with its next eligible time (`IBackoffCalculator.CalculateDelay(attempt)`). The failed-entry branch of recovery excludes the entry until that time elapses:

```sql
WHERE Status = @FailedStatus
  AND RecoveryDisposition = 0
  AND (NextAttemptAt IS NULL OR NextAttemptAt <= @now)
```

The full recovery query also admits expired recorded leases and applies the last-attempt floor. Retry count does not exclude unfinished recovery.

SQL Server and Oracle persist per-entry backoff schedules. The retry drain records the failure and
schedule together through `ILeasedInboxStore.FailRetryAsync`; other leased providers receive no schedule
and use the last-attempt floor. The telemetry and encrypting decorators forward the effective capability:
an explicit false capability report takes precedence over interface presence.

### Ownership of a retry attempt

`GetAllTenantsRecoveryEntriesAsync` produces candidates. Before acting, `TryAcquireRecoveryLeaseAsync`
atomically rechecks status, the recovery disposition, the last-attempt floor and any durable schedule.
Its `InboxRetryLease` carries the current failure count with ownership. Below `MaxAttempts`, the drain
can invoke the handler. At or above it, the drain routes directly to the dead-letter queue without
another handler invocation or failure increment, including when inbound middleware exhausted the budget.

After enqueue acknowledges, `RecordRecoveryDispositionAsync` records `DeadLetterAcknowledged` under
the current ownership and count. Explicit `NullDeadLetterQueue` registration records `Discarded`.
Both remain `Failed`, not successfully processed. The disposition excludes further background recovery;
raising `MaxAttempts` does not replay an acknowledged entry. An enqueue acknowledgement carries the
selected queue's retention contract; choose a retaining implementation when custody is required.

If publication throws or acknowledgement is unknown, the entry remains replayable after lease expiry.
Publication may repeat. A just-failed final handler is charged only after acknowledgement, so that
handler can also repeat when this acknowledgement or storage write fails. `MaxAttempts` bounds recorded
failures, not actual executions across ambiguous outcomes. Consumers must tolerate duplicates.

Ordinary successful admission, `MarkProcessing` or `MarkFailed` clears an earlier recovery disposition
without resetting the failure count. Successful completion remains unfenced and dominant, clears the
disposition, and records `Processed`. Existing max-filtered inventory and `TryAcquireRetryLeaseAsync`
retain their predicates; only the new recovery operations exclude acknowledged dispositions.

Without effective leasing support, recovery requires exclusive access to the **whole entry lifecycle**,
including inbound processing, administration and deletion/recreation. Running only one drain does not
exclude those writers. The administrative outcome method checks status and count atomically, but cannot
fence a competing operation that recreates the same state. There is no automatic check of this deployment obligation.

When the drain re-enters inbox middleware, the leased path borrows the drain's settlement responsibility
before attempting another acquisition. It does not independently consume an attempt after lease expiry.
Provider-native scoped transactions retain precedence over this leased path.

Custom stores must implement the required recovery inventory/outcome members on `IInboxStoreAdmin`
and the required recovery admission/outcome members on `ILeasedInboxStore`, in addition to the existing
retry methods. Composing acquisition with a later count read or unconditional outcome write is unsafe.
The leased outcome requires `Processing`, the current ownership term, matching receipt count and no
previous disposition. Expiry alone does not reject an unreplaced holder; a successor's term does.

Stop old writers before upgrading. For SQL Server, PostgreSQL and Oracle, apply `002_AddLeaseToken.sql`
if needed and then the package's `003_AddRecoveryDisposition.sql` before starting new writers. Existing
Elasticsearch indexes need the integer `recoveryDisposition` mapping described in that package's README.
Missing legacy document markers mean `None`; neither failure count nor error text proves an old DLQ
acknowledgement. Upgrading may therefore republish previously acknowledged legacy dead letters instead
of silently hiding stranded work. Mixed-version writers are not supported by this migration.
Acknowledged failed rows retain the existing failed-row retention policy; no new TTL or cleanup is added.

Timing is provider-specific; lease expiry and failure timestamps need not use the same clock. DynamoDB
relies on synchronized application clocks. MongoDB's timestamp resolution can conservatively defer eligibility by less
than one millisecond as the cutoff advances. These limits do not weaken the ownership predicate.

### Cancellation after a retry succeeds

Once a retried handler succeeds, the inbox processor records deduplication and completion using one
cancellation window independent of the caller and batch tokens. The window lasts
`InboxOptions.BatchTuning.BatchProcessingTimeout` (five minutes by default). The same rule applies when
deduplication already establishes that the message was handled. A host shutdown or batch timeout therefore
does not immediately cancel these writes after the work has completed.

The drain may still report cancellation after recording completion. Stores must honor the finalization
token to stop promptly when its window expires. A finalization failure is not charged as a handler failure,
but a process crash or unsuccessful completion write can still cause redelivery: handlers must remain
idempotent. A handler interrupted before returning success retains the normal cancellation behavior.

:::warning Schema migration (SQL Server)
The `NextAttemptAt` column backs this feature and is included in the [schema above](#sql-server). **Inbox tables created before this column existed must add it** — the store does not auto-create or alter tables:

```sql
ALTER TABLE [dbo].[inbox_messages]
    ADD [NextAttemptAt] DATETIMEOFFSET NULL;
```

A `NULL` `NextAttemptAt` keeps the entry immediately eligible, so existing rows are unaffected.
:::

## Message Identity

### Default Identity

For an `IDomainEvent`, the inbox uses its `EventId`. For other messages, it resolves identity through
the context and fallbacks below; a message can supply its own `MessageId`:

```csharp
using Excalibur.Dispatch;

public record OrderCreatedEvent(
    Guid OrderId,
    string CustomerId) : IDispatchEvent
{
    // Used when no higher-priority context identity is supplied
    public string MessageId { get; init; } = Guid.NewGuid().ToString();
}
```

### Message Identity Fallbacks

When `IMessageContext.MessageId` is empty, the inbox middleware resolves an identity in this order,
and skips deduplication only if every step yields nothing:

1. `IDomainEvent.EventId` — the message's own identity, part of its payload.
2. The `MessageId` of an `IMessageEnvelope` stored in `Items` under `"MessageEnvelope"` — the
   producer's identity, carried on the wire with the message.
3. A `"MessageId"` entry in `IMessageContext.Items`, placed there by a middleware.
4. An identity **assigned** to `IMessageContext.MessageId`.
5. A `MessageId` property on the message type.

**The order is ranked by stability across a redelivery, not by cost, and that is why the context
comes fourth rather than first.** `MessageContext.MessageId` mints a fresh value in its own getter
when nobody assigned one, and a context is constructed per dispatch — so a minted value names *this
delivery*, not this message, and two deliveries of one message would resolve two different keys and
be processed twice. **A minted value is refused.** A payload-borne identity is identical on every
delivery by construction, so it outranks the context entirely.

There is deliberately no `CorrelationId` fallback. A correlation id names a *conversation*, so using
it as the deduplication key collapses every message in that conversation to a single entry and
suppresses all but the first as duplicates. If none of the steps above yields an identity, the
middleware skips deduplication rather than guessing a key — and records that it did, on a counter
naming the message type — so give the message an identity you control, as shown below.

### The key's second term is the message's DECLARED name

The `HandlerType` column carries the name the message declares through `[MessageName]`, not a name
derived from its CLR type. **Declare `[MessageName]` on every message you deduplicate.** A CLR type
name embeds the namespace and the assembly, so a namespace move or a class rename would change an
identity you never chose: a message handled before a deployment and redelivered after it would miss
its own entry and run again.

A message declaring no name is still deduplicated — its term falls back to the CLR name plus the
assembly — but its key is stable only while that namespace, type name and assembly are unchanged.

Two consequences worth stating plainly:

- **The term names the MESSAGE, not a handler.** The inbox stage runs before the handler fan-out, so
  one claim covers every handler a dispatch invokes. Two handlers of one message do *not* deduplicate
  separately.
- **`[MessageNameAlias]` does not preserve the key.** Renaming a message by declaring a new name and
  keeping the old one as an alias keeps your stored data readable, and still changes the dedup key —
  re-opening the duplicate window for whatever is in flight at the time.

**Changing any key term is a quiesced deployment, not a rolling one.** The claim is what excludes a
concurrent duplicate, and it excludes on the key, so two running versions that compose different keys
claim different rows: neither claim is refused and both handlers run on the same message. Stop the
consumers, drain `Processing` and `Failed` to empty, deploy, restart.

**Draining is not the whole procedure, and the step people miss is the one that matters.** Your
`Processed` marks are what suppress a duplicate, and they are stored under the *old* key — so after the
upgrade they suppress nothing, and that is true with only one version running. A message already
handled, then redelivered after the deploy (a crash before acknowledgement, a broker redrive, an offset
reset, a dead-letter replay) finds no entry and **runs a second time**. Draining cannot prevent it: the
rows that would have stopped it are precisely the `Processed` ones you keep.

Those marks are worthless after the change anyway — nothing will ever look them up again — so discard
them on purpose:

```csharp
using Excalibur.Dispatch;

public static class InboxCleanup
{
    public static async Task PurgeAsync(IInboxStore inboxStore, CancellationToken cancellationToken)
    {
        // Step 2 of the upgrade, between draining and deploying.
        // Safe only AFTER the drain: nothing is in flight, so no mark you discard is protecting a live delivery.
        var admin = (IInboxStoreAdmin)inboxStore;
        var purged = await admin.CleanupAllTenantsProcessedEntriesAsync(
            DateTimeOffset.UtcNow, cancellationToken);
    }
}
```

So the full upgrade is: **stop the consumers → drain `Processing` and `Failed` to empty → purge the
processed marks → deploy → restart.** Done in that order there is no lapse at all.

**If you cannot purge**, skip that step and plan for the consequence instead: deduplication lapses to
**at-least-once** for one redelivery per message still inside your retention window, which your handlers
must already tolerate. The exposure ends when those marks age out, so it lasts for your retention
window, **not** for the deployment — and on SQL Server, PostgreSQL, Oracle, Firestore and Elasticsearch
nothing expires a mark by default, so that window does not close on its own until you configure
retention.

:::tip Checking that the inbox is drained
Check it by **listing the entries**, not by looking up the keys your new build composes. The new build
composes new keys while the entries are still under the old ones, so every lookup answers "not found"
and an undrained inbox reads as drained.
:::

To deduplicate on a business key rather than a transport identity, set that key as the message's
`MessageId` when you construct the message, or write it into `IMessageContext.MessageId` from a
middleware that runs before the inbox stage:

```csharp
[MessageName("Contoso.Orders.OrderCreated")]
public record OrderCreatedEvent(Guid OrderId, string CustomerId) : IDispatchEvent
{
    // Deduplicate on the business key rather than a fresh transport id
    public string MessageId { get; init; } = $"order-created-{OrderId}";
}
```

## Cleanup

### Manual Cleanup

The `IInboxStoreAdmin.CleanupAllTenantsProcessedEntriesAsync` method removes processed entries older than the specified cutoff timestamp, across every tenant. Administrative operations (cleanup, statistics, failed entry queries) are on the separate `IInboxStoreAdmin` interface:

```csharp
public class InboxCleanupJob
{
    private readonly IInboxStoreAdmin _adminStore;
    private readonly ILogger<InboxCleanupJob> _logger;

    public async Task CleanupAsync(CancellationToken ct)
    {
        var olderThan = DateTimeOffset.UtcNow.AddDays(-7);
        var deleted = await _adminStore.CleanupAllTenantsProcessedEntriesAsync(olderThan, ct);
        _logger.LogInformation("Cleaned up {Count} expired inbox entries", deleted);
    }
}
```

### Scheduled Cleanup with Hosted Service

Register the inbox hosted service for automatic background cleanup:

```csharp
// The default inbox processor requires an explicit dead-letter decision -- see Before You Start.
services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
services.AddInboxHostedService();
```

## Deduplication Scope

The inbox store identifies every entry by a composite `(MessageId, HandlerType)` (extended to
`(MessageId, HandlerType, TenantId)` in a multi-tenant deployment). The store contract lets a caller
choose any scope for the second component, so several handlers can track the same message
independently.

SQL Server's multi-tenant physical key also includes the computed `TenantIdLength` discriminator
described in [Database Schema](#database-schema); the logical identity remains the same.

**The inbox middleware does not do that.** It runs once per message, before handlers are resolved, so
it has no single handler to name — it deduplicates per **message type** and passes the message type's
fully qualified name as the scope. A message admitted by the inbox is therefore delivered to every
handler registered for it, or to none of them:

```text
// One inbox entry per (message id, OrderCreatedEvent). Both handlers run, or neither does.
public sealed class SendEmailHandler : IEventHandler<OrderCreatedEvent> { }
public sealed class UpdateInventoryHandler : IEventHandler<OrderCreatedEvent> { }
```

Concurrent redeliveries are blocked by the atomic claim, and a crash mid-handler results in a
reclaim-and-retry — so handlers must be idempotent. If two handlers of the same event need to
succeed and fail independently, give them separate message types, or track completion inside each
handler against your own store.

## Distributed Deduplication

You do not implement this yourself. Ten inbox providers ship — SQL Server, PostgreSQL, Oracle,
MongoDB, Cosmos DB, DynamoDB, Firestore, Elasticsearch, Redis and in-memory — and each one already
provides the atomic semantics below. Select one:

```csharp
services.AddExcaliburInbox(inbox => inbox.UseSqlServer(sql => sql
    .ConnectionString(connectionString)
    .DeduplicationWindow(TimeSpan.FromHours(24))));
```

`DeduplicationWindow` is the knob that bounds the duplicate window the inbox guarantee is stated
against, which is the main reason to use a shipped provider rather than writing a store.

The sketch that follows is **how the shipped store works internally** — it is here to explain the
atomic "first writer wins" mechanism behind `TryMarkAsProcessedAsync()`, not a template to copy:

<!-- ignore: partial implementation -- this fence shows only the members the section teaches; the full contract has more, so it is illustrative rather than copy-ready -->
```text
// SQL Server uses MERGE with HOLDLOCK for atomic check-and-mark
// Redis uses atomic SET NX operations

// Both ensure only one instance processes each message
// (one member of IInboxStore shown; the real store implements all six)
public class SqlServerInboxStore : IInboxStore
{
    public async ValueTask<bool> TryMarkAsProcessedAsync(
        string messageId,
        string handlerType,
        CancellationToken cancellationToken)
    {
        // Returns true if this is the first processor
        // Returns false if already processed (duplicate)
    }
}
```

For multi-instance deployments, the atomic deduplication check prevents race conditions without requiring explicit distributed locks.

## Provider-Native Transactional Inbox (SQL Server, PostgreSQL, MongoDB & Cosmos DB)

The default inbox guarantee is **exactly-once for concurrent redelivery, at-least-once across a process crash** — because the claim and the "mark processed" are two steps, not one transaction, a crash between the handler and the mark leaves the message to be reclaimed and re-run (so your handler must be idempotent).

SQL Server, PostgreSQL, MongoDB, and Azure Cosmos DB can do better. Their **provider-native transactional inbox** runs the duplicate check, your handler, and the processed-mark inside a **single native transaction** that commits or rolls back atomically. Your handler's own writes — enlisted on the same transaction — commit together with the mark, or not at all. This closes the crash window: there is no state where the handler's effect is durable but the mark is missing.

The guarantee holds on the success path. If the handler throws, the whole native transaction rolls back — nothing is marked processed, and the message is redelivered for retry.

### Enablement differs by provider

The middleware always probes the store's `SupportsScopedTransactional` capability and uses the transactional path when it is available, falling back transparently to the at-least-once idempotent claim protocol otherwise — never a false atomic advertisement. How a store *reports* that capability differs:

- **SQL Server and PostgreSQL — always on.** The relational stores run the handler inside a local `IDbTransaction` and report `SupportsScopedTransactional = true` unconditionally. No option to set: registering `AddSqlServerInboxStore(...)` / the Postgres inbox store is all that's required.
- **MongoDB and Cosmos DB — opt-in.** These report the capability only once you configure the native transaction primitive (a replica-set session / a shared logical partition), because without it the primitive isn't available.

```csharp
// SQL Server / PostgreSQL — nothing to configure; the transactional path is
// active as soon as the relational inbox store is registered.

// MongoDB — requires a replica set (transactions are a replica-set feature)
services.Configure<MongoDbInboxOptions>(mongo =>
{
    mongo.EnableTransactions = true;
});

// Azure Cosmos DB — the processed-mark and the handler's batch must share one
// logical partition, so set the shared partition-key value to opt in.
services.Configure<CosmosDbInboxOptions>(cosmos =>
{
    cosmos.SharedPartitionKey = "inbox";
});
```

No handler code change is required for the exactly-once mark itself — the middleware selects the transactional path automatically for any store that reports the capability.

### Enlisting handler writes in the same transaction

For your handler's own writes to commit atomically with the processed-mark, enlist them on the native transaction handed to the middleware. Read the scope from the `context` parameter of `HandleAsync` and cast it to the provider-native handle:

```csharp
public sealed class OrderCreatedHandler(IMongoCollection<Order> orders)
    : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken ct)
    {
        // Non-null only on the transactional path; null under the at-least-once claim path.
        var scope = context.GetInboxTransactionScope();
        var order = new Order(@event.OrderId, @event.CustomerId);

        if (scope is not null)
        {
            // MongoDB: obtain the native session and pass it to your driver calls.
            var session = scope.AsMongoSession();
            await orders.InsertOneAsync(session, order, cancellationToken: ct);
            // This write commits atomically with the inbox processed-mark.
        }
        else
        {
            // Fallback: no scoped transaction — use your own connection/session.
            // Writes are NOT atomic with the mark, so this path must be idempotent.
            await orders.InsertOneAsync(order, cancellationToken: ct);
        }
    }
}
```

On Cosmos DB, obtain the batch instead with `scope.AsCosmosBatch()` and add your operations to the returned `TransactionalBatch`. Writes made outside the scope are not enlisted and are therefore not atomic with the mark.

On **SQL Server and PostgreSQL**, obtain the active `IDbTransaction` with `scope.AsSqlTransaction()` and enlist your own commands (Dapper, ADO.NET) on it — they commit atomically with the processed-mark:

```csharp
using Dapper; // ExecuteAsync is a Dapper extension on IDbConnection

using System.Data;
public sealed class OrderCreatedHandler : IEventHandler<OrderCreatedEvent>
{
    public async ValueTask HandleAsync(OrderCreatedEvent @event, IMessageContext context, CancellationToken ct)
    {
        var scope = context.GetInboxTransactionScope();

        if (scope is not null)
        {
            // Relational: enlist your write on the same local transaction.
            var tx = scope.AsSqlTransaction();
            await tx.Connection!.ExecuteAsync(
                "INSERT INTO orders (id, customer_id) VALUES (@Id, @CustomerId)",
                new { Id = @event.OrderId, CustomerId = @event.CustomerId },
                transaction: tx);
            // Commits atomically with the inbox processed-mark.
        }
        else
        {
            // Fallback: no scoped transaction — use your own connection.
            // Writes are NOT atomic with the mark, so this path must be idempotent.
        }
    }
}
```

`AsSqlTransaction()` fails loudly with `InvalidOperationException` if called on a non-relational scope (for example a MongoDB or Cosmos DB scope), surfacing a provider mismatch immediately rather than returning null.

:::warning Provider requirements
- **MongoDB** — `EnableTransactions` requires a **replica set**. Even with the flag set, starting a transaction against a standalone server fails loudly at runtime.
- **Cosmos DB** — a `TransactionalBatch` is single-partition, so the processed-mark and the handler's writes must share one logical partition. Set `SharedPartitionKey`; without it the store reports `SupportsTransactional = false` and falls back to the claim protocol.
:::

## Health Checks

```csharp
services.AddHealthChecks()
    .AddInboxHealthCheck(options =>
    {
        options.UnhealthyInactivityTimeout = TimeSpan.FromMinutes(5);
        options.DegradedInactivityTimeout = TimeSpan.FromMinutes(2);
    });
```

## Metrics

Inbox metrics are included in the core Dispatch metrics:

```csharp
services.AddOpenTelemetry()
    .WithMetrics(metrics =>
    {
        metrics.AddDispatchMetrics();
        // Includes inbox-related metrics:
        // - dispatch.messages.processed
        // - dispatch.messages.duplicates
        // - dispatch.messages.duration
    });
```

## Testing

### Verify Idempotency

Test idempotency by registering the in-memory inbox store and verifying duplicate messages are ignored:

```csharp
using System.Data;

using Dapper;
public class OrderHandlerTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public OrderHandlerTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                // Use in-memory inbox for testing
                services.AddInMemoryInboxStore();
            });
        });
    }

    [Fact]
    public async Task Duplicate_Message_Is_Ignored()
    {
        // Arrange
        using var scope = _factory.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var db = scope.ServiceProvider.GetRequiredService<IDbConnection>();

        var orderId = Guid.NewGuid();
        var @event = new OrderCreatedEvent(orderId, "customer-1");

        // Act - Dispatch same event twice
        await dispatcher.DispatchAsync(@event, CancellationToken.None);
        await dispatcher.DispatchAsync(@event, CancellationToken.None);

        // Assert - Only one order created (the inbox skipped the duplicate)
        var orders = await db.QueryAsync<Order>(
            "SELECT * FROM Orders WHERE Id = @Id",
            new { Id = orderId });
        orders.Should().HaveCount(1);
    }
}
```

### Unit Test with IInboxStore

For unit tests, mock the inbox store:

```csharp
[Fact]
public async Task Handler_Skips_Duplicate_Message()
{
    // Arrange
    var inboxStore = A.Fake<IInboxStore>();
    var messageId = "order-123";
    var handlerType = typeof(CreateOrderHandler).FullName!;

    // First call returns false (not processed), second returns true (duplicate)
    A.CallTo(() => inboxStore.TryMarkAsProcessedAsync(messageId, handlerType, A<CancellationToken>._))
        .ReturnsNextFromSequence(true, false);

    // Act & Assert via handler invocation
}
```

## Processing Modes

The inbox supports three processing modes:

| Mode | Component | Use Case |
|------|-----------|----------|
| **Pipeline** | `InboxMiddleware` | Deduplicate every message that flows through the dispatch pipeline |
| **Background service** | `InboxService` via `AddInboxHostedService()` | Background cleanup and reprocessing of failed inbox entries |
| **Manual** | `IInboxProcessor` | Serverless environments (Azure Functions, AWS Lambda) — trigger processing on demand |

### Pipeline Mode

:::warning Registering an inbox store is NOT enough — you must also place the middleware
`AddDispatch` makes `InboxMiddleware` *resolvable*; it does **not** put it in the pipeline. No shipped
profile contains it, so a host that registers an inbox store and nothing else deduplicates **nothing**.
Call `UseInbox()` (or its alias `UseIdempotency()`) explicitly.

This applies to the granular `AddDispatch` composition shown here. The full-stack metapackages
(`AddExcaliburSqlServer`, `AddExcaliburPostgres`) place the middleware for you while their `UseInbox`
option is left at its default, so on that path no extra call is required.
:::

Deduplicate after authentication and before validation:

```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseAuthentication()
            .UseAuthorization()
            .UseInbox()
            .UseValidation();
});
```

### Background Service

Register the inbox hosted service for background cleanup and maintenance:

```csharp
// The default inbox processor requires an explicit dead-letter decision -- see Before You Start.
services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
services.AddInboxHostedService();
```

### Manual Processing

For serverless or manual trigger scenarios:

```csharp
public class InboxCleanupFunction
{
    private readonly IInboxProcessor _processor;

    [Function("CleanupInbox")]
    public async Task Run([TimerTrigger("0 */30 * * * *")] TimerInfo timer)
    {
        await _processor.DispatchPendingMessagesAsync(CancellationToken.None);
    }
}
```

## Best Practices

:::warning Deduplication is bounded by a retention window, and on five providers it already defaults to 7 days

The processed mark is what makes a redelivery a duplicate, so once it expires a redelivery is
indistinguishable from a first delivery and **your handler runs again and reports success**. This is not the
same as the lease window — the lease bounds how long a crashed processor holds a message; this bounds how
long the framework remembers the message was processed at all.

| provider | default window | option |
|---|---|---|
| SQL Server, PostgreSQL, Oracle | **unbounded** — nothing expires the mark on its own | the compliance retention policy's `RetentionDays` |
| Redis, DynamoDB, MongoDB | 7 days | `DefaultTtlSeconds` — `0` disables expiry |
| Cosmos DB | 7 days | `DefaultTimeToLiveSeconds` — **`-1`** disables expiry |
| InMemory | 7 days | `RetentionPeriod` |

Two things catch people out. The sentinel for "never expire" is `0` on three providers but **`-1`** on
Cosmos DB, so a value learned from one does not transfer. And on a relational provider, setting the window
means configuring **retention**, not calling `DeduplicationWindow(...)` on the SQL Server builder — that
method's value is currently read by nothing.

**If any redelivery path you operate can take longer than the window** — a dead-letter replay, an offset
reset, a broker redrive — either raise the window past it, disable expiry where the provider allows it, or
make the handler idempotent on its own. Nothing reports the moment a mark expires.

:::

| Practice | Recommendation |
|----------|----------------|
| Retention | 7 days minimum, match message TTL |
| Identity | Use business keys when possible |
| Scope | Deduplication is per message type; split message types when handlers must fail independently |
| Cleanup | Regular cleanup to manage storage |
| Locking | Use distributed locks in clusters |
| Identity source | Carry the deduplication key on the message id, not on a handler attribute |

## Next Steps

- [Outbox Pattern](outbox.md) -- Reliable publishing
- [Dead Letter](dead-letter.md) -- Handle failed messages

## See Also

- [Outbox Pattern](outbox.md) -- Ensure reliable message publishing with transactional outbox storage
- [Idempotent Consumer Guide](idempotent-consumer.md) -- Narrative walkthrough of deduplication concepts and strategies
- [Outbox Setup & Configuration](../configuration/outbox-setup.md) -- Infrastructure setup for outbox and inbox stores
