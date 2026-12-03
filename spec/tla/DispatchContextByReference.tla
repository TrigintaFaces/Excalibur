------------------------ MODULE DispatchContextByReference ------------------------
(***************************************************************************)
(* STATUS: SECOND DRAFT, RE-REVIEWED 2026-11-27. The first draft was       *)
(* reviewed adversarially (do not cite as drafted). This draft applied     *)
(* that review; the re-review found the BODY sound and the corrections     *)
(* applied correctly, and required this header to state three conditions   *)
(* the checker needs. They are stated below. It does not discharge R4.     *)
(*                                                                         *)
(* THE NARROW STATEMENT, and the only one to cite: code a dispatch awaits  *)
(* sees that dispatch, GIVEN                                               *)
(*   - an exclusive pool that takes a context back ONCE and only AFTER its *)
(*     dispatch has ended,                                                 *)
(*   - a reset on rent,                                                    *)
(*   - no shared handler cell,                                             *)
(*   - nobody sharing a context,                                           *)
(*   - no write by un-awaited work, and,                                   *)
(*   - where the accessor is registered, every dispatch publishing and     *)
(*     nobody assigning the accessor.                                      *)
(* "Awaits" here means the dispatch is still running. Un-awaited work      *)
(* started while it is still running is counted as awaited, which makes    *)
(* the claim stronger than the word.                                       *)
(*                                                                         *)
(* What the review corrected:                                              *)
(*  1. "The dispatch ends" and "its rented context is returned" were one   *)
(*     step. In code the return is a later step (a finally in              *)
(*     DispatcherContextExtensions.AwaitAndReturnContextAsync). They are   *)
(*     now End and ReturnCtx.                                              *)
(*  2. The ambient-fed refusal was claimed for any context an issuer       *)
(*     holds. It covers only the issuer's OWN context, and only while the  *)
(*     flow's ambient is still that context. StartOnHeld can now target    *)
(*     the issuer's parent's context too, and the claim is narrowed.       *)
(*  3. A claimed arm for a caller-owned context reused sequentially rested *)
(*     on a reset the dispatcher does not perform on a caller-supplied     *)
(*     context. The action and its arms are removed; see LIMITS.           *)
(*  4. The declined mark was shown as holding everything. That was true    *)
(*     only with End atomic. A mark cleared at dispatch END does not hold; *)
(*     the arm is now a must-fail arm that says so.                        *)
(*                                                                         *)
(* SCOPE: this module models the design ruled on 2026-11-27 in             *)
(* management/specs/dispatch-context-as-parameter-spec.md: a handler       *)
(* receives the message context ITSELF, by reference, as ASP.NET Core      *)
(* passes HttpContext. There is no epoch and no handle. It replaces        *)
(* DispatchContextFlow.tla, which models the withdrawn epoch-checked       *)
(* handle.                                                                 *)
(*                                                                         *)
(* WHAT IS MODELED. How code acting for one dispatch reads per-message     *)
(* state through a reference to a context, how a dispatch it issues gets   *)
(* its parent, and what stops two dispatches running on one context.       *)
(*  - A context is an object that holds the state of whichever dispatch    *)
(*    last initialised it (owners). Renting or creating one resets it.     *)
(*  - A rented context is RETURNED in a step AFTER its dispatch ends       *)
(*    (ReturnCtx) and is INACTIVE from then until rented again. Between    *)
(*    End and ReturnCtx it is active and carries no running dispatch.      *)
(*  - A context made through another context (StartViaContext) is never    *)
(*    returned. A context-free dispatch (StartContextFree) always owes a   *)
(*    return here, including one that is a child of the ambient, which     *)
(*    code does not return. Harmless to the claims: the reviewer changed   *)
(*    it and the opt-in arm still held.                                    *)
(*  - DisposedCheck: a use of an inactive context is refused. This is the  *)
(*    only detection the design has, and it covers one window only.        *)
(*  - InUse is where the "a dispatch is already running on this context"   *)
(*    refusal gets its input. "ambient" is THE DESIGN: the calling flow's  *)
(*    ambient context is this context. It adds no state and is what the    *)
(*    code does today. "mark" (a mark on the context, set at start and     *)
(*    cleared at end) was modeled and DECLINED on the operator's directive *)
(*    to follow the Microsoft precedent: ASP.NET Core has no such mark for *)
(*    HttpContext. It is kept as a MUST-FAIL arm: a mark cleared when the  *)
(*    dispatch ends does not give one dispatch per context, because the    *)
(*    return is a later step. A mark cleared by the return was not         *)
(*    modeled.                                                             *)
(*  - The ambient accessor exists only where registered; a dispatch then   *)
(*    publishes its context to its flow and revokes it at the end. The     *)
(*    ambient here is ONE cell per dispatch, shared with its un-awaited    *)
(*    work, so revocation reaches both. In code the dispatcher's pop       *)
(*    writes its own flow only; a flow that captured the ambient is        *)
(*    revoked only through the slot a RECYCLED context publishes.          *)
(*                                                                         *)
(* CORRESPONDS TO (the code as it is today, which this design changes):    *)
(*   src/Dispatch/Excalibur.Dispatch/Delivery/Dispatcher.cs                *)
(*     ThrowIfContextIsInUse   -- today's refusal, input "ambient"         *)
(*     PushAmbientContext / PopAmbientContext -- publication, today always *)
(*   src/Dispatch/Excalibur.Dispatch/Delivery/MessageContextFactory.cs     *)
(*     CreateContext / Return  -- the pool                                 *)
(*   src/Dispatch/Excalibur.Dispatch/DispatcherContextExtensions.cs:54     *)
(*     the context-free overload: child of the ambient, else a root        *)
(*   src/Dispatch/Excalibur.Dispatch/DispatcherContextExtensions.cs        *)
(*     AwaitAndReturnContextAsync -- the return, a finally after the       *)
(*     await (ReturnCtx)                                                   *)
(*   src/Dispatch/Excalibur.Dispatch/MessageContextHolder.cs and           *)
(*   Excalibur.Dispatch.Abstractions/AmbientMessageContextSlot.cs          *)
(*     today's revocation, recycled contexts only                          *)
(*   src/Dispatch/Excalibur.Dispatch/ZeroAlloc/MessageContextPool.cs and   *)
(*   src/Dispatch/Excalibur.Dispatch/Pooling/MessageContextPoolAdapter.cs  *)
(*     the other two pools                                                 *)
(* The disposed check exists in code as of 9a324df977 (Items and           *)
(* Features on a returned context). No mark exists.                        *)
(*                                                                         *)
(* ABSTRACTED AWAY.                                                        *)
(*  - A context's state is one opaque value: "this dispatch's" or not.     *)
(*    Individual fields, and torn reads across fields, are not modeled.    *)
(*  - A reset is atomic with the rent.                                     *)
(*  - A caller-owned context reused for one dispatch after another is NOT  *)
(*    modeled. The dispatcher does not reset a context it is handed, so    *)
(*    whatever the previous dispatch left on it is the caller's.           *)
(*  - A fresh child context and a pooled context are the same kind of      *)
(*    object here; a child's is simply never returned.                     *)
(*  - Threads and memory visibility are not modeled. Steps interleave.     *)
(*  - Background execution middleware, the tenant ambient, and liveness.   *)
(*                                                                         *)
(* LIMITS. Read these before citing any arm.                               *)
(*  - THREE INVARIANTS ARE VIOLATED BY THE DESIGN AS RULED AND ARE CARRIED *)
(*    AS MUST-FAIL ARMS, NOT CLAIMED. Each is the ruling's "use after the  *)
(*    dispatch completed is undefined":                                    *)
(*      InvDetachedNeverReadsOther -- un-awaited work reads its context    *)
(*        after it was rented to another dispatch.                         *)
(*      InvNoWrongParent -- un-awaited work issues a dispatch through its  *)
(*        context after it was rented to another dispatch; the new message *)
(*        inherits that dispatch's lineage.                                *)
(*      InvNoUndeclaredRoot -- a context-free dispatch with no ambient is  *)
(*        a root although issued inside a dispatch.                        *)
(*  - A WRITE by un-awaited work corrupts the next dispatch's awaited      *)
(*    reads. The claimed arms assume no such write (AllowDetachedWrite =   *)
(*    FALSE is a CONSUMER OBLIGATION, not a mechanism); the gap arm turns  *)
(*    it on.                                                               *)
(*  - ONE DISPATCH PER CONTEXT IS A CONSUMER OBLIGATION, NOT A MECHANISM.  *)
(*    The claimed arms assume nobody starts a dispatch ON a context that   *)
(*    is carrying one (AttemptSharedContext = FALSE). With the attempt     *)
(*    allowed, two dispatches run on one context and awaited code reads    *)
(*    another dispatch's state; both are carried as must-fail gap arms.    *)
(*  - The ambient-fed refusal is a courtesy with a narrow claim: where the *)
(*    accessor is registered, every dispatch publishes and nobody assigns  *)
(*    the accessor, an issuer the dispatch AWAITS cannot start a second    *)
(*    dispatch on ITS OWN context (InvNoAwaitedOwnReuse). It does not      *)
(*    cover any other context the issuer holds (its parent's), it never    *)
(*    fires with no accessor, and it does not see un-awaited issuers.      *)
(*  - Everything claimed for awaited code rests on pool exclusivity, on    *)
(*    the context being returned ONCE and only AFTER its dispatch ended    *)
(*    (IMessageContextFactory.Return is public; a caller that returns      *)
(*    early or twice breaks the claimed invariants), and on that           *)
(*    obligation. Nothing here detects a violation of any of them.         *)
(*  - InvInactiveNeverUsed restates the constant DisposedCheck, and        *)
(*    InvEndedAmbientNull restates Revoke. Their mutant arms show the      *)
(*    constant is wired to the invariant and nothing deeper. In code the   *)
(*    revocation behind Revoke exists only for recycled contexts.          *)
(*  - HeldBy is a witness, not the full set: code can hold any context it  *)
(*    was handed. With HeldBy = every context the claimed set of the       *)
(*    sharing-attempted arm still holds (checked by the reviewer).         *)
(*  - With DisposedCheck off, StartOnHeld can take an idle context out of  *)
(*    the pool by making it active. Only the one arm with that setting     *)
(*    reaches it and it claims nothing that depends on it.                 *)
(*  - No liveness property is stated or checked.                           *)
(*  - The reviewer found InvAwaitedChild and InvIntactFlowChild violated   *)
(*    with FOUR dispatches where sharing is attempted. They are not        *)
(*    claimed there, but it shows this size hides behaviours.              *)
(*  - Three dispatches, three contexts. A pass says the invariant holds in *)
(*    every reachable state of THIS model at THAT size, and nothing more.  *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    D,                    \* dispatches
    C,                    \* contexts
    AccessorRegistered,   \* the host opted into the ambient accessor
    PublishAll,           \* every dispatch publishes when the accessor is registered
    InUse,                \* "mark" | "ambient" | "none": input of the context-in-use refusal
    DisposedCheck,        \* a use of an inactive context is refused
    Revoke,               \* ending a dispatch revokes its ambient publication
    PoolExclusive,        \* the pool hands out only contexts that are not active
    SharedCell,           \* the framework writes the context into a handler cell two dispatches share
    AttemptSharedContext, \* code may TRY to start a dispatch on a context it holds a reference to
    AllowAccessorSet,     \* code may assign the accessor (its setter is public)
    AllowDetachedWrite    \* un-awaited work writes through its reference after its dispatch ended

VARIABLES
    status,        \* [D -> {"idle","running","done"}]
    ctxOf,         \* [D -> C \cup {"NoCtx"}]
    owners,        \* [C -> SUBSET D]      whose state the object holds
    active,        \* [C -> BOOLEAN]       FALSE: never used, or returned and not rented again
    dirty,         \* [C -> BOOLEAN]       written by work that does not own it
    rented,        \* [D -> BOOLEAN]       a return to the pool is still owed for this dispatch's context
    ambRef,        \* [D -> C \cup {"None"}]
    cell,          \* C \cup {"None"}
    detached,      \* [D -> BOOLEAN]
    via,           \* [D -> {"unset","top","ref","free","reuse"}]
    issuer,        \* [D -> D \cup {"Outside","Unset"}]       GHOST
    awaitedIssue,  \* [D -> BOOLEAN]                          GHOST: issuer was running when it issued
    intact,        \* [D -> BOOLEAN]                          GHOST: issued context-free by a running flow, accessor registered
    parent,        \* [D -> D \cup {"Root","Wrong","Unset"}]
    badAwaited, badDetached, spuriousRefusal, usedInactive, sawOwn, sawRefusal, sawInUseRefusal

core == <<status, ctxOf, owners, active, dirty, rented, ambRef, cell, detached,
          via, issuer, awaitedIssue, intact, parent>>
flags == <<badAwaited, badDetached, spuriousRefusal, usedInactive, sawOwn, sawRefusal, sawInUseRefusal>>
vars == <<core, flags>>

TypeOK ==
    /\ status \in [D -> {"idle", "running", "done"}]
    /\ ctxOf \in [D -> C \cup {"NoCtx"}]
    /\ owners \in [C -> SUBSET D]
    /\ active \in [C -> BOOLEAN]
    /\ dirty \in [C -> BOOLEAN]
    /\ rented \in [D -> BOOLEAN]
    /\ ambRef \in [D -> C \cup {"None"}]
    /\ cell \in C \cup {"None"}
    /\ detached \in [D -> BOOLEAN]
    /\ via \in [D -> {"unset", "top", "ref", "free", "reuse"}]
    /\ issuer \in [D -> D \cup {"Outside", "Unset"}]
    /\ awaitedIssue \in [D -> BOOLEAN]
    /\ intact \in [D -> BOOLEAN]
    /\ parent \in [D -> D \cup {"Root", "Wrong", "Unset"}]
    /\ badAwaited \in BOOLEAN /\ badDetached \in BOOLEAN /\ spuriousRefusal \in BOOLEAN
    /\ usedInactive \in BOOLEAN /\ sawOwn \in BOOLEAN /\ sawRefusal \in BOOLEAN
    /\ sawInUseRefusal \in BOOLEAN

Init ==
    /\ status = [d \in D |-> "idle"]
    /\ ctxOf = [d \in D |-> "NoCtx"]
    /\ owners = [c \in C |-> {}]
    /\ active = [c \in C |-> FALSE]
    /\ dirty = [c \in C |-> FALSE]
    /\ rented = [d \in D |-> FALSE]
    /\ ambRef = [d \in D |-> "None"]
    /\ cell = "None"
    /\ detached = [d \in D |-> FALSE]
    /\ via = [d \in D |-> "unset"]
    /\ issuer = [d \in D |-> "Unset"]
    /\ awaitedIssue = [d \in D |-> FALSE]
    /\ intact = [d \in D |-> FALSE]
    /\ parent = [d \in D |-> "Unset"]
    /\ badAwaited = FALSE /\ badDetached = FALSE /\ spuriousRefusal = FALSE
    /\ usedInactive = FALSE /\ sawOwn = FALSE /\ sawRefusal = FALSE /\ sawInUseRefusal = FALSE

Live(p) == status[p] = "running" \/ (status[p] = "done" /\ detached[p])
Running(c) == {x \in D : status[x] = "running" /\ ctxOf[x] = c}

\* The object holds exactly this dispatch's state and nothing has scribbled on it.
Own(c, d) == owners[c] = {d} /\ ~dirty[c]

\* The pool's rule: only a context that is not active is handed out.
Available(c) == PoolExclusive => ~active[c]

\* What a reference to p's context names as a parent.
ParentThrough(c, p) == IF ~active[c] THEN "Root" ELSE IF owners[c] = {p} THEN p ELSE "Wrong"

Publishes(pub) == (PublishAll /\ pub = TRUE) \/ ~PublishAll

\* outcome: "own" | "other" | "refused" | "inactive" | "null"
Note(d, outcome) ==
    LET awaited == status[d] = "running" IN
    /\ badAwaited' = (badAwaited \/ (awaited /\ outcome = "other"))
    /\ badDetached' = (badDetached \/ (~awaited /\ outcome = "other"))
    /\ spuriousRefusal' = (spuriousRefusal \/ (awaited /\ outcome = "refused"))
    /\ usedInactive' = (usedInactive \/ outcome = "inactive")
    /\ sawOwn' = (sawOwn \/ outcome = "own")
    /\ sawRefusal' = (sawRefusal \/ outcome = "refused")
    /\ UNCHANGED sawInUseRefusal

\* What a use of context c by dispatch d observes.
Through(c, d) ==
    IF ~active[c] THEN (IF DisposedCheck THEN "refused" ELSE "inactive")
    ELSE IF Own(c, d) THEN "own" ELSE "other"

\* Start d on c as a NEW tenant: the object is reset to d's state.
Begin(d, c, how, who, isIntact, par, isRented, pub) ==
    /\ status[d] = "idle"
    /\ status' = [status EXCEPT ![d] = "running"]
    /\ ctxOf' = [ctxOf EXCEPT ![d] = c]
    /\ owners' = [owners EXCEPT ![c] = {d}]
    /\ active' = [active EXCEPT ![c] = TRUE]
    /\ dirty' = [dirty EXCEPT ![c] = FALSE]
    /\ rented' = [rented EXCEPT ![d] = isRented]
    /\ ambRef' = [ambRef EXCEPT ![d] =
                    IF AccessorRegistered /\ pub THEN c
                    ELSE IF who \in D THEN ambRef[who]
                    ELSE "None"]
    /\ cell' = IF SharedCell THEN c ELSE cell
    /\ via' = [via EXCEPT ![d] = how]
    /\ issuer' = [issuer EXCEPT ![d] = who]
    /\ awaitedIssue' = [awaitedIssue EXCEPT ![d] = who \in D /\ status[who] = "running"]
    /\ intact' = [intact EXCEPT ![d] = isIntact]
    /\ parent' = [parent EXCEPT ![d] = par]
    /\ UNCHANGED detached

StartTop(d, c) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ Available(c)
        /\ Begin(d, c, "top", "Outside", FALSE, "Root", TRUE, pub)
        /\ UNCHANGED flags

\* p issues a child by creating a child context FROM the context it holds a reference to.
StartViaContext(p, d, c) ==
    /\ p # d
    /\ Live(p)
    /\ status[d] = "idle"
    /\ LET pc == ctxOf[p] IN
       IF ~active[pc] /\ DisposedCheck
          THEN /\ Note(p, "refused")
               /\ UNCHANGED core
          ELSE \E pub \in BOOLEAN :
                  /\ Publishes(pub)
                  /\ Available(c)
                  /\ Begin(d, c, "ref", p, FALSE, ParentThrough(pc, p), FALSE, pub)
                  /\ IF ~active[pc] THEN Note(p, "inactive") ELSE UNCHANGED flags

StartContextFree(p, d, c) ==
    \E pub \in BOOLEAN :
        /\ Publishes(pub)
        /\ p # d
        /\ Live(p)
        /\ Available(c)
        /\ Begin(d, c, "free", p,
                 AccessorRegistered /\ status[p] = "running",
                 IF ambRef[p] = "None" THEN "Root" ELSE ParentThrough(ambRef[p], p),
                 TRUE,
                 pub)
        /\ UNCHANGED flags

\* The refusal of a dispatch on a context that is already carrying one.
InUseRefused(p, c) ==
    \/ InUse = "mark" /\ Running(c) # {}
    \/ InUse = "ambient" /\ ambRef[p] = c

\* The contexts p holds a reference to: its own, and its issuer's if a dispatch issued it.
HeldBy(p) == {ctxOf[p]} \cup (IF issuer[p] \in D THEN {ctxOf[issuer[p]]} ELSE {})

\* p tries to start d ON a context it holds a reference to, without making a child of it. The dispatcher
\* does not reset a context it is handed: d becomes one more tenant of whatever the object holds.
StartOnHeld(p, d, c) ==
    /\ AttemptSharedContext
    /\ p # d
    /\ Live(p)
    /\ status[d] = "idle"
    /\ c \in HeldBy(p)
    /\ IF InUseRefused(p, c)
          THEN /\ sawInUseRefusal' = TRUE
               /\ UNCHANGED <<core, badAwaited, badDetached, spuriousRefusal, usedInactive, sawOwn, sawRefusal>>
          ELSE IF ~active[c] /\ DisposedCheck
          THEN /\ Note(p, "refused")
               /\ UNCHANGED core
          ELSE \E pub \in BOOLEAN :
                  /\ Publishes(pub)
                  /\ status' = [status EXCEPT ![d] = "running"]
                  /\ ctxOf' = [ctxOf EXCEPT ![d] = c]
                  /\ owners' = [owners EXCEPT ![c] = @ \cup {d}]
                  /\ active' = [active EXCEPT ![c] = TRUE]
                  /\ rented' = [rented EXCEPT ![d] = FALSE]
                  /\ ambRef' = [ambRef EXCEPT ![d] = IF AccessorRegistered /\ pub THEN c ELSE ambRef[p]]
                  /\ cell' = IF SharedCell THEN c ELSE cell
                  /\ via' = [via EXCEPT ![d] = "reuse"]
                  /\ issuer' = [issuer EXCEPT ![d] = p]
                  /\ awaitedIssue' = [awaitedIssue EXCEPT ![d] = status[p] = "running"]
                  /\ intact' = [intact EXCEPT ![d] = FALSE]
                  /\ parent' = [parent EXCEPT ![d] = ParentThrough(c, p)]
                  /\ UNCHANGED <<dirty, detached>>
                  /\ IF ~active[c] THEN Note(p, "inactive") ELSE UNCHANGED flags

End(d) ==
    /\ status[d] = "running"
    /\ status' = [status EXCEPT ![d] = "done"]
    /\ ambRef' = IF Revoke THEN [ambRef EXCEPT ![d] = "None"] ELSE ambRef
    /\ UNCHANGED <<ctxOf, owners, active, dirty, rented, cell, detached, via, issuer, awaitedIssue, intact, parent, flags>>

\* A LATER step than End: the rented context goes back to the pool, whoever else is using it by then.
ReturnCtx(d) ==
    /\ status[d] = "done"
    /\ rented[d]
    /\ active' = [active EXCEPT ![ctxOf[d]] = FALSE]
    /\ rented' = [rented EXCEPT ![d] = FALSE]
    /\ UNCHANGED <<status, ctxOf, owners, dirty, ambRef, cell, detached, via, issuer, awaitedIssue, intact, parent, flags>>

Detach(d) ==
    /\ status[d] = "running"
    /\ ~detached[d]
    /\ detached' = [detached EXCEPT ![d] = TRUE]
    /\ UNCHANGED <<status, ctxOf, owners, active, dirty, rented, ambRef, cell, via, issuer, awaitedIssue,
                   intact, parent, flags>>

\* A read through the reference the handler was given.
ReadContext(d) ==
    /\ Live(d)
    /\ Note(d, Through(ctxOf[d], d))
    /\ UNCHANGED core

\* Un-awaited work writes through its reference after its dispatch ended, onto a context that is no longer its own.
WriteDetached(d) ==
    /\ AllowDetachedWrite
    /\ status[d] = "done" /\ detached[d]
    /\ LET c == ctxOf[d] IN
       /\ active[c]
       /\ owners[c] # {d}
       /\ dirty' = [dirty EXCEPT ![c] = TRUE]
    /\ UNCHANGED <<status, ctxOf, owners, active, rented, ambRef, cell, detached, via, issuer, awaitedIssue,
                   intact, parent, flags>>

ReadAccessor(d) ==
    /\ AccessorRegistered
    /\ Live(d)
    /\ Note(d, IF ambRef[d] = "None" THEN "null" ELSE Through(ambRef[d], d))
    /\ UNCHANGED core

SetAccessor(d, c) ==
    /\ AccessorRegistered /\ AllowAccessorSet
    /\ status[d] = "running"
    /\ ambRef' = [ambRef EXCEPT ![d] = c]
    /\ UNCHANGED <<status, ctxOf, owners, active, dirty, rented, cell, detached, via, issuer, awaitedIssue,
                   intact, parent, flags>>

ReadCell(d) ==
    /\ SharedCell
    /\ status[d] = "running"
    /\ cell # "None"
    /\ Note(d, Through(cell, d))
    /\ UNCHANGED core

Next ==
    \/ \E d \in D, c \in C : StartTop(d, c) \/ SetAccessor(d, c)
    \/ \E p \in D, d \in D, c \in C : StartViaContext(p, d, c) \/ StartContextFree(p, d, c) \/ StartOnHeld(p, d, c)
    \/ \E d \in D : End(d) \/ ReturnCtx(d) \/ Detach(d) \/ ReadContext(d) \/ WriteDetached(d) \/ ReadAccessor(d) \/ ReadCell(d)

Spec == Init /\ [][Next]_vars

(***************************************************************************)
(* CLAIMED                                                                 *)
(***************************************************************************)

\* Code a dispatch awaits never observes another dispatch's state.
InvAwaitedReadOwn == ~badAwaited

\* Code a dispatch awaits is never refused access to its own context.
InvNoSpuriousRefusal == ~spuriousRefusal

\* A dispatch issued through a context by an issuer that was still running is a child of that issuer.
InvAwaitedChild == \A d \in D : (via[d] = "ref" /\ awaitedIssue[d]) => parent[d] = issuer[d]

\* A context that is returned and not rented again is never used. THIS is what the disposed check buys.
InvInactiveNeverUsed == ~usedInactive

\* A context carries at most one running dispatch. In the claimed arms this is pool exclusivity plus the
\* no-sharing obligation; the in-use refusal contributes nothing to it (InUse = "none" gives the same states).
InvOneDispatchPerContext == \A c \in C : Cardinality(Running(c)) <= 1

\* Where the accessor is registered, a context-free dispatch issued by a running flow is a child of it.
InvIntactFlowChild == \A d \in D : (via[d] = "free" /\ intact[d]) => parent[d] = issuer[d]

\* Where the accessor is registered, an issuer that is still running cannot start a second dispatch on ITS
\* OWN context. THIS is all the ambient-fed refusal buys.
InvNoAwaitedOwnReuse ==
    \A d \in D : (via[d] = "reuse" /\ awaitedIssue[d]) => ctxOf[d] # ctxOf[issuer[d]]

\* Where the accessor is registered, an ended dispatch's ambient is null. THIS is what revocation buys, for
\* the one ambient cell this model gives a dispatch.
InvEndedAmbientNull == \A d \in D : status[d] = "done" => ambRef[d] = "None"

(***************************************************************************)
(* NOT CLAIMED -- see LIMITS                                               *)
(***************************************************************************)
InvDetachedNeverReadsOther == ~badDetached
InvNoWrongParent == \A d \in D : parent[d] # "Wrong"
InvNoUndeclaredRoot == \A d \in D : parent[d] = "Root" => issuer[d] = "Outside"

\* An awaited issuer never starts a second dispatch on ANY context it holds. Not what the refusal gives.
InvNoAwaitedReuse == \A d \in D : ~(via[d] = "reuse" /\ awaitedIssue[d])

(***************************************************************************)
(* REACHABILITY. Each MUST be violated in the arm that carries it.         *)
(***************************************************************************)
InvNoOwnRead == ~sawOwn
InvNoRefusal == ~sawRefusal
InvNoInUseRefusal == ~sawInUseRefusal
InvNoReuse == \A d \in D : via[d] # "reuse"
InvNoRefChild == \A d \in D : ~(via[d] = "ref" /\ parent[d] \in D)
InvNoIntactFree == \A d \in D : ~(via[d] = "free" /\ intact[d])
InvNoDetachedLive == \A d \in D : ~(status[d] = "done" /\ detached[d])
=============================================================================
