# Excalibur.AuditLogging.SqlServer

SQL Server implementation of IAuditStore for the Dispatch compliance framework. Provides tamper-evident hash-chain audit logging with Dapper, retention policy enforcement, and optimized query indexes.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.SqlServer` | Complete | Everything for SQL Server: ES + Outbox + Inbox + Saga + LE + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.SqlServer` for a production-ready SQL Server stack with a single package reference.

## Installation

```bash
dotnet add package Excalibur.AuditLogging.SqlServer
```

## Quick Start

```csharp
services.AddAuditLogging();
services.AddSqlServerAuditStore(new SqlServerAuditOptions
{
    ConnectionString = connectionString,
});
```

## Documentation

Tenant-scoped reads, annotation operations and `PurgeTenantAsync` preserve exact tenant identity,
including trailing spaces. Legacy SQL `NULL` tenant values and the exact reserved untenanted sentinel
belong to one partition; a named tenant ending in a space remains distinct. Range-verification anchors
and successors use the same tenant identity as the recorded chains.

`PurgeExpiredAsync` remains an explicitly estate-wide retention operation. Purging events also removes
their annotations in the same transaction. Audit event IDs remain globally unique; no tenant-length
column needs to be added to the audit schema for this repair.

`AnnotateAsync` returns an ID only after SQL confirms that the note was created. An event that is
missing or outside the caller's tenant scope produces the same `InvalidOperationException`;
neither case returns a placeholder ID. The RBAC wrapper propagates this failure without a successful
annotation meta-audit entry. SQL failures and cancellation remain failures. Creation confirmation
uses a result set and works with `NOCOUNT ON`.

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.

## Database schema

**This package does not create its tables.** The DDL ships inside the `.nupkg` under `scripts/`, and
you apply it — so a schema change to your database is always something you did deliberately, never
something a version upgrade did to you while you were not looking.

| Script |
|---|
| `scripts/001_CreateAuditSchema.sql` |

Apply them in filename order before starting the application, and again — for any new ones — before
starting a new version after an upgrade.

The `scripts/` folder lives inside the package, not in your build output. To read it:

```bash
# the package folder, then the scripts inside it
dotnet nuget locals global-packages --list
ls ~/.nuget/packages/excalibur.auditlogging.sqlserver/<version>/scripts/
```

**The folder is authoritative.** If any list of scripts — including this one — disagrees with what is
actually in the package you installed, the package is right.
