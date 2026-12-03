------------------------------ MODULE WorkflowDriver ------------------------------
EXTENDS Naturals, Sequences, FiniteSets, TLC

CONSTANTS
    Executors,          \* the pump/serverless workers that run episodes
    Tenants,            \* tenant names; every instance id below exists once PER tenant
    BodyName,           \* which body: "ats" = <<act,timer,signal>>, "ac" = <<act,can>>, "s", "a", "t"
    WithSuccessor,      \* TRUE: instance "i2" exists as the continue-as-new successor of "i1"
    MaxTime,            \* the store clock runs 0..MaxTime
    Lease,              \* instance lease period, in store ticks
    Skew,               \* bound on |writer clock - store clock|
    TimerDelay,         \* the body's timer delay
    Backoff,            \* the activity retry backoff
    MaxAttempts,        \* retry policy: attempts allowed before the failure is terminal
    MaxSignals,         \* bound on admitted signals per instance
    MaxFaults,          \* bound on crashes plus injected engine faults (finitely many crashes)
    MaxTok,             \* bound on claims per entry, to keep the space finite
    AllowTerminate,     \* TRUE: TerminateAsync is reachable
    \* ---- mechanism switches: TRUE is the specified design, FALSE is one named defect ----
    ConditionalRelease,      \* ReleaseAsync is conditional on (owner, token)
    CreateIsInsert,          \* CreateAndClaimAsync inserts; FALSE = an upsert that resets the token
    UseWakeSeq,              \* ReleaseAsync honours WakeSeq != WakeSeqAtClaim
    AppendBeforeInvoke,      \* ActivityScheduled/ActivityAttemptStarted is journaled BEFORE the effect
    SuccessorBeforeTerminal, \* continue-as-new ensures the successor BEFORE releasing the old entry
    EngineErrorIsRetry,      \* an engine error releases with retry-after; FALSE = journals WorkflowFailed
    LeaseExcludes,           \* claims honour owner + lease; FALSE = the lease is deleted
    JournalCas,              \* every journal append is conditional on the observed version
    OrphanTombstone,         \* an orphan (empty journal) is fenced with a tombstone before release
    TenantKeyed,             \* journal, inbox and index are keyed by (tenant, instance)
    ClaimOnExpiry,           \* an expired lease can be claimed; FALSE = only an unowned entry can
    PruneAfterJournal,       \* a signal leaves the inbox only once its SignalReceived is journaled
                             \* (or the journal is terminal); FALSE = deleted as soon as it is drained
    HeadCheckBeforeSignalPark, \* an episode that finds no signal parks only if the journal head is still
                             \* its view; FALSE = it parks on a view another episode has overtaken
    AllowSuspend,            \* TRUE: SuspendAsync / ResumeAsync are reachable
    EpisodeHonoursSuspension, \* an episode that reads a suspended journal parks without running the body
    ResumeWakes,             \* ResumeAsync lifts the entry's suspension and wakes it after journaling the resumption
    ClaimHonoursStatus,      \* ClaimDueAsync selects only active entries; FALSE = it also claims a suspended one
    ChildWakesParentFirst,   \* an ended child wakes its parent BEFORE its terminal release
    CloseChildrenFirst       \* an ended parent terminates its open children BEFORE its terminal release

(*
SCOPE:

WHAT IS MODELLED. The durable workflow driver: N executors running episodes of one
deterministic body over a per-(tenant, instance) journal with a conditional (CAS)
append, a per-instance signal inbox, and a per-(tenant, instance) index entry
{status, nextWake, owner, leaseUntil, token, wakeSeq}. The store clock `now`; each
writer stamp (a timer's DueAt, a retry's RetryAt) is drawn from ANY value within
Skew of `now` at the moment it is written, which is strictly more permissive than a
per-executor clock with a drift bound (the spec's clk[e]). Every executor step may be
followed by a crash; a pause is any interleaving in which an executor takes no step
while time and other executors advance, so it needs no action of its own. Leases
expire by the store clock; renewal is conditional on (owner, token) and cancels the
episode on failure. Activity outcomes (success / failure) are nondeterministic.
The body's steps: an activity with a retry policy, a durable timer, a signal wait,
and continue-as-new to a successor whose body completes immediately. Root instances
start by create-and-claim; a successor is started journal-first by its predecessor.

Correspondence to the implementation:
  index methods          src/Excalibur/Excalibur.Workflows.Abstractions/IWorkflowInstanceIndex.cs
                         src/Excalibur/Excalibur.Workflows/InMemoryWorkflowInstanceIndex.cs
                         src/Excalibur/Excalibur.Workflows.SqlServer/SqlServerWorkflowInstanceIndex.cs
  (paths under src/Excalibur/Excalibur.Workflows/ unless stated; lines at the commit that adds them)
  Start                  WorkflowExecutor.cs:93 create-and-claim; :353 orphan tombstone
  Claim                  WorkflowResumer.cs:32 -> ClaimDueAsync; tenant from the entry at :55
  Release/Renew          WorkflowExecutor.cs:305 conditional release, :625 half-period renewal
  LoadHistory/Append*    WorkflowExecutor.LoadHistoryAsync; WorkflowReplayContext.cs:581 AppendAsync
  AppendSchedule/Invoke  WorkflowReplayContext.cs:233 schedule, :242 attempt, both before invoke
  Suspend                WorkflowReplayContext.cs:526 Park; executor's WhenAny at WorkflowExecutor.cs:447
  EngineError            WorkflowExecutor.cs:651 IsEngineError
  Terminate              WorkflowExecutor.cs:141 TerminateAsync (append against non-terminal, then wake)
  ContinueAsNew/Ensure   WorkflowExecutor.cs:565 EnsureSuccessorAsync (successor journal, entry, release)
  Admit+Wake             WorkflowExecutor.cs:137 SignalAsync wake after enqueue
  Prune                  WorkflowReplayContext.cs:484 delete after SignalReceived, :489 leftover consumed
                         rows at the next drain; WorkflowExecutor.cs:295 a terminal journal's inbox;
                         WorkflowExecutor.cs:480 the head check before a signal park
  WakeSeq release        InMemoryWorkflowInstanceIndex.cs:106; Excalibur.Workflows.SqlServer/
                         SqlServerWorkflowInstanceIndex.cs:179

Pruning deletes signals from the head of the inbox (the code deletes by signal id; with one signal
name and arrival-order consumption the consumed signals are exactly a prefix). A redelivery after its
delete is not modelled: the code's journal refuses an id already consumed, and Admit here appends a
fresh signal.

WHAT IS ABSTRACTED AWAY. Activity bodies (an effect counter per step), payloads and
serialization, the store's CAS internals (assumed atomic, NOT checked), replica lag,
erasure, the retry-after delay of an engine error (modelled as zero: any finite delay
preserves every property here), signal names (one name), and the producer's retry of
SignalAsync: Admit is enqueue-and-wake as one step, which is what a producer that
retries until acknowledged achieves, because enqueue is idempotent on the signal id.
TerminateAsync is append-and-wake as one step; a crash between the two leaves an
index entry that never turns terminal, which no property here observes because the
journal already is. ResumeAsync is append-and-lift as one step; the code makes that hold
for a caller that retries, because a retried ResumeAsync lifts the entry when it finds the
journal already resumed. An index entry's status is {none, active, suspended, terminal}. A body that catches WorkflowActivityException is not modelled:
a terminal activity failure fails the workflow.

DEFECT SWITCHES ARE REGRESSION LOCKS FOR THE DESIGN, NOT DESCRIPTIONS OF CODE. Each
FALSE setting is one specific design the adversarial review refuted or this model
found; check-models.sh runs each and requires the named invariant to break.

THE TIME HORIZON. The store clock stops at MaxTime; see LeaseEnd for how leases behave there.
At the horizon a crashed holder's claim is treated as expired (time passing), while a live holder's
is not (renewal). This removes, only at the horizon, behaviours in which a LIVE paused holder loses
its lease; those behaviours are explored at every earlier instant.

WHAT THIS MODEL CHANGED IN THE SPEC. (1) An orphan entry is fenced with a WorkflowTerminated
tombstone appended to its empty journal before it is released terminal; releasing it "as gone"
lost the instance (arm _W_Orphan). (2) I1 is stated as nextWake <= max(earliest + e, now): the
first statement was violated by every engine-error release of an overdue instance. (3) The
unconditional-release defect breaks lease exclusivity, not I1 (arms _W_UncondI1e and
_W_UncondRelease). (4) A continue-as-new successor is started journal-first, then its entry, and
its predecessor's active entry covers it in between (CoveredByPredecessor). That order was chosen by
reasoning, not by an arm: an entry created first could be claimed and tombstoned as an orphan
before its WorkflowStarted existed. No arm models the entry-first order. (5) Pruning the signal
inbox made a signal park on an overtaken view unsafe: a superseded episode consumes the signal and
dies, the inbox deletes it, and the current episode, replaying an older prefix, finds no signal and
parks with no wake (arm _W_NoHeadCheck). An episode that finds no signal now parks only if the
journal head is still its view. The code reads the head after its drain; a delete follows its
SignalReceived append, so that read sees any append whose signal the drain missed, which is why the
model may take the drain and the head check as one step.

WHAT A PASS DOES NOT ESTABLISH. That a provider's conditional writes are atomic, that
its clock is the store's clock, or that the C# refines these actions. Those are code
properties, checked (partially) by the provider integration tests.
*)

None == "none"
Body == CASE BodyName = "ats" -> <<"act", "timer", "signal">>
          [] BodyName = "ac"  -> <<"act", "can">>
          [] BodyName = "s"   -> <<"signal">>
          [] BodyName = "a"   -> <<"act">>
          [] BodyName = "t"   -> <<"timer">>
          [] BodyName = "ch"  -> <<"child">>
Inf == MaxTime + Skew + TimerDelay + Backoff + 1
Instances == IF WithSuccessor THEN {"i1", "i2"} ELSE {"i1"}
Succ == "i2"
BodyOf(i) == IF i = "i1" THEN Body ELSE <<>>
Keys == Tenants \X Instances
SK(k) == IF TenantKeyed THEN k ELSE <<"*", k[2]>>
StoreKeys == {SK(k) : k \in Keys}
BodyFor(sk) == BodyOf(sk[2])
Steps == 1..Len(Body)

Rec(o, s, tok, at, v, g, t) ==
    [op |-> o, s |-> s, tok |-> tok, at |-> at, v |-> v, g |-> g, t |-> t]
NoHold == [sk |-> <<"-", "-">>, tok |-> 0, ws |-> 0, sn |-> 0, lu |-> 0, ten |-> "-"]
NoEntry == [st |-> "none", nw |-> 0, own |-> None, lu |-> 0, tok |-> 0, ws |-> 0]

VARIABLES
    journal,   \* [StoreKeys -> Seq(Rec)]       the single source of truth
    inbox,     \* [StoreKeys -> Seq(Tenants)]   admitted signals, in arrival order, tagged with the sender's tenant
    pruned,    \* [StoreKeys -> Nat]            how many signals, from the head of the inbox, have been deleted
    index,     \* [StoreKeys -> Entry]
    now,       \* the store clock
    pc,        \* executor program counter
    held,      \* the claim an executor holds for its episode
    snap,      \* the journal version an executor observed (its view is that prefix)
    rel,       \* the release an executor has decided on
    effects,   \* [StoreKeys -> [Steps -> Nat]]  activity effects actually performed
    faults     \* crashes + injected engine faults so far

vars == <<journal, inbox, pruned, index, now, pc, held, snap, rel, effects, faults>>

Init ==
    /\ journal = [k \in StoreKeys |-> <<>>]
    /\ inbox = [k \in StoreKeys |-> <<>>]
    /\ pruned = [k \in StoreKeys |-> 0]
    /\ index = [k \in StoreKeys |-> NoEntry]
    /\ now = 0
    /\ pc = [e \in Executors |-> "idle"]
    /\ held = [e \in Executors |-> NoHold]
    /\ snap = [e \in Executors |-> 0]
    /\ rel = [e \in Executors |-> [st |-> "active", nw |-> 0, then |-> "idle"]]
    /\ effects = [k \in StoreKeys |-> [s \in Steps |-> 0]]
    /\ faults = 0

\* ---------------------------------------------------------------------------
\* Journal reading -- the same parse an executor and an observer both apply
\* ---------------------------------------------------------------------------
TermOps == {"completed", "failed", "terminated", "can"}
FinishOps == {"done", "fired", "sig", "childdone"}
Cnt(J, o, s) == Cardinality({i \in 1..Len(J) : J[i].op = o /\ J[i].s = s})
Has(J, o, s) == \E i \in 1..Len(J) : J[i].op = o /\ J[i].s = s
Find(J, o, s) == J[CHOOSE i \in 1..Len(J) : J[i].op = o /\ J[i].s = s]
IsTerminal(J) == Len(J) > 0 /\ J[Len(J)].op \in TermOps
StepDone(J, s) == \E i \in 1..Len(J) : J[i].s = s /\ J[i].op \in FinishOps
Cur(J, B) ==
    IF \A s \in 1..Len(B) : StepDone(J, s) THEN Len(B) + 1
    ELSE CHOOSE s \in 1..Len(B) : ~StepDone(J, s) /\ \A r \in 1..(s - 1) : StepDone(J, r)
LastFor(J, s) ==
    J[CHOOSE i \in 1..Len(J) : J[i].s = s /\ \A j \in (i + 1)..Len(J) : J[j].s # s]
ActFailed(J) == \E i \in 1..Len(J) : J[i].op = "actfail"
Consumed(J) == Cardinality({i \in 1..Len(J) : J[i].op = "sig"})
\* A suspension is the last record until a resumption or a termination follows it: nothing else appends.
Suspended(J) == Len(J) > 0 /\ J[Len(J)].op = "susp"
\* Children: with the "ch" body, i1 is the parent and i2 its child (whose body ends at once).
IsChild(sk) == BodyName = "ch" /\ sk[2] = Succ
CK(sk) == <<sk[1], Succ>>
PK(sk) == <<sk[1], "i1">>
OpenChild(J) == BodyName = "ch" /\ Has(J, "childsched", 1) /\ ~Has(J, "childdone", 1)

SuccKey(sk) == <<sk[1], Succ>>
\* A journal is SETTLED when nothing more must ever happen for it: it is terminal, and if it
\* continued-as-new, its successor has been started.
Settled(sk) ==
    /\ IsTerminal(journal[sk])
    /\ (journal[sk][Len(journal[sk])].op = "can" => Len(journal[SuccKey(sk)]) > 0)

\* ---------------------------------------------------------------------------
\* Executor helpers
\* ---------------------------------------------------------------------------
HK(e) == held[e].sk
View(e) == SubSeq(journal[HK(e)], 1, snap[e])
\* The clock stops at MaxTime. A lease that would run past it ends at MaxTime + 1, "beyond the
\* horizon": it never expires by the clock, which is what renewal achieves for a live holder. A
\* holder that has crashed is expired at the horizon instead (HorizonExpired), standing for the time
\* that passes until its lease runs out. Without this, every lease taken near MaxTime expired at once
\* and the liveness arms reported claim-stealing loops that cannot happen while time runs.
LeaseEnd == IF now + Lease > MaxTime THEN MaxTime + 1 ELSE now + Lease
Stamp == {c \in 0..(now + Skew) : c + Skew >= now}   \* any writer clock within Skew of the store
CanAppend(e) == IF JournalCas THEN Len(journal[HK(e)]) = snap[e] ELSE TRUE
DoAppend(e, r) ==
    /\ journal' = [journal EXCEPT ![HK(e)] = Append(@, r)]
    /\ snap' = [snap EXCEPT ![e] = Len(journal[HK(e)]) + 1]
Go(e, p) == pc' = [pc EXCEPT ![e] = p]
GoOnly(e, p) == Go(e, p) /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, rel, effects, faults>>
NoRel == [st |-> "active", nw |-> 0, then |-> "idle"]
\* An idle executor keeps no local state, so equivalent idle states are one state.
Drop(e) == /\ pc' = [pc EXCEPT ![e] = "idle"]
           /\ held' = [held EXCEPT ![e] = NoHold]
           /\ snap' = [snap EXCEPT ![e] = 0]
           /\ rel' = [rel EXCEPT ![e] = NoRel]
TenOf(sk) == IF TenantKeyed THEN sk[1]
             ELSE IF Len(journal[sk]) > 0 THEN journal[sk][1].t ELSE CHOOSE t \in Tenants : TRUE
Min(a, b) == IF a < b THEN a ELSE b
Max(a, b) == IF a > b THEN a ELSE b
\* WakeAsync: WakeSeq + 1 and NextWakeAt = now, also on a leased entry. It never changes the status, so a
\* wake (a signal) on a suspended entry does not make it claimable.
Wake(sk) == IF index[sk].st = "none" THEN index
            ELSE [index EXCEPT ![sk].ws = @ + 1, ![sk].nw = now]
\* ResumeAsync on the index: a wake that also returns a suspended entry to active.
Lift(sk) == IF index[sk].st = "none" THEN index
            ELSE [index EXCEPT ![sk].ws = @ + 1, ![sk].nw = now,
                               ![sk].st = IF @ = "suspended" THEN "active" ELSE @]

\* ---------------------------------------------------------------------------
\* Actions
\* ---------------------------------------------------------------------------

\* StartAsync is create-and-claim: the entry exists, owned, BEFORE WorkflowStarted.
Start(e, k) ==
    /\ pc[e] = "idle"
    /\ k[2] = "i1"
    /\ LET sk == SK(k) IN
        /\ IF CreateIsInsert THEN index[sk].st = "none" ELSE TRUE
        /\ index' = [index EXCEPT ![sk] =
                        [st |-> "active", nw |-> now, own |-> e, lu |-> LeaseEnd, tok |-> 1, ws |-> 0]]
        /\ held' = [held EXCEPT ![e] = [sk |-> sk, tok |-> 1, ws |-> 0, sn |-> now, lu |-> LeaseEnd, ten |-> k[1]]]
    /\ snap' = [snap EXCEPT ![e] = 0]
    /\ Go(e, "starting")
    /\ UNCHANGED <<journal, inbox, pruned, now, rel, effects, faults>>

AppendStarted(e) ==
    /\ pc[e] = "starting"
    /\ CanAppend(e)
    /\ DoAppend(e, Rec("started", 0, 0, now, 0, 0, held[e].ten))
    /\ Go(e, "run")
    /\ UNCHANGED <<inbox, pruned, index, now, held, rel, effects, faults>>

HorizonExpired(sk) ==
    /\ now = MaxTime
    /\ ~\E x \in Executors : pc[x] # "idle" /\ HK(x) = sk /\ held[x].tok = index[sk].tok

Claim(e, sk) ==
    /\ pc[e] = "idle"
    /\ IF ClaimHonoursStatus THEN index[sk].st = "active" ELSE index[sk].st \in {"active", "suspended"}
    /\ index[sk].tok < MaxTok
    /\ IF LeaseExcludes
       THEN /\ index[sk].nw <= now
            /\ \/ index[sk].own = None
               \/ ClaimOnExpiry /\ (index[sk].lu <= now \/ HorizonExpired(sk))
       ELSE TRUE
    /\ index' = [index EXCEPT ![sk].tok = @ + 1, ![sk].own = e, ![sk].lu = LeaseEnd]
    /\ held' = [held EXCEPT ![e] =
                   [sk |-> sk, tok |-> index[sk].tok + 1, ws |-> index[sk].ws, sn |-> now, lu |-> LeaseEnd, ten |-> TenOf(sk)]]
    /\ Go(e, "claimed")
    /\ UNCHANGED <<journal, inbox, pruned, now, snap, rel, effects, faults>>

LoadHistory(e) ==
    /\ pc[e] = "claimed"
    /\ snap' = [snap EXCEPT ![e] = Len(journal[HK(e)])]
    /\ Go(e, "run")
    /\ UNCHANGED <<journal, inbox, pruned, index, now, held, rel, effects, faults>>

Suspend(e, w) ==
    /\ Go(e, "release")
    /\ rel' = [rel EXCEPT ![e] = [st |-> "active", nw |-> w, then |-> "idle"]]
    /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, effects, faults>>

ReleaseTerminal(e, then) ==
    /\ Go(e, "release")
    /\ rel' = [rel EXCEPT ![e] = [st |-> "terminal", nw |-> 0, then |-> then]]
    /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, effects, faults>>

\* Append one record and stay in the episode.
Step(e, r) ==
    /\ CanAppend(e)
    /\ DoAppend(e, r)
    /\ UNCHANGED <<inbox, pruned, index, now, pc, held, rel, effects, faults>>

\* The decision an executor makes from its view. Exactly one disjunct applies to a view.
Run(e) ==
    /\ pc[e] = "run"
    /\ LET V == View(e)
           B == BodyFor(HK(e))
           s == Cur(V, B)
           tok == held[e].tok
           t == held[e].ten
       IN
       \/ \* orphan: claimed an entry whose journal is empty (the starter died before WorkflowStarted)
          /\ Len(V) = 0
          /\ IF OrphanTombstone
             THEN Step(e, Rec("terminated", 0, 0, now, 0, 0, t))
             ELSE ReleaseTerminal(e, "idle")
       \/ /\ IsTerminal(V) /\ V[Len(V)].op # "can"
          /\ IF IsChild(HK(e))
             THEN IF ChildWakesParentFirst THEN GoOnly(e, "wakeparent") ELSE ReleaseTerminal(e, "wakeparent")
             ELSE IF OpenChild(V) /\ ~IsTerminal(journal[CK(HK(e))])
                  THEN IF CloseChildrenFirst THEN GoOnly(e, "closechild") ELSE ReleaseTerminal(e, "closechild")
                  ELSE ReleaseTerminal(e, "idle")
       \/ /\ Len(V) > 0 /\ Suspended(V) /\ EpisodeHonoursSuspension
          /\ Go(e, "release")              \* released Suspended, with no wake time
          /\ rel' = [rel EXCEPT ![e] = [st |-> "suspended", nw |-> Inf, then |-> "idle"]]
          /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, effects, faults>>
       \/ /\ IsTerminal(V) /\ V[Len(V)].op = "can"
          /\ IF SuccessorBeforeTerminal
             THEN /\ Go(e, "ensure1")
                  /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, rel, effects, faults>>
             ELSE ReleaseTerminal(e, "ensure1")
       \/ /\ Len(V) > 0 /\ ~IsTerminal(V) /\ ActFailed(V) /\ ~(Suspended(V) /\ EpisodeHonoursSuspension)
          /\ Step(e, Rec("failed", 0, 0, now, 0, 0, t))            \* business outcome
       \/ /\ Len(V) > 0 /\ ~IsTerminal(V) /\ ~ActFailed(V) /\ s > Len(B) /\ ~(Suspended(V) /\ EpisodeHonoursSuspension)
          /\ Step(e, Rec("completed", 0, 0, now, 0, 0, t))
       \/ /\ Len(V) > 0 /\ ~IsTerminal(V) /\ ~ActFailed(V) /\ s <= Len(B) /\ ~(Suspended(V) /\ EpisodeHonoursSuspension)
          /\ LET op == B[s] IN
             \/ /\ op = "act"
                /\ LET kind == IF ~Has(V, "sched", s) THEN "sched" ELSE "attempt"
                       waiting == Has(V, "sched", s) /\ LastFor(V, s).op = "attfail"
                                  /\ LastFor(V, s).v > held[e].sn
                   IN
                   IF waiting
                   THEN Suspend(e, LastFor(V, s).v)
                   ELSE IF AppendBeforeInvoke
                        THEN /\ CanAppend(e)
                             /\ DoAppend(e, Rec(kind, s, tok, now, 0, 0, t))
                             /\ Go(e, "invoke")
                             /\ UNCHANGED <<inbox, pruned, index, now, held, rel, effects, faults>>
                        ELSE \* the refuted order: the effect runs, THEN the claim is journaled
                             /\ effects' = [effects EXCEPT ![HK(e)][s] = @ + 1]
                             /\ Go(e, IF kind = "sched" THEN "pre_sched" ELSE "pre_attempt")
                             /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, rel, faults>>
             \/ /\ op = "timer"
                /\ IF ~Has(V, "timer", s)
                   THEN \E c \in Stamp :
                          Step(e, Rec("timer", s, 0, now, c + TimerDelay, now + TimerDelay, t))
                   ELSE IF Find(V, "timer", s).v <= held[e].sn      \* store-clock now of the episode
                        THEN Step(e, Rec("fired", s, 0, now, 0, 0, t))
                        ELSE Suspend(e, Find(V, "timer", s).v)
             \/ /\ op = "signal"
                /\ IF ~Has(V, "awaited", s)
                   THEN Step(e, Rec("awaited", s, 0, now, 0, 0, t))
                   ELSE IF Len(inbox[HK(e)]) > Max(Consumed(V), pruned[HK(e)])
                        THEN Step(e, Rec("sig", s, 0, now, 0, 0, inbox[HK(e)][Max(Consumed(V), pruned[HK(e)]) + 1]))
                        ELSE IF ~HeadCheckBeforeSignalPark \/ Len(journal[HK(e)]) = snap[e]
                             THEN Suspend(e, Inf)
                             ELSE \* overtaken: the signal it would wait for may be consumed and
                                  \* pruned, so it releases due now, as a journal conflict does
                                  /\ Go(e, "release")
                                  /\ rel' = [rel EXCEPT ![e] = [st |-> "active", nw |-> now, then |-> "idle"]]
                                  /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, effects, faults>>
             \/ /\ op = "can"
                /\ Step(e, Rec("can", s, tok, now, 0, 0, t))
             \/ /\ op = "child"
                /\ LET ck == CK(HK(e)) IN
                   IF ~Has(V, "childsched", s)
                   THEN Step(e, Rec("childsched", s, 0, now, 0, 0, t))        \* journaled before the child exists
                   ELSE IF Len(journal[ck]) = 0 THEN GoOnly(e, "child1")      \* start the child: journal first
                   ELSE IF index[ck].st = "none" THEN GoOnly(e, "child2")     \* then its entry
                   ELSE IF IsTerminal(journal[ck])
                        THEN Step(e, Rec("childdone", s, 0, now, 0, 0, t))
                        ELSE Suspend(e, Inf)                                \* the child's end wakes us

\* The invoke-first mutation journals the claim after the effect.
LateClaim(e) ==
    /\ pc[e] \in {"pre_sched", "pre_attempt"}
    /\ LET s == Cur(View(e), BodyFor(HK(e))) IN
        /\ CanAppend(e)
        /\ DoAppend(e, Rec(IF pc[e] = "pre_sched" THEN "sched" ELSE "attempt", s, held[e].tok, now, 0, 0, held[e].ten))
    /\ \E o \in {"ok", "fail"} : Go(e, o)
    /\ UNCHANGED <<inbox, pruned, index, now, held, rel, effects, faults>>

\* CallChildWorkflowAsync, idempotently: the child's journal, then its entry, due now.
EnsureChildJournal(e) ==
    /\ pc[e] = "child1"
    /\ LET ck == CK(HK(e)) IN
        journal' = IF Len(journal[ck]) = 0
                   THEN [journal EXCEPT ![ck] = <<Rec("started", 0, 0, now, 0, 0, held[e].ten)>>]
                   ELSE journal
    /\ Go(e, "run")
    /\ UNCHANGED <<inbox, pruned, index, now, held, snap, rel, effects, faults>>

EnsureChildEntry(e) ==
    /\ pc[e] = "child2"
    /\ LET ck == CK(HK(e)) IN
        index' = IF index[ck].st = "none"
                 THEN [index EXCEPT ![ck] = [NoEntry EXCEPT !.st = "active", !.nw = now]]
                 ELSE index
    /\ Go(e, "run")
    /\ UNCHANGED <<journal, inbox, pruned, now, held, snap, rel, effects, faults>>

\* An ended child wakes its parent; designed order: before its terminal release.
WakeParent(e) ==
    /\ pc[e] = "wakeparent"
    /\ index' = Wake(PK(HK(e)))
    /\ IF ChildWakesParentFirst
       THEN /\ Go(e, "release")
            /\ rel' = [rel EXCEPT ![e] = [st |-> "terminal", nw |-> 0, then |-> "idle"]]
            /\ UNCHANGED <<held, snap>>
       ELSE Drop(e)
    /\ UNCHANGED <<journal, inbox, pruned, now, effects, faults>>

\* The parent-close policy (Terminate): an ended parent terminates its open child; designed order: before
\* its own terminal release.
CloseChild(e) ==
    /\ pc[e] = "closechild"
    /\ LET ck == CK(HK(e)) IN
        \* An empty child journal gets a tombstone, which fences a late start by a superseded parent episode
        \* (found by the model: without it, that start left a child journal no entry would ever run).
        /\ journal' = IF ~IsTerminal(journal[ck])
                       THEN [journal EXCEPT ![ck] = Append(@, Rec("terminated", 0, 0, now, 0, 0, held[e].ten))]
                       ELSE journal
        /\ index' = Wake(ck)
    /\ IF CloseChildrenFirst
       THEN /\ Go(e, "release")
            /\ rel' = [rel EXCEPT ![e] = [st |-> "terminal", nw |-> 0, then |-> "idle"]]
            /\ UNCHANGED <<held, snap>>
       ELSE Drop(e)
    /\ UNCHANGED <<inbox, pruned, now, effects, faults>>

Invoke(e) ==
    /\ pc[e] = "invoke"
    /\ effects' = [effects EXCEPT ![HK(e)][Cur(View(e), BodyFor(HK(e)))] = @ + 1]
    /\ \E o \in {"ok", "fail"} : Go(e, o)
    /\ UNCHANGED <<journal, inbox, pruned, index, now, held, snap, rel, faults>>

AppendCompleted(e) ==
    /\ pc[e] = "ok"
    /\ CanAppend(e)
    /\ DoAppend(e, Rec("done", Cur(View(e), BodyFor(HK(e))), 0, now, 0, 0, held[e].ten))
    /\ Go(e, "run")
    /\ UNCHANGED <<inbox, pruned, index, now, held, rel, effects, faults>>

\* AppendAttemptFailed (below the limit: journal RetryAt, then the run step suspends on it)
\* or AppendActivityFailed (the limit is reached: a terminal, BUSINESS failure).
AppendFailure(e) ==
    /\ pc[e] = "fail"
    /\ CanAppend(e)
    /\ LET s == Cur(View(e), BodyFor(HK(e))) IN
       IF Cnt(View(e), "attfail", s) + 1 < MaxAttempts
       THEN \E c \in Stamp :
              DoAppend(e, Rec("attfail", s, 0, now, c + Backoff, now + Backoff, held[e].ten))
       ELSE DoAppend(e, Rec("actfail", s, 0, now, 0, 0, held[e].ten))
    /\ Go(e, "run")
    /\ UNCHANGED <<inbox, pruned, index, now, held, rel, effects, faults>>

\* Continue-as-new: successor journal first, then its entry, then the old entry terminal.
EnsureSuccessorJournal(e) ==
    /\ pc[e] = "ensure1"
    /\ LET ks == SuccKey(HK(e)) IN
        journal' = IF Len(journal[ks]) = 0
                   THEN [journal EXCEPT ![ks] = <<Rec("started", 0, 0, now, 0, 0, held[e].ten)>>]
                   ELSE journal
    /\ Go(e, "ensure2")
    /\ UNCHANGED <<inbox, pruned, index, now, held, snap, rel, effects, faults>>

EnsureSuccessorEntry(e) ==
    /\ pc[e] = "ensure2"
    /\ LET ks == SuccKey(HK(e)) IN
        index' = IF index[ks].st = "none"
                 THEN [index EXCEPT ![ks] = [NoEntry EXCEPT !.st = "active", !.nw = now]]
                 ELSE index
    /\ IF SuccessorBeforeTerminal
       THEN /\ Go(e, "release")
            /\ rel' = [rel EXCEPT ![e] = [st |-> "terminal", nw |-> 0, then |-> "idle"]]
            /\ UNCHANGED <<held, snap>>
       ELSE Drop(e)
    /\ UNCHANGED <<journal, inbox, pruned, now, effects, faults>>

Release(e) ==
    /\ pc[e] = "release"
    /\ LET sk == HK(e)
           en == index[sk]
           ok == ~ConditionalRelease \/ (en.own = e /\ en.tok = held[e].tok)
           woken == UseWakeSeq /\ en.ws # held[e].ws
           nw == IF woken THEN now ELSE rel[e].nw
           \* A suspended release that a wake (a resumption, or a signal) overtook writes active and due:
           \* the next episode re-reads the journal and parks it again if it is still suspended.
           st == IF woken /\ rel[e].st = "suspended" THEN "active" ELSE rel[e].st
       IN index' = IF ok
                   THEN [index EXCEPT ![sk] = [en EXCEPT !.st = st, !.nw = nw, !.own = None, !.lu = 0]]
                   ELSE index
    /\ IF rel[e].then = "idle" THEN Drop(e) ELSE /\ Go(e, rel[e].then) /\ UNCHANGED <<held, snap, rel>>
    /\ UNCHANGED <<journal, inbox, pruned, now, effects, faults>>

Renew(e) ==
    /\ pc[e] \notin {"idle"}
    /\ LET en == index[HK(e)] IN
       IF en.own = e /\ en.tok = held[e].tok
       THEN /\ LeaseEnd > en.lu
            /\ index' = [index EXCEPT ![HK(e)].lu = LeaseEnd]
            /\ held' = [held EXCEPT ![e].lu = LeaseEnd]
            /\ UNCHANGED <<pc, snap, rel>>
       ELSE /\ Drop(e) /\ UNCHANGED index          \* renewal lost: cancel the episode
    /\ UNCHANGED <<journal, inbox, pruned, now, effects, faults>>

AppendingStates == {"starting", "run", "ok", "fail", "pre_sched", "pre_attempt"}

EngineError(e) ==
    IF EngineErrorIsRetry \/ ~CanAppend(e) \/ Len(View(e)) = 0 \/ IsTerminal(View(e))
    THEN /\ Go(e, "release")
         /\ rel' = [rel EXCEPT ![e] = [st |-> "active", nw |-> now, then |-> "idle"]]
         /\ UNCHANGED <<journal, snap>>
    ELSE \* the refuted design: an engine condition is journaled as a business failure
         /\ DoAppend(e, Rec("failed", 0, 0, now, 0, 0, held[e].ten))
         /\ Go(e, "release")
         /\ rel' = [rel EXCEPT ![e] = [st |-> "terminal", nw |-> 0, then |-> "idle"]]

\* A journal CAS conflict.
Conflict(e) ==
    /\ pc[e] \in AppendingStates
    /\ JournalCas
    /\ Len(journal[HK(e)]) # snap[e]
    /\ EngineError(e)
    /\ UNCHANGED <<inbox, pruned, index, now, held, effects, faults>>

\* A store fault, a missing pinned version, non-determinism after a deploy, shutdown.
Fault(e) ==
    /\ faults < MaxFaults
    /\ pc[e] \in AppendingStates
    /\ EngineError(e)
    /\ faults' = faults + 1
    /\ UNCHANGED <<inbox, pruned, index, now, held, effects>>

Crash(e) ==
    /\ faults < MaxFaults
    /\ pc[e] # "idle"
    /\ Drop(e)
    /\ faults' = faults + 1
    /\ UNCHANGED <<journal, inbox, pruned, index, now, effects>>

Tick ==
    /\ now < MaxTime
    /\ now' = now + 1
    /\ UNCHANGED <<journal, inbox, pruned, index, pc, held, snap, rel, effects, faults>>

\* SignalAsync: refused on a terminal instance; otherwise enqueue, then WakeAsync.
Admit(k) ==
    /\ k[2] = "i1"
    /\ LET sk == SK(k) IN
        /\ Len(inbox[sk]) < MaxSignals
        /\ Len(journal[sk]) > 0 /\ ~IsTerminal(journal[sk])
        /\ inbox' = [inbox EXCEPT ![sk] = Append(@, k[1])]
        /\ index' = Wake(sk)      \* on a suspended entry the wake is recorded; the status keeps it unclaimed
    /\ UNCHANGED <<journal, pruned, now, pc, held, snap, rel, effects, faults>>

\* Inbox pruning: delete the oldest remaining signal. The specified design deletes a signal only
\* once the journal records it consumed (SignalReceived), or once the journal is terminal and no
\* episode will drain it again. It is an independent step, so a crash between the journal append
\* and the delete is the interleaving in which this step has not happened yet.
Prune(k) ==
    /\ LET sk == SK(k) IN
        /\ pruned[sk] < Len(inbox[sk])
        /\ PruneAfterJournal => (pruned[sk] < Consumed(journal[sk]) \/ IsTerminal(journal[sk]))
        /\ pruned' = [pruned EXCEPT ![sk] = @ + 1]
    /\ UNCHANGED <<journal, inbox, index, now, pc, held, snap, rel, effects, faults>>

\* SuspendAsync: append against a history read as non-terminal and not suspended, then wake, so an
\* episode finds the suspension and releases the entry Suspended (a running episode's next append
\* conflicts instead, and its retry does the same).
SuspendInst(k) ==
    /\ AllowSuspend
    /\ k[2] = "i1"
    /\ LET sk == SK(k) IN
        /\ Len(journal[sk]) > 0 /\ ~IsTerminal(journal[sk]) /\ ~Suspended(journal[sk])
        /\ Cnt(journal[sk], "susp", 0) = 0      \* one suspension per instance keeps the space finite
        /\ journal' = [journal EXCEPT ![sk] = Append(@, Rec("susp", 0, 0, now, 0, 0, k[1]))]
        /\ index' = Wake(sk)
    /\ UNCHANGED <<inbox, pruned, now, pc, held, snap, rel, effects, faults>>

\* ResumeAsync: append the resumption, then lift the entry's suspension and wake it.
ResumeInst(k) ==
    /\ AllowSuspend
    /\ k[2] = "i1"
    /\ LET sk == SK(k) IN
        /\ Suspended(journal[sk])
        /\ journal' = [journal EXCEPT ![sk] = Append(@, Rec("resumed", 0, 0, now, 0, 0, k[1]))]
        /\ index' = IF ResumeWakes THEN Lift(sk) ELSE index
    /\ UNCHANGED <<inbox, pruned, now, pc, held, snap, rel, effects, faults>>

\* TerminateAsync: append against a history read as non-terminal (a conflict retries), then wake,
\* lifting a suspension so the terminal release can happen.
Terminate(k) ==
    /\ AllowTerminate
    /\ k[2] = "i1"
    /\ LET sk == SK(k) IN
        /\ Len(journal[sk]) > 0 /\ ~IsTerminal(journal[sk])
        /\ journal' = [journal EXCEPT ![sk] = Append(@, Rec("terminated", 0, 0, now, 0, 0, k[1]))]
        /\ index' = Lift(sk)
    /\ UNCHANGED <<inbox, pruned, now, pc, held, snap, rel, effects, faults>>

ExecNext(e) ==
    \/ AppendStarted(e) \/ LoadHistory(e) \/ Run(e) \/ LateClaim(e) \/ Invoke(e)
    \/ AppendCompleted(e) \/ AppendFailure(e) \/ EnsureSuccessorJournal(e)
    \/ EnsureSuccessorEntry(e) \/ Release(e) \/ Conflict(e)
    \/ EnsureChildJournal(e) \/ EnsureChildEntry(e) \/ WakeParent(e) \/ CloseChild(e)

Next ==
    \/ \E e \in Executors :
        \/ ExecNext(e) \/ Renew(e) \/ Fault(e) \/ Crash(e)
        \/ \E k \in Keys : Start(e, k)
        \/ \E sk \in StoreKeys : Claim(e, sk)
    \/ Tick
    \/ \E k \in Keys : Admit(k) \/ Terminate(k) \/ Prune(k) \/ SuspendInst(k) \/ ResumeInst(k)

Fairness ==
    /\ \A e \in Executors : WF_vars(ExecNext(e))
    /\ \A e \in Executors, sk \in StoreKeys : WF_vars(Claim(e, sk))
    /\ WF_vars(Tick)

Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ Fairness
\* Executors are interchangeable; safety arms check one representative per permutation.
ExecutorSymmetry == Permutations(Executors)

\* ---------------------------------------------------------------------------
\* Safety
\* ---------------------------------------------------------------------------
PCs == {"idle", "starting", "claimed", "run", "invoke", "ok", "fail", "pre_sched",
        "pre_attempt", "ensure1", "ensure2", "release", "child1", "child2", "wakeparent", "closechild"}

TypeOK ==
    /\ now \in 0..MaxTime
    /\ faults \in 0..MaxFaults
    /\ pc \in [Executors -> PCs]
    /\ \A sk \in StoreKeys :
        /\ index[sk].st \in {"none", "active", "suspended", "terminal"}
        /\ index[sk].own \in Executors \cup {None}
        /\ index[sk].tok \in 0..MaxTok
        /\ index[sk].nw \in 0..Inf
        /\ pruned[sk] \in 0..Len(inbox[sk])
        /\ \A s \in Steps : effects[sk][s] \in Nat

OpsOf(o) ==
    CASE o = "act"    -> {"sched", "attempt", "done", "attfail", "actfail"}
      [] o = "timer"  -> {"timer", "fired"}
      [] o = "signal" -> {"awaited", "sig"}
      [] o = "can"    -> {"can"}
      [] o = "child"  -> {"childsched", "childdone"}

\* S-J, stated as a grammar that is independent of the executor's decision function: one
\* opening record, steps in body order, each step's records in their legal order, no step
\* finished twice, at most one terminal record and it is last.
WellFormed(J, B) ==
    Len(J) = 0 \/
    /\ J[1].op \in {"started", "terminated"}
    /\ J[1].op = "terminated" => Len(J) = 1
    /\ \A i \in 2..Len(J) : J[i].op # "started"
    /\ \A i \in 1..Len(J) : J[i].op \in TermOps => i = Len(J)
    /\ \A i \in 1..Len(J) : J[i].s > 0 => J[i].s <= Len(B) /\ J[i].op \in OpsOf(B[J[i].s])
    /\ \A i, j \in 1..Len(J) : (i < j /\ J[i].s > 0 /\ J[j].s > 0) => J[i].s <= J[j].s
    /\ \A i \in 1..Len(J) : J[i].s > 1 =>
           \E h \in 1..(i - 1) : J[h].s = J[i].s - 1 /\ J[h].op \in FinishOps
    /\ \A s \in 1..Len(B) : \A o \in {"sched", "timer", "awaited", "done", "fired", "sig", "actfail", "can", "childsched", "childdone"} :
           Cnt(J, o, s) <= 1
    /\ \A i \in 1..Len(J) : J[i].op = "childdone" => \E h \in 1..(i - 1) : J[h].op = "childsched" /\ J[h].s = J[i].s
    /\ \A i \in 1..Len(J) : J[i].op = "resumed" => i > 1 /\ J[i - 1].op = "susp"
    /\ \A i \in 1..Len(J) : J[i].op = "susp" => i > 1
    /\ \A i \in 1..Len(J) : J[i].op \in {"attempt", "done", "attfail", "actfail"} =>
           \E h \in 1..(i - 1) : J[h].op = "sched" /\ J[h].s = J[i].s
    /\ \A i \in 1..Len(J) : J[i].op = "fired" => \E h \in 1..(i - 1) : J[h].op = "timer" /\ J[h].s = J[i].s
    /\ \A i \in 1..Len(J) : J[i].op = "sig" => \E h \in 1..(i - 1) : J[h].op = "awaited" /\ J[h].s = J[i].s
    /\ \A i, j \in 1..Len(J) : (i < j /\ J[i].s > 0 /\ J[i].s = J[j].s) => J[i].op \notin FinishOps \cup {"actfail"}
    /\ \A i \in 1..Len(J) : J[i].op = "completed" =>
           \A s \in 1..Len(B) : \E h \in 1..(i - 1) : J[h].s = s /\ J[h].op \in FinishOps
    /\ \A i \in 1..Len(J) : J[i].op = "failed" => \E h \in 1..(i - 1) : J[h].op = "actfail"

JournalWellFormed == \A sk \in StoreKeys : WellFormed(journal[sk], BodyFor(sk))

\* S-E: the effects of a step are at most the claims journaled for it.
EffectsBounded ==
    \A sk \in StoreKeys : \A s \in Steps :
        effects[sk][s] <= Cnt(journal[sk], "sched", s) + Cnt(journal[sk], "attempt", s)

\* S-T: no two episodes hold one token for one entry (and, as an action property, tokens never go back).
TokenUnique ==
    \A e1, e2 \in Executors :
        (e1 # e2 /\ pc[e1] # "idle" /\ pc[e2] # "idle" /\ HK(e1) = HK(e2)) => held[e1].tok # held[e2].tok
TokenMonotone == [][\A sk \in StoreKeys : index'[sk].tok >= index[sk].tok]_vars

\* S-X: every record in a journal, including a consumed signal, belongs to one tenant.
TenantIsolation ==
    \A sk \in StoreKeys : \A i, j \in 1..Len(journal[sk]) : journal[sk][i].t = journal[sk][j].t

\* The instant from which the instance can next progress, in STORE time (a writer's stamp is
\* within Skew of it). Inf: it waits for a signal that has not been admitted.
Earliest(sk) ==
    LET J == journal[sk]
        B == BodyFor(sk)
        s == Cur(J, B)
    IN IF Suspended(J) THEN Inf
       ELSE IF IsTerminal(J) \/ ActFailed(J) \/ s > Len(B) THEN now
       ELSE CASE B[s] = "act" ->
                    IF Has(J, "sched", s) /\ LastFor(J, s).op = "attfail" THEN LastFor(J, s).g ELSE now
              [] B[s] = "timer" -> IF Has(J, "timer", s) THEN Find(J, "timer", s).g ELSE now
              [] B[s] = "signal" ->
                    IF Has(J, "awaited", s) /\ Len(inbox[sk]) <= Consumed(J) THEN Inf ELSE now
              [] B[s] = "can" -> now
              [] B[s] = "child" ->
                    IF Has(J, "childsched", s) /\ Len(journal[CK(sk)]) > 0 /\ index[CK(sk)].st # "none"
                       /\ ~IsTerminal(journal[CK(sk)])
                    THEN Inf ELSE now

LiveLease(sk) == index[sk].own # None /\ index[sk].lu > now

\* A successor journal written before its entry is covered by its predecessor's entry, which
\* stays active until the successor's entry exists.
CoveredByPredecessor(sk) ==
    /\ sk[2] = Succ
    /\ LET p == <<sk[1], "i1">> IN
        /\ IsTerminal(journal[p]) /\ journal[p][Len(journal[p])].op = "can"
        /\ index[p].st = "active"

\* I1 with its skew bound: every unsettled journal has an entry that is claimable no later than
\* e after the instance can progress, or AT ONCE when that instant is already past -- or an
\* unexpired lease is responsible for it. The "or at once" is not a weakening: nextWake only
\* changes at a release, a wake or a claim, each of which happens at `now`, so a write that
\* deferred an overdue instance is caught in the state it was written.
\* (The spec's first statement, nextWake <= earliest + e, was violated by every engine-error
\* release of an overdue instance, which writes nextWake = now; the checker found that.)
\* A child journal written before its entry is covered by its parent, whose next episode creates the entry.
CoveredByParent(sk) ==
    /\ IsChild(sk)
    /\ index[sk].st = "none"
    /\ index[PK(sk)].st = "active"

\* A parent whose child has ended is covered while the child's entry is still active: the child's next
\* episode wakes the parent before the child's terminal release. (The parent may already have journaled
\* the outcome, by a superseded episode whose release is refused; the child's wake is what makes it due.)
CoveredByChild(sk) ==
    /\ BodyName = "ch" /\ sk[2] = "i1"
    /\ Has(journal[sk], "childsched", 1)
    /\ IsTerminal(journal[CK(sk)])
    /\ index[CK(sk)].st = "active"

I1e ==
    \A sk \in StoreKeys :
        (Len(journal[sk]) > 0 /\ ~Settled(sk)) =>
            \/ CoveredByPredecessor(sk)
            \/ CoveredByParent(sk)
            \/ CoveredByChild(sk)
            \/ /\ index[sk].st = "suspended" /\ Suspended(journal[sk])
            \/ /\ index[sk].st = "active"
               /\ LiveLease(sk) \/ index[sk].nw <= Max(Earliest(sk) + Skew, now)

\* An old entry is never terminal before its successor exists, journal and entry.
SuccessorExists ==
    \A sk \in StoreKeys :
        (index[sk].st = "terminal" /\ IsTerminal(journal[sk]) /\ journal[sk][Len(journal[sk])].op = "can")
            => Len(journal[SuccKey(sk)]) > 0 /\ index[SuccKey(sk)].st # "none"

\* A retry never starts before its backoff has elapsed in store time (less the skew).
BackoffRespected ==
    \A sk \in StoreKeys : \A i, j \in 1..Len(journal[sk]) :
        (i < j /\ journal[sk][i].op = "attfail" /\ journal[sk][j].op = "attempt" /\ journal[sk][j].s = journal[sk][i].s)
            => journal[sk][j].at + Skew >= journal[sk][i].at + Backoff

\* Only business outcomes terminate: WorkflowFailed follows a terminal ActivityFailed.
NoEngineErrorTerminal ==
    \A sk \in StoreKeys : \A i \in 1..Len(journal[sk]) :
        journal[sk][i].op = "failed" =>
            \E h \in 1..(i - 1) : journal[sk][h].op = "actfail"
                /\ \A m \in (h + 1)..(i - 1) : journal[sk][m].op \in {"susp", "resumed"}

\* Suspension: no step record is appended between a suspension and the resumption that follows it.
NoProgressWhileSuspended ==
    \A sk \in StoreKeys : \A i, j \in 1..Len(journal[sk]) :
        (i < j /\ journal[sk][i].op = "susp" /\ journal[sk][j].s > 0)
            => \E h \in (i + 1)..(j - 1) : journal[sk][h].op = "resumed"

\* The pump never claims a suspended entry: one that is suspended is held by nobody.
SuspendedNeverClaimed ==
    \A sk \in StoreKeys : index[sk].st = "suspended" => index[sk].own = None

\* Parent-close policy: a parent whose entry is terminal leaves no open child running.
ParentCloseHolds ==
    \A sk \in StoreKeys :
        (sk[2] = "i1" /\ index[sk].st = "terminal" /\ OpenChild(journal[sk]))
            => IsTerminal(journal[CK(sk)])

\* Not one of the spec's invariants: what the conditional release protects. Two episodes never
\* both hold a lease the store clock says is unexpired.
LeaseExclusive ==
    \A e1, e2 \in Executors :
        (e1 # e2 /\ pc[e1] # "idle" /\ pc[e2] # "idle" /\ HK(e1) = HK(e2))
            => ~(held[e1].lu > now /\ held[e2].lu > now)

\* ---------------------------------------------------------------------------
\* Liveness (under FairSpec). The model is finite, so "eventually not due" is "never stuck due".
\* ---------------------------------------------------------------------------
WakeDue(sk) ==
    /\ Len(journal[sk]) > 0
    /\ ~Settled(sk)
    /\ ~Suspended(journal[sk])
    /\ LET J == journal[sk]
           B == BodyFor(sk)
           s == Cur(J, B)
       IN IF IsTerminal(J) \/ ActFailed(J) \/ s > Len(B) THEN TRUE
          ELSE CASE B[s] = "act" ->
                       ~(Has(J, "sched", s) /\ LastFor(J, s).op = "attfail" /\ LastFor(J, s).v > now)
                 [] B[s] = "timer" -> ~(Has(J, "timer", s) /\ Find(J, "timer", s).v > now)
                 [] B[s] = "signal" -> ~(Has(J, "awaited", s) /\ Len(inbox[sk]) <= Consumed(J))
                 [] B[s] = "can" -> TRUE
                 [] B[s] = "child" ->
                       ~(Has(J, "childsched", s) /\ Len(journal[CK(sk)]) > 0 /\ index[CK(sk)].st # "none"
                         /\ ~IsTerminal(journal[CK(sk)]))

SignalWaiting(sk) ==
    LET J == journal[sk] B == BodyFor(sk) s == Cur(J, B) IN
        /\ ~IsTerminal(J) /\ Len(J) > 0 /\ s <= Len(B) /\ B[s] = "signal"
        /\ Len(inbox[sk]) > Consumed(J)

StaleClaim(sk) ==
    /\ index[sk].own # None
    /\ ~\E e \in Executors : pc[e] # "idle" /\ HK(e) = sk /\ held[e].tok = index[sk].tok

LW == \A sk \in StoreKeys : []<>(~WakeDue(sk))
LS == \A sk \in StoreKeys : []<>(~SignalWaiting(sk))
LC == \A sk \in StoreKeys : []<>(~StaleClaim(sk))
================================================================================
