---
sidebar_position: 5
title: Materialized Views
description: Query-optimized read models for complex reporting and analytics
---

# Materialized Views

Materialized views are pre-computed, query-optimized read models that aggregate data from event streams. While [projections](projections.md) build read models in real-time as events occur, materialized views are **schedule-driven** and designed for complex queries, reporting, and analytics where staleness is acceptable.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.EventSourcing
  dotnet add package Excalibur.EventSourcing.SqlServer  # or your provider
  ```
- Familiarity with [projections](./projections.md) and [event stores](./event-store.md)

## Projections vs Materialized Views

| Aspect | Projections | Materialized Views |
|--------|-------------|-------------------|
| **Trigger** | Event-driven (real-time) | Schedule-driven (batched) |
| **Purpose** | General read models | Query-optimized analytics |
| **Staleness** | Near-zero | Configurable (seconds to hours) |
| **Complexity** | Single aggregate focus | Cross-aggregate aggregation |
| **Use case** | Order details, lists | Dashboards, reports, KPIs |

## When to Use Materialized Views

Use materialized views when:

- Queries aggregate data across multiple aggregates or event streams
- Data can tolerate staleness (dashboards, reports)
- Building the view is expensive (complex joins, aggregations)
- You need to leverage native database features (indexed views, aggregation pipelines)

## Architecture Overview

```mermaid
flowchart LR
    subgraph Sources["Event Sources"]
        ES[(Event Store)]
    end

    subgraph Framework["Excalibur Framework"]
        Proc[IMaterializedViewProcessor]
        Build[IMaterializedViewBuilder]
        Svc[MaterializedViewRefreshService]
    end

    subgraph Storage["View Storage"]
        Store[IMaterializedViewStore]
        SQL[(SQL Server)]
        PG[(PostgreSQL)]
        Mongo[(MongoDB)]
        Elastic[(Elasticsearch)]
    end

    subgraph Consumers["Query Consumers"]
        H[Query Handlers]
        D[Dashboards]
        R[Reports]
    end

    ES --> Proc
    Proc --> Build
    Build --> Store
    Store --> SQL & PG & Mongo & Elastic
    Svc -->|Scheduled Refresh| Proc
    Store --> Consumers
```

## Key Concepts

### How GetViewId Works

The `GetViewId` method extracts the **view instance identifier** from an event. It determines *which specific view instance* should be updated by a given event.

```csharp
string? GetViewId(IDomainEvent @event);
```

The method returns `string?`:

- **Returns a string** → The processor loads that view instance, applies the event, and saves it
- **Returns `null`** → The event is skipped—no view is updated

Combined with the ambient tenant and `ViewName`, this forms a unique key:
`(tenant, ViewName, ViewId)` → one view instance.

The tenant term is resolved from the ambient tenant context, never passed as an argument, so a caller
can neither widen a lookup by omitting it nor redirect one by naming another tenant. A single-tenant
host receives the framework default context and operates as the one canonical tenant, so nothing about
the calling code changes.

### Example: Order Summary View

```csharp
public class OrderSummaryViewBuilder : IMaterializedViewBuilder<OrderSummaryView>
{
    public string ViewName => "OrderSummary";

    public IReadOnlyList<Type> HandledEventTypes => new[]
    {
        typeof(OrderCreated),
        typeof(OrderItemAdded),
        typeof(OrderShipped)
    };

    public string? GetViewId(IDomainEvent @event) => @event switch
    {
        OrderCreated e => e.OrderId.ToString(),
        OrderItemAdded e => e.OrderId.ToString(),
        OrderShipped e => e.OrderId.ToString(),
        _ => null  // Skip unhandled events
    };

    public OrderSummaryView Apply(OrderSummaryView view, IDomainEvent @event) { ... }
}
```

### Multiple Views on the Same Event Stream

What if you need multiple materialized views built from the same events? Each builder has its own:

1. **`ViewName`** — unique identifier for the view type
2. **`HandledEventTypes`** — the events it subscribes to
3. **Position** — tracked separately per `ViewName`

When you register multiple builders, the processor iterates through **all registered builders** for each event. Each builder whose `HandledEventTypes` includes the event type will:

1. Call `GetViewId(@event)` to determine which view instance
2. If not null, load the view, apply the event, and save the view

### Example: Same Event, Different Views

Consider an `OrderCreated` event with `OrderId: 123`, `CustomerId: 456`, and `Amount: 99.99`. Three different builders can each extract a **different key** from the same event:

```csharp
// Builder 1: OrderSummaryViewBuilder
// Keyed by OrderId → Updates OrderSummaryView for order 123
public string? GetViewId(IDomainEvent @event) => @event switch
{
    OrderCreated e => e.OrderId.ToString(),  // "123"
    _ => null
};

// Builder 2: CustomerOrderHistoryViewBuilder
// Keyed by CustomerId → Updates CustomerOrderHistoryView for customer 456
public string? GetViewId(IDomainEvent @event) => @event switch
{
    OrderCreated e => e.CustomerId.ToString(),  // "456"
    _ => null
};

// Builder 3: DailyRevenueViewBuilder
// Keyed by date → Updates DailyRevenueView for Feb 5, 2026
public string? GetViewId(IDomainEvent @event) => @event switch
{
    OrderCreated e => e.OccurredAt.ToString("yyyy-MM-dd"),  // "2026-02-05"
    _ => null
};
```

Each builder uses **different keys** from the same event to build different kinds of projections.

### Position Tracking Per View, Per Tenant

Position is tracked **per tenant, per `ViewName`** — not globally, and not per view name alone. This
enables independent catch-up for each view, and it keeps one tenant's progress from advancing another's:

```sql
SELECT * FROM public.materialized_view_positions;

| tenant_id | view_name              | position | updated_at          |
|-----------|------------------------|----------|---------------------|
| acme      | OrderSummary           | 15234    | 2026-02-05 12:00:00 |
| acme      | CustomerOrderHistory   | 15234    | 2026-02-05 12:00:00 |
| contoso   | OrderSummary           | 15100    | 2026-02-05 11:55:00 |  -- lagging behind
```

This enables:

- **Independent catch-up** — Each view can process at its own pace
- **Selective rebuild** — Rebuild one view without affecting others
- **Different refresh schedules** — Critical views refresh more frequently

## Core Interfaces

### IMaterializedViewBuilder

Defines how to build a view from events:

```csharp
public interface IMaterializedViewBuilder<TView>
    where TView : class, new()
{
    /// <summary>
    /// Gets the name of this view builder for position tracking.
    /// </summary>
    string ViewName { get; }

    /// <summary>
    /// Gets the types of events this builder handles.
    /// </summary>
    IReadOnlyList<Type> HandledEventTypes { get; }

    /// <summary>
    /// Determines the view ID for an event.
    /// </summary>
    string? GetViewId(IDomainEvent @event);

    /// <summary>
    /// Applies an event to the view, updating its state.
    /// </summary>
    TView Apply(TView view, IDomainEvent @event);

    /// <summary>
    /// Creates a new instance of the view.
    /// </summary>
    TView CreateNew() => new();

    /// <summary>
    /// Declares the delivery guarantee this projection requires from its view store.
    /// Defaults to <see cref="ViewDeliverySemantics.ExactlyOnce"/>.
    /// </summary>
    ViewDeliverySemantics DeliverySemantics => ViewDeliverySemantics.ExactlyOnce;
}
```

### Delivery semantics

A projection declares the delivery guarantee it needs from its view store via `DeliverySemantics`.
The guarantee is an intrinsic property of the `Apply` logic — whether re-applying the same event
changes the view — so the **projection author** declares it, not the deployment.

| `ViewDeliverySemantics` | Meaning | Runs on |
|---|---|---|
| `ExactlyOnce` (default) | Accumulating / non-idempotent — re-applying an event changes the view (e.g. a running total). | An `IAtomicMaterializedViewStore` **only** — the view and its checkpoint are persisted as one atomic operation, so a crash between the two writes cannot replay the last event and double-count. Wiring an exactly-once projection to a non-atomic store is **refused at startup**. |
| `AtLeastOnceIdempotent` | Idempotent (upsert-by-view-id) — re-applying an event yields the same view (e.g. `status = Shipped`). | **Any** view store, including Elasticsearch and OpenSearch, which have no cross-index transaction and so cannot persist a view and its checkpoint atomically. |

Declare at-least-once semantics when your `Apply` is a pure upsert, so the view can run on a
non-atomic store that tolerates the at-least-once replay a crash may cause:

```csharp
public class OrderStatusView : IMaterializedViewBuilder<OrderStatusReadModel>
{
    public ViewDeliverySemantics DeliverySemantics => ViewDeliverySemantics.AtLeastOnceIdempotent;

    // Apply is an idempotent upsert — replaying OrderShipped is a no-op once status is Shipped.
    public OrderStatusReadModel Apply(OrderStatusReadModel view, IDomainEvent @event)
    {
        if (@event is OrderShipped) view.Status = "Shipped";
        return view;
    }

    public string ViewName => "order-status";

    public IReadOnlyList<Type> HandledEventTypes => [typeof(OrderShipped)];

    public string GetViewId(IDomainEvent @event) => ((OrderShipped)@event).OrderId.ToString();
}
```

### IMaterializedViewStore

Handles persistence of materialized views:

```csharp
public interface IMaterializedViewStore
{
    /// <summary>
    /// Gets a materialized view by its identifier.
    /// </summary>
    ValueTask<TView?> GetAsync<TView>(
        string viewName,
        string viewId,
        CancellationToken cancellationToken)
        where TView : class;

    /// <summary>
    /// Saves a materialized view.
    /// </summary>
    ValueTask SaveAsync<TView>(
        string viewName,
        string viewId,
        TView view,
        CancellationToken cancellationToken)
        where TView : class;

    /// <summary>
    /// Deletes a materialized view.
    /// </summary>
    ValueTask DeleteAsync(
        string viewName,
        string viewId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Gets the last processed position for a view.
    /// </summary>
    ValueTask<long?> GetPositionAsync(
        string viewName,
        CancellationToken cancellationToken);

    /// <summary>
    /// Advances the last processed position, and reports whether the advance was taken.
    /// </summary>
    ValueTask<ViewPositionSaveOutcome> SavePositionAsync(
        string viewName,
        long position,
        CancellationToken cancellationToken);

    /// <summary>
    /// Clears the recorded position, so the next read reports no checkpoint at all.
    /// </summary>
    ValueTask ResetPositionAsync(
        string viewName,
        CancellationToken cancellationToken);
}
```

#### The advance is monotonic, and it tells you when it refused

Every store enforces the advance **server-side**: a write carrying a position at or below the stored one
is refused and nothing changes. That guard exists because a delayed or retried write must not rewind a
checkpoint — if it did, the projection would replay events it has already applied.

```csharp
public enum ViewPositionSaveOutcome
{
    Advanced,        // the checkpoint moved to the requested position
    RefusedAsStale,  // the stored checkpoint was already at or beyond it; nothing was written
}
```

`RefusedAsStale` is a **normal outcome, not an error**. For a competing writer that lost a race it is the
guard working, and you can discard it. It matters when you did not expect it — if you need a checkpoint to
move *backwards*, this method cannot do it and will tell you so.

#### To move a checkpoint backwards, reset it

Lowering a position is a different operation from advancing one, so it is a different method rather than a
flag on this one. `ResetPositionAsync` is unconditional, and it **clears** the checkpoint rather than
setting it to zero: `GetPositionAsync` already returns `null` for a view with no checkpoint, so absence is
the existing representation of "start from the beginning", and a stored zero would be indistinguishable
from a view legitimately checkpointed at position zero.

```csharp
// Rebuild a view from the beginning.
await store.ResetPositionAsync("OrderSummary", ct);   // no checkpoint remains
// ... replay the global stream from the start, then checkpoint forward as normal.
```

Clearing an already-absent checkpoint is success, not a refusal, so a reset is safe to repeat.

### IAtomicMaterializedViewStore

Exactly-once projections (`ViewDeliverySemantics.ExactlyOnce`) require a view store that can persist the
view **and** advance its processed position as one all-or-nothing operation. That capability is a
**separate interface**, `IAtomicMaterializedViewStore : IMaterializedViewStore`, not a virtual member on
the base store:

```csharp
public interface IAtomicMaterializedViewStore : IMaterializedViewStore
{
    // True when this store instance can currently commit the view and its position as one unit.
    bool SupportsAtomicWrites { get; }

    // Persists the view and advances the position in a single durable, monotonic operation:
    // both writes commit, or neither does. A lower position never overwrites a higher one,
    // so a delayed or retried write cannot rewind the checkpoint and replay applied events.
    ValueTask SaveViewAndPositionAsync<TView>(
        string viewName,
        string viewId,
        TView view,
        long position,
        CancellationToken cancellationToken)
        where TView : class;
}
```

**Why a separate type rather than a default method?** Writing the view and the position as two operations
and crashing between them replays the event on restart, which double-counts any view that accumulates
rather than overwrites. A store with no way to commit both writes together must be **unable to express**
the guarantee — so it simply does not implement this interface, rather than silently inheriting a default
it cannot honour.

**Capability vs. configuration — two distinct gates.** Implementing the interface says the store is
*capable* of atomic writes; `SupportsAtomicWrites` says the current configuration *enables* them:

- A store whose atomicity is unconditional returns `true` constantly.
- A store whose atomicity requires an opt-in (a transaction mode, a replica set) returns the value of
  that setting, so the check reads the option that actually governs the behaviour instead of a proxy
  for it. A deployment that leaves the option off is refused at startup rather than degrading to
  at-least-once in production.

**Which first-party stores qualify:**

| Store | Atomic view+position? | `SupportsAtomicWrites` |
|---|---|---|
| SQL Server | Yes | `true` — unconditional (single-statement `MERGE`). |
| PostgreSQL | Yes | `true` — unconditional (`INSERT … ON CONFLICT`). |
| MongoDB | Conditional | reflects `UseTransactions` — requires a replica set / transactions; `false` on a standalone deployment. |
| Elasticsearch | No | — the view and its checkpoint live in different indices with no cross-index transaction, so the store does not implement the interface. |
| OpenSearch | No | — same as Elasticsearch. |

**What the startup rejection means.** Wiring an `ExactlyOnce` projection to a store that does not
implement `IAtomicMaterializedViewStore` — or one whose `SupportsAtomicWrites` is `false` — is refused
**at startup**, not at runtime. This is intended: the guarantee cannot be provided, so the failure is
surfaced immediately instead of silently downgrading to at-least-once and double-counting in production.
Resolve it by either (a) targeting an atomic store (SQL Server, PostgreSQL, or MongoDB with transactions
enabled), or (b) declaring `ViewDeliverySemantics.AtLeastOnceIdempotent` when your `Apply` is an
idempotent upsert (see [Delivery semantics](#delivery-semantics)), which runs on any store.

## Getting Started

### 1. Define Your View Model

```csharp
public class OrderSummaryView
{
    public string OrderId { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public int ItemCount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastUpdatedAt { get; set; }
}
```

### 2. Create a View Builder

```csharp
public class OrderSummaryViewBuilder : IMaterializedViewBuilder<OrderSummaryView>
{
    public string ViewName => "OrderSummary";

    public IReadOnlyList<Type> HandledEventTypes { get; } = new[]
    {
        typeof(OrderCreated),
        typeof(OrderItemAdded),
        typeof(OrderCompleted)
    };

    public string? GetViewId(IDomainEvent @event) => @event switch
    {
        OrderCreated e => e.OrderId,
        OrderItemAdded e => e.OrderId,
        OrderCompleted e => e.OrderId,
        _ => null
    };

    public OrderSummaryView Apply(OrderSummaryView view, IDomainEvent @event)
    {
        switch (@event)
        {
            case OrderCreated e:
                view.OrderId = e.OrderId;
                view.CustomerId = e.CustomerId;
                view.Status = "Created";
                view.CreatedAt = e.OccurredAt;
                view.LastUpdatedAt = e.OccurredAt;
                break;

            case OrderItemAdded e:
                view.TotalAmount += e.UnitPrice * e.Quantity;
                view.ItemCount += e.Quantity;
                view.LastUpdatedAt = e.OccurredAt;
                break;

            case OrderCompleted e:
                view.Status = "Completed";
                view.LastUpdatedAt = e.OccurredAt;
                break;
        }

        return view;
    }
}
```

### 3. Register Services

```csharp
// Register the materialized view store (choose one provider)
services.AddSqlServerMaterializedViewStore(() => new SqlConnection(connectionString));
// services.AddPostgresMaterializedViewStore(NpgsqlDataSource.Create(connectionString));

services.AddMaterializedViews(builder =>
{
    // Register view builders
    builder.AddBuilder<OrderSummaryView, OrderSummaryViewBuilder>()
           .AddBuilder<CustomerStatsView, CustomerStatsViewBuilder>();

    // MongoDB and ElasticSearch have builder extensions:
    // builder.UseMongoDb("mongodb://localhost:27017", "myapp");
    // builder.UseElasticSearch("http://localhost:9200");

    // Enable background refresh
    builder.UseRefreshService(options =>
    {
        options.RefreshInterval = TimeSpan.FromSeconds(30);
        // Or use cron: options.CronExpression = "*/5 * * * *";
        options.CatchUpOnStartup = true;
        options.MaxRetryCount = 3;
    });

    // Enable health checks and metrics
    builder.WithHealthChecks()
           .WithMetrics();
});
```

### 4. Query Views in Handlers

```csharp
public sealed class GetOrderSummaryHandler : IActionHandler<GetOrderSummaryQuery, OrderSummaryDto>
{
    private readonly IMaterializedViewStore _viewStore;

    public GetOrderSummaryHandler(IMaterializedViewStore viewStore)
    {
        _viewStore = viewStore;
    }

    public async ValueTask<OrderSummaryDto> HandleAsync(
        GetOrderSummaryQuery query,
        IMessageContext context,
        CancellationToken ct)
    {
        var view = await _viewStore.GetAsync<OrderSummaryView>(
            "OrderSummary",
            query.OrderId,
            ct);

        if (view is null)
            return OrderSummaryDto.NotFound;

        return new OrderSummaryDto
        {
            OrderId = view.OrderId,
            CustomerId = view.CustomerId,
            TotalAmount = view.TotalAmount,
            ItemCount = view.ItemCount,
            Status = view.Status,
            LastUpdatedAt = view.LastUpdatedAt
        };
    }
}
```

## Store Providers

### SQL Server

```csharp
// Simple registration
services.AddSqlServerMaterializedViewStore(() => new SqlConnection(connectionString));

// Or with fluent builder
services.AddMaterializedViews(builder =>
{
    builder.AddBuilder<OrderSummaryView, OrderSummaryViewBuilder>()
           .UseStore<SqlServerMaterializedViewStore>();
});

// With custom table names and a non-default schema
services.AddSqlServerMaterializedViewStore(
    () => new SqlConnection(connectionString),
    viewTableName: "MyViews",
    positionTableName: "MyViewPositions",
    schemaName: "reporting");
```

**Storage:** JSON in `nvarchar(max)` column with MERGE upserts.

**Tables:**
- `[dbo].[MaterializedViews]` (Id, TenantId, ViewName, ViewId, Data, CreatedAt, UpdatedAt) —
  unique on (TenantId, ViewName, ViewId)
- `[dbo].[MaterializedViewPositions]` (Id, TenantId, ViewName, Position, CreatedAt, UpdatedAt) —
  unique on (TenantId, ViewName)

**Schema:** `schemaName` defaults to `dbo`, and every statement the store runs names it explicitly —
including the DDL below. The tables are therefore created and read in the configured schema rather
than in whichever schema the connection's login happens to default to.

| Option | Default | What it addresses |
|--------|---------|-------------------|
| `viewTableName` | `MaterializedViews` | The table holding view documents |
| `positionTableName` | `MaterializedViewPositions` | The table holding per-view checkpoints |
| `schemaName` | `dbo` | The schema holding both tables |

`Id` is a surrogate identity used as the clustered key. The natural key is enforced by a UNIQUE
constraint instead, because at these column widths it exceeds SQL Server's 900-byte clustered index
key limit. The store creates both tables in this shape via `EnsureSchemaAsync`, which skips a table
only when that qualified name already exists — a same-named table in a different schema does not
suppress creation. The configured schema must already exist; the store does not create it. A database
provisioned by an earlier prerelease has no in-place upgrade path; re-provision it.

### PostgreSQL

```csharp
services.AddPostgresMaterializedViewStore(NpgsqlDataSource.Create(connectionString));

// With custom table names and a non-default schema
services.AddPostgresMaterializedViewStore(
    NpgsqlDataSource.Create(connectionString),
    viewTableName: "my_views",
    positionTableName: "my_view_positions",
    schemaName: "reporting");
```

**Storage:** JSONB with `INSERT ON CONFLICT` upserts.

**Tables:** (snake_case)
- `public.materialized_views` (tenant_id, view_name, view_id, data, created_at, updated_at) —
  primary key (tenant_id, view_name, view_id)
- `public.materialized_view_positions` (tenant_id, view_name, position, created_at, updated_at) —
  primary key (tenant_id, view_name)

**Schema:** `schemaName` defaults to `public`, and every statement the store runs names it
explicitly, so the tables must be provisioned in that schema rather than wherever the connection's
`search_path` happens to point. All identifiers are double-quoted, so their case is preserved exactly
as configured — a table created as `MyViews` must be configured as `MyViews`, not `myviews`.

| Option | Default | What it addresses |
|--------|---------|-------------------|
| `viewTableName` | `materialized_views` | The table holding view documents |
| `positionTableName` | `materialized_view_positions` | The table holding per-view checkpoints |
| `schemaName` | `public` | The schema holding both tables |

The store issues no DDL — provision both tables in the shape above, in the configured schema, before
the first projection runs. A database provisioned by an earlier prerelease has no in-place upgrade
path; re-provision it.

### MongoDB

```csharp
services.AddMaterializedViews(builder =>
{
    builder.UseMongoDb("mongodb://localhost:27017", "myapp");
    // Or with options:
    builder.UseMongoDb(options =>
    {
        options.ConnectionString = "mongodb://localhost:27017";
        options.DatabaseName = "myapp";
        options.ViewsCollectionName = "materialized_views";
        options.PositionsCollectionName = "materialized_view_positions";
        options.UseSsl = true;
    });
});
```

**Storage:** BSON documents with tenant-partitioned composite IDs (`t{len}:{tenantId}:{viewName}:{viewId}`).

**Collections:**
- `materialized_views`
- `materialized_view_positions`

### Elasticsearch

```csharp
services.AddMaterializedViews(builder =>
{
    builder.UseElasticSearch("http://localhost:9200");
    // Or with options:
    builder.UseElasticSearch(options =>
    {
        options.NodeUri = "http://localhost:9200";
        options.ViewsIndexName = "materialized-views";
        options.PositionsIndexName = "materialized-view-positions";
        // Credentials live on the nested Auth object.
        options.Auth.Username = "elastic";
        options.Auth.Password = "changeme";
        // Or API key:
        // options.Auth.ApiKey = "your-api-key";
    });
});
```

**Storage:** JSON documents with automatic index creation.

**Indices:**
- `materialized-views`
- `materialized-view-positions`

## Background Refresh Service

The `MaterializedViewRefreshService` is a `BackgroundService` that periodically processes new events and updates views.

### Configuration Options

```csharp
builder.UseRefreshService(options =>
{
    // Interval-based scheduling (default)
    options.RefreshInterval = TimeSpan.FromSeconds(30);

    // OR cron-based scheduling (takes precedence)
    options.CronExpression = "*/5 * * * *"; // Every 5 minutes

    // Catch up on startup
    options.CatchUpOnStartup = true;

    // Retry configuration
    options.MaxRetryCount = 3;
    options.InitialRetryDelay = TimeSpan.FromSeconds(1);
    options.MaxRetryDelay = TimeSpan.FromSeconds(30);

    // Enable/disable
    options.Enabled = true;
});
```

### Cron Expression Examples

| Expression | Schedule |
|------------|----------|
| `*/30 * * * * *` | Every 30 seconds |
| `*/5 * * * *` | Every 5 minutes |
| `0 * * * *` | Every hour |
| `0 0 * * *` | Daily at midnight |
| `0 0 * * 0` | Weekly on Sunday |

## Health Checks

The `MaterializedViewHealthCheck` monitors view health and integrates with ASP.NET Core health checks.

### Configuration

```csharp
builder.WithHealthChecks(options =>
{
    options.Name = "materialized-views";
    options.Tags = new[] { "ready", "event-sourcing" };
    options.StalenessThreshold = TimeSpan.FromMinutes(5);
    options.FailureRateThresholdPercent = 10.0;
    options.IncludeDetails = true;
});
```

### Health States

| State | Condition |
|-------|-----------|
| **Healthy** | All views current, failure rate acceptable |
| **Degraded** | Views stale OR failure rate exceeds threshold |
| **Unhealthy** | No views registered OR store unavailable |

### Endpoint Setup

```csharp
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
```

**Response:**

```json
{
  "status": "Healthy",
  "checks": [
    {
      "name": "materialized-views",
      "status": "Healthy",
      "description": "3 materialized views healthy.",
      "data": {
        "registeredViews": 3,
        "viewNames": ["OrderSummary", "CustomerStats", "ProductAnalytics"],
        "maxStaleness": "00:00:45",
        "failureRatePercent": 0
      }
    }
  ]
}
```

## OpenTelemetry Metrics

The `MaterializedViewMetrics` class provides comprehensive observability.

### Configuration

```csharp
builder.WithMetrics();
```

### Available Metrics

| Metric | Type | Description |
|--------|------|-------------|
| `materialized_view.refresh.duration` | Histogram | Duration of refresh operations (seconds) |
| `materialized_view.staleness` | ObservableGauge | Time since last refresh per view (seconds) |
| `materialized_view.refresh.failures` | Counter | Count of refresh failures |
| `materialized_view.state` | ObservableGauge | View health (1=healthy, 0=unhealthy) |

**Meter name:** `Excalibur.EventSourcing.MaterializedViews`

### OpenTelemetry Setup

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics =>
    {
        metrics.AddMeter("Excalibur.EventSourcing.MaterializedViews");
        metrics.AddPrometheusExporter();
    });
```

## Best Practices

### 1. Design for Staleness

Always surface when data was last updated:

```csharp
public class DashboardDto
{
    public SalesData Sales { get; set; }
    public DateTime DataAsOf { get; set; }
    public bool IsStale { get; set; }  // > 2x refresh interval
}
```

### 2. Choose Appropriate Refresh Intervals

| View Type | Suggested Interval |
|-----------|-------------------|
| Real-time dashboards | 15-60 seconds |
| Operational reports | 5-15 minutes |
| Analytics dashboards | 1-4 hours |
| Historical reports | Daily |

### 3. Use Position Tracking

Position tracking is what lets a projection resume without reprocessing from the beginning. On its own it
does **not** give you exactly-once — as described above, that additionally requires an
`IAtomicMaterializedViewStore`, which persists the view and its checkpoint in one atomic operation. Without
that atomicity, a crash between the two writes replays the last event and double-counts, whatever the
position says:

```csharp
// The framework handles this automatically, but for manual scenarios:
var position = await _store.GetPositionAsync("OrderSummary", ct);
// Process events from position...
var outcome = await _store.SavePositionAsync("OrderSummary", newPosition, ct);

if (outcome == ViewPositionSaveOutcome.RefusedAsStale)
{
    // Another writer is already further ahead, so this advance was declined and nothing was written.
    // Normally that is the guard working and you can ignore it. Treat it as a failure only if YOU
    // expected the checkpoint to move -- in particular, if you were trying to move it BACKWARDS, which
    // this method cannot do: use ResetPositionAsync for that.
}
```

### 4. Handle Build Failures Gracefully

```csharp
public async Task<TView?> GetViewWithFallbackAsync<TView>(
    string viewName,
    string viewId,
    CancellationToken ct) where TView : class
{
    var view = await _store.GetAsync<TView>(viewName, viewId, ct);

    if (view is null)
    {
        _logger.LogWarning(
            "View {ViewName}/{ViewId} not available",
            viewName, viewId);
        return default;
    }

    return view;
}
```

### 5. Monitor View Health

Configure alerts based on health check status and metrics:

```csharp
// Prometheus alerting rule example
groups:
  - name: materialized-views
    rules:
      - alert: MaterializedViewStale
        expr: materialized_view_staleness > 300
        for: 5m
        labels:
          severity: warning
        annotations:
          summary: "Materialized view is stale"
```

## Advanced Scenarios

### Single Store Per Application

The framework registers one `IMaterializedViewStore` per application (using `TryAddSingleton`). The first registration wins — subsequent registrations are silently ignored. Choose the store that best fits your primary query workload:

```csharp
// Pick ONE store provider
services.AddSqlServerMaterializedViewStore(() => new SqlConnection(sqlConnectionString));
// OR: services.AddPostgresMaterializedViewStore(NpgsqlDataSource.Create(pgConnectionString));
// OR: builder.UseMongoDb("mongodb://localhost:27017", "myapp");
// OR: builder.UseElasticSearch("http://elasticsearch:9200");
```

:::tip Hybrid Architectures

If you need views in multiple stores (e.g., SQL Server for transactional queries + Elasticsearch for full-text search), use [projections](projections.md) for the secondary store — each projection store is registered per `TProjection` type and doesn't conflict.
:::

### The Default Processor (MaterializedViewProcessor)

The framework provides a built-in `MaterializedViewProcessor` that handles the full lifecycle:

- **Event routing** — builds an event-type → builder routing map at startup from `HandledEventTypes`
- **Single event processing** — routes one event to all matching builders, saves position per view
- **Batch processing** — processes multiple events with deferred position saves (one per batch, not per event)
- **Catch-up** — reads the global event stream from the last saved position for a specific view
- **Rebuild** — resets all positions to zero and replays the entire global stream

The processor is registered automatically when you call `AddMaterializedViews`:

```csharp
services.AddMaterializedViews(builder =>
{
    builder.AddBuilder<OrderSummaryView, OrderSummaryViewBuilder>()
           .AddBuilder<CustomerStatsView, CustomerStatsViewBuilder>();
});
```

#### Catch-Up and Rebuild

Use the processor directly for on-demand operations:

```csharp
using Microsoft.AspNetCore.Mvc;

public class ViewMaintenanceController : ControllerBase
{
    private readonly IMaterializedViewProcessor _processor;

    public ViewMaintenanceController(IMaterializedViewProcessor processor)
        => _processor = processor;

    [HttpPost("views/{viewName}/catch-up")]
    public async Task<IActionResult> CatchUp(string viewName, CancellationToken ct)
    {
        // Reads exclusively after the last saved global position for this view
        await _processor.CatchUpAsync(viewName, ct);
        return Ok();
    }

    [HttpPost("views/rebuild")]
    public async Task<IActionResult> RebuildAll(CancellationToken ct)
    {
        // Clears ALL view checkpoints and replays the global stream
        await _processor.RebuildAsync(ct);
        return Ok();
    }
}
```

An empty page does not necessarily mean replay is complete. If the processor subsequently observes a
stream head ahead of its current position, it throws `InvalidOperationException` and does not report
catch-up or rebuild completion. A catch-up records this as a refresh failure. A concurrent append can
cause this conservative outcome; the observation does not prove that a gap is permanent.

Retry `CatchUpAsync` to resume exclusively after the last saved checkpoint. Previously applied progress
is retained, and the processor does not advance to the observed head. Calling `RebuildAsync` again
clears checkpoints and starts replay again. Cancellation propagates as `OperationCanceledException`
without recording refresh success or treating host shutdown as a refresh failure.

#### Batch Processing

The batch API accepts multiple events; evaluate it with the required checkpoint and recovery behavior:

```csharp
var events = new List<(IDomainEvent Event, long Position)>
{
    (orderCreated, 100),
    (orderItemAdded, 101),
    (orderShipped, 102)
};

// Processes all events, saves position once per affected view at the end
await processor.ProcessEventsAsync(events, cancellationToken);
```

The batch API defers position saves until the entire batch is processed. Measure completed processing, position writes, memory and recovery behavior against the single-event path.

#### Configuration

```csharp
services.AddMaterializedViews(builder =>
{
    builder.AddBuilder<OrderSummaryView, OrderSummaryViewBuilder>();

    // Batch processing lives on MaterializedViewOptions, configured through the builder's Services.
    builder.Services.Configure<MaterializedViewOptions>(options =>
    {
        options.BatchSize = 500;                           // Events per batch during catch-up/rebuild
        options.BatchDelay = TimeSpan.FromMilliseconds(50); // Delay between batches to avoid overwhelming the store
    });
});
```

### Scheduled Rebuilds with ProjectionRebuildJob

For periodic full rebuilds of all materialized views, use `ProjectionRebuildJob` from the `Excalibur.Jobs` package. This job resolves `IMaterializedViewProcessor` from DI and calls `RebuildAsync()`, which resets all view positions to zero and replays the entire global event stream.

```bash
dotnet add package Excalibur.Jobs
```

**Registration:**

```csharp
services.AddQuartzWithJobs(quartz =>
{
    // Rebuild all materialized views daily at 3 AM
    quartz.AddJob<ProjectionRebuildJob>("0 0 3 * * ?");

    // Or weekly on Sunday at midnight
    // quartz.AddJob<ProjectionRebuildJob>("0 0 0 ? * SUN");
});
```

**How it works:**

1. The job creates a DI scope and resolves `IMaterializedViewProcessor`
2. If no processor is registered, it logs a warning and exits gracefully
3. Calls `processor.RebuildAsync(cancellationToken)` which:
   - Resets all view positions to 0
   - Replays the entire global event stream
   - Regenerates all materialized view data

:::warning Long-Running Operation

`ProjectionRebuildJob` replays **all events** in the global stream. For large event stores (millions+ events), this can take significant time. Schedule during low-traffic periods and monitor via the materialized view metrics.
:::

**When to use scheduled rebuilds:**

| Scenario | Recommendation |
|----------|----------------|
| Schema migration (new view fields) | One-time rebuild via `AddOneTimeJob<ProjectionRebuildJob>()` |
| Data integrity assurance | Weekly or daily scheduled rebuild |
| Bug fix in view builder logic | One-time rebuild after deploying the fix |
| New view added to existing system | The refresh service catches up automatically — no rebuild needed |

**Graceful degradation:** If `IMaterializedViewProcessor` is not registered (e.g., materialized views are disabled in a deployment), the job logs a warning and completes without error. This makes it safe to include in all deployment configurations.

---

### Custom Processors

To replace the default processor with custom logic, implement `IMaterializedViewProcessor`:

```csharp
public interface IMaterializedViewProcessor
{
    Task ProcessEventAsync(IDomainEvent @event, long position, CancellationToken cancellationToken);
    Task ProcessEventsAsync(IEnumerable<(IDomainEvent Event, long Position)> events, CancellationToken cancellationToken);
    Task CatchUpAsync(string viewName, CancellationToken cancellationToken);
    Task RebuildAsync(CancellationToken cancellationToken);
}
```

Register your custom processor:

```csharp
services.AddMaterializedViews(builder =>
{
    builder.AddBuilder<OrderSummaryView, OrderSummaryViewBuilder>();
    builder.UseProcessor<MyCustomProcessor>();  // Replaces the default MaterializedViewProcessor
});
```

:::note DI Registration Order

`UseProcessor<T>()` must be called inside the `AddMaterializedViews` configure action. The default processor registers after the configure action runs, using `TryAddSingleton` — so your custom processor takes precedence.
:::

## Next Steps

- **[Projections](projections.md)** — Event-driven read models
- **[Event Store](event-store.md)** — Core event persistence
- **[Data Providers](../data-providers/index.md)** — Provider-specific features
- **[Health Checks](../observability/health-checks.md)** — Monitoring infrastructure

## See Also

- [Projections](./projections.md) - Event-driven read models for real-time query optimization
- [Event Sourcing Overview](./index.md) - Core concepts and getting started with event sourcing
- [CDC Pattern](../patterns/cdc.md) - Change Data Capture for async event processing
