# Excalibur.EventSourcing.Sqlite

Lightweight SQLite event store and snapshot store for Excalibur event sourcing.

## When to Use

- **Local development** -- no Docker or database server needed
- **Testing** -- fast, in-process event sourcing with zero infrastructure
- **Embedded scenarios** -- single-file database for desktop/CLI applications
- **Prototyping** -- quick iteration without database setup

## Usage

```csharp
services.AddExcalibur(x => x.AddEventSourcing(es =>
{
    es.UseSqlite(options =>
    {
        options.ConnectionString = "Data Source=events.db";
    });
}));
```

Tables are auto-created on first use.

## Not For Production

This package is designed for development and testing.
For production workloads, use `Excalibur.EventSourcing.SqlServer` or `Excalibur.EventSourcing.Postgres`.

## Schema

Both tables are created automatically on first use, so nothing is required to get started.

Bounded stream reads are an exception: they never provision or migrate schema. Before using workflows
or live subscriptions, provision the canonical script below (or use an already initialized database).

For a database you provision yourself — one built ahead of time, shipped read-only, or managed by a
migration tool — the canonical DDL ships in the package as `scripts/001_CreateEventStoreSchema.sql`.
It is derived from the same statements the store issues at runtime, so a database provisioned either
way has the same shape. Defaults: tables `Events` and `Snapshots`, both settable through the
`SqliteEventStore` and `SqliteSnapshotStore` constructors.

If you run catch-up subscriptions, `scripts/002_CreateSubscriptionCheckpointSchema.sql` creates the
`SubscriptionCheckpoints` table they record their position in.

The scripts only ever create missing tables; they do not alter an existing one. A database
provisioned by an earlier prerelease should be re-provisioned from these scripts. Runtime
initialization can add nullable append-witness columns to an existing event table, but cannot
recover the batch identity of historical rows. Duplicate event IDs within a tenant prevent
initialization; existing rows are not silently deleted or merged.

Both sit under `scripts/` in the package; a restore puts them at
`~/.nuget/packages/excalibur.eventsourcing.sqlite/<version>/scripts/`.

A single-tenant host's convergence of untenanted rows onto its own tenant identity depends on how the
host is configured, which SQL cannot see, so the store does that step at startup rather than in the
script.


## Native AOT verification

The selected store exposes `IEventStoreStreamReader` for ordinary filename and connection-string
memory configurations. Reads authorize the explicit tenant before opening a connection, establish
committed-read isolation, and apply SQL `LIMIT` before materializing rows. Gaps fail rather than being
skipped. Pages preserve actual tenant and global-position metadata. Limits count rows, not payload bytes.
URI filenames beginning with `file:` do not expose this capability: URI options can disable locking
and change detection. Use the connection-string `Data Source`, `Mode` and `Cache` options instead.

The `Sqlite` profile of
[WorkflowReplayAotProbe](../../../tests/harnesses/WorkflowReplayAotProbe/README.md) verifies native
workflow replay through the bounded reader using the shipped schema and generated serialization.

The event store uses explicit SQLite commands and reader mappings. For Native AOT, supply a
source-generated event JSON resolver covering your domain events and runtime metadata value types.
The strict Windows x64 native probe verifies append, retry, load, metadata, transactional history,
and callback rollback with reflection serialization disabled. See
[the probe](../../../tests/harnesses/SqliteAppendRetryAotProbe/README.md) for reproducible commands.

This result does not certify snapshot, projection, or subscription operations, which need separate
native coverage. Event-store command timeouts inherit the SQLite connection's `Default Timeout`;
these direct commands do not consult global Dapper settings.

## Append retries

Retry an append with the original ordered event IDs, stream, tenant, and expected version.
An exact retry of a recorded batch returns `AlreadyCommitted` with its original positions,
even after later appends. A subset, reordered batch, or combination of separate commits does
not prove that operation committed. Historical rows without batch witnesses cannot certify a retry.

Event IDs must be nonblank and unique within the request. Reusing an event ID already stored
for the same tenant at a matching stream head is rejected before any transactional projection
callback runs. IDs may be reused by distinct tenants. This check does not establish equality
of event payloads or stream incarnation after deletion; do not change a retry's payload.

For transactional projection appends, finding the event batch alone cannot establish the
identity of the requested projection operation. Such a retry returns `Unknown` without
running the callback again; callers must reconcile the operation before proceeding.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
