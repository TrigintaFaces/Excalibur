# Architecture — Excalibur.Cdc.Firestore (Firestore snapshot listener)

This document states what the Firestore CDC provider guarantees, how, and what it does **not** prove.
The shared fault decision every provider uses is described in `Excalibur.Cdc/ARCHITECTURE.md`.

**Firestore has no change log.** This provider observes a collection through a real-time snapshot
listener (`StartAsync`), and orders what it sees by each
document's update time, then its document id. That is a watermark over current documents, not a
replay of a log, and most of the gaps below follow from it.

## Am I exposed?

| Ask | If yes |
|---|---|
| Do you need every delete, or every intermediate version of a document? | Neither is guaranteed. Polling cannot see a delete or a version overwritten before the poll; the listener cannot replay what happened while the processor was down. Write an append-only journal collection in the same transaction as your document writes, and capture that instead. |
| Do you run more than one processor with the same `ProcessorName`? | Both handle every change. The checkpoint does not move backwards; the trailing processor's save is refused, and that refusal **stops** it. |
| Does your handler have side effects beyond an idempotent write? | Delivery is at-least-once for what the provider observes. They can run more than once. |

## Guarantees

### Each observed change is checkpointed only after its handler returned

**On the listener path the checkpoint is saved once per change, after the handler returned for that
change; a handler throw skips the save, so that change is observed again after a restart.** The
duplicate window after a handler fault or a crash is therefore at most the in-flight change, for
changes the listener redelivers.

### The checkpoint never moves backwards

**`FirestoreCdcStateStore.SavePositionAsync` reads the stored position and writes the new one in one
Firestore transaction, and refuses with `FirestoreStalePositionException` when the stored position is
later in (update time, document id ordinal) order.** The `ICdcStateStore` overload reports that refusal
as `RefusedAsStale`; a transaction that exhausts its retries on contention (`ABORTED`) is reported as
`Contended` by BOTH overloads, so a caller holding the provider-typed store reads it rather than having
to catch `Grpc.Core`'s own type. The processor advances its published position only on `Advanced`.
Equal positions are admitted. Every document written in one commit shares an update time,
which is why the document id is part of the comparison. A position with no update time is the beginning of
the collection: it is refused once a position with an update time is stored, and admitted when nothing is.

### The listener hands changes over in checkpoint order

**Each snapshot's changes are ordered by (update time, document id ordinal) before they reach the
handler — the same order the checkpoint compares.** A snapshot lists changes in document-id order, so
without this a later-stamped change could be confirmed first and a crash before the next would leave every
earlier-stamped change of that snapshot behind the checkpoint, filtered out on restart. Snapshots arrive in
commit order, so ordering within one snapshot is sufficient.

### A refusal on the listener path stops the processor

**The listener path confirms through the typed overload, so a refusal surfaces as
`FirestoreStalePositionException`, which the shared guard classifies as fatal: the processor stops
loudly, without advancing.** That is what happens to the trailing processor when two share a name.

## How it is achieved

- **Save after the handler.** `FirestoreCdcProcessor.cs:605-616`: the handler runs, then the in-memory
  position, then `ConfirmPositionAsync`. The fatal arm (`:618`) and the general arm both unwind before
  the save.
- **Checkpoint order.** `FirestoreCdcProcessor.cs:507` orders each snapshot's changes by (update time,
  document id) in `ProcessSnapshotAsync`.
- **Filtering by watermark.** `FirestoreCdcProcessor.cs` (`ProcessSnapshotAsync`) skips any change whose
  (update time, id) is not after the current position (`FirestoreCdcPosition.IsAfterPosition`).
- **The monotonic write.** `FirestoreCdcStateStore.cs:145-164`: `RunTransactionAsync` reads the stored
  document, compares (update time, document id), throws on a stale save, otherwise `transaction.Set`.
- **A manual batch is refused.** `ProcessBatchAsync` throws `NotSupportedException` naming `StartAsync`
  before it reads anything (`FirestoreCdcBatchPathRefusalShould`). The traversal it replaces paged in
  document-id order while the watermark orders by update time: it reported a positive count, never
  advanced the stored position, and passed over documents its own position had moved beyond, with no
  error. A sound manual traversal needs every page read at one instant and a full collection scan per
  call; this provider does not ship one. `GetCurrentPositionAsync` returns the last confirmed position.

## Evidence

- **Monotonic checkpoint, real Firestore emulator** — `FirestoreCdcStateStoreOptimisticConcurrencyIntegrationShould`:
  an older update time is refused and leaves the stored position unchanged; a newer one is admitted; at
  an equal update time a lower document id is refused, and a higher one and the same position are
  admitted; a position with no update time is refused over a stored watermark and admitted when nothing
  is stored. Never skip-gated.
- **The checkpoint store contract, real emulator** — `Excalibur.Dispatch.Integration.Tests.Cdc.FirestoreCdcStateStoreConformanceTests`.
- **The confirmed position is the durable one** — `FirestoreCdcConfirmedPositionShould` (unit).
- **A manual batch is refused before anything is read** — `FirestoreCdcBatchPathRefusalShould` (unit): the
  handler is never invoked and the checkpoint store is never touched.
- **No change is left behind the checkpoint by a crash, real emulator** —
  `FirestoreCdcDeliveryOrderIntegrationShould`: two documents whose id order and time order disagree, a
  crash on the second, a restart; the lower-stamped one is handed over first and both are handled. Never
  skip-gated. RED on the former id-order delivery (the lower-stamped change was never delivered).

### Over a collection group, documents are told apart by path

**With `UseCollectionGroup`, the checkpoint order is (update time, full document path ordinal), and a
change's `DocumentId` is that path.** Two documents with the same id under different parents, written in
one commit, share an update time and an id; ordered by id they tie, and once the first is confirmed the
second is never delivered. The path is unique, so they do not tie. A plain collection still orders by the
bare id, which is unique within it.

Evidence: `FirestoreCdcCollectionGroupTieIntegrationShould`, against the emulator: two such documents, a
crash between them, and the resumed processor must deliver both. It fails when the order uses the bare id.

A collection-group position stored by an earlier prerelease holds a bare id and is not migrated; delete that
processor's stored position so it starts again.

## Consumer obligations

1. **Handlers MUST be idempotent.** `(CollectionPath, DocumentId, UpdateTime)` identifies one observed
   version.
2. **Run one processor per `ProcessorName`.** A second one stops on its first refused save.
3. **Do not rely on this provider for deletes or for every version.** Capture a journal collection if
   you need either.

## Known gaps

- **Deletes and overwritten versions can be missed** — see the first row of *Am I exposed?*. A removed
  document's last update time is usually behind the watermark, so the listener's removal can be
  filtered out. This too is argued from the code; no test deletes a document under the listener.
- **`RecoveryStrategy` has no effect here, by design.** The position is a watermark over documents that
  exist now, not a pointer into a log that can be truncated, so there is no stale position to recover;
  `FirestoreStalePositionDetector` is not used by the processor.
- **The in-memory state store has no guard.** `InMemoryFirestoreCdcStateStore` is a test double.
