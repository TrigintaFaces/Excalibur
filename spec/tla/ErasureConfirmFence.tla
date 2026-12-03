--------------------- MODULE ErasureConfirmFence ---------------------
EXTENDS TLC

(***************************************************************************)
(* SCOPE: read this before citing any result from this model.              *)
(*                                                                         *)
(* NO FAIRNESS CONDITION IS DECLARED. Spec is Init /\ [][Next]_vars with no *)
(* WF_ or SF_ conjunct, so stuttering forever is an admitted behaviour and   *)
(* THIS MODEL CANNOT REFUTE A LIVENESS PROPERTY. Every result it yields is a *)
(* SAFETY result. Do not cite it as evidence that anything eventually        *)
(* happens; a temporal "eventually" checked here passes vacuously.           *)
(*                                                                         *)
(* WHAT IS MODELLED. One key handle; the generations provisioned at it over *)
(* time; one erasure that stages an intent, destroys the handle, and then   *)
(* CONFIRMS. Between the destruction and the confirmation the handle may be *)
(* RE-PROVISIONED -- new material becomes live at the same name, which      *)
(* every cloud key manager we ship against permits.                        *)
(*                                                                         *)
(* WHAT IS ABSTRACTED AWAY. Timing, retries, the scheduler, ledger          *)
(* durability (that is KeyDestructionLedger), multiple handles, concurrent  *)
(* erasures, and tenancy. Nothing here says anything about those.           *)
(*                                                                         *)
(* WHICH SEAM IT CLAIMS TO CORRESPOND TO.                                  *)
(*   ErasureService.cs:1726 reads the staged generations back              *)
(*   ErasureService.cs:1730-1734 then asks IsKeyDestroyedAsync(keyId),     *)
(*     which is a question about the HANDLE                                *)
(*   IKeyDestructionStatusProvider.cs:78 is the whole contract: ONE member, *)
(*     keyed on keyId, no generation parameter and no overload             *)
(*                                                                         *)
(* WHY THIS MODEL EXISTS, and it is not a restatement of the code. The     *)
(* contract DISCLAIMS the inference its caller draws, at                   *)
(* IKeyDestructionStatusProvider.cs:55-66: answering true asserts only that *)
(* the backend holds no recoverable copy of the handle NOW, and explicitly  *)
(* not that the material was destroyed. So a MONOTONE past-tense claim is   *)
(* gated on a NON-MONOTONE present-tense proxy. Whether that merely reads   *)
(* badly or admits a state the erasure cannot leave is a reachability       *)
(* question, and a state-space search answers it where reading cannot.      *)
(***************************************************************************)

CONSTANTS
    Gens,          \* the generations ever provisioned at this handle
    Staged,        \* the generations this erasure stages for destruction
    Reprovisions,  \* TRUE if the handle may acquire new live material after the destroy
    HandleScoped   \* TRUE models the SHIPPED contract (asks about the HANDLE);
                   \* FALSE models the widened one (asks about a NAMED GENERATION)

VARIABLES material, intents, confirmed, pc

vars == <<material, intents, confirmed, pc>>

TypeOK ==
    /\ material \in [Gens -> {"live", "destroyed"}]
    /\ intents \subseteq Gens
    /\ confirmed \in BOOLEAN
    /\ pc \in {"start", "staged", "destroyed", "reprovisioned", "done"}

Init ==
    /\ material = [g \in Gens |-> "live"]
    /\ intents = {}
    /\ confirmed = FALSE
    /\ pc = "start"

Stage ==
    /\ pc = "start"
    /\ intents' = Staged
    /\ UNCHANGED <<material, confirmed>>
    /\ pc' = "staged"

\* The destruction takes every generation CURRENTLY live at the handle, irreversibly.
Destroy ==
    /\ pc = "staged"
    /\ material' = [g \in Gens |-> "destroyed"]
    /\ UNCHANGED <<intents, confirmed>>
    /\ pc' = "destroyed"

(***************************************************************************)
(* THE STEP THE EXISTING MODEL DOES NOT HAVE. A handle is a NAME, and a key *)
(* manager will provision new material at a name whose previous material is *)
(* gone. Nothing in the erasure owns that name afterwards.                 *)
(***************************************************************************)
Reprovision ==
    /\ pc = "destroyed"
    /\ Reprovisions
    /\ \E g \in Gens :
        /\ g \notin intents
        /\ material' = [material EXCEPT ![g] = "live"]
    /\ UNCHANGED <<intents, confirmed>>
    /\ pc' = "reprovisioned"

(***************************************************************************)
(* THE TWO QUESTIONS. HandleScoped is what the shipped contract can be      *)
(* asked. The widened form asks what the claim actually needs.             *)
(***************************************************************************)
HandleHasNoRecoverableCopy == \A g \in Gens : material[g] = "destroyed"
EveryStagedGenerationIsDestroyed == \A g \in intents : material[g] = "destroyed"

ConfirmPredicate ==
    IF HandleScoped THEN HandleHasNoRecoverableCopy ELSE EveryStagedGenerationIsDestroyed

Confirm ==
    /\ pc \in {"destroyed", "reprovisioned"}
    /\ ConfirmPredicate
    /\ confirmed' = TRUE
    /\ UNCHANGED <<material, intents>>
    /\ pc' = "done"

Done == pc = "done" /\ UNCHANGED vars

\* A state the erasure cannot leave. Kept as an explicit step so the runner's -deadlock
\* flag does not convert a stall into a deadlock report before the invariant is evaluated.
Stuck ==
    /\ pc \in {"destroyed", "reprovisioned"}
    /\ ~ConfirmPredicate
    /\ UNCHANGED vars

Next == Stage \/ Destroy \/ Reprovision \/ Confirm \/ Done \/ Stuck

Spec == Init /\ [][Next]_vars

(***************************************************************************)
(* THE PROPERTY. Monotonicity as a SAFETY invariant rather than a temporal  *)
(* one, so the same apparatus checks it as every other arm here.           *)
(*                                                                         *)
(* Generation g is irrecoverable is MONOTONE: once true it stays true,      *)
(* because destruction is irreversible for that generation and material     *)
(* re-created at the same NAME cannot decrypt ciphertext written under the  *)
(* old one. So once every staged generation is destroyed the erasure has    *)
(* done what Article 17 asks, and the confirm MUST be able to proceed. If   *)
(* it cannot, the request is stuck forever -- and the stall writes NO       *)
(* ledger row, so the subject reads fail with no certificate and no         *)
(* tombstone.                                                              *)
(***************************************************************************)
InvConfirmableOnceStagedMaterialIsGone ==
    (pc \in {"destroyed", "reprovisioned"} /\ EveryStagedGenerationIsDestroyed)
        => ConfirmPredicate

\* The safety direction, which must NOT be traded away to obtain the above.
InvNeverConfirmWithLiveStagedMaterial ==
    confirmed => EveryStagedGenerationIsDestroyed

(***************************************************************************)
(* LIMITS. Read before citing.                                             *)
(*                                                                         *)
(* 1. ONE handle, ONE erasure. A second erasure racing this one is NOT      *)
(*    modelled and nothing here speaks to it.                              *)
(* 2. The ledger is absent. Whether a confirmation is DURABLY recorded is   *)
(*    the question KeyDestructionLedger answers, not this one.             *)
(* 3. The monotonicity argument rests on a CRYPTOGRAPHIC premise this model *)
(*    cannot check -- that material re-created at a name cannot decrypt     *)
(*    ciphertext written under the destroyed generation. True of every      *)
(*    provider we ship against; an ASSUMPTION here, not a result.          *)
(* 4. A violation establishes that a REACHABLE state blocks the confirm. It *)
(*    says nothing about how likely re-provisioning is in a deployment.    *)
(***************************************************************************)
=============================================================================
