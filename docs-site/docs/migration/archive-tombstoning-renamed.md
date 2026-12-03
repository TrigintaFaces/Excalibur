---
title: Archive payload clearing renamed to tombstoning
sidebar_label: Archive tombstoning renamed
description: DeleteEventsUpToVersionAsync became TombstoneArchivedEventsUpToVersionAsync in 10.0.0-alpha.13, along with the provider request types. Identical signatures, a mechanical rename — and one word that now means two different things.
---

# Archive payload clearing renamed to tombstoning

Three published members were renamed in `10.0.0-alpha.13`. The signatures are unchanged, so this is a
mechanical find-and-replace, but it is a **compile break** and it was not recorded when it shipped.

**Present up to and including `10.0.0-alpha.12`. Renamed from `10.0.0-alpha.13` onward.** If you are
moving from `10.0.0-alpha.12` or earlier and you implemented `IEventStoreArchive`, or called the archive
members, or constructed the provider request types, your code stops compiling.

## What to change

| Up to `10.0.0-alpha.12` | From `10.0.0-alpha.13` |
| --- | --- |
| `IEventStoreArchive.DeleteEventsUpToVersionAsync` | `IEventStoreArchive.TombstoneArchivedEventsUpToVersionAsync` |
| `Excalibur.EventSourcing.SqlServer.Requests.DeleteEventsUpToVersionRequest` | `Excalibur.EventSourcing.SqlServer.Requests.TombstoneArchivedEventsRequest` |
| `Excalibur.EventSourcing.Postgres.Requests.DeleteEventsUpToVersionRequest` | `Excalibur.EventSourcing.Postgres.Requests.TombstoneArchivedEventsRequest` |

Every parameter list is identical, including the `schema` and `table` defaults on the request
constructors. There is no behavioural change and no alias: rename the call sites.

```csharp
// Up to 10.0.0-alpha.12
var cleared = await archive.DeleteEventsUpToVersionAsync(
    tenant, aggregateId, aggregateType, toVersion, cancellationToken);

// From 10.0.0-alpha.13
var cleared = await archive.TombstoneArchivedEventsUpToVersionAsync(
    tenant, aggregateId, aggregateType, toVersion, cancellationToken);
```

## Why the name changed

The old name said *delete* and the operation does not delete. It **clears the payload of an event and
keeps its row**, so the hot row and its global position survive and a subscriber can still hydrate the
event from the cold archive tier. A reader who took `Delete` at face value would have concluded that the
events were gone and that a subscriber reading past that version would skip them. Neither is true.

:::warning "Tombstone" now carries two unrelated meanings in event sourcing — check which one you are reading
This is the one thing to take away from this page, because the two are opposites.

- **Archive tombstoning**, the operation on this page, moves an event's payload to a cold tier and leaves
  a placeholder row behind. **The data is still retrievable**, and the tiered store stitches hot and cold
  together on read.
- **Erasure tombstoning**, in the compliance path, replaces an event's type with a reserved erasure
  marker. **The data is destroyed**, permanently, and every later reader of that stream meets the marker.

So "the events were tombstoned" is ambiguous on its own. Archive tombstoning is not an erasure and
satisfies no erasure obligation; erasure tombstoning is not reversible by reading cold storage.
:::

## Checking which one a call site means

The two are told apart by the type you are holding, not by the word:

- `IEventStoreArchive` and the `TombstoneArchivedEvents*` request types are the **archive** sense —
  payload moved to cold storage, row retained, data retrievable.
- The erasure sense is reached through the compliance erasure path, never through `IEventStoreArchive`.

If you wrote a comment or a log message saying "tombstoned" against an archive call, say
"archive-tombstoned" or "payload cleared to cold storage" instead. The bare word will be read as the
erasure sense by anyone coming from the compliance documentation.

## See also

- [Version Upgrades](version-upgrades.md) — versioning policy and what each release stage promises.
- [Event store](../event-sourcing/event-store.md) — the archive and tiered-read model.
