# Metapackage vs Granular Composition

**Location:** `samples/01-getting-started/MetapackageQuickStart/`

Side-by-side reference showing two equivalent ways to wire the Excalibur
SQL Server stack:

| Path | Code | Best for |
|------|------|----------|
| **Metapackage** | `services.AddExcaliburSqlServer(sql => ...)` | Sensible defaults, full production stack, fastest path to a working app |
| **Granular** | `services.AddExcalibur(excalibur => excalibur.AddEventSourcing(...).AddOutbox(...).Add...())` | Trimming scope, mixing providers, hand-tuning every subsystem |

## Prerequisites

Both modes connect to SQL Server when the host starts, at the address in `Program.cs`
(`localhost,1434`, database `EventStore`). Without a reachable server the host stops with a
`SqlException`.

The framework does not create its tables. Apply the schema scripts shipped in each provider package's
`Scripts` folder before the first run. The metapackage mode checks the inbox table at start-up and is
refused until `Excalibur.Inbox.SqlServer/Scripts/001_CreateInboxSchema.sql` has been applied; apply the
event store, outbox, saga, leader election and audit scripts the same way before using those features.

## Running both modes

```bash
# A) Metapackage (default)
dotnet run

# B) Granular
SAMPLE_MODE=granular dotnet run    # bash
$env:SAMPLE_MODE='granular'; dotnet run    # PowerShell
```

Both modes register `IDispatcher` + the event store. The metapackage mode
additionally registers inbox, saga, leader election, audit, compliance, and
data-access executors; the granular mode only registers what you ask for.

## When to pick the metapackage

- Your app uses most of the subsystems the metapackage wires
- You want dependencies updated together (one version number)
- You are new to Excalibur and want the happy path

## When to pick granular composition

- You want only event sourcing + outbox (no saga/inbox/leader election)
- You want to mix providers (SqlServer ES, Postgres outbox, Azure Blob snapshots)
- You're embedding Excalibur in a framework or plugin and want to keep
  dependencies minimal
- You need to intercept or replace a specific registration (e.g. custom
  `IEventStore`) that the metapackage doesn't expose as a hook

## Metapackage reference

```csharp
services.AddExcaliburSqlServer(sql =>
{
    sql.ConnectionString  = connection;
    sql.UseInbox          = true;          // store + deduplication middleware
    sql.UseSaga           = true;
    sql.UseLeaderElection = true;
    sql.UseAuditLogging   = true;
    sql.UseCompliance     = true;          // off by default; needs an encryption provider and a hashing pepper

    // Per-subsystem fine-tuning hooks
    sql.ConfigureSaga(saga => saga.SchemaName("sagas"));
    sql.ConfigureAuditLogging(audit => audit.SchemaName = "audit");
});
```

`UseCompliance` is off by default because it has two requirements the metapackage cannot meet for
you. Key escrow encrypts every key it stores, so an encryption provider must be registered, for example
with `services.AddComplianceEncryption(...)` and a key service that outlives the process. Data-subject
hashing needs `DataSubjectHashingOptions.Pepper` set to a high-entropy secret from your secret
manager. A host with `UseCompliance = true` and either one missing is refused at start-up, and the
refusal names what is missing. The sample leaves it off because it has no secrets to supply.

## Granular reference

```csharp
services.AddExcalibur(excalibur =>
{
    excalibur
        .AddEventSourcing(es =>
        {
            es.UseSqlServer(sql => sql.ConnectionString(connection));
            es.UseIntervalSnapshots(100);
        })
        .AddOutbox(outbox =>
        {
            outbox.UseSqlServer(sql => sql.ConnectionString(connection));
        });
});
```

## Related

- `samples/11-real-world/FullStackAddExcalibur/` -- larger granular composition with CDC, ES projections, and DataProcessing
- `src/metapackages/Excalibur.SqlServer/` -- source of the metapackage
