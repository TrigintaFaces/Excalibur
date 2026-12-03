# Multi-Tenant Event Sourcing

**Location:** `samples/11-real-world/MultiTenantEventSourcing/`

> **Canonical tenant-aware pipeline :**
>
> ```
> POST /orders  (X-Tenant-Id: tenant-acme)
>   -> BeginScope middleware establishes the ambient ITenantContext from the header
>   -> IDispatcher.DispatchAsync(CreateTenantOrderCommand)
>   -> CreateTenantOrderHandler
>        -> IEventSourcedRepository<TenantScopedOrder, Guid>.SaveAsync(...)
>            -> TenantRoutingEventStore resolves ITenantShardMap[tenantId]
>            -> events appended to the matching shard
>        -> logs "shard-per-operation: {tenantId} -> {shardId} ({region})"
> ```
>
> The shard-map introspection endpoints (`GET /shards`, `GET /shards/{tenantId}`)
> remain available for wiring inspection. The new `POST /orders` endpoint is the
> canonical path that actually exercises `TenantRoutingEventStore`.

Demonstrates tenant-aware event sourcing using Excalibur's sharding primitives:

- `ITenantShardMap` -- resolves `tenantId -> ShardInfo`
- `ShardInfo` -- per-shard connection string, schema, region
- `AddInMemoryTenantShardMap(...)` -- immutable ordinal tenant and shard mappings
- `.EnableTenantSharding(opts => ...)` -- singleton router with scoped and keyed default aliases
- `.UseSqlServerTenantEventStore()` -- SQL Server resolver that materializes
  a shard-specific event store per tenant
- `AddMultiTenancy(options => options.Strategy = TenantIsolationStrategy.Sharding)` -- enables required-tenant validation after the stores are registered, and refuses to start if any store holding tenant rows does not route by shard
- `AddTenantContext()` + `TenantContextHolder.BeginScope(...)` middleware --
  establishes the per-request ambient tenant (read via `ITenantContext`) from the
  `X-Tenant-Id` HTTP header (plug in a JWT claim / subdomain / gRPC metadata
  resolver in production)
- `CreateTenantOrderCommand` + `CreateTenantOrderHandler` — the canonical
  write-side path that triggers `TenantRoutingEventStore` per operation

Example call:

```bash
curl -X POST http://localhost:5000/orders \
  -H 'Content-Type: application/json' \
  -H 'X-Tenant-Id: tenant-acme' \
  -d '{"total": 125.50}'
```

The handler logs the order, tenant and selected shard before saving; a log line alone does not prove the append committed.

## Isolation models (and when to pick each)

| Model | How | Pros | Cons |
|-------|-----|------|------|
| **Database per tenant** | One connection string per tenant (or per shard) | Strongest isolation, simplest compliance & backup story, easy geo-pinning | Most infrastructure to operate; row scans across tenants are hard |
| **Schema per tenant** | Same DB, different schema names | Single DB to run, still gives per-tenant tables | Mixing tenants in one DB breaks regulatory boundaries in EU-resident scenarios |
| **Row-level (shared schema)** | Single schema, `TenantId` discriminator column | Lowest infra cost, easy analytics across tenants | Weakest isolation; every query must filter on `TenantId`; noisy-neighbor risk |

The sample uses **database per shard**: `shard-eu-1` and `shard-us-1` map to separate SQL Server databases. `tenant-acme` and `tenant-globex` share the US database and remain separate tenant partitions. `tenant-contoso`, `Tenant-acme`, and `tenant-acme ` (with a trailing space) map to the EU shard. Case and trailing spaces are significant; these names are not aliases.

**Every store that holds tenant rows must live in the tenant's shard.** Today only the event store routes by
shard, so this sample registers no shared SQL Server provider and no snapshots, outbox or inbox. A shared
snapshot store, for example, would write every EU tenant's snapshots into the US shard's database. With the
sharding strategy, `AddMultiTenancy` refuses to start while such a store is registered and names it. To use
schema-per-tenant instead, point both shards at one connection string and give each its own `SchemaName`;
see [Tenant Data Sharding](../../../docs-site/docs/event-sourcing/tenant-sharding.md#database-per-tenant-and-schema-per-tenant).

## Architecture

```
  HTTP request
      |
      v
  ITenantContext (established per request from JWT / header / subdomain via BeginScope)
      |
      v
  TenantRoutingEventStore (shared router through scoped/keyed aliases)
      |
      v
  ITenantShardMap.GetShardInfo(tenantId) --> ShardInfo
      |
      v
  ITenantStoreResolver<IEventStore> --> SqlServerEventStore (per-shard)
      |
      v
  SQL Server shard (EU or US)
```

## Configuration

Shards and tenant mappings are declared at startup in `Program.cs`:

```csharp
var shards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
{
    ["shard-eu-1"] = new(ShardId: "shard-eu-1",
        ConnectionString: "Server=...;Database=EventStore_EU;...",
        SchemaName: "dbo", Region: "eu-west-1"),
    ["shard-us-1"] = new(ShardId: "shard-us-1",
        ConnectionString: "Server=...;Database=EventStore_US;...",
        SchemaName: "dbo", Region: "us-east-1")
};

var tenantToShardId = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["tenant-acme"]    = "shard-us-1",
    ["tenant-contoso"] = "shard-eu-1",
};
```

Register these inputs with `builder.Services.AddInMemoryTenantShardMap(shards, tenantToShardId)`. The public map copies both dictionaries at registration. The sample intentionally configures no default shard: unmapped tenants fail, including differently cased names that are not explicitly registered.

Only the two connection strings are read from configuration: `ConnectionStrings:TenantEu` and `ConnectionStrings:TenantUs`. Override them with environment variables `ConnectionStrings__TenantEu` and `ConnectionStrings__TenantUs`. Tenant mappings remain explicit in `Program.cs`; changing configuration does not add tenant mappings. Each shard declares `SchemaName`, including `dbo`.

## Run the sample

Provision both databases using the SQL Server provider script `001_CreateEventStoreSchema.sql` before sending commands. The sample does not provision databases at runtime. Configure the two connection strings, then run from this sample directory:

```bash
dotnet run --no-launch-profile --urls http://localhost:5000

# List all shards
curl http://localhost:5000/shards

# Look up a tenant's shard
curl http://localhost:5000/shards/tenant-acme
curl http://localhost:5000/shards/tenant-contoso
```

## Verification and scope

The integration test `MultiTenantSampleShould` builds and starts this actual web application against two isolated SQL Server databases. It sends orders for the configured tenants, independently inspects both physical event tables, verifies audit tenant identity, and checks unknown and missing-tenant requests cannot add rows. Run it from the repository root:

```bash
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj -c Release -p:BuildExamplesAndTests=true --filter FullyQualifiedName~MultiTenantSampleShould
```

The `X-Tenant-Id` header is demonstration input, not authentication. The sample audit endpoint shows a combined in-memory audit trail and is not an authorized production audit API. HTTP may normalize header whitespace; `/shards/tenant-acme%20` demonstrates the padded map identity without claiming that an HTTP header preserves trailing spaces. This managed web sample does not certify SQL Server NativeAOT deployment; validate the actual native application and provider dependencies separately.

## Per-tenant projections

Projections inherit the same tenant routing. For Elasticsearch read-sides,
`Excalibur.Data.ElasticSearch` ships an `ElasticSearchTenantProjectionStoreResolver`
so each tenant's documents live in a dedicated index (e.g. `tenant-acme-orders`,
`tenant-contoso-orders`).

## Tradeoff summary

- Pick **db-per-tenant** when compliance, regionalization, or noisy-neighbor
  performance are top priorities.
- Pick **schema-per-tenant** when you want physical isolation of tables but
  want to operate one DB instance.
- Pick **row-level isolation** only for small, homogeneous SaaS tenants where
  per-tenant scale is predictable.
