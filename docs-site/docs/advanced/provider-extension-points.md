---
title: Writing your own provider
sidebar_label: Provider extension points
description: Thirty-two framework contracts ship with a conformance test kit, which means you can supply your own implementation and prove it conforms using the same suite the built-in providers are held to. This page lists them and shows the pattern.
---

# Writing your own provider

Most of this framework's infrastructure is replaceable. If you need an outbox on a store we do not
support, a leader election over your own coordination service, or an encryption provider backed by your
company's HSM, you can write it — and you do not have to guess whether you got it right.

**Thirty-two contracts ship with a conformance test kit** — thirty-one of them derived the same way, with one exception noted below. A kit is an abstract test class containing the
same suite the built-in providers are held to. You derive from it, tell it how to construct your
implementation, and run it. If it passes, your provider satisfies the contract the framework relies on.

That is the part worth saying plainly: **the kit is the specification.** It is more precise than prose,
it cannot drift from the behaviour the framework actually depends on, and it is the same artifact we use
on our own providers.

## The pattern

Install `Excalibur.Testing.Conformance`, derive from the kit for the contract you implemented, and
override its single factory method:

```csharp
using Excalibur.Testing.Conformance;

public sealed class MyOutboxStoreConformanceShould : OutboxStoreConformanceTestKit
{
    protected override async Task<IOutboxStore> CreateStoreAsync()
    {
        // Return a ready-to-use instance of YOUR implementation. The kit drives the whole
        // contract through it -- claiming, completion, failure, tenancy, ordering.
        var store = new MyOutboxStore(/* your connection, options, clock */);
        await store.InitializeAsync();
        return store;
    }
}
```

That is the whole integration. Every test in the kit then runs against your store.

:::tip Run it against real infrastructure, not a fake
A conformance kit is most valuable when it drives the real thing. Several of these contracts have
behaviour that only a real engine exhibits — collation and comparison semantics, transaction isolation,
clock sources, type coercion on serialization. A kit passing against an in-memory stand-in tells you
about your stand-in. Point it at a container.
:::

## The contracts

Each row is a contract you may implement, the package that declares it, the kit class you derive your
test from, and **exactly what you override** — that last column varies by contract and is generated from
the kit sources, so it is what the compiler will ask you for.

The kit classes all live in the `Excalibur.Testing.Conformance` namespace.

### Messaging and delivery

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `IOutboxStore` | `Excalibur.Dispatch.Abstractions` | `OutboxStoreConformanceTestKit` | `Task<IOutboxStore> CreateStoreAsync()` |
| `ICloudNativeOutboxStore` | `Excalibur.Data.Abstractions` | `CloudNativeOutboxStoreConformanceTestKit` | `Task<ICloudNativeOutboxStore> CreateStoreAsync()` |
| `IDeadLetterStore` | `Excalibur.Dispatch.Abstractions` | `DeadLetterStoreConformanceTestKit` | `IDeadLetterStore CreateStore(ITenantContext ambientTenant)` |
| `ISagaStore` | `Excalibur.Dispatch.Abstractions` | `SagaStoreConformanceTestKit` | `void ConfigureProvider(IServiceCollection services)` |
| `IScheduleStore` | `Excalibur.Dispatch.Abstractions` | `ScheduleStoreConformanceTestKit` | `IScheduleStore CreateStore()` |
| `IScheduleExecutionStore` | `Excalibur.Dispatch.Abstractions` | `ScheduleExecutionStoreConformanceTestKit` | `override IScheduleExecutionStore CreateStore()` |
| `IScheduleExecutionLeaseRenewal` | `Excalibur.Dispatch.Abstractions` | `ScheduleExecutionLeaseRenewalConformanceTestKit` | `override IScheduleExecutionLeaseRenewal CreateStore()` |
| `ICacheTagTracker` | `Excalibur.Dispatch.Caching` | `CacheTagTrackerConformanceTestKit` | `ICacheTagTracker CreateTracker()` |

### Coordination

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `ILeaderElection` | `Excalibur.Dispatch.LeaderElection.Abstractions` | `LeaderElectionConformanceTestKit` | `ILeaderElection CreateElection(string resourceName, string? candidateId)` |
| `IFencingTokenProvider` | `Excalibur.Dispatch.LeaderElection.Abstractions` | `FencingTokenProviderConformanceTestKit` | `Task<IFencingTokenProvider> CreateProviderAsync()` |

### Event sourcing and data access

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `ISnapshotStore` | `Excalibur.EventSourcing.Abstractions` | `SnapshotStoreConformanceTestKit` | `Task<ISnapshotStore> CreateStoreAsync()` |
| `ISubscriptionCheckpointStore` | `Excalibur.EventSourcing` | `SubscriptionCheckpointStoreConformanceTestKit` | `ISubscriptionCheckpointStore CreateStore()` |
| `IDb` | `Excalibur.Data.Abstractions` | `DbConformanceTestKit` | `(IDb Db, IDbConnection Underlying) CreateDb()` |
| `IPersistenceProvider` | `Excalibur.Data.Abstractions` | `PersistenceProviderConformanceTestKit` | `string ExpectedProviderType { get`<br/>`IPersistenceProvider CreateProvider(string providerName)` |

### Compliance, auditing and reporting

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `IAuditStore` | `Excalibur.Compliance.Abstractions` | `AuditStoreConformanceTestKit` | `IAuditStore CreateStore()` |
| `IDataInventoryStore` | `Excalibur.Compliance.Abstractions` | `DataInventoryStoreConformanceTestKit` | `IDataInventoryStore CreateStore()`<br/>`IDisposable? EnterTenant(string tenantId)` |
| `ILegalHoldStore` | `Excalibur.Compliance.Abstractions` | `LegalHoldStoreConformanceTestKit` | `ILegalHoldStore CreateStore()` |
| `IErasureRetentionDeclarationLedger` | `Excalibur.Compliance.Abstractions` | `ErasureRetentionDeclarationLedgerConformanceTestKit` | `IErasureRetentionDeclarationLedger CreateLedger()`<br/>`IErasureRetentionWithdrawalAuthority CreateWithdrawalAuthority()` |
| `IComplianceMetrics` | `Excalibur.Compliance.Abstractions` | `ComplianceMetricsConformanceTestKit` | `IComplianceMetrics CreateMetrics()` |
| `IControlValidationService` | `Excalibur.Compliance.Abstractions` | `ControlValidationServiceConformanceTestKit` | `IControlValidationService CreateService()` |
| `ISoc2ReportGenerator` | `Excalibur.Compliance.Abstractions` | `Soc2ReportGeneratorConformanceTestKit` | `ISoc2ReportGenerator CreateGenerator()` |
| `ISoc2ReportStore` | `Excalibur.Compliance.Abstractions` | `Soc2ReportStoreConformanceTestKit` | `ISoc2ReportStore CreateStore()` |
| `IFipsDetector` | `Excalibur.Compliance.Abstractions` | `FipsDetectorConformanceTestKit` | `IFipsDetector CreateDetector()` |

### Encryption and key management

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `IEncryptionProvider` | `Excalibur.Compliance.Abstractions` | `EncryptionProviderConformanceTestKit` | `Task<(IEncryptionProvider Provider, IKeyManagementProvider KeyManagement)> CreateProviderAsync()` |
| `IEncryptionProviderRegistry` | `Excalibur.Compliance.Abstractions` | `EncryptionProviderRegistryConformanceTestKit` | `IEncryptionProviderRegistry CreateRegistry()`<br/>`IEncryptionProvider CreateMockProvider()` |
| `IEncryptionTelemetry` | `Excalibur.Compliance.Abstractions` | `EncryptionTelemetryConformanceTestKit` | `IEncryptionTelemetry CreateTelemetry()` |
| `IKeyCache` | `Excalibur.Compliance.Abstractions` | `KeyCacheConformanceTestKit` | `IKeyCache CreateCache()` |
| `IKeyEscrowService` | `Excalibur.Compliance.Abstractions` | `KeyEscrowServiceConformanceTestKit` | `IKeyEscrowService CreateService()` |
| `IKeyRotationScheduler` | `Excalibur.Compliance.Abstractions` | `KeyRotationSchedulerConformanceTestKit` | `(IKeyRotationScheduler Scheduler, IKeyManagementProvider KeyProvider, KeyRotationOptions Options) CreateScheduler()` |
| `IKeyRotationAlertHandler` | `Excalibur.Compliance.Abstractions` | `KeyRotationAlertHandlerConformanceTestKit` | `IKeyRotationAlertHandler CreateHandler()` |
| `IMasterKeyBackupService` | `Excalibur.Compliance.Abstractions` | `MasterKeyBackupServiceConformanceTestKit` | `IMasterKeyBackupService CreateService()` |

:::note Two shapes worth noticing before you start
`ISagaStore`'s kit does not take a factory at all — you override
`ConfigureProvider(IServiceCollection services)` and register your store the way a consumer would, so the
suite exercises it through real dependency injection rather than a hand-built instance. And
`IEncryptionMigrationService` ships a kit with no abstract member, so it is not derived in this pattern;
read that kit directly before relying on it.
:::

## What a kit does and does not establish

**It establishes** that your implementation satisfies the behavioural contract the framework depends on,
including the cases a reasonable implementer would not think to try — concurrent claims, a superseded
writer, a lapsed lease, an empty result set, a tenant boundary.

**It does not establish** that your implementation is fast enough, that your schema is indexed sensibly,
or that your deployment is configured correctly. Those remain yours.

**And a kit is not a substitute for reading the guarantee.** Several of these subsystems ship an
`ARCHITECTURE.md` beside their source stating the delivery or consistency guarantee in falsifiable terms,
along with the obligations it places on *you* — for example, that handlers must be idempotent because a
lapsed claim holder may still be executing. Read that for the contract you are implementing. The kit
checks the mechanics; the guarantee document tells you what the mechanics are for.

## Contracts with no kit

A contract without a kit in the table above is not necessarily closed to you — it simply has no shipped
suite, so you are on your own for proving conformance. `IDispatchMiddleware`, `ISerializer`,
`IValidatorResolver`, `IOutboxPublisher` and `IPipelineProfile` are implemented directly and are covered
by the middleware and serialization sections of these docs.

If you implement a contract and find the kit missing a case you had to handle, that gap is worth
reporting: the kit is the specification, so a case it omits is a sentence the specification does not say.
