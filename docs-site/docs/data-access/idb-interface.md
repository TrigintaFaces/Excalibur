---
sidebar_position: 1
title: IDb Interface
description: Database connection abstraction with Dapper integration
---

# IDb Interface

The `IDb` interface provides a lightweight abstraction over database connections, supporting Dapper queries and request-owned explicit ADO execution. This approach keeps dependencies minimal while maintaining full control over SQL queries.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Data.Abstractions
  dotnet add package Excalibur.Data.SqlServer  # or your provider
  ```
- Familiarity with [Dapper](https://github.com/DapperLib/Dapper) and SQL

## Why Not Entity Framework?

Excalibur intentionally avoids Entity Framework Core:

| Concern | EF Core | IDb + Dapper |
|---------|---------|--------------|
| **Dependencies** | EF Core and selected provider dependencies | Dapper, selected provider and framework dependencies |
| **Tracking** | Tracking and no-tracking query modes | No EF-style entity change tracker |
| **Control** | LINQ query translation and SQL APIs | Explicit SQL |
| **Facilities** | Change tracking, migrations | Connection management and explicit queries |
| **AOT Support** | Depends on provider and query path | Depends on provider and query generation |

:::note Design Decision

This abstraction uses Dapper to keep SQL explicit and connection management separate from entity tracking. The table describes design choices, not measured performance rankings or fixed dependency counts. EF Core supports [tracking and no-tracking queries](https://learn.microsoft.com/en-us/ef/core/querying/tracking); compare equivalent result shapes, identity-resolution requirements and transaction behavior before drawing performance conclusions.
:::

`IDb` is a connection abstraction; it does not establish NativeAOT compatibility for the
queries executed through it. Standard Dapper uses reflection and runtime code generation.
For application-owned queries, [Dapper.AOT](https://aot.dapperlib.dev/gettingstarted.html)
provides an explicit build-time generation option with documented API limitations.
Enabling it in an application does not transform calls inside an already compiled provider
package. For fixed request-owned SQL, [protected ADO execution](./data-request.md#explicit-ado-execution)
provides explicit parameter binding and ordinal row projection without invoking Dapper's execution
path. Verify the chosen provider and query path with an actual NativeAOT executable.

## IDb Interface

The `IDb` interface is intentionally simple:

```csharp
using System.Data;

public interface IDb
{
    /// <summary>
    /// Gets the underlying database connection.
    /// </summary>
    IDbConnection Connection { get; }

    /// <summary>
    /// Opens the database connection.
    /// </summary>
    void Open();

    /// <summary>
    /// Closes the database connection.
    /// </summary>
    void Close();

    /// <summary>
    /// Opens the database connection asynchronously.
    /// Default implementation delegates to the synchronous Open() method.
    /// </summary>
    Task OpenAsync(CancellationToken cancellationToken) => /* default impl */;

    /// <summary>
    /// Closes the database connection asynchronously.
    /// Default implementation delegates to the synchronous Close() method.
    /// </summary>
    Task CloseAsync() => /* default impl */;
}
```

## Using IDb with Dapper

### Basic Queries

```csharp
using Dapper;
using Excalibur.Data;

public class OrderRepository
{
    private readonly IDb _db;

    public OrderRepository(IDb db) => _db = db;

    public async Task<Order?> GetByIdAsync(Guid orderId, CancellationToken ct)
    {
        const string sql = "SELECT * FROM Orders WHERE Id = @OrderId";

        return await _db.Connection.QuerySingleOrDefaultAsync<Order>(
            new CommandDefinition(sql, new { OrderId = orderId }, cancellationToken: ct));
    }

    public async Task<IEnumerable<Order>> GetByCustomerAsync(
        string customerId,
        CancellationToken ct)
    {
        const string sql = @"
            SELECT o.*, oi.*
            FROM Orders o
            LEFT JOIN OrderItems oi ON o.Id = oi.OrderId
            WHERE o.CustomerId = @CustomerId
            ORDER BY o.CreatedAt DESC";

        return await _db.Connection.QueryAsync<Order>(
            new CommandDefinition(sql, new { CustomerId = customerId }, cancellationToken: ct));
    }
}
```

### Insert Operations

```csharp
using Dapper;

public async Task<int> CreateAsync(Order order, CancellationToken ct)
{
    const string sql = @"
        INSERT INTO Orders (Id, CustomerId, TotalAmount, Status, CreatedAt)
        VALUES (@Id, @CustomerId, @TotalAmount, @Status, @CreatedAt)";

    return await _db.Connection.ExecuteAsync(
        new CommandDefinition(sql, order, cancellationToken: ct));
}
```

### Update Operations

```csharp
using Dapper;

public async Task<int> UpdateStatusAsync(
    Guid orderId,
    OrderStatus status,
    CancellationToken ct)
{
    const string sql = @"
        UPDATE Orders
        SET Status = @Status, UpdatedAt = @UpdatedAt
        WHERE Id = @OrderId";

    return await _db.Connection.ExecuteAsync(
        new CommandDefinition(
            sql,
            new { OrderId = orderId, Status = status, UpdatedAt = DateTimeOffset.UtcNow },
            cancellationToken: ct));
}
```

### Transaction Management

```csharp
using Dapper;

public async Task ProcessOrderAsync(Order order, CancellationToken ct)
{
    _db.Open();

    using var transaction = _db.Connection.BeginTransaction();

    try
    {
        // Insert order
        await _db.Connection.ExecuteAsync(
            new CommandDefinition(InsertOrderSql, order, transaction, cancellationToken: ct));

        // Insert order items
        foreach (var item in order.Items)
        {
            await _db.Connection.ExecuteAsync(
                new CommandDefinition(InsertItemSql, item, transaction, cancellationToken: ct));
        }

        // Commit transaction
        transaction.Commit();
    }
    catch
    {
        transaction.Rollback();
        throw;
    }
}
```

## IDataRequest Pattern

For encapsulated, reusable queries, use the `IDataRequest` pattern which combines query definition and execution:

```csharp
using Dapper;

public interface IDataRequest<in TConnection, TModel> : IDataRequest
{
    /// <summary>
    /// Gets the command definition for executing the request.
    /// </summary>
    CommandDefinition Command { get; }

    /// <summary>
    /// Gets the parameters associated with the request.
    /// </summary>
    DynamicParameters Parameters { get; }

    /// <summary>
    /// Gets the function responsible for resolving the result.
    /// </summary>
    Func<TConnection, Task<TModel>> ResolveAsync { get; }
}
```

### DataRequest Base Class (Recommended)

The simplest approach is to extend `DataRequest<TModel>`, which uses `IDbConnection` by default:

```csharp
using Excalibur.Data;
using Dapper;

public class CreateActivityGroupRequest : DataRequest<int>
{
    public CreateActivityGroupRequest(
        string? tenantId,
        string name,
        string activityName,
        CancellationToken cancellationToken)
    {
        const string CommandText = """
            INSERT INTO authz.ActivityGroup (
                TenantId,
                Name,
                ActivityName
            ) VALUES (
                @TenantId,
                @ActivityGroupName,
                @ActivityName
            );
            """;

        Command = CreateCommand(
            CommandText,
            parameters: new DynamicParameters(new
            {
                TenantId = tenantId,
                ActivityGroupName = name,
                ActivityName = activityName
            }),
            commandTimeout: DbTimeouts.RegularTimeoutSeconds,
            cancellationToken: cancellationToken);

        ResolveAsync = async connection =>
            await connection.ExecuteAsync(Command).ConfigureAwait(false);
    }
}
```

### Query Example

```csharp
using Dapper;
using Excalibur.Data;

public class GetOrdersByDateRangeRequest : DataRequest<IEnumerable<Order>>
{
    public GetOrdersByDateRangeRequest(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        OrderStatus? status,
        CancellationToken cancellationToken)
    {
        const string CommandText = """
            SELECT * FROM Orders
            WHERE CreatedAt >= @StartDate
              AND CreatedAt <= @EndDate
              AND (@Status IS NULL OR Status = @Status)
            ORDER BY CreatedAt DESC
            """;

        Command = CreateCommand(
            CommandText,
            parameters: new DynamicParameters(new
            {
                StartDate = startDate,
                EndDate = endDate,
                Status = status
            }),
            commandTimeout: DbTimeouts.RegularTimeoutSeconds,
            cancellationToken: cancellationToken);

        ResolveAsync = connection => connection.QueryAsync<Order>(Command);
    }
}
```

### DbTimeouts Constants

Use predefined timeout constants for consistency:

```csharp
public static class DbTimeouts
{
    public const int RegularTimeoutSeconds = 60;        // Standard operations
    public const int LongRunningTimeoutSeconds = 600;   // Batch operations (10 min)
    public const int ExtraLongRunningTimeoutSeconds = 1200;  // Heavy processing (20 min)
}
```

### Generic IDataRequest (Advanced)

For custom connection types, use the full generic interface:

```csharp
using System.Data;
using Dapper;
using Excalibur.Data;

public class GetOrdersByDateRangeRequest : IDataRequest<IDbConnection, IEnumerable<Order>>
{
    public string RequestId { get; } = Guid.NewGuid().ToString();
    public string RequestType => nameof(GetOrdersByDateRangeRequest);
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; init; }
    public IDictionary<string, object>? Metadata { get; init; }

    public DateTimeOffset StartDate { get; init; }
    public DateTimeOffset EndDate { get; init; }
    public OrderStatus? Status { get; init; }

    public CommandDefinition Command => new(
        @"SELECT * FROM Orders
          WHERE CreatedAt >= @StartDate
            AND CreatedAt <= @EndDate
            AND (@Status IS NULL OR Status = @Status)
          ORDER BY CreatedAt DESC",
        Parameters);

    public DynamicParameters Parameters
    {
        get
        {
            var p = new DynamicParameters();
            p.Add("StartDate", StartDate);
            p.Add("EndDate", EndDate);
            p.Add("Status", Status);
            return p;
        }
    }

    public Func<IDbConnection, Task<IEnumerable<Order>>> ResolveAsync =>
        conn => conn.QueryAsync<Order>(Command);
}
```

### Executing DataRequests

Use the `ResolveAsync` extension method on `IDbConnection` for clean execution with built-in error handling:

```csharp
using Excalibur.Data;

public class OrderQueryService
{
    private readonly IDb _db;

    public OrderQueryService(IDb db) => _db = db;

    public async Task<IEnumerable<Order>> GetOrdersAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        CancellationToken ct)
    {
        var request = new GetOrdersByDateRangeRequest(startDate, endDate, status: null, ct);

        // Application exceptions and cancellation propagate; infrastructure faults are wrapped.
        return await _db.Connection.ResolveAsync(request);
    }
}
```

The `ResolveAsync` extension method:

- Executes the request's resolver. The framework `Db` base readies its connection when `Connection` is accessed.
- Preserves application exceptions, including `ConcurrencyException`, unchanged.
- Propagates `OperationCanceledException` and its subtypes unchanged, preserving the request's token and canceled task status.
- Wraps other infrastructure failures, including timeouts, in `OperationFailedException` with the original cause as `InnerException`.

This overload has no separate caller cancellation token. Pass cancellation into the request's
`CommandDefinition`, and check your own token when distinguishing caller shutdown from an
independent operation cancellation. An infrastructure exception containing a cancellation
exception remains a fault; the resolver does not reinterpret its nested cause.

### Connection Extension Methods

```csharp
using System.Data;

public static class DbConnectionExtensions
{
    /// <summary>
    /// Executes a data request with consistent error handling.
    /// </summary>
    public static Task<TModel> ResolveAsync<TModel>(
        this IDbConnection connection,
        IDataRequest<IDbConnection, TModel> dataRequest);

    /// <summary>
    /// Ensures the connection is open and ready. Reopens broken connections.
    /// </summary>
    public static IDbConnection Ready(this IDbConnection connection);
}
```

### Manual Execution (Advanced)

For cases where you need more control:

```csharp
public async Task<IEnumerable<Order>> ExecuteManuallyAsync(
    GetOrdersByDateRangeRequest request,
    CancellationToken ct)
{
    _db.Open();
    try
    {
        // Direct invocation of the ResolveAsync delegate
        return await request.ResolveAsync(_db.Connection);
    }
    finally
    {
        _db.Close();
    }
}
```

## IDataRequestResolver (Lightweight Query Execution)

For simple scenarios like CQRS read-side queries, serverless functions, or ad-hoc reporting where you need to run a single query without standing up a full `IDb` or `IPersistenceProvider`, use `IDataRequestResolver<TConnection>`:

```csharp
using Dapper;

public interface IDataRequestResolver<TConnection>
{
    Task<TModel> QueryAsync<TModel>(
        IDataRequest<TConnection, TModel> request,
        CancellationToken cancellationToken);

    Task ExecuteAsync(
        IDataRequest<TConnection, int> request,
        CancellationToken cancellationToken);
}
```

Method naming follows the Dapper convention:
- **`QueryAsync`** — returns a result (SELECT, scalar)
- **`ExecuteAsync`** — performs a side effect (INSERT, UPDATE, DELETE)

The resolver handles connection lifecycle automatically: it creates, opens, and disposes a connection per call.

### SQL Server Registration

Install `Excalibur.Data.SqlServer` and register via DI:

```csharp
using Microsoft.Extensions.DependencyInjection;

// Register with a connection string
services.AddSqlDataRequestResolver("Server=.;Database=MyDb;Trusted_Connection=true");

// Or with a connection factory for advanced scenarios
services.AddSqlDataRequestResolver(() => new SqlConnection(connectionString));

// Keyed registration for multiple databases
services.AddSqlDataRequestResolver("reporting", reportingConnectionString);
services.AddSqlDataRequestResolver("operational", operationalConnectionString);
```

### Usage

```csharp
using Dapper;

public class OrderQueryService
{
    private readonly IDataRequestResolver<SqlConnection> _resolver;

    public OrderQueryService(IDataRequestResolver<SqlConnection> resolver)
        => _resolver = resolver;

    public Task<Order?> GetOrderAsync(Guid orderId, CancellationToken ct)
    {
        var request = new GetOrderByIdRequest(orderId, ct);
        return _resolver.QueryAsync(request, ct);
    }

    public Task<int> CreateOrderAsync(Order order, CancellationToken ct)
    {
        var request = new CreateOrderRequest(order, ct);
        return _resolver.QueryAsync(request, ct);
    }
}
```

### When to Use IDataRequestResolver vs IDb

| Scenario | Use |
|----------|-----|
| Single query, no transaction needed | `IDataRequestResolver` |
| Multiple queries in a transaction | `IDb` + `IUnitOfWork` |
| Full persistence with event sourcing | `IPersistenceProvider` |
| Serverless / Azure Functions | `IDataRequestResolver` (connection-per-call) |
| Background processing with connection pooling | `IDb` |

## Multi-Mapping (Joins)

Dapper's multi-mapping maps joined tables to related objects:

```csharp
using Dapper;

public async Task<IEnumerable<Order>> GetOrdersWithItemsAsync(CancellationToken ct)
{
    const string sql = @"
        SELECT o.*, oi.*
        FROM Orders o
        LEFT JOIN OrderItems oi ON o.Id = oi.OrderId
        ORDER BY o.CreatedAt DESC";

    var orderDictionary = new Dictionary<Guid, Order>();

    await _db.Connection.QueryAsync<Order, OrderItem, Order>(
        new CommandDefinition(sql, cancellationToken: ct),
        (order, item) =>
        {
            if (!orderDictionary.TryGetValue(order.Id, out var existingOrder))
            {
                existingOrder = order;
                existingOrder.Items = new List<OrderItem>();
                orderDictionary.Add(order.Id, existingOrder);
            }

            if (item != null)
            {
                existingOrder.Items.Add(item);
            }

            return existingOrder;
        },
        splitOn: "Id");

    return orderDictionary.Values;
}
```

## Stored Procedures

Execute stored procedures with Dapper:

```csharp
using Dapper;

using System.Data;
public async Task<OrderSummary> GetOrderSummaryAsync(
    Guid customerId,
    CancellationToken ct)
{
    return await _db.Connection.QuerySingleAsync<OrderSummary>(
        new CommandDefinition(
            "sp_GetCustomerOrderSummary",
            new { CustomerId = customerId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: ct));
}
```

## Bulk Operations

For bulk inserts:

```csharp
using Dapper;

public async Task BulkInsertOrdersAsync(
    IEnumerable<Order> orders,
    CancellationToken ct)
{
    const string sql = @"
        INSERT INTO Orders (Id, CustomerId, TotalAmount, Status, CreatedAt)
        VALUES (@Id, @CustomerId, @TotalAmount, @Status, @CreatedAt)";

    // Dapper handles IEnumerable automatically
    await _db.Connection.ExecuteAsync(
        new CommandDefinition(sql, orders, cancellationToken: ct));
}
```

## Best Practices

### Use CommandDefinition

Always use `CommandDefinition` for proper cancellation support:

```csharp
using Dapper;

// Good: Supports cancellation
await connection.QueryAsync<Order>(
    new CommandDefinition(sql, parameters, cancellationToken: ct));

// Avoid: No cancellation support
await connection.QueryAsync<Order>(sql, parameters);
```

### Parameterize Queries

Always use parameters to prevent SQL injection:

```csharp
using Dapper;

// Good: Parameterized
const string sql = "SELECT * FROM Orders WHERE CustomerId = @CustomerId";
await connection.QueryAsync<Order>(sql, new { CustomerId = customerId });

// NEVER: String concatenation
var sql = $"SELECT * FROM Orders WHERE CustomerId = '{customerId}'"; // SQL INJECTION!
```

### Connection Lifecycle

Let the DI container manage connection lifecycle:

```csharp
// Registration
services.AddScoped<IDb, SqlDb>(sp =>
    new SqlDb(new SqlConnection(configuration.GetConnectionString("Default"))));

// Usage - connection is scoped to request
public class OrderService
{
    private readonly IDb _db;

    public OrderService(IDb db) => _db = db;

    // IDb is disposed at end of request scope
}
```

### Handle Null Results

Check for null when expecting optional results:

```csharp
using Dapper;

public async Task<Order?> GetByIdAsync(Guid id, CancellationToken ct)
{
    var order = await _db.Connection.QuerySingleOrDefaultAsync<Order>(
        new CommandDefinition(sql, new { Id = id }, cancellationToken: ct));

    if (order is null)
    {
        // Handle not found - return null, throw, or return Result.Failed()
    }

    return order;
}
```

## Provider-Specific Implementations

| Package | Provider | IDb Implementation | Notes |
|---------|----------|-------------------|-------|
| `Excalibur.Data.SqlServer` | SQL Server | `SqlDb` | Uses `SqlConnection`, full Dapper integration |
| `Excalibur.Data.Postgres` | Postgres | Via `IDataRequestExecutor` | Uses `NpgsqlConnection`, executor pattern (`AddPostgresDataExecutors()`) |
| `Excalibur.Data.MongoDB` | MongoDB | N/A | Document-based, uses `IMongoCollection<T>` |
| `Excalibur.Data.CosmosDb` | Azure Cosmos DB | N/A | Document-based, uses `CosmosClient` |
| `Excalibur.Data.InMemory` | In-Memory | N/A | Testing only, uses in-memory storage |

### SQL Server Registration

```csharp
services.AddExcaliburSqlServices();  // Registers Dapper type handlers
services.AddScoped<IDb, SqlDb>(sp =>
    new SqlDb(new SqlConnection(configuration.GetConnectionString("SqlServer"))));
```

### Postgres Registration

Postgres uses the executor pattern instead of `IDb`:

```csharp
services.AddPostgresDataExecutors(() =>
    new NpgsqlConnection(configuration.GetConnectionString("Postgres")));

// Then inject IDataExecutor or IQueryExecutor
public class OrderService
{
    private readonly IQueryExecutor _queryExecutor;

    public OrderService(IQueryExecutor queryExecutor) => _queryExecutor = queryExecutor;
}
```

## Related Documentation

- [Data Access Overview](./) - Repository patterns
- [Event Sourcing](../event-sourcing/index.md) - Event-sourced aggregate persistence
- [Domain Modeling](../domain-modeling/index.md) - Aggregate design

## See Also

- [Data Access Overview](./index.md) — Repository patterns and data access abstractions for Excalibur applications
- [SQL Server Provider](../data-providers/sqlserver.md) — Enterprise SQL Server data provider with full Dapper integration
- [Postgres Provider](../data-providers/postgres.md) — Postgres data provider with executor pattern


