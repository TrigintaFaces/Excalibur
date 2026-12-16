---
sidebar_position: 6
title: AOT Compatibility Matrix
description: Per-package Native AOT compatibility status for Excalibur
---

# AOT Compatibility Matrix

This page records known public trim/AOT warning contracts, internal suppressions and compatibility metadata for shipping packages. Use it when planning AOT-published applications.

The table identifies known constraints; it is not certification that every path in a package publishes or runs correctly under NativeAOT. A package marked *Not compatible* does not claim general AOT compatibility. Its constraints can come from a dependency or framework code.

For setup instructions and source generator usage, see the [Native AOT Guide](native-aot.md).

## What Native AOT costs

This page answers *which packages publish cleanly*. For *what it costs*, the figures are measured and
published on the [benchmark results page](../performance/competitor-comparison.md#native-aot-dispatch-cost-startup-and-size).
In summary, on the machines and dates stated there:

| Measured | Native AOT | JIT |
|---|---:|---:|
| Mean per typed query dispatch (25 Nov 2026) | 293–332 ns | 2,280–2,995 ns (cold process) |
| Bytes allocated per dispatch | 264 | 264 |
| Time from `Main` to first completed dispatch | 3.5–6.9 ms | 173–365 ms |
| Minimal app executable (24 Nov 2026) | 6.7 MB, self-contained | 4 MB plus the shared runtime |
| Process start to first dispatch, minimal app | median 78 ms | median 437 ms |

Both rows come from single-machine Windows x64 observations, with provenance, commands and caveats on
that page — read them there before quoting a number. They are not guarantees, and no Native AOT
comparison against another messaging framework exists, because the peers cannot be published
ahead-of-time.

---

## How to Read This Matrix

The column describes known warning contracts when trim/AOT analysis is enabled, and constraints that metadata or suppressed diagnostics can hide. Validate the paths your application uses in an actual published binary.

| Status | What it means for your build | What to do |
|--------|------------------------------|------------|
| **Clean** | No public `RequiresDynamicCode` / `RequiresUnreferencedCode` annotation or internal suppression is recorded by these inventories. This does not guarantee a clean publish. | Publish and exercise your application's paths. |
| **Warns you** | Exported declarations carry trim/AOT warning annotations. Some are conservative interface contracts rather than reflective operations in every implementation. | Read the warning and use an appropriate alternative. A suppression requires evidence for the specific configuration. |
| **Doesn't warn you** | Known internal suppressions can hide diagnostics for particular reflection paths. | Other diagnostics may still appear. Review suppressions, publish a native binary and exercise the configured paths. |
| **Not compatible** | `IsAotCompatible=false`. The package does not claim ahead-of-time compatibility — usually a blocking dependency, sometimes reflection in its own code. |
| **N/A** | Tooling package (analyzer, source generator) — runs at compile time, not at runtime. |

---

## Dispatch Packages

### Core

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch` | Warns you | Discovered handlers dispatch through source-generated typed invokers (`PrecompiledDirectActionDispatch`). Annotated declarations include `ContextValidationDispatchBuilderExtensions.UseContextValidation`, `ContextValidationServiceCollectionExtensions.AddContextValidation`, `DeliveryServiceCollectionExtensions.AddInboxOptions` and 38 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Abstractions` | Warns you | Interface methods carry warning contracts for their implementations. Annotated declarations include `IFencedOutboxStore.GetUnsentMessagesAsync`, `IOutboxDispatcher.RunOutboxDispatchAsync`, `IOutboxProcessor.DispatchPendingMessagesAsync` and 12 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.CloudEvents` | Warns you | The `AddCloudEvents` overload without `IJsonTypeInfoResolver` and the `CloudEventContentTypes` formatter/serialization helpers carry trim/dynamic-code warning contracts. Use the resolver overload with generated metadata covering your payload types, then publish and exercise the configured paths. |
| `Excalibur.Dispatch.Patterns` | Warns you | Annotated declarations include `ClaimCheck.ClaimCheckMessageSerializer`, `ClaimCheckServiceCollectionExtensions.AddClaimCheck`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Patterns.Azure` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddAzureBlobClaimCheck`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `AzurePatternsServiceCollectionExtensions.AddAzureBlobClaimCheck`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Patterns.ClaimCheck.InMemory` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddInMemoryClaimCheck`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `InMemoryClaimCheckServiceCollectionExtensions.AddInMemoryClaimCheck`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Patterns.Hosting.Json` | Doesn't warn you | |
| `Excalibur.Dispatch.AgentTools` | Clean | |
| `Excalibur.Dispatch.AgentTools.AspNetCore` | Clean | |

### Middleware and Pipeline

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Caching` | Warns you | The warning you see comes from HybridCache rather than this package's own surface. `AddDispatchCaching()`, `AddCachePolicy` and `UseCaching()` carry no trimming or dynamic-code requirement; add a source-generated context to `CacheOptions.SerializerOptions` and implement `ICacheable<T>` on cached actions. The configuration-binding overloads still carry one. Microsoft.Extensions.Caching.Hybrid 10.5.0 reports its own trimming warnings from the default serializer factory `AddHybridCache()` registers; see [Serialization, trimming and Native AOT](../performance/caching.md#serialization-trimming-and-native-aot). |
| `Excalibur.Dispatch.Resilience.Polly` | Warns you | Verify the selected Polly version and configured resilience paths. Annotated declarations include `DispatchBuilderResilienceExtensions.UseResilience`, `PollyResilienceServiceCollectionExtensions.AddPollyResilience`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Validation.FluentValidation` | Warns you | Dual-path: `AotFluentValidatorResolver` + source-gen `IAotValidationDispatcher`. Annotated declarations include `FluentValidationServiceCollectionExtensions.WithFluentValidation`. Other paths still require their own trim/AOT validation. |

### Serialization

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Serialization.MemoryPack` | Clean | MemoryPack uses source generation. This package declares no trim or dynamic-code requirement and records no internal AOT suppression, so there is nothing of ours suppressed here for you to review. That is a statement about this package's own declarations, not a certification of the MemoryPack library: validate a trimmed or Native AOT host against the paths you actually use. |
| `Excalibur.Dispatch.Serialization.Avro` | **Not compatible** | Apache.Avro reflects to create records and parses schemas with Newtonsoft.Json |
| `Excalibur.Dispatch.Serialization.MessagePack` | **Not compatible** | MessagePack-CSharp 3.x warns under trimming and AOT even with its generated resolver |
| `Excalibur.Dispatch.Serialization.Protobuf` | Warns you | Verify the selected Google.Protobuf version and generated-message serialization paths. Annotated declarations include `Protobuf.ProtobufSerializer`. Other paths still require their own trim/AOT validation. |

### Transport

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Transport.Abstractions` | Clean | `CloudEventEncoderAdapter<TOutbound>` forwards to the registered `ICloudEventEncoder<TOutbound>`. CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. The encoder interface itself carries no trim/AOT annotation: an annotation on an interface member must be matched by every implementation, which would propagate it to every transport and from there to you. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Transport.RabbitMQ` | Warns you | CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. This package records no internal AOT suppression, so the reflective paths are the annotated ones — the compiler names them at your call site rather than leaving them silent. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Transport.AwsSqs` | Doesn't warn you | CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. This package records baselined internal AOT suppressions on other paths, so review them for the paths you use. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Transport.AzureServiceBus` | Warns you | `MessageDeserializerRegistry` typed pattern. CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. This package records no internal AOT suppression, so the reflective paths are the annotated ones — the compiler names them at your call site rather than leaving them silent. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Transport.GooglePubSub` | **Not compatible** | Google Cloud SDK dependency uses reflection, which is why this package is not compatible regardless of CloudEvents. CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. |
| `Excalibur.Dispatch.Transport.Kafka` | **Not compatible** | Confluent.Kafka SchemaRegistry uses `Activator.CreateInstance`, which is why this package is not compatible regardless of CloudEvents. CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. |
| `Excalibur.Dispatch.Transport.Grpc` | Warns you | `GrpcJsonSerializerContext` source-gen JSON for all 10 transport types. The paths that are not source-generated carry their requirement as a declaration, so the compiler names them at your call site; this package records no internal AOT suppression. |

### Hosting

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Aspire` | Clean | |
| `Excalibur.Dispatch.Hosting.AspNetCore` | Warns you | The endpoint helpers that bind a request type with `[AsParameters]` are annotated: `EndpointRouteBuilderExtensions.DispatchDeleteAction`, `EndpointRouteBuilderExtensions.DispatchGetAction`, `EndpointRouteBuilderExtensions.DispatchPostAction` and 3 more. `DispatchPostBodyAction` and every overload that takes an `actionBinder` or `eventBinder` are not, and are verified by a Native AOT publish and run; see [Minimal API Hosting Bridge](../deployment/minimal-api-bridge.md#native-aot-and-trimming). Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Hosting.AwsLambda` | Warns you | Annotated declarations include `AwsLambdaServiceCollectionExtensions.AddAwsLambdaServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Hosting.AzureFunctions` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddAzureFunctionsServerless`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `AzureFunctionsServiceCollectionExtensions.AddAzureFunctionsServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Hosting.GoogleCloudFunctions` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddGoogleCloudFunctionsServerless`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `GoogleCloudFunctionsServiceCollectionExtensions.AddGoogleCloudFunctionsServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Hosting.Grpc` | Clean | |
| `Excalibur.Dispatch.Hosting.Serverless.Abstractions` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddServerlessHosting`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `ServerlessServiceCollectionExtensions.AddServerlessHosting`. Other paths still require their own trim/AOT validation. |

### Observability

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Observability` | Warns you | Uses `System.Diagnostics` (OTel-aligned). Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `ContextTraceEnricher.CreateContextOperationSpan`, `ContextTraceEnricher.EnrichActivity`, `DispatchBuilderObservabilityExtensions.UseObservability` and 2 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Observability.Aws` | Clean | |

### Security

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Security` | Warns you | Annotated declarations include `Argon2ServiceCollectionExtensions.AddPasswordHasher`, `SecurityExcaliburBuilderExtensions.UseSecurity`, `SecurityMiddlewareExtensions.AddDispatchSecurityMiddleware` and 7 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Security.Aws` | **Not compatible** | Recorded dependency concern; verify the selected SDK version and application paths. This row does not establish a current native link failure. |
| `Excalibur.Security.Azure` | Clean | |
| `Excalibur.Security.Redis` | Clean | |
| `Excalibur.Security.SqlServer` | Clean | |

### Compliance

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Compliance.Abstractions` | Warns you | |
| `Excalibur.Compliance` | Warns you | The public paths listed here carry trim/AOT warning contracts. Annotated declarations include `EncryptionDecryptionService.ExportDecryptedAsync`, `GdprServiceCollectionExtensions.AddRetentionPoliciesFromAssembly`, `RegexDataMasker.MaskObject`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Compliance.Aws` | **Not compatible** | AWS KMS SDK dependency |
| `Excalibur.Compliance.Azure` | Doesn't warn you | |
| `Excalibur.Compliance.Vault` | Clean | |

### Audit Logging

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.AuditLogging` | Clean | |
| `Excalibur.AuditLogging.Aws` | Clean | |
| `Excalibur.AuditLogging.Datadog` | Clean | |
| `Excalibur.AuditLogging.Elasticsearch` | Clean | |
| `Excalibur.AuditLogging.GoogleCloud` | Clean | |
| `Excalibur.AuditLogging.OpenSearch` | Clean | |
| `Excalibur.AuditLogging.Postgres` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddPostgresAuditStore`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `PostgresAuditServiceCollectionExtensions.AddPostgresAuditStore`. Other paths still require their own trim/AOT validation. |
| `Excalibur.AuditLogging.Sentinel` | Clean | |
| `Excalibur.AuditLogging.Splunk` | Clean | |
| `Excalibur.AuditLogging.SqlServer` | Clean | |

### Claim Check

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.ClaimCheck.AwsS3` | **Not compatible** | AWS S3 SDK dependency |
| `Excalibur.Dispatch.ClaimCheck.GoogleCloudStorage` | **Not compatible** | Google Cloud Storage SDK dependency |

### Leader Election

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.LeaderElection.Abstractions` | Clean | |

### Testing

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.Testing` | Warns you | Annotated declarations include `DispatchTestHarness.CreateAsyncScope`, `DispatchTestHarness.CreateScope`, `DispatchTestHarness.Dispatcher` and 1 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Testing.Shouldly` | Clean | |

### Tooling (compile-time only)

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch` (bundled generator) | N/A | Roslyn source generator (netstandard2.0) |
| `Excalibur.Dispatch` (bundled analyzer) | N/A | Roslyn analyzer (netstandard2.0) |
| `Excalibur.Dispatch.Analyzers` | N/A | Roslyn analyzer (netstandard2.0) |

---

## Excalibur Packages

### Domain and Data Access

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Domain` | Warns you | Annotated declarations include `BoundedContextServiceCollectionExtensions.AddBoundedContextEnforcement`, `DefaultBoundedContextValidator.#ctor`, `DefaultBoundedContextValidator.ValidateAsync` and 3 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Application` | Warns you | Annotated declarations include `ExcaliburApplicationServiceCollectionExtensions.AddActivities`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.Abstractions` | Clean | |
| `Excalibur.Data` | Warns you | Annotated declarations include `Serialization.ExcaliburJsonSerializerOptions`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.InMemory` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `InMemoryPersistenceProvider.InitializeAsync`, `InMemoryPersistenceProvider.PersistToDiskAsync`, `InMemoryServiceCollectionExtensions.AddExcaliburInMemory`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.SqlServer` | Warns you | Verify the selected Dapper integration and generated or reflection-based mapping paths. The dead-letter property bag uses a source-generated JSON context; configuration-binding registration can still warn. Annotated path: `AddSqlServerPersistence`. Annotated declarations include `SqlServerPersistenceExtensions.AddSqlServerPersistence`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.Postgres` | Warns you | Verify the selected Dapper integration and generated or reflection-based mapping paths. The dead-letter property bag uses a source-generated JSON context; configuration-binding registration can still warn. Annotated declarations include `PostgresPersistenceServiceCollectionExtensions.AddPostgresPersistence`, `PostgresPersistenceServiceCollectionExtensions.AddPostgresPersistenceFromSection`, `PostgresServiceCollectionExtensions.AddPostgresDeadLetterStore`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.MySql` | Clean | |
| `Excalibur.Data.MongoDB` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `MongoDbMaterializedViewStore.GetAsync`, `MongoDbMaterializedViewStore.SaveAsync`, `MongoDbMaterializedViewStore.SaveViewAndPositionAsync` and 9 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.Redis` | Clean | |
| `Excalibur.Data.ElasticSearch` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `ElasticSearchMaterializedViewStore.GetAsync`, `ElasticSearchMaterializedViewStore.SaveAsync`, `ElasticSearchProjectionStore.GetByIdAsync` and 36 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.ElasticSearch.Azure` | Warns you | `AddAzureKeyVaultCredentialStorage` is annotated, so the diagnostic surfaces at your call site rather than in this package's own build. Annotated declarations include `ElasticsearchAzureServiceCollectionExtensions.AddAzureKeyVaultCredentialStorage`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.DataProcessing` | Warns you | Annotated declarations include `DataProcessingBuilderExtensions.AddProcessorsFromAssembly`, `DataProcessingBuilderExtensions.AddRecordHandlersFromAssembly`, `DataProcessingServiceCollectionExtensions.AddDataProcessing`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Data.CosmosDb` | **Not compatible** | CosmosDB SDK uses `Expression.Compile()` |
| `Excalibur.Data.DynamoDb` | **Not compatible** | DynamoDB SDK reflection-based marshalling |
| `Excalibur.Data.Firestore` | **Not compatible** | Firestore SDK uses reflection |
| `Excalibur.Data.OpenSearch` | **Not compatible** | OpenSearch SDK dependency |

### Event Sourcing

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.EventSourcing.Abstractions` | Warns you | Annotated declarations include `IAtomicMaterializedViewStore.SaveViewAndPositionAsync`, `ICursorProjectionStore.QueryCursorAsync`, `IDistinctValuesProjectionStore.DistinctValuesAsync` and 21 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.EventSourcing` | Warns you | Annotated declarations include `CompositeSnapshotStrategy.ShouldCreateSnapshot`, `EncryptingProjectionStoreDecorator.GetByIdAsync`, `EncryptingProjectionStoreDecorator.QueryAsync` and 32 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.EventSourcing.InMemory` | Clean | Declares no trim or dynamic-code requirement and records no internal AOT suppression. |
| `Excalibur.EventSourcing.SqlServer` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `SqlServerMaterializedViewStore.GetAsync`, `SqlServerMaterializedViewStore.SaveAsync`, `SqlServerMaterializedViewStore.SaveViewAndPositionAsync` and 9 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.EventSourcing.Postgres` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `PostgresMaterializedViewStore.GetAsync`, `PostgresMaterializedViewStore.SaveAsync`, `PostgresMaterializedViewStore.SaveViewAndPositionAsync` and 8 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.EventSourcing.MongoDB` | Clean | Declares no trim or dynamic-code requirement and records no internal AOT suppression. That is a statement about this package's own declarations and not about the MongoDB driver, whose BSON serialization is reflection-based: validate a trimmed or Native AOT host against the paths you actually use. |
| `Excalibur.EventSourcing.Redis` | Doesn't warn you | Review this package's warning contracts and internal suppressions for the paths you use. |
| `Excalibur.EventSourcing.Sqlite` | Warns you | Annotated path: the `IConfiguration`-binding overload of `UseSqlite`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `SqliteEventSourcingServiceCollectionExtensions.UseSqlite`. Other paths still require their own trim/AOT validation. |
| `Excalibur.EventSourcing.AwsS3` | Clean | Options are bound from configuration by generated code. |
| `Excalibur.EventSourcing.AzureBlob` | Clean | Options are bound from configuration by generated code. |
| `Excalibur.EventSourcing.Gcs` | **Not compatible** | The Google Cloud Storage client library builds each request by reflection. `UseGcsColdEventStore` declares it and refuses to register on a host without dynamic code. Use the AWS S3 or Azure Blob cold store. |
| `Excalibur.EventSourcing.CosmosDb` | **Not compatible** | CosmosDB SDK dependency |
| `Excalibur.EventSourcing.DynamoDb` | **Not compatible** | DynamoDB SDK dependency |
| `Excalibur.EventSourcing.Firestore` | **Not compatible** | Firestore SDK dependency |

### Outbox

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Outbox` | Warns you | Annotated declarations include `MessageOutbox.RunOutboxDispatchAsync`, `MultiTransportOutboxServiceCollectionExtensions.AddMultiTransportOutbox`, `OutboxExcaliburBuilderExtensions.AddOutbox` and 3 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.InMemory` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `InMemoryOutboxStore.EnqueueAsync`, `InMemoryOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.SqlServer` | Warns you | Review this package's warning contracts and internal suppressions for the paths you use. Annotated declarations include `SqlServerOutboxStore.EnqueueAsync`, `SqlServerOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.Postgres` | Warns you | Annotated declarations include `PostgresOutboxStore.EnqueueAsync`, `PostgresOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.Redis` | Warns you | Annotated declarations include `RedisOutboxStore.EnqueueAsync`, `RedisOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.ElasticSearch` | Warns you | Annotated declarations include `ElasticsearchOutboxStore.EnqueueAsync`, `ElasticsearchOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Outbox.CosmosDb` | **Not compatible** | CosmosDB SDK dependency |
| `Excalibur.Outbox.DynamoDb` | **Not compatible** | DynamoDB SDK dependency |
| `Excalibur.Outbox.Firestore` | **Not compatible** | Firestore SDK dependency |
| `Excalibur.Outbox.MongoDB` | **Not compatible** | Current provider default BSON mapping depends on runtime metadata and generic serializer construction; provider NativeAOT compatibility is unverified. Construction and registration retain analyzer warnings. |

### Inbox

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Inbox` | Clean | |
| `Excalibur.Inbox.InMemory` | Clean | |
| `Excalibur.Inbox.SqlServer` | Doesn't warn you | `UseSqlServer` no longer binds configuration for you, so that registration does not perform reflective binding. To read options from configuration, call `services.AddOptions<SqlServerInboxOptions>().BindConfiguration("Section:Path")` alongside the registration — binding is reflective, so the trim/AOT warning belongs at your own call site where the trimmer can see it. |
| `Excalibur.Inbox.Postgres` | Doesn't warn you | |
| `Excalibur.Inbox.Redis` | Doesn't warn you | |
| `Excalibur.Inbox.ElasticSearch` | Doesn't warn you | |
| `Excalibur.Inbox.MongoDB` | Clean | |
| `Excalibur.Inbox.DynamoDb` | **Not compatible** | Ships `Excalibur.Data.DynamoDb`, which is not AOT-compatible |
| `Excalibur.Inbox.Firestore` | **Not compatible** | Ships `Excalibur.Data.Firestore`, which is not AOT-compatible |
| `Excalibur.Inbox.CosmosDb` | **Not compatible** | CosmosDB SDK dependency |

### Saga

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Saga` | Warns you | Source-gen registry population via `IPostConfigureOptions` pattern. Annotated declarations include `SagaBase.RequestTimeoutAsync`, `SagaBase.SerializeTimeoutData`, `SagaCoordinator.HandleEventInternalAsync` and 3 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Saga.SqlServer` | Warns you | Annotated declarations include `SagaBuilderSqlServerExtensions.UseSqlServer`, `SaveSagaRequest.#ctor`, `SqlServerSagaExtensions.AddSqlServerSagaStore` and 2 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Saga.Postgres` | Warns you | Annotated declarations include `PostgresSagaExtensions.AddPostgresSagaStore`, `PostgresSagaStore.SaveAsync`, `SagaBuilderPostgresExtensions.UsePostgres` and 1 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Saga.MongoDB` | Warns you | Annotated path: `SaveAsync` — saga state is serialized with a reflection-based serializer. Annotated declarations include `MongoDbSagaStore.SaveAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Saga.DynamoDb` | **Not compatible** | Ships `Excalibur.Data.DynamoDb`, which is not AOT-compatible |
| `Excalibur.Saga.Firestore` | **Not compatible** | Ships `Excalibur.Data.Firestore`, which is not AOT-compatible |
| `Excalibur.Saga.CosmosDb` | **Not compatible** | CosmosDB SDK dependency |

### CDC (Change Data Capture)

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Cdc` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddCdcHealthCheck`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `CdcHealthChecksBuilderExtensions.AddCdcHealthCheck`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Cdc.SqlServer` | Warns you | Annotated declarations include `DataChangeHandlerCdcBuilderExtensions.AddDataChangeHandlersFromAssembly`, `DataChangeHandlerServiceCollectionExtensions.AddDataChangeHandlersFromAssembly`, `SqlServerCdcHealthChecksBuilderExtensions.AddCdcHealthCheck`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Cdc.Postgres` | Warns you | Annotated path: `UsePostgres` — its only overload. The annotation covers the configuration-binding path the builder exposes, so the call site warns even when you configure in code. Annotated declarations include `CdcBuilderPostgresExtensions.UsePostgres`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Cdc.MongoDB` | Clean | |
| `Excalibur.Cdc.DynamoDb` | **Not compatible** | Ships `Excalibur.Data.DynamoDb`, which is not AOT-compatible |
| `Excalibur.Cdc.Firestore` | **Not compatible** | Ships `Excalibur.Data.Firestore`, which is not AOT-compatible |
| `Excalibur.Cdc.CosmosDb` | **Not compatible** | CosmosDB SDK dependency |

### Leader Election

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.LeaderElection` | Warns you | Annotated declarations include `LeaderElectionWatchServiceCollectionExtensions.AddLeaderElectionWatcher`. Other paths still require their own trim/AOT validation. |
| `Excalibur.LeaderElection.InMemory` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddInMemoryLeaderElection`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `InMemoryLeaderElectionServiceCollectionExtensions.AddInMemoryLeaderElection`. Other paths still require their own trim/AOT validation. |
| `Excalibur.LeaderElection.SqlServer` | Clean | `UseSqlServer` no longer binds configuration for you, so that registration does not perform reflective binding. To read options from configuration, call `services.AddOptions<SqlServerLeaderElectionOptions>().BindConfiguration("Section:Path")` alongside the registration — binding is reflective, so the trim/AOT warning belongs at your own call site where the trimmer can see it. |
| `Excalibur.LeaderElection.Postgres` | Clean | `UsePostgres` no longer binds configuration for you, so that registration does not perform reflective binding. To read options from configuration, call `services.AddOptions<PostgresLeaderElectionOptions>().BindConfiguration("Section:Path")` alongside the registration — binding is reflective, so the trim/AOT warning belongs at your own call site where the trimmer can see it. |
| `Excalibur.LeaderElection.Redis` | Clean | A Windows NativeAOT consumer has exercised the public registration, real Redis renewals, successive fenced tenures, stale-token rejection and joined shutdown with reflection-based JSON disabled. This does not certify every Redis deployment or authentication configuration. |
| `Excalibur.LeaderElection.MongoDB` | Clean | |
| `Excalibur.LeaderElection.Consul` | **Not compatible** | Consul SDK dependency |
| `Excalibur.LeaderElection.Kubernetes` | **Not compatible** | Kubernetes SDK dependency |

Windows NativeAOT consumers have also exercised the public PostgreSQL and SQL Server registrations with real databases: successive fenced tenures, renewal beyond the initial local deadline, independent-session lock exclusion, joined shutdown, and fencing-counter durability while a caller's business transaction rolls back. Both consumers disable reflection-based JSON serialization. The PostgreSQL publish emitted no raw trim/AOT warnings. The SQL Server publish retained existing member-specific upstream SqlClient/runtime warnings accepted by the repository baseline; its successful runtime check does not establish warning-free support for every SqlClient feature. Validate your own authentication, diagnostic, data-type and deployment paths separately.

### Hosting

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Hosting` | Warns you | Annotated declarations include `DispatchHealthChecksBuilderExtensions.AddExcaliburHealthChecks`, `ExcaliburBuilderContextExtensions.ScanAssemblies`, `ExcaliburBuilderDispatchExtensions.AddDispatch`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Hosting.Web` | Clean | |
| `Excalibur.Hosting.Aws` | Clean | |
| `Excalibur.Hosting.AwsLambda` | Warns you | Annotated declarations include `ExcaliburAwsLambdaServiceCollectionExtensions.AddExcaliburAwsLambdaServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Hosting.AzureFunctions` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddExcaliburAzureFunctionsServerless`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `ExcaliburAzureFunctionsServiceCollectionExtensions.AddExcaliburAzureFunctionsServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Hosting.GoogleCloudFunctions` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddExcaliburGoogleCloudFunctionsServerless`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `ExcaliburGoogleCloudFunctionsServiceCollectionExtensions.AddExcaliburGoogleCloudFunctionsServerless`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Hosting.HealthChecks` | Warns you | Annotated declarations include `ExcaliburHealthChecksApplicationExtensions.UseExcaliburHealthChecks`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Hosting.Jobs` | **Not compatible** | Ships `Excalibur.Jobs`, which is not AOT-compatible |
| `Excalibur.Hosting.Observability` | Clean | |
| `Excalibur.Hosting.Logging.Serilog` | Clean | |

### A3 (Authentication, Authorization, Audit)

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.A3` | Warns you | Annotated declarations include `A3ServiceCollectionExtensions.AddA3DispatchServices`, `A3ServiceCollectionExtensions.AddExcaliburA3`, `AuditExcaliburBuilderExtensions.AddAudit` and 2 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.A3.Abstractions` | Clean | |
| `Excalibur.A3.AspNetCore` | Clean | |
| `Excalibur.A3.Core` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddRoles`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `RoleServiceCollectionExtensions.AddRoles`. Other paths still require their own trim/AOT validation. |
| `Excalibur.A3.Governance` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddOrphanedAccessDetection`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `OrphanedAccessGovernanceBuilderExtensions.AddOrphanedAccessDetection`. Other paths still require their own trim/AOT validation. |
| `Excalibur.A3.Governance.Abstractions` | Clean | |
| `Excalibur.A3.Policy.Cedar` | Clean | |
| `Excalibur.A3.Policy.Opa` | Clean | |

### Security and Compliance

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Security.Abstractions` | Clean | |
| `Excalibur.Compliance.SqlServer` | Warns you | Annotated path: the `IConfiguration`-binding overload of `AddSqlServerKeyEscrow`, which reflects over the options type. The overload taking options in code avoids that configuration-binding path. Annotated declarations include `SqlServerKeyEscrowServiceCollectionExtensions.AddSqlServerKeyEscrow`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Compliance.Postgres` | Clean | |
| `Excalibur.Caching` | **Not compatible** | Recorded package declaration; verify selected serializers and dependency paths. See the separate [Dispatch caching probe's scoped HybridCache default-serializer failure](../performance/caching.md); it does not certify or reject every configuration of this package. |

### Jobs

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Jobs` | **Not compatible** | The projection-rebuild and outbox jobs drive reflective paths; the requirement is annotated at the members that do it |
| `Excalibur.Jobs.Abstractions` | Warns you | |
| `Excalibur.Jobs.Aws` | Clean | |
| `Excalibur.Jobs.Azure` | Clean | |
| `Excalibur.Jobs.Cdc` | **Not compatible** | Ships `Excalibur.Jobs`, which is not AOT-compatible |
| `Excalibur.Jobs.DataProcessing` | **Not compatible** | Ships `Excalibur.Jobs`, which is not AOT-compatible |
| `Excalibur.Jobs.GoogleCloud` | Clean | |
| `Excalibur.Jobs.Redis` | Warns you | Annotated declarations include `RedisJobCoordinator.DistributeJobAsync`, `RedisJobCoordinator.ReportJobCompletionAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Jobs.SqlServer` | **Not compatible** | Ships `Excalibur.Jobs`, which is not AOT-compatible |

### Testing

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Testing` | Clean | |
| `Excalibur.Testing.Conformance` | Warns you | Some kit declarations now carry a trimming or dynamic-code requirement, so you are told at the call site where a kit needs reflection. *(This row read `Clean` with the note "the kits declare no trim/AOT warning contract and record no suppression" until 2026-12-04; both halves of that had stopped being true.)* The status remains a statement about this package's own surface only: the kits read stored data back through the store under test, which may deserialize reflectively, and a trimmed test host remains an unsupported configuration. Validate the store you are testing, not these kits. |

### Tools

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Migrate.Tool` | Doesn't warn you | |

---

## Metapackages

| Package | AOT Status | Notes |
|---------|-----------|-------|
| `Excalibur.Dispatch.RabbitMQ` | Warns you | The single entry point is annotated, so there is no unannotated path to avoid Annotated declarations include `DispatchRabbitMQServiceCollectionExtensions.AddDispatchRabbitMQ`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Aws` | Warns you | The single entry point is annotated, so there is no unannotated path to avoid Annotated declarations include `DispatchAwsServiceCollectionExtensions.AddDispatchAws`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Azure` | Warns you | The single entry point is annotated, so there is no unannotated path to avoid Annotated declarations include `DispatchAzureServiceCollectionExtensions.AddDispatchAzure`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Kafka` | **Not compatible** | Ships `Excalibur.Dispatch.Transport.Kafka`, which is not AOT-compatible |
| `Excalibur.Dispatch.Postgres` | Warns you | Annotated declarations include `DispatchPostgresServiceCollectionExtensions.AddDispatchWithPostgres`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.SqlServer` | Warns you | Registers an outbox, which serializes payloads reflectively. The single entry point is annotated, so there is no unannotated path to avoid Annotated declarations include `DispatchSqlServerServiceCollectionExtensions.AddDispatchWithSqlServer`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Postgres` | Warns you | Annotated declarations include `ExcaliburPostgresServiceCollectionExtensions.AddExcaliburPostgres`. Other paths still require their own trim/AOT validation. |
| `Excalibur.SqlServer` | Warns you | Registers an outbox, which serializes payloads reflectively. Both entry points are annotated, so there is no unannotated path to avoid Annotated declarations include `ExcaliburSqlServerServiceCollectionExtensions.AddExcaliburSqlServer`. Other paths still require their own trim/AOT validation. |

---

## Dependency Constraints to Verify

The following matrix records dependency paths that require verification for the versions selected by your application. It is not proof that every path in a dependency is compatible or incompatible with NativeAOT. Publish and execute the paths you use, and inspect their trimming and AOT diagnostics.

| Dependency | Path to Verify | Related Packages |
|------------|----------------|-------------------|
| Azure CosmosDB SDK | `Expression.Compile()` in LINQ provider | CosmosDb data, event sourcing, outbox, inbox, saga, CDC |
| AWS DynamoDB SDK | Reflection-based marshalling | DynamoDb data, event sourcing, outbox |
| Google Firestore SDK | Reflection-based serialization | Firestore data, event sourcing, outbox |
| Confluent.Kafka | `Activator.CreateInstance` for schema strategies | Kafka transport |
| FluentValidation | `Expression.Compile()` for validators | FluentValidation middleware |
| Apache.Avro | Reflection to resolve and create records; Newtonsoft.Json schema parsing | Avro serialization |
| MessagePack-CSharp | Reflection.Emit and `MakeGenericType` in resolvers reachable from every serialize call (3.x) | MessagePack serialization |
| protobuf-net | `Expression.Compile()` | *(none currently — `Excalibur.Dispatch.Serialization.Protobuf` uses Google.Protobuf; verify the selected generated-message and serialization paths)* |
| OpenSearch SDK | Reflection-based serialization | OpenSearch data |
| Consul SDK | Reflection-based HTTP client | Consul leader election |
| Kubernetes SDK | Reflection-based client | Kubernetes leader election |

Recheck these constraints when dependency versions or application paths change.

---

## Consumer Checklist

To publish an AOT application with Excalibur:

1. **Review known package constraints** using the matrix above, then publish and execute your application’s selected paths
2. **Add source generators** to your project:
   ```xml
   <!-- The generators and DISP analyzers are bundled in Excalibur.Dispatch; no extra reference needed. -->
   <PackageReference Include="Excalibur.Dispatch" />
   ```
3. **Create a `JsonSerializerContext`** for your application types (see [Native AOT Guide](native-aot.md#json-serialization))
4. **Mark handlers with `[AutoRegister]`** for compile-time DI registration
5. **Publish with AOT** for your target runtime (this example uses Linux x64):
   ```bash
   dotnet publish -c Release -r linux-x64 -p:PublishAot=true
   ```
6. **Check for warnings** — and know what their absence does and does not prove.

   Zero IL2xxx/IL3xxx warnings is useful evidence for the paths analyzed by the toolchain, but does
   not certify a package or application as AOT compatible. An annotation can be missing, a suppression
   can hide a warning, and an unexercised runtime path can still fail. For every package status, run
   the published native binary and exercise the application paths you depend on. Review suppressed
   paths especially carefully for a **Doesn't warn you** package.

7. **For any package in the "Doesn't warn you" column, test the binary, not the build log.** Run the
   published ahead-of-time output and exercise the paths you depend on. Known internal suppressions
   can hide diagnostics for those paths; other call sites or dependencies may still produce warnings.

For a **Warns you** package, `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]` propagate the warning
to your call site, so you can make the decision where you can see it. That propagation is what the
**Doesn't warn you** column is telling you that you will not get.


## Additional Packages

These additional package entries combine recorded compatibility metadata, public warning
annotations and internal suppressions. They are not native execution certificates.

| Package | AOT Status | Notes |
|---------|------------|-------|
| `Excalibur.Dispatch.Compat.MassTransit` | Clean |  |
| `Excalibur.Dispatch.Compat.MediatR` | Clean | `AddMediatRCompat` registers a fixed set of adapters and needs no reflection over consumer types, so no exported warning contract is recorded for that adapter registration. |
| `Excalibur.Dispatch.Migration` | **Not compatible** |  |
| `Excalibur.Dispatch.Transport.IbmMq` | **Not compatible** | NOT compatible. The IBM MQ managed client uses runtime reflection and dynamic assembly loading. |
| `Excalibur.Dispatch.Transport.Mqtt` | Clean | CloudEvents payload serialization is reflection-free when you register it with the `AddCloudEvents(IJsonTypeInfoResolver)` overload, which composes your source-generated context; the parameterless overload is the reflective path and carries the warning at your call site. The named sender supports binary and structured CloudEvents. The NativeAOT sample verifies both outbound modes against a real local broker with generated payload metadata and reflection-based JSON disabled. Other paths still require their own trim/AOT validation. |
| `Excalibur.Dispatch.Transport.Pulsar` | Clean |  |
| `Excalibur.AuditLogging.Abstractions` | Clean |  |
| `Excalibur.Compliance.MongoDb` | Clean |  |
| `Excalibur.Compliance.Pdf` | **Not compatible** |  |
| `Excalibur.Data.IdentityMap.SqlServer` | Clean | `UseSqlServer` no longer binds configuration for you, so that registration does not perform reflective binding. To read options from configuration, call `services.AddOptions<SqlServerIdentityMapOptions>().BindConfiguration("Section:Path")` alongside the registration — binding is reflective, so the trim/AOT warning belongs at your own call site where the trimmer can see it. |
| `Excalibur.Data.IdentityMap` | Clean |  |
| `Excalibur.Data.Spanner` | **Not compatible** | NOT compatible. Google.Cloud.Spanner.Data uses gRPC + reflection-based value conversion. |
| `Excalibur.EventSourcing.Handlers` | Clean |  |
| `Excalibur.EventSourcing.Oracle` | Doesn't warn you | Review this package's warning contracts and internal suppressions for the paths you use. |
| `Excalibur.Inbox.Oracle` | Doesn't warn you | `UseOracle` no longer binds configuration for you, so that registration does not perform reflective binding. To read options from configuration, call `services.AddOptions<OracleInboxOptions>().BindConfiguration("Section:Path")` alongside the registration — binding is reflective, so the trim/AOT warning belongs at your own call site where the trimmer can see it. |
| `Excalibur.MultiTenancy` | **Not compatible** | Row-discriminator decoration of open-generic IProjectionStore&lt;T&gt; uses reflective MakeGenericType over the DI descriptor set; verify the required closed generic instantiations and metadata for that composition. |
| `Excalibur.Operations.Dashboard.EventSourcing` | Clean |  |
| `Excalibur.Operations.Dashboard.Spa` | Clean |  |
| `Excalibur.Operations.Dashboard` | Clean |  |
| `Excalibur.Outbox.Marten` | **Not compatible** | Marten 9 supports NativeAOT configurations upstream; this provider does not claim compatibility for its internal document-mapping path. Construction and registration retain analyzer warnings. |
| `Excalibur.Outbox.Oracle` | Warns you | Annotated declarations include `OracleOutboxStore.EnqueueAsync`, `OracleOutboxStore.GetUnsentMessagesAsync`. Other paths still require their own trim/AOT validation. |
| `Excalibur.Saga.Oracle` | Warns you | Annotated declarations include `OracleSagaExtensions.AddOracleSagaStore`, `OracleSagaExtensions.UseOracleSagaStore`, `OracleSagaStore.SaveAsync` and 2 more. Other paths still require their own trim/AOT validation. |
| `Excalibur.Security.AuditLogging` | Clean |  |
| `Excalibur.Testing.Containers` | **Not compatible** | Fixtures run under a test host, not a trimmed consumer app; reflection in Testcontainers is acceptable here. |
| `Excalibur.Workflows.Abstractions` | Clean |  |
| `Excalibur.Workflows.SqlServer` | Clean |  |
| `Excalibur.Workflows.Postgres` | Clean |  |
| `Excalibur.Workflows.MongoDB` | Clean |  |
| `Excalibur.Workflows` | Warns you | Parameterless `AddWorkflows()` declares reflection trim/dynamic-code requirements. Use `AddWorkflows(YourPayloadContext.Default)` for explicit metadata; the selected consumer workload still requires its own publish/runtime verification. |
| `Excalibur.Dispatch.AspNetCore` | Warns you | Annotated declarations include `DispatchAspNetCoreServiceCollectionExtensions.AddDispatchAspNetCore`. Other paths still require their own trim/AOT validation. |

---

## Wiring a registered resolver into a provider's options

A provider that serializes event payloads needs an `IJsonTypeInfoResolver` to do it without reflection.
Registering the resolver in the container is not enough on its own — the provider reads it from *its own*
options, so the two have to be connected. `UseRegisteredEventTypeInfoResolver` is that connection:

```csharp
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Serialization.Metadata;

var services = new ServiceCollection();
services.AddOptions<MyProviderOptions>()
    .UseRegisteredEventTypeInfoResolver(
        static o => o.EventTypeInfoResolver,              // read: has one already been set?
        static (o, r) => o.EventTypeInfoResolver = r);    // write: adopt the registered one

public sealed class MyProviderOptions
{
    public IJsonTypeInfoResolver? EventTypeInfoResolver { get; set; }
}
```

The two delegates are the whole contract. The getter lets the method see whether you already configured a
resolver explicitly, so **an explicit choice is never overwritten**; the setter is used only when you did
not make one, in which case the resolver registered in the container is adopted. That is why it is a pair
of accessors rather than a single assignment.

**You rarely call this yourself.** The shipped provider registrations already do — for example the SQL
Server event-sourcing registration calls it for its own options. Reach for it when you are writing your
own provider's `Add*`/`Use*` method and want it to behave like the in-box ones: pick up a
source-generated resolver when the host registered one, and leave an explicitly configured resolver alone.

If nothing registers a resolver and nothing sets one on the options, the provider has no metadata to
serialize with — under a trimmed or ahead-of-time publish that is the failure this page exists to help you
avoid, so prefer wiring it at registration over discovering it at run time.

## Related Documentation

- [Native AOT Guide](native-aot.md) - Setup, source generators, and troubleshooting
- [Source Generators](source-generators.md) - Full generator reference
- [Package Guide](../package-guide.md) - Package selection guide
