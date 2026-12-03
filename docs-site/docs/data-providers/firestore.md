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

Firestore exposes no server-side change log, so this provider derives changes from the documents
themselves. That bounds what it can tell you, and the bounds differ between the two ways of driving it.

`EnableBackgroundProcessing()` — used in the example above — attaches a **real-time listener to the whole
collection**. Every document is watched regardless of collection size, which is why it is the recommended
way to run this provider.

Driving the processor **manually**, one batch per call, is different: each call reads a bounded prefix of
the collection ordered by document id, sized from `MaxBatchSize`. **A change to a document whose id sorts
beyond that prefix is not observed, and nothing reports that it was missed** — the call succeeds, the
checkpoint advances over the documents it did read, and the processor looks healthy. With the default
`MaxBatchSize` of 100 the prefix is 200 documents, so this affects any collection larger than that.
If you drive batches manually, either keep the collection within the prefix or raise `MaxBatchSize` above
the collection size.

**The two modes also differ in WHAT they report, not only in how much they see.** The listener receives
each change as Firestore emits it and distinguishes creations, modifications and deletions. Manual batch
polling reads current documents, so it reports every change as a modification: a creation is
indistinguishable from an update, and **a deletion is not observable at all** — the document simply stops
appearing.

**Across a restart, the listener replays nothing.** On reattach it receives current document state, not
the changes that occurred while it was detached. A process that is down for a minute does not get that
minute's history; it gets whatever the documents look like now, which for a document changed three times
is one change carrying the final state.

If your workload needs deletion records, replay across a restart, or a change feed that is complete
independently of collection size, maintain an append-only journal collection written in the same
transaction as your document writes, and track that collection instead. Treat the behaviour above as the
contract this provider actually offers, and do not rely on manual batch polling as a durable change feed.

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
