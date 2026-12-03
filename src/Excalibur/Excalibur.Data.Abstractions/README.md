# Excalibur.Data.Abstractions

Data access abstractions for the Excalibur framework.

## Installation

```bash
dotnet add package Excalibur.Data.Abstractions
```

## Purpose

This package provides database-agnostic data access abstractions using the Data Request pattern. Use it when building data access layers with Dapper or raw ADO.NET while maintaining clean separation between domain and infrastructure concerns.

## Key Types

- `IDb` - Database abstraction interface
- `IDataRequest` / `IDataRequest<TConnection, TModel>` - Data request pattern
- `DataRequest<TModel>` - SQL data request base class
- `IUnitOfWork` - Unit of work pattern
- `ResourceException` - Resource operation exception
- `ConcurrencyException` - Optimistic concurrency exception
- `IQueryExecutor` - Query execution abstraction

## Quick Start

```csharp
using System.Data;

using Dapper;
// Define a data request
public class GetOrderById : DataRequest<Order>
{
    public string OrderId { get; }

    public GetOrderById(string orderId)
    {
        OrderId = orderId;
    }

    public override async Task<Order?> ExecuteAsync(
        IDbConnection connection,
        CancellationToken cancellationToken)
    {
        return await connection.QuerySingleOrDefaultAsync<Order>(
            "SELECT * FROM Orders WHERE Id = @OrderId",
            new { OrderId });
    }
}

// Execute via IDb
public class OrderRepository
{
    private readonly IDb _db;

    public OrderRepository(IDb db) => _db = db;

    // IDb owns the connection and its lifetime (Open/Close/Connection); the REQUEST owns its own
    // execution. So a single request runs itself against IDb.Connection -- there is no
    // IDb.ExecuteAsync, which keeps the request the only place its SQL lives.
    public Task<Order?> GetByIdAsync(string orderId, CancellationToken ct)
        => new GetOrderById(orderId).ExecuteAsync(_db.Connection, ct);
}
```

## Documentation

Full documentation: https://github.com/TrigintaFaces/Excalibur

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
