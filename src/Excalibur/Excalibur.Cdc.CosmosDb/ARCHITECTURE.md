# Architecture — Excalibur.Cdc.CosmosDb (Azure Cosmos DB change feed)

This document states what the Cosmos DB CDC provider guarantees, how, and what it does **not** prove.
The shared fault decision every provider uses is described in `Excalibur.Cdc/ARCHITECTURE.md`.

There are two processors in this package and **they coordinate instances differently**:

| | `CosmosDbCdcProcessor` (`LatestVersion`) | `CosmosDbAllVersionsChangeFeedProcessor` (`AllVersionsAndDeletes`) |
|---|---|---|
| reads with | the change feed pull model (`FeedIterator`) | the SDK's change feed processor |
| checkpoint | one document per processor name in this package's state store | the SDK's lease container |
| more than one instance | **one reads, the others stand by** (a single lease per processor name) | work is split across instances by the SDK's per-feed-range leases |

## Am I exposed?

| Ask | If yes |
|---|---|
| Do you run more than one `CosmosDbCdcProcessor` with the same `ProcessorName`? | Only the instance holding the processor lease reads the feed and checkpoints; the others stand by and take over within `LeaseDuration` of the holder stopping. This gives failover, not more throughput. If you need the work split, use the all-versions processor. |
| Does a batch take longer to handle than `LeaseDuration` minus the poll interval? | A standby instance can take the lease mid-batch. The slow instance's checkpoint is then refused and the new owner redelivers that batch. Raise `CosmosDbCdcStateStoreOptions.LeaseDuration` above your longest batch. |
| Did you set `RecoveryStrategy` to `FallbackToLatest`? | When the feed rejects the saved continuation token, the processor restarts from the current time and every change in between is never delivered. |
| Does your handler have side effects beyond an idempotent write? | Delivery is at-least-once. They can run more than once. |

## Guarantees

### Delivery is at-least-once, and the duplicate window is one batch

**Every change the feed returns to `CosmosDbCdcProcessor` is handed to the handler at least once. The
checkpoint is written once per batch, after every change in it was handled, so a fault anywhere in a
batch redelivers the whole batch (up to `ChangeFeed.MaxBatchSize` changes, rounded up to whole pages).**

### A fault never advances the checkpoint

**The continuation token is saved only when the shared guard reports a clean batch.**

### One processor instance per name writes the checkpoint, and a superseded one cannot

**`CosmosDbCdcStateStore` keeps a lease document beside each processor's checkpoint and writes the
checkpoint only in a transactional batch with a renewal of that lease, conditioned on the lease ETag the
writing instance holds.** If another instance has taken the lease, the condition fails and neither write
applies: the typed save throws `CdcLeadershipSupersededException`, and `ICdcStateStore.SavePositionAsync`
reports `Contended`. Write contention short of a lease takeover is reported as `Contended` by BOTH
overloads, so a caller holding the provider-typed store reads it rather than having to catch
`Microsoft.Azure.Cosmos`' own type; the processor advances its in-memory position only on `Advanced`.
A store instance that does not hold the lease takes it over only after it has itself
observed the same lease ETag, unchanged, for `LeaseDuration`; no timestamp from another machine is
compared with its clock.

**`CosmosDbCdcProcessor` reads the feed only while it holds the lease.** Without it, a batch returns 0 and
reads nothing. On gaining the lease it re-reads the checkpoint, so it continues from where the previous
owner stopped rather than from its own older position. On losing it mid-batch it stops checkpointing and
stands by.

### A rejected continuation token is recovered by the configured strategy

**When the feed rejects the saved continuation token with a stale-position status (410, 404 or 412),
`CdcOptions.RecoveryStrategy` decides: `FallbackToEarliest` resets to the beginning of the feed,
`FallbackToLatest` to the current time, `InvokeCallback` reports then resets to the beginning, `Throw`
stops.** The reset position is checkpointed. Nothing from the batch that met the rejection is
checkpointed. A position that is already the beginning or a time is never "recovered" — a fault there
still stops the processor, which is what keeps a deleted container from looping.

### On the batch path the caller confirms; a batch saves nothing

**`ProcessBatchAsync` saves no position.** The position the batch reached is held in memory,
`GetCurrentPositionAsync` reports it, and `ConfirmPositionAsync` is what persists it. **Every batch starts
from the stored position**, so a batch the host did not confirm is delivered again on its next call, in the
same process as well as after a restart. A host that dies between a batch returning and its own commit
therefore loses nothing. The continuous path (`StartAsync`) confirms for itself after each clean batch, and
the guarantees above describe it.

The one save a batch can make is the reset position written when the service rejects the continuation token
(above); nothing from that batch was handed to the handler. Under a leased store the caller's own confirm is
the fenced write, so it can throw `CdcLeadershipSupersededException` when another instance has taken the lease.

Evidence: `CosmosDbCdcBatchConfirmShould` (five arms; each condition mutant-proven) and
`CosmosDbCdcProcessorLeaseShould.LetOnlyTheLeaseHoldingProcessorReadTheFeed` against the emulator.

## How it is achieved

- **Per-page positions, one save per batch.** `CosmosDbCdcProcessor.cs:342` loops pages while under
  `MaxBatchSize`; `:373` takes each page's continuation token as the batch position.
- **The durability gate.** `CosmosDbCdcProcessor.cs:409`: `CdcFatalGuard.Decide(batchFailure, …)` must
  return `AdvanceCheckpoint` before `ConfirmPositionAsync` (`:233`) runs on the continuous path, or the position is taken in memory on the batch path.
- **Standby.** `CosmosDbCdcProcessor.cs:313` acquires or renews the lease before reading, and re-reads the
  checkpoint on gaining it; `:427` stands by after a lost lease.
- **The fenced write.** `CosmosDbCdcStateStore.cs:311` executes the lease-renewal-plus-checkpoint
  transactional batch; `:305` and `:330` refuse the write without the lease.
- **The lease.** `CosmosDbCdcStateStore.cs:361` (`TryAcquireAsync`): create, renew or take over with
  `IfMatchEtag`; expiry by locally observed duration (`:408`).
- **Stale token recovery.** `CosmosDbCdcProcessor.cs:355` recognises the status through
  `CosmosDbStalePositionDetector`; `:607` applies the strategy and checkpoints the reset position.
- **The all-versions processor** builds the SDK's change feed processor with a lease container and
  `WithInstanceName(Environment.MachineName)` (`CosmosDbAllVersionsChangeFeedProcessor.cs:93-98`).

## Evidence

- **The lease, real Cosmos DB emulator** — `CosmosDbCdcProcessorLeaseShould`: a second instance's
  checkpoint is refused and the holder's position kept; the lease is not handed over while the holder
  renews it; it is handed over after the holder stops, and the former holder's save is then refused; and
  of two processors under one name only the lease holder reads a new change. Never skip-gated. RED
  against the former unconditional upsert, and RED with the processor's lease check removed.
- **The all-versions-and-deletes processor, real emulator** —
  `CosmosDbAllVersionsChangeFeedProcessorShould.DeliverAnInsertWithItsId_AnUpdate_AndADelete`: an insert, an
  update and a delete each arrive once, in order, each with its document id and log sequence number, and the
  delete with its partition key. RED when the delete's partition key is read only from its image. Measured on
  the emulator release that first serves this feed mode; an earlier emulator delivers nothing for it, so the
  fixture's image is pinned by digest. **Against a real account: UNVERIFIED.** One container, one feed range;
  work split across instances is not exercised.
- **The checkpoint store contract, real emulator** — `CosmosDbCdcStateStoreConformanceTests`.
- **Stale token recovery** — `CosmosDbCdcStalePositionRecoveryShould` (unit; the feed iterator is faked
  to throw 410). **Which status a real account returns for a stale token: UNVERIFIED** — the emulator
  cannot be made to retire a token.
- **The durability gate is load-bearing** —
  `CdcCheckpointAdvanceGateShould.GateEveryPollBatchDurableAdvanceOnTheAdvanceCheckpointField`.
- **Takeover resumes from the previous owner's checkpoint: UNVERIFIED end to end.** The re-read on gaining
  the lease is in the code; no test runs a takeover through two processors against the emulator.

## Consumer obligations

- **The all-versions-and-deletes processor delivers nothing unless the monitored container retains that feed.**
  The container needs a change feed retention policy (`ContainerProperties.ChangeFeedPolicy.FullFidelityRetention`),
  and on Azure the account needs continuous backup. Without them the processor starts, holds its lease and
  receives no changes, and nothing reports an error.

1. **Handlers MUST be idempotent.** The change event's `PartitionKey`, `DocumentId` and `ETag` identify
   one version of one document; a redelivered change carries the same three values.
2. **Set `LeaseDuration` above your poll interval plus your longest batch.** The default is 60 seconds,
   the SDK change feed processor's lease expiration.
3. **Use the all-versions processor to split work across instances.** `CosmosDbCdcProcessor` instances
   under one name fail over; they do not share the feed.
4. **Give each host a distinct machine name if you run the all-versions processor on several hosts.**
5. **Choose the recovery strategy deliberately.** `FallbackToLatest` skips the gap; `FallbackToEarliest`
   (the default) replays the whole feed.

## Known gaps

- **A custom `ICosmosDbCdcStateStore` is not fenced.** Only `CosmosDbCdcStateStore` carries the lease; a
  processor over another store implementation reads and checkpoints with no coordination, as before.
- **The lease is per processor name, not per feed range, by decision.** One instance reads everything; the
  others are idle until failover. Splitting the pull-model processor across instances would mean a lease per
  feed range, with range splits, merges and rebalancing on top of the per-name fence above, which is the
  protocol the SDK's change feed processor already implements in its lease container. The all-versions
  processor is built on that SDK processor, so a deployment that needs the work split uses it rather than a
  second implementation of the same protocol here.
- **A crash mid-batch replays the whole batch**, and a takeover costs up to `LeaseDuration` of standby.
- **The in-memory state store is unconditional.** `InMemoryCosmosDbCdcStateStore` is a test double and
  has no lease.
