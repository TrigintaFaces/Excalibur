# SQL Server Event Store Sample

This sample demonstrates **event sourcing with SQL Server** using the Excalibur framework.

## What This Sample Shows

1. **SQL Server Event Store** - Dapper-based event persistence
2. **Connection Factory Pattern** - Configurable connection creation
3. **Schema Scripts** - Canonical provider provisioning without duplicate DDL
4. **Aggregate Lifecycle** - Create, modify, save, and reload aggregates
5. **Health Checks** - SQL Server health monitoring integration

## Prerequisites

- Docker Desktop (for SQL Server container)
- .NET 10 SDK (use the repository global.json)

## Quick Start

### 1. Start SQL Server

```bash
cd samples/09-advanced/persistence-patterns/SqlServerEventStore
docker-compose up -d
```

Wait for the container to be healthy:

```bash
docker-compose ps
# Should show: sqlserver-eventstore   healthy
```

### 2. Create Database and Schema

```bash
# Create the database
docker exec -i sqlserver-eventstore /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P 'YourStrong@Passw0rd' -C \
  -Q "CREATE DATABASE EventStore"

# Run the schema script from the canonical scripts working directory
docker exec -i -w /canonical sqlserver-eventstore /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P 'YourStrong@Passw0rd' -C \
  -d EventStore -b -i /scripts/create-schema.sql
```

### 3. Run the Sample

```bash
dotnet run -p:BuildExamplesAndTests=true
```

### 4. Clean Up

```bash
docker-compose down      # Stop container
docker-compose down -v   # Stop and remove data
```

## Database schema and acceptance checks

`sql/create-schema.sql` is a SQLCMD driver for canonical provider scripts 001–004 and 006 mounted read-only
at `/canonical` by Compose. It contains no copied table definitions. Use a fresh database. The creation scripts are not rerunnable: they fail if their tables already
exist and do not upgrade older keys or add missing append-witness columns to existing tables.

For an existing SQL Server outside this Compose deployment, change the command working directory to
`src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts`, then use `sqlcmd -b -i <absolute path to this sample/sql/create-schema.sql>`.
SQLCMD resolves the included filenames relative to that working directory.
See the [provider scripts](../../../../src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts) for event,
snapshot, cursor, checkpoint, projection and operation-receipt definitions. Outbox provisioning is a
separate package and is not needed by this sample. Script 005 is a per-projection template and is
not executed: this sample has no SQL projections. For a configured SQL projection, provision its
named table with `SqlServerProjectionSchema.CreateTableScript(configuredTableName)`.

The application has a 60-second deadline and exits after its checks. It verifies committed save
versions/session tokens, aggregate rehydration, contiguous replay, exact ordered-batch retry after
an intervening append, and refusal of a different batch that merely shares the original final event.
A failed check produces a nonzero exit; successful execution reports `PASS`. Aggregate/save versions
count applied events (4, then 6, then 8 here); the raw event stream uses zero-based versions.

Keep original event IDs, batch order and expected version when reconciling an uncertain append.
`AlreadyCommitted` identifies an existing append; it does not append again. `Unknown` does not prove
rollback and must not cause a regenerated/rebased operation. These checks cover the documented sample
scenarios, not every provider or every ES02 operation/content/incarnation guarantee.

## Configuration

### Connection String

```json
{
  "ConnectionStrings": {
    "EventStore": "Server=localhost,1433;Database=EventStore;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True"
  }
}
```

### Service Registration

```csharp
// Option 1: Builder pattern (preferred)
services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es => es.UseSqlServer(sql =>
    {
        sql.ConnectionString(connectionString)
           .EventStoreSchema("dbo")
           .SnapshotStoreSchema("dbo");
    })));

// Option 2: Connection factory (advanced)
services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es => es.UseSqlServer(sql =>
        sql.ConnectionFactory(sp => () => new SqlConnection(connectionString)))));
```

### Repository Registration

```csharp
services.AddExcalibur(excalibur => excalibur
    .AddEventSourcing(es => es.AddRepository<MyAggregate, Guid>(id => new MyAggregate(id))));
```

## Expected Output

```
=================================================
  SQL Server Event Store Sample
=================================================

=== Demo 1: Create and Save an Aggregate ===

Creating new bank account: a1b2c3d4-...
Account opened with initial deposit of $1,000.00
Deposited: $500.00 (Paycheck)
Deposited: $250.00 (Birthday gift)
Withdrew: $200.00 (Groceries)

Saving aggregate to SQL Server event store...
Saved 4 events for aggregate a1b2c3d4-...

Current state after operations:
  Account Holder: John Doe
  Balance: $1,550.00
  Total Deposits: $1,750.00
  Total Withdrawals: $200.00
  Transaction Count: 4
  Version: 4

=== Demo 2: Load Aggregate from Event Store ===

Loading aggregate a1b2c3d4-... from SQL Server...
Successfully loaded aggregate!

Reconstructed state from 4 events:
  Account Holder: John Doe
  Balance: $1,550.00
  ...
```

## Registration Methods

| Method | Registers | Health Checks |
|--------|-----------|---------------|
| `es.UseSqlServer(...)` | All stores (via builder) | Optional |
| `AddSqlServerEventStore` | Event store only | No |
| `AddSqlServerSnapshotStore` | Snapshot store only | No |

## Best Practices

1. **Connection Pooling** - SQL Server ADO.NET handles this automatically
2. **Schema Isolation** - Use the `eventsourcing` schema to avoid conflicts
3. **Health Checks** - Enable health checks for production monitoring
4. **Optimistic Concurrency** - The tenant-qualified stream/version unique key enforces optimistic concurrency
5. **Index Strategy** - The schema includes indexes for common query patterns

## Troubleshooting

### Connection Refused

Ensure SQL Server container is running and healthy:

```bash
docker-compose ps
docker-compose logs sqlserver
```

### Login Failed

Check the password in both `appsettings.json` and `docker-compose.yml` match.

### Schema Not Found

Run the `create-schema.sql` script against the EventStore database.

## Project Structure

```
SqlServerEventStore/
├── SqlServerEventStore.csproj  # Project file
├── Program.cs                   # Main sample with demos
├── appsettings.json             # Configuration
├── docker-compose.yml           # SQL Server container
├── Domain/
│   └── BankAccountAggregate.cs  # Domain aggregate and events
├── sql/
│   └── create-schema.sql        # Database schema
└── README.md                    # This file
```

## Related Samples

- [EventSourcingIntro](../../../01-getting-started/EventSourcingIntro/) - In-memory event store
- [SnapshotStrategies](../SnapshotStrategies/) - Snapshot optimization patterns
- [EventUpcasting](../../advanced/Versioning.Examples/EventUpcasting/) - Event schema evolution
