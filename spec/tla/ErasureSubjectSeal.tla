------------------------- MODULE ErasureSubjectSeal -------------------------
EXTENDS Naturals, FiniteSets, TLC

(***************************************************************************)
(* SCOPE: read this before citing any result from this model.              *)
(*                                                                         *)
(* STATUS: a DESIGN-TIME model. The mechanism it describes is NOT BUILT.    *)
(* It was written before the implementation so that it checks the design   *)
(* rather than restating code. Nothing here is evidence about shipped       *)
(* behaviour, and no rung is discharged by it.                              *)
(*                                                                          *)
(* WHAT IS MODELLED. One data subject of one owner. Two key handles, each   *)
(* holding at most one live key generation at a time. Two writers that      *)
(* provision a key and then encrypt under it. Two erasers, each making TWO   *)
(* sealed passes: a first pass that enumerates, destroys and releases its    *)
(* seal without certifying, or stops early at any point, and a final pass    *)
(* that enumerates, destroys and certifies. The erasure                      *)
(* store holds: the subject's epoch, who holds its seal, and one mint row   *)
(* per handle. The key store holds the live generation of each handle.      *)
(*                                                                          *)
(* THE CLAIM (CertifiedOverNothingLive). When an eraser writes its          *)
(* completion, every key generation whose provisioning had been VALIDATED   *)
(* before that instant has a destruction record. A certificate therefore    *)
(* never covers material a writer was told it could use.                    *)
(*                                                                          *)
(* THE SEAM THIS CORRESPONDS TO (the statements a build must make atomic):  *)
(*   Seal      one conditional update beside the request claim, issued      *)
(*             TWICE per erasure (before each destruction pass),            *)
(*             ErasureService.ClaimForExecutionAsync and the store          *)
(*             statement behind it                                          *)
(*   Validate  SubjectKeyManager, after the key store's create-if-absent    *)
(*             and in place of the mint confirmation that fails open        *)
(*   Release   one conditional update at the end of the first pass and on   *)
(*             every early exit from either pass; the holder's seal only    *)
(*   Destroy   a seal re-read immediately before each key-store delete      *)
(*   Certify   the completion write, RecordCompletionAsync in each provider *)
(*                                                                          *)
(* WHAT IS ABSTRACTED AWAY, each a place the model can be wrong about the   *)
(* code:                                                                    *)
(*   - Destruction is GENERATION-scoped here; every key-store delete in    *)
(*     the code is by HANDLE. An eraser that enumerated while it held the   *)
(*     seal and destroys after losing it removes, in the code, whatever     *)
(*     generation the handle then holds. That window is one key-store call  *)
(*     wide, is NOT in this model, and is not excluded by anything here.    *)
(*     What the model DOES cover is the wider form: an eraser that lost its *)
(*     seal taking a FRESH enumeration. The enumerate step presents the     *)
(*     seal for that reason, and the arm without it is refuted.             *)
(*   - The eraser enumerates the KEY STORE, whole, in one step. The code    *)
(*     enumerates ledger rows and asks the provider once per handle, so the *)
(*     write-ahead rule (row before key) is assumed here, not checked.      *)
(*   - A handle holds ONE live generation. A provider without an atomic     *)
(*     create can leave two resolvable versions of one handle; the code     *)
(*     stages one and deletes the handle whole, so a validated generation   *)
(*     can lose its material with no destruction record. Not representable  *)
(*     here.                                                                *)
(*   - WRead is one step: seal test, epoch read and row insert. A build     *)
(*     that issues them as separate statements is outside this model.       *)
(*   - An erasure has TWO sealed passes: a first destruction pass that      *)
(*     releases its seal without certifying, and a final pass that         *)
(*     certifies. What runs between them (the contributors) is not         *)
(*     modelled beyond the fact that the subject is unsealed there.        *)
(*   - Destroying the enumerated set is one step. Per-key interleavings,    *)
(*     and with them the legal-hold window, are not modelled.               *)
(*   - Seal expiry is a nondeterministic takeover, bounded to one. No clock *)
(*     is modelled; the claim must not depend on one, and it does not.      *)
(*   - Every store step is atomic and durable. A provider whose statement   *)
(*     is not one atomic conditional write is outside this model.           *)
(*   - Snapshots, legal holds, retention and the confirm-after-purge window *)
(*     are absent.                                                          *)
(*   - Each writer provisions once and each eraser runs once.               *)
(*                                                                          *)
(* LIMITS.                                                                  *)
(*   - Two handles, two generations per handle, two writers, two erasers.   *)
(*     A defect needing more of any of these is invisible. In particular,   *)
(*     two generations against up to four destruction passes cuts off any   *)
(*     history that provisions one handle a third time.                     *)
(*   - An eraser whose first pass is taken over can never release and so    *)
(*     never reaches its final pass. Completes is "SOME eraser certifies",   *)
(*     so one request starving is invisible, and there is no action for a   *)
(*     request resuming after its own seal lapsed.                          *)
(*   - Takeover is bounded to one and no holder ever stops, so "a dead      *)
(*     holder is eventually replaced" is unchecked.                         *)
(*   - The seal test on the ENUMERATE step is NOT load-bearing in this      *)
(*     model once the delete re-reads the seal: the arm without it holds   *)
(*     every property. It was load-bearing before the delete was fenced.   *)
(*     The build keeps it (the staged rows it writes are fenced for their  *)
(*     own reason), but nothing here is evidence for it.                   *)
(*   - Only Release and Certify clear a seal here. Every other way out of   *)
(*     a pass in the code must release explicitly; that is an obligation on *)
(*     the build, shown by its own arms, not by this model.                 *)
(*   - Liveness (Completes) is checked with weak fairness on the           *)
(*     DISJUNCTION of eraser steps. A seal holder that stops forever is     *)
(*     therefore never a behaviour, and Completes says NOTHING about a      *)
(*     crashed holder being replaced; no crash action exists. Writers get   *)
(*     no fairness, so a writer may stop anywhere: that is how a dead       *)
(*     writer is represented. The property says an erasure completes when   *)
(*     writers are finite and some eraser keeps stepping. It says NOTHING   *)
(*     about a subject under unbounded writes: writers here are bounded.    *)
(*   - Adopt does no SAFETY work in this model. It exists for liveness      *)
(*     only, and validation does not consult it.                            *)
(*   - The seal term in the writer's validate step is not shown to be       *)
(*     load-bearing for safety on its own; the epoch term is (arm           *)
(*     Seal_NoEpoch). The refusal at WRead is what liveness needs.          *)
(*   - Validation mode "abandon-only" (an age bound with a mint mark that   *)
(*     fails open) is not a separate arm: with a fail-open mark it is the   *)
(*     same writer as mode "none".                                          *)
(***************************************************************************)

CONSTANTS
    Mode,                \* "epoch" (the design) | "sealOnly" | "none" | "insertBump" (the earlier fence)
    CertifyConditional,  \* TRUE: the completion write requires the seal at the eraser's epoch
    UnsealAny,           \* TRUE: the completion write clears the seal whoever holds it
    EnumerateSealed,     \* TRUE: the enumerate-and-stage statement presents the seal
    FirstPassSealed,     \* TRUE: the first destruction pass runs under the seal too
    DestroySealed,       \* TRUE: the seal is re-read immediately before each key-store delete
    Adopt                \* TRUE: a sealed eraser abandons mint intents that never completed

Handles == {"h1", "h2"}
Writers == {"w1", "w2"}
Erasers == {"e1", "e2"}
MaxGen  == 2
Nobody  == "nobody"

VARIABLES
    epoch, sealedBy, steals,      \* erasure store: the subject
    ver,                          \* erasure store: the counter the earlier fence relied on
    row,                          \* erasure store: mint row per handle
    live, nextGen,                \* key store
    cipher, destroyed,            \* what exists, and what has a destruction record
    validated,                    \* ghost: generations a writer was told it may use
    validatedDead,                \* ghost: a writer was told it may use a destroyed generation
    wpc, wEp, wH, wG,             \* writers
    epc, eEp, eSet, eVer,         \* erasers
    certSnap                      \* ghost: `validated` at the instant of each completion

vars == <<epoch, sealedBy, steals, ver, row, live, nextGen, cipher, destroyed, validated, validatedDead,
          wpc, wEp, wH, wG, epc, eEp, eSet, eVer, certSnap>>

Gens == Handles \X (1..MaxGen)

TypeOK ==
    /\ epoch \in Nat
    /\ sealedBy \in Erasers \cup {Nobody}
    /\ steals \in 0..1
    /\ ver \in Nat
    /\ row \in [Handles -> {"none", "intent", "minted", "abandoned"}]
    /\ live \in [Handles -> 0..MaxGen]
    /\ nextGen \in [Handles -> 0..MaxGen]
    /\ cipher \subseteq Gens
    /\ destroyed \subseteq Gens
    /\ validated \subseteq Gens
    /\ validatedDead \in BOOLEAN
    /\ wpc \in [Writers -> {"idle", "read", "created", "valid", "done"}]
    /\ epc \in [Erasers -> {"idle", "sealed", "enumerated", "destroyed", "released",
                             "sealed2", "enumerated2", "destroyed2", "certified"}]

Init ==
    /\ epoch = 0 /\ sealedBy = Nobody /\ steals = 0 /\ ver = 0
    /\ row = [h \in Handles |-> "none"]
    /\ live = [h \in Handles |-> 0] /\ nextGen = [h \in Handles |-> 0]
    /\ cipher = {} /\ destroyed = {} /\ validated = {} /\ validatedDead = FALSE
    /\ wpc = [w \in Writers |-> "idle"] /\ wEp = [w \in Writers |-> 0]
    /\ wH = [w \in Writers |-> "h1"] /\ wG = [w \in Writers |-> 0]
    /\ epc = [e \in Erasers |-> "idle"] /\ eEp = [e \in Erasers |-> 0]
    /\ eSet = [e \in Erasers |-> {}] /\ eVer = [e \in Erasers |-> 0]
    /\ certSnap = [e \in Erasers |-> {}]

----------------------------------------------------------------------------
(* Writers *)

\* Record the intent and read the subject's epoch. In the design a sealed subject refuses here.
WRead(w, h) ==
    /\ wpc[w] = "idle"
    /\ (Mode = "epoch" => sealedBy = Nobody)
    /\ wpc' = [wpc EXCEPT ![w] = "read"]
    /\ wEp' = [wEp EXCEPT ![w] = epoch]
    /\ wH' = [wH EXCEPT ![w] = h]
    /\ IF row[h] \in {"none", "abandoned"}
          THEN row' = [row EXCEPT ![h] = "intent"] /\ ver' = ver + 1
          ELSE UNCHANGED <<row, ver>>      \* an existing row is left as it is: nothing moves
    /\ UNCHANGED <<epoch, sealedBy, steals, live, nextGen, cipher, destroyed, validated, validatedDead, wG,
                   epc, eEp, eSet, eVer, certSnap>>

\* The key store's create-if-absent. It knows nothing about the erasure store.
WCreate(w) ==
    LET h == wH[w] IN
    /\ wpc[w] = "read"
    /\ IF live[h] = 0
          THEN /\ nextGen[h] < MaxGen
               /\ nextGen' = [nextGen EXCEPT ![h] = @ + 1]
               /\ live' = [live EXCEPT ![h] = nextGen[h] + 1]
               /\ wG' = [wG EXCEPT ![w] = nextGen[h] + 1]
          ELSE /\ wG' = [wG EXCEPT ![w] = live[h]]
               /\ UNCHANGED <<live, nextGen>>
    /\ wpc' = [wpc EXCEPT ![w] = "created"]
    /\ UNCHANGED <<epoch, sealedBy, steals, ver, row, cipher, destroyed, validated, validatedDead, wEp, wH,
                   epc, eEp, eSet, eVer, certSnap>>

\* One conditional statement in the erasure store. Failing it returns no key to the caller.
WValidate(w) ==
    LET h == wH[w]
        ok == \/ Mode \in {"none", "insertBump"}
              \/ (Mode = "sealOnly" /\ sealedBy = Nobody)
              \/ (Mode = "epoch" /\ epoch = wEp[w] /\ sealedBy = Nobody)
    IN
    /\ wpc[w] = "created"
    /\ IF ok
          THEN /\ validated' = validated \cup {<<h, wG[w]>>}
               /\ validatedDead' = (validatedDead \/ <<h, wG[w]>> \in destroyed)
               /\ wpc' = [wpc EXCEPT ![w] = "valid"]
               /\ IF row[h] \in {"intent", "abandoned"}
                     THEN row' = [row EXCEPT ![h] = "minted"] /\ ver' = ver + 1
                     ELSE UNCHANGED <<row, ver>>
          ELSE \* Refused: the writer clears its own intent, so a refusal never costs an adoption.
               /\ wpc' = [wpc EXCEPT ![w] = "done"]
               /\ row' = [row EXCEPT ![h] = IF @ = "intent" THEN "abandoned" ELSE @]
               /\ UNCHANGED <<validated, validatedDead, ver>>
    /\ UNCHANGED <<epoch, sealedBy, steals, live, nextGen, cipher, destroyed, wEp, wH, wG,
                   epc, eEp, eSet, eVer, certSnap>>

WEncrypt(w) ==
    /\ wpc[w] = "valid"
    /\ cipher' = cipher \cup {<<wH[w], wG[w]>>}
    /\ wpc' = [wpc EXCEPT ![w] = "done"]
    /\ UNCHANGED <<epoch, sealedBy, steals, ver, row, live, nextGen, destroyed, validated, validatedDead,
                   wEp, wH, wG, epc, eEp, eSet, eVer, certSnap>>

----------------------------------------------------------------------------
(* Erasers *)

TakeSeal(e) ==
    /\ epoch' = epoch + 1
    /\ sealedBy' = e
    /\ eEp' = [eEp EXCEPT ![e] = epoch + 1]
    /\ epc' = [epc EXCEPT ![e] = IF epc[e] = "idle" THEN "sealed" ELSE "sealed2"]

\* An erasure seals twice: once for its first destruction pass, once for its final pass.
CanSeal(e) == epc[e] \in {"idle", "released"}

ESeal(e) ==
    /\ CanSeal(e) /\ sealedBy = Nobody
    /\ (epc[e] = "idle" => FirstPassSealed)
    /\ TakeSeal(e)
    /\ UNCHANGED <<steals, ver, row, live, nextGen, cipher, destroyed, validated, validatedDead,
                   wpc, wEp, wH, wG, eSet, eVer, certSnap>>

\* A lapsed seal taken over. No clock: any held seal may be taken, once.
ESteal(e) ==
    /\ CanSeal(e) /\ sealedBy \notin {Nobody, e} /\ steals = 0
    /\ (epc[e] = "idle" => FirstPassSealed)
    /\ TakeSeal(e)
    /\ steals' = 1
    /\ UNCHANGED <<ver, row, live, nextGen, cipher, destroyed, validated, validatedDead,
                   wpc, wEp, wH, wG, eSet, eVer, certSnap>>

EEnumerate(e) ==
    LET adopted == [h \in Handles |->
                        IF Adopt /\ sealedBy = e /\ row[h] = "intent" THEN "abandoned" ELSE row[h]]
    IN
    /\ epc[e] \in {"sealed", "sealed2"}
    /\ (EnumerateSealed => (sealedBy = e /\ epoch = eEp[e]))
    /\ eSet' = [eSet EXCEPT ![e] = {<<h, live[h]>> : h \in {x \in Handles : live[x] # 0}}]
    /\ row' = adopted
    /\ eVer' = [eVer EXCEPT ![e] = ver]
    /\ epc' = [epc EXCEPT ![e] = IF epc[e] = "sealed" THEN "enumerated" ELSE "enumerated2"]
    /\ UNCHANGED <<epoch, sealedBy, steals, ver, live, nextGen, cipher, destroyed, validated, validatedDead,
                   wpc, wEp, wH, wG, eEp, certSnap>>

\* The key store takes no token from the erasure store. The eraser therefore re-reads its seal
\* immediately before the delete. That is a check followed by an external act: here it is one
\* step, in the code one key-store call per key can still follow a lost seal.
EDestroy(e) ==
    /\ epc[e] \in {"enumerated", "enumerated2"}
    /\ (DestroySealed => (sealedBy = e /\ epoch = eEp[e]))
    /\ destroyed' = destroyed \cup eSet[e]
    /\ live' = [h \in Handles |-> IF <<h, live[h]>> \in eSet[e] THEN 0 ELSE live[h]]
    /\ epc' = [epc EXCEPT ![e] = IF epc[e] = "enumerated" THEN "destroyed" ELSE "destroyed2"]
    /\ UNCHANGED <<epoch, sealedBy, steals, ver, row, nextGen, cipher, validated, validatedDead,
                   wpc, wEp, wH, wG, eEp, eSet, eVer, certSnap>>

\* End of the first pass: the holder releases its seal WITHOUT a certificate, so the contributors
\* run unsealed. The epoch does not move here; it moves on the next seal. A first pass that lost its
\* seal cannot release and stops. The release is allowed from ANY first-pass state, because a
\* real pass stops early on a hold, a refusal or a failed delete, with generations it enumerated
\* still live.
ERelease(e) ==
    /\ epc[e] \in {"sealed", "enumerated", "destroyed"} /\ sealedBy = e
    /\ sealedBy' = Nobody
    /\ epc' = [epc EXCEPT ![e] = "released"]
    /\ UNCHANGED <<epoch, steals, ver, row, live, nextGen, cipher, destroyed, validated, validatedDead,
                   wpc, wEp, wH, wG, eEp, eSet, eVer, certSnap>>

\* The shortcut the code had: a first destruction pass that takes no seal. One step: it enumerates
\* what is live and destroys it, and no epoch moves.
EFirstPassUnsealed(e) ==
    /\ ~FirstPassSealed /\ epc[e] = "idle"
    /\ destroyed' = destroyed \cup {<<h, live[h]>> : h \in {x \in Handles : live[x] # 0}}
    /\ live' = [h \in Handles |-> 0]
    /\ epc' = [epc EXCEPT ![e] = "released"]
    /\ UNCHANGED <<epoch, sealedBy, steals, ver, row, nextGen, cipher, validated, validatedDead,
                   wpc, wEp, wH, wG, eEp, eSet, eVer, certSnap>>

ECertify(e) ==
    /\ epc[e] = "destroyed2"
    /\ \A h \in Handles : row[h] # "intent"
    /\ (CertifyConditional => (sealedBy = e /\ epoch = eEp[e]))
    /\ (Mode = "insertBump" => ver = eVer[e])
    /\ certSnap' = [certSnap EXCEPT ![e] = validated]
    /\ epc' = [epc EXCEPT ![e] = "certified"]
    /\ sealedBy' = IF UnsealAny \/ sealedBy = e THEN Nobody ELSE sealedBy
    /\ UNCHANGED <<epoch, steals, ver, row, live, nextGen, cipher, destroyed, validated, validatedDead,
                   wpc, wEp, wH, wG, eEp, eSet, eVer>>

----------------------------------------------------------------------------

WNext == \E w \in Writers : (\E h \in Handles : WRead(w, h)) \/ WCreate(w) \/ WValidate(w) \/ WEncrypt(w)
ENext == \E e \in Erasers : ESeal(e) \/ ESteal(e) \/ EEnumerate(e) \/ EDestroy(e) \/ ERelease(e)
                             \/ EFirstPassUnsealed(e) \/ ECertify(e)
Next  == WNext \/ ENext

Spec == Init /\ [][Next]_vars /\ WF_vars(ENext)

\* Safety. The snapshot is taken at the completion write, and `destroyed` only grows.
CertifiedOverNothingLive ==
    \A e \in Erasers : epc[e] = "certified" => certSnap[e] \subseteq destroyed

\* A writer is never told it may use a generation that already has a destruction record.
\* Without this the certificate invariant alone is satisfied by a design in which a writer's
\* new data reads back as erased.
ValidatedIsLive == ~validatedDead

\* Ciphertext exists only under a generation a writer validated.
CipherOnlyUnderValidated == cipher \subseteq validated

\* Liveness, with fairness on erasers only and writers free to stop anywhere.
Completes == <>(\E e \in Erasers : epc[e] = "certified")
=============================================================================
