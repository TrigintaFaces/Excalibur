---------------------------- MODULE SoDGrantWrite ----------------------------
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS Writers,            \* concurrent grant writes for ONE user
          Grants,             \* the grants a writer may propose
          Forbidden,          \* the forbidden pairs (each a 2-element subset of Grants)
          Verify,             \* TRUE: write-then-verify with self-revocation. FALSE: decide-then-write
          ReadSeesCommitted,  \* TRUE: the verify read sees every write committed before it (the store
                              \* obligation). FALSE: it sees only its own pre-check snapshot plus its write
          CrashAfterWrite,    \* TRUE: a writer may stop for ever between its write and its verify
          Revoker             \* TRUE: any held grant may be deleted at any time (an administrative
                              \* revocation, an expiry, another process's DeleteGrantAsync)

(*
SCOPE:

WHAT IS MODELLED. One user's committed grant set (`held`) and |Writers| concurrent grant writes
through the separation-of-duties decorator, each proposing one grant. Each writer's steps are
separate atomic actions that any other writer may interleave between:

  check   SoDGrantEnforcement.EnsureAllowedAsync -- read the user's committed grants, refuse when
          they together with the proposal contain a forbidden pair. A refusal writes nothing.
          (SoDEnforcingGrantStore.cs, SaveGrantAsync: the pre-check before inner.SaveGrantAsync)
  write   inner.SaveGrantAsync commits the grant (an upsert: re-saving a held grant is a no-op).
  verify  read the committed grants again and evaluate them as they stand
          (SoDGrantEnforcement.VerifyCommittedAsync -> ISoDEvaluator.EvaluateCurrentAsync).
  revoke  on a blocking conflict, delete THIS write's own grant (inner.DeleteGrantAsync), then the
          caller receives SoDViolationException.

Verify = FALSE is the code as it stood before this model: check, then write, nothing after.

WHAT IS ABSTRACTED AWAY.
  * Policies are a fixed set of forbidden PAIRS over opaque grant names. Role-to-activity expansion,
    tenants, severities and warnings are collapsed into "this set contains a pair or it does not";
    the evaluator is assumed to be a pure function of the committed set it reads. A pair below the
    enforcement severity is simply not in Forbidden.
  * One user. Users do not interact: the decision reads only that user's grants.
  * The policy set does not change during the run.
  * A store read is one atomic snapshot of the user's grants. Whether a real store gives that is
    the store obligation the ReadSeesCommitted constant names; it is assumed, not modelled.
  * The activity-group insert and the atomic activity-group replacement follow the same
    check / write / verify / revoke shape and are represented by this one writer. A replacement's
    removal of the replaced grants is NOT modelled: removing grants can only take a pair away.
  * Authorization DURING the run is not modelled. Between a write and its revoke the user holds the
    pair; NoForbiddenPair is a property of the state once every writer has finished, not of every
    instant. That window is real and is stated as a known gap in the package's ARCHITECTURE.md.
    Attributable bounds it: while a pair is held, a live writer of one of its sides exists and will
    remove it.
  * The verify evaluates the committed set with ISoDEvaluator.EvaluateCurrentAsync, which expands a
    role in each grant's own tenant; the pre-check's hypothetical path unions over the user's tenants
    when a proposal names none. They agree because every decorator call site passes the grant's
    tenant. That is a precondition of this correspondence, not something the model checks.
  * UNGUARDED WRITERS ARE OUTSIDE THE MODEL: a policy-store edit, a role-definition edit through
    RolePermissionResolver, and any write that bypasses the decorator can each create a pair with no
    writer here to remove it. Only the detective scan covers them.
  * A verify READ that faults after the commit is modelled as a refusal: the decorator revokes and
    rethrows (fail closed). A process that dies there is the Crash action, which the model refutes.

INVARIANTS.
  NoForbiddenPair  once no writer is mid-flight, the committed set contains no forbidden pair.
                   HOLDS with Verify; VIOLATED by decide-then-write, by a stale verify read, and by a
                   writer that stops between write and verify (the stated residual gap).
  InvSomeAccepted  documents the LIVENESS COST: two writers whose grants are each allowed alone can
                   BOTH be refused. Required to be VIOLATED with Verify -- it is reachable.
  AcceptedKept     documents a second cost: a write that was ACCEPTED can lose its grant to a
                   concurrent duplicate write of the same grant that revokes on a conflict. Required
                   to be VIOLATED with Verify. It fails toward less access, never toward a pair, but it
                   is silent for the accepted caller: upsert and delete-by-key carry no "I created this
                   row" signal, so no store-agnostic revoke can tell its own write from the row.
  Attributable     any forbidden pair held at any instant has a live writer, still to verify or to
                   revoke, of one of its sides. HOLDS with Verify; this is what bounds the window.
  A third cost is a BYSTANDER: while a racing pair is held, a write of an unrelated grant for the same
  user is refused too, because the decision refuses a set that holds any pair. It costs access, never
  safety, and the refusal says the cause may be a concurrent write. None of these costs is a liveness
  guarantee: racing writers that retry the same way can keep refusing each other.
*)

ASSUME /\ \A p \in Forbidden : p \subseteq Grants /\ Cardinality(p) = 2
       /\ Verify \in BOOLEAN /\ ReadSeesCommitted \in BOOLEAN
       /\ CrashAfterWrite \in BOOLEAN /\ Revoker \in BOOLEAN

Clean(S) == \A p \in Forbidden : ~(p \subseteq S)

VARIABLES held, initHeld, target, pc, outcome, snap

vars == <<held, initHeld, target, pc, outcome, snap>>

Pcs      == {"check", "write", "verify", "revoke", "done", "crashed"}
Outcomes == {"none", "accepted", "refused", "crashed"}

TypeOK == /\ held \subseteq Grants
          /\ initHeld \subseteq Grants
          /\ target \in [Writers -> Grants]
          /\ pc \in [Writers -> Pcs]
          /\ outcome \in [Writers -> Outcomes]
          /\ snap \in [Writers -> SUBSET Grants]

Init == /\ held \in {S \in SUBSET Grants : Clean(S)}
        /\ initHeld = held
        /\ target \in [Writers -> Grants]
        /\ pc = [w \in Writers |-> "check"]
        /\ outcome = [w \in Writers |-> "none"]
        /\ snap = [w \in Writers |-> {}]

Check(w) == /\ pc[w] = "check"
            /\ snap' = [snap EXCEPT ![w] = held]
            /\ IF Clean(held \cup {target[w]})
                  THEN /\ pc' = [pc EXCEPT ![w] = "write"]
                       /\ UNCHANGED outcome
                  ELSE /\ pc' = [pc EXCEPT ![w] = "done"]
                       /\ outcome' = [outcome EXCEPT ![w] = "refused"]
            /\ UNCHANGED <<held, initHeld, target>>

Write(w) == /\ pc[w] = "write"
            /\ held' = held \cup {target[w]}
            /\ IF Verify
                  THEN /\ pc' = [pc EXCEPT ![w] = "verify"]
                       /\ UNCHANGED outcome
                  ELSE /\ pc' = [pc EXCEPT ![w] = "done"]
                       /\ outcome' = [outcome EXCEPT ![w] = "accepted"]
            /\ UNCHANGED <<initHeld, target, snap>>

VerifyStep(w) ==
    LET seen == IF ReadSeesCommitted THEN held ELSE snap[w] \cup {target[w]}
    IN  /\ pc[w] = "verify"
        /\ IF Clean(seen)
              THEN /\ pc' = [pc EXCEPT ![w] = "done"]
                   /\ outcome' = [outcome EXCEPT ![w] = "accepted"]
              ELSE /\ pc' = [pc EXCEPT ![w] = "revoke"]
                   /\ UNCHANGED outcome
        /\ UNCHANGED <<held, initHeld, target, snap>>

Revoke(w) == /\ pc[w] = "revoke"
             /\ held' = held \ {target[w]}
             /\ pc' = [pc EXCEPT ![w] = "done"]
             /\ outcome' = [outcome EXCEPT ![w] = "refused"]
             /\ UNCHANGED <<initHeld, target, snap>>

Crash(w) == /\ CrashAfterWrite
            /\ pc[w] = "verify"
            /\ pc' = [pc EXCEPT ![w] = "crashed"]
            /\ outcome' = [outcome EXCEPT ![w] = "crashed"]
            /\ UNCHANGED <<held, initHeld, target, snap>>

Remove(g) == /\ Revoker
             /\ g \in held
             /\ held' = held \ {g}
             /\ UNCHANGED <<initHeld, target, pc, outcome, snap>>

Next == \/ \E w \in Writers : Check(w) \/ Write(w) \/ VerifyStep(w) \/ Revoke(w) \/ Crash(w)
        \/ \E g \in Grants : Remove(g)

Spec == Init /\ [][Next]_vars

Quiescent == \A w \in Writers : pc[w] \in {"done", "crashed"}

NoForbiddenPair == Quiescent => Clean(held)

InvSomeAccepted == (Quiescent /\ initHeld = {}
                    /\ \A w \in Writers : Clean({target[w]}))
                   => \E w \in Writers : outcome[w] = "accepted"

Attributable == \A p \in Forbidden :
                    p \subseteq held => \E w \in Writers : pc[w] \in {"verify", "revoke"} /\ target[w] \in p

AcceptedKept == Quiescent => \A w \in Writers : outcome[w] = "accepted" => target[w] \in held
=============================================================================
