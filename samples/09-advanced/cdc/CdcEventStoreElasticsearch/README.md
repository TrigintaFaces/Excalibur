# CDC + Event Store + Elasticsearch Sample

This advanced sample demonstrates a production-ready CQRS/Event Sourcing architecture using:

- **SQL Server #1 (Port 1433)**: CDC source database (legacy system simulation)
- **SQL Server #2 (Port 1434)**: Event Store for domain events and snapshots
- **Elasticsearch (Port 9200)**: Projections and materialized views

## Architecture

```
┌─────────────────────────────────────────────────────────────────────┐
│                     WRITE SIDE (Event Sourcing)                     │
└─────────────────────────────────────────────────────────────────────┘

SQL Server #1 (Legacy DB)         SQL Server #2 (Event Store)
Port 1433                          Port 1434
┌───────────────────┐             ┌───────────────────────────┐
│  LegacyCustomers  │             │  dbo.EventStoreEvents     │
│  (CDC enabled)    │             │  dbo.EventStoreSnapshots  │
└─────────┬─────────┘             └─────────────┬─────────────┘
          │                                     │
          │ CDC Polling Service                 │ Domain Events
          │ (Background Service)                ▲
          ▼                                     │
┌─────────────────────────────────────────────────────────────────────┐
│                    Anti-Corruption Layer (ACL)                       │
│  ┌─────────────────┐    ┌─────────────────┐    ┌─────────────────┐  │
│  │ LegacyCustomer  │───▶│ CdcChangeHandler│───▶│ CustomerAggregate│ │
│  │    Adapter      │    │ (translate CDC  │    │ (domain logic)   │ │
│  │ (schema compat) │    │  to commands)   │    │                  │ │
│  └─────────────────┘    └─────────────────┘    └─────────────────┘  │
└─────────────────────────────────────────────────────────────────────┘

┌─────────────────────────────────────────────────────────────────────┐
│                     READ SIDE (Projections)                         │
└─────────────────────────────────────────────────────────────────────┘

                   Domain Events
                        │
                        ▼
            ┌─────────────────────────────┐
            │ Projection Background Service│
            │ (Async Event Processing)     │
            └──────────────┬──────────────┘
                           │
                           ▼
┌─────────────────────────────────────────────────────────────────────┐
│                      Elasticsearch Cluster                          │
│                          Port 9200                                  │
│  ┌───────────────────────┐    ┌──────────────────────────────────┐  │
│  │ CustomerSearchProjection│   │ CustomerTierSummaryProjection   │  │
│  │ (full-text search)     │   │ (analytics/materialized view)   │  │
│  └───────────────────────┘    └──────────────────────────────────┘  │
└─────────────────────────────────────────────────────────────────────┘
```

## Key Features

### Production-Grade CDC Processing

- Uses framework's `IDataChangeEventProcessorFactory` for real SQL Server CDC
- Automatic stale position recovery (handles backup restores, CDC cleanup jobs)
- Configurable recovery strategies (`FallbackToEarliest`, `FallbackToLatest`, etc.)
- Proper connection lifecycle management

### Anti-Corruption Layer (ACL)

- `LegacyCustomerAdapter`: Handles schema versioning (V1 → V2 column mapping)
- `CdcChangeHandler`: Translates CDC events to domain commands
- Decouples legacy system from domain model

### Event Sourcing

- Real `SqlServerEventStore` for event persistence
- Snapshot support for aggregate state optimization
- Outbox pattern for reliable event processing

### Elasticsearch Projections

- Real-time search projections (`CustomerSearchProjection`)
- Analytics/materialized views (`CustomerTierSummaryProjection`)
- Automatic index creation and management

## Quick Start

### 1. Start Infrastructure

```bash
cd samples/09-advanced/CdcEventStoreElasticsearch
docker-compose up -d
```

### 2. Wait for Containers to be Healthy

```bash
docker-compose ps
# All services should show "healthy" status
```

### 3. Initialize Databases

```bash
cd scripts
chmod +x setup-databases.sh
./setup-databases.sh
```

### 4. Run the Sample

```bash
cd ..
dotnet run
```

### 5. Insert Test Data (Optional)

In a separate terminal:

```bash
cd scripts
./insert-test-data.sh
```

## Configuration

### appsettings.json

```json
{
  "ConnectionStrings": {
    "CdcSource": "Server=localhost,1433;Database=LegacyDb;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True",
    "EventStore": "Server=localhost,1434;Database=EventStore;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True"
  },
  "Elasticsearch": {
    "NodeUris": [ "http://localhost:9200" ],
    "ConnectionPoolType": "Sniffing"
  },
  "CdcPolling": {
    "PollingInterval": "00:00:05",
    "BatchSize": 100,
    "CaptureInstances": [
      "dbo_LegacyCustomers",
      "dbo_LegacyOrders",
      "dbo_LegacyOrderItems"
    ]
  }
}
```

## CDC Recovery Features

The sample demonstrates production-grade CDC recovery handling:

| Scenario | Detection | Recovery |
|----------|-----------|----------|
| Database backup restore | SQL Error 22037 | FallbackToEarliest |
| CDC cleanup job | SQL Error 22029 | FallbackToEarliest |
| CDC disabled/re-enabled | SQL Error 22911 | FallbackToEarliest |
| LSN out of range | SQL Error 22985 | FallbackToEarliest |

### Recovery Strategies

- `FallbackToEarliest`: Resume from earliest available LSN (recommended)
- `FallbackToLatest`: Skip to latest LSN (use with caution - data loss)
- `InvokeCallback`: Custom handling via callback
- `Throw`: Fail with exception (strictest)

## Infrastructure Commands

### View Logs

```bash
docker-compose logs -f
```

### Stop Services

```bash
docker-compose down
```

### Stop and Remove Volumes

```bash
docker-compose down -v
```

### Start with Kibana (Optional)

```bash
docker-compose --profile visualization up -d
# Access Kibana at http://localhost:5601
```

## Framework Components Used

| Component | Package | Purpose |
|-----------|---------|---------|
| `es.UseSqlServer(...)` | `Excalibur.EventSourcing.SqlServer` | Event store, snapshots (via builder) |
| `AddExcaliburSqlServices` | `Excalibur.Data.SqlServer` | SQL services, Dapper handlers |
| `AddCdcProcessor` | `Excalibur.Cdc` | CDC processor factory (unified builder) |
| `IDataChangeEventProcessorFactory` | `Excalibur.Cdc.SqlServer` | Creates CDC processors |
| `IDatabaseOptions` | `Excalibur.Cdc.SqlServer` | CDC configuration |
| `CdcRecoveryOptions` | `Excalibur.Cdc.SqlServer` | Stale position recovery |
| `ElasticSearchProjectionStore` | `Excalibur.Data.ElasticSearch` | Elasticsearch projections |
| `AddMaterializedViews(...)` | `Excalibur.EventSourcing` | Fluent builder for materialized views |
| `IMaterializedViewBuilder<T>` | `Excalibur.EventSourcing.Abstractions` | View contract (ViewName + GetViewId + Apply) |
| `UseElasticSearch(...)` | `Excalibur.Data.ElasticSearch` | ES-backed materialized view store |

## Materialized Views vs Builder-API Projections

The sample wires both patterns side-by-side so you can compare:

| Aspect | Builder-API Projection | Materialized View |
|--------|------------------------|-------------------|
| Registration | `es.AddProjection<T>(p => p.Async().When<...>(...))` + `es.EnableProjectionProcessing()` | `services.AddMaterializedViews(v => v.AddBuilder<TView, TBuilder>().UseElasticSearch(...))` |
| Position tracking | Subscription checkpoint, held by the projection host | Explicit `ViewName` -> store `IMaterializedViewStore.GetPositionAsync / SavePositionAsync` |
| Event routing | The host reads the global stream in order and applies in position order | Independent catch-up loop per view (resumable) |
| View identity | Implicit from the event's AggregateId, or `KeyedBy` | Explicit `IMaterializedViewBuilder<TView>.GetViewId(@event)` |
| Best for | Per-aggregate read models | Secondary/aggregated views fed by many streams |

Neither is written by `SaveAsync`. For a read that must observe its own write through a
builder-API projection, carry the `SaveResult` into `IProjectionSessionReader.ReadAsync`.

See `Projections/CustomerOrderCountView.cs` for the complete
`IMaterializedViewBuilder<T>` example and `Program.cs` for the registration.

### Event-store schema provisioning

Section 2 imports [canonical provider scripts](../../../../src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/)
001–004 and 006 using SQLCMD `:r` commands. Script 005 is a per-projection template, so it is
not executed. This sample uses Elasticsearch projections. For a configured SQL projection instead,
provision its named table with `SqlServerProjectionSchema.CreateTableScript(configuredTableName)`. Docker Compose mounts that directory read-only at `/canonical`;
the setup script runs the event-store SQLCMD process with `/canonical` as its working directory.
Keep this mount and working directory when running Section 2 manually. SQLCMD mode is required;
the script cannot be sent as a plain SQL batch through an ADO.NET connection.

Use a fresh database for this sample. The canonical CREATE statements are not rerunnable: they
fail if their tables already exist and do not upgrade older tables. The canonical schema includes tenant-qualified length-sensitive keys,
append-batch witnesses, cursor/checkpoint tables, and operation receipts. CDC source, processing
state, and identity-map tables remain defined by this sample. These scripts provision storage;
they do not establish end-to-end CDC delivery guarantees or NativeAOT compatibility.

## Troubleshooting

### CDC Not Capturing Changes

1. Verify CDC is enabled on the database:
   ```sql
   SELECT name, is_cdc_enabled FROM sys.databases WHERE name = 'LegacyDb'
   ```

2. Verify CDC is enabled on the table:
   ```sql
   SELECT t.name, ct.capture_instance
   FROM sys.tables t
   JOIN cdc.change_tables ct ON t.object_id = ct.source_object_id
   ```

3. Check SQL Server Agent is running (required for CDC):
   ```bash
   docker logs excalibur-sqlserver-cdc
   ```

### Elasticsearch Connection Issues

1. Verify Elasticsearch is healthy:
   ```bash
   curl http://localhost:9200/_cluster/health
   ```

2. Check index creation:
   ```bash
   curl http://localhost:9200/_cat/indices
   ```

### Event Store Schema Issues

The framework does **not** auto-create tables: `Excalibur.EventSourcing.SqlServer` ships DDL under its
`Scripts/` folder and executes none of it at startup. `scripts/setup-databases.sh` applies Section 2 of
`scripts/setup-databases.sql` to SQL Server #2 (port 1434) for you — if you skipped that script, run it
before starting the application. To verify the tables exist:

```sql
USE EventStore;
SELECT * FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo';
```
