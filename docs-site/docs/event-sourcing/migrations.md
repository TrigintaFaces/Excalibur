---
sidebar_position: 8
title: Migrations
description: Provision and verify database schemas for any Excalibur subsystem - event store, audit, compliance, outbox, inbox - with the Excalibur Migration CLI
---

# Migrations

Excalibur provides a CLI tool (`excalibur-migrate`) for managing database schema migrations.

:::tip This tool is not limited to event sourcing — it is filed here, but it is a generic runner

**If you arrived looking for how to provision or verify an audit, compliance, outbox or inbox schema, you are
in the right place.** The tool takes a provider, a connection string, and the **assembly and namespace** that
hold the migration scripts — so it applies whichever package's scripts you point it at, not just the event
store's. The audit-logging and compliance SQL Server packages embed their scripts as resources for exactly
this purpose.

This page lives under *Event sourcing* because that is where the tool's code lives, which is a poor guide to
what it can do. See [How do I…?](../how-do-i.md) for the task-oriented index.

:::

## Before You Start

- **.NET 10.0**
- Access to the target database (SQL Server or PostgreSQL)
- Familiarity with [event store setup](../configuration/event-store-setup.md)

## Installation

The migration CLI is distributed as a .NET global tool:

```bash
dotnet tool install --global Excalibur.Migrate.Tool
```

## Quick Start

```bash
# Check migration status
excalibur-migrate status -p sqlserver -c "Server=localhost;Database=myapp;..."

# Apply all pending migrations
excalibur-migrate up -p sqlserver -c "Server=localhost;Database=myapp;..."

# Generate SQL script for CI/CD
excalibur-migrate script -p sqlserver -c "Server=localhost;Database=myapp;..." -o migrations.sql
```

## Commands

### up

Apply all pending migrations to the database.

```bash
excalibur-migrate up [options]
```

**Example:**

```bash
excalibur-migrate up \
  --provider sqlserver \
  --connection "Server=localhost;Database=myapp;Trusted_Connection=True" \
  --verbose
```

### down

Roll back the migration history to a specific version.

```bash
excalibur-migrate down --to <migration-id> [options]
```

:::caution Record-Only Rollback

The `down` command removes entries from the migration history table — it does **not** execute
reverse SQL scripts. After rolling back, you are responsible for manually reverting any schema
changes (e.g., dropping tables or columns) or writing a new forward migration that undoes the
previous changes. This is the safest default because automatically reversing DDL statements
(especially data-destructive ones like `DROP TABLE`) is error-prone and dangerous in production.
:::

**Options:**

| Option | Description |
|--------|-------------|
| `--to`, `-t` | Target migration ID to roll back to (this migration remains applied) |

**Example:**

```bash
excalibur-migrate down \
  --provider sqlserver \
  --connection "Server=localhost;Database=myapp;Trusted_Connection=True" \
  --to 20260101_001_CreateEventStore
```

### status

Show migration status (applied and pending).

```bash
excalibur-migrate status [options]
```

**Example output:**

```
Migration Status
================

Applied migrations:
  [x] 20260101_001_CreateEventStore (applied: 2026-01-15 10:30:00)
  [x] 20260101_002_CreateSnapshotStore (applied: 2026-01-15 10:30:01)
  [x] 20260102_001_CreateOutboxTable (applied: 2026-01-20 14:45:00)

Pending migrations:
  [ ] 20260201_001_AddMaterializedViews
  [ ] 20260201_002_AddProjectionTables
```

### script

Generate a SQL script for pending migrations without applying them.

```bash
excalibur-migrate script --output <path> [options]
```

**Options:**

| Option | Description |
|--------|-------------|
| `--output`, `-o` | Output file path for the migration script |

**Example:**

```bash
excalibur-migrate script \
  --provider postgres \
  --connection "Host=localhost;Database=myapp;Username=postgres;Password=secret" \
  --output ./migrations/pending.sql
```

This command is useful for:
- CI/CD pipelines that require DBA review
- Generating scripts for manual application
- Auditing schema changes before deployment

## Global Options

All commands support these global options:

| Option | Short | Description | Required |
|--------|-------|-------------|----------|
| `--provider` | `-p` | Database provider (`sqlserver`, `postgres`) | Yes |
| `--connection` | `-c` | Database connection string | Yes |
| `--assembly` | `-a` | Assembly containing migration scripts | No |
| `--namespace` | `-n` | Namespace prefix for migration resources | No |
| `--verbose` | `-v` | Enable verbose output | No |

## Supported Providers

| Provider | Value | Package |
|----------|-------|---------|
| SQL Server | `sqlserver` | `Excalibur.EventSourcing.SqlServer` |
| PostgreSQL | `postgres` | `Excalibur.EventSourcing.Postgres` |

## Migration Scripts

Migration scripts are **.sql files embedded as resources** in a .NET assembly. The migrator discovers them by scanning the assembly's manifest resources for entries matching the pattern `{namespace}.*.sql`.

### How Script Discovery Works

1. The tool loads the assembly specified by `--assembly` (or the entry assembly if omitted)
2. It scans `Assembly.GetManifestResourceNames()` for resources that:
   - Start with the namespace prefix (`--namespace`, or the assembly name if omitted)
   - End with `.sql`
3. The migration ID is extracted from the resource name (everything between the namespace prefix and `.sql`)
4. Migrations are applied in alphabetical order by ID

:::tip Assembly Flag

When using the CLI tool, you must pass `--assembly` pointing to the DLL that contains your
embedded migration scripts. Without it, the tool looks in its own assembly (which has no user
migrations).
:::

### Project Setup

Add your migration scripts to a folder and embed them as resources in your `.csproj`:

```xml
<ItemGroup>
  <EmbeddedResource Include="Migrations\**\*.sql" />
</ItemGroup>
```

Name files with a sortable prefix so they execute in the correct order:

```
Migrations/
  20260101_001_CreateEventStore.sql
  20260101_002_CreateSnapshotStore.sql
  20260102_001_CreateOutboxTable.sql
```

The embedded resource names will be `{AssemblyName}.Migrations.20260101_001_CreateEventStore.sql`, etc. Set `--namespace` to `{AssemblyName}.Migrations` (or the tool infers it from the assembly name).

### SQL Server Example

```sql
-- 20260101_001_CreateEventStore.sql
CREATE TABLE [dbo].[Events] (
    -- Assigned by the STORE, not the database: allocated from the [dbo].[EventsPosition] counter
    -- row inside the appending transaction. See that table below for why.
    [Position] BIGINT NOT NULL,
    -- Original append ownership survives payload archival and erasure.
    [BatchFirstPosition] BIGINT NOT NULL,
    [BatchEventCount] INT NOT NULL,
    [AppendKind] TINYINT NOT NULL,
    [EventId] NVARCHAR(256) NOT NULL,
    [AggregateId] NVARCHAR(256) NOT NULL,
    [AggregateType] NVARCHAR(256) NOT NULL,
    [EventType] NVARCHAR(512) NOT NULL,
    -- Binary, and nullable: erasure sets EventData to NULL to tombstone an event.
    [EventData] VARBINARY(MAX) NULL,
    [Metadata] VARBINARY(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [Timestamp] DATETIMEOFFSET NOT NULL,
    -- Set when the payload has been moved to cold storage; the row and its position stay.
    [ArchivedAt] DATETIMEOFFSET NULL,
    -- NOT NULL, and part of the stream key below: an unscoped host stores the reserved
    -- '__untenanted__' sentinel rather than omitting the column.
    -- Binary collation: the server default is typically case-insensitive, so without it a
    -- scoped read matches another tenant whose identifier differs only by case.
    [TenantId] NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,

    -- Computed, PERSISTED, and part of the unique key. SQL Server treats trailing whitespace as
    -- insignificant even under a binary collation, so 'acme' and 'acme ' are one value to a key
    -- built on the string alone. Pairing each key column with its own byte length restores the
    -- distinction. These are key columns, not diagnostics.
    [AggregateIdLength]   AS DATALENGTH([AggregateId])   PERSISTED,
    [AggregateTypeLength] AS DATALENGTH([AggregateType]) PERSISTED,
    [EventIdLength]       AS DATALENGTH([EventId])       PERSISTED,
    [TenantIdLength]      AS DATALENGTH([TenantId])      PERSISTED,

    CONSTRAINT [PK_Events_Position] PRIMARY KEY CLUSTERED ([Position]),
    -- Event-id uniqueness is PER TENANT, not global: an id is unique within the tenant that
    -- issued it, and a global constraint would make one tenant's id collide with another's.
    CONSTRAINT [UQ_Events_Identity]
        UNIQUE ([TenantId], [TenantIdLength], [EventId], [EventIdLength]),
    -- The tenant is part of stream identity, so optimistic concurrency is per-tenant. Without
    -- it two tenants cannot use the same natural aggregate id: the second one's tenant-scoped
    -- version probe reports -1 while its insert collides, producing a retryable conflict that
    -- can never converge.
    CONSTRAINT [UQ_Events_AggregateVersion]
        UNIQUE ([AggregateId], [AggregateIdLength], [AggregateType], [AggregateTypeLength],
                [Version], [TenantId], [TenantIdLength])
);

-- The global position counter. The store allocates each append's position by UPDATEing this row
-- inside the appending transaction: the row lock is released only at COMMIT and the increment rolls
-- back with the transaction, so an aborted append burns no position. The committed positions are
-- therefore always a contiguous prefix, which is what lets a subscriber treat the highest position
-- it has seen as a high-water mark. An IDENTITY cannot provide that -- it hands its number out
-- before COMMIT, so a rollback leaves a permanent hole and two concurrent appends can commit in the
-- opposite order to their positions.
CREATE TABLE [dbo].[EventsPosition] (
    -- Singleton by construction: a second counter row would reintroduce gaps.
    [Id]    TINYINT NOT NULL CONSTRAINT [PK_EventsPosition] PRIMARY KEY,
    [Value] BIGINT  NOT NULL,
    CONSTRAINT [CK_EventsPosition_Singleton] CHECK ([Id] = 1)
);
GO

-- Seeded from the table's own high-water mark rather than 0: Position is the PRIMARY KEY, so a
-- counter seeded at 0 against a table that already holds events would reissue existing values.
INSERT INTO [dbo].[EventsPosition] ([Id], [Value])
SELECT 1, ISNULL((SELECT MAX([Position]) FROM [dbo].[Events]), 0);
GO

CREATE INDEX [IX_Events_Aggregate] ON [dbo].[Events] ([AggregateId], [AggregateType], [Version]);
CREATE INDEX [IX_Events_Timestamp] ON [dbo].[Events] ([Timestamp]);
```

### PostgreSQL Example

```sql
-- 20260101_001_create_event_store.sql
CREATE TABLE events (
    -- Assigned by the STORE, not the database: allocated from the events_position counter row
    -- inside the appending transaction. Deliberately NOT a BIGSERIAL -- PostgreSQL advances a
    -- sequence non-transactionally, so an aborted append would burn a value and leave a permanent
    -- hole that a tailing subscriber cannot distinguish from an append still in flight.
    position BIGINT PRIMARY KEY,
    -- NULL denotes historical rows with no proven append boundary. New appends stamp all three.
    batch_first_position BIGINT NULL,
    batch_event_count INTEGER NULL,
    append_kind SMALLINT NULL,
    event_id VARCHAR(256) NOT NULL,
    aggregate_id VARCHAR(256) NOT NULL,
    aggregate_type VARCHAR(256) NOT NULL,
    event_type VARCHAR(512) NOT NULL,
    -- BYTEA, and nullable: erasure sets event_data to NULL to tombstone an event.
    event_data BYTEA NULL,
    metadata BYTEA NULL,
    version BIGINT NOT NULL,
    timestamp TIMESTAMPTZ NOT NULL,
    archived_at TIMESTAMPTZ NULL,
    -- NOT NULL, and part of the stream key below: an unscoped host stores the reserved
    -- '__untenanted__' sentinel rather than omitting the column.
    tenant_id VARCHAR(64) NOT NULL,
    -- The tenant is part of stream identity, so optimistic concurrency is per-tenant. On
    -- PostgreSQL the NOT NULL is load-bearing rather than cosmetic: NULLs in a unique
    -- constraint are distinct from each other, so a nullable tenant column would stop this
    -- key constraining untenanted rows at all, silently removing the concurrency check.
    CONSTRAINT uq_events_aggregate_version
        UNIQUE (aggregate_id, aggregate_type, version, tenant_id)
);

-- The global position counter. Its row lock is released only at COMMIT and its increment rolls back
-- with the transaction, so committed positions are always a contiguous prefix with no holes.
CREATE TABLE events_position (
    -- Singleton by construction: a second counter row would reintroduce gaps.
    id    SMALLINT PRIMARY KEY CHECK (id = 1),
    value BIGINT NOT NULL
);

-- Seeded from the table's own high-water mark: position is the PRIMARY KEY, so a counter seeded at 0
-- against a table that already holds events would reissue existing values.
INSERT INTO events_position (id, value)
SELECT 1, COALESCE((SELECT MAX(position) FROM events), 0)
ON CONFLICT (id) DO NOTHING;

CREATE INDEX ix_events_aggregate ON events (aggregate_id, aggregate_type, version);
CREATE INDEX ix_events_timestamp ON events (timestamp);
```

## Multi-Database Migrations

If your stores live on separate databases (see [Multi-Database Support](../data-providers/multi-database.md)), run the tool once per database with the appropriate `--provider`, `--connection`, and `--namespace`:

```bash
# Event store (SQL Server)
excalibur-migrate up \
  --provider sqlserver \
  --connection "$EVENT_STORE_CONNECTION" \
  --assembly ./MyApp.Migrations.dll \
  --namespace MyApp.Migrations.EventStore

# Saga store (SQL Server, different database)
excalibur-migrate up \
  --provider sqlserver \
  --connection "$SAGA_DB_CONNECTION" \
  --assembly ./MyApp.Migrations.dll \
  --namespace MyApp.Migrations.Sagas

# Projections (PostgreSQL)
excalibur-migrate up \
  --provider postgres \
  --connection "$PROJECTION_DB_CONNECTION" \
  --assembly ./MyApp.Migrations.dll \
  --namespace MyApp.Migrations.Projections
```

Use `--namespace` to partition scripts within a single assembly. Organize your migration folder by store:

```
Migrations/
  EventStore/
    20260101_001_CreateEventStore.sql
    20260101_002_CreateSnapshotStore.sql
  Sagas/
    20260101_001_CreateSagaStore.sql
  Projections/
    20260101_001_CreateProjectionTables.sql
```

Each subfolder becomes a distinct namespace prefix (e.g., `MyApp.Migrations.EventStore`), and each `--connection` targets its own database. The migration history table is created per-database, so there are no cross-database conflicts.

## CI/CD Integration

### GitHub Actions

```yaml
jobs:
  migrate:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      - name: Setup .NET
        uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '8.0.x'

      - name: Install Migration Tool
        run: dotnet tool install --global Excalibur.Migrate.Tool

      - name: Run Migrations
        run: |
          excalibur-migrate up \
            --provider sqlserver \
            --connection "${{ secrets.DB_CONNECTION_STRING }}" \
            --assembly ./src/MyApp/bin/Release/net10.0/MyApp.dll \
            --verbose
```

### Azure DevOps

```yaml
steps:
  - task: UseDotNet@2
    inputs:
      version: '8.x'

  - script: dotnet tool install --global Excalibur.Migrate.Tool
    displayName: 'Install Migration Tool'

  - script: |
      excalibur-migrate up \
        --provider sqlserver \
        --connection "$(DbConnectionString)" \
        --assembly ./src/MyApp/bin/Release/net10.0/MyApp.dll \
        --verbose
    displayName: 'Apply Migrations'
```

### Script-Based Deployment

For environments requiring DBA approval:

```bash
# 1. Generate script
excalibur-migrate script \
  --provider sqlserver \
  --connection "$PROD_CONNECTION" \
  --output ./deploy/migrations.sql

# 2. Review script (manual step)

# 3. Apply via SQL client
sqlcmd -S prod-server -d myapp -i ./deploy/migrations.sql
```

## Programmatic Usage

For applications that need to run migrations on startup:

### SQL Server

```csharp
services.AddSqlServerEventStore(opts => opts.ConnectionString = connectionString);
services.AddHostedService<SqlServerMigrationHostedService>();

// Or configure via options:
services.Configure<SqlServerMigratorOptions>(options =>
{
    options.AutoMigrateOnStartup = true;
    options.MigrationNamespace = "MyApp.Migrations";
});
```

### PostgreSQL

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UsePostgres(pg => pg.ConnectionString(connectionString))));

// With no MigrationAssembly/MigrationNamespace, the migrator applies the package's own embedded schema,
// plus the embedded schema of every Excalibur Postgres outbox, inbox and saga store registered in the
// same container (default schema and table names; the single-tenant inbox script). Set both to run your
// own scripts instead.
services.AddPostgresMigrator(options =>
{
    options.ConnectionString = connectionString;
    options.AutoMigrateOnStartup = true;
});
```

## Migration Integrity

When a migration is applied, the migrator records a checksum of the script alongside the migration id.
Before applying anything, **every subsequent run re-checks that checksum against the script carrying that
id today, and refuses the whole run if they disagree.**

:::danger A numbered migration's body is fixed once it has been applied

A migration id identifies a *body*, not just a position in the order. Once a database has run
`20260101_001_CreateEventStore.sql`, that database's shape is a consequence of the script that ran. Edit
the file afterwards and you have two populations that both claim to be at `..._001` and are not in the
same state — and every migration you write next has to assume one of them.

**Correct a shipped migration by adding a new numbered migration, never by editing the old one.**

:::

### What a refusal looks like

`MigrateAsync` returns a failed `MigrationResult` naming every migration whose script no longer matches,
and applies nothing — the database is left exactly as it was found. Under
`AutoMigrateOnStartup`, the hosted service turns that into an exception and **the application does not
start**. That is deliberate: a process that starts against a schema it cannot account for fails later, in
production, from the wrong end.

```text
Refusing to migrate. 1 migration(s) recorded as applied no longer match the script now carrying
that id in the migration assembly: 20260101_001_CreateEventStore. ...
```

### If you hit this on upgrade

Establish which of the two bodies your database actually ran, then:

| Situation | What to do |
| --- | --- |
| The database ran the **older** body | Restore that body under its original id, and ship the correction as a **new** numbered migration. |
| The database already has the **current** body's effect (for example it was applied by hand) | `down` past the affected migration, then `up` to re-record it against the current script. |

Rolling back only removes history rows — it does not undo schema changes — so the second route is only
correct when the schema already matches the script you are re-recording.

### What is not treated as a change

Line endings. The same committed script is checked out with CRLF on Windows and LF elsewhere, so a
package built on one platform and a package built on the other embed different bytes for one script.
Both are accepted as the same script. Checksums recorded by earlier releases, before this comparison
existed, are also accepted where the script is unchanged — upgrading does not require you to re-baseline.

Everything else counts, including whitespace and comments. The comparison cannot tell a reworded comment
from a reworded `WHERE` clause, and guessing in the direction of "probably harmless" is the failure this
check exists to prevent.

### Migrations that cannot be checked

Two states are reported and skipped rather than refused, because neither is evidence of drift:
a history row with no recorded checksum (written before this comparison existed), and an applied
migration whose script is no longer in the migration assembly (moved, renamed, or split out). Both are
logged so they are visible; neither blocks a run.

## Verifying the Schema at Startup

Automatic migration is opt-in, so a deployment that applies DDL by hand gets neither migration nor
verification. Nothing then checks that the tables carry the columns the stores' statements bind, and the
application starts, reports healthy and serves traffic against whatever schema is there. A health check
cannot close that window — the host is already serving by the time the first probe returns.

Three opt-in checks run once at host startup and refuse the start instead:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services
    .AddEventStoreSchemaValidation()      // the event-store table
    .AddSnapshotStoreSchemaValidation()   // the snapshot table
    .AddOutboxSchemaValidation();         // the outbox message table
```

Each takes one catalog query when the host starts and adds nothing to any append, load, save or message.
Call none of them and nothing changes: no round trip is taken, which is the right choice if you provision
schema out of band or run against a read-only replica.

| what the catalog says | what the host does |
|---|---|
| the table carries every column the statements bind | starts |
| the table exists and a column is missing | **does not start** — throws, naming the store, the table, every missing column and the script that declares them |
| the table is absent, or the catalog cannot be read | starts, and logs one error naming the table, the cause and the script |

Only a definite answer refuses. An absent table is reported rather than refused because no store creates
its own table: a table that a later startup step creates — a migrator hosted service registered after the
check — cannot be told apart from one that was never provisioned. An unreachable database says nothing
about the schema either way. The logged cause is the exception's type and message, never a connection
string.

**What is checked, and what is not.** The table's presence, and the presence of every column the provider's
statements bind. Not column widths, not nullability, not collations, not indexes. A missing column is
reportable as a remedy you can act on — apply the script, or add the column as it declares it — and the
others are not.

**Which providers answer.** SQL Server and PostgreSQL, for all three stores. Other providers answer that
they cannot verify their own schema, and the check skips them rather than claiming a success on their
behalf: a document store has no column catalog to read, and the SQLite provider's table initializer
reconciles an existing table when the host starts, which fixes the drift rather than refusing to run. If
you supply your own store, or a decorator, forward `GetService` — a decorator that does not will hide the
capability of the store beneath it.

## Best Practices

### 1. Version Control Migrations

Always commit migration files to version control alongside code changes.

### 2. Use Descriptive Names

Name migrations with date prefix and clear description:

```
20260215_001_AddCustomerEmailIndex.sql
20260215_002_CreateMaterializedViewsTable.sql
```

### 3. Make Migrations Idempotent

Use `IF NOT EXISTS` or `CREATE OR ALTER` where possible:

```sql
-- SQL Server
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Events_AggregateId')
BEGIN
    CREATE INDEX [IX_Events_AggregateId] ON [dbo].[Events] ([AggregateId]);
END

-- PostgreSQL
CREATE INDEX IF NOT EXISTS ix_events_aggregate_id ON events (aggregate_id);
```

### 4. Test Rollback Workflow

Since `down` only removes history records (not schema changes), test your full rollback workflow in non-production environments:

```bash
# 1. Apply migrations
excalibur-migrate up -p sqlserver -c "$DEV_CONNECTION"

# 2. Roll back history to a known-good point
excalibur-migrate down -p sqlserver -c "$DEV_CONNECTION" --to 20260101_001

# 3. Manually revert schema changes (or apply a compensating migration)

# 4. Re-apply
excalibur-migrate up -p sqlserver -c "$DEV_CONNECTION"
```

### 5. Use Scripts in Production

For production deployments, prefer generating scripts over direct application:

```bash
# Generate and review
excalibur-migrate script -p sqlserver -c "$PROD_CONNECTION" -o migrations.sql

# Apply via approved process
```

## Troubleshooting

### Connection Failures

```bash
# Enable verbose output
excalibur-migrate status -p sqlserver -c "..." --verbose
```

### Missing Migrations

Ensure migrations are embedded as resources in your `.csproj` (see [Project Setup](#project-setup) above) and that `--assembly` points to the correct DLL.

### Provider Not Found

Verify the provider package is installed:

```bash
dotnet add package Excalibur.EventSourcing.SqlServer
# or
dotnet add package Excalibur.EventSourcing.Postgres
```

## Next Steps

- **[Event Store](event-store.md)** — Core event persistence
- **[Snapshots](snapshots.md)** — Snapshot stores and strategies
- **[Data Providers](../data-providers/index.md)** — Provider-specific features

## See Also

- [Multi-Database Support](../data-providers/multi-database.md) - Typed IDb interfaces for separate database connections
- [Event Versioning](./versioning.md) - Schema evolution and upcasting strategies for events
- [Event Store](./event-store.md) - Core event persistence and stream management
- [Event Sourcing Overview](./index.md) - Fundamental concepts and getting started guide
