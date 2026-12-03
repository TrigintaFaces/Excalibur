--------------------- MODULE ErasureStatusTransitions ---------------------
EXTENDS TLC

(***************************************************************************)
(* SCOPE: read this before citing any result from this model.              *)
(*                                                                         *)
(* NO FAIRNESS CONDITION IS DECLARED. Spec is Init /\ [][Next]_vars with no *)
(* WF_ or SF_ conjunct, so stuttering forever is an admitted behaviour and   *)
(* THIS MODEL CANNOT REFUTE A LIVENESS PROPERTY. Every result it yields is a *)
(* SAFETY result. Do not cite it as evidence that anything eventually        *)
(* happens; a temporal "eventually" checked here passes vacuously.           *)
(*                                                                          *)
(* STATUS: the shipped configuration is CLEAN. That is NOT sufficient to    *)
(* claim R4 for the compliance-erasure seam on its own -- see LIMITS. What  *)
(* it does establish is the one property no test here can: that no          *)
(* REACHABLE SEQUENCE of status writes re-offers a request that has once    *)
(* been terminal.                                                           *)
(*                                                                          *)
(* WHY THIS MODEL EXISTS, and it is not a preference. Both erasure defects  *)
(* fixed in this subsystem were SEQUENCE-shaped and no single step in       *)
(* either was illegal in isolation:                                         *)
(*                                                                          *)
(*     Completed --Failed--> Failed --Scheduled--> Scheduled                *)
(*                                                                          *)
(* Relabelling a completed request Failed is legitimate -- a supervisor may *)
(* do it. Re-offering a Failed request is legitimate -- that is how a        *)
(* transient failure is retried. The composition re-executes a finished     *)
(* erasure and signs a SECOND certificate over one erasure. A one-step      *)
(* conformance enumeration cannot see it: every cell it visits starts from  *)
(* a freshly inserted row, where both history marks are absent, so the      *)
(* guard that forbids the composition is satisfied by the same states       *)
(* whether it is present or absent.                                         *)
(*                                                                          *)
(* WHAT IS MODELLED                                                         *)
(*   One erasure request. Its status, and the two DURABLE MONOTONE MARKS    *)
(*   the shipped stores keep -- completedAt and cancelledAt -- as booleans, *)
(*   since only their presence is ever tested. Any caller may attempt any   *)
(*   status write at any time, which is the right abstraction for a         *)
(*   supervisor, a scheduler poll and a legal-hold authority all writing    *)
(*   the same row.                                                          *)
(*                                                                          *)
(*   THE AUTHORITY IS TARGET-KEYED, not pair-keyed, because four of the     *)
(*   five conjuncts in the real predicate are functions of the TARGET. A    *)
(*   (prior, target) matrix has nowhere to put the fence exemption, which   *)
(*   is the one fact whose omission destroys retained data.                 *)
(*                                                                          *)
(* ONE MECHANISM, ONE CONSTANT                                              *)
(*   HistoryGuard -- TRUE when a write of Scheduled additionally requires   *)
(*                   both history marks to be absent, which is what the     *)
(*                   three shipped stores do. FALSE models the predicate    *)
(*                   WITHOUT that conjunct, i.e. legality decided from the  *)
(*                   status pair alone.                                     *)
(*                                                                          *)
(*   The shipped design is TRUE. The FALSE arm is run deliberately and MUST *)
(*   violate NeverReOfferATerminatedRequest; if it ever stops violating it, *)
(*   this model has gone vacuous and its PASS means nothing.                *)
(*                                                                          *)
(* LIMITS -- what a PASS here does NOT establish                            *)
(*   * Tenancy. One request, no tenant dimension. The tenant conjunct is a  *)
(*     separate predicate and is not modelled.                              *)
(*   * The claim fence and custody. Modelled only as the fence EXEMPTION    *)
(*     for a legal hold; token comparison, expiry and clock source are out  *)
(*     of scope and are the subject of LeaderFenceTokens.                   *)
(*   * Atomicity. Each write is one atomic step here. That is the property  *)
(*     the real stores obtain by performing the test inside the UPDATE, and *)
(*     it is ASSUMED rather than derived -- a read-then-write implementation *)
(*     would satisfy this model and violate the guarantee.                  *)
(*   * Key destruction and certificate contents. See                        *)
(*     ComplianceErasureOwner and KeyDestructionLedger, which model         *)
(*     ownership and the destroyed-generation ledger and explicitly do NOT  *)
(*     model status transitions.                                            *)
(*                                                                          *)
(* CORRESPONDENCE -- the seam this claims to describe                       *)
(*   src/Excalibur/Excalibur.Compliance/Erasure/InMemoryErasureStore.cs     *)
(*     the conditional-target partition and the history guard               *)
(*   src/Excalibur/Excalibur.Compliance.SqlServer/Erasure/                  *)
(*     SqlServerErasureStore.cs -- the same predicate in T-SQL              *)
(*   src/Excalibur/Excalibur.Compliance.Postgres/Erasure/                   *)
(*     PostgresErasureStore.cs -- the same predicate in the Npgsql dialect  *)
(***************************************************************************)

CONSTANTS HistoryGuard

Statuses == { "Pending", "Scheduled", "InProgress", "Completed",
              "BlockedByLegalHold", "Cancelled", "Failed", "PartiallyCompleted",
              "AwaitingKeyDestruction", "CompletedExceptConcurrentWrites" }

\* The two targets that FINISH a request and stamp a durable mark.
CompletingTargets == { "Completed", "CompletedExceptConcurrentWrites" }

\* Sources from which Scheduled is refused on the status pair alone. InProgress and
\* AwaitingKeyDestruction are OWNED -- an executor holds the request. Completed and
\* Cancelled are terminal.
ScheduledRefusedSources == { "InProgress", "AwaitingKeyDestruction", "Completed", "Cancelled" }

VARIABLES status, completedAt, cancelledAt

TypeOK ==
  /\ status \in Statuses
  /\ completedAt \in BOOLEAN
  /\ cancelledAt \in BOOLEAN

Init ==
  /\ status = "Pending"
  /\ completedAt = FALSE
  /\ cancelledAt = FALSE

(***************************************************************************)
(* The target-keyed authority. Legal(t) is the admission predicate for a    *)
(* write of target t from the current state.                                *)
(***************************************************************************)
Legal(t) ==
  CASE t = "Scheduled" ->
         /\ status \notin ScheduledRefusedSources
         /\ (HistoryGuard => (~completedAt /\ ~cancelledAt))
    [] t = "AwaitingKeyDestruction" ->
         status \in { "InProgress", "AwaitingKeyDestruction" }
    [] t = "BlockedByLegalHold" ->
         \* FENCE-EXEMPT, and refused only over a TERMINAL source. A hold is a
         \* superior authority: refusing one would let a run complete over records
         \* the controller has asserted a legal basis to retain.
         status \notin { "Completed", "Cancelled" }
    [] OTHER -> TRUE

\* A write stamps its durable mark. The marks are MONOTONE -- never unset -- which is
\* the whole reason legality cannot be read off the status, since the status itself
\* is NOT monotone: Completed -> Failed is legal.
Write(t) ==
  /\ Legal(t)
  /\ status' = t
  /\ completedAt' = (completedAt \/ (t \in CompletingTargets))
  /\ cancelledAt' = (cancelledAt \/ (t = "Cancelled"))

Next == \E t \in Statuses : Write(t)

Spec == Init /\ [][Next]_<<status, completedAt, cancelledAt>>

(***************************************************************************)
(* SAFETY                                                                   *)
(***************************************************************************)

\* THE PROPERTY. A request that has once been terminal -- completed, partially
\* completed, or cancelled -- is never offered for execution again. Scheduled is the
\* claim's ENABLING predicate, so admitting it over a finished request re-executes a
\* completed erasure and signs a second certificate over one erasure.
NeverReOfferATerminatedRequest ==
  (completedAt \/ cancelledAt) => status # "Scheduled"

\* The marks never retract. Stated separately because the property above depends on
\* it: if a mark could be unset, the guard would be satisfiable by erasing history.
MarksAreMonotone ==
  /\ (completedAt => completedAt)
  /\ (cancelledAt => cancelledAt)

\* A legal hold remains reachable from every non-terminal state. This is the LIVENESS
\* half of the fence exemption: an authority-preserving model that refused every hold
\* would satisfy the safety property above and silently drop the holds.
HoldReachableWhileUnfinished ==
  (~completedAt /\ ~cancelledAt) => Legal("BlockedByLegalHold")

=============================================================================
