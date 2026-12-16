-------------------------- MODULE OutboxRowWithoutWitness --------------------------
(*
SCOPE: read this before citing any result from this model.

WHY THIS IS A SEPARATE MODULE FROM OutboxAppendStageReconcile. That one models the
CRASH path: append, die before staging, sweeper recovers. Its own SCOPE statement
now records that it cannot represent the state modelled here, for two reasons
established by case analysis over its actions -- its Sweep requires phase = "dead",
and nothing transitions "done" to "dead", so the sweeper can never run after a
SUCCESSFUL stage; and its Stage adds to a set with no uniqueness constraint, so a
refused insert has no representation. Rather than add a constant to a module 218
committed arms depend on, this is a second model with a narrower subject, and the
two SCOPE statements say which is which.

WHAT IS MODELLED. One message, one tenant, one stream. The repository stages
SUCCESSFULLY -- there is no crash here at all. The message then sits UNSENT, which
needs no fault: a future scheduled time, a stopped drain, a transport outage or a
backlog each suffice. Retention cleanup runs. The reconciler then sweeps.

THE ASYMMETRY THIS EXISTS TO EXPRESS, and it is the whole point: a receipt is
removed once its admission deadline passes, WHATEVER became of the message, while a
row is removed only once the message is SENT. So an unsent row outlives its own
witness. In the shipped SQL Server store both removals happen in one call --
CleanupAllTenantsSentMessagesAsync -- with those two different predicates.

WHAT IS ABSTRACTED AWAY. Delivery, transports, brokers, ordering, concurrency, more
than one message. Sending is modelled only as the thing that does NOT happen, since
a sent row is purged and leaves no defect. The message identity is not modelled as
varying: in the shipped code the outbox message id IS the domain event's id, so
every re-staging attempt presents the same identity by construction, which is what
makes the primary key bite on a retry.

THE PRIMARY KEY IS MODELLED, and that is the difference from the sibling module.
Stage refuses when a row already exists and no receipt witnesses it, because the
shipped table declares Id as its primary key and the staging path issues a plain
INSERT. That refusal is Unknown, and Unknown is not terminal.

THE SEAM THIS CLAIMS TO CORRESPOND TO.
  Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql
    Id NVARCHAR(255) NOT NULL PRIMARY KEY
  Excalibur.Outbox.SqlServer/Requests/InsertOutboxMessageRequest.cs
    a plain INSERT -- no MERGE, no upsert
  Excalibur.Outbox.SqlServer/Requests/CleanupSentMessagesRequest.cs
    WHERE Status = 2 AND SentAt < @OlderThan -- only a SENT row is purged
  Excalibur.Outbox.SqlServer/SqlServerOutboxStore.OrdinaryPreparation.cs
    the receipt expiry sweep: AdmissionExpiresAt < @floor, regardless of delivery
  Excalibur.EventSourcing/Outbox/OutboxReconciliationService.cs
    the checkpoint advances only on acceptance, and halts on a refusal

WHAT A RESULT HERE MEANS. The liveness property is EXPECTED TO BE VIOLATED by the
shipped shape: that violation IS the defect, reproduced as a behaviour rather than
argued. A fix is checked by making the property HOLD. The reach control exists so a
holding result can never come from a model in which the bad state is unreachable.
*)
EXTENDS Naturals

CONSTANTS
    Window,          \* how long an admission deadline lasts
    MaxClock,        \* bound on the clock, so the state space is finite
    PrimaryKey       \* TRUE models the shipped table's primary key on the message id

VARIABLES
    appended,        \* the integration event is durable in the event store
    rowExists,       \* an outbox message row is durable
    receiptExists,   \* a prepared-admission receipt witnesses that row
    deadline,        \* the admission deadline carried by the live receipt
    clock,           \* the provider clock
    floor,           \* the monotone expiry floor cleanup advances
    swept            \* the reconciler has settled this event and may advance its checkpoint

vars == <<appended, rowExists, receiptExists, deadline, clock, floor, swept>>

Init ==
    /\ appended = FALSE
    /\ rowExists = FALSE
    /\ receiptExists = FALSE
    /\ deadline = 0
    /\ clock = 0
    /\ floor = 0
    /\ swept = FALSE

Append ==
    /\ ~appended
    /\ appended' = TRUE
    /\ UNCHANGED <<rowExists, receiptExists, deadline, clock, floor, swept>>

\* The repository stages successfully. Row and receipt are written in ONE transaction,
\* so there is no interleaving in which the receipt exists without the row.
RepoStage ==
    /\ appended
    /\ ~rowExists
    /\ clock + Window > clock
    /\ rowExists' = TRUE
    /\ receiptExists' = TRUE
    /\ deadline' = clock + Window
    /\ UNCHANGED <<appended, clock, floor, swept>>

Tick ==
    /\ clock < MaxClock
    /\ clock' = clock + 1
    /\ UNCHANGED <<appended, rowExists, receiptExists, deadline, floor, swept>>

\* Retention cleanup. The receipt goes once its deadline has passed, WHATEVER became of
\* the message. The row does NOT go, because the message was never sent. This is the
\* asymmetry, and it is one call in the shipped store.
Cleanup ==
    /\ receiptExists
    /\ deadline <= clock
    /\ receiptExists' = FALSE
    /\ floor' = IF floor < deadline THEN deadline ELSE floor
    /\ UNCHANGED <<appended, rowExists, deadline, clock, swept>>

\* Whether the store would ACCEPT the reconciler's submission.
\*   a live receipt  -> AlreadyStaged or Conflict, both accepted
\*   a row and no receipt -> the plain INSERT hits the primary key. Unknown. A REFUSAL.
\*   neither -> admitted on a fresh deadline
SweepAccepted ==
    \/ receiptExists
    \/ (~rowExists /\ clock + Window > clock /\ floor < clock + Window)

\* The reconciler, with a FRESH deadline from its own clock -- which is correct and is
\* one of the three properties the sibling model established. It stays enabled while the
\* event is unsettled, so a refusal is retried rather than abandoned.
Sweep ==
    /\ appended
    /\ ~swept
    /\ IF receiptExists
           THEN UNCHANGED <<rowExists, receiptExists, deadline>>
           ELSE IF PrimaryKey /\ rowExists
                    THEN UNCHANGED <<rowExists, receiptExists, deadline>>
                    ELSE /\ rowExists' = TRUE
                         /\ receiptExists' = TRUE
                         /\ deadline' = clock + Window
    /\ swept' = SweepAccepted
    /\ UNCHANGED <<appended, clock, floor>>

Next == Append \/ RepoStage \/ Tick \/ Cleanup \/ Sweep

\* Fairness on the two actions that make progress. Without it, stuttering forever is an
\* admitted behaviour and no temporal property can be refuted -- a model with no fairness
\* answers a liveness question vacuously, whatever its exit code says.
Spec == Init /\ [][Next]_vars /\ WF_vars(RepoStage) /\ WF_vars(Sweep)

TypeOK ==
    /\ appended \in BOOLEAN
    /\ rowExists \in BOOLEAN
    /\ receiptExists \in BOOLEAN
    /\ swept \in BOOLEAN
    /\ clock \in 0..MaxClock
    /\ deadline \in 0..(MaxClock + Window)
    /\ floor \in 0..(MaxClock + Window)

\* SAFETY. A receipt never outlives its row: the two are written in one transaction, and
\* only the receipt is ever removed. This is what makes Conflict safe to accept.
InvNoWitnessWithoutRow == receiptExists => rowExists

\* THE PROPERTY. The reconciler eventually SETTLES this event, so its checkpoint can
\* advance. This is NOT "the message is staged" -- the row is already there. It is the
\* question the stall actually poses, because a reconciler that halts on a refusal makes
\* no progress past it, and every later event is behind it.
EventuallySettled == appended ~> swept

\* REACH CONTROL. Asserted so the checker must VIOLATE it. If it HOLDS, this model never
\* reaches a row whose witness has been removed, and every result above is about a system
\* in which the defect cannot occur.
NeverRowWithoutWitness == ~(rowExists /\ ~receiptExists)

=============================================================================
