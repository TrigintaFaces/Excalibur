------------------------ MODULE SnapshotErasureFence ------------------------
EXTENDS Naturals, TLC

(***************************************************************************)
(* SCOPE: read this before citing any result from this model.              *)
(*                                                                         *)
(* STATUS: a DESIGN-TIME model. The fence it describes is NOT BUILT. It was *)
(* written before the implementation so that it checks the design rather    *)
(* than restating code. No rung is discharged by it.                        *)
(*                                                                          *)
(* WHAT IS MODELLED. One snapshot store holding at most one row per         *)
(* aggregate key. Two keys: one that an erasure fences, one that is never   *)
(* erased. Two writers, each of which captures a version to write and later *)
(* attempts a save, with no bound on the delay between the two. One erasure *)
(* that writes the fence at the erased key. A retention sweep that may      *)
(* delete rows at any time. A reader.                                       *)
(*                                                                          *)
(* THE CLAIM (NoPayloadAfterFence). Once the store's fence step for the     *)
(* erased key has returned, that key never holds a payload-bearing row      *)
(* again, whatever a writer captured before the fence and however late it   *)
(* saves.                                                                   *)
(*                                                                          *)
(* THE SEAM THIS CORRESPONDS TO: the save statement of each snapshot store  *)
(* (ISnapshotStore.SaveSnapshotAsync in every provider), the two delete     *)
(* members, GetLatestSnapshotAsync, and the snapshot step of the event      *)
(* store's erasure contributor.                                             *)
(*                                                                          *)
(* WHAT IS ABSTRACTED AWAY, each a place the model can be wrong about the   *)
(* code:                                                                    *)
(*   - Each store step is ONE atomic, linearizable action on one key. That  *)
(*     is an ASSUMPTION about every provider, not something shown here. A   *)
(*     provider whose save is a read followed by a write, a multi-region    *)
(*     store resolving by last writer, or a cache that evicts, is outside   *)
(*     the model.                                                           *)
(*   - Every writer and the erasure address the same physical store and the *)
(*     same key. THIS IS TRUE HERE BY NAMING: the invariant is stated on    *)
(*     the key called "erased", so the model cannot see an erasure that     *)
(*     computes a different key from the writer (a different tenant term, a *)
(*     different store registration). If that happens in the code the fence *)
(*     lands on a row nobody writes and everything proved here is beside    *)
(*     the point. It must be shown on a real container with real            *)
(*     registration; no model discharges it.                                *)
(*   - Retention stands for EVERY way a row can disappear, and that         *)
(*     includes a store's own expiry: a time-to-live set by the save or by  *)
(*     the container. A fence written like any other row expires. The fence *)
(*     write must opt out of expiry in each store that has one.             *)
(*   - A store whose save reads and then writes under an etag or a          *)
(*     transaction is one step here only if its retry path re-tests the     *)
(*     marker after its re-read. That is a provider obligation, not shown.  *)
(*   - One row per key. A store keeping several snapshot versions per       *)
(*     aggregate is not represented.                                        *)
(*   - The event stream, its tombstone, and the read-side discard are       *)
(*     absent: the claim is about the snapshot store alone.                 *)
(*   - A restored backup is not modelled; it removes any fence.             *)
(*                                                                          *)
(* LIMITS.                                                                  *)
(*   - Two writers, versions 1..3, one fenced key. A defect needing more is *)
(*     invisible.                                                           *)
(*   - NO FAIRNESS: every result is a safety result. That a save to an      *)
(*     unerased key CAN succeed is shown by an arm whose required answer is *)
(*     a violation of OtherKeyNeverSaved; that is reachability, not         *)
(*     liveness.                                                            *)
(***************************************************************************)

CONSTANTS
    Mode,                \* "blind": a payload-less marker written unconditionally (the design)
                         \* "versioned": a tombstone at a version, written through the contended save
    SaveConditional,     \* TRUE: the save statement refuses a fenced row
    ConditionTestsMarker,\* TRUE: the refusal tests the marker; FALSE: it reuses the version guard
    VersionedWriteBlind, \* "versioned" mode only. TRUE: the tombstone is written unconditionally
    SaveReportsOutcome,  \* TRUE: a save says whether it stored; FALSE: returning normally means "saved"
    RetentionKeepsFence, \* TRUE: the delete members skip a fence row
    FenceInsertsOnAbsent,\* TRUE: the fence is written even when no row exists yet
    ReadHidesFence       \* TRUE: the latest-snapshot read returns nothing for a fence row

Keys == {"erased", "other"}
Writers == {"w1", "w2"}
MaxV == 3
FenceVersion == 2        \* only meaningful in "versioned" mode

VARIABLES kind, ver, fenceDone, readFence, wpc, wk, wv, wout, falseSaved

vars == <<kind, ver, fenceDone, readFence, wpc, wk, wv, wout, falseSaved>>

TypeOK ==
    /\ kind \in [Keys -> {"absent", "payload", "fenced"}]
    /\ ver \in [Keys -> 0..MaxV]
    /\ fenceDone \in BOOLEAN
    /\ readFence \in BOOLEAN
    /\ wpc \in [Writers -> {"idle", "loaded", "done"}]
    /\ wk \in [Writers -> Keys]
    /\ wv \in [Writers -> 0..MaxV]
    /\ wout \in [Writers -> {"none", "saved", "superseded", "refused"}]
    /\ falseSaved \in BOOLEAN

Init ==
    /\ kind = [k \in Keys |-> "absent"] /\ ver = [k \in Keys |-> 0]
    /\ fenceDone = FALSE /\ readFence = FALSE
    /\ wpc = [w \in Writers |-> "idle"] /\ wk = [w \in Writers |-> "erased"]
    /\ wv = [w \in Writers |-> 0]
    /\ wout = [w \in Writers |-> "none"] /\ falseSaved = FALSE

\* A writer captures what it will write. Nothing stops it holding that for any length of time.
WLoad(w, k, v) ==
    /\ wpc[w] = "idle"
    /\ wpc' = [wpc EXCEPT ![w] = "loaded"]
    /\ wk' = [wk EXCEPT ![w] = k]
    /\ wv' = [wv EXCEPT ![w] = v]
    /\ UNCHANGED <<kind, ver, fenceDone, readFence, wout, falseSaved>>

\* The store's save: one statement.
WSave(w) ==
    LET k == wk[w]
        blocked == SaveConditional /\ kind[k] = "fenced"
                   /\ ((Mode = "blind" /\ ConditionTestsMarker) \/ wv[w] <= ver[k])
        stale   == kind[k] = "payload" /\ wv[w] <= ver[k]
        outcome == IF ~SaveReportsOutcome THEN "saved"
                   ELSE IF blocked THEN "refused"
                   ELSE IF stale THEN "superseded" ELSE "saved"
    IN
    /\ wpc[w] = "loaded"
    /\ wpc' = [wpc EXCEPT ![w] = "done"]
    /\ wout' = [wout EXCEPT ![w] = outcome]
    /\ falseSaved' = (falseSaved \/ (outcome = "saved" /\ (blocked \/ stale)))
    /\ IF blocked \/ stale
          THEN UNCHANGED <<kind, ver>>
          ELSE /\ kind' = [kind EXCEPT ![k] = "payload"]
               /\ ver' = [ver EXCEPT ![k] = wv[w]]
    /\ UNCHANGED <<fenceDone, readFence, wk, wv>>

\* The erasure's snapshot step for the erased key. It returns either way.
Fence ==
    LET k == "erased" IN
    /\ ~fenceDone
    /\ fenceDone' = TRUE
    /\ IF Mode = "blind"
          THEN IF kind[k] = "absent" /\ ~FenceInsertsOnAbsent
                  THEN UNCHANGED <<kind, ver>>
                  ELSE /\ kind' = [kind EXCEPT ![k] = "fenced"]
                       /\ ver' = [ver EXCEPT ![k] = 0]
          ELSE \* written through the same conditional save a writer uses
               IF VersionedWriteBlind \/ kind[k] = "absent" \/ FenceVersion > ver[k]
                  THEN /\ kind' = [kind EXCEPT ![k] = "fenced"]
                       /\ ver' = [ver EXCEPT ![k] = FenceVersion]
                  ELSE UNCHANGED <<kind, ver>>
    /\ UNCHANGED <<readFence, wpc, wk, wv, wout, falseSaved>>

\* Either delete member, at any time.
Retention(k) ==
    /\ \/ kind[k] = "payload"
       \/ (kind[k] = "fenced" /\ ~RetentionKeepsFence)
    /\ kind' = [kind EXCEPT ![k] = "absent"]
    /\ ver' = [ver EXCEPT ![k] = 0]
    /\ UNCHANGED <<fenceDone, readFence, wpc, wk, wv, wout, falseSaved>>

Read(k) ==
    /\ kind[k] = "fenced" /\ ~ReadHidesFence /\ ~readFence
    /\ readFence' = TRUE
    /\ UNCHANGED <<kind, ver, fenceDone, wpc, wk, wv, wout, falseSaved>>

Next ==
    \/ \E w \in Writers : (\E k \in Keys, v \in 1..MaxV : WLoad(w, k, v)) \/ WSave(w)
    \/ Fence
    \/ \E k \in Keys : Retention(k) \/ Read(k)

Spec == Init /\ [][Next]_vars

\* Safety: after the fence step returned, the erased key never holds a payload again.
NoPayloadAfterFence == fenceDone => kind["erased"] # "payload"

\* A save that says "saved" stored its payload in that step. Today's contract returns normally
\* whether or not it stored, which is the arm that refutes this.
SavedMeansStored == ~falseSaved

\* A reader of the store never receives the fence row as a snapshot.
ReadNeverReturnsFence == ~readFence

\* Deliberately FALSE in the design: its violation is the witness that an unerased key still saves.
OtherKeyNeverSaved == kind["other"] = "absent"
=============================================================================
