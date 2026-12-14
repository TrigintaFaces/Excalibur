---
sidebar_position: 7
title: Google Firestore
description: Cloud-native Firestore provider with real-time listeners, hierarchical collections, and batch writes.
---

# Google Firestore Provider

The Firestore provider implements `ICloudNativePersistenceProvider` for Google Cloud workloads with real-time document listeners, hierarchical collection paths, and batch write support.

## Projection tenant isolation

This provider's projection store is **estate-wide**: it does not add a tenant predicate to
projection reads or writes. A tenant routing rule or tenant-presence decorator does not add row
isolation when tenants share a destination. Row-discriminator multi-tenancy refuses an unmarked
projection store during registration.

Use an explicitly estate-wide read model for cross-tenant processing. For tenant-confined projections,
use a store that enforces the partition, such as SQL Server or PostgreSQL, together with a source
isolated to that tenant. See [projection tenant boundaries](../event-sourcing/projections.md#tenant-boundaries-during-global-stream-processing).

## Before You Start

- **.NET 10.0**
- A Google Cloud project with Firestore enabled
- Familiarity with [data access](../data-access/index.md) and [IDb interface](../data-access/idb-interface.md)

## Installation

```bash
dotnet add package Excalibur.Data.Firestore
```

**Dependencies:** `Excalibur.Data.Abstractions`, `Google.Cloud.Firestore`

## Quick Start

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddExcaliburFirestore(firestore =>
{
    firestore.ProjectId("my-gcp-project");
});
```

## Registration

The builder API (`IFirestoreDataBuilder`) supports multiple connection approaches matching GCP SDK patterns:

```csharp
// Project ID with Application Default Credentials (ADC)
services.AddExcaliburFirestore(firestore =>
    firestore.ProjectId("my-gcp-project"));

// Project ID with explicit credentials
services.AddExcaliburFirestore(firestore =>
    firestore.ProjectId("my-gcp-project")
             .CredentialsPath("/path/to/service-account.json"));

// Project ID with inline JSON credentials
services.AddExcaliburFirestore(firestore =>
    firestore.ProjectId("my-gcp-project")
             .CredentialsJson(jsonString));

// Emulator (local development)
services.AddExcaliburFirestore(firestore =>
    firestore.ProjectId("test-project")
             .EmulatorHost("localhost:8080"));

// Existing FirestoreDb instance
services.AddExcaliburFirestore(firestore =>
    firestore.Client(existingFirestoreDb));

// Client factory (for custom configuration)
services.AddExcaliburFirestore(firestore =>
    firestore.ClientFactory(sp => CreateFirestoreDb(sp)));

// IConfiguration binding
services.AddExcaliburFirestore(firestore =>
    firestore.BindConfiguration("Firestore"));
```

All registrations include `ValidateOnStart` for options validation.

:::tip Additive Credentials

Unlike other providers where connection methods are strictly last-wins, Firestore credential methods are **additive** — `ProjectId()` and `CredentialsPath()`/`CredentialsJson()` can coexist. Only `Client()` and `ClientFactory()` clear all other connection state (last-wins).
:::

### Subsystem Registration

Each Excalibur subsystem supports Firestore via its own builder:

```csharp
services.AddExcalibur(excalibur =>
{
    // Event Sourcing
    excalibur.AddEventSourcing(es =>
        es.UseFirestore(firestore =>
            firestore.ProjectId("my-project")
                     .CollectionName("events")));

    // Saga
    excalibur.AddSaga(saga =>
        saga.UseFirestore(firestore =>
            firestore.ProjectId("my-project")
                     .CollectionName("sagas")));

    // Inbox (idempotency)
    excalibur.AddInbox(inbox =>
        inbox.UseFirestore(firestore =>
            firestore.ProjectId("my-project")
                     .CollectionName("inbox")));

    // Outbox (reliable messaging)
    excalibur.AddOutbox(outbox =>
        outbox.UseFirestore(firestore =>
            firestore.ProjectId("my-project")
                     .CollectionName("outbox")));
});

// The outbox processor requires an explicitly registered dead-letter queue for messages
// that exhaust their retries, or it throws on its first poll.
services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
```

`NullDeadLetterQueue` **discards** exhausted messages: they are dropped, and nothing retains
them for inspection or replay. Registering it is a deliberate choice to accept that loss, not
boilerplate. No store-backed dead-letter queue ships for Firestore, so a deployment that must
keep exhausted messages registers its own `IDeadLetterQueue` implementation instead.

The event store writes each event's declared `[MessageName]` -- not its CLR type name -- to the stored event-type field, and resolves that name back to a CLR type through the registered event-type registry on read. See [Stable Message Names](../event-sourcing/domain-events.md#stable-message-names).

### Change Data Capture

```csharp
services.AddCdcProcessor(cdc =>
{
    cdc.UseFirestore(firestore =>
    {
        firestore.ProjectId("my-project")
                 .CollectionPath("orders")
                 .ProcessorName("order-processor")
                 .MaxBatchSize(100)
                 .PollInterval(TimeSpan.FromSeconds(5))
                 .WithStateStore(state =>
                     state.TableName("cdc-checkpoints"));
    })
    .TrackTable("orders", t => t.MapAll<OrderChangedEvent>())
    .EnableBackgroundProcessing();
});
```

#### What the Firestore change feed can and cannot observe

This provider derives events from document snapshots. Run its continuous listener through `StartAsync`
or `EnableBackgroundProcessing()`, as shown above. The listener watches the configured collection or
collection group without a manual batch prefix.

**Manual batches are unsupported.** `ProcessBatchAsync` rejects a batch with `NotSupportedException`
before reading documents, invoking the handler, or accessing the checkpoint store. Changing `MaxBatchSize`
does not enable this path; use the listener instead.

The listener exposes `Added`, `Modified`, and `Removed` categories for observed snapshot changes.
These are snapshot categories: an initial `Added` can describe a document that already existed.
They do not guarantee every business creation or deletion. In particular, a removed document's last
update time can fall behind the stored watermark and be filtered out.

**Reattachment does not recover the missing change history.** It receives current document state,
which may be delivered again subject to the stored watermark. Versions overwritten while the processor
was detached are unavailable; a document changed three times may appear only in its final state.
The listener therefore does not guarantee every delete or intermediate version across a restart.

Workloads that require durable change history need an application-owned journal and capture protocol,
including atomic source writes and journal appends, ordered replay, and retention rules. This provider
does not create or enforce that protocol; pointing its listener at another collection alone does not
establish those guarantees.

## Builder Methods

### Connection Methods

All 6 subsystem builders share GCP-specific connection methods:

| Method | Description | Behavior |
|--------|-------------|----------|
| `ProjectId(string)` | GCP project ID | Additive with credentials |
| `CredentialsPath(string)` | Path to service account JSON | Additive with ProjectId |
| `CredentialsJson(string)` | Inline service account JSON | Additive with ProjectId |
| `EmulatorHost(string)` | Firestore emulator endpoint | Additive with ProjectId |
| `Client(FirestoreDb)` | Pre-configured instance | Last-wins (clears all) |
| `ClientFactory(Func<IServiceProvider, FirestoreDb>)` | Factory for custom creation | Last-wins (clears all) |
| `BindConfiguration(string)` | Bind from `IConfiguration` section | Last-wins (clears all) |

### Domain Methods

| Method | Description | Available On |
|--------|-------------|-------------|
| `CollectionName(string)` | Firestore collection name | 5 builders (not CDC) |
| `CollectionPath(string)` | Hierarchical collection path | CDC only |
| `ProcessorName(string)` | CDC processor name | CDC only |
| `MaxBatchSize(int)` | CDC batch size | CDC only |
| `PollInterval(TimeSpan)` | CDC polling interval | CDC only |
| `WithStateStore(Action<ICdcStateStoreBuilder>)` | CDC state store config | CDC only |

## Collection Hierarchies

Firestore supports hierarchical document/collection paths:

```csharp
var key = new PartitionKey("users/user-123/orders", "/collection");
var orders = await provider.QueryAsync<Order>(
    queryText: "",
    key,
    parameters: null,
    consistencyOptions: null,
    cancellationToken: ct);
```

## Configuration Binding

Bind Firestore options from `appsettings.json`:

```json
{
  "Firestore": {
    "ProjectId": "my-gcp-project",
    "CredentialsPath": "/path/to/service-account.json",
    "EmulatorHost": null,
    "DefaultCollection": "default",
    "TimeoutInSeconds": 30,
    "MaxRetryAttempts": 3
  }
}
```

```csharp
services.AddExcaliburFirestore(firestore =>
    firestore.BindConfiguration("Firestore"));
```

## See Also

- [Data Providers Overview](./index.md) — Architecture and core abstractions
- [Cosmos DB Provider](./cosmosdb.md) — Azure cloud-native alternative
- [DynamoDB Provider](./dynamodb.md) — AWS cloud-native alternative
