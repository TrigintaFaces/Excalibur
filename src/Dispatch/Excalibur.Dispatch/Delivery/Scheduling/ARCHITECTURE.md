# Dispatch scheduling — architecture and guarantees

This document covers scheduled and recurring delivery in `Excalibur.Dispatch`: the hosted
`ScheduledMessageService`, the `IScheduleStore` / `IScheduleExecutionStore` /
`IScheduleExecutionFailureStore` contracts it runs on, and the in-box `InMemoryScheduleStore`. The
SQL Server provider (`SqlServerScheduleStore` in `Excalibur.Data.SqlServer`) implements the same
contracts. The rest of the dispatch pipeline is described in [the package document](../../ARCHITECTURE.md).

## Guarantee

Stated for the hosted worker running on a store that implements `IScheduleExecutionFailureStore`, which
is the only configuration the worker starts with.

1. **At-least-once per due occurrence, never exactly-once.** A due occurrence is dispatched only after
   the store admits it, and it is retired only when a progress commit for that admission succeeds. A
   process that stops after the handler's effect and before the progress commit leaves the occurrence
   due, and the next admission dispatches it again. Handlers MUST be idempotent.
2. **Duplicate invocations of one occurrence are bounded by its captured admission budget.** The first
   admission captures `SchedulerOptions.MaxAdmissionAttemptsPerOccurrence` (default 5) with the grant.
   An occurrence is dispatched at most that many times until an explicit recovery; an admission beyond the budget quarantines it
   without invoking the handler. A later host with a larger setting cannot widen it.
3. **One owner per occurrence while its lease is current.** Admission is a single atomic step at the
   store, so two hosts polling the same occurrence get one lease between them. Ownership is not a fence
   on external effects: once a lease expires, a second host can be admitted while the first is still
   inside the handler.
4. **No silent drop of failed work.** A failed, undecodable or unsupported invocation stays at the same
   occurrence with its payload and admission count, and is retried until the budget quarantines it.
   Quarantine disables only that schedule and is queryable; it is not reported as success.
5. **A volatile store does not start by accident.** The in-memory store loses every schedule and every
   admission when the process exits. Startup refuses a store that has no durability attestation unless
   `ScheduleDurabilityOptions.AllowVolatileScheduleStore` is set.

A violation of 1-4 is observable: a handler invoked for one occurrence more times than its budget, two
concurrent current leases for one occurrence, or an occurrence that after a failure is neither retired,
retained nor quarantined.

## How it is achieved

| property | seam |
|---|---|
| refuses to start without a failure-capable store | `ScheduledMessageService.cs:35`, `SchedulerExecutionSafetyValidator.cs:19` |
| atomic admission with the captured budget | `ScheduledMessageService.cs:174` calls `IScheduleExecutionStore.TryAcquireExecutionAsync` (`Excalibur.Dispatch.Abstractions/Delivery/Scheduling/IScheduleExecutionStore.cs:44`) |
| due-ness on the store's clock (SQL Server) | `SqlServerScheduleStore.cs:136` compares against `SYSUTCDATETIME()` inside the admission transaction |
| due-ness on the host's clock (in-memory) | `InMemoryScheduleStore` and the worker use the injected `TimeProvider` (`TimeProvider.System` by default) |
| idempotency key handed to the handler | `ScheduledMessageDispatcher.cs:56-59` sets `ScheduleStoreId`, `ScheduleId`, `ScheduleGeneration` and `ScheduleOccurrenceUtc` in `IMessageContext.Items` |
| budget default and validation | `Options/Scheduling/SchedulerOptions.cs:70`, `SchedulerOptionsValidator.cs:47` |
| volatile-store refusal | `Delivery/ScheduleDurability/ScheduleDurabilityOptions.cs:32`, `ScheduleDurabilityValidator.cs` |

## Evidence

- One winner under simultaneous admission:
  `ScheduleExecutionStoreConformanceTestKit.SimultaneousAdmissionHasOneWinner`
  (`src/Excalibur/Excalibur.Testing.Conformance/Conformance/ScheduleExecutionStoreConformanceTestKit.cs:92`),
  run against the in-memory store by `InMemoryScheduleStoreConformanceTests` and against a real SQL
  Server by `SqlServerScheduleStoreConformanceShould`.
- Old authority after replacement, progress and release against current authority, and the admission
  count: the same kit's `AdministrativeChangesInvalidateOldAuthority`,
  `ProgressAndReleaseRespectCurrentAuthority` and `AdmissionCountRisesUntilSettlementCommits`.
- Budget capture, quarantine and recovery: `ScheduleFailureStoreConformanceTestKit`, and
  `SqlServerScheduleFailureStoreShould` against a real database.
- Crashed store owners on SQL Server: `SqlServerScheduleProcessRecoveryShould` and
  `SqlServerHostedScheduleProcessRecoveryShould`.
- Clock and cancellation behaviour: `MissedScheduleTimeoutShould`, `ScheduledMessageServiceTimeoutShould`,
  `ScheduledMessageServiceTimeAwareShould`, `ScheduledOccurrenceScopeShould`.

**UNVERIFIED:** that each arm above goes RED when its property is broken. No mutant is recorded against
these arms, and none of them asserts guarantee 1 end to end (a handler invoked again after a crash
between its effect and the progress commit). No property-based suite and no formal model covers this
seam.

## Consumer obligations

- Make handlers idempotent, keyed on `ScheduleStoreId` + `ScheduleId` + `ScheduleGeneration` +
  `ScheduleOccurrenceUtc` from `IMessageContext.Items`. The key is stable across retries and restarts of
  one occurrence and differs for every other occurrence.
- In a multi-instance deployment use a durable, execution-capable store (SQL Server). The in-memory
  store is per process: two hosts that each hold one run every schedule twice.
- Keep handler duration below the provider's lease duration, or use a provider implementing
  `IScheduleExecutionLeaseRenewal`; otherwise an expired lease admits a second runner.
- Register a JSON metadata context for every scheduled payload type when JSON reflection is disabled
  (see below).
- With the in-memory store, the host clock decides due-ness.

## Known gaps

- No fencing of external effects after lease loss: cancellation is cooperative and cannot undo what a
  handler already did.
- A custom store declared durable is trusted: the startup check does not test its persistence,
  transactions or crash recovery.
- The duplicate bound counts admissions, not handler entries: a process that stops after admission and
  before the handler consumes budget without running it.

## Detailed contract

Scheduled payloads use `DispatchJsonSerializer`, a message serializer distinct from `IEventSerializer`.
Registering an event-store context with `AddAotEventSerializer` does not supply scheduler payload
metadata. With JSON reflection disabled, compose the message serializer with an application context
that includes each scheduled payload type. A DI-owned factory may use its existing public constructor
and pass the registered `IPooledBufferService`; register it before the default `TryAdd` registration.
Do not supply a disposable singleton instance whose ownership remains external, merge canonical
serializer families, or enable reflection to hide missing metadata.

The recurring contract is `IDispatchScheduler` and the actual selected schedule store. The unconsumed
`RecurringCronJob` model is withdrawn: its retry/statistics/window setters never configured this worker.
Existing cron/interval recurrence, explicit timezone/profile behavior and durable occurrence
admission/failure/quarantine/recovery remain unchanged. Host-requested
`SchedulerOptions.MaxAdmissionAttemptsPerOccurrence` defaults to 5 and is captured per occurrence; it
counts admissions (including abandoned or ambiguously settled grants), not three handler retries or
a new per-job policy. Application catalog labels and cumulative display statistics remain application
data. See the [migration/recovery guide](../../../../../docs-site/docs/core-concepts/configuration-advanced.md#recurring-job-model-migration).

`ScheduledMessageService` dispatches scheduled actions, events and documents through the
dispatcher; `ScheduledMessageOutcomeShould` exercises the document pipeline path.
Each admitted occurrence owns an asynchronous DI scope, supplied as the message context's
`RequestServices`. The scope remains alive through progress and the matching release
attempt, then is asynchronously disposed. Catch-up occurrences use distinct scopes.
`ScheduledOccurrenceScopeShould` checks lifetime and cleanup ordering, including faults
and cancellation. Asynchronous dependency disposal remains cooperative.
Its injected `TimeProvider` controls polling, signal-wait deadlines and finite
dispatch deadlines. Caller cancellation remains effective for infinite deadlines. A signal
wait cancels its actual reader when the polling deadline expires, so an abandoned reader
does not consume the next notification. Deadline scopes dispose both their linked token
source and their provider-backed timer source.

`MissedScheduleTimeoutShould`, `ScheduledMessageServiceTimeoutShould` and
`ScheduledMessageServiceTimeAwareShould` exercise these paths with controlled time.
These controls establish the tested clock and cancellation behavior; they do not prove
durable recovery or physical timer release independently of the implementation.

Parsed cron schedules delegate timezone evaluation to Cronos. Transition-zone recurrences
explicitly declare `CronRecurrenceProfile.CronosCompatible` through the public scheduler;
there is no implicit transition profile. The immutable preset declares gap coalescing
(including a matching ordinary boundary), fixed-time once-earlier folds and both ordered
UTC series for interval cron. Persisted identifier/version primitives travel with detached
snapshots, retained failure envelopes and recovered work. Unknown or missing declarations
cannot authorize new transition-zone occurrences. UTC/installed transition-free forms
remain available without a profile; one-time and elapsed-interval timezone metadata is
not reinterpreted as a cron declaration. The two added scheduler overloads and schedule-spec
properties intentionally break custom interface implementations in this greenfield API.

Supplied timezone identifiers must roundtrip through the installed BCL database with the
same rules; custom same-ID/different-rules zones are refused. Future instants depend on
installed timezone data; stored/admitted UTC authority is never reinterpreted. An already
captured occurrence may retry, recover and settle under its original authority. If a genuinely
fulfilled occurrence cannot compute a valid future configuration, conditional fulfillment
may pause it with an explicit `FutureConfigurationBlocked` diagnostic while retaining raw
configuration, payload and last success. Failed/unsettled work still follows retain/retry/
quarantine, never a fabricated successful configuration pause. Repair validates the profile
and zone, replaces the settled schedule with a fresh generation and calculates a real next
occurrence. Legitimate finite cron exhaustion is completion, not invalid configuration.

The separate
`CronScheduler.HandleDaylightSavingTransition` helper interprets the supplied wall-clock
fields in the supplied zone; its adjustment option does not change parsed cron evaluation.
Valid inputs and disabled adjustment preserve the original value, including its offset.
Ambiguous inputs select the earlier UTC occurrence.

The schedule-store startup gate requires a durability attestation for the exact selected
`IScheduleStore` instance unless volatile operation is explicitly allowed. Each service
provider owns its own non-owning witness. A later replacement, including a different
instance of the same implementation or an unregistered proxy, cannot inherit an earlier
store's attestation. Register a durable proxy through the same attesting seam when the
proxy itself is the selected store. The container retains sole disposal ownership.
The durable seam activates its singleton with `ActivatorUtilities`: an explicit
`ActivatorUtilitiesConstructor` wins over a longer resolvable constructor; otherwise
normal longest-resolvable selection applies, and ambiguous/missing dependencies fail.
This is an intentional activation contract, unlike ordinary implementation-type DI
registration's handling of that attribute.
Registering a custom store as durable declares a capability; the gate does not test that
provider's disk persistence, transactions or recovery. A new container sharing an in-memory
dictionary is not evidence of recovery after process termination.

Stores implementing `IScheduleExecutionStore` provide occurrence admission on the same
authority as their administrative `IScheduleStore` operations. The in-memory store
implements this capability with detached copies, fresh administrative generations and
one progress commit per admission. Cancellation or replacement before admission prevents
that invocation; an already admitted invocation may finish, but its old result cannot
revive cancellation or overwrite a replacement. Matching release also cannot release a
newer owner. The worker acquires before decoding and releases independently of a stopped
host token. Host shutdown retains the due occurrence for another attempt.

The preserving scheduled-delivery runtime requires `IScheduleExecutionFailureStore` on the
same selected store. Its first budgeted admission atomically captures the positive automatic
budget with the grant and count, before dispatch. A later host proposing another limit receives
`UsedExisting` and the captured limit; it cannot widen this occurrence's budget. Release and
expiry never reset it. New ordinary occurrences may capture fresh policy after successful
advancement. Grant counts are not proven handler-invocation counts: a process can stop before
entering its handler. Dispatch is permitted only within the captured budget. On an over-bound
grant the worker attempts explicit recoverable quarantine without invoking the handler.

Failure recording and quarantine share the owning store's transaction or lock. Failed, null,
unknown or malformed work remains at the same occurrence with its payload and consumed count;
it is not silently coalesced away. Already-admitted unsettled work overrides catch-up omission
on retry, including `SkipMissed`, `DisableSchedule` and a zero replay maximum. At the bound,
confirmed quarantine retains the original envelope, cause, occurrence and budget, disables only
that failed schedule, and is queryable in a bounded exact-tenant inventory. Its future automatic
firings are paused until explicit recovery; unrelated healthy schedules continue. Quarantine is
not delivery success or exactly-once external effects.

`TryResumeQuarantinedOccurrenceAsync` compares the exact quarantine token and a nonempty recovery
command. Its atomic durable receipt grants a fresh generation, count zero and a copy of the
original captured budget while retaining immutable failure history. The next normal acquisition
mints execution ownership. Identical commands return the same receipt after restart and later
progress; a conflicting command cannot grant another reset. Manual recovery is a separate audited
action, not a global bound on arbitrary operator activity. Ordinary replacement refuses captured
unsettled work even if a failure write was interrupted before creating history. Explicit completion
retains interrupted or recovering work as administrative quarantine, clearing the old owner without
erasing its occurrence, payload or count. Successful settlement permits ordinary future rescheduling.

False, failed or uncertain disposition writes never authorize progress or count reset. Unknown
in-flight acknowledgements are reconciled, not called rollback. Capped per-row TimeProvider backoff
prevents tight disposition loops and never dispatches handlers beyond the captured budget. The
standard `schedule-disposition` health check reports a local aggregate unresolved count; bounded keyed
logs diagnose affected work without exposing a cross-tenant inventory. This local observation is not
a durable quarantine receipt. Confirmed provider state is available through the separate exact-tenant
failure queries. Permanent storage failure is degraded/unresolved, not nominal healthy recovery.

Conditional completion distinguishes actual fulfilled dispatch from first-grant policy omission or
disabling. Policy completion preserves the prior last-execution timestamp and cannot retire known
failed or recovered work. Mutable reported attempt counts and policy observations are not bearer
authority. The provider rechecks its own state. `ScheduleFailureStoreConformanceTestKit` supplies
required budget, quarantine/recovery, administrative/query and cancellation authority controls;
physical durability and hosted execution remain separate actual infrastructure gates.

For recurring work beyond the polling/tolerance window, `SkipMissed` advances without
dispatch, `ExecuteLatestMissed` coalesces to one invocation, and `DisableSchedule` disables
the row. `ExecuteAllMissed` admits each persisted occurrence separately, with a positive
`MaxMissedExecutions` bounding each poll and retaining excess backlog for later polls.
Zero skips missed catch-up and advances into the future; it does not suppress an on-time
invocation. Overdue one-time deliveries still run. Ordinary interval advancement uses
completion time; catch-up advances from the recorded occurrence.
An undecodable, unsupported or failed invocation ends that catch-up batch and retains the
same occurrence for bounded retry and recoverable quarantine. It does not advance/reset on
failure. A cancelled host retains work without claiming handler-failure retirement. Expired per-attempt tokens cannot record success even when a
handler catches cancellation and returns normally. Replay logs report bounded actual
attempt counts for the current poll.

The separate `Excalibur.Jobs` Quartz integration declares a different cron convenience
default: ONE (`CronTriggerMisfireInstruction.FireAndProceed`), coalescing recognized
misfires into one immediate firing before resuming the schedule. Its public
`Action<IQuartzBuilder>` callback also permits NONE (`DoNothing`) and ALL
(`IgnoreMisfires`) through Quartz's own trigger APIs. ALL is not this worker's bounded
replay and can produce an outage catch-up burst. Quartz's misfire threshold and job
store govern recognition and acquisition; these mappings imply neither durable
storage nor exactly-once execution. They do not change this worker's `SkipMissed`
default or scheduled-row replay options.


Legacy stores exposing only `IScheduleStore` remain usable for administrative composition,
but are unsupported for the preserving hosted runtime. Actual startup validates failure-store
capability separately from durability attestation, and direct worker construction requires the
same capable store. Volatile persistence opt-in does not waive execution safety. This intentionally
strengthens the supported runtime contract; no lossy compatibility profile is implemented.
Declaring a custom provider durable does not establish these additional guarantees.
Providers implementing the execution capability must coordinate administration, admission,
progress and release at one storage boundary and specify crashed-owner recovery. The
`ScheduleExecutionStoreConformanceTestKit` supplies consumer contract controls; it cannot
certify disk persistence, distributed recovery or NativeAOT publishing. The SQL Server
provider's separate process controls exercise crashed and gracefully released store owners
against a real database; they do not certify hosted-worker or NativeAOT process recovery.
Handlers must be idempotent; this scheduler does not promise exactly-once external effects.
The existing public context `Items` exposes `ScheduleStoreId`, `ScheduleId`, `ScheduleGeneration`
and `ScheduleOccurrenceUtc` from the admitted lease. This key is stable through same-occurrence
retry/restart, differs for other schedules or future occurrences, and excludes owner/attempt
observations. Producer correlation is preserved. Explicit recovery creates a new generation;
its retained receipt links that new execution epoch to the original quarantined work.

Expiring providers can implement `IScheduleExecutionLeaseRenewal` on the configured store.
Acquisition and renewal grant a positive `LeaseDuration` measured at the provider's atomic
authority boundary. Renewal checks the complete current, unexpired tuple and remains valid
through progress settlement until release. The worker uses a conservative local elapsed
deadline, renews throughout execution and latches ownership loss on rejection, failure or
deadline expiry. Loss cancels the occurrence and bars new progress requests or catch-up;
an in-flight request may still be accepted if authoritative ownership remains current and
unexpired. Cooperative cancellation cannot roll back handler
effects or forcibly terminate user code. Renewal cleanup is bounded and observes late
provider failures without disposing cancellation resources still in use. This capability
does not by itself provide durable recovery or distributed external-effect fencing.
