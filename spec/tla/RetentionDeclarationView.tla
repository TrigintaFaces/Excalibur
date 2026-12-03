------------------- MODULE RetentionDeclarationView -------------------
(***************************************************************************)
(* SCOPE: read this before citing any result from this model.              *)
(*                                                                         *)
(* NO FAIRNESS CONDITION IS DECLARED. Spec is Init /\ [][Next]_vars with no *)
(* WF_ or SF_ conjunct, so stuttering forever is an admitted behaviour and   *)
(* THIS MODEL CANNOT REFUTE A LIVENESS PROPERTY. Every result it yields is a *)
(* SAFETY result. Do not cite it as evidence that anything eventually        *)
(* happens; a temporal "eventually" checked here passes vacuously.           *)
(*                                                                         *)
(* STATUS: the shipped configuration HOLDS. That is NOT sufficient to      *)
(* claim R4 for the compliance-erasure seam. See LIMITS. R4 remains        *)
(* UNVERIFIED in eng/governance/rigor-ladder.yaml.                         *)
(*                                                                         *)
(* WHAT IS MODELLED                                                        *)
(*   The decision each instance makes about whether it may irreversibly    *)
(*   destroy an aggregate type's key material, given that retention        *)
(*   declarations live in each instance's own CODE and a deployment-wide   *)
(*   record is the only thing any instance can read about the others.      *)
(*                                                                         *)
(*   Corresponds to:                                                       *)
(*     ErasureRetentionStalenessGate.DescribeRefusalAsync                  *)
(*       src/Excalibur/Excalibur.Compliance/Erasure/                       *)
(*         ErasureRetentionStalenessGate.cs                                *)
(*     ErasureRetentionAdvanceLatch.EnsureAdvancedAsync                    *)
(*       src/Excalibur/Excalibur.Compliance/Erasure/                       *)
(*         ErasureRetentionAdvanceLatch.cs                                 *)
(*                                                                         *)
(* TWO INDEPENDENT MECHANISMS, TWO CONSTANTS, because they fail            *)
(* differently and an arm that moved both would isolate neither:           *)
(*                                                                         *)
(*   UseStrictSubset  FALSE is shipped: refuse iff the record holds a live *)
(*                    declaration this instance does not hold             *)
(*                    (CONTAINMENT). TRUE models the SUPERSEDED predicate: *)
(*                    refuse iff this instance's set is a STRICT SUBSET   *)
(*                    of the record.                                      *)
(*                                                                         *)
(*   LatchOnPrefix    FALSE is shipped: an instance counts as advanced     *)
(*                    only when EVERY one of its declarations reached the  *)
(*                    record. TRUE models closing the latch on a PREFIX.   *)
(*                                                                         *)
(* WHAT IS ABSTRACTED AWAY -- none of this is checked here                 *)
(*   * WITHDRAWALS and tombstones. The predicate reads the record's LIVE   *)
(*     set; this model has no withdrawal action, so nothing here says      *)
(*     anything about tombstone handling. That is unit-armed instead.      *)
(*   * TENANCY. One implicit tenant. The real predicate is per tenant and  *)
(*     the record's key leads with it.                                     *)
(*   * The erasure lifecycle: claims, legal holds, certificates, retries,  *)
(*     the scheduler, and the distinction between the pre-claim and the    *)
(*     pre-destruction comparison. Both comparisons read the same record   *)
(*     and the record only grows, so the earlier one can only refuse LESS; *)
(*     this model checks ONE comparison, the later and only safety-bearing *)
(*     one. The earlier one is a liveness device and is out of scope.      *)
(*   * Process failure, message loss, clocks, and the database.            *)
(*   * The GRANULARITY of the destruction. One Destroy step destroys one   *)
(*     type's material atomically with its own gate check. The split       *)
(*     check-then-act across N keys is a DIFFERENT property, already       *)
(*     modelled and already REFUTED in SubjectKeyObligationPartition.tla   *)
(*     (arms _P_LoopPerKey / _P_LoopNoFence). Do not read a green here as  *)
(*     covering it.                                                       *)
(*                                                                         *)
(* LIMITS -- why a clean run is not R4                                     *)
(*   The declaration sets are fixed at initialisation, so this models ONE  *)
(*   deploy generation reaching a fleet, not a SEQUENCE of deploys. A      *)
(*   rollback, or a second deploy arriving while the first is still        *)
(*   rolling, is OUTSIDE the modelled state space. The counterexample that *)
(*   refuted the superseded predicate IS reachable here, because it needs  *)
(*   only a partial advance and not a second deploy -- but a reader must   *)
(*   not read "holds" as covering deploy sequences.                        *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Types,              \* the aggregate types a declaration can name
    Instances,          \* the live processes
    UseStrictSubset,    \* FALSE = containment (shipped); TRUE = the superseded predicate
    LatchOnPrefix,      \* FALSE = latch on complete success (shipped); TRUE = latch on a prefix
    SpareOnUnion        \* FALSE = refuse on the difference (shipped); TRUE = the RULED predicate

VARIABLES
    decl,       \* [Instances -> SUBSET Types] each instance's declarations, from its code
    recorded,   \* SUBSET Types -- the deployment-wide record. GROWS ONLY.
    advanced,   \* SUBSET Instances -- instances counting as having recorded their declarations
    destroyed,  \* SUBSET Types -- irreversibly destroyed. GROWS ONLY.
    breach      \* HISTORY VARIABLE. See InvNoRetainedDestroyed -- it IS the invariant.

vars == <<decl, recorded, advanced, destroyed, breach>>

TypeOK ==
    /\ decl \in [Instances -> SUBSET Types]
    /\ recorded \subseteq Types
    /\ advanced \subseteq Instances
    /\ destroyed \subseteq Types
    /\ breach \subseteq Types

(***************************************************************************)
(* Every instance's declarations are fixed for its lifetime: the in-box    *)
(* registry builds an immutable set in its constructor from options bound  *)
(* at startup. The record starts empty; nothing has advanced or gone.      *)
(***************************************************************************)
Init ==
    /\ decl \in [Instances -> SUBSET Types]
    /\ recorded = {}
    /\ advanced = {}
    /\ destroyed = {}
    /\ breach = {}

(***************************************************************************)
(* THE PREDICATE. Shipped: this instance may destroy only while it holds   *)
(* every declaration the record holds.                                     *)
(*                                                                         *)
(* The superseded form adds a second conjunct that is not a safety         *)
(* condition -- that this instance knows nothing the record does not --    *)
(* and that conjunct OPENS the gate exactly when an instance is behind in  *)
(* one type and ahead in another.                                          *)
(***************************************************************************)
MayDestroy(i) ==
    IF UseStrictSubset
      THEN ~ (decl[i] \subseteq recorded /\ decl[i] # recorded)
      ELSE recorded \subseteq decl[i]

(***************************************************************************)
(* An instance records its declarations. ANY SUBSET may reach the record,  *)
(* which is what a per-pair advance leaves behind when one pair cannot be  *)
(* recorded -- reachable by construction, since neither provider has a     *)
(* single-statement insert-if-absent over N pairs.                         *)
(*                                                                         *)
(* Shipped: it counts as advanced only when the WHOLE set got there, so a  *)
(* prefix leaves the latch open and the next caller retries.               *)
(***************************************************************************)
Advance(i) ==
    /\ i \notin advanced
    /\ \E written \in SUBSET decl[i] :
         /\ recorded' = recorded \union written
         /\ advanced' = IF LatchOnPrefix \/ written = decl[i]
                          THEN advanced \union {i}
                          ELSE advanced
    /\ UNCHANGED <<decl, destroyed, breach>>

(***************************************************************************)
(* An instance destroys the material of a type it does not itself declare  *)
(* retained, if the gate lets it. An instance always spares its own        *)
(* declarations, so the hazard is only ever about OTHER instances.         *)
(*                                                                         *)
(* The same step records whether the hazard was live AT THAT INSTANT: some *)
(* other instance declared this type AND had already recorded its          *)
(* declarations, so the record was carrying the very information that      *)
(* should have stopped this destruction.                                   *)
(***************************************************************************)
(***************************************************************************)
(* THE RULED ALTERNATIVE, modelled at DESIGN time so the model checks the  *)
(* fix rather than restating an implementation that does not exist yet.    *)
(*                                                                         *)
(* Spare the UNION of this instance's own declarations and the record's    *)
(* live set, instead of refusing everything when the record holds          *)
(* something this instance does not. A stale instance then OVER-SPARES one *)
(* type rather than UNDER-DESTROYING it, and -- the half that matters for  *)
(* liveness -- it still makes progress on every other type, where          *)
(* containment-refusal withholds the whole erasure.                        *)
(*                                                                         *)
(* It is a PER-TYPE decision. Containment is a whole-instance gate: one    *)
(* unrecognised pair in the record stops every destruction. That asymmetry *)
(* is the liveness defect, and it is why a rollback withholds forever.     *)
(***************************************************************************)
MayDestroyType(i, t) ==
    IF SpareOnUnion
      THEN t \notin recorded
      ELSE MayDestroy(i)

Destroy(i) ==
    /\ \E t \in Types :
         /\ t \notin decl[i]
         /\ t \notin destroyed
         /\ MayDestroyType(i, t)
         /\ destroyed' = destroyed \union {t}
         /\ breach' = IF \E j \in advanced : t \in decl[j]
                        THEN breach \union {t}
                        ELSE breach
    /\ UNCHANGED <<decl, recorded, advanced>>

Next ==
    \/ \E i \in Instances : Advance(i)
    \/ \E i \in Instances : Destroy(i)

Spec == Init /\ [][Next]_vars

(***************************************************************************)
(* SAFETY. No type's material is destroyed while the record already        *)
(* carried a live declaration of it from an instance that had advanced.    *)
(*                                                                         *)
(* WHY IT IS A HISTORY VARIABLE AND NOT A STATE PREDICATE. The obvious     *)
(* phrasing -- "nothing destroyed is declared by an advanced instance" --  *)
(* is VIOLATED BY THE SHIPPED DESIGN, and correctly so: an instance may    *)
(* advance AFTER a destruction that was legitimate when it happened. That  *)
(* is the published window, and it is a property of the problem rather     *)
(* than of this design. Before any instance has recorded anything, "the    *)
(* pair was declared and nothing recorded it" and "the pair was never      *)
(* declared" differ in no variable any process can observe, so no          *)
(* predicate over the record can separate them.                           *)
(*                                                                         *)
(* So the invariant is evaluated where the decision is made. What the      *)
(* mechanism buys is everything after the first advance, and this states   *)
(* that property exactly -- no stronger, which would make the shipped arm  *)
(* red for an honest reason, and no weaker.                               *)
(***************************************************************************)
(***************************************************************************)
(* IS THE SHIPPED ARM VACUOUS? NO -- and this suite asks, because it has    *)
(* retired an arm for the opposite shape.                                   *)
(*                                                                          *)
(* `breach` is never written under the shipped configuration. That is the    *)
(* theorem, not an artefact of a disabled action: if an instance j has       *)
(* advanced then decl[j] is contained in `recorded`, `recorded` only grows,  *)
(* and a destroyer i passed `recorded \subseteq decl[i]`, so t would have to *)
(* be in decl[i] -- which Destroy forbids.                                  *)
(*                                                                          *)
(* The distinction from a vacuous arm is WHICH action writes the variable.   *)
(* SubjectKeyObligationPartition retired a green arm whose recording         *)
(* variable was written only by an action a constant had switched OFF, so no *)
(* design could make it fail. Here the writer is Destroy, which is enabled   *)
(* in every arm; whether its branch fires depends on the PREDICATE and the   *)
(* LATCH, which are the things under test, and two arms do fire it. The      *)
(* non-vacuity evidence is those two RED arms, never this comment.          *)
(*                                                                          *)
(* ADEQUACY. The diameter MOVES with the instance count -- 5 with one        *)
(* instance, 7 with two -- so interleaving between instances is exercised    *)
(* rather than granted. Contrast EventStoreGlobalPosition, whose shipped arm *)
(* GRANTS serialisation and whose diameter does not move with the writer     *)
(* count: there the premise does the work. Nothing is granted here.          *)
(***************************************************************************)

(***************************************************************************)
(* READ THE NAME NARROWLY. This does NOT say "no retained data is          *)
(* destroyed". It says no retained data is destroyed WHILE THE RECORD KNEW: *)
(* breach is only accumulated when some other instance had ALREADY         *)
(* advanced, so what this establishes is that the gate never ignores       *)
(* information the record was actually carrying.                           *)
(*                                                                         *)
(* That is a real property and it is not the consumer-facing one. The two  *)
(* diverge exactly where nothing has advanced at all, and                  *)
(* InvNoDeclaredTypeDestroyed below is the wider statement.                *)
(***************************************************************************)
InvNoRetainedDestroyed == breach = {}

(***************************************************************************)
(* THE CONSUMER-FACING SAFETY PROPERTY, AND THE SHIPPED CONFIGURATION DOES *)
(* NOT HOLD IT. A type is retained if ANY live instance's code declares it, *)
(* whether or not that instance ever reached the record. Destroying such a *)
(* type is the harm, and the record's state is a detail of the mechanism   *)
(* rather than part of the obligation.                                     *)
(*                                                                         *)
(* The _R_AllDecl arm checks this against the shipped predicate and its    *)
(* REQUIRED ANSWER IS A VIOLATION, because the trajectory below is         *)
(* reachable and is a live defect:                                         *)
(*                                                                         *)
(*   1. i2 declares tA. Nothing advances -- there is no trigger for the    *)
(*      advance unless the deployment also runs the scheduler.             *)
(*   2. recorded = {}, so recorded \subseteq decl[i1] holds TRIVIALLY.     *)
(*   3. i1 does not declare tA, so the gate lets it destroy tA.            *)
(*   4. tA is gone irreversibly. advanced = {}, so breach stays EMPTY and  *)
(*      InvNoRetainedDestroyed still HOLDS.                                *)
(*                                                                         *)
(* So the narrower invariant is blind to this by construction, which is    *)
(* why this one exists rather than being folded into it. Two invariants,   *)
(* two arms, because they fail for different reasons and an arm that could *)
(* report either would attribute neither.                                  *)
(*                                                                         *)
(* WHAT MAKES IT GO GREEN IS NOT THE UNION PREDICATE, and the correction  *)
(* matters because this block said otherwise. SUPERSEDED: "What makes it  *)
(* go green is a predicate that spares the UNION of this instance's       *)
(* declarations and the record's live set". That predicate is modelled    *)
(* below as SpareOnUnion and was WITHDRAWN by the requirements owner the  *)
(* same day it was ruled: sparing per type at the key level while the     *)
(* contributors tombstone rows on the LOCAL registry spares a key whose   *)
(* data is already deleted.                                              *)
(*                                                                        *)
(* The shipped direction is a WHOLE-REQUEST withhold by a stale instance, *)
(* which is outside this module's state space -- there is no contributor  *)
(* or row dimension here, so no arm in this file can speak to key/row     *)
(* alignment. Do not read a green run as covering it.                     *)
(*                                                                        *)
(* So this arm stays a mechanised defect permanently. It is not awaiting  *)
(* a predicate that will flip it to hold.                                 *)
(***************************************************************************)
DeclaredByAnyInstance == UNION { decl[i] : i \in Instances }

InvNoDeclaredTypeDestroyed == destroyed \intersect DeclaredByAnyInstance = {}

(***************************************************************************)
(* NON-VACUITY, checked as an invariant whose REQUIRED ANSWER IS A         *)
(* VIOLATION. A gate that refused every destruction would satisfy the      *)
(* safety invariant above and erase nothing -- which is its own            *)
(* regulator's finding, since an erasure never performed is a subject      *)
(* never erased. This asserts destruction never happens, so the arm MUST   *)
(* report it violated.                                                     *)
(***************************************************************************)
InvNothingIsEverDestroyed == destroyed = {}

=============================================================================
