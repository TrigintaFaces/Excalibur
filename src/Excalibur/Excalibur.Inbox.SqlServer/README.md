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

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
