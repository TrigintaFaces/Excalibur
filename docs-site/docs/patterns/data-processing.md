---

sidebar_position: 11

title: Data Processing

description: Batch data processing pipelines with producer-consumer architecture, keyed connection factories, and configurable orchestration.

---



# Data Processing



Excalibur's data processing module provides a producer-consumer pipeline for batch processing database records. It handles orchestration (task tracking, progress, retries), while you supply the data fetching and record handling logic.

## Missing-only backfill

To backfill alongside CDC, enqueue a record type with the persisted `BackfillWindow` returned by
the [SQL Server cutover coordinator](./cdc.md#run-cdc-alongside-historical-backfill). Existing tasks
without a window keep their ordinary processing behavior.

The processor implements `IBackfillRecordFetcher<TRecord>` and receives the immutable window on
every fetch. Select `FromUtc <= sourceDate < CutoffUtc`, newest first, with a stable unique key to
break equal-date ties. The source query owns this predicate; the framework cannot infer your date column.
Register an `IBackfillRecordHandler<TRecord>` using `AddBackfillRecordHandler<THandler,TRecord>()`:

- `ExistsAsync(record, token)` returns true only when the target already has durable coverage.
- `InsertIfMissingAsync(record, token)` atomically returns `Applied` or `AlreadyCovered`.
- Optionally implement `IBatchBackfillRecordHandler<TRecord>.ExistsBatchAsync(records, token)` to
  check a batch in one provider call. Return exactly one Boolean per input, in input order, including duplicates.

An existence check is an optimization. CDC can insert or update between that check and the write.
The final insert must use an atomic provider operation, a unique target identity, and appropriate
transaction/locking semantics. It must never overwrite a row created by CDC. Retain a durable deletion
marker when CDC deletes a row so stale backfill cannot recreate it. Treat the marker as existing coverage.
The framework orders callbacks and checkpoints; the consumer owns these target-write guarantees.

Covered records and `AlreadyCovered` outcomes advance progress. A fully covered page does not end the
scan. Existence errors, invalid batch responses, cancellation, failed inserts, and unsuccessful dispatched
commands must fail the attempt before progress passes that record. Replay starts from the last durable
page boundary, so successful earlier inserts can be seen again. Translate a failed dispatch result into
an exception; a returned result is not automatically interpreted by the framework.

Use the SQL schema migration shipped with `Excalibur.Data.DataProcessing` before upgrading the task
queue readers. Window metadata persists with the task and is reread when it is claimed. A backfill task
cannot silently fall back to a processor that only implements the ordinary processing contract. Reusing
the operation ID and record type while the task is present is idempotent; after a completed task is removed,
reenqueue can scan again, so target coverage must remain durable. See `samples/10-aot/CdcBackfillCutover`
for the SQL/provider and native execution example.

### Reusable SQL Server target helper

`Excalibur.Data.SqlServer` provides `SqlServerBackfillStore<TRecord>` for consumers whose live rows
and tombstones share one target table. It implements the SQL coverage and atomic write operations;
your handler supplies explicit column mappings and adapts the result to the processing contract.
There is no reflection-based mapping or dependency from the provider package on DataProcessing.
The helper requires SQL Server 2016 or later for its startup catalog checks.

Create the target schema explicitly. Every identity component, including tenant identity, belongs
in one unfiltered unique key. The tombstone flag is outside that key:

```sql
CREATE TABLE dbo.CustomerImportTarget
(
    TenantId uniqueidentifier NOT NULL,
    Id bigint NOT NULL,
    Name nvarchar(200) NULL,
    IsDeleted bit NOT NULL,
    CONSTRAINT PK_CustomerImportTarget PRIMARY KEY (TenantId, Id)
);
```

Prepare the helper before starting workers. `CreateAsync` validates the table and index metadata,
then freezes the SQL/mapping configuration. Keep the schema compatible for the lifetime of that
instance; recreate it after a schema migration. The factory transfers ownership of a fresh, closed
connection to each operation.

```csharp
using Excalibur.Data.SqlServer;
using Excalibur.Dispatch;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using System.Data;

public static class ImportRegistration
{
    public static async Task RegisterAsync(IServiceCollection services, string connectionString, CancellationToken cancellationToken)
    {
        var target = await SqlServerBackfillStore<CustomerImport>.CreateAsync(
            () => new SqlConnection(connectionString),
            new SqlServerBackfillOptions<CustomerImport>(
                schemaName: "dbo",
                tableName: "CustomerImportTarget",
                tombstoneColumnName: "IsDeleted",
                keyColumns:
                [
                    new("TenantId", SqlDbType.UniqueIdentifier, row => row.TenantId),
                    new("Id", SqlDbType.BigInt, row => row.Id),
                ],
                valueColumns:
                [
                    new("Name", SqlDbType.NVarChar, row => row.Name, size: 200),
                ]),
            cancellationToken);

        services.AddSingleton(target);
        services.AddBackfillRecordHandler<CustomerBackfillHandler, CustomerImport>();
    }
}
```

The adapter retains consumer control over which destination determines coverage:

```csharp
using Excalibur.Data.DataProcessing;
using Excalibur.Data.SqlServer;

public sealed record CustomerImport(Guid TenantId, long Id, string? Name);

public sealed class CustomerBackfillHandler(SqlServerBackfillStore<CustomerImport> target)
    : IBatchBackfillRecordHandler<CustomerImport>
{
    public Task<bool> ExistsAsync(CustomerImport row, CancellationToken token) =>
        target.ExistsAsync(row, token);

    public Task<IReadOnlyList<bool>> ExistsBatchAsync(
        IReadOnlyList<CustomerImport> rows, CancellationToken token) =>
        target.ExistsBatchAsync(rows, token);

    public async Task<BackfillInsertResult> InsertIfMissingAsync(
        CustomerImport row, CancellationToken token) =>
        await target.TryInsertIfMissingAsync(row, token).ConfigureAwait(false)
            ? BackfillInsertResult.Applied
            : BackfillInsertResult.AlreadyCovered;
}
```

`ExistsBatchAsync` preserves input order and duplicates, splitting large batches within the SQL
parameter budget. Both live rows and tombstones return true. Equality is the target index's SQL
equality, including its collation and trailing-space rules; it is not a .NET string comparer.
Use a schema identity appropriate to your tenants, such as the GUID tenant key above. Key mappings
support exact CLR values for GUID, Boolean, byte, Int16, Int32, Int64, bounded Unicode strings, and
bounded binary keys. Null keys, unsupported conversions, and values exceeding their configured
length are rejected before SQL, so parameter binding cannot silently change an identity.

For an ordered CDC delete, call `await target.MarkDeletedAsync(keyRecord, token)`. It updates an
existing row's flag or inserts a key-only tombstone if the row is absent. Other payload columns must
therefore be nullable, defaulted, or database-generated. The helper retains existing payload values;
payload erasure is a separate application decision. Keep tombstones until historical records and
retries can no longer arrive. Physical deletion reopens the possibility of resurrection.

Every write owns a local transaction and returns success only after commit. Ambient transactions
are rejected. Exceptions, deadlocks, and cancellation propagate; cancellation around commit can
leave the outcome unknown. Retrying a missing-only insert is safe. CDC updates and deletes still
need per-key source ordering, including completion or reconciliation of an uncertain delete before
a later update advances. The helper does not order CDC events or provide a general upsert API.

Startup validation rejects enabled DML triggers and unique indexes with `IGNORE_DUP_KEY`, because
either can suppress or undo a requested write while reporting SQL success. It also requires the
complete non-null unique identity, a non-null `bit` tombstone, compatible column types, and a valid
key-only tombstone insert. Treat a startup rejection as a schema/configuration mismatch; it is not
an indication that the row already exists.

See `samples/09-advanced/cdc/SqlServerBackfill` for a standalone consumer and
`samples/10-aot/CdcBackfillCutover` for the real-provider and native acceptance scenarios.



## Regular and bulk projection waits

Use `DataProcessor<TRecord>` when handlers need projections updated by their own writes or earlier
records. For backfills without that dependency, derive from `BulkDataProcessor<TRecord>` instead.
Both process handlers sequentially and await the same durable cursor checkpoints. Bulk processing
defers inline projection waits; it does not make record handling parallel or reduce checkpoint durability.

The constructor and `FetchBatchAsync` contract are unchanged. Explicit registration remains:

```csharp
services.AddDataProcessing(builder => builder
    .AddProcessor<MyBulkProcessor>()
    .AddRecordHandler<MyRecordHandler, MyRecord>());
// Register the actual IProjectionProcessor and subscriptions used by this application as well.
```

The bulk path requires `IProjectionProcessor` before the first record. It suppresses inline waits
during record processing and calls `ProcessPendingAsync` once after successful records and checkpoints.
Normal processors require no projection processor. Do not use bulk mode for read-after-write projection
dependencies within the run.

Handler or checkpoint failure skips catch-up. Catch-up exceptions or cancellation fail the run;
committed events and durable cursor checkpoints remain intact. Restart may replay the last page,
so handlers must remain idempotent. Other non-caught-up results are warnings and allow the record task
to complete. Successful record processing therefore does not promise fresh projections. A caught-up
result covers the configured subscription's captured target, not unrelated projections or future writes.

The final catch-up and scope cleanup are owned by the run: disposal cancels and joins them. The
orchestrator's stall and total deadlines still apply, without synthetic checkpoint progress during
catch-up. Account for catch-up duration when choosing the stall timeout.

If migrating an application-owned bulk wrapper, remove its extra `RunAsync`/`ProcessPendingAsync`
wrapper and inherit the framework base directly to avoid two final catch-up calls. The native sample
`samples/10-aot/Excalibur.Dispatch.Aot.Sample/DataProcessingSmoke.cs` demonstrates registration and
checks ordering, checkpoints, suppression and final catch-up with an explicitly fake projection
processor; applications must register their real processor. This is a correctness sample, not a
production throughput measurement.

For a runnable comparison using real repository saves and persisted inline projections, see
`samples/09-advanced/persistence-patterns/BulkDataProcessing`. It asserts projection execution order in both
modes with in-memory stores. The standalone `samples/10-aot/BulkDataProcessing` contains the separate
native contract probe; its recorded publish attempts remain blocked. See its README for the separate
broader native execution evidence and publish-gate limitations. Neither sample claims crash-durable SQL verification or measured throughput.

## Before You Start



- **.NET 10.0**

- Install the required package:

  ```bash

  dotnet add package Excalibur.Data.DataProcessing

  ```

- A SQL database for orchestration tables (task requests, progress tracking)

- Familiarity with [dependency injection](../core-concepts/dependency-injection.md) and [IOptions pattern](../configuration/index.md)



## Architecture



```mermaid

flowchart LR

    subgraph Orchestration

        DM[DataOrchestrationManager]

        DB[(Orchestration DB)]

        DM --> DB

    end



    subgraph Pipeline

        DP["DataProcessor‹TRecord›"]

        Q["Channel‹TRecord›"]

        RH["IRecordHandler‹TRecord›"]

        DP -- produces --> Q

        Q -- consumes --> RH

    end



    DM --> DP

```



The `DataOrchestrationManager` tracks data task requests in a SQL table. Each `DataProcessor<TRecord>` runs a producer-consumer loop: the producer fetches batches from the source database and writes to an in-memory `Channel<TRecord>`, while the consumer reads from the channel and delegates to `IRecordHandler<TRecord>` implementations.



## Quick Start



### 1. Define a record type



```csharp

public record CustomerRecord(int Id, string Name, string Email);

```



### 2. Implement a data processor



```csharp

using System.Data;
public class CustomerProcessor : DataProcessor<CustomerRecord>

{

    private readonly Func<IDbConnection> _connectionFactory;



    public CustomerProcessor(

        [FromKeyedServices("customers")] Func<IDbConnection> connectionFactory,

        IHostApplicationLifetime appLifetime,

        IOptions<DataProcessingOptions> configuration,

        IServiceProvider serviceProvider,

        ILogger<CustomerProcessor> logger)

        : base(appLifetime, configuration, serviceProvider, logger)

    {

        _connectionFactory = connectionFactory;

    }



    public override async Task<CursorFetchResult<CustomerRecord>> FetchBatchAsync(

        string? cursor, int batchSize, CancellationToken cancellationToken)

    {

        using var connection = _connectionFactory();

        return await connection.Ready().ResolveAsync(

            new SelectCustomerBatch(cursor, batchSize, cancellationToken));

    }

}

```



### 3. Implement a record handler



```csharp

public class CustomerMigrationHandler : IRecordHandler<CustomerRecord>

{

    private readonly ILogger<CustomerMigrationHandler> _logger;



    public CustomerMigrationHandler(ILogger<CustomerMigrationHandler> logger)

    {

        _logger = logger;

    }



    public async Task ProcessAsync(CustomerRecord record, CancellationToken cancellationToken)

    {

        _logger.LogInformation("Processing customer {Id}: {Name}", record.Id, record.Name);

        // Transform, validate, write to target database, etc.

        await Task.CompletedTask;

    }

}

```



### 4. Register services



```csharp

// AOT-safe explicit registration (recommended)

builder.Services.AddDataProcessor<CustomerProcessor>(

    builder.Configuration, "DataProcessing");

builder.Services.AddRecordHandler<CustomerMigrationHandler, CustomerRecord>();



// Register the source database connection factory

builder.Services.AddKeyedSingleton<Func<IDbConnection>>(

    "customers",

    (_, _) => () => new SqlConnection(customersConnectionString));

```



## DI Registration



### Assembly Scanning (Reflection-Based)



Discovers all `IDataProcessor` and `IRecordHandler<T>` implementations via assembly scanning. Registers the orchestration connection factory as a keyed singleton.



```csharp

builder.Services.AddDataProcessing(

    () => new SqlConnection(orchestrationConnectionString),

    builder.Configuration,

    "DataProcessing",

    typeof(Program).Assembly);

```



:::warning AOT Compatibility



`AddDataProcessing` uses reflection-based assembly scanning and is annotated with `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. For AOT-safe deployments, use the explicit generic overloads below.

:::



### AOT-Safe Explicit Registration



Register individual processors and handlers without assembly scanning:



```csharp

// Bare registration (no configuration)

builder.Services.AddDataProcessor<CustomerProcessor>();

builder.Services.AddRecordHandler<CustomerMigrationHandler, CustomerRecord>();



// With inline configuration object

builder.Services.AddDataProcessor<CustomerProcessor>(new DataProcessingOptions

{

    QueueSize = 128,

    ProducerBatchSize = 50,

    ConsumerBatchSize = 20

});



// With IConfiguration binding (recommended for production)

builder.Services.AddDataProcessor<CustomerProcessor>(

    builder.Configuration, "DataProcessing");

builder.Services.AddRecordHandler<CustomerMigrationHandler, CustomerRecord>(

    builder.Configuration, "DataProcessing");

```



### Registration API Reference



| Method | Configuration | Validation |

|--------|--------------|------------|

| `AddDataProcessor<T>()` | None | None |

| `AddDataProcessor<T>(DataProcessingOptions)` | Inline object | `ValidateDataAnnotations` + `ValidateOnStart` + cross-property |

| `AddDataProcessor<T>(IConfiguration, string)` | Bind from section | `ValidateDataAnnotations` + `ValidateOnStart` |

| `AddRecordHandler<T,R>()` | None | None |

| `AddRecordHandler<T,R>(DataProcessingOptions)` | Inline object | `ValidateDataAnnotations` + `ValidateOnStart` + cross-property |

| `AddRecordHandler<T,R>(IConfiguration, string)` | Bind from section | `ValidateDataAnnotations` + `ValidateOnStart` |

| `AddDataProcessing(Func, IConfig, string, Assembly[])` | Assembly scanning + bind | `ValidateDataAnnotations` + `ValidateOnStart` |

| `EnableDataProcessingBackgroundService(Action?)` | Optional configure action | `ValidateDataAnnotations` + `ValidateOnStart` + cross-property |

| `EnableDataProcessingBackgroundService(IConfiguration, string)` | Bind from section | `ValidateDataAnnotations` + `ValidateOnStart` + cross-property |



## Configuration



### DataProcessingOptions



| Property | Type | Default | Description |

|----------|------|---------|-------------|

| `SchemaName` | `string` | `"DataProcessor"` | SQL schema for the orchestration table |

| `TableName` | `string` | `"DataTaskRequests"` | SQL table name for orchestration task records |

| `QualifiedTableName` | `string` | (computed) | Read-only `[SchemaName].[TableName]` with bracket-escaping |

| `QueueSize` | `int` | 5000 | In-memory channel capacity between producer and consumer |

| `ProducerBatchSize` | `int` | 100 | Records fetched per producer iteration |

| `ConsumerBatchSize` | `int` | 10 | Records dequeued per consumer iteration; handling and durable accounting remain sequential |

| `MaxAttempts` | `int` | 3 | Maximum retry attempts per data task |

| `ProcessingStallTimeout` | `TimeSpan` | `00:01:00` | How long a task may make NO PROGRESS before it is cancelled. Restarted on every checkpointed record. |
| `ProcessingTotalTimeout` | `TimeSpan?` | `null` | Optional absolute cap on one task, regardless of progress. |



All numeric properties require values > 0 (enforced by `[Range(1, int.MaxValue)]`).



### appsettings.json



```json

{

  "DataProcessing": {

    "SchemaName": "DataProcessor",

    "TableName": "DataTaskRequests",

    "QueueSize": 128,

    "ProducerBatchSize": 50,

    "ConsumerBatchSize": 20,

    "MaxAttempts": 3,

    "ProcessingStallTimeout": "00:01:00"

  }

}

```



### Cross-Property Validation



An `IValidateOptions<DataProcessingOptions>` validator enforces inter-property constraints at startup:



| Rule | Constraint |

|------|-----------|

| `ProducerBatchSize` must not exceed `QueueSize` | Prevents the producer from overwhelming the channel |

| `ConsumerBatchSize` must not exceed `QueueSize` | Prevents impossible dequeue sizes |

| `ProcessingStallTimeout` must be 1 second to 1 hour | Bounds the stall budget |
| `ProcessingTotalTimeout` must not be below `ProcessingStallTimeout` | Configuration validation requires the total cap to be at least the stall budget |



If any constraint fails, the application throws `OptionsValidationException` at startup (fail-fast).



## Database Setup



The data processing system requires one table in your SQL Server database. Create the schema and table before starting the application:



```sql

-- Create the schema (if it doesn't exist)

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'DataProcessor')

BEGIN

    EXEC('CREATE SCHEMA [DataProcessor]');

END

GO



-- Create the data task requests table

IF NOT EXISTS (SELECT 1 FROM sys.objects

    WHERE object_id = OBJECT_ID(N'[DataProcessor].[DataTaskRequests]') AND type = N'U')

BEGIN

    CREATE TABLE [DataProcessor].[DataTaskRequests]

    (

        [DataTaskId]      UNIQUEIDENTIFIER  NOT NULL,

        [CreatedAt]       DATETIMEOFFSET    NOT NULL,

        [RecordType]      NVARCHAR(256)     NOT NULL,

        [Attempts]        INT               NOT NULL DEFAULT 0,

        [MaxAttempts]     INT               NOT NULL DEFAULT 3,

        [CompletedCount]  BIGINT            NOT NULL DEFAULT 0,

        [FetchCursor]     NVARCHAR(512)     NULL,

        [ProcessedCursor] NVARCHAR(512)     NULL,



        CONSTRAINT [PK_DataTaskRequests] PRIMARY KEY CLUSTERED ([DataTaskId])

    );



    -- Covering index for the polling query (SELECT ... WHERE Attempts < MaxAttempts ORDER BY CreatedAt)

    CREATE NONCLUSTERED INDEX [IX_DataTaskRequests_Pending]

        ON [DataProcessor].[DataTaskRequests] ([CreatedAt])

        INCLUDE ([DataTaskId], [RecordType], [Attempts], [MaxAttempts],

                 [CompletedCount], [FetchCursor], [ProcessedCursor]);

END

GO

```



If you customize `SchemaName` or `TableName` in `DataProcessingOptions`, update the script accordingly. A complete setup script is included in the [DataProcessingBackgroundService sample](https://github.com/nickniverson/Excalibur.Dispatch/tree/main/samples/09-advanced/deployment/DataProcessingBackgroundService/setup-database.sql).



## Orchestration Connection



The `AddDataProcessing` method registers the orchestration database connection factory as a **keyed singleton** under `DataProcessingKeys.OrchestrationConnection`. This connection is used by `DataOrchestrationManager` to manage data task records.



```csharp

using System.Data;
// Resolve explicitly in your own services

public class MyService(

    [FromKeyedServices(DataProcessingKeys.OrchestrationConnection)]

    Func<IDbConnection> orchestrationFactory)

{

    // orchestrationFactory creates connections to the orchestration database

}

```



The key value is `"Excalibur.DataProcessing.Orchestration"`.



## Multi-Database



When processors need different source databases, use keyed services (introduced in .NET 8, stable in .NET 10):



```csharp

var orchestrationDb = builder.Configuration.GetConnectionString("Orchestration");

var customersDb = builder.Configuration.GetConnectionString("CustomersDb");

var inventoryDb = builder.Configuration.GetConnectionString("InventoryDb");



// Orchestration database (registered as keyed singleton automatically)

builder.Services.AddDataProcessing(

    () => new SqlConnection(orchestrationDb),

    builder.Configuration,

    "DataProcessing",

    typeof(Program).Assembly);



// Source database factories for individual processors

builder.Services.AddKeyedSingleton<Func<IDbConnection>>(

    "customers",

    (_, _) => () => new SqlConnection(customersDb));



builder.Services.AddKeyedSingleton<Func<IDbConnection>>(

    "inventory",

    (_, _) => () => new SqlConnection(inventoryDb));

```



Each processor injects its keyed factory:



```csharp

using System.Data;
public class CustomerProcessor : DataProcessor<CustomerRecord>

{

    private readonly Func<IDbConnection> _connectionFactory;



    public CustomerProcessor(

        [FromKeyedServices("customers")] Func<IDbConnection> connectionFactory,

        IHostApplicationLifetime appLifetime,

        IOptions<DataProcessingOptions> configuration,

        IServiceProvider serviceProvider,

        ILogger<CustomerProcessor> logger)

        : base(appLifetime, configuration, serviceProvider, logger)

    {

        _connectionFactory = connectionFactory;

    }



    public override async Task<CursorFetchResult<CustomerRecord>> FetchBatchAsync(

        string? cursor, int batchSize, CancellationToken cancellationToken)

    {

        using var connection = _connectionFactory();

        return await connection.Ready().ResolveAsync(

            new SelectCustomerBatch(cursor, batchSize, cancellationToken));

    }

}

```



See [Multi-Database Support](../data-providers/multi-database.md#data-processing-multi-database) for full details including configuration examples.



## Key Abstractions



### IDataProcessor



The core processing interface. Implementations run the producer-consumer pipeline.



```csharp

public interface IDataProcessor : IAsyncDisposable

{

    Task<long> RunAsync(

        long completedCount,

        string? processedCursor,

        UpdateCompletedCount updateCompletedCount,

        CancellationToken cancellationToken);

}

```



### DataProcessor\<TRecord\>



Abstract base class providing the producer-consumer pipeline. You implement `FetchBatchAsync` to supply records:



```csharp ignore

public abstract class DataProcessor<TRecord> : IDataProcessor, IRecordFetcher<TRecord>

{

    // You implement this:

    public abstract Task<CursorFetchResult<TRecord>> FetchBatchAsync(

        string? cursor, int batchSize, CancellationToken cancellationToken);

}

```



The base class handles:

- Channel-based producer-consumer coordination

- Batch sizing (configurable via `DataProcessingOptions`): `ConsumerBatchSize` controls dequeue grouping, not parallel record handling or checkpoint coalescing

- Cursor-based progress tracking (via `UpdateCompletedCount` delegate with opaque cursor tokens)

- Crash-safe resume (on restart, fetch cursor resets to last durable `ProcessedCursor`)

- Graceful shutdown on application stop

- Logging via `[LoggerMessage]` source generation



### IRecordFetcher\<TRecord\>



Defines cursor-based batch fetching. `DataProcessor<TRecord>` implements this interface — you provide the implementation via `FetchBatchAsync`:



```csharp

public interface IRecordFetcher<TRecord>

{

    Task<CursorFetchResult<TRecord>> FetchBatchAsync(

        string? cursor, int batchSize, CancellationToken cancellationToken);

}

```



The `cursor` parameter is an opaque token produced by the previous call's `NextCursor`. Pass `null` to start from the beginning. Your implementation defines the cursor format (e.g., a primary key, timestamp, or composite value).



### CursorFetchResult\<TRecord\>



Returned by `FetchBatchAsync` to carry a page of records and the cursor to the next page:



```csharp

public sealed record CursorFetchResult<TRecord>(

    IReadOnlyList<TRecord> Records,

    string? NextCursor);

```



- **`Records`** — the records in this page.

- **`NextCursor`** — an opaque cursor pointing to the start of the next page, or `null` if there are no more pages. An empty `Records` collection with a non-null cursor is valid (the page was empty but more data may follow).



### UpdateCompletedCount



Delegate used by the orchestration layer to checkpoint progress:



```csharp

public delegate Task UpdateCompletedCount(

    long complete, string? processedCursor, CancellationToken cancellationToken);

```



- **`complete`** — the running total of processed records.

- **`processedCursor`** — the cursor of the last fully processed page boundary, or `null` for per-record count-only checkpoints (the SQL layer uses `COALESCE` to preserve the existing cursor when `null` is passed).



### IRecordHandler\<TRecord\>



Processes individual records from the consumer side of the channel:



```csharp

public interface IRecordHandler<in TRecord>

{

    Task ProcessAsync(TRecord record, CancellationToken cancellationToken);

}

```



## Best Practices



| Practice | Recommendation |

|----------|----------------|

| Registration | Use AOT-safe `AddDataProcessor<T>` for production; assembly scanning for prototyping |

| Configuration | Use `IConfiguration` binding with `ValidateOnStart` for fail-fast startup |

| Connection management | Use `Func<IDbConnection>` factories with keyed services for multi-database |

| Batch sizes | Set `ProducerBatchSize` and `ConsumerBatchSize` at or below `QueueSize` (validated at startup) |

| Timeouts | `ProcessingStallTimeout` restarts after durable record progress. Choose an interval that accommodates the entire gap between durable progress updates, including handler plus checkpoint time; that combined gap can exceed the default 60s and trigger cancellation. Batch size alone does not exhaust this budget. Leave `ProcessingTotalTimeout` unset unless you need an absolute cap. |

| Error handling | Orchestration DB calls are automatically retried when `Excalibur.Data.SqlServer` is registered; implement domain-level retry in `IRecordHandler<T>.ProcessAsync`; `MaxAttempts` controls task-level retries |



## Background Processing



Instead of scheduling data processing via Quartz jobs, you can use the built-in `BackgroundService` that polls for pending data tasks on a configurable interval.



### Enable Background Service



```csharp

// Enable with defaults (5s polling interval)

builder.Services.EnableDataProcessingBackgroundService();



// Enable with custom options via delegate

builder.Services.EnableDataProcessingBackgroundService(options =>

{

    options.PollingInterval = TimeSpan.FromSeconds(10);

    options.DrainTimeoutSeconds = 60;

    options.UnhealthyThreshold = 5;

});



// Or bind from appsettings.json section (AOT-safe)

builder.Services.EnableDataProcessingBackgroundService(

    builder.Configuration, "DataProcessingService");

```



The hosted service calls `IDataOrchestrationManager.ProcessDataTasksAsync()` on each polling cycle. It works with both the assembly-scanning registration path (`AddDataProcessing`) and the AOT-safe explicit registration path (`AddDataProcessor<T>`).



:::info Two Separate Options Classes



Configuration is split into two concerns:



- **`DataProcessingOptions`** -- pipeline tuning: `SchemaName`, `TableName`, `QueueSize`, `ProducerBatchSize`, `ConsumerBatchSize`, `MaxAttempts`

- **`DataProcessingHostedServiceOptions`** -- polling lifecycle: `PollingInterval`, `Enabled`, `DrainTimeoutSeconds`, `UnhealthyThreshold`



```csharp

// Pipeline tuning (queue sizes, batching, table config)

builder.Services.AddDataProcessor<OrderDataProcessor>(new DataProcessingOptions

{

    SchemaName = "DataProcessor",

    TableName = "DataTaskRequests",

    QueueSize = 500,

    ProducerBatchSize = 50,

    ConsumerBatchSize = 10,

    MaxAttempts = 3,

});

builder.Services.AddRecordHandler<OrderRecordHandler, OrderRecord>();



// Or bind pipeline options from appsettings.json:

// builder.Services.AddDataProcessor<OrderDataProcessor>(

//     builder.Configuration, "DataProcessing");



// Polling/lifecycle tuning (separate concern) -- delegate

builder.Services.EnableDataProcessingBackgroundService(options =>

{

    options.PollingInterval = TimeSpan.FromSeconds(10);

    options.DrainTimeoutSeconds = 60;

});



// Or bind polling/lifecycle from appsettings.json:

// builder.Services.EnableDataProcessingBackgroundService(

//     builder.Configuration, "DataProcessingService");

```



Both can also be configured entirely via `appsettings.json`:



```json

{

  "DataProcessing": {

    "SchemaName": "DataProcessor",

    "TableName": "DataTaskRequests",

    "QueueSize": 500,

    "ProducerBatchSize": 50,

    "ConsumerBatchSize": 10,

    "MaxAttempts": 3

  },

  "DataProcessingService": {

    "PollingInterval": "00:00:10",

    "Enabled": true,

    "DrainTimeoutSeconds": 60,

    "UnhealthyThreshold": 5

  }

}

```



:::



### DataProcessingHostedServiceOptions



| Property | Type | Default | Description |

|----------|------|---------|-------------|

| `PollingInterval` | `TimeSpan` | 5 seconds | Interval between polling cycles |

| `Enabled` | `bool` | `true` | Whether the background processor is active |

| `DrainTimeoutSeconds` | `int` | 30 | Seconds to wait for in-flight processing during shutdown |

| `UnhealthyThreshold` | `int` | 3 | Consecutive errors before the service is considered unhealthy |



:::tip Computed Property



`DrainTimeout` is a read-only `TimeSpan` computed from `DrainTimeoutSeconds`. Use `DrainTimeoutSeconds` in configuration.

:::



### Cross-Property Validation



An `IValidateOptions<DataProcessingHostedServiceOptions>` validator enforces at startup:



| Rule | Constraint |

|------|-----------|

| `PollingInterval` must be positive | Prevents zero or negative polling |

| `DrainTimeout` must exceed `PollingInterval` | Ensures the drain window covers at least one full cycle |

| `UnhealthyThreshold` must be >= 1 | At least one error before marking unhealthy |



### Health Checks



The data processing subsystem integrates with ASP.NET Core health checks via a 3-tier model:



| Status | Condition |

|--------|-----------|

| **Healthy** | Service is running and processing within normal intervals |

| **Degraded** | No activity for longer than `DegradedInactivityTimeout` (default 5 minutes) |

| **Unhealthy** | Service stopped, or no activity for longer than `UnhealthyInactivityTimeout` (default 10 minutes) |



Register the health check:



```csharp

using Microsoft.Extensions.Diagnostics.HealthChecks;
builder.Services.AddHealthChecks()

    .AddDataProcessingHealthCheck();



// Or with custom options:

builder.Services.AddHealthChecks()

    .AddDataProcessingHealthCheck(

        name: "data_processing",

        failureStatus: HealthStatus.Degraded,

        tags: new[] { "ready" });



// Configure inactivity thresholds:

builder.Services.Configure<DataProcessingHealthCheckOptions>(options =>

{

    options.DegradedInactivityTimeout = TimeSpan.FromMinutes(3);

    options.UnhealthyInactivityTimeout = TimeSpan.FromMinutes(8);

});

```



The health check reports diagnostic data including `IsRunning`, `TotalProcessed`, `TotalFailed`, `TotalCycles`, `LastActivityTime`, and `InactivitySeconds`.



:::tip Internal Tracking



The hosted service also tracks basic health state internally (`IsHealthy`, `ConsecutiveErrors`, `LastSuccessfulProcessing`) and marks itself unhealthy after `UnhealthyThreshold` consecutive errors. The `IHealthCheck` integration is the recommended approach for production monitoring.

:::



### Resilience



When `Excalibur.Data.SqlServer` (or another provider that registers `IDataAccessPolicyFactory`) is present, all orchestration database operations are automatically wrapped in a comprehensive resilience policy:



- **Retry** — 3 attempts with exponential backoff and jitter for transient SQL failures (timeouts, deadlocks, connection resets, Azure SQL throttling)

- **Circuit breaker** — Opens after sustained failure (50% failure rate over 60 seconds, minimum 5 requests) and stays open for 30 seconds before allowing probe requests



This covers enqueue and discovery. Once a task is claimed, its checkpoints, failure updates, and deletion stay on the owning SQL session and do not transparently retry on a replacement connection.



When no `IDataAccessPolicyFactory` is registered (e.g., when using a non-SQL Server backend without a Polly provider), operations execute directly without retry or circuit breaker wrapping.



```csharp

// Resilience is automatic when SqlServer is registered:

builder.Services.AddExcaliburSqlServer(options =>

{

    options.ConnectionString = connectionString;

});



// IDataAccessPolicyFactory is now available — DataProcessing

// automatically discovers and uses it for all DB operations.

builder.Services.AddDataProcessing(dp =>

{

    dp.ConnectionFactory(() => new SqlConnection(connectionString))

      .AddProcessor<OrderProcessor>()

      .EnableBackgroundProcessing();

});

```



### Database Restore Survivability



The data processing pipeline is designed to survive database unavailability and data replacement (e.g., restoring from a production backup):



**During database unavailability (restore in progress):**

- Independent tasks continue after a task fails; the cycle then reports an `AggregateException`. Query failures also propagate.

- Failed deletion contributes to that failure without consuming another processing attempt. Attempt-update failures are logged; caller cancellation propagates immediately.

- The resilience policy (when registered) retries transient failures before surfacing errors

- The health check transitions to Degraded, then Unhealthy based on inactivity duration



**After data replacement (restored from backup):**

- **Stale task detection** - A zero-row checkpoint update stops the affected task. A restored row retaining the same identifier is not detected; independent tasks can continue.

- **Fail on the first failure** - Handler, missing-handler, and checkpoint failures abort the affected processor run. Later records cannot advance its cursor past a failed record; independent orchestration tasks can continue.

- **Idempotent re-processing** — Tasks that fail to be deleted after completion are re-selected on the next poll; processors should handle re-processing idempotently via the `completedCount` and `processedCursor` resume parameters



### Configuration via appsettings.json



```json

{

  "DataProcessingService": {

    "PollingInterval": "00:00:10",

    "Enabled": true,

    "DrainTimeoutSeconds": 60,

    "UnhealthyThreshold": 5

  }

}

```



```csharp

builder.Services.EnableDataProcessingBackgroundService(

    builder.Configuration, "DataProcessingService");

```



### Complete Example



```csharp

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")!;



// 1. Register orchestration, processor registry, connection, processor and handler.

builder.Services.AddDataProcessing(processing => processing

    .ConnectionFactory(() => new SqlConnection(connectionString))

    .BindConfiguration("DataProcessing")

    .AddProcessor<OrderDataProcessor>()

    .AddRecordHandler<OrderRecordHandler, OrderRecord>());



// 3. Enable background service (bind from appsettings.json)

builder.Services.EnableDataProcessingBackgroundService(

    builder.Configuration, "DataProcessingService");



// 4. Register health check (optional but recommended)

builder.Services.AddHealthChecks()

    .AddDataProcessingHealthCheck();



var app = builder.Build();

app.MapHealthChecks("/health");

app.Run();

```



### Quartz vs Background Service



| Aspect | Quartz Job | Background Service |

|--------|-----------|-------------------|

| Scheduling | Cron expressions, complex schedules | Fixed polling interval |

| Dependencies | Requires `Excalibur.Jobs` + Quartz.NET | Built-in, no extra packages |

| Concurrency control within a host | Job disallow concurrent execution | Single hosted service instance |

| Health monitoring | Via Quartz job listeners | Built-in `IHealthCheck` with Healthy/Degraded/Unhealthy tiers |

| Graceful shutdown | Quartz scheduler shutdown | `DrainTimeout` with linked cancellation |

| Best for | Complex schedules, multi-job orchestration | Simple polling, minimal dependencies |

These scheduling controls apply within a host. SQL task ownership uses the
database-scoped session claim described below. Consumer dequeue grouping does
not combine durable checkpoints or permit parallel record handling.



## See Also



- [Multi-Database Support](../data-providers/multi-database.md#data-processing-multi-database) -- Keyed service registration for multi-database processors

- [Configuration Overview](../configuration/index.md) -- IOptions pattern and ValidateOnStart

- [SQL Server Provider](../data-providers/sqlserver.md) -- SQL Server connection setup



## Recovery and Native AOT configuration



A processor instance runs once. Orchestration resolves a fresh scoped processor for the next attempt.

Both producer and consumer terminate before the run returns; disposal joins active work. Fetchers and

handlers must honor cancellation. An empty page with a non-null next cursor advances to that cursor.



Checkpoints persist counts per record and cursors at page boundaries. Restart can replay the unfinished

page, including already applied records. `CompletedCount` counts completed processing attempts; it is not

a count of distinct source records. Use stable record identities for idempotent effects.



Configuration overloads use the `IConfiguration` supplied by the caller. Immutable options are constructed

explicitly so Native AOT uses the same values as managed execution. Configuration sections compose in

registration order; later supplied keys win. The first supplied options object supplies base values, with

configuration sections applied over it. Reload creates new monitored options without mutating existing

instances. Invalid values fail validation rather than silently falling back to defaults.



After a database restore, a missing task row cancels that task at the next checkpoint. Rows restored with

the same identifiers and different cursors require operator reconciliation; existence checks cannot detect

that change of history. Tasks whose `Attempts` reached `MaxAttempts` remain excluded from polling. Repair

the underlying problem and deliberately requeue them; do not reset attempts continuously during an outage.

## Task ownership and recovery

The SQL Server orchestrator requires a factory that returns a new, closed connection. It claims each task with a database-scoped session application lock, rereads its eligibility, and retains the connection until processing and asynchronous scope cleanup finish. Competing workers skip owned tasks. Each checkpoint, failure update, and deletion verifies ownership on that session. Claim connections disable pooling so a lost grant or release response cannot strand an application lock in the pool; this adds one physical connection per claimed task, not per record.

A lost database session fences subsequent task-state writes. It cannot undo external handler effects already underway. Handlers must remain idempotent and tolerate replay and, after connection loss, overlapping external effects. All workers must use the ownership-aware implementation; older workers do not honor these locks. Drain tasks outside ambient transactions; enqueue may participate in a business transaction.

`ProcessingStallTimeout` bounds how long a claimed task may make NO PROGRESS, not how long it may take: it restarts every time the task durably accounts for a record, so a large batch does not fail merely for being large. The entire gap between durable progress updates, including handler plus checkpoint time, must fit the stall interval; either operation alone, or their combined duration, can trigger cancellation. A total wall-clock deadline cannot distinguish a wedged task from a healthy one with a lot to do — under one there is always a record count above which the task fails regardless of per-record speed. Set `ProcessingTotalTimeout` only if you need an absolute cap as well. Cancellation requests a stop, including scope cleanup. Cancellation is cooperative: a handler that ignores it can delay completion. The manager joins processing before releasing ownership. An observed timeout consumes a failed attempt; host cancellation does not. `Attempts` counts observed failures, not process crashes. `CompletedCount` counts successful processing attempts and may include replayed records, rather than distinct records.

Repeated failed hosted cycles degrade health and become unhealthy at `UnhealthyThreshold`; a successful cycle resets the failure streak. Exceeding shutdown drain time reports the service as stopped and unhealthy even if noncooperative work has not yet finished.

### Native AOT deployment boundary

The SQL task orchestration path uses explicit row mapping and has been exercised as a Linux Native AOT executable with Microsoft.Data.SqlClient 7.0.0 using SQL authentication. This does not certify every driver feature or authentication mode; the driver and Dapper still emit dependency trim/AOT warnings during publication.

Quartz 4.3.0 has been exercised with SQL Server persistence in the Native AOT sample, including the real `DataProcessingJob` and both Excalibur job adapters with reflection-based JSON disabled. Register job types explicitly, supply `SqlClientFactory.Instance`, and use source-generated JSON metadata for generic job contexts. See [jobs](./jobs.md) and `samples/10-aot/Excalibur.Dispatch.Aot.Sample`. The publish still reports dependency trimming warnings; this evidence covers those exercised paths, not every SQL authentication mode, CDC job, or Outbox serializer.
