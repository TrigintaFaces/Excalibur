# Excalibur.Inbox.SqlServer

SQL Server implementation of the inbox pattern for Excalibur.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.SqlServer` | Complete | Everything for SQL Server: ES + Outbox + Inbox + Saga + LE + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.SqlServer` for a production-ready SQL Server stack with a single package reference.

## Schema

The store never creates its table at runtime. Provision it before the first message is
processed using the canonical DDL shipped in the package under `scripts/001_CreateInboxSchema.sql`.
Defaults: schema `dbo`, table `inbox_messages` (both configurable via `SqlServerInboxOptions`).

### Tenant-isolation key

Deduplication keys on `(MessageId, HandlerType)` and, when a tenant is ambient, additionally
on `TenantId`. The primary/unique key in the database **must** match your deployment mode:

| Deployment | Store MERGE match key | Required unique key |
|---|---|---|
| Single-tenant (no ambient tenant) | `(MessageId, HandlerType)` | `(MessageId, HandlerType)` |
| Multi-tenant (ambient `ITenantContext`) | `(MessageId, HandlerType, TenantId)` with exact tenant byte comparison | `(MessageId, HandlerType, TenantId, TenantIdLength)` |

For multi-tenant deployments, apply `scripts/001_CreateInboxSchema.MultiTenant.sql`.
It declares `TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL` and
`TenantIdLength AS DATALENGTH(TenantId) PERSISTED`. SQL Server pads strings during
comparison even under binary collation; the length component keeps `tenant` and
`tenant ` independent. Do not trim tenant identifiers. The primary key is nonclustered
to support the declared maximum message, handler and tenant lengths.

Both inbox operations and atomic outbox completion verify this physical schema before
writing. Older three-column tenant keys and unverified substitutes for the computed
length column are rejected. Custom table provisioning must preserve the shipped key,
column types, collation and computed expression. Single-tenant deployments continue to
use the separate script with no tenant column.

## Retry ownership and schema upgrade

The schema requires `LeaseToken VARCHAR(32) COLLATE Latin1_General_BIN2 NULL`. New tables include it in the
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
