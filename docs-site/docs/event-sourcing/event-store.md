---
sidebar_position: 4
title: Event Store
description: Persist and load events from the event store
---

# Event Store

The event store is the persistence layer for event-sourced aggregates. It stores events immutably with optimistic concurrency control.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.EventSourcing
  dotnet add package Excalibur.EventSourcing.SqlServer  # or your provider
  ```
- Familiarity with [event sourcing concepts](./index.md) and [domain events](./domain-events.md)

## Core Interface

```csharp
public interface IEventStore
{
    // Load all events for an aggregate
    ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
        string aggregateId,
        string aggregateType,
        CancellationToken cancellationToken);

    // Load events starting from a version (used with snapshots)
    ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
        string aggregateId,
        string aggregateType,
        long fromVersion,
        CancellationToken cancellationToken);

    // Append already-serialized events with optimistic concurrency
    ValueTask<AppendResult> AppendAsync(
        string aggregateId,
        string aggregateType,
        IEnumerable<EventData> events,
        long expectedVersion,
        CancellationToken cancellationToken);
}
```

> **Note:** Methods return `ValueTask` to avoid allocations for synchronous completions (e.g., cache hits). `StoredEvent` is the persisted envelope: the payload and metadata bytes the store wrote, plus the version, type name and timestamp.

The store never serializes. `AppendAsync` takes `EventData` (event id, type name, occurrence time, payload bytes, optional metadata bytes) and persists those bytes exactly as given. `EventSourcedRepository` builds them for you. When you append directly, build them with the registered `EventDataEncoder`, which encodes each payload with the host's `IEventSerializer` (the serializer every reader decodes with) and refuses an event type your source-generated context does not declare before anything is written:

```csharp
var encoder = services.GetRequiredService<EventDataEncoder>();
var eventData = encoder.Encode(domainEvents, aggregateId: "order-123", aggregateType: "Order");
```

Each event in one append batch must have a distinct `EventId`. The stores compare IDs
ordinally, so `event-1` and `EVENT-1` are different identities. Repeating an ID in the
same batch is a caller error: `AppendAsync` throws `ArgumentException` before accessing
storage and writes none of the batch. Give separate events separate identities; preserve
the original ordered events and identities when reconciling or retrying the same append.
This batch check does not create a store-wide deduplication service.

## Configuration

### SQL Server

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.UseEventStore<SqlServerEventStore>();
}));

// SQL Server event store is typically added via Excalibur.Hosting
services.AddSqlServerEventStore(opts => opts.ConnectionString = connectionString);
```

### PostgreSQL

```csharp
// Fluent builder registration (5 canonical connection overloads)
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UsePostgres(pg =>
    {
        pg.ConnectionString(connectionString)
          .EventStoreSchema("events");
    });
}));

// With pre-configured NpgsqlDataSource
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UsePostgres(pg => pg.DataSource(npgsqlDataSource));
}));
```

See [Event Store Providers](providers.md) for full PostgreSQL setup details including all 5 connection overloads.

### In-Memory (Testing)

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.UseEventStore<InMemoryEventStore>();
}));
```

## Database Schema

### SQL Server Schema

```sql
CREATE TABLE [events].[Events] (
    -- Assigned by the STORE, not the database: allocated from the [events].[EventsPosition] counter
    -- row inside the appending transaction. See that table below for why.
    [Position] BIGINT NOT NULL,
    -- Original append ownership survives payload archival and erasure.
    [BatchFirstPosition] BIGINT NOT NULL,
    [BatchEventCount] INT NOT NULL,
    [AppendKind] TINYINT NOT NULL,
    [EventId] NVARCHAR(256) NOT NULL,
    [AggregateId] NVARCHAR(256) NOT NULL,
    [AggregateType] NVARCHAR(256) NOT NULL,
    [Version] BIGINT NOT NULL,
    [EventType] NVARCHAR(512) NOT NULL,
    -- Binary, and MUST be nullable: erasure sets EventData to NULL to tombstone an
    -- event while preserving its position. A NOT NULL column makes erasure fail.
    [EventData] VARBINARY(MAX) NULL,
    [Metadata] VARBINARY(MAX) NULL,
    [Timestamp] DATETIMEOFFSET NOT NULL,
    -- Set when the payload has been moved to cold storage; the row and its position stay.
    [ArchivedAt] DATETIMEOFFSET NULL,
    -- NOT NULL, and part of the stream key below. Every write binds a tenant term: a
    -- single-tenant (unscoped) host stores the reserved '__untenanted__' sentinel here rather
    -- than omitting the column, so there is exactly one way to say "this event has no tenant"
    -- and it is a value. The sentinel is concrete because a NULL discriminator cannot
    -- participate in a unique constraint on any provider.
    -- Binary collation: the server default is typically case-insensitive, so without it a
    -- scoped read matches another tenant whose identifier differs only by case.
    [TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,

    -- Computed, PERSISTED, and part of both unique keys below. SQL Server compares trailing
    -- whitespace as insignificant even under a binary collation, so 'acme' and 'acme ' are one
    -- value to a key built on the string alone. Pairing each key column with its own byte length
    -- restores the distinction, which is why these are key columns and not diagnostics. Omit them
    -- and two identifiers differing only by trailing whitespace collapse into one stream.
    [AggregateIdLength]   AS DATALENGTH([AggregateId])   PERSISTED,
    [AggregateTypeLength] AS DATALENGTH([AggregateType]) PERSISTED,
    [EventIdLength]       AS DATALENGTH([EventId])       PERSISTED,
    [TenantIdLength]      AS DATALENGTH([TenantId])      PERSISTED,

    CONSTRAINT [PK_Events_Position] PRIMARY KEY CLUSTERED ([Position]),
    -- Event-id uniqueness is PER TENANT, not global. A global UNIQUE([EventId]) would make one
    -- tenant's event id collide with another's, which is the same tenant-identity argument made
    -- for the stream key below -- an id is unique within the tenant that issued it.
    CONSTRAINT [UQ_Events_EventId]
        UNIQUE ([TenantId], [TenantIdLength], [EventId], [EventIdLength]),
    -- The tenant participates in stream IDENTITY, not merely in read filters, which makes
    -- optimistic concurrency per-tenant rather than global. Leaving it out of this key while
    -- the version probe is tenant-scoped makes the two disagree: the probe reports "no such
    -- aggregate" for a tenant that has never used the id, while the insert collides with
    -- another tenant's row. The caller sees a retryable concurrency conflict whose retry
    -- re-probes and collides again, so it never converges.
    CONSTRAINT [UQ_Events_Aggregate_Version]
        UNIQUE ([AggregateId], [AggregateIdLength], [AggregateType], [AggregateTypeLength],
                [Version], [TenantId], [TenantIdLength])
);

-- The global position counter. The store allocates each append's position by UPDATEing this row
-- inside the appending transaction: the row lock is released only at COMMIT and the increment rolls
-- back with the transaction, so an aborted append burns no position. The committed positions are
-- therefore a contiguous prefix at each instant. Safe checkpoint advancement ALSO requires a reader
-- that cannot skip a lower position while concurrent commits occur. The counter alone does not make
-- a scan atomic. An IDENTITY alone cannot provide these guarantees: rollback can leave a permanent
-- hole and concurrent appends can commit in the opposite order to their allocated positions.
CREATE TABLE [events].[EventsPosition] (
    -- Singleton by construction: a second counter row would reintroduce gaps.
    [Id]    TINYINT NOT NULL CONSTRAINT [PK_EventsPosition] PRIMARY KEY,
    [Value] BIGINT  NOT NULL,
    CONSTRAINT [CK_EventsPosition_Singleton] CHECK ([Id] = 1)
);
GO

-- Seeded from the table's own high-water mark rather than 0: Position is the PRIMARY KEY, so a
-- counter seeded at 0 against a table that already holds events would reissue existing values.
INSERT INTO [events].[EventsPosition] ([Id], [Value])
SELECT 1, ISNULL((SELECT MAX([Position]) FROM [events].[Events]), 0);
GO


CREATE INDEX [IX_Events_Aggregate] ON [events].[Events] ([AggregateId], [AggregateType], [Version]);
CREATE INDEX [IX_Events_EventType] ON [events].[Events] ([EventType], [Timestamp]);
```

:::caution Ordering and performance

The shared counter row provides contiguous positions. Writers hold its lock until
commit, so competing append transactions can wait for that lock. Preserve this
ordering contract when considering alternative allocation schemes: an `IDENTITY`
allocation alone does not establish contiguous committed visibility.

**The append ceiling.** On SQL Server, PostgreSQL, Oracle and SQLite every append in
one event-store database takes the same counter row, across all aggregates and all
tenants, and holds it until its transaction commits. Appends to that database are
therefore serialized: sustained append throughput cannot exceed one append per
allocation-to-commit interval, whatever the number of writers or aggregates. A
multi-event append pays that interval once. The cost is paid even by an application
that never reads the global stream. If one database cannot sustain your append rate,
split it with [tenant sharding](tenant-sharding.md), which gives each shard its own counter.

Positions are allocated on every append, not only when a global reader is registered.
The database is shared by every process that writes to it, and whether a process
registered a projection is a property of that process: an append made without a
position could never be read by a projection added later or running elsewhere, and
assigning positions afterwards would put them out of commit order.

**Historical SQL Server observation.** These retained figures came from an
interleaved insert/counter experiment on one machine. The source revision,
complete environment, repetitions and uncertainty are not recorded here. They do
not establish current capacity, a speedup or zero counter-allocation cost.

| | ms per operation, measured November 2026 |
|---|---:|
| a plain insert in its own transaction | 2.00 |
| **the same insert plus the counter allocation, one transaction** | **1.91** |
| the counter allocation and insert, with the commit removed from the measurement | 0.020 |

The 0.020 ms row has a different measurement boundary from the transaction rows.
The 2.00 versus 1.91 ms observations do not establish that adding the counter is
faster or free. Throughput depends on the full append operation, transaction size,
storage, contention and database behavior; commit latency alone cannot predict it.
Faster storage can change those costs without removing the serialization requirement.

The following serial insert probe observes one transaction workload. It does not
measure the event store's append ceiling. Use a disposable probe table.

```sql
-- Elapsed milliseconds per serial insert transaction, including loop overhead.
DECLARE @i INT = 0, @t0 DATETIME2(7) = SYSUTCDATETIME();
WHILE @i < 1000
BEGIN
    BEGIN TRAN;
    INSERT dbo.YourProbeTable (Payload) VALUES ('x');
    COMMIT;
    SET @i += 1;
END
SELECT CAST(DATEDIFF_BIG(microsecond, @t0, SYSUTCDATETIME()) / 1000.0 / 1000 AS DECIMAL(10, 3)) AS ms_per_commit;
```

Repeat under controlled conditions. Variation warrants investigating the complete
workload and environment; it does not identify storage as the sole cause. An earlier
container-volume observation ranged from 1.9 to 4.2 ms within half an hour; its
incomplete provenance makes it historical context, not a current capacity figure.

A multi-event append shares one counter-block allocation and transaction. Measure
both per-append and per-event costs; cost is not necessarily independent of event count.

These observations are neither a performance floor nor a specification. Multimodal
distributions make a single mean an incomplete summary. Preserve distributions and
process-level variation before drawing comparisons.

A contiguous committed prefix at one instant is not enough to advance a subscriber
checkpoint safely: a scan can span concurrent commits. The registered SQL Server
`IGlobalStreamQuery.ReadAllAsync` uses a contiguity guard and stops before a gap;
resume from the last delivered position. A type-filtered page is legitimately sparse
and does not supply that same protection, so do not use its maximum position to
advance a shared unfiltered checkpoint. Keep the registered reader and its source
binding when composing projections. Performance changes must preserve both allocation
and reader visibility guarantees; these observations establish no competitor's
correctness or speed.

:::

:::note Upgrading an existing event-store schema

The `TenantId` column persists tenant isolation across load, append, and erasure. If you already run an
earlier `Events` schema, add it before deploying — otherwise, once an ambient tenant is present, every load
and every append fails with `Invalid column name 'TenantId'`:

```sql
ALTER TABLE [events].[Events] ADD [TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NULL;
```

On PostgreSQL the column is `tenant_id`:

```sql
ALTER TABLE events ADD COLUMN IF NOT EXISTS tenant_id VARCHAR(64);
```

:::

### Schema Setup

Create the required tables using the SQL scripts above, or use database migration tools like:
- EF Core migrations (for schema management only)
- DbUp
- Flyway
- Custom SQL deployment scripts

## Using the Event Store

### Through Repository (Recommended)

```csharp
public sealed class OrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly IEventSourcedRepository<Order, Guid> _repository;

    public async ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken ct)
    {
        var order = Order.Create(Guid.NewGuid(), action.CustomerId);
        await _repository.SaveAsync(order, ct);
    }
}
```

### Direct Access

```csharp
public class EventExplorer
{
    private readonly IEventStore _eventStore;

    public async Task<IReadOnlyList<StoredEvent>> GetOrderHistory(
        Guid orderId, CancellationToken ct)
    {
        return await _eventStore.LoadAsync(
            orderId.ToString(), "Order", ct);
    }

    public async Task<IReadOnlyList<StoredEvent>> GetEventsSince(
        Guid orderId, long version, CancellationToken ct)
    {
        return await _eventStore.LoadAsync(
            orderId.ToString(), "Order", version, ct);
    }
}
```

## Optimistic Concurrency

The event store uses version numbers for optimistic concurrency:

```csharp
// Append expects specific version
var newEvents = encoder.Encode(order.GetUncommittedEvents(), "order-123", "Order");
var result = await eventStore.AppendAsync(
    aggregateId: "order-123",
    aggregateType: "Order",
    events: newEvents,
    expectedVersion: 5,  // Must match current version
    ct);

if (!result.Success)
{
    // Not necessarily a conflict: !Success covers BOTH a concurrency conflict and an
    // outright failure, and they call for different responses. Read result.Outcome to
    // tell them apart -- see "Reading the outcome" below.
    throw new ConcurrencyException(result.ErrorMessage!);
}
```

### Reading the outcome

`AppendResult.Outcome` states which of four things happened, rather than leaving you to infer it from a
boolean and an error string:

| `AppendOutcome` | meaning | `Success` | `NextExpectedVersion` |
| --- | --- | --- | --- |
| `Committed` | written by this call | `true` | version of the last event written |
| `AlreadyCommitted` | written by an **earlier** call whose acknowledgement was lost | `true` | the version that call landed at |
| `ConcurrencyConflict` | another writer holds the version you expected | `false` | the **measured** actual version; `null` only when no version read succeeded |
| `Failed` | nothing was written | `false` | always `null` |

`Success` is true for `Committed` and `AlreadyCommitted` alike — in both, the events you asked to append are
durable — so a host that only asks *did it work* is answered correctly without change.

**`NextExpectedVersion` is `long?`.** Every non-null value is one the store *measured*, never your own
expected version echoed back. Versions are zero-based, so a `-1` is the ordinary value meaning *this stream
does not exist* rather than a failure sentinel; *not measured* is `null` instead. A non-null value may be
passed straight back as the next expected version; on `null` you must reload.

**`AlreadyCommitted` carries one obligation.** The rows are durable but were written earlier, so they may
have been acted on in between — present does not imply retrievable. A caller still holding the live payloads
must not assume they are what the store would now return; read them back if your next step depends on the
stored form.

Every provider, including Cosmos DB, DynamoDB and Firestore, returns this `AppendResult`.
Full details, including the factory signatures for anyone implementing a store:
[an append result states its outcome](../migration/append-result-outcome.md).

### Handling Conflicts

```csharp
public async Task HandleWithRetry(UpdateOrderAction action, CancellationToken ct)
{
    const int maxRetries = 3;
    var attempt = 0;

    while (attempt < maxRetries)
    {
        try
        {
            var order = await _repository.GetByIdAsync(action.OrderId, ct);
            order.UpdateShippingAddress(action.Address);
            await _repository.SaveAsync(order, ct);
            return;
        }
        catch (ConcurrencyException)
        {
            attempt++;
            if (attempt >= maxRetries)
                throw;

            // Small delay before retry
            await Task.Delay(100 * attempt, ct);
        }
    }
}
```

### Two different failures, two different retries

The pattern above is the right response to a **genuine** conflict: another writer really did take your
version, so you reload, re-apply the command against the new state, and save. That produces new events with
new identifiers, which is correct — they are genuinely new events.

It is **not** the right response to an **ambiguous** outcome: a timeout, a dropped connection, or any
failure where you never learned whether the append committed. There the events may already be in the
stream, and re-deriving them from a reload creates a second copy of the same business event at the next
version, where nothing can detect it.

For that case, re-present **the same events**:

```csharp ignore
// The events were built and serialized once, before the first attempt. On an ambiguous failure,
// present THE SAME events again at THE SAME expected version -- do NOT rebuild them from a reload.
var events = _encoder.Encode(order.GetUncommittedEvents(), order.Id, nameof(Order));

for (var attempt = 0; attempt < 3; attempt++)
{
    try
    {
        var result = await _eventStore.AppendAsync(
            order.Id, nameof(Order), events, expectedVersion, ct);

        if (result.Success)
        {
            return;
        }

        if (result.IsConcurrencyConflict)
        {
            // A real conflict: somebody else took the version. Reload and re-apply instead.
            break;
        }
    }
    catch (Exception ex) when (ex is TimeoutException or IOException)
    {
        // Ambiguous. The append may have committed. Retrying with the SAME events is safe.
    }
}
```

The store recognises the retry because the events carry the same identifiers, finds them already present,
and reports **success** rather than a conflict — specifically `AppendOutcome.AlreadyCommitted`, which is a
success you can distinguish from a fresh write. Read it when you need to know that the rows predate this
call and may have been acted on since.

### The identifier contract

An event identifier names a **business event**, not an attempt at writing one.

- **Retrying the same command must present the same `EventId`.** That is what lets the store recognise its
  own earlier write and answer honestly.
- **Minting a fresh identifier per attempt is safe but weaker.** The store cannot recognise the retry, so
  you get at-least-once delivery into the stream and your handlers must be idempotent.
- **Never reuse an identifier for a different business event.** This is the one direction the store cannot
  defend against: it will recognise the identifier, report success, and your second event will never be
  written.

## Event Streams

For global stream reading and projections, see the [Projections](projections.md) documentation.

SQL Server and PostgreSQL global queries span tenants. Both `ReadAllAsync` and
`ReadByEventTypeAsync` return `PositionedEvent` items: `GlobalPosition` is the allocated position
(always 1 or more) and `Event.TenantId` is each row's stored tenant term.
`StoredEvent.GlobalPosition` on a per-aggregate load carries the same position on stores that allocate
one and is `null` on Cosmos DB, DynamoDB, Firestore, MongoDB and Redis.
Tenant identifiers retain their casing; `Acme` and `acme` remain distinct. Legacy database rows
with a null tenant column are reported with the explicit `__untenanted__` term.

A null `StoredEvent.TenantId` means the provider or serialized representation did not supply
tenant provenance. It does not mean the event is untenanted. Do not substitute an ambient tenant
or use an unknown value to select a tenant's cold-storage partition. Older archive records without
this property remain readable with an unknown value. This property describes provenance; it does
not add authorization or tenant filtering to the estate-wide global query.

> **Note:** The base `IEventStore` interface focuses on aggregate-level operations. Global stream reading is typically handled by projection infrastructure or CDC (Change Data Capture) patterns.

## Event Serialization

### Configure Serializer

```csharp
// Register event sourcing with SQL Server
services.AddExcalibur(excalibur => excalibur.AddEventSourcing());

// Configure serialization via DI
services.AddJsonSerialization(options =>
{
    options.ConfigureSerializer = json =>
    {
        json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    };
});
```

### Type Discovery

The name an event is stored under is declared on the event type with `[MessageName]`. Nothing is derived from the CLR type, so the type is free to move namespace or assembly without changing what is already written. The `[EventType]` column above holds exactly this declared name:

```csharp
[MessageName("Contoso.Orders.OrderCreated")]
public sealed record OrderCreated(Guid OrderId, string CustomerId) : DomainEvent;
```

The attribute is required — registering an event type that declares no name throws. To change the name later, declare the new one and keep the old as a `[MessageNameAlias]`. See [Stable Message Names](domain-events.md#stable-message-names).

## Archiving and Retention

Archiving is typically handled at the database level. Consider:

- **Table partitioning** by date for efficient archival
- **Database maintenance jobs** to move old events to archive tables
- **Backup strategies** that preserve event history

### GDPR Compliance (Right to Erasure)

:::danger Logical Delete is NOT GDPR Compliant

Simply marking events as "deleted" in metadata does **not** satisfy GDPR Article 17 (Right to Erasure). The personal data still exists in your database and is technically accessible.
:::

**Compliant approaches for event sourcing:**

| Approach | Description |
|----------|-------------|
| **Crypto-shredding** | Encrypt PII with per-user keys; delete key to make data permanently unreadable |
| **Event replacement** | Replace events containing PII with sanitized versions |
| **Physical deletion** | Delete events entirely (controversial, breaks immutability) |

**Recommended: Crypto-shredding**

Store PII encrypted with user-specific encryption keys. When a GDPR erasure request is received, delete the encryption key - the data becomes permanently unreadable.

```csharp
// Configure GDPR erasure with crypto-shredding
services.AddGdprErasure(options =>
{
    options.DefaultGracePeriod = TimeSpan.FromHours(72);
    // Verification is unconditional and needs no option: a completion certificate is issued only
    // when the key provider confirms every enumerated key destroyed. With no verification service
    // registered, requests stay in awaiting-key-destruction and are reported on every pass.
});
```

See [GDPR Erasure](../compliance/gdpr-erasure.md) for complete implementation including:
- Erasure request workflow
- Legal hold management
- Compliance certificates
- Data inventory tracking

## Migrating an event stream

`IMigrationRunner` copies one event stream into another: under a new aggregate identifier, a new aggregate
type, or with each event filtered and reshaped on the way. It is separate from the SQL schema migration CLI
described in [Migrations](migrations.md).

Describe each copy with a `MigrationPlan` and add it to `MigrationRunnerOptions.Plans`:

```csharp
using Excalibur.EventSourcing.Migration;

services.AddEventSourcingMigration(options =>
{
    options.Plans.Add(new MigrationPlan(
        AggregateType: "Order",
        SourceAggregateId: "order-42",
        TargetAggregateId: "order-42-v2",
        EventFilter: e => e.EventType != "Order.DebugNoteAdded"));
    options.BatchSize = 200;
});
```

```csharp
var runner = serviceProvider.GetRequiredService<IMigrationRunner>();
var options = serviceProvider.GetRequiredService<IOptions<MigrationRunnerOptions>>().Value;

EventMigrationResult result = await runner.RunAsync(options, cancellationToken);

foreach (MigrationPlanResult plan in result.Plans)
{
    if (plan.Outcome != MigrationPlanOutcome.Completed)
    {
        logger.LogError(
            "{Source} -> {Target} ended {Outcome} after {Appended} events: {Error}",
            plan.Plan.SourceAggregateId, plan.Plan.TargetAggregateId,
            plan.Outcome, plan.EventsAppended, plan.Error);
    }
}
```

A plan names the source by `AggregateType` and `SourceAggregateId` and the target by `TargetAggregateId`
and, optionally, `TargetAggregateType` (the source type when omitted). The source and the target must
differ in identifier or in type. `TransformFunc` may change an event's `EventType`, `EventData`, `Metadata`
and `Timestamp`; the identifier, aggregate and version it returns are ignored. The scalar settings
(`DryRun`, `ContinueOnError`, `ParallelStreams`, `BatchSize`, `MaxEvents`) can be bound from configuration
with `AddEventSourcingMigration(configuration.GetSection("EventMigration"))`; plans are added in code.

### What a run guarantees

- **The target only ever holds the start of the plan's output.** Events are appended in source order, in
  batches, each batch conditional on the version the previous one produced. Nothing else is written.
- **A reported count is never more than the store confirmed.** `EventsAppended` counts only events whose
  append the store acknowledged.
- **Running the same plan again finishes the copy.** There is no separate checkpoint: each run reads the
  target, checks that every event already there is the one the plan produces at that position (same
  identifier, type, payload bytes and metadata bytes), and appends the rest. A target that holds anything
  else, or more events than the plan produces, fails the plan before any write. This also means a filter or
  transform must give the same answer on every run; changing either between runs is refused.

### Outcomes

| `MigrationPlanOutcome` | Meaning | What to do |
|---|---|---|
| `Completed` | Every event the plan produces is in the target. | Nothing. |
| `Truncated` | `MaxEvents` stopped the run with events left; `EventsRemaining` says how many. Later plans still run. | Run the plan again. |
| `Failed` | The plan stopped; `EventsAppended` is exact. | Read `Error`, fix the cause, run again. |
| `Unknown` | An append was neither confirmed nor refused; `EventsAppended` is a lower bound. | Run the plan again; it reads the target and continues from what is there. |
| `NotRun` | An earlier plan ended `Failed` or `Unknown` and `ContinueOnError` is off. | Fix the earlier plan, run again. |

A plan stops at its first append that is not confirmed. `ContinueOnError` decides only whether the
*remaining plans* still start. A source event with no payload (erased or archived) fails the plan before
anything is written; exclude such events with `EventFilter` if leaving them out is what you intend. An
exception thrown by a plan's filter or transform becomes that plan's `Failed` result. Cancellation still
throws.

The runner refuses, before reading or writing anything, a run with no plan, two plans with the same target
stream, and a plan whose target stream is the source of a plan in the same run.

### Dry run

Set `DryRun` to read, filter, transform and verify the target without writing. `EventsAppended` is `0` and
`EventsRemaining` is the number of events a real run would append; `Completed` means the plan was accepted
against the target as it stood. A dry run cannot promise the real
run will succeed: only the first conditional append can claim the target.

### What you must do

- **Stop writers to the source for the duration.** Events appended to the source after it is read are not
  copied by that run. `LastSourceVersionRead` tells you where the run stopped reading; a later run of the
  same plan copies what was added.
- **Expect migrated events to be new events.** Each has a new identifier (derived from the source event and
  the two streams, so it is the same on every run) and a new position in the global stream. Projections and
  subscriptions that read the global stream see them as events they have not seen before.
- **Keep `BatchSize` within your provider's atomic append limit.** Each batch is one append. Firestore, for
  example, limits a transaction to 500 writes by default.
- **Do not rely on an erasure of the source reaching the copy.** The copy is a separate stream with its own
  events; nothing links it back to the source. Treat it as needing its own erasure.
- **Size the run for memory.** The source stream and the target stream are each read whole.

This behaviour is verified against the in-memory event store. It relies on a provider enforcing the
expected version on append and reporting the next one, which is part of the event store contract; it has
not been separately verified against each provider.

## Health Checks

```csharp
// SQL Server event sourcing automatically registers health checks
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UseSqlServer(sql =>
    {
        sql.ConnectionString(connectionString);
    });
}));
```

## Observability

### Metrics

```csharp
services.AddOpenTelemetry()
    .WithMetrics(metrics =>
    {
        metrics.AddMeter("Excalibur.EventSourcing.EventStore");
        // Emits:
        // - excalibur.eventsourcing.eventstore.events_appended
        // - excalibur.eventsourcing.eventstore.events_loaded
        // - excalibur.eventsourcing.eventstore.append_duration
        // - excalibur.eventsourcing.eventstore.load_duration
    });
```

### Tracing

```csharp
services.AddOpenTelemetry()
    .WithTracing(tracing =>
    {
        tracing.AddEventSourcingInstrumentation();
        // Creates spans for:
        // - Load events
        // - Append events
        // - Stream reads
    });
```

## Best Practices

| Practice | Recommendation |
|----------|----------------|
| Indexing | Index on AggregateId + Version |
| Partitioning | Consider partitioning by AggregateId for large stores |
| Compression | Enable for EventData in large deployments |
| Backup | Regular backups - events are your source of truth |
| Monitoring | Alert on high concurrency conflict rates |

## Next Steps

- [Snapshots](snapshots.md) — Optimize loading with snapshots
- [Projections](projections.md) — Build read models from events
- [Aggregates](aggregates.md) — Use event store with aggregates

## See Also

- [Repositories](./repositories.md) — High-level API for loading and saving aggregates via the event store
- [Domain Events](./domain-events.md) — Define the events that get persisted to the store
- [Event Store Setup](../configuration/event-store-setup.md) — Step-by-step configuration guide for event store providers
- [Event Store Providers](./providers.md) — Provider-specific setup for SQL Server, PostgreSQL, and in-memory


## Saving events with transactional projections

TransactionalInline is available starting in `10.0.0-alpha.21`.

SQL Server, PostgreSQL, SQLite, and Oracle repositories can opt into
[TransactionalInline projections](./projections.md#transactionalinline-in-one-sql-server-database).
`SaveAsync` then commits the aggregate's events and its aggregate-local models in one database
transaction. A projection failure rolls back the append. Both stores must use the same relational database
and tenant partition, with a dedicated transactional model table.

This behavior belongs to the coordinated repository save, not ordinary `IEventStore.AppendAsync`.
Existing Inline projections still run after the event commit with a bounded wait; Async projections
still run independently. Neither mode becomes transactional simply by sharing a database.


## Live subscription lifecycle

Register the scoped manager through the event-sourcing builder alongside your store and serializer:

```csharp
services.AddExcalibur(x => x.AddEventSourcing(es =>
{
    es.UseInMemory(); // Development storage; choose your configured provider for persistence.
    es.AddSubscriptions();
}));

await using var scope = serviceProvider.CreateAsyncScope();
var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
var subscription = manager.CreateSubscription("order-changes", new EventSubscriptionOptions
{
    StartPosition = SubscriptionStartPosition.End,
    BufferSize = 100,
    MaxBatchSize = 50
});
await subscription.SubscribeAsync(order.Id.ToString(), order.AggregateType, HandleEvents, cancellationToken);
// Keep this scope alive for the subscription's intended lifetime.
```

`AddSubscriptions()` resolves the final outer store registered with the `"default"` key, your
`IEventSerializer`, `ILoggerFactory`, and the governing `ITenantContext`. Missing dependencies fail
resolution. Each scope owns its manager; repeated registration preserves an existing manager registration.
Use asynchronous scope disposal so subscriptions finish before their scoped dependencies are disposed.
Configure generated event metadata for native execution, as in the linked AggregateHandlers sample.

`EventStoreLiveSubscription` owns one polling run at a time. Replacing a subscription cancels and
awaits the old run before starting the new one. Each run retains its handler, stream, cursor, polling
interval, captured tenant partition, reader, page bound and delivery batch size; changing options does not change an active run. Unsubscribe and disposal
also wait for active reads and handlers to return. Concurrent disposal calls all wait for shutdown.
A handler that never returns can prevent shutdown because the current handler delegate has no
cancellation-token parameter.

Call subscribe, unsubscribe and dispose from the owning host, outside the subscription's polling
or lifecycle callbacks. Calling them from a handler, store, serializer or logger callback can wait on
that same callback; the subscription rejects those calls with `InvalidOperationException`. The
execution-context guard also applies to child tasks inheriting those callback contexts. Cancellation
while waiting to enter a lifecycle operation leaves the active run alone. Once stopping starts, it
joins the run even if the caller cancels, so a successful stop means delivery has actually stopped.
An unrelated cancelled operation is treated as a polling failure, not as subscription shutdown.

A subscription manager closes admission when disposal starts. Later creation is refused, including
creation paused in a logger factory while shutdown begins. Every concurrent disposer awaits the same
completion and observes the same failure outcome after all admitted subscriptions have been joined.
Dispose the manager from its owning scope, outside its subscriptions' handlers and lifecycle callbacks;
callback reentry is refused before changing manager ownership. Held subscription references are disposed
as part of manager shutdown. The manager does not dispose the event store or tenant context it borrows.

Positions remain process-local. Handler failure can replay previously delivered events, including
an earlier successful batch from the same read; handlers must tolerate at-least-once delivery.
This API is not a durable integration-event publication journal or a substitute for the transactional
outbox.

For an **all-stream** subscription whose position survives a restart, host an `IGlobalStreamProjection<TState>`
with [`GlobalStreamProjectionHost<TState>`](global-stream-projection-host.md): it reads the global stream in
position order and checkpoints through `ISubscriptionCheckpointStore`, which is durable on SQL Server,
PostgreSQL, Oracle and SQLite. For a **category** subscription, implement
`IGlobalStreamCategoryProjection<TState>` and declare the aggregate types it reads; the host delivers only
those and checkpoints on the global position, so the categories keep their global order.

Two capabilities are deliberately not provided. **Competing consumers**: one reader advances a
subscription at a time (the checkpoint advance is a compare-and-set; other instances stand by and take
over), because splitting one ordered subscription across readers gives up its order. To spread work
across instances, publish integration events through the outbox to a transport and let the transport
distribute them. **A decider abstraction**: aggregates already decide by raising events and evolve by
pattern-matched `Apply`; a decide/evolve pair is expressible as an aggregate or a plain function without
a framework type. `BufferSize` bounds stored rows before materialization; `MaxBatchSize` bounds handler delivery.
Neither bounds payload bytes or storage latency. The store and its required `ITenantContext` must
remain alive until the subscription stops. Exceptions from the subscription logger's `IsEnabled`
and `Log` callbacks are isolated: they do not report failed startup for an active run, interrupt
shutdown, terminate polling, or prevent tombstone/prefix cursor progress. Handler, decoding and storage
failures retain their existing retry behavior. A callback that blocks can still delay polling or shutdown;
this protection does not undo callback side effects. Logger-factory creation and scope callbacks are
outside this guarantee.
Do not infer production subscription parity from the lifecycle guarantees.

Pass the stored aggregate type explicitly:

```csharp
await subscription.SubscribeAsync(order.Id.ToString(), order.AggregateType, HandleEvents, cancellationToken);
```

`Beginning` uses the exclusive cursor `-1`; `Position` starts strictly after `StartPositionValue`.
Every start mode requires `IEventStoreStreamReader` resolved from the selected outer store.
`End` starts after that reader's authoritative head observation, following shutdown of the previous run.
A missing capability or failed head read fails setup. The constructor requires the `ITenantContext`
governing that store; the run captures its partition before asynchronous setup and uses it for head
and page reads. Providers authorize the explicit partition on every operation. Restricting, encrypting
or tiering decorators must expose a mediated reader or refuse this capability; the subscription never
unwraps them or falls back to unbounded reads. Separate reads do not form an erasure fence.
`EncryptingEventStoreDecorator` mediates this capability when its inner store supports it. Each
operation authorizes the explicit tenant; pages capture that tenant and the encryption settings before
storage access. The complete bounded page is checked for tenant, stream identity and contiguous versions
before any decryption. Personal fields and encrypted metadata pass through the same decryption pipeline
as ordinary loads. Erasure markers remain unchanged and do not require keys. This preserves encryption
through live subscriptions without loading the entire stream. The AggregateHandlers sample exercises
the public crypto-shredding registration with real AES-GCM and generated event metadata.

Tiered storage exposes bounded reading only when the selected hot store supplies
`IEventStoreStreamReader` and the selected cold store implements `IColdEventStoreRangeReader`.
The cold range contains sparse archive evidence; a missing row does not establish erasure or permit
skipping a stream version. After fetching cold evidence, tiering obtains one complete fresh hot page
and restores payloads against that observation. Changed membership, changed immutable identity or
missing required cold data fails the read for retry. Erased rows in bounded tiered results have null
payload and metadata. Separate reads still do not fence a later erasure. Cold range bounds limit
materialized event rows, not archive bytes, scan time or validation memory; a provider that only offers
full-stream reads cannot satisfy this capability by truncating its results.

The Azure Blob, S3 and GCS cold stores implement this range capability for both archive layouts.
They validate the complete archive before deserializing the selected events. The current object format
still requires downloading and decompressing the entire archive. A migrated typed stream also reads
its retained legacy archive and verifies that the typed copy preserves that baseline, including rows
outside the requested range. These checks retain complete JSON buffers and identity indexes; baseline
comparison temporarily decodes each pair of payload or metadata fields. A small row limit therefore
does **not** provide a small memory or network budget. Account for archive size when sizing serverless
instances; this capability does not change the archive format or remove retained migration objects.

`TenantScopedEventStore` exposes this capability when its inner store supports it. Each call checks
the requested partition against the current governing tenant using exact ordinal identity, including
trailing spaces, then forwards the same partition and bounds. An unresolved or different tenant is
refused before the inner read. Retaining a reader does not retain authorization across tenant changes;
keep the execution flow's tenant scope stable through subscription shutdown.

The tenant router also mediates bounded readers when the selected outer shard store supports them.
It captures the tenant and outer store instance at resolution, then checks both on each read.
Replacing that binding fails subsequent reads of the existing run rather than redirecting its cursor to another store;
stop the run and resolve a new reader. This does not fence live migration, detect a replacement restored
between observations, or detect changes hidden inside the same binding or an external endpoint.

Each complete page is checked for exact identity, row bound and contiguous versions before decoding
or delivering any prefix. A malformed page leaves the cursor unchanged. The
[AggregateHandlers sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/02-event-sourcing/AggregateHandlers)
executes typed live delivery with generated event metadata in managed and native modes.

### Diagnostic failures and throughput

`TelemetryEventStore` and `EventStoreThroughputMetrics` isolate diagnostic callbacks from ordinary
load and append outcomes. A throwing activity or metric listener does not replace the provider's
result, exception or cancellation. Each metric instrument is attempted independently; failed activity
startup or shutdown restores the preceding ambient activity. Diagnostic failures are not recursively logged.

The throughput `events_appended` counter includes only newly committed events acknowledged by the
provider. `AlreadyCommitted`, conflicts, failures and unknown outcomes contribute zero. This is observed
throughput, not a durable census: uncertain acknowledgements and failed measurement delivery can leave
events uncounted. Load counts represent returned stored rows, including tombstones. The AggregateHandlers
sample verifies persistence and replay through both decorators with throwing listeners in managed and
native executables. Both decorators also mediate `IEventStoreStreamReader` when the inner store exposes
it. Operation tags are `get_head` and `load_page`, with activities `EventStore.GetHead` and
`EventStore.LoadPage`. Page throughput counts returned stored rows, including tombstones. A head
observation records operation count/duration but no loaded-row or payload-load-duration measurement.
Other optional capabilities require their own mediated instrumentation; this does not establish
coverage of every capability.
