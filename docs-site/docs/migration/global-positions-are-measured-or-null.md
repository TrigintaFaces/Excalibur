---
title: Global positions are reported only where they are measured
sidebar_label: Global positions are measured or null
description: StoredEvent.GlobalPosition becomes long?, the global-stream read returns PositionedEvent, and MongoDB stops reporting positions.
---

# Global positions are reported only where they are measured

Three related changes, all made so that a global position you receive is one the store actually
allocated:

| Surface | Before | Now |
|---|---|---|
| `StoredEvent.GlobalPosition` | `long`, `0` when the store did not assign one | `long?`, `null` when the store does not assign one |
| `IGlobalStreamQuery.ReadAllAsync` / `ReadByEventTypeAsync` | `IReadOnlyList<StoredEvent>` | `IReadOnlyList<PositionedEvent>` |
| MongoDB `AppendResult.FirstEventPosition` / `LastEventPosition` | a number from its sequence counter | `null` |

## Why the change

`0` meant two things on one axis. `GlobalStreamPosition.Start` is position `0`, "nothing delivered yet",
and `StoredEvent.GlobalPosition` also used `0` to mean "this store does not assign a position". Several
per-aggregate reads on stores that do allocate positions (Oracle and SQLite `LoadAsync`, and the
transactional-projection history on SQL Server, PostgreSQL, Oracle and SQLite) also returned `0` for
events that had a real position. Code that read the position from a loaded event got a value the store
never measured, and nothing failed.

MongoDB reported a number on append and `0` on read-back for the same event. Its counter reserves a block
before the events are written, so two writers can commit in the opposite order and the numbers are not a
commit-ordered prefix. It now reports no position, like the other document and key-value stores.

## What you need to change

**Reading `StoredEvent.GlobalPosition`.** The property is now `long?`. A store that allocates positions
(SQL Server, PostgreSQL, Oracle, SQLite, in-memory) sets it on every read path. Cosmos DB, DynamoDB,
Firestore, MongoDB and Redis leave it `null`. Replace a `0` check with a `null` check:

```csharp
// before
if (stored.GlobalPosition > 0) { Track(stored.GlobalPosition); }

// after
if (stored.GlobalPosition is { } position) { Track(position); }
```

**Reading the global stream.** Each item is a `PositionedEvent`. Its `GlobalPosition` is a `long` that is
always 1 or more, and the event is on `Event`:

```csharp
var page = await query.ReadAllAsync(position, 500, cancellationToken);
foreach (var item in page)
{
    Apply(item.Event);
    position = new GlobalStreamPosition(item.GlobalPosition, item.Event.Timestamp);
}
```

**Implementing `IGlobalStreamQuery`.** Return `PositionedEvent` values. The constructor throws for a
position below 1, so a store with no global order cannot implement the interface by returning `0`.

**Constructing `StoredEvent` in tests.** An event built without `GlobalPosition` now has `null`, not `0`.
If a test fed such events to a positioned projection or to recovery, give each one the position the
scenario intends.

**MongoDB lag checks.** A check that compared `AppendResult.LastEventPosition` with positions read back
from MongoDB never worked: the read side was always `0`. Both sides are now `null`. MongoDB has no global
feed, so there is no lag to measure from the store.

## Projection recovery

`IProjectionRecovery.ReapplyAsync` over a positioned projection store writes the highest position it
folded, so the live processor can advance the row afterwards. If any event it folds has no position,
because the event store reports none, recovery now throws `InvalidOperationException` naming the store
before writing anything. Previously it wrote a row the live processor could not advance.
