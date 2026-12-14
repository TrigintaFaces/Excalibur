# Architecture — Excalibur.Cdc.DynamoDb (DynamoDB Streams)

This document states what the DynamoDB Streams CDC provider guarantees, how, and what it does **not**
prove. The shared fault decision every provider uses is described in `Excalibur.Cdc/ARCHITECTURE.md`.

## Am I exposed?

| Ask | If yes |
|---|---|
| Do you run more than one processor with the same `ProcessorName`? | Each instance reads every shard, so every change is handled by every instance. The checkpoint no longer moves backwards (see below), but the duplicates are not prevented: run one instance per name. |
| Did you set `StartPosition`? | It is used **instead of** the saved checkpoint on every start, not only the first. The records it re-reads are delivered again; the stored checkpoint is not lowered by it. |
| Is the stream's retention (24 hours) shorter than your worst-case outage? | Records are trimmed before the processor reaches them. That is loss outside this package's control. What happens next is `CdcOptions.RecoveryStrategy`: the default `FallbackToEarliest` reopens the shard at the trim horizon, `FallbackToLatest` at the newest record, `Throw` stops. |
| Does your handler have side effects beyond an idempotent write? | Delivery is at-least-once. They can run more than once. |

## Guarantees

### Delivery is at-least-once per shard, and the duplicate window after a handler fault is the rest of that shard batch

**Every stream record is handed to the handler at least once. Within a shard, records are delivered in
sequence-number order. When a handler throws, the shard's iterator is re-pointed after the last record
that succeeded, that prefix is checkpointed, and the failed record and everything after it in the batch
are delivered again.** After a process crash, the window is everything since the last checkpoint, which
is written once per successfully handled shard batch (at most `MaxBatchSize` records per shard).

**There is no ordering across shards.**

### A fault never advances past the failed record

**A shard's in-memory position moves only after the handler returned for that record, and the iterator
advances past a batch only when the shared guard reports the whole batch clean.**

### The checkpoint never moves backwards on any shard

**`DynamoDbCdcStateStore` writes a checkpoint only if it is at or beyond the stored one on every shard
the stored one names, and reports `RefusedAsStale` otherwise.** A position is a map of shard id to
sequence number, which is only partially ordered:

| incoming vs stored | outcome |
|---|---|
| every stored shard present and at or beyond its stored sequence; extra shards allowed | `Advanced` |
| any stored shard behind, or missing | `RefusedAsStale` |
| ahead on one shard and behind on another | `RefusedAsStale` |
| a different stream ARN | `Advanced` (nothing in it is comparable) |

Sequence numbers compare as decimal numbers, not as text. The read, the comparison and the write are
one compare-and-set: the `PutItem` is conditioned on the stored `positionData` being exactly the value
that was read, and a lost condition re-reads; three lost conditions in a row report `Contended`. The
typed `SavePositionAsync` overload does not throw on a refusal, because the stored position is already
at or beyond the one offered — it RETURNS `RefusedAsStale`, and the processor's confirm advances its
in-memory position only on `Advanced`, so a refused save leaves that position where it was.

**What this does and does not buy with two processors under one name:** the one holding the checkpoint
keeps advancing it; the trailing one's saves are refused until it overtakes on every shard. The
checkpoint therefore never regresses, and a restart replays nothing older than the leader's last save.
It does **not** stop both instances handling every record.

### A trimmed shard position is recovered by the configured strategy

**When `GetShardIterator` rejects a shard's saved sequence number with `TrimmedDataAccessException`, the
shard reopens where `CdcOptions.RecoveryStrategy` says: `FallbackToEarliest` at `TRIM_HORIZON`,
`FallbackToLatest` at `LATEST`, `InvokeCallback` reports through `OnPositionReset` then opens at
`TRIM_HORIZON`, `Throw` rethrows and the processor stops.** A `GetRecords` that meets trimmed data drops the
shard's iterator so the next discovery reopens it through the same decision. The records between the saved
position and the trim horizon are gone either way; the strategy only chooses how much retained history is
replayed. A processor constructed without `CdcOptions` behaves as `Throw`.

## How it is achieved

- **Position after the handler.** `DynamoDbCdcProcessor.cs:596` records the sequence number only after
  `eventHandler` returned.
- **Fault path.** `DynamoDbCdcProcessor.cs:605-639`: the iterator is re-pointed to resume after the
  handled prefix (`:611`), the prefix is confirmed without masking the handler exception, and the fault
  is captured.
- **The durability gate.** `DynamoDbCdcProcessor.cs:645-656`: the iterator advances and the batch is
  confirmed only when `CdcFatalGuard.Decide` returns `AdvanceCheckpoint`.
- **Trimmed-position recovery.** `DynamoDbCdcProcessor.cs:549` recognises the trim through
  `DynamoDbStalePositionDetector`; `ResolveTrimmedPositionAsync` (`:572`) applies the strategy; `:731` drops an
  iterator that meets trimmed data.
- **The monotonic write.** `DynamoDbCdcStateStore.cs:161-238` (`SaveMonotonicAsync`): consistent read,
  `IsAtOrBeyond` (`:244`), conditional `PutItem` (`:209`, `:214`); `CompareSequenceNumbers` (`:267`)
  orders sequence numbers numerically.

## Evidence

- **Monotonic checkpoint, real DynamoDB (LocalStack)** — `DynamoDbCdcStateStoreMonotonicCheckpointShould`:
  an older sequence, a dropped shard and a crossed position are each refused and leave the stored
  position unchanged; progress, a new shard, the same position and a different stream are admitted;
  `"100"` follows `"99"`. Never skip-gated. RED against the former unconditional `PutItem`.
- **The checkpoint store contract, real DynamoDB** — `DynamoDbCdcStateStoreConformanceTests`.
- **Redelivery after a handler fault** —
  `DynamoDbCdcProcessorRedeliveryShould.RedeliverFaultedRecord_OnNextPoll_WhenHandlerThrows_NotAdvancePastIt`
  (unit, mocked Streams client). **Against a real stream: UNVERIFIED** — LocalStack is used for the
  table, not for a stream read in any test here.
- **The durability gate is load-bearing** —
  `CdcCheckpointAdvanceGateShould.GateEveryPollBatchDurableAdvanceOnTheAdvanceCheckpointField`.
- **Trimmed-position recovery** — `DynamoDbCdcStalePositionRecoveryShould` (unit): each strategy opens the
  shard where it should, `Throw` and an absent `CdcOptions` stop, and the strategy is taken from the
  `CdcOptions` registered in a real `ServiceCollection`. The Streams client is faked to throw the SDK's own
  `TrimmedDataAccessException`; **that a real stream raises exactly that for a trimmed sequence number is
  UNVERIFIED here** — no emulator trims a stream.
- **The crash window: UNVERIFIED.** No test kills the process between a handled record and its
  checkpoint.

## Consumer obligations

1. **Handlers MUST be idempotent.** `(ShardId, SequenceNumber)` identifies a record; `EventId` is the
   stream's own record id.
2. **Run one processor per `ProcessorName`.** This package has no leader election or shard leasing.
3. **Do not use `StartPosition` to rewind a running consumer.** Delete the checkpoint
   (`DeletePositionAsync`) to start over; a lower position cannot overwrite a higher stored one.
4. **Keep outages inside the stream's 24-hour retention, and choose the recovery strategy for when you
   do not.**

## Known gaps

- **Two processors under one name both handle every record.** The checkpoint is protected; the work is
  not divided.
- **A refused save is silent on the typed overload.** Only the `ICdcStateStore` overload reports
  `RefusedAsStale`; nothing is logged for it.
- **The in-memory state store has no guard.** `InMemoryDynamoDbCdcStateStore` is a test double and
  writes unconditionally.
