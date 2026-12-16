-------------------- MODULE OutboxAppendStageReconcile --------------------
EXTENDS TLC, Naturals, FiniteSets

CONSTANTS Reconcile,        \* TRUE: a sweeper reconciles unstaged events from the event store
          SweeperUsesFreshDeadline
            \* TRUE: the sweeper's admission deadline comes from ITS OWN clock, so it is always
            \* admissible. FALSE: it derives the deadline from the event, which can already be
            \* expired by the time the sweeper runs -- see the arms below.

(*
SCOPE: read this before citing any result from this model.

WHAT IS MODELLED. One aggregate save carrying one integration event, over two
DURABLE stores that share no atomic unit: an event store and an outbox. The
repository appends, then stages. Between those two writes the process may die.
A cleanup may advance an expiry floor and delete a receipt. A sweeper may then
reconcile by attempting the submission again.

THE PROPERTY IS LIVENESS, AND THAT IS WHY FAIRNESS IS DECLARED. The question
this seam poses is not "can a bad state be constructed" but "does the owed
message ever get staged". Spec therefore carries WF_vars on RepoStage and on
Sweep. Without a fairness conjunct, stuttering forever is an admitted behaviour
and no temporal property can be refuted -- a model with no fairness answers a
liveness question vacuously, whatever its exit code says.

WHAT IS ABSTRACTED AWAY. One event, one stream, one tenant. No transports, no
delivery, no broker publication, no ordering, no concurrent savers, no partial
batch. The repository's in-memory pending-stage breadcrumb is NOT modelled: it
cannot survive the crash this model is about, which is exactly why it cannot
carry the obligation. Clock movement is bounded to three ticks and the window is
two, so expiry is reachable inside the bound; neither number means anything else.

SUBMISSION IDENTITY. Modelled as the admission deadline value, because that is
what the shipped store compares for equality beside the digest. The MESSAGE ID is
NOT modelled as varying: it is the event id in the shipped code, so it is stable
across attempts by construction, which is what makes a retry recognisable at all.

THE SEAM THIS CLAIMS TO CORRESPOND TO.
  src/Excalibur/Excalibur.EventSourcing/Implementation/EventSourcedRepository.cs
    SaveAsync -- append then stage, with no durable record between them
    StageIntegrationEventsAsync
  src/Excalibur/Excalibur.Outbox.SqlServer/SqlServerOutboxStore.OrdinaryPreparation.cs
    the receipt comparison, the AdmissionExpired refusal, and the floor cleanup
  src/Excalibur/Excalibur.EventSourcing/Queries/IGlobalStreamQuery.cs
    ReadAllAsync(fromPosition, ...) -- how a sweeper would enumerate candidates

WHAT A PASS DOES NOT MEAN. Reconcile = TRUE models the sweeper that SHIPS as
OutboxReconciliationService, opt-in through AddOutboxReconciliation(). _O_NoSweeper
is the shape of a host that does not opt in, which is the default.

  CORRECTED 2026-12-09. This paragraph read "a sweeper that DOES NOT EXIST in the
  shipped system. The holding arm describes a DESIGN. _O_NoSweeper is the shipped
  shape." All three sentences were true when written and are now false: the service,
  its registration and this model are all committed. The same stale wording was on
  two arm labels in check-models.sh and is corrected there. A green arm labelled
  "not shipped" is how a closed design gets re-derived as an open blocker, and it
  did exactly that to an architect reading this file.

THE SCOPE GAP THAT MATTERS MOST, ADDED 2026-12-09 AFTER A LIVENESS DEFECT WAS FOUND
BY REVIEW THAT THIS MODEL CANNOT REPRESENT. Do not cite EventuallyStaged as
evidence about the state described here; it is outside the modelled state space for
two independent reasons, each verified by case analysis over every action in Next.

  1. THE SWEEPER ONLY EVER RUNS WHERE NO ROW EXISTS. Sweep requires phase = "dead".
     Exactly three actions assign phase -- Append ("appended"), RepoStage ("done"),
     Crash ("dead") -- and the other three leave it UNCHANGED. Nothing transitions
     "done" to "dead". So once RepoStage succeeds, Sweep is unreachable forever, and
     the ordering "repository stages, cleanup later deletes the receipt, THEN the
     sweeper runs" is not a behaviour of this spec.
  2. THERE IS NO PRIMARY KEY. Stage(d) adds d to a set. A second accepted submission
     for the same message would union into `staged`; nothing models the shipped
     table's primary key on the message id, so there is no transition representing
     "a row already exists, the insert is refused, the outcome is Unknown".

  WHAT THAT HIDES, in the shipped system: receipt cleanup is expiry-driven, while a
  row is purged only once it is sent, so an UNSENT ROW OUTLIVES ITS OWN RECEIPT. The
  sweeper then meets a durable row with no witness, its insert hits the primary key,
  and the outcome is Unknown -- a refusal, so the walk halts and the checkpoint never
  advances past that event, blocking every later one. Single tenant, framework-minted
  id, default configuration. EventuallyStaged passes without seeing any of it.

  TO CLOSE THE GAP this spec needs a reachable post-stage sweep and a uniqueness
  constraint on the message identity, so that a refused insert is representable.
  Until then the holding arm establishes the design's three properties on the CRASH
  path only, which is what it was written for and is less than it reads as.

CORRECTION, recorded because the superseded version of this file was committed and
pushed. Its safety invariant read

    Recoverable      == Reconcile /\ DeadlineFromEvent
    InvNoSilentLoss  == (appended # {} /\ staged = {}) => Recoverable

and BOTH operands of Recoverable are CONSTANTS. So in the holding arm the
implication was `X => TRUE`, a tautology that holds for any behaviour including
one that stages nothing; and in both refuting arms it was `X => FALSE`, violated
at the instant of the append, before any staging was attempted. The arms returned
the exit codes they were expected to return and established NOTHING. That is the
"an artifact that cannot fail does not discharge its rung" defect, in the one
artifact whose whole purpose is to be falsifiable.

The second correction is an INVERSION. The superseded file modelled a sweeper
reading its own clock as the hazard. It is the opposite: the receipt and the
message row are inserted in ONE conditional write, so a receipt existing means
the message was accepted -- which makes Staged, AlreadyStaged AND Conflict all
mean "accepted" from a sweeper's seat. A sweeper reading its own clock is
therefore always admissible. The real hazard is a sweeper deriving the deadline
from the EVENT, because by the time it runs that deadline can already be expired,
and an expired submission is refused forever.
*)

Evt == "e1"
Window == 2
MaxClock == 3
OccurredAt == 0

\* What a given attempt presents as its admission deadline.
RepoDeadline(now) == now + Window
SweeperDeadline(now) == IF SweeperUsesFreshDeadline THEN now + Window ELSE OccurredAt + Window

VARIABLES appended,   \* the event store: {} or {Evt}
          staged,     \* outbox message rows, as the set of deadlines admitted
          receipts,   \* live receipts, as a set of deadlines
          floor,      \* expiry floor; cleanup only ever advances it
          clock,
          phase,      \* "start" | "appended" | "done" | "dead"
          swept       \* the sweeper's DURABLE checkpoint has passed this event

vars == <<appended, staged, receipts, floor, clock, phase, swept>>

Init ==
    /\ appended = {} /\ staged = {} /\ receipts = {}
    /\ floor = 0 /\ clock = 0 /\ phase = "start" /\ swept = FALSE

\* The shipped store contract as one conditional write. A receipt bearing THIS deadline is the
\* same submission (idempotent, no new row). A receipt bearing a DIFFERENT one is a conflict --
\* which means some submission for this message was already accepted, so the row is already
\* there and nothing is owed. Absent a receipt, the insert is admitted only while the deadline
\* has not passed the clock and the floor has not passed the deadline.
Stage(d) ==
    IF receipts # {}
        THEN UNCHANGED <<staged, receipts>>              \* AlreadyStaged or Conflict: accepted
        ELSE IF d > clock /\ floor < d
            THEN /\ staged' = staged \cup {d}
                 /\ receipts' = receipts \cup {d}
            ELSE UNCHANGED <<staged, receipts>>          \* AdmissionExpired: refused

Append ==
    /\ phase = "start"
    /\ appended' = {Evt}
    /\ phase' = "appended"
    /\ UNCHANGED <<staged, receipts, floor, clock, swept>>

RepoStage ==
    /\ phase = "appended"
    /\ Stage(RepoDeadline(clock))
    /\ phase' = "done"
    /\ UNCHANGED <<appended, floor, clock, swept>>

\* The fault this seam is about: the process dies after the append, before the stage.
Crash ==
    /\ phase = "appended"
    /\ phase' = "dead"
    /\ UNCHANGED <<appended, staged, receipts, floor, clock, swept>>

Tick ==
    /\ clock < MaxClock
    /\ clock' = clock + 1
    /\ UNCHANGED <<appended, staged, receipts, floor, phase, swept>>

Cleanup ==
    /\ receipts # {}
    /\ \E d \in receipts : /\ d <= clock
                           /\ floor' = IF floor < d THEN d ELSE floor
                           /\ receipts' = receipts \ {d}
    /\ UNCHANGED <<appended, staged, clock, phase, swept>>

\* The design under test. The event store IS the obligation, so the sweeper finds an appended
\* event with no message row and attempts the submission. It stays enabled while the obligation
\* is unmet, so a refused attempt is retried -- which is what makes the stale-deadline arm below
\* a permanent loss rather than a transient one.
\* Whether the store would ACCEPT this submission. A receipt existing means some submission for
\* this message was already accepted, so the row is there and nothing is owed.
Accepted(d) == receipts # {} \/ (d > clock /\ floor < d)

Sweep ==
    /\ Reconcile
    /\ phase = "dead"
    /\ ~swept
    /\ appended # {}
    /\ Stage(SweeperDeadline(clock))
    \* THE CHECKPOINT IS A SAFETY REQUIREMENT, not an optimisation, and this model is what
    \* established that. Without it the sweeper stays enabled after a successful stage; cleanup
    \* then deletes the receipt, nothing is left to refuse a second attempt, and one event yields
    \* TWO message rows. It advances ONLY on acceptance -- advancing on a refusal would drop the
    \* obligation silently, which is the defect the sweeper exists to prevent.
    /\ swept' = Accepted(SweeperDeadline(clock))
    /\ UNCHANGED <<appended, floor, clock, phase>>

Next == Append \/ RepoStage \/ Crash \/ Tick \/ Cleanup \/ Sweep

\* WF on the two staging actions, and deliberately NOT on Tick or Cleanup: those are the
\* environment, and forcing them would be asserting that time must pass rather than may.
Spec == Init /\ [][Next]_vars /\ WF_vars(RepoStage) /\ WF_vars(Sweep)

TypeOK ==
    /\ appended \subseteq {Evt}
    /\ phase \in {"start", "appended", "done", "dead"}
    /\ clock \in 0..MaxClock
    /\ floor \in 0..(MaxClock + Window)
    /\ swept \in BOOLEAN

\* SAFETY, and it is a property of STATE rather than of the constants. One operation must never
\* produce two message rows.
InvNoDuplicate == Cardinality(staged) <= 1

\* THE PROPERTY. Every appended integration event is eventually staged. This is what the seam
\* owes and what no test here can establish: it quantifies over behaviours, not over samples.
EventuallyStaged == (appended # {}) ~> (staged # {})

\* REACH CONTROL. Asserted so the checker must VIOLATE it. If it HOLDS, nothing in this model
\* ever stages anything and every result above is about a system that does nothing.
NeverStaged == staged = {}

=============================================================================
