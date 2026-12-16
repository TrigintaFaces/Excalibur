# Architecture — Excalibur.Cdc.MongoDB (MongoDB change streams)

This document states what the MongoDB CDC provider guarantees, how, and what it does **not** prove.
The shared fault decision every provider uses is described in `Excalibur.Cdc/ARCHITECTURE.md`.

## Am I exposed?

| Ask | If yes |
|---|---|
| Do you run more than one processor with the same `ProcessorId`? | Each opens its own change stream, so both handle every change. The checkpoint does not move backwards (the trailing one's saves are refused), but the duplicates are not prevented. Run one per id. |
| Is your oplog window shorter than your worst-case outage? | The resume token falls off the oplog and the stream cannot resume. That is loss outside this package's control. The processor stops, unless `RecoveryStrategy` is `FallbackToLatest`, in which case it reopens at the current time and the changes in between are never delivered. The default (`FallbackToEarliest`) stops: there is no earlier position a change stream can open at. |
| Do you drop or rename a watched collection? | The stream is invalidated. The processor checkpoints the invalidation and reopens after it; changes made after the drop are delivered. |
| Does your handler have side effects beyond an idempotent write? | Delivery is at-least-once. They can run more than once. |

## Guarantees

### Delivery is at-least-once, in change-stream order

**Every change the stream yields is handed to the handler at least once, in the order the stream yields
it.** On `StartAsync` the checkpoint is saved after each handled change, so the duplicate window after a
handler fault, a reconnect or a crash is at most the in-flight change. On `ProcessBatchAsync` nothing is
saved until the caller confirms, so a fault, or a batch the caller does not confirm, redelivers the batch (at
most `BatchSize` changes); see the batch-path guarantee below.

### A fault never advances the checkpoint

**The save follows the handler on the success path only; a throw unwinds before it.**

### An invalidation is checkpointed so the stream can move past it

**The invalidate event's own resume token is saved in `startAfter` mode, and the mode is persisted with
the token,** so a cold restart reopens after the invalidation instead of replaying into it. That is the
continuous path; on the batch path it is saved only when nothing of that batch was handed to the handler (below).

### On the batch path the caller confirms; a batch saves nothing, with one exception

**`ProcessBatchAsync` saves no position.** The position the batch reached is held in memory,
`GetCurrentPositionAsync` reports it, and `ConfirmPositionAsync` is what persists it. **Every batch starts
from the stored position**, so a batch the host did not confirm is delivered again on its next call. A host
that dies between a batch returning and its own commit therefore loses nothing. The continuous path
(`StartAsync`) confirms for itself.

**The exception:** an invalidation met before any change of that batch was handed to the handler is saved by
the batch, in `startAfter` mode. Nothing of the caller's is skipped, the returned count is zero so the caller
has nothing to confirm, and without the save every later call would stop at the same invalidation. An
invalidation met after a change was handed over is NOT saved: it becomes the reported position, and the
caller's confirm carries the host across it.

Evidence: `MongoDbCdcInvalidationRecoveryShould` (the four batch-path arms; each condition mutant-proven) and
`MongoDbCdcRestartRedeliveryIntegrationShould` against a real replica set.

### The checkpoint never moves backwards

**`MongoDbCdcStateStore` stores the resume token's hex `_data` string as an order key and writes a
checkpoint only when the stored key is absent or sorts at or before the incoming one; otherwise the
`ICdcStateStore` overload reports `RefusedAsStale`. `SaveStateAsync` is guarded the same way, per namespace:
an entry with an earlier token than the one stored for its namespace is not written and its event count is
not added.** The comparison is in the update's filter, so the
server decides it in the same operation as the write: a filter that excludes a later stored key turns the
upsert into an insert, the unique `(processor_id, namespace)` index rejects it as a duplicate key, and the
store re-reads the key to tell a stale save from a first-write race (which still reports `Contended`).
The typed `SavePositionAsync` does not throw on a refusal, because the stored position is already later —
it RETURNS `RefusedAsStale`. The processor moves its confirmed position, which is the resume token the
change stream is reopened from, only on `Advanced`: a refused or undecided save leaves the resume point
where it was, so a reopen cannot skip past changes no stored checkpoint covers.

The hex `_data` form is a key-string encoding whose byte order is event order; an ordinal string
comparison is therefore the server's own order for MongoDB 4.2 and later.

### A lost resume point stops the processor unless FallbackToLatest is configured

**When the server refuses the saved resume token with a lost-history code (286 ChangeStreamHistoryLost,
280 ChangeStreamFatalError on servers before 4.4, 136 CappedPositionLost), `FallbackToLatest` reopens the
stream with no token, at the current time; `InvokeCallback` reports through `OnPositionReset` and then
stops; `FallbackToEarliest` and `Throw` stop.** Only the error code decides; a message match never does,
because reopening elsewhere after a fault that was not a lost position would skip changes. The reopened
stream's first handled change writes a new, later checkpoint. A processor constructed without `CdcOptions`
stops.

## How it is achieved

- **Save after the handler.** `MongoDbCdcProcessor.cs:664-678` (`ProcessChangesAsync`, the continuous
  path behind `StartAsync`): the handler runs, then the position is saved. `ProcessBatchAsync` (`:193`) saves
  nothing after the handler; the caller's `ConfirmPositionAsync` (`:300`) does.
- **Invalidation.** `MongoDbCdcProcessor.cs:644-652` (continuous) saves the invalidate token in
  `MongoDbChangeStreamResumeMode.StartAfter`; `:238-254` (batch) saves it only when no change was handed
  over first; `MongoDbCdcPosition.TokenString` persists the mode.
- **The monotonic write.** `MongoDbCdcStateStore.cs:167` (`WriteIfNotBehindAsync`), shared by
  `SavePositionAsync` and `SaveStateAsync`: the `Lte` order-key filter (`:182`), the duplicate-key re-read and
  the `RefusedAsStale` result (`:202`); the unique index is created at `:391`.
- **Lost resume point.** `MongoDbCdcProcessor.cs:472` (`OpenCursorAsync`) applies the strategy, classified
  by `MongoDbStalePositionDetector.GetStalePositionErrorCode`.

## Evidence

- **Restart resumes from the confirmed token without loss, real MongoDB** —
  `MongoDbCdcRestartRedeliveryIntegrationShould.ResumeFromConfirmedToken_RedeliversChangesAfterRestart_WithoutDataLoss`.
  Never skip-gated. It saves a real server-issued resume token through the guarded store, so it is a
  liveness check of the guard on a real token. That a SEQUENCE of real tokens always sorts ascending is
  argued from the server's key-string encoding and not separately tested here.
- **Monotonic checkpoint, real MongoDB** — `MongoDbCdcStateStoreMonotonicCheckpointShould`: an earlier
  `_data` is refused and leaves the stored token unchanged, a later one and the same one are admitted,
  and the typed overload neither throws nor regresses. RED against the former unconditional upsert.
- **The checkpoint store contract, real MongoDB** — `MongoDbCdcStateStoreConformanceTests` and
  `MongoDbCdcStateStoreConformanceShould`.
- **Lost resume point, real MongoDB** — `MongoDbCdcLostResumePointIntegrationShould`: a real server token
  whose cluster time is rewritten to 1970 is refused by the server with a code the detector classifies as
  lost; with no recovery and with `FallbackToEarliest` the processor stops; with `FallbackToLatest` it
  reopens and delivers a change made afterwards. Never skip-gated. RED with the recovery removed. **A
  token lost by real oplog rollover, rather than one rewritten to predate the oplog: UNVERIFIED.**
- **Invalidation recovery** — `MongoDbCdcInvalidationRecoveryShould` (unit).
- **Reconnect is bounded** — `MongoDbCdcReconnectBoundShould` (unit).
- **The crash window: UNVERIFIED.** No test kills the process between a handled change and its save.

## Consumer obligations

1. **Handlers MUST be idempotent.** The change's resume token (`Position`) identifies it; `ClusterTime`
   with `DocumentKey` is a usable natural key.
2. **Run one processor per `ProcessorId`.** This package has no leader election.
3. **Size the oplog window against your worst-case outage.**

## Known gaps

- **Two processors under one id both handle every change.** The checkpoint is protected; the work is not
  divided.
- **Recovery applies when the stream is OPENED.** A resume point lost while a cursor is already open
  surfaces from `getMore` and stops `StartAsync` through the shared guard; the strategy applies the next time
  the stream is opened (`ProcessBatchAsync` reopens on every call).
- **A token with no string `_data` is written unconditionally.** Only the BinData form used before
  MongoDB 4.2 lacks it.
- **A refused save is silent on the typed overload,** and the in-memory state store
  (`InMemoryMongoDbCdcStateStore`, a test double) has no guard.
