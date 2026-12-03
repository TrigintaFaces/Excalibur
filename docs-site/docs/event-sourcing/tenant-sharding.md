---
sidebar_position: 11
title: Tenant Data Sharding
description: Route event stores and projection stores per tenant to separate databases
---

# Tenant Data Sharding

Route each tenant's data to a dedicated database shard for isolation, compliance, and scale.

## Before You Start

- **.NET 10.0**
- Install the core package and your provider:
  ```bash
  dotnet add package Excalibur.EventSourcing
  dotnet add package Excalibur.EventSourcing.SqlServer  # or .Postgres, etc.
  ```
- Familiarity with [event stores](./event-store.md) and [multi-tenancy concepts](../core-concepts/message-context.md)

## Overview

Tenant sharding splits data across multiple databases based on tenant identity. Each tenant is mapped to a **shard** -- a database instance with its own connection string, schema, and event store.

```mermaid
flowchart TD
    subgraph Request
        R[Incoming Request<br/>tenantId = acme]
    end

    R --> SM[ITenantShardMap]
    SM -->|"acme → shard-us-east"| S1[(Shard US-East<br/>SQL Server)]
    SM -->|"globex → shard-eu-west"| S2[(Shard EU-West<br/>PostgreSQL)]
    SM -->|"unknown → default"| S3[(Default Shard)]
```

### When to Use Sharding

| Scenario | Recommendation |
|----------|---------------|
| Few tenants, shared database | No sharding needed |
| Regulatory data residency (GDPR, sovereignty) | Shard by region |
| Large tenants requiring isolation | Shard per tenant |
| Measured write demand exceeds the capacity of the selected deployment | Evaluate sharding |

## Database-per-tenant and schema-per-tenant

Both layouts are shard maps. Neither needs a separate strategy or a separate resolver: the shard map is the
one place that says where a tenant's data lives, and every routed store reads it.

| Layout | Shard map shape | What keeps tenants apart |
|---|---|---|
| **Database-per-tenant** | each tenant maps to its own shard, and each shard has its own `ConnectionString` (its own database) | ADO.NET and Npgsql pool connections per connection string, so two tenants never share a physical connection or a database |
| **Schema-per-tenant** | each tenant maps to its own shard, the shards share one `ConnectionString`, and each declares its own `SchemaName` | the schema each statement names. Connections are pooled across tenants; the SQL Server and PostgreSQL event stores schema-qualify every statement and set no session state (such as `search_path`) that outlives a returned connection |
| **Pooled shards** | several tenants map to one shard | the tenant term every statement binds inside the shard |

```csharp
// Database-per-tenant: one database per tenant.
var shards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
{
    ["shard-acme"] = new("shard-acme", acmeConnectionString, SchemaName: "dbo"),
    ["shard-contoso"] = new("shard-contoso", contosoConnectionString, SchemaName: "dbo"),
};

// Schema-per-tenant: one database, one schema per tenant.
var schemaShards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
{
    ["shard-acme"] = new("shard-acme", sharedConnectionString, SchemaName: "acme"),
    ["shard-contoso"] = new("shard-contoso", sharedConnectionString, SchemaName: "contoso"),
};

services.AddInMemoryTenantShardMap(shards, new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["acme"] = "shard-acme",
    ["contoso"] = "shard-contoso",
});
```

**For a per-tenant guarantee, two settings are yours.** Leave `ShardMapOptions.DefaultShardId` unset, so a
tenant the map does not name is refused instead of landing in a shared default shard. And map each tenant to
a shard of its own. The framework cannot enumerate your tenants, so it cannot check that the mapping is
one-to-one. Provision the event-store schema in every shard database or schema before the tenant's first
request; a missing table fails the operation loudly.

### Which stores route by shard

| Contract | Routes by shard | How |
|---|---|---|
| `IEventStore` | **Yes** | `UseSqlServerTenantEventStore()`, `UsePostgresTenantEventStore()`, and the MongoDB, Cosmos DB, DynamoDB and Firestore equivalents |
| `ISagaStore` | **Yes, with a resolver you supply** | the routing saga store is registered when a saga provider is present; no provider ships an `ITenantStoreResolver<ISagaStore>`, so register your own |
| `IProjectionStore<T>` | **No** | the Elasticsearch and OpenSearch extensions register a per-tenant resolver, but no routing projection store consumes it yet |
| `IOutboxStore`, `IInboxStore`, `ISnapshotStore`, dead-letter, audit and compliance stores | **No** | each keeps every tenant in one database |

With `AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.Sharding)`, **the host refuses to start while
any tenant-owned store does not route by shard**, and the error names the store. A store that keeps every
tenant in one database still confines its reads by a tenant column, but it does not keep the promise
sharding makes, so starting would put one region's or one customer's rows in another's database with no
error. That includes the outbox: transactional staging writes outbox rows inside the shard event store's
transaction, so with a shared outbox store those rows land in the shard database, where the shared
outbox processor never reads them.

A store implements `Excalibur.Data.Sharding.ITenantShardRoutedStore` to declare that it routes every
tenant-confined operation by the shard map. Implement it only on a store that does.

## Quick Start

### 1. Define Your Shard Map

Register an `ITenantShardMap` that maps tenant IDs to `ShardInfo` records.

Declare every isolation coordinate the store you are sharding uses — the connection string plus the
schema, database or index prefix, depending on the provider. A shard that omits one is rejected when it
resolves rather than filled in from the deployment default, because two shards that both omit the same
coordinate would resolve to the same physical location and place their tenants' data together. State the
value explicitly even when it is the default for your deployment.

```csharp
var shards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
{
    ["shard-us-east"] = new("shard-us-east", "Server=us-east.db;Database=Events;...", SchemaName: "dbo"),
    ["shard-eu-west"] = new("shard-eu-west", "Server=eu-west.db;Database=Events;...", SchemaName: "dbo", Region: "eu-west-1"),
};
var tenantMappings = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["acme"] = "shard-us-east",
    ["globex"] = "shard-eu-west",
};
services.AddInMemoryTenantShardMap(shards, tenantMappings);
```

Tenant and physical shard identifiers use exact ordinal comparison. Case and trailing spaces are
significant: `acme`, `Acme` and `acme ` are distinct tenants. Construct input dictionaries with
`StringComparer.Ordinal`; entries already collapsed by a different comparer cannot be recovered.
Each shard dictionary key must exactly match its `ShardInfo.ShardId`.

The registration snapshots both dictionaries immediately, so later caller mutations do not change
routing. It preserves an already registered `ITenantShardMap`. Repeated calls retain the first map;
options callbacks follow standard configuration ordering. The built-in map is immutable and does not
support live remapping. Supply a custom `ITenantShardMap` when a different mapping policy is needed.

The optional callback on `AddInMemoryTenantShardMap` and `EnableTenantSharding` configure the same
`ShardMapOptions`. Unknown tenants use the effective `DefaultShardId`, or throw when it is null.
Startup validation rejects missing default shards. Physical `GetShardById` lookup never applies the
tenant fallback. See the AggregateHandlers sample for a hosted managed/native registration example.

### 2. Enable Sharding and Register Provider

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    // Step 1: Enable tenant sharding
    builder.EnableTenantSharding(options =>
    {
        options.DefaultShardId = "shard-us-east";
    });

    // Step 2: Register the provider-specific resolver
    builder.UseSqlServerTenantEventStore();
}));
```

The unkeyed scoped `IEventStore` alias and keyed `"default"` singleton alias both select the same
singleton tenant router. Its resolver and ambient tenant accessor must be singleton compatible;
the ambient accessor reads the current execution flow rather than capturing one tenant at construction.
Repositories and subscription managers select this keyed outer router. Unsupported optional
capabilities remain unsupported; they do not bypass it to a raw shard store.

For bounded live subscriptions, the selected outer shard store must expose `IEventStoreStreamReader`.
The router captures the tenant and that outer binding when resolving the reader. Every head or page
read requires the same exact tenant identity and the same outer store instance. A changed binding
fails the read; stop the run and resolve a new reader instead of continuing its cursor on another store.
This is not a live migration fence: replacements restored between observations, and changes hidden
inside the same store instance or external endpoint, are not detected. Providers must still authorize
the explicit partition on each operation. The AggregateHandlers sample exercises routed typed live
delivery across three distinct in-memory shards using the public scoped subscription manager.

`UseSqlServerTenantEventStore` supplies bounded readers using fresh owned connections to each shard's
declared primary. Set `SchemaName` explicitly (including `dbo`) and provision each database before use.
Keep the connection string bound to the same authoritative primary for appends and reads. Read-only
databases are rejected even for empty reads, but a writable copy cannot be distinguished from the
primary by that check. The routing checks do not certify failover history or live migration safety.

## Core Abstractions

### ShardInfo

A record describing a single shard's connection and routing metadata:

```csharp
public sealed record ShardInfo(
    string ShardId,
    string ConnectionString,
    string? SchemaName = null,      // Schema-per-tenant (SQL Server: dbo, Postgres: public)
    string? DatabaseName = null,     // Database-per-tenant isolation
    string? IndexPrefix = null,      // Document/search store prefix (Elasticsearch, CosmosDB)
    string? Region = null);          // Geo-distributed shard hint
```

### ITenantShardMap

Resolves shard routing for a tenant. Must be fast (< 1us target) since it's on the hot path of every data operation:

```csharp
public interface ITenantShardMap
{
    ShardInfo GetShardInfo(string tenantId);
    IReadOnlyCollection<string> GetRegisteredShardIds();
    ShardInfo GetShardById(string shardId);
}
```

When a tenant is not found and no `DefaultShardId` is configured, throws `TenantShardNotFoundException`.

### ITenantStoreResolver&lt;TStore&gt;

Provider-specific resolver that creates and caches store instances per shard:

```csharp
public interface ITenantStoreResolver<out TStore>
{
    TStore Resolve(string tenantId);
}
```

Resolvers use `ConcurrentDictionary<string, TStore>` internally -- each shard's store is created once and cached as a singleton.

### Client lifetime

A resolver that builds its own driver client per shard -- DynamoDB, Cosmos DB, MongoDB -- owns that
client's lifetime. Each is registered as a container singleton and implements `IAsyncDisposable`, so
disposing the host's service provider disposes every store and every client the resolver created,
releasing the per-shard connection pools. Nothing else holds a reference to those clients, so a host
that never disposes its provider keeps them open for the life of the process.

After disposal `Resolve` throws `ObjectDisposedException` rather than handing back a store over a
closed client.

## Provider Support

Each provider has a dedicated extension method that registers its `ITenantStoreResolver<IEventStore>`:

| Provider | Package | Extension Method |
|----------|---------|------------------|
| **SQL Server** | `Excalibur.EventSourcing.SqlServer` | `builder.UseSqlServerTenantEventStore()` |
| **PostgreSQL** | `Excalibur.EventSourcing.Postgres` | `builder.UsePostgresTenantEventStore()` |
| **MongoDB** | `Excalibur.EventSourcing.MongoDB` | `builder.UseMongoDbTenantEventStore()` |
| **Cosmos DB** | `Excalibur.EventSourcing.CosmosDb` | `builder.UseCosmosDbTenantEventStore()` |
| **DynamoDB** | `Excalibur.EventSourcing.DynamoDb` | `builder.UseDynamoDbTenantEventStore()` |
| **Firestore** | `Excalibur.EventSourcing.Firestore` | `builder.UseFirestoreTenantEventStore()` |
| **Elasticsearch** | `Excalibur.Data.ElasticSearch` | `builder.UseElasticSearchTenantProjectionStore<T>()` |

## Tenant-Isolated Projections

**The table above registers tenant *event stores*. Projection stores are a separate question, and the
answer is not the same for every provider** -- so do not read event-store support as projection support.

A projection store isolates tenants by one of two mechanisms, never both:

| mechanism | how | registered through |
|---|---|---|
| **Routing** | each tenant gets its own index, container or table; the store itself holds one tenant's data | `ITenantStoreResolver<IProjectionStore<T>>`, consumed by the tenant-routing store |
| **Row confinement** | one store holds every tenant; each statement carries a tenant predicate | the store declares a tenant partition, and the tenant-scoped decorator enforces it |

What each provider supports today:

| Provider | Routing | Row confinement |
|----------|---------|-----------------|
| **PostgreSQL** | -- | Yes |
| **SQL Server** | -- | Yes |
| **Elasticsearch** | Resolver only (`UseElasticSearchTenantProjectionStore<T>()`); see below | -- |
| **OpenSearch** | Resolver only (`UseOpenSearchTenantProjectionStore<T>()`); see below | -- |

**Projection routing is not wired.** The Elasticsearch and OpenSearch extensions register a per-tenant
`ITenantStoreResolver<IProjectionStore<T>>`, but sharding does not yet replace `IProjectionStore<T>` with a
routing store that consumes it, so registering the resolver alone routes nothing. Under
`AddMultiTenancy` with the sharding strategy, a projection store that does not route is refused at startup.
| **Cosmos DB** | -- | -- |
| **MongoDB** | -- | -- |
| **DynamoDB** | -- | -- |
| **Firestore** | -- | -- |
| **In-Memory** | -- | -- |

**The four providers with neither are the ones to plan around.** Cosmos DB, MongoDB, DynamoDB and
Firestore projection stores declare themselves estate-wide -- they apply no tenant predicate, and no
per-tenant resolver ships for them. Wrapping one in the tenant-scoped decorator does not silently
degrade: it throws, because the decorator refuses to advertise confinement its inner store does not
enforce. That is the intended behaviour and it fails closed, but it fails at run time, so choose the
provider with the isolation you need rather than discovering it then.

If you need tenant-isolated projections on one of those four, the supported shapes are: keep the read
model in PostgreSQL or SQL Server and confine it by row; keep it in Elasticsearch or OpenSearch and
route per tenant; or give each tenant its own application deployment, where isolation is a deployment
property rather than a store one.

Estate-wide is a legitimate choice, not a defect -- a read model that genuinely serves every tenant
(an operator dashboard, a cross-tenant report) wants exactly that. The declaration exists so the
framework can tell the two apart instead of guessing.

### SQL Server Example

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.EnableTenantSharding(opts => opts.DefaultShardId = "shard-us-east");
    builder.UseSqlServerTenantEventStore();
    // Schema defaults to dbo; override via ShardInfo.SchemaName per shard
}));
```

### PostgreSQL Example

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
{
    builder.EnableTenantSharding(opts => opts.DefaultShardId = "shard-us-east");
    builder.UsePostgresTenantEventStore();
    // Schema defaults to public; override via ShardInfo.SchemaName per shard
    // Each shard gets its own NpgsqlDataSource for connection pooling
}));
```

## ShardMapOptions

| Option | Default | Description |
|--------|---------|-------------|
| `DefaultShardId` | `null` | Shard ID for unknown tenants. When `null`, unknown tenants throw `TenantShardNotFoundException` |

:::warning `DefaultShardId` covers an unknown tenant, never a missing one
An **unknown** tenant is a real identifier the shard map has no entry for; that is what the default shard
is for. A **missing** tenant — a context that has resolved no tenant at all, typically a background worker
or hosted service running outside a request — is refused instead.

The ambient-context helpers `map.CurrentShard(context)` and `IAmbientTenantStoreResolver<TStore>.ResolveCurrent()`
read the tenant through `TenantScope.FromContext`, so they throw **`TenantRequiredException`** before the
shard map is consulted. Routing a missing tenant would hand the caller the default shard's store and let it
read and write that shard's tenant data with nothing raised.

Establish the tenant for such work (`TenantContextHolder.BeginScope(tenantId)`) and drive it once per
tenant. A caller that genuinely belongs to no tenant states that with a value — supply
`UntenantedContext.Instance`, whose tenant term is the reserved untenanted partition and routes like any
other key. An operation spanning *every* tenant is not expressible through these helpers, which resolve one
tenant's store; reach it through a store method that is estate-wide by name.
:::

Sharding is enabled by calling `builder.EnableTenantSharding(...)`. Not calling the method leaves stores registered with their default lifetime and bypasses the tenant-routing decorator entirely.

## Tenants Not in the Shard Map

The shard map is fixed when you register it. There is no automatic placement of a tenant the map does not
name: a tenant arriving for the first time is routed to `ShardMapOptions.DefaultShardId` if you configured
one, and otherwise raises `TenantShardNotFoundException`.

```csharp
builder.EnableTenantSharding(options =>
{
    options.DefaultShardId = "shard-1";   // unknown tenants land here
    // leave it null to refuse an unmapped tenant instead
});
```

Assign a new tenant by adding it to the mapping the shard map is built from, in whatever system of record
owns your tenant roster. Do that before the tenant's first request, because the choice has to be the same
in every process and across every restart — a shard chosen per-process would split one tenant's data across
shards, and nothing downstream would report it.

## Shared-Shard Tenant Filtering

When multiple tenants share the same physical database (shared-shard model), the event store filters by
tenant **automatically**. There is no interface to implement and nothing to register: the store binds a
tenant term on its read and write paths from the ambient tenant scope, so a scoped read cannot observe
another tenant's events.

```csharp
// Nothing tenant-specific here. The ambient scope supplies the tenant term.
var events = await eventStore.LoadAsync(aggregateId, aggregateType, fromVersion, ct);
```

Two properties of that filtering are worth knowing, because they decide what your schema must look like:

- **The tenant column is total.** Every row carries a tenant value; a row belonging to no tenant carries
  the reserved `__untenanted__` sentinel rather than `NULL`. "Untenanted" is a value, not a missing one,
  so "this row is deliberately global" and "the writer forgot the tenant" cannot be confused.
- **An unscoped write is unconstructable.** The store routes writes through a keyed tenant partition, so
  it binds either the resolved tenant or the sentinel — it cannot omit the term.

This is distinct from `ITenantStoreResolver`, which routes to entirely different databases. Use the
resolver when tenants are physically separated; rely on the automatic filtering above when they share a
shard.

## Integration with Other Features

### Outbox Integration

**No outbox store routes by shard yet.** Transactional staging writes each outbox row inside the shard event
store's transaction, so it lands in the tenant's shard database, while the outbox processor drains only the
database its own store was configured with. `AddMultiTenancy` with the sharding strategy therefore refuses to
start when an outbox store is registered. A host that enables sharding without `AddMultiTenancy` is not
checked, and must not combine transactional outbox staging with shards on separate databases.

Without sharding, the event sourcing outbox uses the unified `IOutboxStore` and `ITransactionalOutboxWriter` interfaces. Configure per-aggregate staging strategy to control how integration events are staged:

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.AddRepository<Order>(id => new Order(id), opts =>
    {
        opts.OutboxStagingStrategy = OutboxStagingStrategy.Transactional;
    });
}));
```

The `PartitionKey` on `OutboundMessage` is set to the tenant ID (when available) or aggregate ID, enabling downstream partition-aware processing. See [Event Sourcing Outbox Integration](../patterns/outbox.md#event-sourcing-outbox-integration).

### Saga Routing

When a saga provider is registered, sharding replaces `ISagaStore` with a routing store that sends saga
persistence to the initiating tenant's shard through `ITenantStoreResolver<ISagaStore>`. No provider ships
that resolver: register your own, which builds the saga store for a shard from its `ShardInfo`, or the
saga store fails to resolve.

### Health Checks

Register physical-shard readiness through the public health-check extension:

```csharp
using Excalibur.EventSourcing.Sharding;
using Microsoft.Extensions.DependencyInjection;

public static class TenantShardHealthRegistration
{
    public static void Configure(IServiceCollection services)
    {

        services.AddHealthChecks().AddTenantShardHealthCheck(
            new TenantShardHealthCheckOptions
            {
                MaxConcurrentProbes = 4,
                Timeout = TimeSpan.FromSeconds(30)
            }, name: "tenant-shards", tags: ["ready"]);
    }
}
```

Each provider resolver probes the exact physical shard returned by `ITenantShardMap.GetShardById`.
Shard IDs are never passed to tenant/default routing. The cached physical binding used by normal
tenant operations also owns the readiness reader. No ambient tenant is required.

- **Healthy:** every registered physical shard served its provider-specific read.
- **Degraded:** some reads failed; inspect `failedShardIds` and the retained per-shard causes.
- **Unhealthy:** no reads succeeded, no shards are registered, or the resolver has no readiness capability.

SQL Server and PostgreSQL read at most one event through their configured global reader, binding
the actual event-read columns even on an empty table. MongoDB, Cosmos DB, DynamoDB and Firestore
perform native namespace reads; an empty schemaless collection proves read access, not event-field
integrity or write access. Probes do not invoke provider initialization or provisioning. These checks
are for readiness, not process liveness; choose a scrape interval appropriate for one read per shard.
Concurrency defaults to four and the registered cancellation timeout defaults to thirty seconds.

The standard ASP.NET Core mapping returns HTTP 200 for Degraded. If every shard must be ready for
your endpoint, configure its `HealthCheckOptions.ResultStatusCodes[HealthStatus.Degraded]` as 503.
Custom maps must implement physical lookup; custom event-store resolvers implement
`ITenantShardReadinessProbe` against the same physical bindings they serve to tenant operations.

## Architecture

```mermaid
flowchart TB
    subgraph DI Container
        IES[IEventStore<br/><i>Scoped</i>]
        TRE[TenantRoutingEventStore]
        TSR[ITenantStoreResolver&lt;IEventStore&gt;]
        TSM[ITenantShardMap]
    end

    IES --> TRE
    TRE --> TSR
    TSR --> TSM

    TSM -->|"ShardInfo"| R1[SqlServerEventStore<br/>shard-us-east]
    TSM -->|"ShardInfo"| R2[SqlServerEventStore<br/>shard-eu-west]

    subgraph Cached per ShardId
        R1
        R2
    end
```

Key design points:
- `IEventStore` is re-registered as **Scoped** (per-request) when sharding is enabled
- `TenantRoutingEventStore` resolves the current tenant and delegates to the correct shard's store
- Store instances are **cached per shard ID** via `ConcurrentDictionary` -- not per tenant
- ADO.NET manages connection pooling per connection string automatically

## Best Practices

| Practice | Recommendation |
|----------|---------------|
| **Default shard** | Set `DefaultShardId` during migration; remove it once all tenants are mapped |
| **Connection pooling** | ADO.NET pools per connection string. Each shard ID = 1 pool |
| **Schema isolation** | Use `ShardInfo.SchemaName` for schema-per-tenant within a shared database |
| **Shard map source** | Load from config, database, or service discovery at startup. Moving a tenant to another shard is a data migration, not a configuration change: its existing rows stay where they were written, and routed stores cache one store per shard id for the life of the process. Restart after changing the map |
| **Monitoring** | Register `TenantShardHealthCheck` and alert on unhealthy status |

## See Also

- [Event Store Providers](./providers.md) -- Provider-specific setup
- [Outbox Pattern](../patterns/outbox.md) -- Partitioned outbox with sharding
- [Projections](./projections.md) -- Parallel catch-up with sharding


### Physical shard probe permissions and lifetime

`MaxConcurrentProbes` is a limit **per health-check invocation**, not a process-wide limit.
Concurrent health requests can each start that many reads; control health endpoint concurrency
and polling frequency at the host. The registration timeout cancels active reads through the
health-check cancellation token. SDKs must honor that token; this is not a forced network abort.

MongoDB selects `_id` only; Firestore selects the document name only; Cosmos selects `c.id`
through a bounded query stream. Identifiers are discarded and event payloads are not selected.
An identifier may still be sensitive. Do not expose these operator checks to tenants.
Empty schemaless results prove read access, not field integrity or event deserialization.

Cosmos credentials must already permit the configured container query, including its metadata
and query execution rights. A point-read-only credential can fail this readiness read even when
point reads work. Do not broaden application credentials just to turn the health check green;
use a separately designed readiness capability consistent with your least-privilege policy.

DynamoDB uses `Query` for the reserved partition value `__excalibur_readiness__`, selects only
the partition attribute, and never uses `Scan`. A `dynamodb:LeadingKeys` condition that permits
only tenant partitions may intentionally reject this sentinel. Such rejection remains a failed
readiness probe; do not grant wildcard keys or broaden IAM solely for this check. Deploy this
probe only where the existing reviewed policy explicitly permits that sentinel, or supply a
custom resolver/readiness implementation using an already-authorized bounded readiness key.
The sentinel's absence is a valid empty read; no sentinel row is created.

Resolver disposal stops new binding publication and releases completed bindings, stores first,
then their owned clients/data sources. Failed construction releases partial clients. Cached
tenant routing remains lock-free. Disposal does not wait for active store operations or probes;
the host must stop accepting work before disposing services. Firestore's shared SDK channel
lifetime is not owned or shut down by this resolver.
