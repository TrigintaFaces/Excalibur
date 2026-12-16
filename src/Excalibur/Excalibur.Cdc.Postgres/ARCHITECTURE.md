# Architecture — Excalibur.Cdc.Postgres (logical-replication change data capture)

## Which event-driven pattern this is

EVENT-CARRIED STATE TRANSFER. A change event carries the changed column values, not merely the identity of
the row that changed, so a consumer can apply it to a local replica without reading back from the source
database. That is the whole point of change data capture and it is why the ordering and position guarantees
below matter as much as they do.

CONSUMER OBLIGATION: because the state travels with the event, a consumer that skips one has a replica
that is silently wrong rather than merely stale, and nothing downstream detects it. Apply every event, in
position order, and treat a gap as a fault rather than as something to catch up past.


This document states what the PostgreSQL CDC processor guarantees, how it achieves it, and what it does
**not** yet prove. It is a contract, not a description: every claim below is meant to be falsifiable, and
where a guarantee is not enforced by a test we say so rather than assert it.

## Am I exposed?

Four questions you can answer about your own application without reading the rest of this document.

| Ask | If yes |
|---|---|
| Did you register with `AddPostgresCdcWithInMemoryState(...)`? | **The guarantees below do not apply to you.** They are stated in terms of a position that survives a restart, and the in-memory state store does not keep one. Use `AddPostgresCdc(...)` with the Postgres state store for anything you care about. |
| Can two calls to `ProcessBatchAsync` overlap **in one process** — a timer trigger that can fire again before the previous run finishes? | The second call returns `0` without touching the stream, and logs that it was skipped. A return of `0` therefore means either "no changes" or "another call held the processor"; the next call picks the work up. |
| Can the replication slot be dropped, or lost in a failover or restore, while the processor is stopped? | After the processor has saved a position, a missing slot stops it with a `CdcStalePositionException` rather than being re-created. Restore the slot, or clear the processor's state to accept the gap. With the in-memory state store there is no saved position after a restart, so the slot is re-created and the gap is not detected. |
| Are your configured table names unqualified (`orders` rather than `public.orders`) in a database with per-tenant schemas? | Changes from another schema's same-named table will reach your handler. Qualify the name. |
| Does your handler do anything besides the write itself when it sees a `Truncate` — publish, audit, count? | That side effect can run more than once. See the truncate obligation below. |

## Guarantees

### Delivery is at-least-once, and the duplicate window is a whole transaction

**Every change in a committed transaction is delivered to the handler at least once. A change may be
delivered more than once, and the duplicate window is the entire transaction — every change it carried,
not only the change that failed.**

This is the load-bearing sentence for a consumer, because it decides whether their handler is correct.
Nothing in this package deduplicates. There is no per-change marker, no "already seen" record, and
therefore nothing that could skip a change on a replay. Redelivery is complete and duplicative by
construction.

**A multi-table `TRUNCATE` makes that window wider than it looks.** PostgreSQL encodes
`TRUNCATE a, b, c` as a *single* replication message naming every relation, and the processor fans out
one change per relation. If the handler throws on the third, the transaction is not confirmed, and on
resume all three are delivered again — including the two that already succeeded.

### The checkpoint never advances past a change no handler saw

**The durable position never passes the log position of a message until every change that message carried
has been handed to the handler and the handler returned, or the change was rejected by the configured
table filter.**

The two outcomes are deliberately indistinguishable at the point of confirming, because they are not two
values of a variable — they are two different facts about whether the confirm is reachable at all:

```
filtered by configuration   ->  the loop continues     ->  the confirm is reached
the handler throws          ->  the iteration unwinds  ->  the confirm is UNREACHABLE
```

### The slot is never acknowledged ahead of the durable position

**The replication slot's confirmed position is always at or behind the position recorded in the state
store.** A crash between the two writes therefore loses no work: the stream resumes from the slot, which
is the older of the two, and redelivers.

**The slot is acknowledged only on a save outcome that establishes the stored position covers the
position being acknowledged — `Advanced`, or `RefusedAsStale`, which means a position at or beyond it is
already stored.** On `Contended` or `Unknown` — each of which the checkpoint contract requires be treated
as not applied — nothing is acknowledged, the published position stays where it was, a warning is logged
(`CdcCheckpointNotDurableSoWalRetained`), and the transaction is redelivered. **Ordering alone does not
give the guarantee above, and this is the half that was missing:** writing the state store first protects
against a CRASH between the two writes, and protects against nothing when the first write RETURNS to say
it did not happen. A save that is refused leaves the stored position behind while the acknowledgement
tells the server it may discard the write-ahead log in front of it — and that log is the only remaining
copy of everything in the gap. The next start then resumes from a position the server can no longer
serve, stale-position recovery moves the start forward, and the changes in the gap are gone with no
exception raised and a stored position that looks healthy.

**The consumer-visible cost of the refusal path is write-ahead log, not data.** A checkpoint store that
is persistently contended or unreachable makes the server retain WAL for the unacknowledged slot, which
is a disk-space problem on the server and is the same cost the known gap below describes for a stopped
stream. Retaining the log is the safe direction; releasing it is the unrecoverable one.

### A lost slot is refused, never silently re-created

**With `AutoCreateSlot` (the default), the replication slot is created only when the processor has no saved
position. When the processor has a saved position and the slot does not exist, both loops stop with a
`CdcStalePositionException` whose `ReasonCode` is `REPLICATION_SLOT_INVALID`, and no slot is created.** A
slot created at that point would begin at the current write-ahead log position, so every change committed
while the slot was missing would never be delivered and nothing would record that it was skipped. The two
remedies are the consumer's to choose: restore the slot, or clear the processor's state in the state store
(`ClearStateAsync`), which makes the next start a first start and accepts the gap.

### Both loops resume from the slot, and the state store never decides where

**The continuous loop and the batch loop both resume from the replication slot's confirmed position.** The
position in the state store is recorded for observation and never passed to the server as a start point.
This matters because PostgreSQL starts a logical stream at the requested position or the slot's confirmed
position, *whichever is greater*: a start position supplied by the client can only ever move the start
forward of the slot, never back. A client that resumed from its own record would therefore skip, for good,
any change between the slot and that record that had not been delivered.

## How it is achieved

- **The fan-out is inside one iteration.** The continuous loop at `PostgresCdcProcessor.cs:668` and the
  batch loop at `:297` each drain the whole change list for a message before the iteration body
  continues.
- **The confirm sits at the bottom of a later iteration.** `ConfirmCommitAsync` is reachable from exactly
  one branch in each loop (`:692` continuous, `:316` batch), taken only for a commit message. `TRUNCATE`
  is transactional in PostgreSQL, so its commit always arrives as a strictly later message than the
  fan-out that produced the changes.
- **No `catch` sits between the handler and the confirm.** The confirm is not skipped by a flag; an
  exception makes it unreachable. **That absence is the whole mechanism**, which is why the gap below is
  about protecting it rather than about any code that exists today.
- **The confirm's write order is one half of the invariant, and its OUTCOME is the other.**
  `ConfirmCommitAsync` writes the state store first and acknowledges the slot second. **Reversing those
  two writes converts this package from at-least-once to lossy.** So does keeping the order and ignoring
  what the first write returned, which is what this package did until the outcome test was added: both
  confirm paths (`ConfirmPositionAsync` and `ConfirmCommitAsync`) now read the
  `CdcPositionSaveOutcome` and pass it through `CheckpointCovers` before either the published position or
  the slot moves. Widening that predicate to admit every outcome restores the lossy behaviour; narrowing
  it to `Advanced` alone makes the slot un-acknowledgeable whenever a second writer is ahead, which holds
  WAL indefinitely. Both mutants are covered by the arms named under Evidence.
- **Ordering is log-sequence, never wall clock.** The commit timestamp carried on each change is the
  server's own stamp, passed through as data; no decision is made by comparing it to anything.

- **A slot is created only on a first start.** `EnsureReplicationSlotAsync` (`PostgresCdcProcessor.cs:595`)
  runs after the saved position is loaded; when that position is valid it reads `pg_replication_slots` on an
  ordinary connection (`PostgresLostReplicationSlot.cs`) and, if the slot is absent, closes the replication
  connection and throws before `CreatePgOutputReplicationSlot` is reached. The built-in classification treats the
  exception as fatal, so the continuous loop stops rather than reconnecting; a registered
  `IMessageFailureClassifier` that calls it transient makes the loop retry, and each retry refuses again.
- **One resume source.** Both `StartReplication` calls in `PostgresCdcProcessor.cs` (the batch loop and the
  continuous loop) pass no start position, so the server resumes from the slot. The slot's confirmed
  position advances only from the flush position this processor reports, which `ConfirmCommitAsync` sets
  after the transaction's changes were handed off; nothing reports a received-but-undelivered position as
  flushed.

## Evidence

- **The slot is acknowledged only on an outcome that establishes coverage** —
  `PostgresCdcRetentionCoverageShould`: four arms, both sides of the guard. Two for the outcomes it must
  refuse (`Contended`, `Unknown`) and two for the outcomes it must admit (`Advanced`,
  `RefusedAsStale`). Each refusal arm first confirms a non-start position with an accepting outcome, so
  the state under test is a checkpoint that **exists and must not move** — against a processor that has
  confirmed nothing, "refused to advance" and "advanced to the start position" are the same observation
  and the arm would pass vacuously. Widening `CheckpointCovers` to admit every outcome reddens both
  refusal arms; narrowing it to `Advanced` alone reddens the `RefusedAsStale` arm. Both mutants were run.
- **The safety property is also checked as a model, not only as a test** —
  `spec/tla/CdcCheckpointDurability.tla`, arms `_C_AckDefault` (the defect, violating
  `InvRetentionCoversCheckpoint` in six states with no restart and on the default recovery strategy) and
  `_C_AckDefaultFixed` (the fix, holding). Read that module's `SCOPE` block before citing it: it models
  one processor, it treats this package's processor-driven retention as the only retention, and it
  under-approximates the confirm path by bundling the save and the acknowledgement into one step.
- **Multi-table `TRUNCATE`, real PostgreSQL** — `PostgresCdcMultiTableTruncateIntegrationShould`: five
  arms against a real `wal_level=logical` container, never skip-gated, because the defect they lock lives
  in the replication message encoding and a mock returns whatever it was told. They cover a multi-table
  truncate on the batch path, a relation *after the first* matching the configured tables, `CASCADE`, the
  continuous path, and the failure case below.
- **The checkpoint arm is non-vacuous, and the distinction matters.** The failure arm reads the durable
  position **from the state store itself** rather than observing redelivery, so an implementation that
  confirmed early would fail it before redelivery is ever consulted. Its assertion that two relations were
  seen before the failure is the guard that stops the arm passing against an implementation that never
  reached the second relation at all.
- **Resume authority, real PostgreSQL** — `PostgresCdcResumesFromTheSlotIntegrationShould`: two arms, one per
  loop, never skip-gated. Each records a state-store position *ahead* of a change that was not delivered and
  asserts the change is still delivered; a change inserted afterwards is the control that the stream ran.
  With the continuous loop starting from the state store, its arm fails on exactly that assertion.
- **Lost slot, real PostgreSQL** — `PostgresCdcLostSlotIntegrationShould`: never skip-gated. Each loop
  delivers a change (so a position is saved), the slot is dropped, a change commits while it is missing, and
  the restart must throw `CdcStalePositionException` and leave no slot behind. Before the refusal existed both
  arms re-created the slot and streamed on. A liveness arm clears the state and shows the next start creates
  the slot and delivers.
- **Single caller, real PostgreSQL** — `PostgresCdcConcurrentInvocationIntegrationShould`: a second
  overlapping `ProcessBatchAsync` returns `0` without touching the stream, and a sequential call after the
  first still runs.
- **Independent reliability review, 2026-09.** An adversarial review of the checkpoint invariant attempted
  to construct a violating interleaving for a single caller and could not.

## Consumer obligations

1. **Handlers MUST be idempotent, and here is what to key on.** At-least-once is the guarantee, so applying
   the same change twice must be safe. For an insert, update or delete, the change carries `KeyColumns`, and
   `(TableName, KeyColumns)` identifies the row. If you would rather not build that yourself, registering an
   idempotency filter deduplicates on the event's position before your handler runs.
2. **A truncate carries NO key columns, so it needs a different key.** This is the obligation most easily
   missed, and it fails in two steps. First, a truncate *looks* idempotent — truncating an empty table is
   harmless — until the handler does something else alongside it, such as publishing a notification or
   writing an audit row. Second, the obvious guard does not fit: a truncate has no row, so it is created
   without key columns and a `(table, primary key)` dedup has nothing to grip. Its identity is
   `(TransactionId, SchemaName, TableName)`.
3. **Treat a `0` from `ProcessBatchAsync` as "nothing this time", not "nothing left".** The processor is
   registered as a singleton, and an overlapping second call is refused: it returns `0` and logs the skip
   rather than sharing the stream. The next call delivers whatever was pending.
4. **A configured table name matches on suffix.** `orders` matches `public.orders` *and* `audit.orders`.
   This errs toward delivering more than you asked for, never less — but in a schema-per-tenant deployment
   it means changes from another tenant's schema reach your handler. Qualify the name if that matters.
6. **A column whose value was not transmitted MUST NOT be applied.** PostgreSQL stores a large value out
   of line and sends it only when it CHANGES, so an update touching some other column carries that one
   with no value at all. `PostgresDataChange.IsValueUntransmitted` says so, `NewValue` is `null`, and
   `HasChanged` is `false`. Writing anything for that column -- the null, a default, a placeholder --
   replaces contents the source still holds, and nothing downstream can detect that it happened. This is
   the one obligation here whose violation is silent on both sides: the write succeeds and the row looks
   well-formed. If you apply changes by filtering on `HasChanged` you already satisfy it; if you iterate
   every column, check the flag.
   <br/>Note that `null` alone cannot carry this: a column genuinely set to SQL NULL arrives the same way,
   and the flag is the only thing separating the two.

5. **Batch size is a floor, not a ceiling.** A transaction is always processed whole, so a single
   transaction larger than the configured batch is delivered in full rather than split. Splitting it left a
   handled prefix unconfirmed and replaying forever, which is why it is not done.

## Known gaps

- **A lost slot is detected only against a saved position.** With the in-memory state store, or after the
  processor's state was cleared, there is no saved position, so a missing slot is created at the current
  write-ahead log position and changes committed while it was missing are not delivered. A slot that exists
  but was re-created by someone else behind a saved position is not detected either.

- **By default, a handler that fails deterministically stalls the stream indefinitely and pins write-ahead
  log on the server — and the remedy is opt-in.** A fault is classified before the loop decides what to do.
  With no `IMessageFailureClassifier` registered, only a small set of definitively non-retryable framework
  exceptions counts as fatal and **anything unrecognised is treated as transient**, so an ordinary handler
  exception reconnects and retries from the un-advanced position, forever. Because the slot is never
  acknowledged, the server retains WAL for it, and a permanently poisoned handler becomes a disk-space
  outage on the database rather than a quiet backlog.

  **What bounds it now, and what still does not.** The retry backs off exponentially from
  `PollingInterval` up to `CdcFatalErrorOptions<TEvent>.MaxReconnectDelay` (one minute by default) instead
  of repeating at a fixed interval, and each consecutive failure without progress is reported to the CDC
  health check, which turns Unhealthy at `CdcHealthCheckOptions.UnhealthyConsecutiveTransientFailures`
  (three by default) when you register `AddCdcHealthCheck()`. Setting
  `CdcFatalErrorOptions<TEvent>.MaxConsecutiveTransientFailures` makes the processor stop after that many
  consecutive failures, through the same path as a fatal error, with a `CdcRetryExhaustedException`. No
  position is written on the way out. The default is no limit, so an unconfigured processor still retries
  indefinitely; it now does so visibly and with backoff.

  **You can also stop it on classification.** Register an `IMessageFailureClassifier` that returns
  `Permanent` or `Poison` for the failures your handler cannot recover from: the processor then stops on the
  first occurrence and invokes `CdcFatalErrorOptions<TEvent>.OnFatalError` if you supplied one. Either way
  there is still no skip-after-N and no dead-letter path, so a stop stops the stream rather than stepping
  over the change.

  **A replication-slot refusal (`55006 object_in_use`) is transient on purpose.** It is what a new instance
  sees while the previous one still holds the slot during a rolling deployment, and it clears when that
  connection closes. A small `MaxConsecutiveTransientFailures` can therefore stop the new instance before
  the old one releases the slot: with a one-second interval, five failures elapse in about thirty-one
  seconds. Size the limit against your termination grace period.

  Alert on replication-slot lag as well as on the health check: a stream that connects successfully and
  then fails after longer than `MaxReconnectDelay` is treated as healthy each time, so a fault that
  recurs only after a long run is visible on the server as a slot whose confirmed position stops moving,
  and not in the failure count.
- **The checkpoint property is proven on the batch path and unproven on the continuous one.** The guarantee
  rests on there being no `catch` between the handler and the confirm, so the change that would break it is
  someone adding one — a reasonable-looking edit that stops one bad row wedging a pipeline, and which
  silently converts a failed change into a filtered one. On the **batch** path that edit is caught: the
  failure arm drives the batch loop and asserts the durable position did not move. On the **continuous**
  path nothing asserts the failure case — its arm covers delivery only — so the same edit there would
  redden nothing. The two paths are equally exposed in principle and unequally covered in fact.
- **Editing the state store does not replay anything.** Because neither loop resumes from it, rewinding the
  recorded position has no effect on where processing starts. To replay, reposition or recreate the
  replication slot.
- **The recorded position only moves forward.** The state store's upsert refuses a write that is not ahead
  of the stored position, so an out-of-order confirm is a no-op rather than a regression. It is an
  observation of progress, not a guard: the slot is what prevents loss.
