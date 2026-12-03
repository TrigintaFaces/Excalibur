# Excalibur.Postgres

Complete PostgreSQL metapackage for Excalibur. One package reference, one registration call -- everything you need to run a production Excalibur application on PostgreSQL.

## Quick Start

```csharp
services.AddExcaliburPostgres(pg =>
{
    pg.ConnectionString = "Host=...";
});
```

This registers: Dispatch core, PostgreSQL event sourcing, outbox, hosting, inbox, sagas, leader election, audit logging, compliance, and data access.

## Included Packages

| Package | Purpose |
|---|---|
| `Excalibur.Dispatch.Postgres` | Dispatch core + event sourcing + outbox + hosting |
| `Excalibur.Inbox.Postgres` | Idempotent message processing |
| `Excalibur.Saga.Postgres` | Long-running process managers |
| `Excalibur.LeaderElection.Postgres` | Multi-instance coordination |
| `Excalibur.AuditLogging.Postgres` | Audit trail persistence |
| `Excalibur.Compliance.Postgres` | GDPR/compliance features |
| `Excalibur.Data.Postgres` | Data access layer |

## Component Toggles

Every component is enabled by default except compliance. A host that sets only the connection string
starts. Turn components off, or compliance on, through the options:

```csharp
services.AddExcaliburPostgres(pg =>
{
    pg.ConnectionString = connectionString;
    pg.UseLeaderElection = false; // skip leader election
    pg.UseCompliance = true;      // add GDPR/compliance; see below
});
```

### What `UseCompliance` needs from you

Compliance is off by default because it needs a secret this package cannot supply: a hashing pepper.
Set `DataSubjectHashingOptions.Pepper` to a high-entropy secret from your secret manager. A host that
sets `UseCompliance = true` without one is refused at start-up, and the refusal names the pepper.

```csharp
services.Configure<DataSubjectHashingOptions>(o => o.Pepper = pepperFromYourSecretManager);

services.AddExcaliburPostgres(pg =>
{
    pg.ConnectionString = connectionString;
    pg.UseCompliance = true;
});
```

## Tier Model

This is a **Complete** tier metapackage. See also:

- `Excalibur.Dispatch.Postgres` -- **Starter** tier (Dispatch + event sourcing + outbox + hosting only)

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
