---
sidebar_position: 1
title: Package Matrix
description: Complete reference of all Excalibur.Dispatch and Excalibur packages organized by category.
---

# Package Matrix

Every one of the 194 shipping packages, organized by category. Use [Pick Your Stack](../pick-your-stack.md)
to find the right combination for your scenario, or the [Package Guide](../package-guide.md) if you want
the decision walked through.

## Metapackages

One-line setup for common scenarios. Each bundles multiple feature packages.

### Complete Provider Metapackages

| Package | What It Bundles | DI Entry Point |
|---------|----------------|----------------|
| `Excalibur.SqlServer` | Event sourcing, outbox, inbox, sagas, leader election, audit, compliance, data access (all SQL Server) | `AddExcaliburSqlServer()` |
| `Excalibur.Postgres` | Same as above, all PostgreSQL | `AddExcaliburPostgres()` |

### Experience Starter Metapackages

| Package | What It Bundles | DI Entry Point |
|---------|----------------|----------------|
| `Excalibur.Dispatch.SqlServer` | Core dispatch + SQL Server event sourcing + outbox + hosting | `services.AddExcalibur(x => x.AddEventSourcing(...))` |
| `Excalibur.Dispatch.Postgres` | Core dispatch + Postgres event sourcing + outbox + hosting | `services.AddExcalibur(x => x.AddEventSourcing(...))` |
| `Excalibur.Dispatch.RabbitMQ` | RabbitMQ transport + resilience + observability | `AddDispatchRabbitMQ()` |
| `Excalibur.Dispatch.Kafka` | Kafka transport + serialization | `AddDispatchKafka()` |
| `Excalibur.Dispatch.Azure` | Azure Service Bus + Azure Key Vault | `AddDispatchAzure()` |
| `Excalibur.Dispatch.Aws` | AWS SQS + AWS Secrets Manager | `AddDispatchAws()` |

---

## Core Dispatch

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch` | Core dispatcher, pipeline, middleware, routing, serialization |
| `Excalibur.Dispatch.Abstractions` | Interfaces: `IDomainEvent`, `IIntegrationEvent`, `IDispatcher`, `IMessageContext` |

## Middleware & Pipeline

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Caching` | Response caching with tag-based invalidation |
| `Excalibur.Dispatch.CloudEvents` | CloudEvents (CNCF) encoding: envelope converter, receive middleware, schema registry |
| `Excalibur.Dispatch.Observability` | OpenTelemetry metrics, tracing, PII-safe telemetry |
| `Excalibur.Dispatch.Observability.Aws` | AWS CloudWatch integration |
| `Excalibur.Dispatch.Resilience.Polly` | Polly retry, circuit breaker, timeout, bulkhead |
| `Excalibur.Dispatch.Validation.FluentValidation` | FluentValidation integration |
| `Excalibur.Dispatch.Patterns` | Outbox, inbox, dead letter, claim check patterns |
| `Excalibur.Dispatch.Patterns.Azure` | Azure-specific pattern implementations |
| `Excalibur.Dispatch.Patterns.ClaimCheck.InMemory` | In-memory claim check store |
| `Excalibur.Dispatch.Patterns.Hosting.Json` | JSON hosting for pattern configuration |

## Security & Compliance

| Package | Purpose |
|---------|---------|
| `Excalibur.Security` | Encryption, signing, rate limiting, authentication |
| `Excalibur.Security.Aws` | AWS KMS key management |
| `Excalibur.Security.Azure` | Azure Key Vault key management |
| `Excalibur.Compliance` | GDPR erasure, compliance monitoring |
| `Excalibur.Compliance.Pdf` | Opt-in SOC 2 PDF export (adds a QuestPDF license obligation) |
| `Excalibur.Compliance.Abstractions` | Compliance interfaces |
| `Excalibur.Compliance.Aws` | AWS compliance integration |
| `Excalibur.Compliance.Azure` | Azure compliance integration |
| `Excalibur.Compliance.Vault` | HashiCorp Vault compliance integration |
| `Excalibur.Compliance.SqlServer` | SQL Server compliance store |
| `Excalibur.Compliance.MongoDb` | MongoDB compliance store (the only package that brings MongoDB.Driver) |
| `Excalibur.Compliance.Postgres` | PostgreSQL compliance store |

## Audit Logging

| Package | Purpose |
|---------|---------|
| `Excalibur.AuditLogging` | Core audit logging framework |
| `Excalibur.AuditLogging.SqlServer` | SQL Server audit store |
| `Excalibur.AuditLogging.Postgres` | PostgreSQL audit store |
| `Excalibur.AuditLogging.Elasticsearch` | Elasticsearch audit store |
| `Excalibur.AuditLogging.Splunk` | Splunk SIEM exporter |
| `Excalibur.AuditLogging.Sentinel` | Microsoft Sentinel SIEM exporter |
| `Excalibur.AuditLogging.Datadog` | Datadog SIEM exporter |
| `Excalibur.AuditLogging.Aws` | AWS CloudWatch audit exporter |
| `Excalibur.AuditLogging.GoogleCloud` | Google Cloud audit exporter |
| `Excalibur.AuditLogging.OpenSearch` | OpenSearch audit store |
| `Excalibur.AuditLogging.Abstractions` | Audit logging interfaces |
| `Excalibur.Security.AuditLogging` | Security-event audit store — `AddSqlSecurityEventStore()` |

## Transports

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Transport.Abstractions` | Transport interfaces |
| `Excalibur.Dispatch.Transport.RabbitMQ` | RabbitMQ transport |
| `Excalibur.Dispatch.Transport.Kafka` | Apache Kafka transport |
| `Excalibur.Dispatch.Transport.AzureServiceBus` | Azure Service Bus transport |
| `Excalibur.Dispatch.Transport.AwsSqs` | AWS SQS transport |
| `Excalibur.Dispatch.Transport.GooglePubSub` | Google Cloud Pub/Sub transport |
| `Excalibur.Dispatch.Transport.Grpc` | gRPC transport |
| `Excalibur.Dispatch.Transport.Pulsar` | Apache Pulsar transport |
| `Excalibur.Dispatch.Transport.Mqtt` | MQTT transport (IoT / edge brokers) |
| `Excalibur.Dispatch.Transport.IbmMq` | IBM MQ transport |

## Serialization

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Serialization.MemoryPack` | MemoryPack binary serialization (opt-in) |
| `Excalibur.Dispatch.Serialization.MessagePack` | MessagePack binary serialization |
| `Excalibur.Dispatch.Serialization.Protobuf` | Protocol Buffers serialization |
| `Excalibur.Dispatch.Serialization.Avro` | Apache Avro serialization |

## Dispatch Hosting

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Hosting.AspNetCore` | ASP.NET Core integration, minimal API bridge |
| `Excalibur.Dispatch.Hosting.AzureFunctions` | Azure Functions hosting |
| `Excalibur.Dispatch.Hosting.AwsLambda` | AWS Lambda hosting |
| `Excalibur.Dispatch.Hosting.GoogleCloudFunctions` | Google Cloud Functions hosting |
| `Excalibur.Dispatch.Hosting.Serverless.Abstractions` | Serverless hosting abstractions |
| `Excalibur.Dispatch.LeaderElection.Abstractions` | Leader election interfaces |
| `Excalibur.Dispatch.ClaimCheck.AwsS3` | AWS S3 claim check storage |
| `Excalibur.Dispatch.ClaimCheck.GoogleCloudStorage` | Google Cloud Storage claim check |

## Excalibur Hosting

| Package | Purpose |
|---------|---------|
| `Excalibur.Hosting` | Core hosting abstractions and composition root |
| `Excalibur.Hosting.Web` | ASP.NET Core web hosting integration |
| `Excalibur.Hosting.Aws` | AWS hosting infrastructure |
| `Excalibur.Hosting.AwsLambda` | AWS Lambda hosting |
| `Excalibur.Hosting.AzureFunctions` | Azure Functions hosting |
| `Excalibur.Hosting.GoogleCloudFunctions` | Google Cloud Functions hosting |
| `Excalibur.Hosting.HealthChecks` | Aggregated health check registration |
| `Excalibur.Hosting.Jobs` | Background job hosting |
| `Excalibur.Hosting.Logging.Serilog` | Serilog structured logging integration |
| `Excalibur.Hosting.Observability` | OpenTelemetry observability integration |

## Source Generators & Analyzers

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.SourceGenerators` | Compile-time handler discovery, AOT support. Not a separate package — bundled into `Excalibur.Dispatch` and active as soon as you reference it. |
| `Excalibur.Dispatch.SourceGenerators.Analyzers` | Build-time code analysis (diagnostics `DISP001`–`DISP006`). Not a separate package — bundled into `Excalibur.Dispatch` and active as soon as you reference it. |
| `Excalibur.Dispatch.Analyzers` | Additional Roslyn analyzers. A separate package: reference it explicitly to enable them. |

## Testing

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Testing` | `DispatchTestHarness`, `MessageContextBuilder` |
| `Excalibur.Dispatch.Testing.Shouldly` | Shouldly assertion extensions |
| `Excalibur.Testing` | Base testing utilities |
| `Excalibur.Testing.Conformance` | Conformance test kits for providers |
| `Excalibur.Testing.Containers` | TestContainers fixtures for provider integration tests |

---

## Excalibur Domain & Data

| Package | Purpose |
|---------|---------|
| `Excalibur.Domain` | `AggregateRoot`, entities, domain building blocks |
| `Excalibur.Application` | Application layer abstractions |
| `Excalibur.Data.Abstractions` | `IDataRequest`, `IDb`, `IUnitOfWork` |
| `Excalibur.Data` | Core data access |
| `Excalibur.Data.SqlServer` | SQL Server data access (Dapper) |
| `Excalibur.Data.Postgres` | PostgreSQL data access |
| `Excalibur.Data.CosmosDb` | Azure Cosmos DB data access |
| `Excalibur.Data.DynamoDb` | AWS DynamoDB data access |
| `Excalibur.Data.MongoDB` | MongoDB data access |
| `Excalibur.Data.ElasticSearch` | Elasticsearch data access |
| `Excalibur.Data.ElasticSearch.Azure` | Azure Key Vault storage for Elasticsearch connection credentials — add only if you back those secrets with Key Vault |
| `Excalibur.Data.Redis` | Redis data access |
| `Excalibur.Data.Spanner` | Google Cloud Spanner data access — `AddSpannerDataProvider()` |
| `Excalibur.Data.Firestore` | Google Firestore data access |
| `Excalibur.Data.InMemory` | In-memory data store (testing) |
| `Excalibur.Data.MySql` | MySQL data access |
| `Excalibur.Data.DataProcessing` | Background data processing |
| `Excalibur.Data.OpenSearch` | OpenSearch data access |
| `Excalibur.Data.IdentityMap` | Identity map pattern for aggregate caching |
| `Excalibur.Data.IdentityMap.SqlServer` | SQL Server identity map store |

## Event Sourcing

| Package | Purpose |
|---------|---------|
| `Excalibur.EventSourcing` | Core event sourcing: repositories, projections, snapshots |
| `Excalibur.EventSourcing.Abstractions` | `IEventStore`, `ISnapshot` interfaces |
| `Excalibur.EventSourcing.SqlServer` | SQL Server event store |
| `Excalibur.EventSourcing.Postgres` | PostgreSQL event store |
| `Excalibur.EventSourcing.CosmosDb` | Cosmos DB event store |
| `Excalibur.EventSourcing.DynamoDb` | DynamoDB event store |
| `Excalibur.EventSourcing.MongoDB` | MongoDB event store |
| `Excalibur.EventSourcing.Firestore` | Firestore event store |
| `Excalibur.EventSourcing.Redis` | Redis event store |
| `Excalibur.EventSourcing.InMemory` | In-memory event store (testing) |
| `Excalibur.EventSourcing.Sqlite` | SQLite event store (lightweight/embedded) |
| `Excalibur.EventSourcing.AwsS3` | AWS S3 event store (cloud object storage) |
| `Excalibur.EventSourcing.AzureBlob` | Azure Blob Storage event store |
| `Excalibur.EventSourcing.Gcs` | Google Cloud Storage event store (not supported under Native AOT) |
| `Excalibur.EventSourcing.Oracle` | Oracle event store |
| `Excalibur.EventSourcing.Handlers` | Aggregate handler registration — `AddAggregateHandler()` |

## Outbox

| Package | Purpose |
|---------|---------|
| `Excalibur.Outbox` | Outbox pattern core |
| `Excalibur.Outbox.SqlServer` | SQL Server outbox store |
| `Excalibur.Outbox.Postgres` | PostgreSQL outbox store |
| `Excalibur.Outbox.CosmosDb` | Cosmos DB outbox store |
| `Excalibur.Outbox.DynamoDb` | DynamoDB outbox store |
| `Excalibur.Outbox.MongoDB` | MongoDB outbox store |
| `Excalibur.Outbox.ElasticSearch` | Elasticsearch outbox store |
| `Excalibur.Outbox.Firestore` | Firestore outbox store |
| `Excalibur.Outbox.Redis` | Redis outbox store |
| `Excalibur.Outbox.InMemory` | In-memory outbox store (testing) |
| `Excalibur.Outbox.Oracle` | Oracle outbox store |
| `Excalibur.Outbox.Marten` | Marten outbox store — `AddMartenOutboxStore()` |

## Inbox

| Package | Purpose |
|---------|---------|
| `Excalibur.Inbox` | Inbox pattern core (idempotent consumer) |
| `Excalibur.Inbox.SqlServer` | SQL Server inbox store |
| `Excalibur.Inbox.Postgres` | PostgreSQL inbox store |
| `Excalibur.Inbox.CosmosDb` | Cosmos DB inbox store |
| `Excalibur.Inbox.DynamoDb` | DynamoDB inbox store |
| `Excalibur.Inbox.MongoDB` | MongoDB inbox store |
| `Excalibur.Inbox.ElasticSearch` | Elasticsearch inbox store |
| `Excalibur.Inbox.Firestore` | Firestore inbox store |
| `Excalibur.Inbox.Redis` | Redis inbox store |
| `Excalibur.Inbox.InMemory` | In-memory inbox store (testing) |
| `Excalibur.Inbox.Oracle` | Oracle inbox store |

## Sagas

| Package | Purpose |
|---------|---------|
| `Excalibur.Saga` | Saga/process manager abstractions |
| `Excalibur.Saga.SqlServer` | SQL Server saga store |
| `Excalibur.Saga.Postgres` | PostgreSQL saga store |
| `Excalibur.Saga.CosmosDb` | Cosmos DB saga store |
| `Excalibur.Saga.DynamoDb` | DynamoDB saga store |
| `Excalibur.Saga.MongoDB` | MongoDB saga store |
| `Excalibur.Saga.Firestore` | Firestore saga store |
| `Excalibur.Saga.Oracle` | Oracle saga store |

## Leader Election

| Package | Purpose |
|---------|---------|
| `Excalibur.LeaderElection` | Leader election abstractions |
| `Excalibur.LeaderElection.SqlServer` | SQL Server leader election |
| `Excalibur.LeaderElection.Postgres` | PostgreSQL leader election |
| `Excalibur.LeaderElection.Redis` | Redis leader election |
| `Excalibur.LeaderElection.MongoDB` | MongoDB leader election |
| `Excalibur.LeaderElection.Consul` | Consul leader election |
| `Excalibur.LeaderElection.Kubernetes` | Kubernetes leader election |
| `Excalibur.LeaderElection.InMemory` | In-memory leader election (testing) |

## Change Data Capture (CDC)

| Package | Purpose |
|---------|---------|
| `Excalibur.Cdc` | CDC core abstractions |
| `Excalibur.Cdc.SqlServer` | SQL Server CDC |
| `Excalibur.Cdc.Postgres` | PostgreSQL CDC |
| `Excalibur.Cdc.CosmosDb` | Cosmos DB change feed |
| `Excalibur.Cdc.DynamoDb` | DynamoDB Streams |
| `Excalibur.Cdc.MongoDB` | MongoDB change streams |
| `Excalibur.Cdc.Firestore` | Firestore listeners |

## Jobs & Scheduling

| Package | Purpose |
|---------|---------|
| `Excalibur.Jobs` | Job scheduling core |
| `Excalibur.Jobs.Abstractions` | Job interfaces |
| `Excalibur.Jobs.SqlServer` | SQL Server job store |
| `Excalibur.Jobs.Redis` | Redis job store |
| `Excalibur.Jobs.Cdc` | CDC-triggered jobs |
| `Excalibur.Jobs.DataProcessing` | Data processing jobs |
| `Excalibur.Jobs.Aws` | AWS job infrastructure |
| `Excalibur.Jobs.Azure` | Azure job infrastructure |
| `Excalibur.Jobs.GoogleCloud` | Google Cloud job infrastructure |

## Authorization (A3)

| Package | Purpose |
|---------|---------|
| `Excalibur.A3` | Full A3 authorization (with database stores) |
| `Excalibur.A3.Core` | Core A3 authorization (in-memory, no DB) |
| `Excalibur.A3.Abstractions` | A3 interfaces |
| `Excalibur.A3.Governance` | Access governance, reviews, separation of duties |
| `Excalibur.A3.Governance.Abstractions` | Governance interfaces |
| `Excalibur.A3.Policy.Opa` | Open Policy Agent (OPA) HTTP adapter |
| `Excalibur.A3.Policy.Cedar` | Cedar policy engine HTTP adapter |
| `Excalibur.A3.AspNetCore` | ASP.NET Core integration: bridges the authenticated request principal into grant evaluation and adds per-request resource scope for controller and minimal-API endpoints |

## Security & Caching (Excalibur)

| Package | Purpose |
|---------|---------|
| `Excalibur.Security` | Security infrastructure |
| `Excalibur.Security.Abstractions` | Security interfaces |
| `Excalibur.Caching` | Excalibur caching layer |

## Tools

| Package | Purpose |
|---------|---------|
| `Excalibur.Migrate.Tool` | Database migration CLI tool |

---

## Migrating from another mediator

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.Compat.MediatR` | MediatR source and interface compatibility — `AddMediatRCompat()` |
| `Excalibur.Dispatch.Compat.MassTransit` | MassTransit consumer compatibility — `AddMassTransitConsumer()` |
| `Excalibur.Dispatch.Migration` | Roslyn analyzers and code fixes that rewrite call sites during a migration |

## Web and Multi-Tenancy

| Package | Purpose |
|---------|---------|
| `Excalibur.Dispatch.AspNetCore` | ASP.NET Core integration — `AddDispatchAspNetCore()`, result-to-HTTP mapping |
| `Excalibur.MultiTenancy` | Tenant resolution and scoping — `AddMultiTenancy()` |

## Workflows

| Package | Purpose |
|---------|---------|
| `Excalibur.Workflows.Abstractions` | Workflow and activity interfaces |
| `Excalibur.Workflows` | Durable workflow engine — `AddWorkflow()`, `AddActivity()` |
| `Excalibur.Workflows.SqlServer` | SQL Server workflow signal inbox — `AddSqlServerWorkflowSignalInbox()` |
| `Excalibur.Workflows.Postgres` | PostgreSQL workflow instance index — `AddPostgresWorkflowInstanceIndex()` |
| `Excalibur.Workflows.MongoDB` | MongoDB workflow instance index — `AddMongoDbWorkflowInstanceIndex()` |

## Operations Dashboard

| Package | Purpose |
|---------|---------|
| `Excalibur.Operations.Dashboard` | Operational dashboard endpoints — `AddDashboard()` |
| `Excalibur.Operations.Dashboard.EventSourcing` | Event-sourcing panels for the dashboard |
| `Excalibur.Operations.Dashboard.Spa` | Static single-page assets for the dashboard |

## Provider Coverage Matrix

Which providers support which features:

| Feature | SQL Server | Postgres | CosmosDB | DynamoDB | MongoDB | Firestore | Redis | Elasticsearch | In-Memory | SQLite | Cloud Storage |
|---------|:---:|:---:|:---:|:---:|:---:|:---:|:---:|:---:|:---:|:---:|:---:|
| Event Store | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | ✓ | ✓ | ✓ (S3, Blob, GCS) |
| Outbox | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | |
| Inbox | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | |
| Sagas | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | | | | |
| Leader Election | ✓ | ✓ | | | ✓ | | ✓ | | ✓ | | |
| CDC | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | | | | |
| Data Access | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | | |
| Identity Map | ✓ | | | | | | | | | | |
| Audit Logging | ✓ | ✓ | | | | | | ✓ | | | |
| Compliance | ✓ | ✓ | | | | | | | | | |
| **Complete Metapackage** | **✓** | **✓** | | | | | | | | | |

---

## Next Steps

- [Pick Your Stack](../pick-your-stack.md) -- Find the right packages for your scenario
- [Package Guide](../package-guide.md) -- Detailed package descriptions and ownership
- [Getting Started](../getting-started/index.md) -- Build your first application
