# Excalibur.Workflows — Architecture and Guarantees

The durable workflow driver: a deterministic replay executor over the consumer's event store, run in
**episodes**, scheduled by an **instance index**, and resumed by a **pump**. This document states what the
driver guarantees, how each guarantee is achieved, what detects a violation, and what the consumer owes.

## Guarantees

**G1 — The journal is the single source of truth.** For every (tenant, instance), the journal is a prefix of
one sequential execution of the body it was pinned to at start; it holds at most one terminal entry
(`WorkflowCompleted`, `WorkflowFailed`, `WorkflowTerminated`, `WorkflowContinuedAsNew`), and that entry is
last. The instance index never decides what happened; it only decides when to look again. This holds with no
lease at all: it rests on the journal's conditional append.

**G2 — Activities run at least once, never more often than their journaled attempts, with a
tenant-qualified idempotency key.** The number of times a step's activity is invoked is at most the number
of `ActivityScheduled` + `ActivityAttemptStarted` entries journaled for that step. Every invocation of the
step receives the same `WorkflowActivityContext.IdempotencyKey` — `SegmentedKey.Compose(tenant, instanceId,
stepOrdinal)` — which differs between two tenants using the same instance id. Exactly-once *effects* are
therefore achievable by the consumer, and are the consumer's to achieve (see obligations).

**G3 — I1, with its skew bound: no unfinished instance is forgotten.** For every (tenant, instance) whose
journal is non-terminal (or ends in a continue-as-new whose successor is not yet started), an active index
entry exists that is either held by an unexpired lease or has
`NextWakeAt <= max(earliestProgress + e, now)`, where `earliestProgress` is when the instance can next
progress in store time (a timer's due time, a retry's due time, *now* when it is runnable or a signal has
been admitted) and `e` bounds the skew between the writer's clock that stamped a due time and the store's
clock that compares it. An admitted, unconsumed signal forces `NextWakeAt <= now` at the next release, and
it stays in the inbox until the journal records it consumed (`SignalReceived`) or the journal is terminal:
the inbox is never pruned ahead of the journal, so pruning cannot lose a signal.

**G4 — Fencing tokens strictly increase per (tenant, instance), and no two episodes hold one.** Every claim
increments the entry's token in the store; renew and release succeed only for the (owner, token) holding it.
No caller supplies a token.

**G5 — Only business outcomes end an instance.** `WorkflowFailed` is journaled only when the body throws a
non-engine exception (including an unhandled `WorkflowActivityException` from a terminal `ActivityFailed`).
A journal conflict, a store or serialization fault, a missing pinned definition version, divergence from the
journal, or cancellation releases the instance for retry and never terminates it.

**G6 — No read, wake, resume or idempotency key crosses tenants.** The index key, the journal partition, the
inbox key and the idempotency key all carry the tenant.

**G7 — A child is never lost, and a parent never waits on a child nothing will finish.** A child is named by
its parent and step (`{parent}!{step}`); its journal is written before its index entry, and while a parent
awaits it, G3 holds for the pair: either the child is unfinished (and G3 covers it), or the child has ended
and its own active entry will wake the parent before the child's terminal release. When a parent ends, every
open child under `ParentClosePolicy.Terminate` is terminal before the parent's terminal release; a child that
never started gets a tombstone, so a superseded parent episode cannot start it afterwards.

**G8 — A suspended instance makes no progress, and its entry is never claimed.** While its journal ends in
`WorkflowSuspended`, no episode runs the body or invokes an activity; an episode already running finds the
suspension at its next conditional append and releases. `SuspendAsync` journals, then wakes the entry, and the
episode that finds the suspension releases the entry `Suspended` with no wake time. A `Suspended` entry is
never claimed: a wake (a signal, a child's end) records its wake sequence and leaves it suspended, so a signal
sent meanwhile is admitted and waits. `ResumeAsync` journals `WorkflowResumed`, then returns the entry to
`Active`, due now; a retried `ResumeAsync` that finds the journal already resumed still does, and
`TerminateAsync` does too, so a terminated instance is released terminal. A `Suspended` release that a wake
overtook records `Active`, due now, and the next episode reads the journal again.

**G9 — A query never changes the instance.** `QueryAsync` replays the journal read-only: it appends nothing,
invokes no activity, consumes and prunes no signal, and touches no index entry.

## How each is achieved

**Citation convention, and why it changed.** The `where` column names a **member** wherever a member is
the mechanism, and a `file:line` only where the mechanism is one specific statement the row quotes. That
is not a style preference: this table previously cited line numbers throughout, and twenty-one of its
thirty-four citations had drifted off their mechanism — landing on a bare brace, a blank line, a parameter
declaration, a `try`, or an argument-validation call in an unrelated method. A member name does not move
when someone edits above it; a line number moves on every such edit, silently.

**That matters more here than tidiness.** A guarantee plus its mechanism pointer is this subsystem's R2
artifact, verified by the architect at review with author ≠ verifier. **A pointer that lands on a brace
cannot be verified by anyone**, and the predictable failure is the expensive one: the next reader follows
it, finds argument validation, and either concludes the guarantee is unimplemented or edits the wrong
site. Keep the convention when adding a row.

| | mechanism | where |
|---|---|---|
| G1 | every journal append is conditional on the version the episode observed; a conflict poisons the context, so nothing is recorded on top of an unconfirmed append | `WorkflowReplayContext.AppendAsync`, which appends at the version the episode observed |
| G1 | a body that parks is abandoned, never resumed in-process; the executor's order after `Task.WhenAny` is parked, then fault, then the body's outcome | `WorkflowExecutor.RunBodyAsync`, `WorkflowReplayContext.Park` |
| G2 | `ActivityScheduled` / `ActivityAttemptStarted` (carrying the episode's fencing token) is appended **before** the activity is invoked | the two `AppendAsync` calls in `WorkflowReplayContext`'s activity path, before `InvokeAttemptAsync` |
| G2 | the idempotency key | **MECHANISM UNIDENTIFIED.** The previous citation pointed at a local declaration, and no member in `WorkflowReplayContext` names an idempotency key. `EnsureRecordedOperation` is the nearest thing and is a *non-determinism* check — a step's recorded operation must match on replay — which is a different property. Identify the real mechanism or strike this row; do not repoint it at `EnsureRecordedOperation`, which would assert a guarantee this code does not make. |
| G2 | a retry starts only when `RetryAt` is reached by the claim's store clock, even if the instance is woken early | `WorkflowReplayContext.cs:201` |
| G2 | an attempt that outlives its `AttemptTimeout` is cancelled and recorded as a failed attempt | `WorkflowReplayContext.cs:293` (`InvokeAttemptAsync`) |
| G3 | `StartAsync` is create-and-claim: the entry exists, owned, before `WorkflowStarted` | `WorkflowExecutor.StartAsync` |
| G3 | a parked episode releases with its wake time; a timer is due only by the claim's store clock | `WorkflowReplayContext.Park` and its `WakeAt` |
| G3 | WakeSeq: a release writes "due now" when a wake arrived during the episode | `ReleaseAsync` on each `*WorkflowInstanceIndex` (InMemory, SQL Server, Postgres, MongoDB) |
| G3 | signals wake the index after admission | `WorkflowExecutor.SignalAsync` |
| G3 | a consumed signal is deleted from the inbox only after its `SignalReceived` append returns; a leftover consumed row is deleted at the next drain; a terminal journal's inbox is emptied before the terminal release | `WorkflowReplayContext.WaitForSignalAsync` and `PruneAsync`,; `WorkflowExecutor.cs:295` |
| G3 | an episode that finds no signal parks only if the journal head is still its view; otherwise it releases due now (an overtaking episode may have consumed the signal, and the inbox deleted it) | `WorkflowExecutor.cs:480` |
| G3 | an orphan (entry, empty journal) is fenced with a tombstone before its terminal release | `WorkflowExecutor.cs:353` |
| G3 | continue-as-new writes the successor journal, then its entry, then releases the predecessor terminal | `WorkflowExecutor.ContinueAsNewAsync` and `EnsureSuccessorAsync` |
| G4 | claims, renewals and releases are conditional on (owner, token) against the store's clock | `ClaimDueAsync`, `RenewAsync` and `ReleaseAsync` on each `*WorkflowInstanceIndex` — Postgres claims with `FOR UPDATE SKIP LOCKED`, MongoDB with a one-document `findOneAndUpdate` on `$$NOW` |
| G4 | create cannot reset an existing entry's token — it writes key material only on the call that inserted the entry | `CreateAndClaimAsync` on each `*WorkflowInstanceIndex` — SQL Server inserts against the primary key, Postgres uses `ON CONFLICT DO NOTHING`, MongoDB an upsert whose pipeline writes only when this call inserted |
| G4 | a lost renewal cancels the episode | `WorkflowExecutor.RenewUntilStoppedAsync` |
| G5 | engine/business classification | `WorkflowExecutor.cs:651` |
| G2 | an attempt that goes `HeartbeatTimeout` without `Heartbeat()` is cancelled and recorded as a failed attempt; each heartbeat restarts the period | `WorkflowReplayContext.InvokeAttemptAsync` |
| G7 | the child call journals `ChildWorkflowScheduled` before starting the child; starting writes the child journal at version -1, then its entry | `WorkflowReplayContext.CallChildWorkflowAsync`, `WorkflowExecutor`'s `IChildWorkflowHost.EnsureStartedAsync` |
| G7 | an ended child wakes its parent before its terminal release | `WorkflowExecutor.cs:435` |
| G7 | the parent-close policy runs before the parent's terminal release; an unstarted child is fenced with a tombstone | `WorkflowExecutor.CloseRelationsAsync` |
| G8 | an episode whose journal ends suspended releases its entry `Suspended`; suspend wakes, resume and terminate lift | `WorkflowExecutor.cs` (`RunCoreAsync`, `SuspendAsync`, `ResumeAsync`, `TerminateAsync`) |
| G8 | a claim selects only `Active` entries; a `Suspended` release overtaken by a wake records `Active`; `ResumeAsync` lifts `Suspended` | `InMemoryWorkflowInstanceIndex.cs` (`IsClaimable`, `ReleaseAsync`, `ResumeAsync`); the `Status = 0` claim predicate and the `CASE` on `@Status = 2` in `SqlServerWorkflowInstanceIndex.cs` and `PostgresWorkflowInstanceIndex.cs`; `$cond` on status in `MongoDbWorkflowInstanceIndex.cs` |
| G9 | the query context is read-only: every append parks, pruning is skipped | `WorkflowExecutor.cs:322`, the `_readOnly` guard in `WorkflowReplayContext.AppendAsync` and `PruneAsync` |
| G6 | the pump establishes each episode's tenant from the claimed entry and refuses to run it under any other | `WorkflowResumer.cs:55`, `WorkflowExecutor.cs:332` |

## Evidence

**Model (R4 artifact, see the rigor-ladder entry for why the rung is still recorded unmet):**
`spec/tla/WorkflowDriver.tla`, checked by `bash spec/tla/check-models.sh`. Its invariants map to the
guarantees: `JournalWellFormed` (G1), `EffectsBounded` (G2), `I1e` (G3), `TokenUnique` + `TokenMonotone`
(G4), `NoEngineErrorTerminal` (G5), `TenantIsolation` (G6), plus `SuccessorExists`, `BackoffRespected`,
`LeaseExclusive`, `CoveredByParent`/`CoveredByChild` inside `I1e` (G7), `ParentCloseHolds` (G7),
`NoProgressWhileSuspended` and `SuspendedNeverClaimed` (G8), and liveness `LW`/`LS`/`LC` (with child-workflow and suspend/resume arms). Each refuted design is an arm that must fail for its named
invariant; the lease-deleted arm must hold (G1 and G2 do not depend on the lease). Read its `SCOPE:` block
before citing it: a pass establishes the protocol, not that this code refines it.

**Property suite (R3):** `WorkflowDriverProperties.Hold_SJ_and_SE_across_generated_crash_wake_and_signal_schedules`
generates schedules of starts, signals, clock advances, store faults before and after commit, activity
crashes and superseded episodes, and checks G1 (the journal grammar) and G2 (runs per step at most the
journaled attempts) after every step, then that the instance ends and its inbox is empty once the faults
stop. The schedules also suspend, resume, query and call a child workflow; after each query the journal and
the activity count must be unchanged, a suspended journal must not grow past its suspension, and an entry the
admin reports `Suspended` must not be claimable (a probe claim returns nothing). It fails
if its generator stops reaching a step resumed after a crash between its schedule and its completion. It runs one instance in one process over the in-process index, one episode at a time.

**Tests that go red on a violation** (each was mutated and observed failing, then restored):

| guarantee | arm | mutation that reddens it |
|---|---|---|
| G1 | `WorkflowJournalIntegrityShould.RefuseEveryLaterOperationAfterAJournalFault` | (existing lock) |
| G2 | `WorkflowResumedStepClaimShould.InvokeTheActivityOnceWhenTwoExecutorsResumeFromTheSamePrefix` — two episodes on one claim, journal alone separates them | (existing lock) |
| G2 | `WorkflowDriverShould.RetryAFailingActivityAfterItsBackoff_AndFailTheWorkflowWhenAttemptsRunOut` | retry ignores `RetryAt` |
| G2 | `WorkflowDriverShould.TimeOutAHungAttempt_RetryIt_AndFailTheStepWhenAttemptsRunOut` | the attempt runs on the episode token, not the timed one |
| G2/G6 | `WorkflowDriverShould.QualifyTheIdempotencyKeyWithTheTenant` | key without the tenant |
| G3 | `WorkflowDriverShould.FenceAnOrphanWithATombstone_SoALateStartCannotRunUnderATerminalEntry` | orphan released without a tombstone |
| G3 | `WorkflowSignalDeliveryShould.WakeAParkedInstance_AndReturnTheSignalPayload` | signal wakes a different entry |
| G3 | `WorkflowDurableTimerReplayShould.WaitUntilDue_ThenFireExactlyOnce_AcrossRestart` | timer fires before due |
| G3 | `WorkflowDriverShould.ContinueAsNew_ToADeterministicSuccessorThatThePumpRuns` | successor journal not written |
| G3 | `WorkflowSignalDeliveryShould.KeepASignalInTheInbox_WhenItsSignalReceivedAppendFails` | the inbox pruned at drain, before the journal append |
| G3 | `WorkflowSignalDeliveryShould.NotParkOnAViewAnotherEpisodeOvertook_WhenTheSignalWasConsumedAndPruned` (safety); `WakeAParkedInstance_AndReturnTheSignalPayload` (liveness: an up-to-date park is not woken) | no head check before a signal park; a check that always retries |
| G3 | `WorkflowSignalDeliveryShould.NeitherLoseNorRedeliverASignal_WhenTheProcessDiesBetweenJournalAndPrune` | a leftover consumed row never deleted; a failed delete surfaced to the body |
| G3 | `WorkflowSignalDeliveryShould.PruneAConsumedSignalFromTheInbox_ButKeepOneThatIsNotYetConsumed`, `EmptyTheInboxOfAnInstanceThatEnds` | no delete after the journal append; no delete at the terminal release |
| G3/G4 | `WorkflowInstanceIndexConformanceTestKit.WakeDuringEpisode_IsNotLostToItsRelease` | release ignores WakeSeq |
| G4 | `WorkflowInstanceIndexConformanceTestKit.ExpiredLease_IsClaimable_AndTheStaleHolderIsRefused` | release not conditional |
| G5 | `WorkflowDriverShould.FailOnABusinessException_ButKeepRunningOnAnEngineCondition` | every exception treated as business |
| G5 | `WorkflowDriverShould.CompleteAWorkflowWhoseBodyHandlesAnActivityFailure` | a handled `ActivityFailed` reports `Faulted` |
| G2 | `WorkflowControlShould.FailAnAttemptThatStopsHeartbeating_ButNotOneThatKeepsHeartbeating` | a heartbeat does not restart the period |
| G7 | `WorkflowControlShould.RunAChildAndReturnItsResult_ThroughTheJournalAndTheIndex` | an ended child does not wake its parent |
| G7 | `WorkflowControlShould.SurfaceAFailedChild_AndApplyTheParentClosePolicyWhenTheParentEndsFirst` | the parent-close policy is not applied |
| G7 | `WorkflowControlShould.FenceAChildThatNeverStarted_WhenItsParentEnds` | no tombstone for an unstarted child; a child-start fault treated as the body's business failure |
| G8 | `WorkflowControlShould.ParkASuspendedInstanceThatWasAlreadyDue_WithoutRunningItsBody`, `NotRunASuspendedInstance_NorLetASignalMakeItDue_UntilItIsResumed` | a suspended journal runs the body; a signal wakes a suspended instance; resume does not wake |
| G8 | `WorkflowInstanceIndexConformanceTestKit.SuspendedEntry_IsNeverClaimed_UntilResumed`, `SuspendedRelease_OvertakenByAWake_IsDue` (all four indexes) | the claim ignores the status; the release ignores the overtaking wake; resume does not lift |
| G8 | `WorkflowControlShould.TerminateASuspendedInstance_AndEndItsEntry`, `LiftTheSuspensionOnARetriedResume_WhenTheFirstFailedAfterJournaling` | terminate only wakes; a retried resume does not lift |
| G9 | `WorkflowControlShould.AnswerAQueryFromReplayedState_WithoutAppendingOrRunningAnything`; the property suite's query check | the query replays with writes enabled |
| G6 | `WorkflowInstanceIndexConformanceTestKit.Admin_ListsAndSummarizesTheAmbientTenantsEntries` | the admin listing ignores the tenant |
| — | `WorkflowControlShould.ListInstancesThroughTheRegisteredAdmin_WithTheOutcomeTheDriverRecorded` | the terminal release records no outcome |

The index conformance kit runs against the in-process index (`InMemoryWorkflowInstanceIndexConformanceTests`)
and against real SQL Server, PostgreSQL and MongoDB (`SqlServerWorkflowInstanceIndexConformanceTests`,
`PostgresWorkflowInstanceIndexConformanceTests`, `MongoDbWorkflowInstanceIndexConformanceTests`, never
skipped), each of which also resumes an instance in a second process after its signal arrives. The
PostgreSQL and MongoDB derivations add a concurrent-pumps arm (each due entry claimed once); for MongoDB it
also races eight creates of one key (exactly one inserts).

## Consumer obligations

- **Make activity effects idempotent with `IdempotencyKey`.** An activity whose attempt was in flight when
  its lease was lost can still land its effect, and every retry runs it again.
- **Register a typed workflow** (`AddWorkflow<TInput, TResult>`) and cover `TInput`, results and signal
  payloads in the payload resolver.
- **For resumption after a restart or on another node, register a durable index**
  (`AddSqlServerWorkflowInstanceIndex`, `AddPostgresWorkflowInstanceIndex`, `AddMongoDbWorkflowInstanceIndex`)
  and provision its schema script (SQL Server, PostgreSQL; MongoDB creates its collection and index on first
  use and needs server 4.2 or later). The default index is in-process.
- **Run the pump** (the hosted service `AddWorkflows` registers) or call `IWorkflowResumer.ResumeDueAsync`
  from a timer when there is no host.
- **Retry `SignalAsync` with the same signal id** until it completes; a producer that gives up between
  admission and wake leaves the instance unwoken until its next scheduled wake.
- **Keep `e` small**: writer clocks within the skew a wake time can tolerate of the store's clock.
- **Do not rely on `finally` in a body running when it parks.**
- **Use an `ITenantContext` that honours `TenantContextHolder.BeginScope`** if the pump runs multi-tenant
  instances; an episode refuses to run under a tenant other than its entry's.

## Known gaps

- **No durable index ships for Cosmos DB or Firestore.** Their journals run workflows; an index on them needs
  a conditional write compared against the server's clock, which is not established for either store.
- **The model is not refined to the code.** It checks the protocol; the correspondence is by reading.
- **The property suite runs episodes one at a time.** Interleavings inside an episode, and the durable
  providers, are covered by the model and the conformance kit, not by generated schedules.
- **A crash between `TerminateAsync`'s append and its wake** leaves the index entry active until its next
  scheduled wake; the journal is already terminal, so nothing runs.
- **Suspension reaches the index through one episode.** Between `SuspendAsync` and that episode the entry is
  `Active` and the admin lists the instance as running; a crash between the journal append and the wake leaves
  it so until its next wake.
- **Rows that predate the visibility columns** (added by re-running the shipped SQL Server or PostgreSQL
  script) report the migration instant as their start and no recorded outcome.
- **A child workflow must be registered in its parent's host**, and `Abandon` children outlive their parent
  with no further link to it.
- **A query handler must only read state**; the framework cannot stop one that has side effects.
- Parallel activities within one instance, patch-style versioning within one definition, and schedules are
  deliberately not provided.
