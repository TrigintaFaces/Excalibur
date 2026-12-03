--------------------------- MODULE DispatchContextFlow ---------------------------
(***************************************************************************)
(* THE DESIGN THIS MODULE DESCRIBES WAS WITHDRAWN ON 2026-11-27. DO NOT    *)
(* CITE IT FOR THE HANDLER CONTRACT. It models a context that reaches a    *)
(* handler as an EPOCH-CHECKED HANDLE. Three drafts of that design failed  *)
(* adversarial review, the last by recording another dispatch's lineage    *)
(* in the shipped configuration, and the handle was withdrawn in favour of *)
(* passing the context itself. See the ruling at the end of                *)
(* management/specs/dispatch-context-as-parameter-spec.md.                 *)
(*                                                                         *)
(* WHAT IS STILL TRUE HERE AND WORTH KEEPING: the arms that turn the       *)
(* handle OFF. A reviewer's run of this model's successor showed that the  *)
(* awaited guarantees hold with HandleChecked = FALSE, so they rest on     *)
(* pool exclusivity alone. No model of the replacement design exists yet.  *)
(*                                                                         *)
(* The text below is the third draft's own status, kept as written.        *)
(*                                                                         *)
(* STATUS: THIRD DRAFT, 2026-11-27. THE SECOND DRAFT WAS REVIEWED AND ITS  *)
(* CLAIMED ARMS DID NOT CHECK THE EPOCH MECHANISM AT ALL: all four claimed *)
(* invariants held with the handle check, the epoch bump and revocation    *)
(* removed together. This draft adds the invariants that mechanism owes    *)
(* (InvLateCheckRefused, InvEndedAmbientNull, InvNoWrongParent), each with *)
(* a mutant arm that reddens it. FOUR REVIEW FINDINGS ARE NOT YET FIXED    *)
(* AND ARE LISTED UNDER LIMITS. Do not cite this model as discharging R4.  *)
(*                                                                         *)
(* WHAT THE SHIPPED-CONFIGURATION ARM ESTABLISHES, IN ONE SENTENCE: with   *)
(* no accessor, an exclusive pool, no shared handler cell and no dispatch  *)
(* started on a context in use, code a dispatch awaits reads its own       *)
(* dispatch through the handle and is never refused, a handle check that   *)
(* begins after its dispatch ended never passes, and a child issued        *)
(* through a handle WHOSE CHECK AND ISSUE ARE ONE STEP is a child of its   *)
(* issuer. It establishes nothing about context-free dispatch.             *)
(*                                                                         *)
(* What was wrong with the first draft, so a reader can check this one     *)
(* against it: with the checked handle selected, its read actions recorded *)
(* a literal answer instead of resolving through the context's owner, so   *)
(* its HOLD arms held with the epoch bump, the revocation, the handle      *)
(* guard and the read check all removed. Here every read resolves through  *)
(* owners[c], and each mechanism is a constant that an arm turns off.      *)
(*                                                                         *)
(* SCOPE:                                                                  *)
(*                                                                         *)
(* WHAT IS MODELED. How code acting for one dispatch reads per-message     *)
(* state, and how a dispatch it issues acquires a parent, for the design   *)
(* in management/specs/dispatch-context-as-parameter-spec.md: the context  *)
(* reaches a handler as a HANDLE that compares an epoch, contexts are      *)
(* POOLED, and an ambient accessor exists only on a host that registers    *)
(* one. Read channels: the handle (check and use are separate steps unless *)
(* AtomicRead), the accessor (a reference to a context, inherited by a     *)
(* dispatch that does not publish its own), and a cell on a handler        *)
(* instance. Ways to start a dispatch: from outside, through a handle,     *)
(* context-free, and on a context that is already in use.                  *)
(*                                                                         *)
(* WRITTEN AT DESIGN TIME. No handler signature has changed. The seams it  *)
(* is meant to constrain when they are written or changed:                 *)
(*   src/Dispatch/Excalibur.Dispatch/Delivery/Dispatcher.cs                *)
(*       PushAmbientContext / PopAmbientContext and their call sites       *)
(*   src/Dispatch/Excalibur.Dispatch/DispatcherContextExtensions.cs        *)
(*       the context-free DispatchAsync overloads, rent and return         *)
(*   src/Dispatch/Excalibur.Dispatch/Delivery/MessageContextFactory.cs     *)
(*   src/Dispatch/Excalibur.Dispatch.Abstractions/MessageContext.cs        *)
(*       Reset, which is unlocked and multi-step                           *)
(*   src/Dispatch/Excalibur.Dispatch/MessageContextHolder.cs               *)
(*   src/Dispatch/Excalibur.Dispatch/MessageContextAccessor.cs             *)
(*       the accessor, including its public setter                         *)
(*                                                                         *)
(* WHAT IS ABSTRACTED AWAY.                                                *)
(*  - Threads and ExecutionContext. A "flow" is the code acting for one    *)
(*    dispatch. It is AWAITED while that dispatch is running, and stays    *)
(*    live after the dispatch ends only if it detached un-awaited work.    *)
(*  - Container resolution. Whether two dispatches share a handler         *)
(*    instance is the constant SharedCell.                                 *)
(*  - A read observes one of four things: its own dispatch, another        *)
(*    dispatch's state (which includes a freed or half-reset object), a    *)
(*    refusal, or the accessor's null. Which other dispatch is not kept.   *)
(*  - A root context is rented and returned to the pool when its dispatch  *)
(*    ends. A child's context is never returned. The epoch is bumped at    *)
(*    the end of EVERY dispatch, pooled or not: the design point taken is  *)
(*    that a handle is valid until its dispatch completes.                 *)
(*  - The handle check that guards StartViaHandle is one step. Only reads  *)
(*    are split into check and use.                                        *)
(*  - Background execution middleware, which publishes a snapshot, and the *)
(*    two other context pools in the tree, are not modeled.                *)
(*  - The tenant ambient is not modeled.                                   *)
(*                                                                         *)
(* LIMITS. Read these before citing any arm.                               *)
(*  - NOT FIXED, from the review of the second draft:                      *)
(*    (B) InvHandleChild holds only because StartViaHandle checks and      *)
(*        issues in ONE step. Split into two steps it is violated: un-     *)
(*        awaited work checks, its dispatch ends, it issues, and the new   *)
(*        message is recorded as a root. Read it as a claim about AWAITED  *)
(*        issuers only.                                                    *)
(*    (C) The epoch is bumped at the end of EVERY dispatch. A handler that *)
(*        awaits a dispatch ON ITS OWN context then has its handle refused *)
(*        when the inner dispatch ends. Bumping only at return to the pool *)
(*        is the alternative; no claimed invariant tells the two apart.    *)
(*        The bump point is not yet ruled and is not a constant here.      *)
(*    (D) AllowSharedContext also violates InvNoSpuriousRefusal (carried   *)
(*        as an arm), InvHandleChild and InvIntactFlowChild; the setter    *)
(*        also violates InvIntactFlowChild (carried as an arm).            *)
(*    (E) A caller-owned context reused sequentially cannot be expressed:  *)
(*        StartTop always rents. That is the case where the bump point     *)
(*        decides whether stale un-awaited work is detected at all.        *)
(*  - InvAwaitedReadOwn does not depend on the handle. It rests on pool    *)
(*    exclusivity and holds with the epoch check removed.                  *)
(*  - InvIntactFlowChild is claimed only where the accessor is registered. *)
(*    Without one, no flow is ever intact and it holds vacuously.          *)
(*  - InvDetachedReadRefused says "never observes another dispatch", not   *)
(*    "is refused".                                                        *)
(*  - FOUR INVARIANTS ARE VIOLATED BY THE DESIGN AS RULED AND ARE CARRIED  *)
(*    AS MUST-FAIL ARMS, NOT CLAIMED:                                      *)
(*      InvDetachedReadRefused -- un-awaited work that passed the handle   *)
(*        check and then races the context's return reads another          *)
(*        dispatch. The epoch check is detection, not a guarantee.         *)
(*      InvNoUndeclaredRoot -- a context-free dispatch with no ambient is  *)
(*        a new root although issued inside a dispatch (two arms).         *)
(*      InvAwaitedReadOwn under AllowAccessorSet -- the accessor has a     *)
(*        public setter, as IHttpContextAccessor does.                     *)
(*      InvAwaitedReadOwn under AllowSharedContext -- a caller can         *)
(*        dispatch a second message ON a context that is in use.           *)
(*  - "Null" from the accessor counts as an honest answer. The stronger    *)
(*    property, that no reader ever proceeds on nothing, is not modeled.   *)
(*  - Three dispatches, three contexts. A pass says the invariant holds in *)
(*    every reachable state of THIS model. It does not say code            *)
(*    corresponds to it; there is no such code yet.                        *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    D,                   \* dispatches
    C,                   \* contexts
    AccessorRegistered,  \* the host opted into the ambient accessor
    PublishMode,         \* "all" | "none" | "some": which dispatches publish when the accessor is registered
    HandleChecked,       \* the handle compares its issue epoch
    AtomicRead,          \* a handle read checks and uses in one step (FALSE is what code can actually do)
    EpochBumped,         \* ending a dispatch bumps its context's epoch
    Revoke,              \* ending a dispatch revokes its ambient publication
    PoolExclusive,       \* the pool never hands out a context that is in use
    SharedCell,          \* the framework writes the context into a handler cell two dispatches share
    AllowSharedContext,  \* a caller may start a dispatch ON a context that is in use
    AllowAccessorSet     \* code may assign the accessor (its setter is public)

VARIABLES
    status,     \* [D -> {"idle","running","done"}]
    ctxOf,      \* [D -> C \cup {"NoCtx"}]
    owners,     \* [C -> SUBSET D]            dispatches whose state a context currently holds
    epoch,      \* [C -> Nat]
    heldEpoch,  \* [D -> Nat]                 the epoch captured in a dispatch's handle
    rented,     \* [D -> BOOLEAN]             the context goes back to the pool when the dispatch ends
    ambRef,     \* [D -> C \cup {"None"}]     what the dispatch's flow sees through the accessor
    checked,    \* [D -> BOOLEAN]             a handle check passed and its use is pending
    cell,       \* C \cup {"None"}            the context last written into the shared handler
    detached,   \* [D -> BOOLEAN]
    via,        \* [D -> {"unset","top","handle","free","reuse"}]
    issuer,     \* [D -> D \cup {"Outside","Unset"}]   GHOST
    intact,     \* [D -> BOOLEAN]                      GHOST: issued context-free by a running flow, accessor registered
    parent,     \* [D -> D \cup {"Root","Wrong","Unset"}]
    badAwaited,       \* a read by awaited code observed another dispatch
    badDetached,      \* a read by un-awaited code observed another dispatch
    spuriousRefusal,  \* awaited code was refused by its own handle
    sawOwn,           \* GHOST for reachability: some read observed its own dispatch
    sawRefusal,       \* GHOST for reachability: some read was refused
    latePass          \* a handle check that began after its dispatch ended PASSED

vars == <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, checked, cell, detached,
          via, issuer, intact, parent, badAwaited, badDetached, spuriousRefusal, sawOwn, sawRefusal, latePass>>

flags == <<badAwaited, badDetached, spuriousRefusal, sawOwn, sawRefusal, latePass>>

TypeOK ==
    /\ status \in [D -> {"idle", "running", "done"}]
    /\ ctxOf \in [D -> C \cup {"NoCtx"}]
    /\ owners \in [C -> SUBSET D]
    /\ epoch \in [C -> 0..Cardinality(D)]
    /\ heldEpoch \in [D -> 0..Cardinality(D)]
    /\ rented \in [D -> BOOLEAN]
    /\ ambRef \in [D -> C \cup {"None"}]
    /\ checked \in [D -> BOOLEAN]
    /\ cell \in C \cup {"None"}
    /\ detached \in [D -> BOOLEAN]
    /\ via \in [D -> {"unset", "top", "handle", "free", "reuse"}]
    /\ issuer \in [D -> D \cup {"Outside", "Unset"}]
    /\ intact \in [D -> BOOLEAN]
    /\ parent \in [D -> D \cup {"Root", "Wrong", "Unset"}]
    /\ badAwaited \in BOOLEAN /\ badDetached \in BOOLEAN /\ spuriousRefusal \in BOOLEAN
    /\ sawOwn \in BOOLEAN /\ sawRefusal \in BOOLEAN /\ latePass \in BOOLEAN

Init ==
    /\ status = [d \in D |-> "idle"]
    /\ ctxOf = [d \in D |-> "NoCtx"]
    /\ owners = [c \in C |-> {}]
    /\ epoch = [c \in C |-> 0]
    /\ heldEpoch = [d \in D |-> 0]
    /\ rented = [d \in D |-> FALSE]
    /\ ambRef = [d \in D |-> "None"]
    /\ checked = [d \in D |-> FALSE]
    /\ cell = "None"
    /\ detached = [d \in D |-> FALSE]
    /\ via = [d \in D |-> "unset"]
    /\ issuer = [d \in D |-> "Unset"]
    /\ intact = [d \in D |-> FALSE]
    /\ parent = [d \in D |-> "Unset"]
    /\ badAwaited = FALSE /\ badDetached = FALSE /\ spuriousRefusal = FALSE
    /\ sawOwn = FALSE /\ sawRefusal = FALSE /\ latePass = FALSE

Live(p) == status[p] = "running" \/ (status[p] = "done" /\ detached[p])

\* The context holds exactly this dispatch's state. Anything else -- empty, another's, or two at once --
\* is not this dispatch's state.
Own(c, d) == owners[c] = {d}

\* The pool's rule for handing out a context.
Available(c) == PoolExclusive => owners[c] = {}

\* Starting dispatch d on context c. pub is whether d publishes its own context to its flow.
Begin(d, c, how, who, isIntact, par, isRented, pub) ==
    /\ status[d] = "idle"
    /\ status' = [status EXCEPT ![d] = "running"]
    /\ ctxOf' = [ctxOf EXCEPT ![d] = c]
    /\ owners' = [owners EXCEPT ![c] = @ \cup {d}]
    /\ heldEpoch' = [heldEpoch EXCEPT ![d] = epoch[c]]
    /\ rented' = [rented EXCEPT ![d] = isRented]
    /\ ambRef' = [ambRef EXCEPT ![d] =
                    IF AccessorRegistered /\ pub THEN c
                    ELSE IF who \in D THEN ambRef[who]   \* not published: the flow still sees its issuer's
                    ELSE "None"]
    /\ cell' = IF SharedCell THEN c ELSE cell
    /\ via' = [via EXCEPT ![d] = how]
    /\ issuer' = [issuer EXCEPT ![d] = who]
    /\ intact' = [intact EXCEPT ![d] = isIntact]
    /\ parent' = [parent EXCEPT ![d] = par]
    /\ UNCHANGED <<epoch, checked, detached, flags>>

Publishes(pub) ==
    \/ PublishMode = "all" /\ pub = TRUE
    \/ PublishMode = "none" /\ pub = FALSE
    \/ PublishMode = "some"

StartTop(d, c) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ Available(c)
        /\ Begin(d, c, "top", "Outside", FALSE, "Root", TRUE, pub)

\* What a reference to p's context names as the parent: p only if the object still holds p's state alone.
ParentThrough(c, p) == IF Own(c, p) THEN p ELSE IF owners[c] = {} THEN "Root" ELSE "Wrong"

StartViaHandle(p, d, c) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ p # d
        /\ Live(p)
        /\ Available(c)
        /\ (HandleChecked => epoch[ctxOf[p]] = heldEpoch[p])
        /\ Begin(d, c, "handle", p, FALSE, ParentThrough(ctxOf[p], p), FALSE, pub)

StartContextFree(p, d, c) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ p # d
        /\ Live(p)
        /\ Available(c)
        /\ Begin(d, c, "free", p,
                 AccessorRegistered /\ status[p] = "running",
                 IF ambRef[p] = "None" THEN "Root" ELSE ParentThrough(ambRef[p], p),
                 ambRef[p] = "None",
                 pub)

\* A caller hands the three-argument overload a context that is already in use.
StartOnOwned(p, d) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ AllowSharedContext
        /\ p # d
        /\ status[p] = "running"
        /\ Begin(d, ctxOf[p], "reuse", p, FALSE, p, FALSE, pub)

End(d) ==
    /\ status[d] = "running"
    /\ status' = [status EXCEPT ![d] = "done"]
    /\ owners' = IF rented[d] THEN [owners EXCEPT ![ctxOf[d]] = @ \ {d}] ELSE owners
    /\ epoch' = IF EpochBumped THEN [epoch EXCEPT ![ctxOf[d]] = @ + 1] ELSE epoch
    /\ ambRef' = IF Revoke THEN [ambRef EXCEPT ![d] = "None"] ELSE ambRef
    /\ UNCHANGED <<ctxOf, heldEpoch, rented, checked, cell, detached, via, issuer, intact, parent, flags>>

Detach(d) ==
    /\ status[d] = "running"
    /\ ~detached[d]
    /\ detached' = [detached EXCEPT ![d] = TRUE]
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, checked, cell,
                   via, issuer, intact, parent, flags>>

\* outcome is "own", "other", "refused" or "null".
Note(d, outcome) ==
    LET awaited == status[d] = "running" IN
    /\ badAwaited' = (badAwaited \/ (awaited /\ outcome = "other"))
    /\ badDetached' = (badDetached \/ (~awaited /\ outcome = "other"))
    /\ spuriousRefusal' = (spuriousRefusal \/ (awaited /\ outcome = "refused"))
    /\ sawOwn' = (sawOwn \/ outcome = "own")
    /\ sawRefusal' = (sawRefusal \/ outcome = "refused")
    /\ latePass' = (latePass \/ outcome = "latepass")

Through(c, d) == IF Own(c, d) THEN "own" ELSE "other"

Stale(d) == HandleChecked /\ epoch[ctxOf[d]] # heldEpoch[d]

\* One-step handle read: only when AtomicRead.
ReadHandle(d) ==
    /\ AtomicRead
    /\ Live(d)
    /\ Note(d, IF Stale(d) THEN "refused" ELSE Through(ctxOf[d], d))
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, checked, cell, detached,
                   via, issuer, intact, parent>>

\* Two-step handle read: the check, then the use, with anything allowed in between.
CheckHandle(d) ==
    /\ ~AtomicRead
    /\ Live(d)
    /\ ~checked[d]
    /\ IF Stale(d)
          THEN /\ Note(d, "refused")
               /\ UNCHANGED checked
          ELSE /\ checked' = [checked EXCEPT ![d] = TRUE]
               /\ Note(d, IF status[d] = "done" THEN "latepass" ELSE "pass")
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, cell, detached,
                   via, issuer, intact, parent>>

UseHandle(d) ==
    /\ ~AtomicRead
    /\ Live(d)
    /\ checked[d]
    /\ checked' = [checked EXCEPT ![d] = FALSE]
    /\ Note(d, Through(ctxOf[d], d))
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, cell, detached,
                   via, issuer, intact, parent>>

ReadAccessor(d) ==
    /\ AccessorRegistered
    /\ Live(d)
    /\ Note(d, IF ambRef[d] = "None" THEN "null" ELSE Through(ambRef[d], d))
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, checked, cell, detached,
                   via, issuer, intact, parent>>

SetAccessor(d, c) ==
    /\ AllowAccessorSet
    /\ AccessorRegistered
    /\ Live(d)
    /\ ambRef' = [ambRef EXCEPT ![d] = c]
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, checked, cell, detached,
                   via, issuer, intact, parent, flags>>

ReadCell(d) ==
    /\ SharedCell
    /\ status[d] = "running"
    /\ cell # "None"
    /\ Note(d, Through(cell, d))
    /\ UNCHANGED <<status, ctxOf, owners, epoch, heldEpoch, rented, ambRef, checked, cell, detached,
                   via, issuer, intact, parent>>

Next ==
    \/ \E d \in D, c \in C : StartTop(d, c)
    \/ \E p \in D, d \in D, c \in C : StartViaHandle(p, d, c) \/ StartContextFree(p, d, c)
    \/ \E p \in D, d \in D : StartOnOwned(p, d)
    \/ \E d \in D : End(d) \/ Detach(d) \/ ReadHandle(d) \/ CheckHandle(d) \/ UseHandle(d)
                    \/ ReadAccessor(d) \/ ReadCell(d)
    \/ \E d \in D, c \in C : SetAccessor(d, c)

Spec == Init /\ [][Next]_vars

(***************************************************************************)
(* INVARIANTS CLAIMED FOR THE DESIGN AS RULED                              *)
(***************************************************************************)

\* Code a dispatch awaits never observes another dispatch's state, through any channel.
InvAwaitedReadOwn == ~badAwaited

\* A handle never refuses the code its own dispatch is awaiting.
InvNoSpuriousRefusal == ~spuriousRefusal

\* A dispatch issued through a handle is a child of its issuer.
InvHandleChild == \A d \in D : via[d] = "handle" => parent[d] = issuer[d]

\* Where the accessor is registered, a context-free dispatch issued by a running flow is a child of it.
InvIntactFlowChild == \A d \in D : (via[d] = "free" /\ intact[d]) => parent[d] = issuer[d]

\* A handle check that begins after its dispatch ended never passes. THIS is what the epoch buys.
InvLateCheckRefused == ~latePass

\* No dispatch is ever recorded as the child of a dispatch that did not issue it.
InvNoWrongParent == \A d \in D : parent[d] # "Wrong"

\* Where the accessor is registered, an ended dispatch's ambient is null. THIS is what revocation buys.
InvEndedAmbientNull == \A d \in D : status[d] = "done" => ambRef[d] = "None"

(***************************************************************************)
(* INVARIANTS NOT CLAIMED -- see LIMITS                                    *)
(***************************************************************************)

\* Un-awaited work never observes another dispatch. Holds only if a handle read is one step.
InvDetachedReadRefused == ~badDetached

\* Nothing becomes a root unless it was issued from outside every dispatch.
InvNoUndeclaredRoot == \A d \in D : parent[d] = "Root" => issuer[d] = "Outside"

(***************************************************************************)
(* REACHABILITY. Each MUST be violated in the arm that carries it, or the  *)
(* corresponding claim above holds because nothing ever happens.           *)
(***************************************************************************)
InvNoOwnRead == ~sawOwn
InvNoRefusal == ~sawRefusal
InvNoChild == \A d \in D : parent[d] \notin D
InvNoHandleChild == \A d \in D : ~(via[d] = "handle" /\ parent[d] \in D)
InvNoIntactFree == \A d \in D : ~(via[d] = "free" /\ intact[d])
InvNoDetachedLive == \A d \in D : ~(status[d] = "done" /\ detached[d])
=============================================================================
