----------------------- MODULE SagaTimeoutScopePruning -----------------------
EXTENDS Integers, FiniteSets, TLC

CONSTANTS Ids,       \* timer identities; each is issued by at most one Schedule intent (fresh GUIDs)
          MaxSeq,    \* bound on journals (batches) for the one incarnation
          MaxRev,    \* bound on receiver revisions, to keep the space finite
          Mode       \* "shipped" | "noPrune" | "pruneRetired" | "pruneOnWrite" | "noConsume" | "pruneConsumedMark"

(*
SCOPE:

WHAT IS MODELLED. One saga scope's timer-recovery receiver as the scope-document engine
keeps it, within ONE state incarnation: the receiver revision, the applied batch sequence,
the observed revision of the last applied batch, the per-timer Known authority (batch,
created revision, cancelled flag), the per-timer cancellation fences and the scope-wide
CancelAll fence, the pending timer rows, and the prune watermark (the highest batch from
which a dominated Known entry was removed). The saga creates one journal per batch,
observing the receiver only AFTER the previous batch has been applied (the coordinator
recovers a pending journal and then pairs again before capturing new intents, and a save
cannot replace an unresolved journal), so every journal is created after its predecessor
was applied. Journals may be replayed any number of times. Public cancel, public cancel-all
and successful retirement interleave arbitrarily.

A timer's HANDLER runs (Deliver) only while the receiver reports its delivery current, and
the coordinator commits the handler's state together with a consumed mark: a Cancel intent
for the delivered timer, in the journal that save produces. A redelivery recovers any
pending journal first (so the consumed mark has applied) before it is validated. Retirement
of the row (the delivery service accepting the dispatch) may happen before or after the
handler runs, which is the queue-acceptance case.

THE PROPERTY. Pruning is invisible. For every timer a batch scheduled, the receiver's
delivery-current answer on the PRUNED document equals the answer the never-pruned receiver
(the ghost history) gives: a cancelled timer is never reported current (no resurrection), a
retired-but-still-queued timer is never reported obsolete (queue acceptance is not
cancellation), and an issued timer whose batch is not applied yet still throws rather than
reading as obsolete. No Schedule intent is admitted that the never-pruned receiver would have
cancelled, and the floor refusal never wedges a journal the saga can produce. Every timer's
handler runs at most once, however often it is redelivered, and once its consumed mark has
applied its authority is pruned (InvBounded).

Correspondence to the implementation seam:
  src/Excalibur/Excalibur.Saga/Storage/Durable/SagaTimeoutScopeEngine.cs
    Apply              -> Apply (floor refusal, schedule/cancel branches, then Prune)
    PrunableKnown /
    PrunableCancel     -> Prune
    AnswerOver         -> IsDeliveryCurrent
    PublicCancel(All)  -> Cancel
    Retire             -> Retire

ABSTRACTED AWAY, and therefore NOT established here:
  - Incarnation rotation, the retired fence token and the retired incarnation. A journal
    presenting a fence the receiver no longer retains is refused, not applied, so pruning a
    token cannot admit work; but the model has one incarnation and proves nothing about it.
  - A delivery identity this receiver never issued (another receiver's, or fabricated). The
    model asks only about identities its own batches issued.
  - CancelAll as a journal intent (it is modelled as the public call only).
  - Claims, leases, holds. Retire stands for a successful delivery; a held or claimed timer
    keeps its row, which is the only thing the prune rule reads about it.
  - Multi-intent batches. Each journal carries one intent; the consumed mark is modelled as its
    own batch, where the code appends it to the batch the handler's save produces.
  - Two processes handling one delivery at the same moment. The state save is a compare-and-set,
    so one commit lands; a handler that ran in the losing process is not counted by runs.
  - The saga's own dedup set (keyed by delivery message id). The model proves the consumed mark
    alone stops a rerun, which is what holds once a dedup entry has been evicted.
  - The public Schedule refusal of a tracked identity. A pruned identity is no longer refused
    by raw public Schedule; that is a documented consequence, not modelled.

THE MODE SWITCHES ARE MUST-FAIL ARMS, NOT DESCRIPTIONS OF THE CODE:
  noPrune       nothing is pruned          -> InvBounded is violated (non-vacuity of the bound)
  pruneRetired  a Known entry is pruned once its row is gone, whether or not it is still
                current                    -> InvNoLostTimer is violated
  pruneOnWrite  a cancellation is pruned on the public-cancel write that records it, while a
                retained Known entry still depends on it
                                           -> InvNoResurrection is violated
  noConsume     the coordinator commits the handler without a consumed mark
                                           -> InvRunsOnce is violated (a redelivery runs again)
  pruneConsumedMark  the consumed mark is pruned in the apply that records it, before the Known
                entry it consumes, so the entry survives undominated
                                           -> InvNoResurrection is violated: the redelivery is
                                              reported current, and the next step runs it again
*)

VARIABLES rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, journals, created, nextObs,
          issued, prunedThrough, hCancel, hCancelAll, hKnown, diverged, wedged, runs

vars == <<rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, journals, created, nextObs,
          issued, prunedThrough, hCancel, hCancelAll, hKnown, diverged, wedged, runs>>

Absent == [present |-> FALSE, seq |-> 0, created |-> -1, cancelled |-> FALSE]
KnownRec == [present : BOOLEAN, seq : 0..MaxSeq, created : -1..MaxRev, cancelled : BOOLEAN]
Max(a, b) == IF a > b THEN a ELSE b

TypeOK ==
    /\ rev \in 0..MaxRev /\ seq \in 0..MaxSeq /\ obs \in 0..MaxRev /\ applyRev \in 0..MaxRev
    /\ cancel \in [Ids -> -1..MaxRev] /\ hCancel \in [Ids -> -1..MaxRev]
    /\ cancelAll \in -1..MaxRev /\ hCancelAll \in -1..MaxRev
    /\ known \in [Ids -> KnownRec] /\ hKnown \in [Ids -> KnownRec]
    /\ rowRev \in [Ids -> -1..MaxRev]
    /\ created \in 0..MaxSeq /\ nextObs \in -1..MaxRev
    /\ issued \in [Ids -> 0..MaxSeq] /\ prunedThrough \in 0..MaxSeq
    /\ diverged \in BOOLEAN /\ wedged \in BOOLEAN
    /\ runs \in [Ids -> 0..2]

Init ==
    /\ rev = 0 /\ seq = 0 /\ obs = 0 /\ applyRev = 0
    /\ cancel = [i \in Ids |-> -1] /\ hCancel = [i \in Ids |-> -1]
    /\ cancelAll = -1 /\ hCancelAll = -1
    /\ known = [i \in Ids |-> Absent] /\ hKnown = [i \in Ids |-> Absent]
    /\ rowRev = [i \in Ids |-> -1]
    /\ journals = {} /\ created = 0 /\ nextObs = -1
    /\ issued = [i \in Ids |-> 0] /\ prunedThrough = 0 /\ diverged = FALSE /\ wedged = FALSE
    /\ runs = [i \in Ids |-> 0]

\* The engine's delivery-current answer over a document, for the delivery the issuing batch's
\* claim would carry. An absent entry answers "false" only inside the recorded prune watermark
\* (a batch from which a dominated entry was removed), and "throw" otherwise.
AnswerOver(k, c, ca, pt, i) ==
    IF ~k[i].present
    THEN IF issued[i] # 0 /\ issued[i] <= pt THEN "false" ELSE "throw"
    ELSE IF k[i].seq = issued[i] /\ ~k[i].cancelled /\ k[i].created > Max(c[i], ca) THEN "true" ELSE "false"

Answer(i) == AnswerOver(known, cancel, cancelAll, prunedThrough, i)
TrueAnswer(i) == AnswerOver(hKnown, hCancel, hCancelAll, 0, i)

\* The saga observes the receiver after its previous batch was applied (recover, then pair again).
Observe ==
    /\ created = seq
    /\ nextObs' = rev
    /\ UNCHANGED <<rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, journals, created,
                   issued, prunedThrough, hCancel, hCancelAll, hKnown, diverged, wedged, runs>>

Create(act, i) ==
    /\ created = seq /\ nextObs >= 0 /\ created < MaxSeq
    /\ IF act = "S" THEN issued[i] = 0 /\ issued' = [issued EXCEPT ![i] = created + 1]
                    ELSE issued[i] # 0 /\ UNCHANGED issued
    /\ journals' = journals \cup {[seq |-> created + 1, obs |-> nextObs, act |-> act, id |-> i]}
    /\ created' = created + 1
    /\ nextObs' = -1
    /\ UNCHANGED <<rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, prunedThrough,
                   hCancel, hCancelAll, hKnown, diverged, wedged, runs>>

\* Prune, applied at the end of an applied batch against the post-apply document.
PrunableKnown(k, c, ca, rows, i, s) ==
    /\ k[i].present /\ rows[i] < 0 /\ k[i].seq < s
    /\ IF Mode = "pruneRetired" THEN TRUE ELSE (k[i].cancelled \/ k[i].created <= Max(c[i], ca))

PrunableCancel(k, c, i, floor) ==
    /\ c[i] >= 0 /\ c[i] < floor
    /\ (~k[i].present \/ k[i].created > c[i])

Apply(j) ==
    /\ j \in journals /\ j.seq = seq + 1 /\ rev < MaxRev
    /\ LET R == rev + 1
           i == j.id
           blocked  == j.obs <= Max(cancel[i], cancelAll)
           hBlocked == j.obs <= Max(hCancel[i], hCancelAll)
           removes  == rowRev[i] >= 0 /\ rowRev[i] <= j.obs
           k1 == IF j.act = "S"
                 THEN [known EXCEPT ![i] = [present |-> TRUE, seq |-> j.seq, created |-> R, cancelled |-> blocked]]
                 ELSE known
           hk == IF j.act = "S"
                 THEN [hKnown EXCEPT ![i] = [present |-> TRUE, seq |-> j.seq, created |-> R, cancelled |-> hBlocked]]
                 ELSE hKnown
           c1 == IF j.act = "C" THEN [cancel EXCEPT ![i] = Max(cancel[i], j.obs)] ELSE cancel
           hc == IF j.act = "C" THEN [hCancel EXCEPT ![i] = Max(hCancel[i], j.obs)] ELSE hCancel
           r1 == IF j.act = "S"
                 THEN (IF blocked THEN rowRev ELSE [rowRev EXCEPT ![i] = R])
                 ELSE (IF removes THEN [rowRev EXCEPT ![i] = -1] ELSE rowRev)
           \* the must-fail order: drop the cancellation this very batch recorded BEFORE judging Known
           c0 == IF Mode = "pruneConsumedMark"
                 THEN [x \in Ids |-> IF c1[x] >= 0 /\ c1[x] <= j.obs THEN -1 ELSE c1[x]]
                 ELSE c1
           k2 == IF Mode = "noPrune" THEN k1
                 ELSE [x \in Ids |-> IF PrunableKnown(k1, c0, cancelAll, r1, x, j.seq) THEN Absent ELSE k1[x]]
           cut == {x \in Ids : k1[x].present /\ ~k2[x].present}
           c2 == IF Mode = "noPrune" THEN c1
                 ELSE [x \in Ids |-> IF PrunableCancel(k2, c0, x, j.obs) THEN -1 ELSE c0[x]]
           pt == IF cut = {} THEN prunedThrough
                 ELSE Max(prunedThrough, CHOOSE m \in {k1[x].seq : x \in cut} : \A y \in cut : k1[y].seq <= m)
       IN  \* The floor refusal: a journal that observed the receiver before the batch it follows
           \* is refused (throws). In-protocol it never fires; if it did, that journal is wedged.
           IF j.obs < obs
           THEN /\ wedged' = TRUE
                /\ UNCHANGED <<rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, journals, created,
                               nextObs, issued, prunedThrough, hCancel, hCancelAll, hKnown, diverged, runs>>
           \* A Schedule over a retained identity or a live row is refused (throws): no change.
           ELSE IF j.act = "S" /\ (known[i].present \/ rowRev[i] >= 0)
           THEN UNCHANGED vars
           ELSE /\ rev' = R /\ seq' = j.seq /\ obs' = j.obs /\ applyRev' = R
                /\ known' = k2 /\ cancel' = c2 /\ rowRev' = r1
                /\ hKnown' = hk /\ hCancel' = hc
                /\ prunedThrough' = pt
                /\ diverged' = (diverged \/ (j.act = "S" /\ blocked # hBlocked))
                /\ UNCHANGED <<journals, created, nextObs, issued, cancelAll, hCancelAll, wedged, runs>>

PublicCancel(i) ==
    /\ issued[i] # 0 /\ rev < MaxRev
    /\ LET c1 == [cancel EXCEPT ![i] = Max(cancel[i], rev)]
       IN  cancel' = IF Mode = "pruneOnWrite"
                     THEN [x \in Ids |-> IF c1[x] >= 0 /\ c1[x] < rev + 1 THEN -1 ELSE c1[x]]
                     ELSE c1
    /\ hCancel' = [hCancel EXCEPT ![i] = Max(hCancel[i], rev)]
    /\ rev' = rev + 1
    /\ rowRev' = [rowRev EXCEPT ![i] = -1]
    /\ UNCHANGED <<seq, obs, applyRev, cancelAll, known, journals, created, nextObs, issued, prunedThrough,
                   hCancelAll, hKnown, diverged, wedged, runs>>

PublicCancelAll ==
    /\ rev < MaxRev
    /\ cancelAll' = Max(cancelAll, rev) /\ hCancelAll' = Max(hCancelAll, rev)
    /\ rev' = rev + 1
    /\ rowRev' = [x \in Ids |-> -1]
    /\ UNCHANGED <<seq, obs, applyRev, cancel, known, journals, created, nextObs, issued, prunedThrough,
                   hCancel, hKnown, diverged, wedged, runs>>

Retire(i) ==
    /\ rowRev[i] >= 0
    /\ rowRev' = [rowRev EXCEPT ![i] = -1]
    /\ UNCHANGED <<rev, seq, obs, applyRev, cancel, cancelAll, known, journals, created, nextObs, issued,
                   prunedThrough, hCancel, hCancelAll, hKnown, diverged, wedged, runs>>

\* The handler of a delivered timer runs, admitted only while the receiver reports the delivery
\* current, after any pending journal has applied. Its state commits together with the consumed
\* mark: a Cancel intent for the timer, in a journal that observed the receiver after recovery.
Deliver(i) ==
    /\ hKnown[i].present /\ Answer(i) = "true" /\ runs[i] < 2
    /\ created = seq /\ created < MaxSeq
    /\ runs' = [runs EXCEPT ![i] = runs[i] + 1]
    /\ IF Mode = "noConsume"
       THEN UNCHANGED <<journals, created, nextObs>>
       ELSE /\ journals' = journals \cup {[seq |-> created + 1, obs |-> rev, act |-> "C", id |-> i]}
            /\ created' = created + 1
            /\ nextObs' = -1
    /\ UNCHANGED <<rev, seq, obs, applyRev, cancel, cancelAll, known, rowRev, issued, prunedThrough,
                   hCancel, hCancelAll, hKnown, diverged, wedged>>

Next ==
    \/ Observe
    \/ \E act \in {"S", "C"}, i \in Ids : Create(act, i)
    \/ \E j \in journals : Apply(j)
    \/ \E i \in Ids : PublicCancel(i) \/ Retire(i) \/ Deliver(i)
    \/ PublicCancelAll

Spec == Init /\ [][Next]_vars

\* A cancelled timer is never reported current, and no cancelled Schedule is admitted.
InvNoResurrection ==
    /\ ~diverged
    /\ \A i \in Ids : hKnown[i].present /\ TrueAnswer(i) = "false" => Answer(i) # "true"

\* A timer the never-pruned receiver still reports current (pending, or retired into a queue
\* and not yet handled) is reported current on the pruned document too.
InvNoLostTimer ==
    \A i \in Ids : hKnown[i].present /\ TrueAnswer(i) = "true" => Answer(i) = "true"

\* Where the never-pruned receiver has no authority for an issued timer (its batch is not yet
\* applied), the pruned one throws too: pruning never turns "unknown" into "obsolete".
InvHonestUnknown ==
    \A i \in Ids : issued[i] # 0 /\ ~hKnown[i].present => Answer(i) = "throw"

\* Every journal the saga can produce is admissible: the floor refusal never wedges one.
NoWedge == ~wedged

\* A timer's handler runs at most once, however often the timer is redelivered.
InvRunsOnce == \A i \in Ids : runs[i] <= 1

\* REACHABILITY CONTROLS, false by design: the shipped arm is non-vacuous only if a handler
\* runs and if a handled timer's authority is actually pruned. Each must be VIOLATED.
NeverHandled == \A i \in Ids : runs[i] = 0
NeverConsumedPruned == \A i \in Ids : ~(runs[i] >= 1 /\ hKnown[i].present /\ ~known[i].present)

\* A handled timer whose consumed mark has applied keeps no authority: only its row, its own
\* batch still being current, or a consumed mark still pending can retain the entry.
InvConsumedPruned ==
    \A i \in Ids : known[i].present /\ runs[i] >= 1 =>
        \/ rowRev[i] >= 0 \/ known[i].seq = seq \/ created > seq

\* The bound: after the last applied batch, a Known entry is retained only if it has a row,
\* belongs to the current batch, is still current, or was falsified after that batch; and a
\* cancellation below the floor is retained only while a retained entry depends on it.
InvBounded ==
    /\ \A i \in Ids : known[i].present =>
          \/ rowRev[i] >= 0 \/ known[i].seq = seq \/ TrueAnswer(i) = "true"
          \/ Max(cancel[i], cancelAll) >= applyRev
    /\ \A i \in Ids : cancel[i] >= 0 /\ cancel[i] < obs =>
          known[i].present /\ known[i].created <= cancel[i]
=============================================================================
