---
sidebar_position: 3
title: Pick Your Stack
description: Find the right Excalibur packages for your scenario — from simple dispatching to full enterprise deployments.
---

# Pick Your Stack

Not sure which packages you need? Follow this guide to find the right combination for your scenario.

```mermaid
graph TD
    START[What are you building?] --> SIMPLE[Simple dispatcher]
    START --> ES[Event-sourced app]
    START --> DIST[Distributed system]
    START --> SERVERLESS[Serverless function]
    START --> FULL[Full enterprise stack]

    SIMPLE --> |Install| PKG_DISPATCH[Excalibur.Dispatch]

    ES --> DB{Which database?}
    DB --> SQL[SQL Server]
    DB --> PG[PostgreSQL]
    DB --> NOSQL[NoSQL]

    SQL --> |Quick start| PKG_SQL_STARTER[Excalibur.Dispatch.SqlServer]
    SQL --> |Production| PKG_SQL_FULL[Excalibur.SqlServer]
    PG --> |Quick start| PKG_PG_STARTER[Excalibur.Dispatch.Postgres]
    PG --> |Production| PKG_PG_FULL[Excalibur.Postgres]

    ES --> TRANSPORT{Need messaging?}
    TRANSPORT --> RMQ[Excalibur.Dispatch.RabbitMQ]
    TRANSPORT --> KAFKA[Excalibur.Dispatch.Kafka]
    TRANSPORT --> AZURE[Excalibur.Dispatch.Azure]
    TRANSPORT --> AWS_PKG[Excalibur.Dispatch.Aws]
```

---

## Simple Message Dispatcher

**Replacing MediatR or building a basic command/query pipeline.**

```xml
<PackageReference Include="Excalibur.Dispatch" />
```

```csharp
services.AddDispatch(dispatch =>
{
    // Source-generated registration of every handler in the project; works trimmed and Native AOT.
    dispatch.AddDiscoveredHandlers();
    dispatch.UseValidation();
});
```

That's it. No other packages needed. See the [Getting Started](getting-started/index.md) guide.

---

## Event-Sourced Application

### Which database?

import Tabs from '@theme/Tabs';
import TabItem from '@theme/TabItem';

<Tabs>
<TabItem value="sqlserver" label="SQL Server" default>

**Quick start** — event sourcing + outbox + hosting:

```xml
<PackageReference Include="Excalibur.Dispatch.SqlServer" />
```

```csharp
services.AddDispatchWithSqlServer(connectionString);
```

**Production** — adds inbox, sagas, leader election, audit logging, compliance:

```xml
<PackageReference Include="Excalibur.SqlServer" />
```

```csharp
services.AddExcaliburSqlServer(sql =>
{
    sql.ConnectionString = connectionString;
    sql.UseLeaderElection = true;
    sql.UseAuditLogging = true;
});
```

:::warning This preset registers an outbox but does not drain it
The outbox it registers stages messages durably and starts **no** delivery loop — background processing
stays opt-in. Taken as-is, this stack saves your messages and never sends them, with no error and no
warning, which is indistinguishable from working until someone notices nothing arrived. Either enable
background processing on an explicit `AddOutbox(...)` registration, or drain it yourself on a schedule
through `IOutboxProcessor` (the supported path for serverless hosts that cannot run a background service).

This preset is also annotated as unusable under trimming and Native AOT, because the outbox it registers
serializes message payloads reflectively.
:::

</TabItem>
<TabItem value="postgres" label="PostgreSQL">

**Quick start** — event sourcing + hosting:

```xml
<PackageReference Include="Excalibur.Dispatch.Postgres" />
```

```csharp
// Event sourcing only: the PostgreSQL outbox needs an application-supplied IDb, so add it with
// AddExcalibur(x => x.AddOutbox(...)) as shown under "Composable" below.
services.AddDispatchWithPostgres(connectionString);
```

**Production** — adds inbox, sagas, leader election, audit logging, compliance:

```xml
<PackageReference Include="Excalibur.Postgres" />
```

```csharp
services.AddExcaliburPostgres(pg =>
{
    pg.ConnectionString = connectionString;
    pg.UseLeaderElection = true;
    pg.UseAuditLogging = true;
});
```

:::info This preset registers no outbox, and that is deliberate
`AddExcaliburSqlServer` registers an outbox; `AddExcaliburPostgres` does not. The difference is not an
oversight: the PostgreSQL outbox store is constructed from an `Excalibur.Data.IDb` that the **application**
supplies, so this preset has nothing to build it from. A host that wants one registers its own `IDb` and
declares the outbox against it:

```csharp
using Excalibur.Data;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddExcalibur(x => x
    .AddOutbox(o => o
        // ConnectionFactory takes a Func<IServiceProvider, IDb> — this is the
        // application-supplied IDb the preset cannot provide for you.
        .UsePostgres(pg => pg.ConnectionFactory(sp => sp.GetRequiredService<IDb>()))
        .EnableBackgroundProcessing()));
```
:::

</TabItem>
<TabItem value="nosql" label="CosmosDB / DynamoDB / MongoDB">

Install individually — no full-stack metapackage yet:

```xml
<PackageReference Include="Excalibur.EventSourcing.CosmosDb" />
<!-- or -->
<PackageReference Include="Excalibur.EventSourcing.DynamoDb" />
<!-- or -->
<PackageReference Include="Excalibur.EventSourcing.MongoDB" />

<!-- Add if you need outbox -->
<PackageReference Include="Excalibur.Outbox.InMemory" />
<!-- Add hosting -->
<PackageReference Include="Excalibur.Hosting.Web" />
```

</TabItem>
</Tabs>

### Which entry point?

Each tier has one documented call. Use the lowest tier that covers what you need:

| Tier | Package | Call |
|------|---------|------|
| Quick start | `Excalibur.Dispatch.SqlServer` / `Excalibur.Dispatch.Postgres` | `AddDispatchWithSqlServer(connectionString)` / `AddDispatchWithPostgres(connectionString)` |
| Production | `Excalibur.SqlServer` / `Excalibur.Postgres` | `AddExcaliburSqlServer(sql => ...)` / `AddExcaliburPostgres(pg => ...)` |
| Composable | individual provider packages | `AddDispatch(...)` plus `AddExcalibur(x => x.AddEventSourcing(es => es.UsePostgres(...)).AddOutbox(...))` |

The quick-start and production calls are wrappers over the composable one. They register handlers by
scanning the entry assembly, so they are marked `[RequiresUnreferencedCode]`; a Native AOT application
uses the composable form with `dispatch.AddDiscoveredHandlers()`.

---

## Adding a Message Transport

Choose a transport for publishing integration events between services:

<Tabs>
<TabItem value="rabbitmq" label="RabbitMQ" default>

```xml
<PackageReference Include="Excalibur.Dispatch.RabbitMQ" />
```

```csharp
services.AddDispatchRabbitMQ(rmq =>
{
    rmq.ConnectionString = "amqps://orders:orders@localhost";
});
```

Bundles: transport + resilience + observability.

</TabItem>
<TabItem value="kafka" label="Apache Kafka">

```xml
<PackageReference Include="Excalibur.Dispatch.Kafka" />
```

```csharp
services.AddDispatchKafka(kafka =>
{
    kafka.BootstrapServers = "localhost:9092";
});
```

Bundles: transport + serialization.

</TabItem>
<TabItem value="azure" label="Azure Service Bus">

```xml
<PackageReference Include="Excalibur.Dispatch.Azure" />
```

```csharp
services.AddDispatchAzure(azure =>
{
    azure.ConnectionString = "Endpoint=sb://...";
});
```

Bundles: transport + Azure Key Vault integration.

</TabItem>
<TabItem value="aws" label="AWS SQS">

```xml
<PackageReference Include="Excalibur.Dispatch.Aws" />
```

```csharp
services.AddDispatchAws(aws =>
{
    aws.UseRegion("us-east-1");
});
```

Bundles: transport + AWS Secrets Manager integration.

</TabItem>
<TabItem value="googlepubsub" label="Google Pub/Sub">

```xml
<PackageReference Include="Excalibur.Dispatch.Transport.GooglePubSub" />
<PackageReference Include="Excalibur.Dispatch.Resilience.Polly" />
<PackageReference Include="Excalibur.Dispatch.Observability" />
```

No metapackage yet — install individually.

</TabItem>
</Tabs>

---

## Distributed System with Sagas

Start with the event-sourcing stack above, then add saga persistence:

```xml
<!-- Already have Excalibur.SqlServer or Excalibur.Postgres? Sagas are included. -->

<!-- If using individual packages, add: -->
<PackageReference Include="Excalibur.Saga.SqlServer" />
<!-- or -->
<PackageReference Include="Excalibur.Saga.Postgres" />
```

---

## Serverless Functions

<Tabs>
<TabItem value="azure-func" label="Azure Functions" default>

```xml
<PackageReference Include="Excalibur.Dispatch.Hosting.AzureFunctions" />
```

</TabItem>
<TabItem value="aws-lambda" label="AWS Lambda">

```xml
<PackageReference Include="Excalibur.Dispatch.Hosting.AwsLambda" />
```

</TabItem>
<TabItem value="gcf" label="Google Cloud Functions">

```xml
<PackageReference Include="Excalibur.Dispatch.Hosting.GoogleCloudFunctions" />
```

</TabItem>
</Tabs>

---

## Full Enterprise Production Stack

Complete provider + transport — everything you need:

```xml
<!-- Database provider (pick one) -->
<PackageReference Include="Excalibur.SqlServer" />

<!-- Transport (pick one) -->
<PackageReference Include="Excalibur.Dispatch.RabbitMQ" />

<!-- Cross-cutting concerns (opt-in) -->
<PackageReference Include="Excalibur.Security" />
<PackageReference Include="Excalibur.Dispatch.Validation.FluentValidation" />
<PackageReference Include="Excalibur.Dispatch.Caching" />
```

```csharp
using Excalibur.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var services = builder.Services;
var connectionString = Environment.GetEnvironmentVariable("DATABASE_CONNECTION")
    ?? throw new InvalidOperationException("Set DATABASE_CONNECTION.");
// The outbox this preset registers is not drained unless you enable background
// processing or run IOutboxProcessor yourself — see the warning above.
services.AddExcaliburSqlServer(sql =>
{
    sql.ConnectionString = connectionString;
    sql.UseLeaderElection = true;
    sql.UseAuditLogging = true;
});

services.AddDispatchRabbitMQ(rmq =>
{
    rmq.ConnectionString(builder.Configuration["RabbitMQ"]
        ?? throw new InvalidOperationException("Configure RabbitMQ."));
});

services.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
    dispatch.UseValidation().WithFluentValidation();
    dispatch.UseCaching();
    dispatch.UseSecurity(builder.Configuration);
});
```

---

## Package Tiering

| Tier | Purpose | Examples |
|------|---------|---------|
| **Feature** | Single concern, opt-in | `Excalibur.EventSourcing.SqlServer`, `Excalibur.Inbox.SqlServer` |
| **Starter** | Get up and running quickly | `Excalibur.Dispatch.SqlServer`, `Excalibur.Dispatch.RabbitMQ` |
| **Complete** | Everything for a provider | `Excalibur.SqlServer`, `Excalibur.Postgres` |

Starters bundle the most common features. Complete metapackages bundle everything for a database provider so you don't miss anything.

---

## Next Steps

- [Package Matrix](reference/package-matrix.md) — Complete reference: all 194 packages by category, plus metapackages and provider coverage
- [Package Guide](package-guide.md) — Decision guide: which packages your scenario needs, with migration paths
- [Getting Started](getting-started/index.md) — Build your first Dispatch application
- [Core Concepts](core-concepts/index.md) — Understand the architecture
