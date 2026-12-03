------------------------- MODULE TransportInboundPump -------------------------
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS Pumps,                  \* competing consumer processes on one endpoint
          N,                      \* messages (queue half) / records (Kafka half); one ordering key, broker order 1..N
          MaxAttempts,            \* terminal policy: dead-letter once the attempt count reaches this
          MaxFaults,              \* bound on crashes, early lock expiries, early lease expiries, rebalances
          Kafka,                  \* TRUE: check the Kafka partition half only. FALSE: the queue half only.
          LightAnswersDuplicate,  \* TRUE: a claim held elsewhere is answered "duplicate" -> Ack
          KafkaCommitsAcked,      \* TRUE: Kafka commits the acknowledged offset rather than min(owed)
          BrokerCounts,           \* TRUE: the broker increments a delivery count on every delivery
          AttemptsFromBroker,     \* TRUE: the pump reads attempts from the broker count; FALSE: the inbox count
          ClaimExpires,           \* TRUE: an inbox claim carries a lease that can lapse
          HasDeadLetter,          \* TRUE: Reject moves the message to a dead-letter destination
          KeyReleasedOnRequeue,   \* TRUE: a requeued, crashed or failed head releases its key (variant b)
          HandlerCanFail          \* FALSE: every handler invocation succeeds (the no-failure order arm)
CONSTANT  None                    \* a model value: no pump holds the lock or the claim

(*
SCOPE:

WHAT IS MODELLED. One inbound endpoint served by competing pumps over one broker, in two halves
checked separately (constant Kafka) because they share no state.

  QUEUE HALF (the SQS, RabbitMQ, Service Bus, Pub/Sub shape). broker[m] in {Present, Gone, DLQ};
  a delivery lock lock[m] (a pump, or none) that can lapse while the pump still holds the
  delivery; a broker delivery count count[m]; an inbox record inbox[m] = [st in {None, Held,
  Processed}, holder, live (lease not lapsed), n (durable failed-attempt count)]; done[m], the
  number of successful handler invocations, saturating at 2. An acknowledgement through ANY
  delivery of m removes m -- the worst case, a stale delivery handle that still acknowledges.
  Per message a pump does: Receive -> Claim (inbox) -> RunHandler (which also completes the inbox
  record under the holder's term) | HandlerFail -> Settle (Ack | Requeue | Reject).
  All messages share ONE ordering key: message j may be received only while every earlier
  message has left the broker or has released the key (the head-of-key permit).

  KAFKA HALF. One partition of N records. kst[r] in {unread, inflight, done}; committed is the
  committed position (records 1..committed are declared dealt with); kpos the fetch position.
  Records are dispatched concurrently and finish in any order. A Rebalance cancels every
  in-flight record (never acknowledged) and resumes fetching from the committed position.

ABSTRACTED AWAY. Handler bodies (a counter); serialization and the type map (S6); tenancy (S7);
broker internals beyond lock, requeue and commit; real time, so the requeue delay appears only
as fairness; payloads. Faults (crash, early lock expiry, early lease expiry, rebalance) are
bounded by MaxFaults, so liveness is claimed only for finitely many faults, which is the
premise of spec L1. A lease whose holder no longer holds the message lapses eventually (weak
fairness); an early lapse while the holder still works is a bounded fault.

CORRESPONDENCE. The settle mapping is TransportInboundPump settlement in
src/Dispatch/Excalibur.Dispatch.Transport.Abstractions/Pump/TransportInboundPump.cs
(InFlightElsewhere -> requeue; attempts from ReportsDeliveryCount or the durable count; Reject
only with a dead-letter destination, refused at startup otherwise). The inbox claim is
InboxMiddleware (full mode: a leased claim; light mode: an in-flight marker) in
src/Dispatch/Excalibur.Dispatch/Middleware/Inbox/InboxMiddleware.cs. The Kafka commit position
is KafkaPartitionProgress.BeginDelivery/TrySettle (position = min owed) in
src/Dispatch/Excalibur.Dispatch.Transport.Kafka/KafkaPartitionProgress.cs.

PROPERTIES. NoLoss (S1): a message the broker no longer holds (Gone) was completed by some
handler; DLQ is a safe exit. CommitBelowOwed: every record at or below the committed position is
done. Leaves (L1): every message eventually leaves the broker. KeyOrder is NOT claimed: it is
checked only to refute the ordered-under-failure variant, and to show order holds absent faults.
*)


Msgs == 1..N
Stages == {"idle", "recv", "claimed", "toAck", "inflight", "failed"}
Sat(x) == IF x + 1 > MaxAttempts THEN MaxAttempts ELSE x + 1

VARIABLES broker, lock, count, inbox, done, stage, held, released, faults,
          kst, committed, kpos

qvars == <<broker, lock, count, inbox, done, stage, held, released>>
kvars == <<kst, committed, kpos>>
vars == <<qvars, faults, kvars>>

TypeOK ==
    /\ broker \in [Msgs -> {"Present", "Gone", "DLQ"}]
    /\ lock \in [Msgs -> Pumps \cup {None}]
    /\ count \in [Msgs -> 0..MaxAttempts]
    /\ inbox \in [Msgs -> [st : {"None", "Held", "Processed"}, holder : Pumps \cup {None},
                            live : BOOLEAN, n : 0..MaxAttempts]]
    /\ done \in [Msgs -> 0..2]
    /\ stage \in [Pumps -> Stages]
    /\ held \in [Pumps -> Msgs \cup {None}]
    /\ released \in [Msgs -> BOOLEAN]
    /\ faults \in 0..MaxFaults
    /\ kst \in [Msgs -> {"unread", "inflight", "done"}]
    /\ committed \in 0..N
    /\ kpos \in 0..N

Init ==
    /\ broker = [m \in Msgs |-> "Present"]
    /\ lock = [m \in Msgs |-> None]
    /\ count = [m \in Msgs |-> 0]
    /\ inbox = [m \in Msgs |-> [st |-> "None", holder |-> None, live |-> FALSE, n |-> 0]]
    /\ done = [m \in Msgs |-> 0]
    /\ stage = [p \in Pumps |-> "idle"]
    /\ held = [p \in Pumps |-> None]
    /\ released = [m \in Msgs |-> FALSE]
    /\ faults = 0
    /\ kst = [r \in Msgs |-> "unread"]
    /\ committed = 0
    /\ kpos = 0

\* ------------------------------- queue half --------------------------------
Free(p) == /\ stage' = [stage EXCEPT ![p] = "idle"]
           /\ held' = [held EXCEPT ![p] = None]

HeadOfKey(m) == \A i \in Msgs : i < m => (broker[i] # "Present" \/ released[i])

Receive(p, m) ==
    /\ ~Kafka
    /\ stage[p] = "idle" /\ broker[m] = "Present" /\ lock[m] = None /\ HeadOfKey(m)
    /\ stage' = [stage EXCEPT ![p] = "recv"]
    /\ held' = [held EXCEPT ![p] = m]
    /\ lock' = [lock EXCEPT ![m] = p]
    /\ count' = IF BrokerCounts THEN [count EXCEPT ![m] = Sat(count[m])] ELSE count
    /\ released' = [released EXCEPT ![m] = FALSE]
    /\ UNCHANGED <<broker, inbox, done, faults, kvars>>

Claim(p) ==
    LET m == held[p] IN
    /\ ~Kafka /\ stage[p] = "recv"
    /\ CASE inbox[m].st = "Processed" ->
              stage' = [stage EXCEPT ![p] = "toAck"] /\ inbox' = inbox
         [] inbox[m].st = "Held" /\ (inbox[m].live \/ ~ClaimExpires) ->
              /\ stage' = [stage EXCEPT ![p] = IF LightAnswersDuplicate THEN "toAck" ELSE "inflight"]
              /\ inbox' = inbox
         [] OTHER ->
              /\ stage' = [stage EXCEPT ![p] = "claimed"]
              /\ inbox' = [inbox EXCEPT ![m] = [@ EXCEPT !.st = "Held", !.holder = p, !.live = TRUE]]
    /\ UNCHANGED <<broker, lock, count, done, held, released, faults, kvars>>

\* Success, then Complete(term): only the current holder finalizes the inbox record (S2).
RunHandler(p) ==
    LET m == held[p] IN
    /\ ~Kafka /\ stage[p] = "claimed"
    /\ done' = [done EXCEPT ![m] = IF @ = 2 THEN 2 ELSE @ + 1]
    /\ inbox' = IF inbox[m].st = "Held" /\ inbox[m].holder = p
                THEN [inbox EXCEPT ![m] = [@ EXCEPT !.st = "Processed", !.holder = None, !.live = FALSE]]
                ELSE inbox
    /\ stage' = [stage EXCEPT ![p] = "toAck"]
    /\ UNCHANGED <<broker, lock, count, held, released, faults, kvars>>

\* Failure; the durable attempt count is incremented under the lease.
HandlerFail(p) ==
    LET m == held[p] IN
    /\ ~Kafka /\ HandlerCanFail /\ stage[p] = "claimed"
    /\ inbox' = IF inbox[m].st = "Held" /\ inbox[m].holder = p
                THEN [inbox EXCEPT ![m] = [@ EXCEPT !.n = Sat(@)]]
                ELSE inbox
    /\ stage' = [stage EXCEPT ![p] = "failed"]
    /\ UNCHANGED <<broker, lock, count, done, held, released, faults, kvars>>

ReleaseLock(p, m) == lock' = IF lock[m] = p THEN [lock EXCEPT ![m] = None] ELSE lock
ReleaseHold(p, m) ==
    inbox' = IF inbox[m].st = "Held" /\ inbox[m].holder = p
             THEN [inbox EXCEPT ![m] = [st |-> "None", holder |-> None, live |-> FALSE, n |-> @.n]]
             ELSE inbox
ReleaseKey(m) == released' = IF KeyReleasedOnRequeue THEN [released EXCEPT ![m] = TRUE] ELSE released

Attempts(m) == IF AttemptsFromBroker THEN count[m] ELSE inbox[m].n

Settle(p) ==
    LET m == held[p] IN
    /\ ~Kafka /\ stage[p] \in {"toAck", "inflight", "failed"}
    /\ CASE stage[p] = "toAck" ->
              \* Ack, through any delivery, removes the message.
              /\ broker' = [broker EXCEPT ![m] = IF @ = "Present" THEN "Gone" ELSE @]
              /\ ReleaseLock(p, m) /\ inbox' = inbox /\ released' = released
         [] stage[p] = "inflight" ->
              \* InFlightElsewhere: requeue with delay; the claim is not ours to release.
              /\ broker' = broker /\ ReleaseLock(p, m) /\ inbox' = inbox /\ ReleaseKey(m)
         [] stage[p] = "failed" /\ Attempts(m) >= MaxAttempts ->
              \* Terminal: Reject.
              /\ broker' = [broker EXCEPT ![m] = IF @ = "Present"
                                                   THEN (IF HasDeadLetter THEN "DLQ" ELSE "Gone")
                                                   ELSE @]
              /\ ReleaseLock(p, m) /\ ReleaseHold(p, m) /\ released' = released
         [] stage[p] = "failed" /\ Attempts(m) < MaxAttempts ->
              \* Retryable: requeue with delay.
              /\ broker' = broker /\ ReleaseLock(p, m) /\ ReleaseHold(p, m) /\ ReleaseKey(m)
    /\ Free(p)
    /\ UNCHANGED <<count, done, faults, kvars>>

\* A crash drops the process: the broker releases its delivery lock; its inbox claim stays until
\* the lease lapses.
Crash(p) ==
    /\ ~Kafka /\ faults < MaxFaults /\ stage[p] # "idle"
    /\ ReleaseLock(p, held[p])
    /\ ReleaseKey(held[p])
    /\ Free(p)
    /\ faults' = faults + 1
    /\ UNCHANGED <<broker, count, inbox, done, kvars>>

\* The broker lock lapses while the pump still holds the delivery: a concurrent redelivery.
EarlyLockExpire(m) ==
    /\ ~Kafka /\ faults < MaxFaults /\ lock[m] # None
    /\ lock' = [lock EXCEPT ![m] = None]
    /\ faults' = faults + 1
    /\ UNCHANGED <<broker, count, inbox, done, stage, held, released, kvars>>

\* The inbox lease lapses while its holder is still working.
EarlyLeaseExpire(m) ==
    /\ ~Kafka /\ ClaimExpires /\ faults < MaxFaults /\ inbox[m].st = "Held" /\ inbox[m].live
    /\ inbox' = [inbox EXCEPT ![m].live = FALSE]
    /\ faults' = faults + 1
    /\ UNCHANGED <<broker, lock, count, done, stage, held, released, kvars>>

Orphaned(m) == LET h == inbox[m].holder IN
               h # None /\ (held[h] # m \/ stage[h] \notin {"claimed", "failed"})

OrphanLeaseExpire(m) ==
    /\ ~Kafka /\ ClaimExpires /\ inbox[m].st = "Held" /\ inbox[m].live /\ Orphaned(m)
    /\ inbox' = [inbox EXCEPT ![m].live = FALSE]
    /\ UNCHANGED <<broker, lock, count, done, stage, held, released, faults, kvars>>

\* ------------------------------- Kafka half --------------------------------
KFetch ==
    /\ Kafka /\ kpos < N
    /\ kst' = [kst EXCEPT ![kpos + 1] = IF @ = "done" THEN "done" ELSE "inflight"]
    /\ kpos' = kpos + 1
    /\ UNCHANGED <<committed, qvars, faults>>

\* KafkaPartitionProgress: position = the lowest offset still owed.
PrefixDone(k) == CHOOSE c \in 0..N : (\A r \in 1..c : k[r] = "done") /\ (c = N \/ k[c + 1] # "done")

KFinish(r) ==
    /\ Kafka /\ kst[r] = "inflight"
    /\ kst' = [kst EXCEPT ![r] = "done"]
    /\ LET pos == IF KafkaCommitsAcked THEN r ELSE PrefixDone([kst EXCEPT ![r] = "done"])
       IN committed' = IF pos > committed THEN pos ELSE committed
    /\ UNCHANGED <<kpos, qvars, faults>>

Rebalance ==
    /\ Kafka /\ faults < MaxFaults
    /\ kst' = [r \in Msgs |-> IF kst[r] = "inflight" THEN "unread" ELSE kst[r]]
    /\ kpos' = committed
    /\ faults' = faults + 1
    /\ UNCHANGED <<committed, qvars>>

Next ==
    \/ \E p \in Pumps, m \in Msgs : Receive(p, m)
    \/ \E p \in Pumps : Claim(p) \/ RunHandler(p) \/ HandlerFail(p) \/ Settle(p) \/ Crash(p)
    \/ \E m \in Msgs : EarlyLockExpire(m) \/ EarlyLeaseExpire(m) \/ OrphanLeaseExpire(m)
    \/ KFetch \/ Rebalance \/ \E r \in Msgs : KFinish(r)

Fairness ==
    /\ \A p \in Pumps, m \in Msgs : WF_vars(Receive(p, m))
    /\ \A p \in Pumps : /\ WF_vars(Claim(p))
                        /\ WF_vars(RunHandler(p) \/ HandlerFail(p))
                        /\ WF_vars(Settle(p))
    /\ \A m \in Msgs : WF_vars(OrphanLeaseExpire(m))

Spec == Init /\ [][Next]_vars /\ Fairness

\* --------------------------------- properties --------------------------------
NoLoss == \A m \in Msgs : broker[m] = "Gone" => done[m] > 0

CommitBelowOwed == \A r \in 1..committed : kst[r] = "done"

KeyOrder == \A i, j \in Msgs : (i < j /\ done[j] > 0) => (done[i] > 0 \/ broker[i] # "Present")

\* For the adequacy probe only: states equal up to renaming the pumps count once.
PumpSymmetry == Permutations(Pumps)

Leaves ==\A m \in Msgs : <>(broker[m] # "Present")
=============================================================================
