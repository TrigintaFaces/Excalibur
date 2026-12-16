-------------------------- MODULE CdcCheckpointDurability --------------------------
(*
SCOPE: read this before citing any result from this model.

WHAT IS MODELLED. One CDC consume loop, one processor, and a change stream that GROWS
up to N ordered changes. The loop reads changes from a source that retains only a
suffix of them, hands each to a handler that may throw, and writes a durable checkpoint
to a state store whose answer is CdcPositionSaveOutcome. Restarts are modelled and
bounded.

THREE PREDICATES, NOT ONE, AND THE THIRD IS WHY THIS MODEL EXISTS.

  InvCheckpointNeverPastUnhandled   the durable checkpoint never stands past an
                                    unhandled change                  -- the EVIDENCE
  InvNoSilentSkip                   the processor's read floor never stands past an
                                    unhandled change                  -- the LOSS
  InvRetentionCoversCheckpoint       the source still retains what the checkpoint
                                    points at                         -- the CAUSE

They fire at different times and the ordering is the finding. The cause is violated
first, with no restart; the loss follows at the next restart; the evidence is destroyed
several states later, when a successful save finally writes a checkpoint standing over
the change nobody handled. A model asserting only the last of the three reports a
system that has already lost data as HOLDING for three more states.

TWO EARLIER VERSIONS OF THIS MODULE WERE WRONG IN WAYS WORTH RECORDING, because both
reported HOLD on the composition this model exists to examine.

  (1) The stream did not grow. With N changes all present from the start, a processor
      that jumps to the head has nothing left to read, so it can never checkpoint
      FORWARD from there and the violating state is unreachable. The Arrive action is
      what makes the failing shape reachable.

  (2) InvNoSilentSkip was DELETED as "implied by" InvCheckpointNeverPastUnhandled. It
      is not implied: it is the INDUCTION HYPOTHESIS the first one's correctness
      argument needs. The poll-batch gate establishes that the changes in THIS batch
      were handled; that it may advance the checkpoint to the batch end requires that
      everything BELOW the read floor was handled too, which is exactly the deleted
      predicate. Measured on one state space: the first HOLDS while the second is
      VIOLATED. The deletion was reasoning about the traces that had been looked at
      rather than about the state space, and it is the reason the retention predicate
      took a second pass to find.

BOTH MODELLED STRUCTURAL SHAPES, and there are THREE in the tree -- the third is named
below under what is abstracted away, because it is NOT modelled here:

  pollbatch  (Cosmos DB, DynamoDB) -- the batch's END position is computed from the
             continuation token BEFORE the handler loop runs, the handler loop runs,
             and the durable advance is gated on a literal field read. Constant
             GateOnDecision models the presence of that literal gate.

  streaming  (MongoDB, Firestore, PostgreSQL) -- the durable save is PLACED after the
             handler, so a throw unwinds before the save is reachable. Constant
             SaveBeforeHandler models the placement being wrong; with it FALSE the
             shipped placement is modelled.

THE STORE'S ANSWER. StoreOutcomes supplies the set the store may answer with. ONE
constraint is imposed, because the predicate this model turns on depends on it:
RefusedAsStale is producible only when the stored position really is at or beyond the
one offered, which is what the contract says that answer MEANS. Everything else is
UNCONSTRAINED -- any answer at any save, with nothing tying it to the store's own
state. That is a sound over-approximation for a safety property, and it means a
counterexample may still rest on an answer the real store could not have given from
that state (Contended implies a second writer, which is abstracted away). The
_C_LoneWriter arm therefore re-checks the finding with StoreOutcomes restricted to
{"Advanced", "Unknown"} -- the two a single processor over a monotonic store can see
from an empty checkpoint. It still violates, so the finding does not depend on the
unconstrained store. Note what that set is NOT: it is not "the decided answers", since
Unknown is the undecided one and is in it. It is what a LONE writer can see, and the
point of the arm is that the finding rests on neither a second writer nor an
already-later stored position.

WHY THE "READ THE ANSWER" FIX ACCEPTS TWO ANSWERS AND NOT ONE. Releasing source
retention up to p is safe exactly when the durable checkpoint covers p, and Advanced
and RefusedAsStale both guarantee that for opposite reasons -- the first wrote p, the
second declined because something at or beyond p is already stored. A fix testing only
for Advanced would hold source retention forever whenever a second writer is ahead,
which on PostgreSQL is a disk-space failure rather than a data-loss one, so it trades
one defect for another. An earlier version of this module modelled the fix as
Advanced-only; that was stricter than the fix worth shipping, and a model stricter than
the code it verifies leaves the shipped predicate unverified.

Unknown is modelled NONDETERMINISTICALLY: both "the store durably advanced" and "the
store did not" are admitted behaviours of one Unknown answer, which is what the
contract's own words mean ("No store decided anything"). Constant ReadsOutcome models
whether the processor TESTS the answer for Advanced: FALSE is the shipped code.

THE COUNTEREXAMPLE DOES NOT NEED Unknown, AND THIS MODULE PREVIOUSLY CLAIMED IT DID.
TLC's shortest violating trace uses RefusedAsStale, and on another invocation
Contended. Those are DECIDED negatives -- the store stating plainly that it did not
advance. So the finding needs none of the contested nondeterministic modelling above,
only a store that says "I did not advance" and a processor that does not look. The
earlier prose here narrated the violation as "an Unknown that did not durably land",
which the checker contradicts, and which anchored the finding to its most arguable
abstraction.

WHAT IS ABSTRACTED AWAY, and the first three are not the LESSER cases.

  THE THIRD PROVIDER SHAPE. Excalibur.Cdc.SqlServer is neither of the two above. It
  keeps a per-table last-successful position plus a STICKY failed-table set, drops a
  failed table's tracked position and bars it from being re-added for the rest of the
  run (CdcChangeApplier.cs:308-331), so the bad state is unreachable BY CONSTRUCTION
  rather than by a gate or a placement. Its checkpoint is also PER TABLE, and this
  model has a single scalar checkpoint, so the question that shape actually poses --
  can table B's checkpoint advance past an unhandled change on table A -- is not merely
  unchecked here, it is INEXPRESSIBLE.

  PROVIDER-DRIVEN RETENTION. Retention is modelled only as a consequence of the
  processor's OWN acknowledgement (AcksSource), which is the PostgreSQL shape, where
  SetReplicationStatus releases server WAL. Every other provider's retention moves on
  its own clock -- a trim horizon, a feed TTL, an oplog window -- and that is NOT
  modelled. An adversarial review reached the same bad state in six states with
  AcksSource FALSE, no restart and no discarded answer, by trimming on the provider's
  own clock and then resetting mid-loop. So "this model says nothing about a change
  aged out by a provider's own retention clock" is literally true and must not be read
  as "the other providers are fine."

  THE GATE-BYPASSING STALE BRANCH. CosmosDbCdcProcessor.cs:402-407 returns from the
  stale-token branch BEFORE CdcFatalGuard.Decide is reached, and the recovery it calls
  durably saves a reset position mid-loop. This model has no action for that path.

  THE MANUAL CONFIRM PATH. ProcessBatchAsync then GetCurrentPositionAsync then
  ConfirmPositionAsync puts the durable advance in CONSUMER code. ConfirmPositionAsync
  is public, takes an arbitrary position and saves it unconditionally. No action here.

  Also abstracted: two or more processors, leases, fencing and split brain -- the core
  document states mutual exclusion is a per-provider property and not provided by this
  package, which is the stated reason, though Cosmos does carry a fence whose demotion
  path is swallowed, so a liveness question exists there that this model cannot ask.
  Also the classifier's fatal-vs-transient split (modelled only as "the loop stops",
  since both arms agree on the checkpoint), batch sizes beyond two, wall-clock time,
  tenancy, and the hosted service's back-off.

  WALL-CLOCK POSITIONS. CosmosDbCdcPosition.Now() reads the PROCESSOR's clock to build
  a durable position on a feed whose positions are ordered by the SERVER's clock. This
  model abstracts the stream head as an exact integer, so it cannot represent skew
  between those two clocks, and nothing here bears on it.

THE ATOMIC STEP, AND THIS MODEL UNDER-APPROXIMATES IT. StreamHandleOk bundles
handler-success, the durable save, the in-memory advance and the source acknowledgement
into ONE action. The shipped code is three statements with two interior crash points.
For the predicates below the bundling is faithful only because the shipped order is
save-then-acknowledge, so the one elided interior state is "saved, not yet acknowledged",
which is strictly safer than the bundled post-state. A safety model should
OVER-approximate the implementation; this one admits FEWER behaviours, so a HOLD here
is weaker than a HOLD from a model with those crash points. One consequence is
concrete: because the three assignments are conjuncts of one action, every permutation
of them yields an identical next-state relation, so an acknowledge-BEFORE-save mutant
is not merely undetected here -- it is inexpressible. There is a SaveBeforeHandler
constant for the handler/save ordering and deliberately no AckBeforeSave constant.

THE SEAM THIS CLAIMS TO CORRESPOND TO.
  Excalibur.Cdc/CdcFatalGuard.cs:47-61
    Decide(exception, classifier) -- AdvanceCheckpoint = TRUE iff exception is null
  Excalibur.Cdc/CdcFatalDecision.cs:42
    the (AdvanceCheckpoint, Stop) pair the gate reads
  Excalibur.Cdc.CosmosDb/CosmosDbCdcProcessor.cs:372-373
    lastPosition computed from the continuation token BEFORE the handler loop
  Excalibur.Cdc.CosmosDb/CosmosDbCdcProcessor.cs:410
    if (decision.AdvanceCheckpoint && lastPosition is not null) -- the literal gate
  Excalibur.Cdc.DynamoDb/DynamoDbCdcProcessor.cs:707
    if (decision.AdvanceCheckpoint) -- the same gate, the other poll-batch provider
  Excalibur.Cdc.CosmosDb/CosmosDbCdcProcessor.cs:238-239
  Excalibur.Cdc.DynamoDb/DynamoDbCdcProcessor.cs:255-258
  Excalibur.Cdc.Firestore/FirestoreCdcProcessor.cs:188-198
  Excalibur.Cdc.MongoDB/MongoDbCdcProcessor.cs:306-310
    four confirm sites that await a Task-returning provider overload, so the
    CdcPositionSaveOutcome is not merely ignored -- it is not expressible there
  Excalibur.Cdc.Postgres/PostgresCdcProcessor.cs:376-386
  Excalibur.Cdc.Postgres/PostgresCdcProcessor.cs:807-812
    the one site where the outcome IS returned (Task<CdcPositionSaveOutcome>) and is
    DISCARDED, after which SetReplicationStatus releases server WAL unconditionally
  Dispatch/Excalibur.Dispatch.Abstractions/DataAccess/CdcPositionSaveOutcome.cs:30-44
    "No store decided anything. The checkpoint must be treated as NOT saved."

WHAT A RESULT HERE MEANS.

InvRetentionCoversCheckpoint is VIOLATED IN SIX STATES, WITH NO RESTART AND ON THE
REGISTERED DEFAULT RECOVERY STRATEGY, by the shipped PostgreSQL shape. That is the
finding. The checkpoint and the source's retained suffix are two INDEPENDENT durable
facts, and the shipped code advances the one that destroys data on the strength of an
answer it never read. The matching arm with ReadsOutcome = TRUE HOLDS, and here the
differential really is only ReadsOutcome: no restart, no recovery strategy, no Unknown.

An earlier version of this block claimed the loss was "ATTRIBUTABLE to discarding the
answer and not to the restart, the retention, or the recovery strategy alone", citing a
pair of FallbackToLatest arms. That attribution was VACUOUS and is withdrawn: with
ReadsOutcome = TRUE the acknowledgement tracks the checkpoint exactly, so a stale
position is unreachable in that arm and the recovery branch is dead code there. Reading
the answer removes the PRECONDITION rather than surviving it. The retention predicate
is where the attribution is honest, which is why it is the arm cited above.

InvCheckpointNeverPastUnhandled and InvNoSilentSkip HOLD for the modelled shapes with
no source acknowledgement. A reader must not take that as "the non-PostgreSQL providers
are safe": the provider-driven retention shape named above is excluded from this model
and reaches the bad state without any of the mechanisms these arms exercise.

A proof is valid only inside what is modelled. Nothing here establishes that any
provider's code matches the shape its constants claim; that correspondence is the
file:line list above, read by a human, and it is the weakest link in this artifact.
*)
EXTENDS Naturals

CONSTANTS
    N,                  \* bound on how many changes ever arrive
    BatchSize,          \* poll-batch read size
    Shape,              \* "pollbatch" | "streaming"
    GateOnDecision,     \* TRUE models the literal `if (decision.AdvanceCheckpoint)` gate
    SaveBeforeHandler,  \* TRUE models the streaming save placed BEFORE the handler
    ReadsOutcome,       \* TRUE models a processor that tests the answer for Advanced
    AcksSource,         \* TRUE models SetReplicationStatus releasing source retention
    Recovery,           \* "earliest" | "latest" -- StalePositionRecoveryStrategy
    StoreOutcomes,      \* the answers the store may give; see SCOPE
    MaxRestarts

VARIABLES
    head,         \* how many changes have arrived; the source's current end of stream
    handled,      \* positions whose handler COMPLETED SUCCESSFULLY
    stored,       \* the durable checkpoint in the state store; 0 = nothing stored
    retained,     \* oldest position the SOURCE can still serve; 1 = nothing discarded
    readFloor,    \* the processor resumes reading at readFloor + 1
    batchEnd,     \* end position of the batch in flight
    cursor,       \* the position being handed to the handler
    fault,        \* a handler in the batch in flight threw
    phase,        \* "idle" | "handling" | "saving" | "stopped"
    lastOutcome,  \* the store's last answer; "none" before any save
    restarts

vars == <<head, handled, stored, retained, readFloor, batchEnd, cursor, fault, phase,
          lastOutcome, restarts>>

Min(a, b) == IF a < b THEN a ELSE b

(* Whether the store DURABLY advanced, given its answer and the undecided bit. Unknown
   admits both, which is precisely what makes it Unknown. *)
DurablyAdvanced(o, d) == (o = "Advanced") \/ (o = "Unknown" /\ d)

(* THE ONE CONSTRAINT ON THE STORE, and it is needed for the predicate below to be the
   right one. The contract says a stale refusal means "the stored position is at or
   beyond the one offered", and that "only a store that actually compared the two
   positions may report this". Without this constraint the model admits a stale refusal
   from an EMPTY checkpoint, which no monotonic store can produce, and a counterexample
   could rest on it. Every other answer is unconstrained -- see SCOPE. *)
Producible(o, p) == (o = "RefusedAsStale") => (stored >= p)

(* What the PROCESSOR concludes from the answer, where "believes" means specifically
   "believes the durable checkpoint now covers p".

   Advanced and RefusedAsStale BOTH guarantee that, and for opposite reasons: the first
   wrote p, the second declined because something at or beyond p is already stored. So
   releasing source retention up to p is safe on either. Contended and Unknown guarantee
   nothing -- the contract says each "must be treated as NOT applied" / "NOT saved".

   Shipped (ReadsOutcome = FALSE): every save that RETURNED rather than THREW reads as
   covered, which includes both of the two that guarantee nothing. *)
ProcessorBelieves(o) ==
    IF ReadsOutcome THEN o \in {"Advanced", "RefusedAsStale"} ELSE TRUE

Init ==
    /\ head = 0
    /\ handled = {}
    /\ stored = 0
    /\ retained = 1
    /\ readFloor = 0
    /\ batchEnd = 0
    /\ cursor = 0
    /\ fault = FALSE
    /\ phase = "idle"
    /\ lastOutcome = "none"
    /\ restarts = 0

(* A change is committed at the source. The stream is unbounded in reality; N bounds the
   state space. Without this action a processor that jumps to the head of the stream has
   nothing left to read and can never checkpoint forward from there. *)
Arrive ==
    /\ head < N
    /\ head' = head + 1
    /\ UNCHANGED <<handled, stored, retained, readFloor, batchEnd, cursor, fault,
                   phase, lastOutcome, restarts>>

(* ---------------- poll-batch shape ---------------- *)

(* The batch's END is fixed HERE, before any handler runs -- the shipped code reads it
   off the continuation token at the top of the batch. That ordering is the reason the
   gate below has to exist. *)
ReadBatch ==
    /\ Shape = "pollbatch"
    /\ phase = "idle"
    /\ readFloor < head
    /\ batchEnd' = Min(readFloor + BatchSize, head)
    /\ cursor' = readFloor + 1
    /\ fault' = FALSE
    /\ phase' = "handling"
    /\ UNCHANGED <<head, handled, stored, retained, readFloor, lastOutcome, restarts>>

HandleOk ==
    /\ phase = "handling"
    /\ cursor <= batchEnd
    /\ cursor >= retained          \* the source can still serve it
    /\ handled' = handled \cup {cursor}
    /\ cursor' = cursor + 1
    /\ phase' = IF cursor = batchEnd THEN "saving" ELSE "handling"
    /\ UNCHANGED <<head, stored, retained, readFloor, batchEnd, fault, lastOutcome,
                   restarts>>

(* The handler throws. The shipped poll-batch code CAPTURES it and falls through to the
   gate, which is why the gate is reached on the fault path too. cursor does NOT move:
   this change was never handled. *)
HandleThrow ==
    /\ phase = "handling"
    /\ cursor <= batchEnd
    /\ ~fault
    /\ fault' = TRUE
    /\ phase' = "saving"
    /\ UNCHANGED <<head, handled, stored, retained, readFloor, batchEnd, cursor,
                   lastOutcome, restarts>>

(* THE STRUCTURAL DURABILITY GATE. With GateOnDecision the durable advance happens only
   when the shared guard permits it; CdcFatalGuard.Decide(fault) yields
   AdvanceCheckpoint = FALSE for ANY fault. Setting GateOnDecision = FALSE is the
   `if (true)` mutant of CosmosDbCdcProcessor.cs:410 and DynamoDbCdcProcessor.cs:707. *)
SaveBatch ==
    /\ Shape = "pollbatch"
    /\ phase = "saving"
    /\ IF GateOnDecision /\ fault
         THEN \* gate refuses: nothing durable, nothing in memory moves, the loop stops
              /\ UNCHANGED <<stored, retained, readFloor, lastOutcome>>
         ELSE \E o \in StoreOutcomes, d \in BOOLEAN :
                /\ Producible(o, batchEnd)
                /\ lastOutcome' = o
                /\ stored' = IF DurablyAdvanced(o, d) THEN batchEnd ELSE stored
                \* The processor's own position, and the source acknowledgement, move on
                \* what the processor BELIEVES -- not on what the store did.
                /\ readFloor' = IF ProcessorBelieves(o) THEN batchEnd ELSE readFloor
                /\ retained' = IF AcksSource /\ ProcessorBelieves(o)
                                 THEN batchEnd + 1 ELSE retained
    /\ phase' = IF fault THEN "stopped" ELSE "idle"
    /\ UNCHANGED <<head, handled, batchEnd, cursor, fault, restarts>>

(* ---------------- streaming shape ---------------- *)

(* One change at a time. With SaveBeforeHandler FALSE the save is placed AFTER the
   handler, so a throw unwinds before it is reachable -- the shipped idiom. With it TRUE
   the save precedes the handler, which is the placement mutant. *)
StreamStep ==
    /\ Shape = "streaming"
    /\ phase = "idle"
    /\ readFloor < head
    /\ readFloor + 1 >= retained
    /\ cursor' = readFloor + 1
    /\ batchEnd' = readFloor + 1
    /\ phase' = "handling"
    /\ fault' = FALSE
    /\ UNCHANGED <<head, handled, stored, retained, readFloor, lastOutcome, restarts>>

StreamSaveFirst ==
    /\ Shape = "streaming"
    /\ SaveBeforeHandler
    /\ phase = "handling"
    /\ \E o \in StoreOutcomes, d \in BOOLEAN :
         /\ Producible(o, cursor)
         /\ lastOutcome' = o
         /\ stored' = IF DurablyAdvanced(o, d) THEN cursor ELSE stored
         /\ readFloor' = IF ProcessorBelieves(o) THEN cursor ELSE readFloor
         /\ retained' = IF AcksSource /\ ProcessorBelieves(o)
                          THEN cursor + 1 ELSE retained
    /\ phase' = "idle"
    /\ UNCHANGED <<head, handled, batchEnd, cursor, fault, restarts>>

StreamHandleOk ==
    /\ Shape = "streaming"
    /\ ~SaveBeforeHandler
    /\ phase = "handling"
    /\ handled' = handled \cup {cursor}
    /\ \E o \in StoreOutcomes, d \in BOOLEAN :
         /\ Producible(o, cursor)
         /\ lastOutcome' = o
         /\ stored' = IF DurablyAdvanced(o, d) THEN cursor ELSE stored
         /\ readFloor' = IF ProcessorBelieves(o) THEN cursor ELSE readFloor
         /\ retained' = IF AcksSource /\ ProcessorBelieves(o)
                          THEN cursor + 1 ELSE retained
    /\ phase' = "idle"
    /\ UNCHANGED <<head, batchEnd, cursor, fault, restarts>>

(* The throw unwinds the loop. No save is reachable: the checkpoint stays where it was. *)
StreamHandleThrow ==
    /\ Shape = "streaming"
    /\ ~SaveBeforeHandler
    /\ phase = "handling"
    /\ phase' = "stopped"
    /\ fault' = TRUE
    /\ UNCHANGED <<head, handled, stored, retained, readFloor, batchEnd, cursor,
                   lastOutcome, restarts>>

(* ---------------- restart ---------------- *)

(* The processor restarts and asks the source to resume from the DURABLE checkpoint.
   That is serviceable only while the source still retains stored + 1. When it does not,
   the position is stale and StalePositionRecoveryStrategy decides:
     earliest -> resume at the oldest position still retained
     latest   -> resume at the HEAD of the stream, skipping everything in between *)
Restart ==
    /\ restarts < MaxRestarts
    /\ restarts' = restarts + 1
    /\ readFloor' = IF stored + 1 >= retained
                      THEN stored
                      ELSE IF Recovery = "latest" THEN head ELSE retained - 1
    /\ phase' = "idle"
    /\ fault' = FALSE
    /\ cursor' = 0
    /\ batchEnd' = 0
    /\ UNCHANGED <<head, handled, stored, retained, lastOutcome>>

Next ==
    \/ Arrive
    \/ ReadBatch \/ HandleOk \/ HandleThrow \/ SaveBatch
    \/ StreamStep \/ StreamSaveFirst \/ StreamHandleOk \/ StreamHandleThrow
    \/ Restart

(* Fairness on the actions the PROCESSOR controls. Arrive is deliberately NOT among
   them: weak fairness on arrivals would assert that the stream must keep growing, which
   is a hypothesis about the ADVERSARY and not a property the implementation may rely
   on. No committed arm asserts a temporal property, so this exists to keep the
   specification honest if one is added, not to carry a present claim. *)
Spec == Init /\ [][Next]_vars
        /\ WF_vars(ReadBatch) /\ WF_vars(HandleOk) /\ WF_vars(SaveBatch)
        /\ WF_vars(StreamStep) /\ WF_vars(StreamHandleOk)

TypeOK ==
    /\ head \in 0..N
    /\ handled \subseteq 1..N
    /\ stored \in 0..N
    /\ retained \in 1..(N + 1)
    /\ readFloor \in 0..N
    /\ batchEnd \in 0..N
    /\ cursor \in 0..(N + 1)
    /\ fault \in BOOLEAN
    /\ phase \in {"idle", "handling", "saving", "stopped"}
    /\ lastOutcome \in StoreOutcomes \cup {"none"}
    /\ restarts \in 0..MaxRestarts

(* ---------------- the three safety predicates ---------------- *)

(* THE EVIDENCE. The core document's stated guarantee in this model's terms: the durable
   checkpoint never stands past a change that was not handled successfully. stored = 0
   satisfies it vacuously, which is correct -- nothing is checkpointed. This is the
   predicate whose violation DESTROYS THE EVIDENCE of a loss that already happened: the
   manifest's own words are that such a checkpoint "looks healthy afterwards". *)
InvCheckpointNeverPastUnhandled == \A i \in 1..stored : i \in handled

(* THE LOSS, and it is NOT implied by the predicate above -- it is the induction
   hypothesis that predicate's correctness argument depends on. The processor's own read
   floor never stands past a change no handler completed. Violated at the restart that
   jumps a stale position, while the checkpoint is still behind and the one above is
   still vacuously true. *)
InvNoSilentSkip == \A i \in 1..readFloor : i \in handled

(* THE CAUSE, and this is the one the shipped PostgreSQL shape violates in six states
   with no restart and on the registered default recovery strategy. The source must
   still retain what the durable checkpoint points at. Releasing source retention past
   the checkpoint destroys the only remaining copy of the changes between them, and it
   is done here on the strength of an answer the processor never read. *)
InvRetentionCoversCheckpoint == stored + 1 >= retained

(* ---------------- reach controls ---------------- *)

(* Each is ASSERTED so the checker must VIOLATE it. A reach control that HOLDS means the
   model never reaches the state the arms are about. Note what a reach control CANNOT
   do: being violated on one arm licenses nothing about a DIFFERENT arm's constants.
   NeverStalePosition is the measured instance -- it HOLDS when ReadsOutcome is TRUE,
   because the acknowledgement then tracks the checkpoint exactly, so the recovery
   branch is dead code in that arm. *)

(* The undecided save really happens. It licenses the Unknown modelling, and NOT the
   committed counterexample, which uses decided negatives. *)
NeverUnknown == lastOutcome # "Unknown"

(* The source really discards what the processor acknowledged. *)
NeverDiscarded == retained = 1

(* A restart really finds its durable checkpoint unservable. *)
NeverStalePosition == ~(restarts > 0 /\ stored + 1 < retained)

=============================================================================
