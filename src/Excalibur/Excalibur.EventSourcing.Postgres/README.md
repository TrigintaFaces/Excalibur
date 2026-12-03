# Excalibur.EventSourcing.Postgres

Postgres implementations for Excalibur event sourcing, including event store, snapshot store, and outbox store. Uses Npgsql and Dapper for data access.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.Dispatch.Postgres` | Starter | + Dispatch core + Outbox + Hosting |
| `Excalibur.Postgres` | Complete | + Inbox + Saga + Leader Election + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.Postgres` for a production-ready PostgreSQL stack with a single package reference.

## Installation

```bash
dotnet add package Excalibur.EventSourcing.Postgres
```

## Quick Start

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UsePostgres(pg => pg.DataSource(dataSource))));
```

## Features

- **Event Store** -- Postgres-backed `IEventStore` with optimistic concurrency
- **Snapshot Store** -- Postgres-backed `ISnapshotStore` for aggregate state snapshots
- **Outbox Store** -- Postgres-backed outbox for reliable message publishing
- **Generated event serialization** -- Supply a source-generated event resolver; full provider Native AOT requires separate data-path verification.
- **Health Checks** -- Integrated Postgres health check registration
- **Auto-Migration** -- Optional `PostgresMigrationHostedService` for schema setup

## Configuration

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UsePostgres(pg => pg
        .DataSource(dataSource)
        .EventStoreSchema("events")
        .EventStoreTable("event_store"))));
```

## Bounded authoritative stream reads

`PostgresEventStore` exposes `IEventStoreStreamReader` through `GetService`. Resolve it through the
selected outer store so decorators can mediate or deny the capability. The configured data source
must address the same authoritative logical store; a recovery-state check cannot identify a
misconfigured writable copy.

`GetHeadAsync` observes the highest committed version, including retained archive and erasure markers.
`LoadPageAsync` reads the next contiguous prefix after an exclusive version cursor. It authorizes the
explicit tenant once and binds that exact tenant, aggregate ID, and aggregate type to the query.
SQL `LIMIT` bounds rows before payload materialization. Gaps, authorization failures, cancellation,
and database failures throw; an empty page is only a temporary observation.

Each call suppresses ambient transactions and uses one plain `READ COMMITTED` statement snapshot.
An uncommitted writer can therefore coexist with a read of the previous committed state; a later call
observes changes committed before its statement begins. The same statement checks `pg_is_in_recovery()`
and rejects a standby even when the requested stream is absent. Separate calls do not share a snapshot
or fence subsequent erasure. The limit bounds rows, not payload bytes or latency.

The ordinary and bounded loaders share explicit typed row mapping. This removes reflection-based
mapping for these event rows; it does not establish whole-provider NativeAOT compatibility. The live
subscription polling path has not yet been switched to this capability.

## Documentation

See the [Postgres data provider guide](https://github.com/TrigintaFaces/Excalibur) for detailed configuration and usage.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.

## Schema

**This package never creates its tables at runtime.** Provision them before the first append, either
with your deployment tooling or with `AddPostgresMigrator`: the scripts below are also embedded in the
package, and a migrator configured with only a connection string applies them (default schema and table
names).

The canonical DDL ships in the package:

| script | creates |
| --- | --- |
| `scripts/001_CreateSnapshotSchema.sql` | `public.event_store_snapshots` |
| `scripts/002_CreateEventStoreSchema.sql` | `public.events` |

Defaults: schema `public`, tables `events` and `event_store_snapshots`, all configurable via
`PostgresEventSourcingOptions`. Without the event-store table the first append fails with
`42P01: relation "events" does not exist`.

These scripts create missing objects; they do not upgrade an existing event table. For this
prerelease, provision a fresh database from the matching scripts. Historical rows without batch
witnesses cannot certify an append retry. Do not fabricate witnesses for existing rows.

## Append retries and transaction callbacks

Retry with the original tenant, aggregate ID/type, expected version, and ordered event IDs.
Recognition requires the complete original operation: common first position, event count, and
append kind across every insert chunk. Subsets, reordered IDs, combinations of separate commits,
and another stream's rows are not accepted as that operation. Exact retries retain their original
positions after later appends, including when payloads have been erased or archived.

An event ID belongs to one append within a tenant. Observed committed identity reuse is rejected
before staging. Concurrent attempts in different streams may both enter their callbacks; only one
can commit, and the losing transaction rolls back all its enlisted writes. Callbacks must use the
supplied transaction and must not perform independently committed writes or external effects.

Plain, outbox, and projection appends carry different operation kinds. Event evidence does not prove
the identity of an arbitrary callback. A recognized projection retry returns `Unknown` without
rerunning that callback. Post-dispatch commit failures retain the existing uncertain outcome.
Payload equality and stream incarnation after deletion remain separate requirements; never modify
a retry's event payload.
