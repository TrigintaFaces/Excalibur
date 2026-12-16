---
title: Writing your own provider
sidebar_label: Provider extension points
description: Thirty-two framework contracts ship with a conformance test kit, which means you can supply your own implementation and prove it conforms using the same suite the built-in providers are held to. This page lists them and shows the pattern.
---

# Writing your own provider

Most of this framework's infrastructure is replaceable. If you need an outbox on a store we do not
support, a leader election over your own coordination service, or an encryption provider backed by your
company's HSM, you can write it — and you do not have to guess whether you got it right.

**Thirty-two contracts ship with a conformance test kit**, and all thirty-two are derived the same
way. A kit is an abstract test class containing the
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
| `IPersistenceProvider` | `Excalibur.Data.Abstractions` | `PersistenceProviderConformanceTestKit` | `string ExpectedProviderType { get; }`<br/>`IPersistenceProvider CreateProvider(string providerName)` |

### Compliance, auditing and reporting

| Contract | Declared in | Derive from | You override |
| --- | --- | --- | --- |
| `IAuditStore` | `Excalibur.Compliance.Abstractions` | `AuditStoreConformanceTestKit` | `IAuditStore CreateStore()`<br/>`IAuditStore CreateAdditionalInstance(IAuditStore store)`<br/>`Task DeleteRecordOutOfBandAsync(IAuditStore, string eventId, CancellationToken)`<br/>`Task RewriteRecordActionOutOfBandAsync(IAuditStore, string eventId, string newAction, CancellationToken)` |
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
| `IMasterKeyBackupService` | `Excalibur.Compliance.Abstractions` | `MasterKeyBackupServiceConformanceTestKit` | `IMasterKeyBackupService CreateService()`<br/>`Task RegisterTestKeyAsync(IMasterKeyBackupService, string keyId, byte[] keyMaterial, CancellationToken)` |
| `IEncryptionMigrationService` | `Excalibur.Compliance.Abstractions` | `EncryptionMigrationServiceConformanceTestKit` | `Task<(IEncryptionMigrationService Service, IEncryptionProvider Encryption, IKeyManagementProvider KeyManagement)> CreateServiceAsync()` |

:::note One shape worth noticing before you start
`ISagaStore`'s kit does not take a factory at all — you override
`ConfigureProvider(IServiceCollection services)` and register your store the way a consumer would, so the
suite exercises it through real dependency injection rather than a hand-built instance.

Three kits ask for more than a factory, and the reason is the same in each case: the suite has to observe
your store from outside its own API. `AuditStoreConformanceTestKit` needs a second instance over the same
storage and two out-of-band mutations, because an append-only audit chain cannot be tampered with through
the contract it is proving. `MasterKeyBackupServiceConformanceTestKit` needs a key registered before a
backup can be exported. `DataInventoryStoreConformanceTestKit` needs you to enter a tenant scope.
:::

## Registering what you wrote

Writing the provider is half of it; the framework has to resolve yours instead of ours. Three patterns
cover all thirty-two, and the per-contract sections below name the exact call for each.

**A dedicated registration method**, where one exists — `AddOutbox<TStore>`,
`AddAuditLogging<TAuditStore>` and friends. Prefer these: they
register the contract *and* the surrounding machinery (options, hosted services, the capability checks
that fail at startup rather than on first message) in one call.

**`AddTenantAwareStore<TContract, TStore>`**, for the contracts that are tenant-owned. This is a public
extension on `IServiceCollection` and it is not a convenience wrapper around `AddSingleton` — it inspects
your store's own shape at registration time to decide how tenancy reaches it, and throws then and there if
your store declares no tenant mechanism. A tenant-owned store registered with a plain `AddSingleton` is
how a multi-tenant host ends up serving one tenant's rows to another.

```csharp
using Excalibur.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

public static class SnapshotStoreRegistration
{
    public static void Register<TSnapshotStore>(IServiceCollection services, Func<IServiceProvider, TSnapshotStore> factory)
        where TSnapshotStore : class, ISnapshotStore
    {
        // Choose one registration. Use a factory when construction needs custom logic.
        // services.AddTenantAwareStore<ISnapshotStore, TSnapshotStore>();
        services.AddTenantAwareStore<ISnapshotStore, TSnapshotStore>(factory);
    }
}
```

**A plain lifetime registration against the interface**, for the rest. The framework registers its own
defaults with `TryAdd*`, so **your registration wins if it runs first** — register yours before the
`Add*` call that would otherwise supply the default. Match the lifetime shown in each section: a store
that holds a connection per request is scoped, a cache or a detector is a singleton.

## Contract by contract

Each section gives the members you implement — taken from the contract source, so this is what the
compiler will ask you for — the registration call, and the kit you derive to prove it. The bodies are
left to you; the comments state the obligation the conformance suite will check.

### Messaging and delivery

#### `IOutboxStore`

Declared in namespace `Excalibur.Dispatch`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch;

public sealed class MyOutboxStore : IOutboxStore
{
    // Throws InvalidOperationException when message.Id already exists. Not an upsert.
    public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken);

    // Builds an OutboundMessage from a dispatch message and stages it.
    public ValueTask EnqueueAsync(
        IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken);

    // Returns at most batchSize unsent messages whose schedule is due. Tenant-scoped.
    public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(
        int batchSize, CancellationToken cancellationToken);

    // Throws InvalidOperationException when the message is missing or already sent.
    public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken);

    public ValueTask MarkFailedAsync(
        string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken);
}
```

`EnqueueAsync` serializes the payload, so annotate your implementation
`[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` as the contract does, or supply
`JsonSerializerOptions` carrying a source-generated resolver if you need it to trim.

Estate-wide inventory, cleanup and statistics are **not** members of `IOutboxStore` — they belong to the
optional `IOutboxStoreAdmin` facet, which the framework discovers through the store's own
`IServiceProvider.GetService`. Implement it only if you want those operations.

```csharp
using Excalibur.Dispatch;
using Microsoft.Extensions.DependencyInjection;

public static class OutboxStoreRegistration
{
    public static void Register<TOutboxStore, TInboxStore>(IServiceCollection services)
        where TOutboxStore : class, IOutboxStore
        where TInboxStore : class, IInboxStore
    {
        services.AddOutbox<TOutboxStore>();
        services.AddOutbox<TOutboxStore>(options => options.ConsumerBatchSize = 50);

        // Or, paired with an inbox, for the deduplicating configuration:
        services.AddExactlyOnceMessaging<TOutboxStore, TInboxStore>();
    }
}
```

Prove it: derive `OutboxStoreConformanceTestKit`.

#### `ICloudNativeOutboxStore`

Declared in namespace `Excalibur.Data.CloudNative`. This is the document-database shape of an outbox —
partition-keyed, change-feed-driven, and reporting request charges — rather than a second way to write
the relational one.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Data.CloudNative;

public sealed class MyCloudOutboxStore : ICloudNativeOutboxStore
{
    public CloudPersistenceProviderType ProviderType { get; }

    public Task<CloudOperationResult<CloudOutboxMessage>> AddAsync(
        CloudOutboxMessage message, IPartitionKey partitionKey, CancellationToken cancellationToken);

    public Task<CloudQueryResult<CloudOutboxMessage>> GetPendingAsync(
        IPartitionKey partitionKey, int batchSize, CancellationToken cancellationToken);

    public Task<CloudOperationResult> MarkAsPublishedAsync(
        string messageId, IPartitionKey partitionKey, CancellationToken cancellationToken);

    // Returns a subscription the caller disposes; it must not deliver already-published messages.
    public Task<IChangeFeedSubscription<CloudOutboxMessage>> SubscribeToNewMessagesAsync(
        IChangeFeedOptions? options, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Data.CloudNative;
using Microsoft.Extensions.DependencyInjection;

public static class CloudOutboxStoreRegistration
{
    public static void Register<TCloudOutboxStore>(IServiceCollection services)
        where TCloudOutboxStore : class, ICloudNativeOutboxStore
    {
        services.AddTenantAwareStore<ICloudNativeOutboxStore, TCloudOutboxStore>();
    }
}
```

Prove it: derive `CloudNativeOutboxStoreConformanceTestKit`.

#### `IDeadLetterStore`

Declared in namespace `Excalibur.Dispatch.ErrorHandling`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch.ErrorHandling;

public sealed class MyDeadLetterStore : IDeadLetterStore
{
    public Task StoreAsync(DeadLetterMessage message, CancellationToken cancellationToken);

    public Task<DeadLetterMessage?> GetByIdAsync(string messageId, CancellationToken cancellationToken);

    public Task<IEnumerable<DeadLetterMessage>> GetMessagesAsync(
        DeadLetterFilter filter, CancellationToken cancellationToken);

    // An atomic claim, not a flag write: two concurrent replays of one message must not both win.
    public Task<DeadLetterReplayOutcome> MarkAsReplayedAsync(
        string messageId, CancellationToken cancellationToken);

    // Releases a claim this process took and did not complete.
    public Task ReleaseReplayClaimAsync(string messageId, CancellationToken cancellationToken);

    public Task<bool> DeleteAsync(string messageId, CancellationToken cancellationToken);
}
```

Counting and retention cleanup live on the optional `IDeadLetterStoreAdmin` facet, discovered through the
store's `GetService`.

```csharp
using Excalibur.Dispatch.ErrorHandling;
using Microsoft.Extensions.DependencyInjection;

public static class DeadLetterStoreRegistration
{
    public static void Register<TDeadLetterStore>(IServiceCollection services)
        where TDeadLetterStore : class, IDeadLetterStore
    {
        services.AddTenantAwareStore<IDeadLetterStore, TDeadLetterStore>();
    }
}
```

Prove it: derive `DeadLetterStoreConformanceTestKit` and override
`IDeadLetterStore CreateStore(ITenantContext ambientTenant)` — the kit supplies the tenant context so it
can drive your store across a tenant boundary.

#### `ISagaStore`

Declared in namespace `Excalibur.Dispatch.Messaging`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch.Messaging;

public sealed class MySagaStore : ISagaStore
{
    public Task<TSagaState?> LoadAsync<TSagaState>(Guid sagaId, CancellationToken cancellationToken)
        where TSagaState : SagaState;

    public Task SaveAsync<TSagaState>(TSagaState sagaState, CancellationToken cancellationToken)
        where TSagaState : SagaState;

    // Both purge members have default implementations that throw NotSupportedException.
    // Override them only if your store can delete by age; leaving them is a legitimate choice.
    public Task<int> PurgeCompletedBeforeAsync(
        DateTimeOffset threshold, CancellationToken cancellationToken);

    public Task<int> PurgeAllTenantsCompletedBeforeAsync(
        DateTimeOffset threshold, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Dispatch.Messaging;
using Microsoft.Extensions.DependencyInjection;

public static class SagaStoreRegistration
{
    public static void Register<TSagaStore>(IServiceCollection services)
        where TSagaStore : class, ISagaStore
    {
        services.AddTenantAwareStore<ISagaStore, TSagaStore>();
    }
}
```

Prove it: derive `SagaStoreConformanceTestKit`. It is the one kit with no factory — override
`void ConfigureProvider(IServiceCollection services)` and register your store exactly as above, so the
suite drives it through real dependency injection.

#### `IScheduleStore`

Declared in namespace `Excalibur.Dispatch.Delivery`. This is the durability substrate for scheduled
messages: without one, a schedule lives only in memory and does not survive a restart.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch.Delivery;

public sealed class MyScheduleStore : IScheduleStore
{
    public Task<IEnumerable<IScheduledMessage>> GetAllAsync(CancellationToken cancellationToken);

    public Task StoreAsync(IScheduledMessage message, CancellationToken cancellationToken);

    // Idempotent: completing an unknown or already-completed schedule is not an error.
    public Task CompleteAsync(Guid scheduleId, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Dispatch.Delivery;
using Microsoft.Extensions.DependencyInjection;

public static class ScheduleStoreRegistration
{
    public static void Register<TScheduleStore>(IServiceCollection services)
        where TScheduleStore : class, IScheduleStore
    {
        services.AddDurableScheduleStore<TScheduleStore>();
    }
}
```

Prove it: derive `ScheduleStoreConformanceTestKit`.

#### `IScheduleExecutionStore`

Declared in namespace `Excalibur.Dispatch.Delivery`. Extends `IScheduleStore` with the single-executor
claim, so implement the three members above as well.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
public sealed class MyScheduleExecutionStore : IScheduleExecutionStore
{
    // ... the three IScheduleStore members ...

    public Task<IReadOnlyList<ScheduleExecutionSnapshot>> GetExecutionSnapshotsAsync(
        CancellationToken cancellationToken);

    // The atomic step. Exactly one caller may hold an occurrence at a time; a second concurrent
    // acquire for the same (scheduleId, generation, occurrenceUtc) returns null.
    public Task<ScheduleExecutionLease?> TryAcquireExecutionAsync(
        Guid scheduleId, Guid generation, DateTimeOffset occurrenceUtc,
        CancellationToken cancellationToken);

    // Returns false when the lease is no longer yours — do not write through on false.
    public Task<bool> TryUpdateProgressAsync(
        ScheduleExecutionLease lease, ScheduleExecutionResult result,
        CancellationToken cancellationToken);

    public Task<bool> ReleaseExecutionAsync(
        ScheduleExecutionLease lease, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Dispatch.Delivery;
using Microsoft.Extensions.DependencyInjection;

public static class ScheduleExecutionStoreRegistration
{
    public static void Register<TScheduleExecutionStore>(IServiceCollection services)
        where TScheduleExecutionStore : class, IScheduleExecutionStore
    {
        services.AddDurableScheduleStore<TScheduleExecutionStore>();
    }
}
```

Prove it: derive `ScheduleExecutionStoreConformanceTestKit` and override
`protected abstract override IScheduleExecutionStore CreateStore()`. The kit inherits the
`IScheduleStore` arms, so you get both suites from the one derivation.

#### `IScheduleExecutionLeaseRenewal`

Declared in namespace `Excalibur.Dispatch.Delivery`. Extends `IScheduleExecutionStore` for executions
that outlive a single lease term.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
public sealed class MyRenewableScheduleStore : IScheduleExecutionLeaseRenewal
{
    // ... the IScheduleExecutionStore members ...

    // How long an acquired lease is valid. The renewal loop and your expiry logic must agree on it.
    public TimeSpan LeaseDuration { get; }

    // False when the term already lapsed and someone else may hold it. Renewal is not re-acquisition.
    public Task<bool> TryRenewExecutionAsync(
        ScheduleExecutionLease lease, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Dispatch.Delivery;
using Microsoft.Extensions.DependencyInjection;

public static class RenewableScheduleStoreRegistration
{
    public static void Register<TRenewableScheduleStore>(IServiceCollection services)
        where TRenewableScheduleStore : class, IScheduleStore, IScheduleExecutionLeaseRenewal
    {
        services.AddDurableScheduleStore<TRenewableScheduleStore>();
    }
}
```

Prove it: derive `ScheduleExecutionLeaseRenewalConformanceTestKit` and override
`protected abstract override IScheduleExecutionLeaseRenewal CreateStore()`.

#### `ICacheTagTracker`

Declared in namespace `Excalibur.Dispatch.Caching`. Tag stamps are how a group of cache entries is
invalidated without enumerating them: entries embed the stamp they were written under, and bumping the
stamp strands them. This one is small enough to show whole.

```csharp
using Excalibur.Dispatch.Caching;
using StackExchange.Redis;

public sealed class RedisCacheTagTracker : ICacheTagTracker
{
    private readonly IDatabase _db;

    public RedisCacheTagTracker(IConnectionMultiplexer redis) => _db = redis.GetDatabase();

    public async Task<string> GetOrCreateStampAsync(string tag, CancellationToken cancellationToken)
    {
        var key = $"tag:{tag}";
        var existing = await _db.StringGetAsync(key).ConfigureAwait(false);
        if (existing.HasValue)
        {
            return existing!;
        }

        // Create-if-absent, not set: a concurrent caller must observe the same stamp, because two
        // stamps for one tag silently split the group and half of it never invalidates.
        var candidate = Guid.NewGuid().ToString("N");
        return await _db.StringSetAsync(key, candidate, when: When.NotExists).ConfigureAwait(false)
            ? candidate
            : (await _db.StringGetAsync(key).ConfigureAwait(false))!;
    }

    public Task BumpStampAsync(string tag, CancellationToken cancellationToken) =>
        _db.StringSetAsync($"tag:{tag}", Guid.NewGuid().ToString("N"));
}
```

The framework registers its own tracker with `TryAddSingleton`, so register yours first:

```csharp
using Excalibur.Dispatch.Caching;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton<ICacheTagTracker, RedisCacheTagTracker>();
services.AddDispatchCaching();
```

Prove it: derive `CacheTagTrackerConformanceTestKit`.

### Coordination

#### `ILeaderElection`

Declared in namespace `Excalibur.Dispatch.LeaderElection`. The largest surface in this list, and the one
where a wrong implementation is least visible: two leaders is not an error any member reports.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch.LeaderElection;

public sealed class MyLeaderElection : ILeaderElection
{
    public string CandidateId { get; }
    public bool IsLeader { get; }
    public Leadership? CurrentLeadership { get; }
    public string? CurrentLeaderId { get; }

    // Completes when every event raised so far has been delivered. A test needs this to avoid
    // racing your handlers; do not return Task.CompletedTask unconditionally.
    public Task NotificationsCompleted { get; }

    public event EventHandler<LeaderElectionEventArgs>? BecameLeader;
    public event EventHandler<LeaderElectionEventArgs>? LostLeadership;
    public event EventHandler<LeaderChangedEventArgs>? LeaderChanged;
    public event EventHandler<LeaderElectionAcquisitionFailedEventArgs>? AcquisitionFailed;

    public Task StartAsync(CancellationToken cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken);

    public ValueTask DisposeAsync();
}
```

`LostLeadership` must be raised before another candidate can acquire, and `IsLeader` must already be
`false` when it fires — a handler that reads the property during the event is the normal case.

```csharp
using Excalibur.Dispatch.LeaderElection;
using Microsoft.Extensions.DependencyInjection;

public static class LeaderElectionRegistration
{
    public static void Register<TLeaderElection>(IServiceCollection services)
        where TLeaderElection : class, ILeaderElection
    {
        services.AddSingleton<ILeaderElection, TLeaderElection>();
    }
}
```

Prove it: derive `LeaderElectionConformanceTestKit` and override
`ILeaderElection CreateElection(string resourceName, string? candidateId)`. The kit builds several
candidates over one resource, which is why it hands you both arguments.

#### `IFencingTokenProvider`

Declared in namespace `Excalibur.Dispatch.LeaderElection.Fencing`. A fencing token is what makes a lapsed
leader's late write rejectable: it must be monotonic across the whole resource lifetime, never reused, and
never decrease — including across your own process restarts.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Dispatch.LeaderElection.Fencing;

public sealed class MyFencingTokenProvider : IFencingTokenProvider
{
    // Null means "no token available for this resource", not "zero". A real token of zero and an
    // absent token are different facts, and a store that conflates them cannot fence anything.
    public ValueTask<long?> GetTokenAsync(string resourceId, CancellationToken cancellationToken);

    // True only for the highest token issued for that resource so far.
    public ValueTask<bool> ValidateTokenAsync(
        string resourceId, long token, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Dispatch.LeaderElection.Fencing;
using Microsoft.Extensions.DependencyInjection;

public static class FencingTokenProviderRegistration
{
    public static void Register<TFencingTokenProvider>(IServiceCollection services)
        where TFencingTokenProvider : class, IFencingTokenProvider
    {
        services.AddFencingTokenSupport<TFencingTokenProvider>();
    }
}
```

Prove it: derive `FencingTokenProviderConformanceTestKit`. Point it at your real coordination service —
monotonicity across a restart is exactly the property an in-memory stand-in cannot fail.

### Event sourcing and data access

#### `ISnapshotStore`

Declared in namespace `Excalibur.EventSourcing`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.EventSourcing;

public sealed class MySnapshotStore : ISnapshotStore
{
    // Null when the aggregate has no snapshot. (aggregateId, aggregateType) is the identity.
    public ValueTask<ISnapshot?> GetLatestSnapshotAsync(
        string aggregateId, string aggregateType, CancellationToken cancellationToken);

    // Replaces any existing snapshot for the aggregate rather than appending a second one.
    public ValueTask SaveSnapshotAsync(ISnapshot snapshot, CancellationToken cancellationToken);

    public ValueTask DeleteSnapshotsAsync(
        string aggregateId, string aggregateType, CancellationToken cancellationToken);

    public ValueTask DeleteSnapshotsOlderThanAsync(
        string aggregateId, string aggregateType, long olderThanVersion,
        CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

public static class SnapshotStoreRegistration
{
    public static void Register<TSnapshotStore>(IServiceCollection services)
        where TSnapshotStore : class, ISnapshotStore
    {
        services.AddTenantAwareStore<ISnapshotStore, TSnapshotStore>();
    }
}
```

Prove it: derive `SnapshotStoreConformanceTestKit`.

#### `ISubscriptionCheckpointStore`

Declared in namespace `Excalibur.EventSourcing.Subscriptions`. The checkpoint is what stops a projection
re-folding history after a restart, and the binding id is what stops a displaced member advancing it.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.EventSourcing.Subscriptions;

public sealed class MySubscriptionCheckpointStore : ISubscriptionCheckpointStore
{
    // Binds this set of members to the subscription and returns the roster, including the binding
    // id each member must present to advance. A rebind supersedes the previous binding.
    public Task<SubscriptionRoster> BindSubscriptionAsync(
        string subscriptionName, IReadOnlyList<SubscriptionMember> members,
        CancellationToken cancellationToken);

    public Task<SubscriptionRoster> ReadSubscriptionAsync(
        string subscriptionName, CancellationToken cancellationToken);

    public Task<bool> ReleaseSubscriptionMemberAsync(
        string subscriptionName, string projectionKey, Guid bindingId,
        CancellationToken cancellationToken);

    // Null when nothing has been recorded. Distinguish that from a recorded position of zero.
    public Task<long?> GetCheckpointAsync(
        string subscriptionName, string projectionKey, CancellationToken cancellationToken);

    // A compare-and-set. Returns Superseded — never throws, never writes — when bindingId is stale
    // or expectedPosition does not match. Returning Advanced on a stale binding is the defect that
    // loses events, and it is silent.
    public Task<CheckpointAdvanceOutcome> AdvanceCheckpointAsync(
        string subscriptionName, string projectionKey, Guid bindingId,
        long? expectedPosition, long newPosition, CancellationToken cancellationToken);

    public Task<IReadOnlyList<SubscriptionCheckpoint>> EnumerateCheckpointsAsync(
        CancellationToken cancellationToken);
}
```

The framework registers an in-memory default with `TryAddSingleton`, so register yours first:

```csharp
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;

public static class SubscriptionCheckpointStoreRegistration
{
    public static void Register<TSubscriptionCheckpointStore>(IServiceCollection services)
        where TSubscriptionCheckpointStore : class, ISubscriptionCheckpointStore
    {
        services.AddSingleton<ISubscriptionCheckpointStore, TSubscriptionCheckpointStore>();
    }
}
```

Prove it: derive `SubscriptionCheckpointStoreConformanceTestKit`.

#### `IDb`

Declared in namespace `Excalibur.Data`. A thin, deliberately small wrapper over an ADO.NET connection —
this framework uses Dapper over `IDbConnection` and has no object-relational mapper to configure.

```csharp
using System.Data;
using Excalibur.Data;
using Microsoft.Data.SqlClient;

public sealed class MyDb : IDb
{
    private readonly SqlConnection _connection;

    public MyDb(string connectionString) => _connection = new SqlConnection(connectionString);

    public IDbConnection Connection => _connection;

    public void Open()
    {
        if (_connection.State != ConnectionState.Open)
        {
            _connection.Open();
        }
    }

    public void Close() => _connection.Close();

    // OpenAsync/CloseAsync have default implementations that call the synchronous pair.
    // Override them when your driver has a real asynchronous open, as most do.
    public Task OpenAsync(CancellationToken cancellationToken) =>
        _connection.OpenAsync(cancellationToken);
}
```

Registration is per marker interface rather than against `IDb` itself — `IDomainDb`, `ISagaDb`,
`IOutboxDb` and `IProjectionDb` each derive from `IDb` so one host can address several databases. See
[Multiple databases](../data-providers/multi-database.md) and
[the `IDb` interface](../data-access/idb-interface.md) for the registration surface.

Prove it: derive `DbConformanceTestKit` and override
`(IDb Db, IDbConnection Underlying) CreateDb()` — the kit needs the underlying connection so it can
observe that your wrapper really opened and closed it.

#### `IPersistenceProvider`

Declared in namespace `Excalibur.Data.Persistence`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Data.Persistence;

public sealed class MyPersistenceProvider : IPersistenceProvider
{
    // Both are read before InitializeAsync and must not throw on an uninitialized instance.
    public string Name { get; }
    public string ProviderType { get; }

    // Idempotent: calling it twice with the same options must not fail or re-create anything.
    public Task InitializeAsync(IPersistenceOptions options, CancellationToken cancellationToken);

    // GetService has a default implementation returning this when assignable. Override it to
    // advertise optional capability facets.
    public void Dispose();
    public ValueTask DisposeAsync();
}
```

Providers are keyed by name, so a host can hold several:

```csharp
using Excalibur.Data.Persistence;
using Microsoft.Extensions.DependencyInjection;

public static class PersistenceRegistration
{
    public static void Configure(IServiceCollection services, Func<string, IPersistenceProvider> create)
    {
        services.AddKeyedSingleton<IPersistenceProvider>(
            "my-provider", (sp, key) => create((string)key!));
    }
}
```

Prove it: derive `PersistenceProviderConformanceTestKit` and override both
`string ExpectedProviderType { get; }` and `IPersistenceProvider CreateProvider(string providerName)`.

### Compliance, auditing and reporting

#### `IAuditStore`

Declared in namespace `Excalibur.Compliance`. It composes `IAuditWriter` and `IAuditQuery`, so the member
list below is the union of both.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyAuditStore : IAuditStore
{
    // From IAuditWriter. Append-only: an event already stored is never rewritten.
    public Task<AuditEventId> StoreAsync(AuditEvent auditEvent, CancellationToken cancellationToken);

    // From IAuditQuery.
    public Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken);
    public Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken);
    public Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken);
    public Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken);

    // Must detect a deleted record and a rewritten one, over the window given. This is the member
    // an auditor relies on, so it has to fail when the chain has been broken out of band.
    public Task<AuditIntegrityResult> VerifyChainIntegrityAsync(
        DateTimeOffset startDate, DateTimeOffset endDate, CancellationToken cancellationToken);
}
```

Retention purging is the optional `IAuditPurgeCapability` facet (`PurgeExpiredAsync`,
`PurgeTenantAsync`); implement it only if your store supports deletion at all. Mark your store
`IDurableAuditStore` if it survives a process restart — the framework reads that marker rather than
assuming.

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class AuditStoreRegistration
{
    public static void Register<TAuditStore>(IServiceCollection services)
        where TAuditStore : class, IAuditStore
    {
        // Registers the store plus the surrounding audit machinery.
        services.AddAuditLogging<TAuditStore>();
        services.AddAuditLogging<TAuditStore>(
            configureAlerts: alerts => alerts.MaxAlertsPerMinute = 20);

        // Or swap only the store into an audit stack that is already configured:
        services.UseAuditStore<TAuditStore>();
    }
}
```

Prove it: derive `AuditStoreConformanceTestKit`. It asks for four members rather than one, and the extra
three are the point — a second instance over the same storage (`CreateAdditionalInstance`) and two
out-of-band mutations (`DeleteRecordOutOfBandAsync`, `RewriteRecordActionOutOfBandAsync`) so the suite
can tamper with the chain behind your store's back and check that `VerifyChainIntegrityAsync` notices.

#### `IDataInventoryStore`

Declared in namespace `Excalibur.Compliance`. The registry of where personal data lives, which is what
makes an erasure request answerable.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyDataInventoryStore : IDataInventoryStore
{
    // Upsert by (tableName, fieldName): re-registering a location updates it, never duplicates it.
    public Task SaveRegistrationAsync(
        DataLocationRegistration registration, CancellationToken cancellationToken);

    // False when no such registration existed. Not an error.
    public Task<bool> RemoveRegistrationAsync(
        string tableName, string fieldName, CancellationToken cancellationToken);

    public Task<IReadOnlyList<DataLocationRegistration>> GetAllRegistrationsAsync(
        CancellationToken cancellationToken);

    public Task RecordDiscoveredLocationAsync(
        DataLocation location, string dataSubjectId, CancellationToken cancellationToken);

    public object? GetService(Type serviceType);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class DataInventoryStoreRegistration
{
    public static void Register<TDataInventoryStore>(IServiceCollection services)
        where TDataInventoryStore : class, IDataInventoryStore
    {
        services.AddTenantAwareStore<IDataInventoryStore, TDataInventoryStore>();
    }
}
```

Prove it: derive `DataInventoryStoreConformanceTestKit` and override both
`IDataInventoryStore CreateStore()` and `IDisposable? EnterTenant(string tenantId)` — the second is how
the suite moves between tenants to check that one tenant's inventory is not visible to another. Return
`null` only if your host genuinely has no tenant scope.

#### `ILegalHoldStore`

Declared in namespace `Excalibur.Compliance`. A legal hold is what refuses an otherwise-valid erasure, so
a hold that fails to persist is a compliance failure in the opposite direction from the obvious one.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyLegalHoldStore : ILegalHoldStore
{
    public Task SaveHoldAsync(LegalHold hold, CancellationToken cancellationToken);

    // Null when the hold does not exist or belongs to another tenant.
    public Task<LegalHold?> GetHoldAsync(Guid holdId, CancellationToken cancellationToken);

    // False when the hold does not exist. Must not create one.
    public Task<bool> UpdateHoldAsync(LegalHold hold, CancellationToken cancellationToken);

    public object? GetService(Type serviceType);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class LegalHoldStoreRegistration
{
    public static void Register<TLegalHoldStore>(IServiceCollection services)
        where TLegalHoldStore : class, ILegalHoldStore
    {
        services.AddTenantAwareStore<ILegalHoldStore, TLegalHoldStore>();
    }
}
```

Prove it: derive `LegalHoldStoreConformanceTestKit`.

#### `IErasureRetentionDeclarationLedger`

Declared in namespace `Excalibur.Compliance`. Records that a tenant has declared a retention basis for an
aggregate type — the ledger is the evidence the declaration existed, and withdrawal is a separate
authority so that recording and revoking cannot be confused.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyRetentionLedger
    : IErasureRetentionDeclarationLedger, IErasureRetentionWithdrawalAuthority
{
    // Idempotent over the whole collection: recording a declaration twice leaves one row.
    public Task RecordDeclaredRetentionsAsync(
        IReadOnlyCollection<DeclaredRetentionKey> declarations, CancellationToken cancellationToken);

    // Includes withdrawn declarations, flagged — a withdrawal is recorded, not deleted.
    public Task<IReadOnlyCollection<RecordedRetentionDeclaration>> ListDeclaredRetentionsAsync(
        string tenantId, CancellationToken cancellationToken);

    // Three distinct outcomes, and they must not collapse: Withdrawn, AlreadyWithdrawn, NotDeclared.
    public Task<RetentionWithdrawalOutcome> WithdrawDeclaredRetentionAsync(
        DeclaredRetentionKey declaration, string actor, string reason,
        CancellationToken cancellationToken);
}
```

The framework registers a default with `TryAddSingleton`, so register yours first:

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class RetentionLedgerRegistration
{
    public static void Register<TRetentionLedger>(IServiceCollection services)
        where TRetentionLedger : class, IErasureRetentionDeclarationLedger, IErasureRetentionWithdrawalAuthority
    {
        services.AddSingleton<IErasureRetentionDeclarationLedger, TRetentionLedger>();
        services.AddSingleton<IErasureRetentionWithdrawalAuthority>(
            sp => (TRetentionLedger)sp.GetRequiredService<IErasureRetentionDeclarationLedger>());
    }
}
```

Prove it: derive `ErasureRetentionDeclarationLedgerConformanceTestKit` and override both
`IErasureRetentionDeclarationLedger CreateLedger()` and
`IErasureRetentionWithdrawalAuthority CreateWithdrawalAuthority()`. They may return the same instance, as
above, or two objects over the same storage.

#### `IComplianceMetrics`

Declared in namespace `Excalibur.Compliance`. Built on `System.Diagnostics.Metrics`, so a custom
implementation is for routing or enriching — not for replacing the metrics system.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using System.Diagnostics.Metrics;
using Excalibur.Compliance;

public sealed class MyComplianceMetrics : IComplianceMetrics
{
    // The Meter you own and dispose. Readers subscribe by its name, so keep it stable.
    public Meter Meter { get; }

    public void RecordKeyRotation(string keyId, string provider);
    public void RecordKeyRotationFailure(string keyId, string provider, string errorType);
    public void RecordEncryptionLatency(
        double durationMs, string operation, string provider, bool success);
    public void RecordEncryptionOperation(string operation, string provider, long sizeBytes);
}
```

Every member is called on the hot path and must not throw — a metrics failure that surfaces as an
encryption failure is a worse outcome than a missing data point.

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class ComplianceMetricsRegistration
{
    public static void Register<TComplianceMetrics>(IServiceCollection services)
        where TComplianceMetrics : class, IComplianceMetrics
    {
        services.AddSingleton<IComplianceMetrics, TComplianceMetrics>();
    }
}
```

Prove it: derive `ComplianceMetricsConformanceTestKit`.

#### `IControlValidationService`

Declared in namespace `Excalibur.Compliance`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyControlValidationService : IControlValidationService
{
    public Task<ControlValidationResult> ValidateControlAsync(
        string controlId, CancellationToken cancellationToken);

    public Task<IReadOnlyList<ControlValidationResult>> ValidateCriterionAsync(
        TrustServicesCriterion criterion, CancellationToken cancellationToken);

    public Task<ControlTestResult> RunControlTestAsync(
        string controlId, ControlTestParameters parameters, CancellationToken cancellationToken);

    // Must agree with what the two validate members accept: a control you list and then refuse to
    // validate reads to an auditor as a control that failed.
    public IReadOnlyList<string> GetAvailableControls();
    public IReadOnlyList<string> GetControlsForCriterion(TrustServicesCriterion criterion);
}
```

The framework registers a default with `TryAddScoped`, so register yours first, with the same lifetime:

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class ControlValidationServiceRegistration
{
    public static void Register<TControlValidationService>(IServiceCollection services)
        where TControlValidationService : class, IControlValidationService
    {
        services.AddScoped<IControlValidationService, TControlValidationService>();
    }
}
```

Prove it: derive `ControlValidationServiceConformanceTestKit`.

#### `ISoc2ReportGenerator`

Declared in namespace `Excalibur.Compliance`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MySoc2ReportGenerator : ISoc2ReportGenerator
{
    // Type I is a point in time; Type II is a period, and the period must be carried into the
    // report rather than recomputed from the clock when it is read.
    public Task<Soc2Report> GenerateTypeIReportAsync(
        DateTimeOffset asOfDate, ReportOptions options, CancellationToken cancellationToken);

    public Task<Soc2Report> GenerateTypeIIReportAsync(
        DateTimeOffset periodStart, DateTimeOffset periodEnd, ReportOptions options,
        CancellationToken cancellationToken);

    // Generates and persists in one operation; the stored report is the one that was returned.
    public Task<Soc2Report> GenerateAndStoreReportAsync(
        ReportGenerationRequest request, CancellationToken cancellationToken);

    public Task<IReadOnlyList<ControlDescription>> GetControlDescriptionsAsync(
        TrustServicesCriterion criterion, CancellationToken cancellationToken);

    public Task<IReadOnlyList<TestResult>> GetTestResultsAsync(
        TrustServicesCriterion criterion, DateTimeOffset periodStart, DateTimeOffset periodEnd,
        CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class Soc2ReportGeneratorRegistration
{
    public static void Register<TSoc2ReportGenerator>(IServiceCollection services)
        where TSoc2ReportGenerator : class, ISoc2ReportGenerator
    {
        services.AddScoped<ISoc2ReportGenerator, TSoc2ReportGenerator>();
    }
}
```

Prove it: derive `Soc2ReportGeneratorConformanceTestKit`.

#### `ISoc2ReportStore`

Declared in namespace `Excalibur.Compliance`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MySoc2ReportStore : ISoc2ReportStore
{
    public Task SaveReportAsync(Soc2Report report, CancellationToken cancellationToken);

    public Task<Soc2Report?> GetReportAsync(Guid reportId, CancellationToken cancellationToken);

    // Honour every field of the filter, including Skip/MaxResults and SortOrder. A store that
    // ignores the sort order returns a correct set in an order the caller did not ask for.
    public Task<IReadOnlyList<ReportSummary>> ListReportsAsync(
        ReportFilter filter, CancellationToken cancellationToken);

    public Task<bool> DeleteReportAsync(Guid reportId, CancellationToken cancellationToken);

    // The count the same filter would match, ignoring Skip and MaxResults.
    public Task<int> GetReportCountAsync(ReportFilter filter, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class Soc2ReportStoreRegistration
{
    public static void Register<TSoc2ReportStore>(IServiceCollection services)
        where TSoc2ReportStore : class, ISoc2ReportStore
    {
        services.AddSoc2ReportStore<TSoc2ReportStore>();
    }
}
```

Prove it: derive `Soc2ReportStoreConformanceTestKit`.

#### `IFipsDetector`

Declared in namespace `Excalibur.Compliance`. Reports whether the host is running FIPS-validated
cryptography, which gates the framework's own compliance checks.

```csharp
using Excalibur.Compliance;

public sealed class MyFipsDetector : IFipsDetector
{
    private readonly FipsDetectionResult _result;

    public MyFipsDetector(bool validated) => _result = DetectOnce(validated);

    public bool IsFipsEnabled => _result.IsFipsEnabled;

    // Must agree with IsFipsEnabled, always. Two answers from one detector is the only way this
    // contract can be wrong, and it is the thing the kit checks hardest.
    public FipsDetectionResult GetStatus() => _result;

    private static FipsDetectionResult DetectOnce(bool validated) =>
        validated
            ? FipsDetectionResult.Enabled("my-platform", "validated module loaded")
            : FipsDetectionResult.Disabled("my-platform", "no validated module");
}
```

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddFipsValidation<MyFipsDetector>();
```

Prove it: derive `FipsDetectorConformanceTestKit`.

### Encryption and key management

#### `IEncryptionProvider`

Declared in namespace `Excalibur.Compliance`. The contract most worth implementing yourself — this is the
seam for a hardware security module or a cloud key service we do not ship a provider for.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyHsmEncryptionProvider : IEncryptionProvider
{
    // The returned EncryptedData must carry enough to decrypt it later — key id, algorithm and
    // version included. A payload that can only be read by the instance that wrote it is not
    // decryptable after a key rotation or a restart.
    public Task<EncryptedData> EncryptAsync(
        byte[] plaintext, EncryptionContext context, CancellationToken cancellationToken);

    // Must decrypt data this provider wrote under an earlier key version, not only the current one.
    public Task<byte[]> DecryptAsync(
        EncryptedData encryptedData, EncryptionContext context, CancellationToken cancellationToken);

    public Task<bool> ValidateFipsComplianceAsync(CancellationToken cancellationToken);
}
```

Register it through the encryption builder, which also decides which provider is primary and which are
kept for decrypting older payloads:

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class EncryptionRegistration
{
    public static void Configure(IServiceCollection services, IEncryptionProvider provider)
    {
        services.AddEncryption(encryption => encryption
            .UseProvider("my-hsm", provider)
            .SetAsPrimary("my-hsm")
            .AddLegacy("aes-local"));
    }
}
```

Prove it: derive `EncryptionProviderConformanceTestKit` and override
`Task<(IEncryptionProvider Provider, IKeyManagementProvider KeyManagement)> CreateProviderAsync()` — it
needs the key manager too, because round-tripping across a key version is part of the contract. Make sure
that key manager has at least one active key before you return.

#### `IEncryptionProviderRegistry`

Declared in namespace `Excalibur.Compliance`. Implement this only if you need different primary-selection
or legacy-fallback rules than the shipped registry; most consumers configure the shipped one instead.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyEncryptionProviderRegistry : IEncryptionProviderRegistry
{
    public void Register(string providerId, IEncryptionProvider provider);
    public IEncryptionProvider? GetProvider(string providerId);

    // Throws rather than returning null when no primary is set — a silent null here encrypts
    // nothing and reports success.
    public IEncryptionProvider GetPrimary();

    public IReadOnlyList<IEncryptionProvider> GetLegacyProviders();

    // Resolved from the payload's own metadata, so a rotated or legacy payload still decrypts.
    public IEncryptionProvider? FindDecryptionProvider(EncryptedData encryptedData);

    public IReadOnlyList<IEncryptionProvider> GetAll();

    // Throws when providerId was never registered.
    public void SetPrimary(string providerId);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class EncryptionProviderRegistryRegistration
{
    public static void Register<TEncryptionProviderRegistry>(IServiceCollection services)
        where TEncryptionProviderRegistry : class, IEncryptionProviderRegistry
    {
        services.AddSingleton<IEncryptionProviderRegistry, TEncryptionProviderRegistry>();
    }
}
```

Prove it: derive `EncryptionProviderRegistryConformanceTestKit` and override both
`IEncryptionProviderRegistry CreateRegistry()` and `IEncryptionProvider CreateMockProvider()` — the kit
registers the second into the first, so a trivial stand-in provider is the right thing to return.

#### `IEncryptionTelemetry`

Declared in namespace `Excalibur.Compliance`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using System.Diagnostics.Metrics;
using Excalibur.Compliance;

public sealed class MyEncryptionTelemetry : IEncryptionTelemetry
{
    public Meter Meter { get; }

    public void RecordOperation(string operation, string algorithm, string status, string provider);
    public void RecordOperationDuration(double durationMs, string operation, string provider);
    public void RecordKeyRotation(string provider, string rotationType);
    public void RecordBytesProcessed(long bytes, string operation, string provider);

    public object? GetService(Type serviceType);
}
```

As with the compliance metrics, no member may throw: these run inside every encrypt and decrypt.

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class EncryptionTelemetryRegistration
{
    public static void Register<TEncryptionTelemetry>(IServiceCollection services)
        where TEncryptionTelemetry : class, IEncryptionTelemetry
    {
        services.AddSingleton<IEncryptionTelemetry, TEncryptionTelemetry>();
    }
}
```

Prove it: derive `EncryptionTelemetryConformanceTestKit`.

#### `IKeyCache`

Declared in namespace `Excalibur.Compliance`. Caches key metadata so a key service is not consulted on
every operation.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyKeyCache : IKeyCache
{
    public int Count { get; }

    // The factory runs once per miss, not once per concurrent caller, and a factory returning null
    // must not be cached as a negative result.
    public Task<KeyMetadata?> GetOrAddAsync(
        string keyId, Func<string, CancellationToken, Task<KeyMetadata?>> factory,
        CancellationToken cancellationToken);

    // Null on a miss or an expired entry. Must never return expired metadata.
    public KeyMetadata? TryGet(string keyId);

    public void Set(KeyMetadata keyMetadata);

    // Removing an absent key is not an error.
    public void Remove(string keyId);
}
```

Honour `KeyCacheOptions` if you take it — `DefaultTtl`, `UseSlidingExpiration`, `MaxEntries`,
`EnableAutoRefresh` and `AutoRefreshThreshold` all have shipped defaults, and a cache that silently
ignores `MaxEntries` is an unbounded one.

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class KeyCacheRegistration
{
    public static void Register<TKeyCache>(IServiceCollection services)
        where TKeyCache : class, IKeyCache
    {
        services.AddSingleton<IKeyCache, TKeyCache>();
    }
}
```

Prove it: derive `KeyCacheConformanceTestKit`.

#### `IKeyEscrowService`

Declared in namespace `Excalibur.Compliance`. Key escrow and recovery — the one contract in this list
where an implementation mistake is unrecoverable rather than merely wrong, because the keys it protects
are the only way back to the data.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyKeyEscrowService : IKeyEscrowService
{
    // The receipt is the consumer's evidence the backup exists. Return it only after the key
    // material is durably stored, never optimistically.
    public Task<EscrowReceipt> BackupKeyAsync(
        string keyId, ReadOnlyMemory<byte> keyMaterial, EscrowOptions? options,
        CancellationToken cancellationToken);

    // Must reject an expired, revoked or already-consumed token, and must not reveal whether the
    // key exists to a caller holding an invalid token.
    public Task<ReadOnlyMemory<byte>> RecoverKeyAsync(
        string keyId, RecoveryToken token, CancellationToken cancellationToken);

    // threshold of custodianCount: fewer than threshold tokens must not recover the key.
    public Task<RecoveryToken[]> GenerateRecoveryTokensAsync(
        string keyId, int? custodianCount, int? threshold, TimeSpan? expiresIn,
        CancellationToken cancellationToken);

    // False when nothing was escrowed. Revocation invalidates outstanding tokens.
    public Task<bool> RevokeEscrowAsync(
        string keyId, string? reason, CancellationToken cancellationToken);

    public Task<EscrowStatus?> GetEscrowStatusAsync(
        string keyId, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class KeyEscrowServiceRegistration
{
    public static void Register<TKeyEscrowService>(IServiceCollection services)
        where TKeyEscrowService : class, IKeyEscrowService
    {
        services.AddSingleton<IKeyEscrowService, TKeyEscrowService>();
    }
}
```

Prove it: derive `KeyEscrowServiceConformanceTestKit`.

#### `IKeyRotationScheduler`

Declared in namespace `Excalibur.Compliance`.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyKeyRotationScheduler : IKeyRotationScheduler
{
    // Rotates every key that is due and reports per-key outcomes. One key failing must not abandon
    // the rest of the batch.
    public Task<KeyRotationBatchResult> CheckAndRotateAsync(CancellationToken cancellationToken);

    public Task<bool> IsRotationDueAsync(string keyId, CancellationToken cancellationToken);

    // Rotates regardless of schedule, recording the reason.
    public Task<KeyRotationResult> ForceRotateAsync(
        string keyId, string reason, CancellationToken cancellationToken);

    // Null when the key has no schedule. Must agree with IsRotationDueAsync.
    public Task<DateTimeOffset?> GetNextRotationTimeAsync(
        string keyId, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class KeyRotationSchedulerRegistration
{
    public static void Register<TKeyRotationScheduler>(IServiceCollection services)
        where TKeyRotationScheduler : class, IKeyRotationScheduler
    {
        services.AddKeyRotation<TKeyRotationScheduler>();
        services.AddKeyRotation<TKeyRotationScheduler>(options => options.CheckInterval = TimeSpan.FromHours(6));
    }
}
```

Prove it: derive `KeyRotationSchedulerConformanceTestKit` and override
`(IKeyRotationScheduler Scheduler, IKeyManagementProvider KeyProvider, KeyRotationOptions Options) CreateScheduler()`
— the kit needs the key provider to observe that a rotation happened, and the options to know what your
scheduler believes "due" means.

#### `IKeyRotationAlertHandler`

Declared in namespace `Excalibur.Compliance`. The seam for routing rotation events to your own paging or
ticketing system.

```csharp
using Excalibur.Compliance;

public sealed class MyKeyRotationAlertHandler : IKeyRotationAlertHandler
{
    private readonly IMyPagerClient _pager;

    public MyKeyRotationAlertHandler(IMyPagerClient pager) => _pager = pager;

    // Severity is derived on the alert from ConsecutiveFailures — read it rather than inventing one.
    public Task HandleRotationFailureAsync(
        KeyRotationFailureAlert alert, CancellationToken cancellationToken) =>
        _pager.RaiseAsync(alert.Severity, $"Key {alert.KeyId} rotation failed", cancellationToken);

    // Severity here comes from DaysUntilExpiration: Critical at one day, High at seven.
    public Task HandleExpirationWarningAsync(
        KeyExpirationAlert alert, CancellationToken cancellationToken) =>
        _pager.RaiseAsync(alert.Severity, $"Key {alert.KeyId} expires soon", cancellationToken);

    public Task HandleRotationSuccessAsync(
        KeyRotationSuccessNotification notification, CancellationToken cancellationToken) =>
        _pager.NoteAsync($"Key {notification.KeyId} rotated", cancellationToken);
}

public interface IMyPagerClient
{
    Task RaiseAsync(AlertSeverity severity, string message, CancellationToken cancellationToken);
    Task NoteAsync(string message, CancellationToken cancellationToken);
}
```

A throwing handler must not fail the rotation it is reporting on — catch inside the handler.

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddKeyRotationAlertHandler<MyKeyRotationAlertHandler>();
```

Prove it: derive `KeyRotationAlertHandlerConformanceTestKit`.

#### `IMasterKeyBackupService`

Declared in namespace `Excalibur.Compliance`. It composes `IMasterKeyBackupExporter` and
`IMasterKeyRestoreService`, so the member list is the union of both.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyMasterKeyBackupService : IMasterKeyBackupService
{
    // From IMasterKeyBackupExporter.
    public Task<MasterKeyBackup> ExportMasterKeyAsync(
        string keyId, MasterKeyExportOptions? options, CancellationToken cancellationToken);

    // threshold of totalShares reconstruct the key; threshold - 1 must not.
    public Task<BackupShare[]> GenerateRecoverySplitAsync(
        string keyId, int totalShares, int threshold, BackupShareOptions? options,
        CancellationToken cancellationToken);

    // From IMasterKeyRestoreService.
    public Task<MasterKeyImportResult> ImportMasterKeyAsync(
        MasterKeyBackup backup, MasterKeyImportOptions? options, CancellationToken cancellationToken);

    public Task<MasterKeyImportResult> ReconstructFromSharesAsync(
        BackupShare[] shares, MasterKeyImportOptions? options, CancellationToken cancellationToken);

    // Must detect a corrupted or truncated backup without importing it.
    public Task<BackupVerificationResult> VerifyBackupAsync(
        MasterKeyBackup backup, CancellationToken cancellationToken);

    public Task<MasterKeyBackupStatus?> GetBackupStatusAsync(
        string keyId, CancellationToken cancellationToken);
}
```

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class MasterKeyBackupServiceRegistration
{
    public static void Register<TMasterKeyBackupService>(IServiceCollection services)
        where TMasterKeyBackupService : class, IMasterKeyBackupService
    {
        services.AddSingleton<IMasterKeyBackupService, TMasterKeyBackupService>();
    }
}
```

Prove it: derive `MasterKeyBackupServiceConformanceTestKit` and override both
`IMasterKeyBackupService CreateService()` and
`Task RegisterTestKeyAsync(IMasterKeyBackupService service, string keyId, byte[] keyMaterial, CancellationToken cancellationToken)`
— there is nothing to export until a key exists, and only you know how a key reaches your store.

#### `IEncryptionMigrationService`

Declared in namespace `Excalibur.Compliance`. Re-encrypts data from one key or algorithm to another,
which is what makes a key rotation reach data already at rest.

<!-- ignore: skeleton -- member signatures are exact; the bodies are the reader's to write -->
```csharp ignore
using Excalibur.Compliance;

public sealed class MyEncryptionMigrationService : IEncryptionMigrationService
{
    // Decrypt under sourceContext, re-encrypt under targetContext. The result must be readable
    // under the target alone — a migration that still needs the old key has not migrated.
    public Task<EncryptionMigrationResult> MigrateAsync(
        EncryptedData encryptedData, EncryptionContext sourceContext,
        EncryptionContext targetContext, CancellationToken cancellationToken);

    // Partial success is a reportable outcome, not an exception: one bad item must not discard the
    // items already migrated.
    public Task<EncryptionBatchMigrationResult> MigrateBatchAsync(
        IReadOnlyList<EncryptionMigrationItem> items, EncryptionContext targetContext,
        BatchMigrationOptions options, CancellationToken cancellationToken);

    public Task<bool> RequiresMigrationAsync(
        EncryptedData encryptedData, MigrationPolicy policy, CancellationToken cancellationToken);

    // Null for an unknown migration id.
    public Task<MigrationStatus?> GetMigrationStatusAsync(
        string migrationId, CancellationToken cancellationToken);

    public Task<MigrationEstimate> EstimateMigrationAsync(
        MigrationPolicy policy, CancellationToken cancellationToken);
}
```

The framework registers a default with `TryAddSingleton`, so register yours first:

```csharp
using Excalibur.Compliance;
using Microsoft.Extensions.DependencyInjection;

public static class EncryptionMigrationServiceRegistration
{
    public static void Register<TEncryptionMigrationService>(IServiceCollection services)
        where TEncryptionMigrationService : class, IEncryptionMigrationService
    {
        services.AddSingleton<IEncryptionMigrationService, TEncryptionMigrationService>();
    }
}
```

Prove it: derive `EncryptionMigrationServiceConformanceTestKit` and override
`Task<(IEncryptionMigrationService Service, IEncryptionProvider Encryption, IKeyManagementProvider KeyManagement)> CreateServiceAsync()`.
Ensure the key manager has at least one active key before returning, or the migration arms have nothing
to migrate to.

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
