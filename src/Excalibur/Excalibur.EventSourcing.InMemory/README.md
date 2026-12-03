# Excalibur.EventSourcing.InMemory

In-memory event store implementation for Excalibur.EventSourcing. Intended for testing and development scenarios.

Reads return detached event payload and metadata buffers, including partial and global-stream reads.
Changing a returned buffer cannot change stored history or another read's result. Record identity is
not stable across reads; compare event identifiers, versions and values. Erasure does not revoke data
already returned to a caller. All stored data is lost when the process stops.

## Append retries

An event ID belongs to one ordered append batch within its tenant. Retrying that complete batch
against the same stream returns `AlreadyCommitted` with its original stream version, even after
other appends. Partial overlaps, reordered batches, duplicate or blank IDs, null events, and reuse
in another stream throw `ArgumentException` for `events` without writing the rejected batch.
Serialization callbacks that append recursively cause admission to be checked again before writes.

Receipts survive erasure so a retry cannot restore erased payloads; retry positions remain null.
The test-only `Clear()` operation resets events and receipts. Clearing during serialization rejects
the outer append before it can write into a detached stream.

This is an identity-only receipt, not a payload fingerprint. Callers must preserve the original
events, order, payloads and expected version when retrying. Recognition of matching IDs does not
validate changed content. These guarantees describe this development provider, not certification
of every persistent provider or durable operation receipts across process restarts.

## Global query pages

Global query pages retain only the earliest requested matching events and copy only their payload
buffers. Selection memory scales with the page size and returned payloads, rather than the entire
remaining history or number of streams. Reads still scan the stored history, so this is not a bound
on latency or cancellation responsiveness. Cursors remain exclusive; zero-sized pages are empty.
The global query is estate-wide, and a page limit does not make it tenant-confined.

## Installation

```bash
dotnet add package Excalibur.EventSourcing.InMemory
```

## Quick Start

```csharp
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es => es.UseInMemory()));
```

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.

## Bounded stream reading

Resolve `IEventStoreStreamReader` through the selected `IEventStore.GetService` boundary. Supply the
captured `KeyedTenantPartition`, aggregate ID and aggregate type to both `GetHeadAsync` and
`LoadPageAsync`. The provider checks the caller's current tenant authority, then addresses that exact
partition without rereading ambient tenancy. A later scope change can reject a subsequent request;
it cannot redirect a read to another tenant.

`GetHeadAsync` returns the current committed maximum version, or `-1` for an empty stream.
`LoadPageAsync` returns at most the positive requested count, strictly after the supplied version.
Pages contain the next consecutive versions, including erasure tombstones; a missing intervening
row fails instead of skipping history. Returned payload and metadata buffers are detached. Selection
uses binary search and copies only the page, so the limit bounds rows and returned payload copies,
not individual payload size. Both operations observe state under the stream lock; separate calls do
not constitute a shared snapshot or fence later erasure.

This provider remains process-local. The live-subscription polling path has not yet been switched to
this capability; its existing `MaxBatchSize` still bounds handler delivery only. The
`AggregateHandlers` sample exercises the bounded capability directly with generated metadata in
managed and native execution. The existing store registration exposes it without a new template.
