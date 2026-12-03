# Excalibur.Outbox.SqlServer

SQL Server implementation of the transactional outbox pattern for the Excalibur framework.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.Dispatch.SqlServer` | Starter | + Dispatch core + Outbox + Hosting |
| `Excalibur.SqlServer` | Complete | + Inbox + Saga + Leader Election + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.SqlServer` for a production-ready SQL Server stack with a single package reference.

## Installation

```bash
dotnet add package Excalibur.Outbox.SqlServer
```

## Features

- `SqlServerOutboxStore` - Dapper-based outbox implementation
- `SqlServerDeadLetterQueue` - Dead letter handling for failed messages
- Batch message retrieval with ordering guarantees
- Status transitions (Pending → Processing → Published → Failed)
- Connection factory pattern for multi-database scenarios
- NativeAOT compatibility depends on configured providers, payload metadata and dependencies; validate by publishing and executing the application’s native binary.
- NO Entity Framework Core dependency

## Usage

```csharp
// Register via IOutboxBuilder (recommended)
services.AddExcalibur(x => x.AddOutbox(outbox =>
{
    outbox.UseSqlServer(sql =>
    {
        sql.ConnectionString("Server=.;Database=MyDb;Trusted_Connection=True;")
           .SchemaName("Messaging")
           .TableName("OutboxMessages");
    });
}));

// Or use with IDispatchBuilder
builder.UseSqlServerOutboxStore(options =>
{
    options.ConnectionString = "Server=.;Database=MyDb;Trusted_Connection=True;";
});
```

## Enqueue payload transformation

SQL Server exposes `IOutboxPayloadTransformStore` through the owning `IOutboxStore` capability
lookup. This lets the encryption decorator protect legacy `EnqueueAsync` without replacing SQL
Server's configured payload codec, envelope identity, routing or metadata. Ordinary enqueue keeps
its existing behavior; the transformed path prepares the envelope before invoking the callback.

The callback receives stable borrowed read-only serialized bytes, the prepared row tenant and the
caller token. Its non-null result is copied before the existing SQL staging transaction begins.
Callback failure, null output or cancellation before staging accepts no row. Once SQL persistence
starts, its existing transaction and cancellation semantics apply. This facet grants no claim,
fencing or worker-admission capability, and encryption does not expose an unmediated transform writer.

Legacy enqueue retains its reflection/dynamic-code annotations; this capability does not certify
that convenience path for NativeAOT. Use the explicit metadata/payload configuration and validate
actual native publishing and execution for the application paths you use.

## Database Schema

Run the package's `scripts/001_CreateOutboxSchema.sql` before starting processors. Its defaults
are `dbo.OutboxMessages`, `dbo.OutboxMessageTransports`, `dbo.OutboxFence`, and `dbo.DeadLetterQueue`.
When configuring different schema or table names, update the corresponding script identifiers.

Tenant identifiers are preserved exactly, including trailing spaces. The dead-letter primary key
contains `(Id, TenantId, TenantIdLength)`, where `TenantIdLength` is the persisted computed
`DATALENGTH(TenantId)`. The script upgrades the earlier two-column key even when binary collation
is already installed. Stop processors while applying schema changes. An incompatible tenant value,
unrecognized computed column, or dependent custom schema causes the key-upgrade transaction to
roll back and report failure. Customized primary-key names require a corresponding script change.

Scoped dead-letter operations address one exact tenant. Administrative lookup, replay and purge
refuse an entry ID that resolves to multiple tenants. Estate-wide listing, retention and outbox
draining retain their cross-tenant scope. These isolation guarantees do not resolve an uncertain
external replay outcome after a process failure.

## Related Packages

- `Excalibur.Outbox` - Core outbox abstractions
- `Excalibur.Data.Abstractions` - Data access patterns

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

## Database schema

**This package does not create its tables.** The DDL ships inside the `.nupkg` under `scripts/`, and
you apply it — so a schema change to your database is always something you did deliberately, never
something a version upgrade did to you while you were not looking.

| Script |
|---|
| `scripts/001_CreateOutboxSchema.sql` |

The script establishes the session options required by its computed-column indexes, including
`QUOTED_IDENTIFIER ON`, before creating objects; it works with ODBC `sqlcmd` defaults.

Apply them in filename order before starting the application, and again — for any new ones — before
starting a new version after an upgrade.

The `scripts/` folder lives inside the package, not in your build output. To read it:

```bash
# the package folder, then the scripts inside it
dotnet nuget locals global-packages --list
ls ~/.nuget/packages/excalibur.outbox.sqlserver/<version>/scripts/
```

**The folder is authoritative.** If any list of scripts — including this one — disagrees with what is
actually in the package you installed, the package is right.

## Request parameter metadata

Framework requests bind their declared primitive input/output schema explicitly. Known parameter values
can be replaced before execution; custom Dapper metadata, templates and callbacks belong in custom
requests. Scheduled timestamps use `DbType.DateTimeOffset` for both values and database nulls. Earlier
Dapper inference used a string type for a null schedule; the explicit type now matches the SQL schema
and remains stable when scheduling is enabled. This does not change the stored timestamp or due-time
selection.

## Prepared submissions and duplicate recognition

The generated-metadata registration exposes `IOutboxPreparer` through the selected
`IOutboxStore.GetService` capability. It freezes the payload, provider-encoded headers, routing,
transport rows, backend identity and an explicit admission deadline before persistence. Retain the
returned `IPreparedOutboxStage` for retries; caller mutation cannot change its submission. Preparation
through the legacy reflection metadata constructor is not advertised as this capability.

```csharp
var preparer = store.GetService(typeof(IOutboxPreparer)) as IOutboxPreparer
    ?? throw new NotSupportedException("Selected outbox does not support prepared staging.");
var prepared = await preparer.PrepareMessageAsync(
    outboundMessage, DateTimeOffset.UtcNow.AddHours(1), cancellationToken);
var outcome = await prepared.StageAsync(cancellationToken);
```

`Staged` means the message, every transport row and the submission receipt committed together.
`AlreadyStaged` means the retained receipt matched that exact frozen submission. `Conflict` identifies
an incompatible retained submission; `Unknown` requires reconciliation using the original handle.
`AdmissionExpired` refuses a new insert without proving an earlier uncertain attempt never committed.
Do not replace unknown outcomes with fresh identities or extend the deadline to bypass them.

Receipt identity uses exact tenant/message values. The existing delivery table still has a global,
SQL-collated message key: case or trailing-space variants and the same ID in another tenant can
collide there. Such a collision without a matching authoritative receipt returns `Unknown`; it never
proves `AlreadyStaged`. Prepared staging does not introduce tenant-local message IDs.

Apply `scripts/001_CreateOutboxSchema.sql` before using this version, including cleanup: it now
provisions `OutboxSubmissions`. `Tables.SubmissionReceiptsTableName` controls its name. Receipt keys
and versioned SHA-256 digests bind exact tenant/message identity, selected backend/tables, encoded
values and the UTC deadline at 100-nanosecond precision. Recognition relies on SHA-256 collision
resistance; it is not a comparison of reconstructed mutable delivery rows or a promise that independently
serialized logical messages are equivalent. New timestamps, metadata encoding, encryption output or
admission deadlines can produce a different submission.

Delivery-row cleanup preserves receipts until their admission deadlines have passed. The receipt table
also owns one durable expiry control row (`RecordKind=0`); submission receipts use `RecordKind=1`.
Admission takes its shared lock before locking a receipt. Cleanup and terminal expiry refusal advance
that floor in the same transaction as their effects. A backwards SQL clock step cannot reopen an expired
admission after cleanup or an acknowledged refusal. A matching retained receipt can still establish
prior staging after expiry. An uncertain expiry-floor commit returns `Unknown`, not a definitive refusal.

Never delete or reset the control row, even when no submission receipts remain. Missing history fails
closed. The shipped schema creates the receipt table and initial control row atomically and does not
reseed existing tables. A pre-floor receipt schema is rejected: provision a fresh receipt estate for
this greenfield protocol, or restore its complete durable history. No data migration is inferred.

The floor is shared by all outbox scopes using that receipt table. Ordinary admissions share its read
lock; cleanup and expired attempts need its exclusive write lock. This coordinates correctness but
can cause contention, and no starvation-free completion guarantee is made. Clock skew at preparation
can shorten availability or lengthen retention. A forward SQL clock jump advances the durable floor
and can refuse admissions until wall time catches up; it is deliberately not reset on rollback.
A fresh preparation after forgotten history is a new admission and cannot promise historical
deduplication. Admission expiry is distinct from scheduled delivery and payload retention.

Ordinary handles own their staging transaction. `IPreparedTransactionalOutboxWrite` remains a separate
capability: its insert is provisional until the caller commits, and it cannot be cast to an ordinary
commit handle. Both paths reuse the same frozen SQL conversion and insertion implementation.

This capability currently applies to the generated-metadata SQL store, including its telemetry wrapper.
Telemetry preserves the provider outcome even if a metric listener throws. The `prepared_stage` operation
counts completed attempts; its message count increments only for `Staged`. It is not an exact durable
throughput counter: an uncertain commit followed by `AlreadyStaged` can undercount. Encryption still
withholds ordinary preparation until it can mediate the owning payload transformation. Other decorators
must explicitly mediate preparation before advertising it. It is not yet the aggregate repository's recovery path;
other provider/decorator integration remains a separate requirement. The runnable
[PreparedOutbox sample](../../../samples/04-reliability/PreparedOutbox/README.md) exercises the direct SQL
path as a native executable. Its Windows x64 run succeeds, but pinned SqlClient dependencies still emit
upstream trimming/AOT warnings; this is not a warning-free certification.
