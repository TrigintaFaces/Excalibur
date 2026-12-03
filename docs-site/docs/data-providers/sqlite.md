---
sidebar_position: 2
title: SQLite
description: Embedded SQLite event store and snapshot store for local development, testing, and single-node deployments.
---

# SQLite Provider

SQLite gives you an event store and a snapshot store that run inside your process against a single file, with no server to install and no container to start.

Unlike the other providers listed here, this one is **event sourcing only**. It does not supply data executors, saga, inbox, outbox, leader election, CDC, compliance, or audit storage. Reach for it when you want durable events on a laptop, in a test run, or in a single-node or edge deployment — and for anything that needs a shared server or a second process, use [PostgreSQL](./postgres.md) or [SQL Server](./sqlserver.md).

## Before You Start

- **.NET 10.0**
- No server, no container. The database is a file the provider creates on first use.
- Familiarity with [event sourcing](../event-sourcing/index.md)

## Installation

```bash
dotnet add package Excalibur.EventSourcing.Sqlite
```

**Dependencies:** `Excalibur.EventSourcing`, `Microsoft.Data.Sqlite`

## Quick Start

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddEventSourcing(es =>
{
    es.UseSqlite(options =>
    {
        options.ConnectionString = "Data Source=events.db";
    });
});
```

That registers `IEventStore` and `ISnapshotStore`. The `Events` and `Snapshots` tables are created on first use, so there is no migration step for a fresh database.

## Registration Methods

| Method | What It Registers | Key Options |
|--------|-------------------|-------------|
| `es.UseSqlite(Action<SqliteEventSourcingOptions>)` | `IEventStore` + `ISnapshotStore` | `ConnectionString`, `EventStoreTable`, `SnapshotStoreTable` |
| `es.UseSqlite(IConfiguration)` | `IEventStore` + `ISnapshotStore` | Binds the same options from a configuration section |

### Options

| Option | Default | Purpose |
|--------|---------|---------|
| `ConnectionString` | *(required)* | e.g. `Data Source=events.db`, or `Data Source=:memory:` for a database that lives only as long as the connection |
| `EventStoreTable` | `Events` | Event table name |
| `SnapshotStoreTable` | `Snapshots` | Snapshot table name |

The event store writes each event's declared `[MessageName]` -- not its CLR type name -- to the `EventType` column, and resolves that name back to a CLR type through the registered event-type registry on read. See [Stable Message Names](../event-sourcing/domain-events.md#stable-message-names).

## Native AOT

Domain events are your types, so the framework cannot source-generate their serialization. The store does not serialize them at all: events reach it already serialized, encoded above the store by the host's event serializer. With no source-generated context registered that serializer uses reflection, which is fine under the JIT. A native-AOT application published with reflection-based serialization disabled has no such fallback.

Register a context covering your event types and the runtime types of any values you put in `IDomainEvent.Metadata`:

```csharp
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderShipped))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
internal sealed partial class EventContext : JsonSerializerContext;

services.AddAotEventSerializer(EventContext.Default);

es.UseSqlite(options => options.ConnectionString = "Data Source=events.db");
```

Declare each closed metadata value type you actually store. Declaring `Dictionary<string, object>` as a shortcut compiles and then throws on the values it was meant to cover.

The stored bytes do not change with this setting — the context supplies type metadata only — so events written with and without one are interchangeable.

## Schema

Tables are created on first use. The DDL is also shipped as scripts in the package for deployments that apply schema out of band, where the database user at runtime may not hold `CREATE TABLE`. A restore puts them at `~/.nuget/packages/excalibur.eventsourcing.sqlite/<version>/scripts/`:

| Script | What it does |
|---|---|
| `001_CreateEventStoreSchema.sql` | Creates both tables — `Events` and `Snapshots` — on the current shape. Re-runnable; every statement is `IF NOT EXISTS`. |
| `002_CreateSubscriptionCheckpointSchema.sql` | Creates `SubscriptionCheckpoints`, where a catch-up subscription records the last global position it processed. Only needed if you run one. |

```sql
CREATE TABLE IF NOT EXISTS [Events] (
    -- Deliberately NOT AUTOINCREMENT. The store assigns this value from the counter table below,
    -- inside the appending transaction, so an aborted append burns no position. AUTOINCREMENT
    -- prevented rowid REUSE but never addressed an aborted append, which still consumed its value.
    GlobalPosition INTEGER PRIMARY KEY,
    -- NULL denotes historical rows with no proven append boundary. New appends stamp all three.
    BatchFirstPosition INTEGER,
    BatchEventCount INTEGER,
    AppendKind INTEGER,
    EventId TEXT NOT NULL,
    AggregateId TEXT NOT NULL,
    AggregateType TEXT NOT NULL,
    EventType TEXT NOT NULL,
    EventData BLOB,
    Metadata BLOB,
    Version INTEGER NOT NULL,
    Timestamp TEXT NOT NULL,
    TenantId TEXT NOT NULL,
    UNIQUE(AggregateId, AggregateType, Version, TenantId)
);

-- The global position counter. The store creates this automatically on first use; it is shown here
-- because the table above is.
CREATE TABLE IF NOT EXISTS [Events_Position] (
    Id INTEGER PRIMARY KEY CHECK (Id = 1),
    Value INTEGER NOT NULL
);

INSERT OR IGNORE INTO [Events_Position] (Id, Value)
SELECT 1, COALESCE((SELECT MAX(GlobalPosition) FROM [Events]), 0);
```

`CREATE TABLE IF NOT EXISTS` does not alter an existing table, so re-running `001` against a database provisioned by an earlier prerelease runs clean and changes nothing. There is no in-place upgrade path from that shape — re-provision the database from these scripts.

## Concurrency

Appends are guarded by the `UNIQUE(AggregateId, AggregateType, Version, TenantId)` constraint, so two writers racing to append the same aggregate version cannot both succeed.

SQLite permits one writer at a time across the whole database. That is a good fit for a single process and a poor one for several competing for the same file, which is the point at which a server-backed provider is the right move.

## See Also

- [Data Providers Overview](./index.md) — Architecture and core abstractions
- [In-Memory Provider](./inmemory.md) — Non-durable alternative for unit tests
- [PostgreSQL Provider](./postgres.md) — Server-backed alternative with the full provider surface
- [Event Sourcing](../event-sourcing/index.md) — Event store concepts
