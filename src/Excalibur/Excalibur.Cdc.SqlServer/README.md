# Excalibur.Cdc.SqlServer

SQL Server Change Data Capture (CDC) implementation for Excalibur.

## SQL execution

CDC queries and checkpoint operations use explicit ADO.NET commands, parameters and typed
readers rather than runtime-generated Dapper execution. Capture identifiers remain validated;
record values remain parameterized. Every repository query, including `GetNextValidLsnAsync`,
honors the repository's configured command timeout and forwards cancellation.

Checkpoint storage opens and disposes a connection per operation. Enumeration buffers before
yielding so a paused consumer does not retain a SQL session. The state schema's `ProcessedAt`
column is `DATETIMEOFFSET`; use the shipped DDL. Fencing compares leadership tokens and does
not independently prevent a caller from writing an older LSN with an accepted token.

Static SQL execution alone is not certification of every transitive dependency or NativeAOT
application. Validate the actual published application and the provider operations it uses.

## Position-reset logging

`CdcRecoveryOptions.EnableStructuredLogging` controls the structured warning emitted after a stale checkpoint is successfully reset in memory. It defaults to `true`. Set it to `false` to suppress that reset warning; recovery strategy selection, the `OnPositionReset` callback, cancellation, and checkpoint persistence retain their behavior. Recovery failures and other diagnostic events are not disabled. A refused or canceled reset does not emit a successful-reset warning.

## Shared CDC and backfill cutoff

Use `SqlServerCdcCutoverCoordinator.GetOrCreateAsync` before starting either job. It commits an
immutable `BackfillWindow` and inclusive CDC initial LSN to `dbo.CdcBackfillCutovers`. Pass its
result to `DatabaseOptions.UseCutover(...)` and its `Window` to the DataProcessing backfill enqueue overload.
Reuse the same operation ID and configuration on restart. A changed cutoff, historical lower bound,
source, capture set, or source timezone is rejected. Install script `003` in the state database first.

Backfill scans the consumer-selected historical population `FromUtc <= date < CutoffUtc`, newest
first, with a unique-key tie breaker. CDC includes commits from the cutoff forward, including changes
to older rows. SQL Server uses transaction commit time, not the consumer's date column: this is not a
point-in-time snapshot or a promise that arbitrary future-dated historical records are covered.
Supply the SQL Server commit-clock timezone explicitly. Ambiguous local cutoffs are rejected.
Missing capture progress can be retried; expired history fails without substituting another position.

Each operation uses `backfill/{OperationId:N}` for delivery checkpoints and idempotency. That prefix
is reserved; legacy checkpoints are not adopted. A saved operation checkpoint takes precedence over
its initial LSN, including after the initial LSN expires from retention. Coordinated processing always
rejects a stale selected checkpoint, even if ordinary CDC recovery options request a reset.
Keep the operation ID, state database, target identity, and consumer semantics stable during a run.

Consumer `ExistsAsync` and optional batch existence checks only avoid redundant work. The final
`InsertIfMissingAsync` must be atomic against CDC writes and return `Applied` or `AlreadyCovered`.
Deletion markers count as coverage and must remain durable while historical work can replay.
Failures must throw before acknowledgement. See the DataProcessing package for the opt-in contracts,
and `samples/10-aot/CdcBackfillCutover` for an executable SQL/native example.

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
| `scripts/001_CreateCdcStateSchema.sql` |
| `scripts/002_CreateCdcIdempotencySchema.sql` |
| `scripts/003_CreateCdcBackfillCutoverSchema.sql` (coordinated backfill only) |

Apply them in filename order before starting the application, and again — for any new ones — before
starting a new version after an upgrade.

The `scripts/` folder lives inside the package, not in your build output. To read it:

```bash
# the package folder, then the scripts inside it
dotnet nuget locals global-packages --list
ls ~/.nuget/packages/excalibur.cdc.sqlserver/<version>/scripts/
```

**The folder is authoritative.** If any list of scripts — including this one — disagrees with what is
actually in the package you installed, the package is right.
