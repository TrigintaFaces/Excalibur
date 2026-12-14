# Excalibur.Data.SqlServer — A3 Authorization Store (Examples)

Examples only — adjust to your host’s composition.

Register services

```csharp
using Excalibur.Data.SqlServer;
using Excalibur.A3;

services.AddExcaliburSqlServices();

// IGrantStore, IActivityGroupStore registered via ServiceCollectionExtensions
```

Consume abstractions

```csharp
public sealed class GrantsController(IGrantStore grantStore)
{
    public async Task<IReadOnlyList<Grant>> GetUserGrants(string userId, CancellationToken ct)
        => await grantStore.GetAllGrantsAsync(userId, ct);
}
```

Notes
- Store implementations depend on `Excalibur.A3.Abstractions` only. No references to `Excalibur.A3` implementation remain.
- Store classes use inline Dapper SQL via `IDomainDb` for connection management.


## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.SqlServer` | Complete | Everything for SQL Server: ES + Outbox + Inbox + Saga + LE + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.SqlServer` for a production-ready SQL Server stack with a single package reference.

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
| `scripts/001_CreateDeadLetterSchema.sql` |
| `scripts/002_CreateActivityGroupSchema.sql` |
| `scripts/003_CreateGrantSchema.sql` |

Apply them in filename order before starting the application, and again — for any new ones — before
starting a new version after an upgrade.

The `scripts/` folder lives inside the package, not in your build output. To read it:

```bash
# the package folder, then the scripts inside it
dotnet nuget locals global-packages --list
ls ~/.nuget/packages/excalibur.data.sqlserver/<version>/scripts/
```

**The folder is authoritative.** If any list of scripts — including this one — disagrees with what is
actually in the package you installed, the package is right.

## Tenant-scoped dead-letter storage

Provision `scripts/001_CreateDeadLetterSchema.sql` from `Excalibur.Data.SqlServer` before starting
message processing. The default table is `[dbo].[DeadLetterMessages]`; if you configure another table
or schema, adapt the script to the same names.

The store binds tenant identity from `ITenantContext`. Lookup, listing, counts, replay claims and
releases, deletion, and retention cleanup all stay within that exact tenant. `tenant` and `tenant `
are distinct; an untenanted host is also separate from a named `__untenanted__ ` tenant. The store
combines the indexed tenant predicate with byte-length and binary checks because SQL Server's BIN2
equality still pads trailing spaces. The global row `Id` key remains unchanged; the same `MessageId`
can belong to different tenants.

These checks establish tenant isolation, not recovery from an uncertain replay outcome. Keep the
existing replay error-handling and idempotency requirements when processing a failed message again.

## Exact authorization tenant identity

Authorization grants and activity groups preserve tenant IDs ordinally, including trailing spaces.
Provision the current `002_CreateActivityGroupSchema.sql` and `003_CreateGrantSchema.sql`: both natural
keys include persisted `TenantIdLength = DATALENGTH(TenantId)`. Each maximum clustered key is 900 bytes.
The creation guards do not upgrade existing prerelease tables; provision the required schema before use.

Catalogue replacement, grant snapshots, and tenant-scoped revocation accept the same nonblank tenant
values up to 64 characters without trimming them. Existing restrictions on user IDs and group/activity
names remain. Tenant-specific reads, updates, deletion and revocation compare both length and binary
value; explicit all-tenant operations retain their scope. Revision fencing and transaction ownership
continue to apply to grant mutations.

## Durable scheduled occurrences

Provision `scripts/004_CreateScheduleSchema.sql`, then
`scripts/005_CreateScheduleFailureSchema.sql`, then
`scripts/006_AddScheduleCronRecurrenceProfile.sql` before using `SqlServerScheduleStore`.
The store does not create or migrate its schema at runtime. Existing consumed
admissions without a captured budget require explicit administrative repair;
the provider refuses to invent a retry limit for that history.

The failure capability captures the automatic admission budget in the same database
transaction that grants the first owner. Later hosts cannot widen that budget.
Failures retain the due occurrence; terminal quarantine atomically disables it and
retains its original envelope, reason and consumed grant count. Counts describe
authority admissions, including abandoned grants, rather than proven handler calls.
Handler side effects remain at-least-once.

Authorized administration can query a bounded quarantine page filtered by the exact raw envelope tenant identifier and resume
an expected quarantine token using a nonempty recovery command ID. Identical command
replay returns its original receipt, including after restart or subsequent progress;
it does not grant another budget. Recovery creates a fresh generation with the retained
budget and original occurrence. Recovery receipts establish committed scheduler state,
not successful external side effects. Normal replacement or cancellation does not erase
unresolved failure provenance; recovered quarantine history remains retained separately.

Queries filter the retained raw envelope tenant identifier exactly: null, the literal
`__untenanted__`, empty string, case and trailing spaces remain distinct. This nullable
metadata is not a canonical ambient tenant partition or an authorization boundary.
Queries use ordinal `Guid.ToString("N")` exclusive cursors. Paging is weakly consistent
during inserts, not a database snapshot. The caller must authorize administration;
supplying an identifier is not authorization. Store-global administrative methods remain store-global.

Failure or recovery acknowledgement loss does not establish rollback. Reconcile the
exact retained occurrence/token/command before asserting success or retrying an operator
command. The provider does not automatically retry ambiguous commits. Database restore,
cloning or epoch rotation requires coordinated offline treatment of current schedules
and retained history; an old epoch token is not authority in the new epoch.


Captured unsettled work also blocks replacement when a failure write never committed.
Administrative cancellation quarantines it atomically; an unadmitted recovered cycle
may retain a count of zero. This records administrative intent, not proof that an
in-flight handler had no external effect.

Cron recurrences in transition-capable installed zones explicitly declare
`CronRecurrenceProfile.CronosCompatible` through the public scheduler. The row and retained
failure envelope persist its `CronRecurrenceProfileId`/`CronRecurrenceProfileVersion` pair.
Migration006 adds nullable columns without backfilling a policy for existing rows. Missing
or unknown declarations cannot authorize future transition-zone first admissions. Already
captured UTC work retains its existing authority, budget and failure/recovery obligations;
no row is silently deleted or reinterpreted. Apply explicit administrative repair to future
configuration after the captured work is settled. The store never applies migration006 itself.

## Missing-only backfill and tombstones

`SqlServerBackfillStore<TRecord>` provides scalar and batch existence checks, committed
`TryInsertIfMissingAsync` writes, and `MarkDeletedAsync` for targets that retain tombstones in the
same table as live rows. It is independent of DataProcessing; a consumer handler can adapt its
Boolean insertion result to `BackfillInsertResult`.
The helper requires SQL Server 2016 or later for its startup catalog checks.

Construct immutable `SqlServerBackfillColumn<TRecord>` mappings and `SqlServerBackfillOptions<TRecord>`,
then await `CreateAsync` before starting workers. The factory supplies fresh, closed `SqlConnection`
instances owned by the helper. Preparation validates the actual schema, including an unfiltered
unique key containing the complete identity (tenant included), a non-null bit tombstone outside that
key, compatible parameter metadata, and nullable/defaulted/generated omitted payload columns.
Enabled DML triggers and unique `IGNORE_DUP_KEY` indexes are rejected because they can suppress or
undo writes without the outcome required by the helper. Keep the schema stable after preparation.

Batch results preserve order and duplicates using SQL equality, including collation and padding
semantics. A prior negative existence result never authorizes an overwrite: insertion rechecks the
key under its own local transaction. Errors and cancellation propagate; ambient transactions are
not supported by this commit-owning API. Retry an uncertain missing-only insertion safely, but keep
CDC updates/deletes and uncertain delete retries in source order. Retain tombstones while historical
records can still arrive. The helper does not provide general CDC ordering or a versioned upsert.

See the [configuration, schema, and handler recipe](https://docs.excalibur-dispatch.dev/docs/patterns/data-processing#reusable-sql-server-target-helper),
`samples/09-advanced/cdc/SqlServerBackfill` for a standalone consumer, and
`samples/10-aot/CdcBackfillCutover` for managed/native SQL acceptance. Schema creation is explicit;
the helper never creates or alters application tables.
