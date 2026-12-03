------------------------- MODULE ProjectionRebuildFence -------------------------
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS Procs,          \* rebuild instances (processes); each starts at most once
          N,              \* events at global positions 1..N
          FencedClear,    \* TRUE: the clear refuses a token below the fence and records its own
          FencedWrites,   \* TRUE: a page write refuses below the fence, atomically with the CAS
          WriteByEpoch,   \* TRUE: the write presents the MEMBER's epoch (the token its creator cleared
                          \* with, recorded at bind, adopted on resume). FALSE: the writer's own token.
          FencedCompletion, \* TRUE: release/Completed refuses when the member's epoch is below the fence
          LazyRecovery,    \* TRUE: a RESUMER refused by the fence releases that member by binding (CAS)
                           \* and restarts once with clear-then-bind under its own token
          Solo             \* liveness only: a process that starts once every other one has stopped or
                           \* finished, i.e. "the stalls have stopped". A model value outside Procs disables it.

(*
SCOPE:

WHAT IS MODELLED. One projection destination (one tenant partition) rebuilt in place by up to
|Procs| rebuild instances. Each instance captures a fencing token from one strictly increasing
counter when it starts; acquisition order is arbitrary, so any instance may hold a larger token
than one already running, which is how lease loss appears here: the superseded holder keeps
running until something refuses it. Nothing else checks the lease -- the model grants the old
holder NO help from EnsureHeld, so every safety argument rests on the destination fence, the row
CAS and the checkpoint CAS alone.

  start    reads the progress member. Present -> RESUME (adopt its binding, fold from its
           checkpoint). Absent -> CLEAR, then BIND, as two separate steps.
  clear    one atomic step: refuse when FencedClear /\ token < fence; else fence := token (when
           FencedClear) and delete every live row.
  bind     creates the member with a fresh binding at checkpoint 0 if none exists, else stops.
  page     one event per page. READ the row; an event at or below the row's position is
           AlreadyFolded (skipped). The process may pause between READ and WRITE indefinitely.
  write    one atomic step: refuse when FencedWrites /\ token < fence; else insert-if-absent (an
           absent read) or CAS on the position read; the state written is the state READ plus this
           page's event. A refused CAS is settled when the stored position is at or beyond the page,
           otherwise the page is re-read.
  ckpt     CAS on (binding, expected checkpoint); a mismatch stops the process.
  release  at the end, CAS on binding -> member removed, rebuild reports Completed. With
           FencedCompletion it also refuses when the member's epoch is below the fence.

WHICH TOKEN A WRITE PRESENTS IS THE FINDING. The bind records the token its creator cleared with
as the member's EPOCH, and a resumer adopts it. Presenting the writer's OWN lease token
(WriteByEpoch = FALSE) is refuted: a holder that read "no member", then cleared while a superseded
holder bound a member between that read and the clear, leaves a member whose checkpoint describes
rows that no longer exist; a later resumer holds a LARGER token than the fence, passes, and writes a
row from its page alone. Presenting the epoch refuses every write against a member older than the
latest clear, which is the property the fence exists for.

COMPLETION MUST BE FENCED TOO. Release-by-binding alone (FencedCompletion = FALSE) is refuted: a
holder that finished its fold, stalled, and was re-cleared under by a newer rebuild still owns the
member's binding, so its release succeeds and it reports Completed over an empty destination. If
the newer rebuild then never finishes, that report is the only thing anyone sees.

LAZY RECOVERY IS WHAT MAKES IT LIVE. A member whose epoch is below the fence is refused by every
resumer; with LazyRecovery a resumer refused by the fence, at a write or at completion, releases that
member by binding (CAS) and restarts once with clear-then-bind under its own token. Liveness is
LiveSoloCompletes under weak fairness: once the stalls stop (Solo starts after every rival has
stopped or finished), a rebuild completes with every key at its last event. Without recovery that
property is violated: the rebuild started after the stalls resumes a stale member and stops.

Every rebuild in this model rebuilds the same projection under the same run fingerprint, so a bind
that finds an existing member always STOPS; replacing a member from a DIFFERENT run is not modelled.
The implementation replaces a member recorded on an OLDER clear when its own bind finds one, and that
branch is covered by unit arms, not by this model.

COMPLETION IS ONE STEP HERE AND TWO IN THE CODE. The model checks the fence and releases atomically.
The implementation releases by binding and THEN reads the fence (GetRebuildFenceAsync), reporting
Completed only if the fence still records the member's epoch. That is the same check taken at a later
instant: at the read, every key is at its last event and no clear has run since the epoch's, so the
report is true at that instant. A clear after the read is a new rebuild with its own progress.

ABSTRACTED AWAY. Real lease timing and renewal; transport and batching (a page is one event);
tenants and partitions; serialization; retries of transient faults; erasure. STORE ATOMICITY IS
ASSUMED, NOT MODELLED: each provider claims to make the fenced clear and the fenced write each ONE
indivisible step (one transaction / one conditional batch). Where a provider cannot (the search
stores, whose delete-by-query and document write are not conditional on the fence), this model
says nothing about it.

CORRESPONDENCE.
  src/Excalibur/Excalibur.EventSourcing/Projections/ProjectionRebuildService.Durable.cs
      ReplayDurablyAsync / BeginOrResumeAsync (start, clear, bind, release), FoldPageAsync (page,
      write via the live apply delegate, ckpt).
  src/Excalibur/Excalibur.EventSourcing.Abstractions/IPositionedProjectionStore.cs
      ClearAsync(fencingToken)  = clear;  the fenced UpsertAtPositionAsync overload = write;
      GetRebuildFenceAsync      = the fence read at completion.
  src/Excalibur/Excalibur.EventSourcing/Projections/ProjectionRebuildProgress.cs
      RunFingerprint / Epoch    = the member's epoch, carried in its fingerprint.

INVARIANTS.
  InvNoGap        every present row at position q holds exactly its key's events at or below q,
                  each folded once. A row missing its prefix is the silent defect: the position
                  says the prefix is there, so nothing ever re-reads it.
  InvCompletedOk  a rebuild that reports Completed leaves every key with events at its last event.

NON-VACUITY. The FencedWrites = FALSE arm MUST violate InvNoGap (the A/B/C interleaving: A reads K
absent and pauses; B resumes A's member, finishes, releases; C clears, binds, folds from 0; A
writes K from its page alone; C skips K's earlier events). That arm failing is the proof the
invariant can see the defect; the shipped arm holding is then evidence, inside this scope only.
*)

VARIABLES fence, nextTok, nextBind, rows, member, pc, tok, bind, ckpt, rd, completedBad

vars == <<fence, nextTok, nextBind, rows, member, pc, tok, bind, ckpt, rd, completedBad>>

\* Two keys; odd positions fold into k1, even into k2, so k1 has a prefix (1) below a later event (3).
Keys == {"k1", "k2"}
EvKey == [e \in 1..N |-> IF e % 2 = 1 THEN "k1" ELSE "k2"]

Absent == [present |-> FALSE, pos |-> 0, folded |-> {}, count |-> 0]
NoMember == [exists |-> FALSE, binding |-> 0, ckpt |-> 0, epoch |-> 0]
EventsOf(k, upto) == {e \in 1..upto : EvKey[e] = k}
LastOf(k) == IF EventsOf(k, N) = {} THEN 0 ELSE CHOOSE e \in EventsOf(k, N) : \A f \in EventsOf(k, N) : f <= e

Init == /\ fence = 0
        /\ nextTok = 1
        /\ nextBind = 1
        /\ rows = [k \in Keys |-> Absent]
        /\ member = NoMember
        /\ pc = [p \in Procs |-> "idle"]
        /\ tok = [p \in Procs |-> 0]
        /\ bind = [p \in Procs |-> [id |-> 0, epoch |-> 0, resumed |-> FALSE, recovered |-> FALSE]]
        /\ ckpt = [p \in Procs |-> 0]
        /\ rd = [p \in Procs |-> Absent]
        /\ completedBad = FALSE

Start(p) == /\ pc[p] = "idle"
            /\ p = Solo => \A q \in Procs \ {Solo} : pc[q] \in {"done", "stopped"}
            /\ tok' = [tok EXCEPT ![p] = nextTok]
            /\ nextTok' = nextTok + 1
            /\ IF member.exists
                 THEN /\ bind' = [bind EXCEPT ![p] = [id |-> member.binding, epoch |-> member.epoch,
                                                            resumed |-> TRUE, recovered |-> FALSE]]
                      /\ ckpt' = [ckpt EXCEPT ![p] = member.ckpt]
                      /\ pc' = [pc EXCEPT ![p] = "read"]
                 ELSE /\ pc' = [pc EXCEPT ![p] = "clear"]
                      /\ UNCHANGED <<bind, ckpt>>
            /\ UNCHANGED <<fence, nextBind, rows, member, rd, completedBad>>

Clear(p) == /\ pc[p] = "clear"
            /\ IF FencedClear /\ tok[p] < fence
                 THEN /\ pc' = [pc EXCEPT ![p] = "stopped"]
                      /\ UNCHANGED <<fence, rows>>
                 ELSE /\ fence' = IF FencedClear THEN tok[p] ELSE fence
                      /\ rows' = [k \in Keys |-> Absent]
                      /\ pc' = [pc EXCEPT ![p] = "bind"]
            /\ UNCHANGED <<nextTok, nextBind, member, tok, bind, ckpt, rd, completedBad>>

Bind(p) == /\ pc[p] = "bind"
           /\ IF member.exists
                THEN /\ pc' = [pc EXCEPT ![p] = "stopped"]
                     /\ UNCHANGED <<member, nextBind, bind, ckpt>>
                ELSE /\ member' = [exists |-> TRUE, binding |-> nextBind, ckpt |-> 0, epoch |-> tok[p]]
                     /\ bind' = [bind EXCEPT ![p] = [id |-> nextBind, epoch |-> tok[p],
                                                     resumed |-> FALSE, recovered |-> bind[p].recovered]]
                     /\ nextBind' = nextBind + 1
                     /\ ckpt' = [ckpt EXCEPT ![p] = 0]
                     /\ pc' = [pc EXCEPT ![p] = "read"]
           /\ UNCHANGED <<fence, nextTok, rows, tok, rd, completedBad>>

\* The page is the event after the checkpoint. A finished fold goes to release.
Read(p) == /\ pc[p] = "read"
           /\ IF ckpt[p] = N
                THEN /\ pc' = [pc EXCEPT ![p] = "release"]
                     /\ UNCHANGED rd
                ELSE LET e == ckpt[p] + 1
                         r == rows[EvKey[e]]
                     IN /\ rd' = [rd EXCEPT ![p] = r]
                        /\ pc' = [pc EXCEPT ![p] = IF r.present /\ r.pos >= e THEN "ckpt" ELSE "write"]
           /\ UNCHANGED <<fence, nextTok, nextBind, rows, member, tok, bind, ckpt, completedBad>>

Write(p) == /\ pc[p] = "write"
            /\ LET e == ckpt[p] + 1
                   k == EvKey[e]
                   cur == rows[k]
                   r == rd[p]
               IN IF FencedWrites /\ (IF WriteByEpoch THEN bind[p].epoch ELSE tok[p]) < fence
                    THEN /\ pc' = [pc EXCEPT ![p] =
                                 IF LazyRecovery /\ bind[p].resumed /\ ~bind[p].recovered
                                 THEN "recover" ELSE "stopped"]
                         /\ UNCHANGED rows
                    ELSE IF cur.present = r.present /\ (r.present => cur.pos = r.pos)
                      THEN /\ rows' = [rows EXCEPT ![k] =
                                 [present |-> TRUE, pos |-> e, folded |-> r.folded \cup {e},
                                  count |-> r.count + 1]]
                           /\ pc' = [pc EXCEPT ![p] = "ckpt"]
                      ELSE /\ pc' = [pc EXCEPT ![p] = IF cur.present /\ cur.pos >= e THEN "ckpt" ELSE "read"]
                           /\ UNCHANGED rows
            /\ UNCHANGED <<fence, nextTok, nextBind, member, tok, bind, ckpt, rd, completedBad>>

Ckpt(p) == /\ pc[p] = "ckpt"
           /\ IF member.exists /\ member.binding = bind[p].id /\ member.ckpt = ckpt[p]
                THEN /\ member' = [member EXCEPT !.ckpt = ckpt[p] + 1]
                     /\ ckpt' = [ckpt EXCEPT ![p] = ckpt[p] + 1]
                     /\ pc' = [pc EXCEPT ![p] = "read"]
                ELSE /\ pc' = [pc EXCEPT ![p] = "stopped"]
                     /\ UNCHANGED <<member, ckpt>>
           /\ UNCHANGED <<fence, nextTok, nextBind, rows, tok, bind, rd, completedBad>>

\* Lazy recovery: release the stale member by binding (CAS), then clear-then-bind under my own token.
Recover(p) == /\ pc[p] = "recover"
              /\ IF member.exists /\ member.binding = bind[p].id
                   THEN /\ member' = NoMember
                        /\ bind' = [bind EXCEPT ![p].recovered = TRUE, ![p].resumed = FALSE]
                        /\ pc' = [pc EXCEPT ![p] = "clear"]
                   ELSE /\ pc' = [pc EXCEPT ![p] = "stopped"]
                        /\ UNCHANGED <<member, bind>>
              /\ UNCHANGED <<fence, nextTok, nextBind, rows, tok, ckpt, rd, completedBad>>

Complete == \A k \in Keys : LastOf(k) > 0 => rows[k].present /\ rows[k].pos = LastOf(k)

Release(p) == /\ pc[p] = "release"
              /\ IF member.exists /\ member.binding = bind[p].id
                    /\ ~(FencedCompletion /\ bind[p].epoch < fence)
                   THEN /\ member' = NoMember
                        /\ pc' = [pc EXCEPT ![p] = "done"]
                        /\ completedBad' = (completedBad \/ ~Complete)
                   \* A completion refused BY THE FENCE takes the same lazy recovery as a fenced write.
                   ELSE /\ pc' = [pc EXCEPT ![p] =
                                IF FencedCompletion /\ LazyRecovery /\ bind[p].resumed /\ ~bind[p].recovered
                                   /\ member.exists /\ member.binding = bind[p].id /\ bind[p].epoch < fence
                                THEN "recover" ELSE "stopped"]
                        /\ UNCHANGED <<member, completedBad>>
              /\ UNCHANGED <<fence, nextTok, nextBind, rows, tok, bind, ckpt, rd>>

Step(p) == Start(p) \/ Clear(p) \/ Bind(p) \/ Read(p) \/ Write(p) \/ Ckpt(p) \/ Release(p) \/ Recover(p)
Next == \E p \in Procs : Step(p)

Spec == Init /\ [][Next]_vars

\* Every process that can step eventually does: no stall lasts forever.
FairSpec == Spec /\ \A p \in Procs : WF_vars(Step(p))

\* Once the stalls have stopped, a rebuild started alone reports Completed, with every key at its
\* last event (InvCompletedOk carries the "every key" half when it is also checked).
LiveSoloCompletes == <>(pc[Solo] = "done" /\ Complete)

TypeOK == /\ fence \in 0..Cardinality(Procs)
          /\ member.ckpt \in 0..N
          /\ \A p \in Procs : pc[p] \in {"idle", "clear", "bind", "read", "write", "ckpt", "release", "recover", "done", "stopped"}

InvNoGap == \A k \in Keys : rows[k].present =>
               /\ rows[k].folded = EventsOf(k, rows[k].pos)
               /\ rows[k].count = Cardinality(rows[k].folded)

InvCompletedOk == ~completedBad
=============================================================================
