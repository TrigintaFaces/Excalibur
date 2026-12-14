# Excalibur.Inbox.Oracle

Oracle Database implementation of the inbox pattern for idempotent message processing.

## Part Of

The Excalibur application framework — messaging durability providers. Sibling of
`Excalibur.Inbox.SqlServer` and `Excalibur.Inbox.Postgres`.

## Usage

```csharp
services.AddOracleInboxStore(options =>
{
    options.ConnectionString = "User Id=app;Password=***;Data Source=localhost:1521/FREEPDB1";
    options.TableName = "INBOX_MESSAGES";
});
```

The store does not create its table; provision `INBOX_MESSAGES` with the columns the store's
requests reference (a composite primary key of `MessageId, HandlerType`).

## Oracle specifics

- Paging uses ANSI `OFFSET ... ROWS FETCH NEXT ... ROWS ONLY` (Oracle 12c+).
- First-writer-wins deduplication is an `INSERT` guarded by the unique key (`ORA-00001` ⇒ duplicate).
- Concurrent processors of the same key are serialized with `SELECT ... FOR UPDATE`.
- Identity/OCC columns are normalized so Oracle's `'' → NULL` fold cannot defeat a NOT-NULL assertion.

## Driver license

This package depends on `Oracle.ManagedDataAccess.Core`, Oracle's own ODP.NET Core driver. It is
**not** distributed under an OSI-approved open-source license. Its `LICENSE.txt` opens:

> Your use of this Program is governed by the Oracle Free Distribution, Hosting, and Use Terms and
> Conditions set forth below, unless you have received this Program (alone or as part of another
> Oracle product) under an Oracle license agreement (including but not limited to the Oracle Master
> Agreement), in which case your use of this Program is governed solely by such license agreement
> with Oracle.

Excalibur redistributes no Oracle software and asserts nothing about your eligibility on your
behalf. Referencing this package makes NuGet install the driver into your application, so the
obligations are yours. Read the terms shipped in the driver package before you deploy, and confirm
your deployment is covered -- the free terms carry conditions that the MIT and PostgreSQL licenses
of Excalibur's other database drivers do not.

If those terms do not suit you, no other Excalibur provider carries them: the SQL Server, MySQL and
SQLite drivers are MIT and Npgsql is the PostgreSQL license. Every dependency's license is listed in
`THIRD-PARTY-NOTICES.md` in the repository.

## Retry ownership and schema upgrade

The schema requires `LeaseToken VARCHAR2(32) NULL`. New tables include it in the
create scripts; existing tables must apply `scripts/002_AddLeaseToken.sql` with
the configured schema/table name. Schema validation rejects a missing or incompatible column.

Stop all inbox writers, apply the migration, and deploy the updated provider together.
Mixed old and new writers are not supported: older binaries fence failures by expiry.
Existing Processing rows without a token remain exclusive until their stored expiry.
After expiry, a new acquisition assigns a fresh GUID token. Ownership assumes GUID
uniqueness and no storage rollback to an earlier ownership history.

`TryAcquireRetryLeaseAsync` admits only existing Failed or expired Processing rows.
The same mutation checks the current retry limit, the strict last-attempt cutoff, and
any supported due-time schedule, then returns the ownership token and current count.
`FailRetryAsync` requires Processing status, that token, and the receipt's count;
it increments the count once and clears ownership atomically. Expiry alone does not
prevent an unreplaced owner from recording failure. Successful completion remains
monotone and is not fenced by ownership.

SQL Server and Oracle persist the requested next-attempt time in the same failure update; a null value clears the schedule.

## Acknowledged recovery outcomes

Existing tables must apply `Scripts/003_AddRecoveryDisposition.sql` before deploying new binaries.
The migration backfills `None = 0`; it does not infer past acknowledgements from counts or errors.
Stop inbox and atomic outbox/inbox writers during migration; mixed old and new writers are unsupported.
New schemas include the required non-null integer marker, and startup validation rejects an incompatible column.

`GetAllTenantsRecoveryEntriesAsync` includes due Failed entries and expired real Processing leases,
regardless of retry count, while excluding acknowledged recovery outcomes. `TryAcquireRecoveryLeaseAsync`
rechecks eligibility atomically and returns a fresh term with the current failure count.
The older maximum-filtered inventory and retry APIs retain their existing predicates.

After the selected dead-letter queue acknowledges enqueue, or after an explicit discard decision,
`RecordRecoveryDispositionAsync` stores `DeadLetterAcknowledged` or `Discarded`. A leased write requires
Processing status, the current term and the receipt's count. The administrative overload requires
exclusive ownership of the entire entry lifecycle, including ordinary delivery and deletion/recreation;
a count is not a fencing token. A stale/refused write changes nothing.

`recordFailure: true` records exactly one failure and updates the attempt time; `false` preserves both
count and time, including an exhausted `int.MaxValue` count. Both forms retain message content and clear
ownership and any supported retry schedule. Ordinary successful admission, MarkProcessing, MarkFailed,
and completion clear the marker atomically. Failed records receive no new expiration or cleanup policy.
An enqueue acknowledgement reflects that queue's retention contract, not universal durable custody;
unknown acknowledgements remain replayable and can cause another dead-letter enqueue.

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
| `scripts/001_CreateInboxSchema.MultiTenant.sql` |
| `scripts/001_CreateInboxSchema.sql` |

Apply them in filename order before starting the application, and again — for any new ones — before
starting a new version after an upgrade.

The `scripts/` folder lives inside the package, not in your build output. To read it:

```bash
# the package folder, then the scripts inside it
dotnet nuget locals global-packages --list
ls ~/.nuget/packages/excalibur.inbox.oracle/<version>/scripts/
```

**The folder is authoritative.** If any list of scripts — including this one — disagrees with what is
actually in the package you installed, the package is right.
