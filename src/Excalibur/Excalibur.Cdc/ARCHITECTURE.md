# Architecture — Excalibur.Cdc (change data capture core)

## What this package is

The provider-independent half of change data capture. It owns no change source and no checkpoint
store. It owns three things every provider routes through, and the guarantees below are about those
three things only:

1. **The fault decision** — `CdcFatalGuard.Decide` and `CdcFatalClassifier`, which decide, for every
   change or batch a provider processes, whether the durable checkpoint may advance and whether the
   loop stops.
2. **The background loop** — `CdcProcessingHostedService`, which drives an `ICdcBackgroundProcessor`
   on a polling interval.
3. **The checkpoint contract's outcome vocabulary** — every provider's `ICdcStateStore.SavePositionAsync`
   answers with `CdcPositionSaveOutcome` (`Advanced`, `RefusedAsStale`, `Contended`, `Unknown`), and so
   does every provider-typed `SavePositionAsync` overload. The type lives in
   `Excalibur.Dispatch.Abstractions`; the providers that implement it are described in their own
   `ARCHITECTURE.md`. **A caller advances its own position only on `Advanced`, tested by name** —
   excluding the refusals instead would readmit `Unknown`, the value a `default` or an unset result
   produces, and make every outcome added later a success.

What a consumer is actually promised about delivery — at-least-once, the size of the duplicate window,
what happens with two processors — is a **per-provider** property, because each provider has its own
position type and its own store. Read the provider's document: `Excalibur.Cdc.SqlServer`,
`Excalibur.Cdc.Postgres`, `Excalibur.Cdc.CosmosDb`, `Excalibur.Cdc.DynamoDb`, `Excalibur.Cdc.Firestore`,
`Excalibur.Cdc.MongoDB`.

## Guarantees

### A fault never advances the durable checkpoint

**`CdcFatalGuard.Decide(exception, classifier)` returns `AdvanceCheckpoint = true` if and only if
`exception` is `null`.** A change whose handler threw is never checkpointed past, and is redelivered.

**Three different mechanisms achieve that, and only two of them read the `AdvanceCheckpoint` field.**
Poll-batch providers (Cosmos DB, DynamoDB) read it literally at the durable-advance site. Streaming
providers (MongoDB, Firestore, PostgreSQL) place the durable save after the handler, so a throw unwinds
before the save is reachable. SQL Server does neither: it keeps a per-table last-successful position
plus a sticky failed-table set, drops a failed table's tracked position and bars it from being re-added
for the rest of the run (`Excalibur.Cdc.SqlServer/CdcChangeApplier.cs:308-331`), then checkpoints only
what remains — so the bad state is unreachable by construction, and the only field it reads from the
decision is `Stop` (`:343`). A reader must not assume the field read is the protection everywhere; it
is the protection in two of the three.

### An unrecognised fault stops; only known-transient faults retry

**With no `IMessageFailureClassifier` registered, a fault is fatal unless it is one of
`OperationCanceledException`, `TimeoutException`, `IOException`, `SocketException` or
`HttpRequestException`.** A fatal fault stops the provider's loop without advancing; a transient one
leaves the checkpoint where it was and the loop retries. With a classifier registered, anything it
classifies as other than `Transient` or `Uncertain` is fatal. Stopping on the unknown is deliberate:
the alternative — retrying forever over a change that can never succeed — looks healthy and makes no
progress.

### The background loop survives a failed cycle and backs off

**An exception from `ProcessChangesAsync` is logged and counted, never rethrown from the hosted
service; after `UnhealthyThreshold` consecutive failures the service reports unhealthy, and the delay
before the next empty or failed cycle grows linearly up to 5× `PollingInterval`.** A cycle that found
work skips the delay.

## How it is achieved

- **The decision is one pure function.** `CdcFatalGuard.cs:47-61`: a `null` exception is the only
  input that yields `AdvanceCheckpoint = true`; any fault yields `false`, with `Stop` set from the
  classifier.
- **The default classification fails closed.** `CdcFatalClassifier.cs:56-74` maps the known transient BCL
  types to non-fatal and everything else (`_ => true`) to fatal; a single-inner `AggregateException`
  is unwrapped first.
- **Providers gate on the decision structurally.** Poll-batch providers (Cosmos DB, DynamoDB) gate the
  durable advance on the decision field at a site reached on both success and the captured-fault path;
  streaming providers (MongoDB, Firestore, PostgreSQL) place the durable save after the handler so a
  throw unwinds before it.
- **The loop.** `Processing/CdcProcessingHostedService.cs:132-190` — the general `catch` at `:154`
  counts and logs; `:168-185` computes the capped back-off and waits on the injected `TimeProvider`.

## Evidence

- **The decision arms** — `CdcFatalGuardShould` (unit): success advances; fatal and transient faults
  do not advance; fatal stops, transient does not.
- **Every provider routes through the guard** —
  `CdcProcessorFatalGateStructureShould.EveryCdcProcessorDelegatesFaultDecisionToTheSharedGuardWithNoInlineClassifier`
  and `.NoCdcProcessorAdvancesTheCheckpointInsideAnyFaultCatchBlock`.
- **The poll-batch gate is load-bearing** —
  `CdcCheckpointAdvanceGateShould.GateEveryPollBatchDurableAdvanceOnTheAdvanceCheckpointField`.
- **The unknown-fault default** — `CdcUnknownFailureShould`.
- **The checkpoint outcome contract, every real store** — the `CdcProviderConformanceTestKit` derivers
  run against real SQL Server, PostgreSQL, Cosmos DB emulator, LocalStack DynamoDB, Firestore emulator
  and MongoDB containers, and are never skip-gated. `ConcurrentSavePosition_SameConsumer_LastWriteWins`
  rejects a save that reports `Unknown`.

The guard tests are structural and unit-level. That a provider's *delivery* survives a fault is
proven per provider against real infrastructure, or labelled UNVERIFIED, in that provider's document.

## Consumer obligations

1. **Handlers MUST be idempotent.** The core can only refuse to advance; it cannot prevent a change
   from being delivered again after a fault, a restart, or a second processor.
2. **Register an `IMessageFailureClassifier` if the default is wrong for you.** Without one, a driver
   exception the classifier does not recognise stops the processor. That is safe and loud, and it may
   stop more often than you want.
3. **Watch the hosted service's health.** A loop that fails every cycle never throws out of the host;
   it reports unhealthy and keeps retrying.

## Known gaps

- **`StalePositionRecoveryStrategy` is honoured differently per provider, because what "earliest" can
  mean differs.** SQL Server applies all four strategies. DynamoDB applies all four to a trimmed shard
  (earliest is the trim horizon). Cosmos DB applies all four to a rejected continuation token (earliest is
  the beginning of the feed). MongoDB honours only `FallbackToLatest`: a change stream cannot be opened
  before the oplog's oldest entry, so `FallbackToEarliest` stops the processor and `InvokeCallback`
  reports and then stops. Firestore has no position that can go stale and ignores the setting. The
  default is `FallbackToEarliest`, so on MongoDB the default is to stop. The strategy is read from the
  `CdcOptions` registered in the container; a processor constructed without them stops, as `Throw` does.
- **A stop is terminal for the stream: there is no dead-letter path and no skip-after-N.** The
  guarantee above says a fatal fault stops the loop without advancing, and that stopping on the unknown
  is deliberate. What it does not say is that nothing resumes past the offending change. No CDC package
  in this framework implements a dead-letter sink or a skip-after-N, so a handler that can never succeed
  stops its stream rather than stepping over the change and continuing. Recovery is an operator action:
  fix or reclassify the handler, then restart.
  **The cost of a stopped stream is the provider's, not ours, and it is not uniform.** It is whatever
  that provider retains while the position is unacknowledged — on PostgreSQL the server holds WAL for an
  unacknowledged slot, so a permanently poisoned handler becomes a disk-space problem, which that
  package's document states. The other providers' retention behaviour is theirs to document and is not
  restated here; read your provider's document before deciding how long a stopped stream is survivable.

- **Two provider-typed overloads signal one of their refusals by THROWING rather than returning it, so
  a caller holding the provider-typed store must catch as well as read.** `ICosmosDbCdcStateStore`
  throws `CdcLeadershipSupersededException` when another instance holds the processor lease — a
  superseded instance must stop, not merely learn that one write did not land — and
  `IFirestoreCdcStateStore` throws `FirestoreStalePositionException` on its monotonic refusal, because
  that exception names both positions and an enum value cannot. The `ICdcStateStore` overload
  translates them into `Contended` and `RefusedAsStale`, so a consumer holding only the shared
  contract needs neither provider package to handle a declined checkpoint. Both cases unwind before
  any advance, so neither is read as durable; what is uneven is only how a caller learns of them.

- **Releasing a source's retention is a second durable fact, and only PostgreSQL's is driven by this
  framework.** `Excalibur.Cdc.Postgres` acknowledges the replication slot, which lets the server
  discard write-ahead log; it now does so only on an outcome that establishes the stored checkpoint
  covers the position being released (`Advanced`, or `RefusedAsStale`, which means something at or
  beyond it is already stored). On `Contended` or `Unknown` it retains the log, leaves its published
  position where it was, logs a warning, and the changes are redelivered. Every other provider's
  retention moves on that provider's own clock — a trim horizon, a feed TTL, an oplog window — which
  this framework does not drive and cannot hold back; a change aged out there is gone whatever this
  package does, and how long a stopped or lagging stream is survivable is stated in that provider's
  document.

- **No mutual exclusion between processors is provided here.** Whether two processors with the same
  name are safe is a property of the provider's checkpoint store; see each provider's document.
- **The back-off has no jitter.** Several hosts failing in step retry in step.
