# Architecture — Excalibur.LeaderElection

## Which event-driven pattern this is

NONE OF THE FOUR, AND IT IS NOT AN EVENT-DRIVEN SUBSYSTEM AT ALL. Leader election is a coordination
primitive: mutual exclusion over a role, with fencing so a stale leader's writes can be refused. It raises
no domain events and carries no state for a consumer to replicate.

It appears in an event-driven system because the subsystems that ARE event-driven need single-writer
guarantees -- an outbox drain, a projection host, a scheduler. Those contracts own their own patterns; this
one owns only who is allowed to run.


> **Guarantee contract for leader election.** This document is the source of truth for *what mutual-exclusion
> guarantee each provider offers, how it is achieved, and which of those guarantees is actually enforced by a
> test.* It is a contributor + integrator reference. Keep it current: any change to an acquire, renew, expiry,
> or fencing path updates this file, verified at architectural review.

## The guarantee

**At most one leader per resource, bounded by the provider's expiry mechanism and its grace period.**

Stated falsifiably: two candidates contending for the same resource never both observe themselves as leader
**except** during a window bounded by the incumbent's lease expiry plus its configured grace period. Outside
that window the election is mutually exclusive. It is **not** a distributed lock strong enough to protect a
non-idempotent side effect on its own — see *Consumer obligations*.

Sub-guarantees:

| # | Property | Statement |
|---|---|---|
| **M1** | Mutual exclusion | Of N concurrent candidates for one resource, at most one holds leadership at any instant. |
| **M2** | Liveness | Some candidate does acquire leadership, and leadership transfers after the incumbent stops or its lease lapses. Mutual exclusion alone is satisfied by electing nobody, so this arm is part of the contract. |
| **F1** | Fencing | A leadership tenure carries a monotonic fencing token, so a superseded leader presenting a stale token is rejected fail-closed by a downstream fenced resource. **Token order equals tenure order**: if one tenure's claim takes effect before another's, its token is strictly smaller, and a candidate whose claim was superseded cannot obtain a token greater than the current holder's. |
| **G1** | Grace bound | A candidate that cannot confirm its own leadership relinquishes within its grace period. The grace period is a hard upper bound on time-to-relinquish; a provider may relinquish sooner but never later. |
| **M3** | Failed release | A release or cleanup that fails while the election is running does not end the candidate's participation: it attempts again at its next retry interval. A release that fails because the election is being stopped is reported by `StopAsync`/`DisposeAsync`, and a restart is then refused. |

## How it is achieved (per provider)

| Provider | Acquire primitive | Expiry | Fencing token | Grace / skew |
|---|---|---|---|---|
| **Kubernetes** | `Lease` object replaced under an API-server `resourceVersion` compare-and-swap; a lost race surfaces as a `409 Conflict` | `renewTime` + lease duration, renewed on a timer | **Native and co-atomic** — the token is the Lease's own transition counter, advanced by the same write that changes the holder, and the advance is computed from the counter read out of the same lease object whose `resourceVersion` the write is conditioned on. *(Corrected: this row previously recorded that the transition predicate read the process's cached belief rather than the store's reported holder. That defect is fixed — both safety decisions now derive from the store — and the row is updated rather than left standing, because a stale defect record argues against its own fix.)* Local authority now expires independently of pending SDK work: `IsLeader` and `CurrentLeadership` derive from a monotonic proof deadline at `RenewInterval + GracePeriod` from the confirmed request start. Retirement seals further ownership operations and queues the loss notification; consumer callbacks may delay delivery. Actual SDK operations and resource shutdown still join completion, so this is not a finite RPC-completion or shutdown bound for an uncooperative client | **Two-clock**: the incumbent writes `renewTime` from its own clock and the challenger judges it against the challenger's, so the explicit grace addend must exceed the worst-case inter-candidate skew |
| **MongoDB** | `FindOneAndUpdate` whose *update* is an aggregation pipeline: takeover eligibility is decided **server-side inside the same document operation**, so there is no read-decide-write window | `expiresAt` field, renewed on a timer. The lock document is never deleted: release expires it in place, and no TTL index reaps it, because it carries the fencing counter. Local authority derives from a monotonic deadline at `RenewIntervalSeconds + GracePeriod` from the start of the last successful acquisition or renewal request (`MongoDbLeaderElection.cs`, `RenewalTenureDeadline`), so a leader whose renewals fail relinquishes at that deadline | **Native and co-atomic** — the lock document's own `fencingToken`, incremented by the same pipeline write that grants the claim (`MongoDbLeaseStore.AcquireAsync`). Every acquisition, including the recorded holder's, is a new tenure with a new token; renewal and release match on holder *and* token. A takeover is refused at `long.MaxValue` rather than wrapping. The registered provider is a reader of that field and exposes no mint | Compared **server-side against the database's own clock**, plus a takeover grace covering the incumbent's renewal jitter. The constructor rejects `RenewIntervalSeconds + GracePeriod >= LeaseDurationSeconds + TakeoverGraceSeconds`, the configuration in which local belief could outlast the earliest takeover |
| **SQL Server** | `sp_getapplock` (exclusive, session-owned) on a hardened, non-pooled connection — the lock *is* the claim | Connection-session scoped; verified by reading the app-lock mode back, yielding a three-state answer | **Co-atomic with the claim on the default registration**: the acquisition runs `sp_getapplock` and, only if it is granted, draws `NEXT VALUE FOR` on the per-resource `SEQUENCE` in the same batch on the same dedicated session, so a session that loses the lock before the draw obtains no token. Fail-closed: a draw failure or exhaustion releases the session and declares no tenure | Strict comparison against elapsed monotonic time. Supports an **accelerate-only** early relinquish on a definitive loss — it can only shorten time-to-relinquish, never extend past the grace period |
| **PostgreSQL** | `pg_try_advisory_lock` on a dedicated, non-pooled session — the advisory lock *is* the claim | Connection-session scoped; verified by re-reading the lock's presence for this backend | **Co-atomic with the claim on the default registration**: one statement on the lock session, `SELECT CASE WHEN pg_try_advisory_lock(k) THEN nextval(seq) END`, so a token is drawn only while that backend holds the lock. Exhaustion fails closed and releases the lock | Strict comparison against elapsed monotonic time. Deliberately has **no** accelerate path, so grace is the sole bound |
| **Redis** | `SET key value NX PX ttl` — the single-shot set-if-absent is the claim | **Server-side TTL** is the real expiry; renewal is an owner-token compare-then-extend script, so a non-owner cannot extend | **Co-atomic with the claim on the default registration**: one Lua script runs `SET NX PX` and, only on success, `INCR` of the fencing key, so a candidate whose claim was superseded cannot advance the counter past the current holder's token. A failed or exhausted mint deletes the key just set. The fencing key is derived to share the lock key's Redis Cluster hash slot (`RedisFencingTokenProvider.CounterKey`: a hash-tagged lock key keeps `fencing:` + key, any other key becomes `fencing:{key}`), so a cluster runs the script; a counter still held under the pre-hash-tag `fencing:` + key seeds the new key, so earlier tokens stay below new ones. A lock key containing `}` with no hash tag cannot be co-located; on a cluster its claim fails with the client's cross-slot `RedisCommandException` and the election does not lead, rather than minting separately. Proven against a real single-node cluster by `RedisClusterFencingClaimShould` | Expiry safety rests entirely on the Redis server's TTL and never on a client clock; the client-side grace only governs how quickly a candidate self-demotes after a renewal fault |
| **Consul** | Session-scoped KV acquire — the Consul server enforces one holder per session | Session TTL, renewed on a timer, plus a lock delay that defers reacquisition after invalidation | **Co-atomic with the claim on the default registration**: the session lock on the leader key and the compare-and-set increment of the counter key are one Consul KV transaction, so either both commit or neither does. Fail-closed on exhaustion and on an unreadable counter, before anything is claimed | Grace period, enforced client-side on the renewal and monitor paths, on top of the Consul server's session TTL and lock delay |
| **InMemory** | First-come-first-served insert into a process-local dictionary, taken **only while the candidate is running** — the acquisition re-reads its own lifecycle state after the insert and hands the resource straight back if it stopped in between, because the timer callback and the start path can both be racing a shutdown and an entry check cannot establish the invariant. Release is a **compare-and-remove against the releasing candidate's own id**, so a candidate can only ever relinquish its own tenure — its shutdown, dispose, and unhealthy step-down paths are separate and none excludes the others, so a release that merely removed *the resource* could delete a successor's record | **None** — leadership ends only on stop, dispose, or the unhealthy step-down path | **Present, minted in-process.** A per-resource `long` counter in the shared process state (`InMemoryLeaderElectionSharedState.FencingTokens`), incremented atomically per mint (`ConcurrentDictionary.AddOrUpdate`); fail-closed at `long.MaxValue`. The provider and the process are the same thing here, so an in-process counter is a genuinely correct arbiter — not a weaker stand-in for the distributed providers' external counters | Not applicable — no lease timestamp exists |

**Token order equals tenure order on every built-in default registration, because every one assigns the token
in the same atomic step as the claim.** Kubernetes advances its Lease transition counter in the ownership CAS;
MongoDB increments the lock document's counter in the claiming pipeline write; SQL Server and PostgreSQL draw
the sequence on the lock session in the claiming batch or statement; Redis runs claim and `INCR` in one Lua
script; Consul commits the lock and the counter compare-and-set in one KV transaction; the in-memory provider
mints in-process. A mint sequenced *after* the claim on a separate channel is not equivalent even when it fails
closed: a candidate that claims and stalls can mint after its successor did, raise the high-water mark past the
real holder's token, and so get the holder's writes refused and its own admitted. The `*TenureOrder*`,
`*TokenOrder*` and `*FollowsTenureOrder*` arms below construct exactly that interleaving.

**An independently composed issuer is refused.** SQL Server, PostgreSQL, Redis and Consul take the atomic path
only with their own built-in provider. An independently registered `IFencingTokenIssuer` is a different
authority that could only be minted after the claim, so every registration path of those four elections refuses
it: resolving the election or its factory throws `InvalidOperationException` naming the selected issuer
(`FencingTokenDefaultRegistration.SelectClaimMintingIssuer`, called from each provider's DI factory). The
built-in provider and `WithoutFencingTokens()` both resolve. An election constructed directly through its public
constructor with an independent issuer is not checked and still mints after the claim. On Redis Cluster the
fencing key shares the lock key's slot by construction, so there is no cross-slot fallback. MongoDB and
Kubernetes have no such path: their elections never consult an issuer.

### Fencing capabilities and counter-history boundary

`IFencingTokenProvider` is the read/validation capability. `IFencingTokenIssuer` extends it with an actual mint; the Consul, PostgreSQL, Redis, SQL Server and in-memory elections register one. Kubernetes and MongoDB expose only the reader: their elections advance a native counter inside the claim itself. The default issuer registration projects the selected reader without taking ownership of it twice. Explicit independent issuer registrations are application-owned authority composition.

Validation requires a recorded positive mark and a positive presented value at or above that mark. It is a read-time check, not proof of issuance or a promise about future state. Consumers pin the tenure token and enforce it at the protected resource's write linearization point. **F1 assumes the authority's counter history survives.** Deleting, resetting or rolling back that history can admit a stale token; a larger value is not a durable tenure identity. This profile does not solve counter-reset recovery.

### Counter-history obligations and verification limits

Every contender for one resource must share its election's mark authority. Reads must not fall back to a lagging replica. A read fault/cancellation prevents middleware dispatch and propagates its original failure; it is not converted to a stale-token answer. Consumers discard a pinned tenure token on loss and stop admitting new work; in-flight writes still require resource-side fencing.

| Provider | Counter-history obligation / reset hazard | Store restart/restore evidence |
|---|---|---|
| In-memory | Election and counter must share the same `InMemoryLeaderElectionSharedState` instance. The default is one static process-local instance; separately supplied instances are separate scopes. Process restart loses history by design. | Process-local only; no durable restart guarantee |
| SQL Server | Retain the resource sequence and its authoritative history. DROP, RESTART or restoring older state can regress/reset it. Read the selected writable authority, not a read-only replica. | UNVERIFIED for restart/restore durability configurations |
| PostgreSQL | Retain the resource sequence/history; DROP, RESTART or old backup restoration can reset it. Standby/read-only reads are not a valid authority fallback. | UNVERIFIED for restart/restore durability configurations |
| Redis | Keep the fencing key without expiry/eviction and preserve its history through the chosen persistence/failover policy. Primary-only routing does not detect lost/restored history. | UNVERIFIED for persistence, eviction and failover/reset configurations |
| Consul | Retain the fencing KV key/history and use consistent authority reads. Deletion or old snapshot restoration can reset it. | UNVERIFIED for restart/snapshot-restore history |
| MongoDB | Retain the lock document: the counter lives on it, so deleting it or re-adding a TTL index on `expiresAt` resets the counter. Preserve majority-acknowledged history; old backup restoration can regress it. On start the counter is raised to the value earlier versions minted in the separate `<collection>_fencing` collection, so keep that collection until every candidate runs a version that reads the lock document, and do not run candidates of both shapes against one resource at once. | UNVERIFIED for restart/restore durability configurations |
| Kubernetes | Retain the Lease transition history. Deleting/recreating the Lease resets its native counter; an API-server restart is distinct from deleting that object. | UNVERIFIED for restart/restore/object-recreation history |

These are falsifiable operator obligations and explicit evidence gaps, not proof that configuration detects or mitigates a reset. No provider supplies a durable tenure identity across history replacement. Existing conformance and local-provider passes are not restart/restore certification.

### The tenure/token invariant, and the shape that enforces it structurally

**A reported tenure carries a usable fencing token whenever fencing is configured.**
`Leadership.FencingToken` is null if and only if the deployment configured no fencing; an implementation
that cannot obtain a usable token does not report a tenure, it relinquishes. That is what lets a
downstream guard admit a null token as a deliberate opt-out rather than treat it as an unknown.

**The invariant must hold on every path that declares a tenure, and acquisition is not the only one.** A
tenure can also be concluded from a store read — a recovery after a write whose response was lost, or a
poll confirming this candidate still holds the claim. Those paths cannot see the acquisition path's
checks and must make the same decision themselves.

**Measured across all seven providers, the discriminator is not the provider — it is whether leadership
is PARAMETERISED or DERIVED:**

| shape | providers | why |
|---|---|---|
| **parameterised** — `BecomeLeader(long fencingToken)` / the tenure kernel's `Publish(..., fencingToken, ...)` | PostgreSQL, Redis, SQL Server, MongoDB | the token is an argument, so a tenure cannot be declared without one; the only sentinel call site is the explicitly-unconfigured path. Structurally safe, by signature and call-site enumeration |
| declared once, immediately after a successful mint | in-memory | a single declaration site on the acquire path |
| **derived** from stored state | Kubernetes, Consul | every assignment to the state leadership is derived FROM is another declaration of leadership — including ones a background poll makes |

**Both providers that carried the defect were the derived ones, and neither hid on the acquisition path.**
Kubernetes concluded a tenure from a lost-response recovery and adopted whatever counter the store
reported, leaving the no-token sentinel standing when the count was absent. Consul's monitor assigned the
cached holder identity from a key read — and because `IsLeader` is derived from it, that assignment *was*
a declaration, which also raised the became-leader event.

**The Consul route is worth stating in full because no step in it is wrong.** The claim succeeds, the mint
fails, the acquisition path correctly relinquishes, the release is refused — the store answers that the
key was not released, which is a real and handled answer — and moments later the poll truthfully reports
this candidate as the holder. Every step correct, the composition unfenced. A reviewer looking for a
mistaken step will not find one.

**So when adding a provider: prefer passing the token to whatever declares leadership.** Where that is not
possible, enumerate every assignment to the state leadership is derived from and treat each as a tenure
declaration.

### A release that fails (M3)

Every tenure, including an acquisition attempt that lost the race, ends in a retirement that releases what the
attempt may hold. On the six remote providers the actor settles that retirement through one step,
`RenewalTenureDeadline.SettleRetirementAsync`. If the retirement failed or was cancelled and no stop was
requested, the kernel returns to idle and the actor continues. This is safe because local leadership is
cleared when the retirement begins, each attempt carries a new owner proof, and the stale claim is bounded on
the server: by the lease or session TTL (Redis, Consul, Kubernetes, MongoDB) or by the dedicated, non-pooled
session, which is disposed even when the release call fails (SQL Server, PostgreSQL). The cost is at most one
lease duration before another candidate can acquire. If the actor retired because its run was asked to stop,
or the kernel has been told to stop, the failure is kept.

Evidence: `RenewalTenureDeadlineShould` (`BeginAgainAfterARetirementFailsWhileStillRunning`,
`BeginAgainAfterARetirementIsCanceledWhileStillRunning`, `KeepARetirementFailureOnceAStopIsRequested`,
`KeepARetirementFailureWhenTheActorSawTheStopFirst`), each condition of the guard mutant-proven, and
`RedisTenureProtocolShould.KeepCompetingAfterAReleaseFailsWhileStillRunning` through the Redis actor. The
stop-time half is held per provider by the existing refuse-restart arms. **UNVERIFIED:** no arm drives a
failed mid-run release through the PostgreSQL, SQL Server, Consul or Kubernetes actors; they share the kernel
step. Nothing here ran against a real server with an injected release failure.

Not provided: if a session provider's release fails and disposing the session also fails, the lock may stay
held by that session until the server ends it; the candidate keeps attempting and cannot acquire meanwhile.

## Health-based electors

Every elector implementing `IHealthBasedLeaderElection` — SQL Server, PostgreSQL, Consul, Kubernetes and
in-memory — holds the properties below with `StepDownWhenUnhealthy` (the default). SQL Server and PostgreSQL
reach them by wrapping the provider's elector and adding a health record per candidate; Consul, Kubernetes and
in-memory implement the interface directly and gate acquisition on the local health instead.

| # | Property | Statement |
|---|---|---|
| **H1** | Step-down | A leader whose `UpdateHealthAsync(false)` has completed is no longer leader. |
| **H2** | Recovery | A candidate suspended by H1 competes again once an `UpdateHealthAsync(true)` completes, unless the host stopped it in between. A stopped candidate is never restarted by a health report. |
| **H3** | Suspension | While a candidate's last report was unhealthy, it holds no tenure and acquires none. Restarting the election does not end the suspension; only a healthy report does. |

**H3 is stated over the LOCAL tenure and deliberately not over the backing store's own lease record.** The
observable predicate is `IsLeader` / `CurrentLeadership`, which is what gates a consumer's leader-only work.
No atomic step spans "the store granted the lease" and "this process recorded a tenure", so a suspended
candidate can briefly be the store's named holder while leading nothing; that window is bounded by the
release described under *A release that fails (M3)* and is recorded under Known gaps rather than claimed away.

H3 is what makes H1 more than a release. Releasing leadership without recording the report lets the
acquisition loop compete again one retry interval later and win the lease nobody else took — the candidate
resumes the work its operator declared it unfit for, and flaps for as long as it stays unhealthy. For the
directly-implementing providers the suspension is therefore recorded **in the same critical section as the
retirement it implies**, and eligibility is re-read inside the expression that publishes a tenure rather than
checked before it: `ConsulLeaderElection.cs:244`/`:271`, `KubernetesLeaderElection.cs:313`/`:348`,
`InMemoryLeaderElection.cs:703`.

The suspension is recorded independently of whether the health report could be *published*. Kubernetes and
SQL Server-style providers store health inside the leadership record, so a candidate that is not the leader
cannot publish at all — and a suspended candidate is never the leader. Tying the two together would leave a
suspended candidate unable to publish the report that would release it, suspended for the life of the
process.

**Evidence that H3 RED-detects a violation:**
`LeaderElectionConformanceTestKit.UpdateHealth_UnhealthyCandidateShouldNotRetakeLeadershipUntilHealthy`, run by
every provider's conformance suite. It asserts both halves — a suspended candidate does not return, and a
recovered one does — because each alone admits a broken provider: safety alone is satisfied by a candidate
permanently suspended after one bad probe, liveness alone by one that never suspended. Per-provider arms:
`KubernetesHealthStepDownShould` (four arms: the suspension, the recovery, an unhealthy report landing
mid-acquisition, and a candidate with step-down disabled that must still compete; each mutant-proven).

How the wrappers achieve H1/H2: the unhealthy report stops the inner elector and records the suspension; the healthy report clears the
record and then starts the inner elector (`UpdateHealthAsync` in each wrapper). The record is cleared before the
start because health reports are not serialised against each other, and a step-down landing during the start
must not be erased. A start that fails is stopped and stays suspended, so the next healthy report retries. A
host stop clears the record through the lifetime's stop delegate, which runs again after in-flight reports are
joined.

Evidence: `HealthWrapperRecoveryShould` (unit, both providers, each guard mutant-proven) and
`SqlHealthWrapperRecoveryShould` / `PostgresHealthWrapperRecoveryShould` (real SQL Server and PostgreSQL; the
PostgreSQL arm mutant-proven). These are example-based tests; no model of the report/stop interleavings has
been checked.

### A health report says whether it was published, and the providers genuinely differ

**Guarantee (H3).** `UpdateHealthAsync` returns a `HealthUpdateOutcome`. `Applied` means the report is
published and visible through `GetCandidateHealthAsync` on the candidates that provider can observe.
`NotParticipating` means there was nothing to publish against. `NotLeader` means the provider can only
publish health as the leader. A store or transport failure is **not** an outcome member — it throws, so
"the store was unreachable" can never arrive as `Applied`.

`Unknown = 0` exists because the carrier is a returned value, so the default is reachable through a test
double returning `Task.FromResult(default)` or an uninitialised field. It never means success. **Callers
test `Applied` by name**; deciding success by excluding the known refusals means a member added later
begins life as a false success.

| provider | reports | because |
|---|---|---|
| **Kubernetes** | `Applied`, `NotParticipating`, **`NotLeader`** | health lives in the Lease's annotations and writing the Lease requires ownership proof, so a competing follower cannot publish at all |
| **Consul** | `Applied`, or throws | each candidate's health is its own KV key, so a follower can publish; there is no ownership proof to require |
| **SQL Server, PostgreSQL** | `Applied`, or throws | the health row is keyed by candidate rather than by leadership, and the shared lifetime either runs the write or throws |
| **InMemory** | `Applied`, `NotParticipating` | nothing to write into when the candidate is not running; its state check and its disposal check are one branch, which is why never-started, stopped and disposed are a single member rather than three |

**The divergence that is deliberate and visible:** a candidate that never started still gets a row on SQL
Server and PostgreSQL (observable through `GetCandidateHealthAsync`), where InMemory has nowhere to put one
and reports `NotParticipating`. Both answers are true of what the call did, which is what the outcome
reports. The contract does not normalise them, because normalising would mean one provider lying.

**The consumer obligation this creates.** `GetCandidateHealthAsync` returns the candidates the provider can
**observe**, not all candidates. On a provider that reports `NotLeader`, your own health is absent from that
result — treat an absent candidate as unobservable, never as unhealthy or as absent from the election. A
drain decision taken on the fleet's health is correct on four providers and silently incomplete on
Kubernetes unless you read your own report's outcome.

Evidence: `LeaderElectionCriticalFixesShould` asserts the signature and the return type **per
implementation** (all five, including PostgreSQL — the enumeration listed four for as long as the provider
existed, which is how a divergence in an unenumerated implementation stays invisible).

**Both** conformance kits now carry three health arms, so every derived provider suite inherits them — the
shared base, and the shipped `LeaderElectionConformanceTestKit` in `Excalibur.Testing.Conformance`. In each
that is in-memory in the unit shard, and Consul, Kubernetes, MongoDB, PostgreSQL, Redis and SQL Server
against real infrastructure. The shipped kit matters separately from the base, because a consumer who
implements `IHealthBasedLeaderElection` can only reach the shipped one: until the arms landed there, the
kit verified everything **except** the capability those implementations provide, and two of its own
derivers are the health-based provider suites. They assert the properties that hold for **every**
implementation, which is what either kit can honestly require given the divergence above: an outcome is
never `Unknown` in any lifecycle state (never-started, started, stopped); `Applied` means **this** report
is observable; and a disposed election throws `ObjectDisposedException`.
Each is gated by a type test against the real object
rather than a declared capability, so a provider that implements the interface cannot opt out and one that
does not cannot be mis-declared as supporting health.

All three are mutant-proven against the in-memory provider, in both kits: return `Unknown` from the
not-participating path, return `Applied` from the publishing path without performing the write, and delete
the disposal guard — each reddens exactly its own arm and leaves the other two green. The second mutant is
the one worth re-running before trusting this paragraph: it fails on the *metadata* assertion rather than
the presence one, because the candidate is already observable from `StartAsync`, so an arm that asserted
only presence would have passed it.

**Still UNVERIFIED, and narrower than before:** the arms establish the universal properties, not the
per-provider outcome *table* above. Nothing yet constructs a competing follower and asserts Kubernetes
answers `NotLeader` where Consul answers `Applied`, which is the divergence a consumer's drain logic
actually depends on. The rung floor for this seam is R4 and R3/R4 remain unmet; three conformance arms are
sampling-class and say nothing about the state space.

*(Superseded wording, quoted so a reader who inherited it recognises it: "**UNVERIFIED as a conformance
property:** the shared leader-election conformance base does not exercise health at all, so no derived arm
establishes the outcome per provider against real infrastructure." True when written; the arms landed the
same day.)*

What this does not provide:

- **A candidate that is not the leader when it reports unhealthy keeps competing** and can acquire leadership
  while unhealthy; it steps down at its next unhealthy report. Mutual exclusion is unaffected.
- **While suspended, `StartAsync` returns successfully without starting anything.** Only a healthy report ends
  the suspension.
- If stopping the inner elector throws during a step-down, the suspension is not recorded and the candidate
  does not resume on a healthy report; stop and start it.
- A report made concurrently with a host stop can throw `InvalidOperationException`; the stop still wins.

## Consumer obligations

- **Leadership is advisory unless you fence the resource you are protecting.** Pin `CurrentLeadership` once per
  tenure, carry its fencing token into every write, and require the downstream store to reject a stale token.
  Checking a boolean "am I leader" before acting is not sufficient: the answer can be stale by the time the
  write lands.
- **Do not use the in-memory provider to protect anything shared.** It has no expiry, and its mutual exclusion
  is process-local — two processes each elect their own leader. It does carry a fencing token (an in-process
  counter — see F1 above), which fences a stale in-process leader against a live one in the same process, but
  that is not a substitute for cross-process protection.
- **Set the grace period below the tolerance of whatever you are protecting.** It is the upper bound on how
  long a candidate that has lost contact may still believe it leads.
- **Prefer idempotent leader-only work.** Every provider's guarantee has an expiry-plus-grace window; idempotent
  work makes that window harmless rather than merely unlikely.
- **When a fenced resource refuses your token, relinquish; do not keep renewing.** Renewal keeps the token, so
  a leader whose token fell behind the resource's high-water (an election-store failover, a restored counter)
  is refused for its whole tenure. `ILeaderProcessingGate.RelinquishAsync` stops and restarts the election so
  the next acquisition mints a fresh token; both outbox drains call it when the fence refuses a token the gate
  still reports, passing the high-water the store's fence diagnostics report
  (`IFencedOutboxStoreDiagnostics`, read once on the refusal path, never per message). While the refused tenure
  still holds the lock, the gate raises the election's counter to that mark (`IFencingTokenFloor`, backed by
  `IFencingTokenIssuer.AdvanceTokenAsync`), so the next acquisition mints `max(counter, observed) + 1` and one
  relinquish is enough. The raise never lowers a counter: SQL Server reserves the gap with
  `sp_sequence_get_range`, Redis and Consul raise it atomically (a script, a check-and-set), the in-memory
  counter takes the maximum, and PostgreSQL runs `setval(GREATEST(...))` inside a transaction that first takes
  the sequence's own lock (`ALTER SEQUENCE`), so every concurrent `nextval` waits for the raise instead of
  interleaving between its read and its write. That holds whether or not the refused tenure still holds the
  advisory lock — and a refused tenure is exactly the one most likely to have lost it to a new leader, whose claim
  mints concurrently. Evidence: `PostgresFencingTokenRaiseShould` (real PostgreSQL: raises racing concurrent mints
  never re-issue a token; the raise lands on the floor from a created, never-drawn sequence and from a drawn one,
  and never lowers it). Where the store
  reports no high-water, or the election cannot raise its counter, the next token comes from the counter and
  leadership converges one tenure per refusal. Evidence: `LeaderElectionProcessingGateRelinquishShould`
  (in-memory, real registration: one relinquish with an observed mark 1000 above the counter mints above it;
  a mark below the counter leaves it alone), `RelinquishAboveTheFenceHighWaterShould` (SQL Server, PostgreSQL,
  Redis and Consul against the real store, election and gate resolved from each provider's registration; the
  issuer arms prove the raise lands exactly on the floor and a lower floor never lowers the counter), and
  `OutboxProcessorTenureShould` / `MessageBusOutboxTenureShould` (both drains pass the store's recorded mark).
- **A notification callback must not wait for the disposal of the election instance that raised it.**
  `BecameLeader`, `LostLeadership` and `LeaderChanged` are delivered on a drain that disposal joins:
  disposal cancels its linked token, *then* awaits the producers, and a producer completes only once the
  drain has finished delivering. A handler that blocks until the same instance has finished disposing is
  therefore waiting on a drain that is waiting on it, and nothing downstream breaks the tie. Our side is
  kept out of that cycle by cancelling **before** joining — every producer wait observes the linked token,
  so the join completes while a handler is still running — but no ordering on our side can rescue a
  handler that waits for `Dispose`/`DisposeAsync` to return. Hand leader-transition work that must outlive
  the callback to your own host; do not await this instance from inside its own notification.
  **UNVERIFIED:** the cancel-before-join ordering that keeps this one-sided is not currently bound by a
  test, so it is stated here as a property of the present implementation rather than an enforced one. A
  reordering would reintroduce the cycle and no arm would go red.

## Evidence (conformance)

**TWO conformance kits bind this contract, and every sentence below names which one it measures.** A
coverage claim that names no kit is the defect this section already cost the project once: the shared base
in `tests/Shared/**/LeaderElectionConformanceTestBase.cs`, derived by all seven providers, and the shipped
`LeaderElectionConformanceTestKit` in `Excalibur.Testing.Conformance`, derived by eleven classes — eight
provider suites against real infrastructure, the in-memory suite in the unit shard, and two probes that
derive the kit in order to test its own wiring check. They overlap
on mutual exclusion and takeover and diverge elsewhere — renewal and idempotence are the base's alone — so
**a gap stated over the CONTRACT must be measured against the UNION, never against one kit.** The
consolidation to one kit per contract is a separate, tracked piece of work.

Between them they cover the contract including **both** arms — mutual exclusion under concurrent contention
(safety) *and* acquisition, renewal-over-time, and takeover-after-stop (liveness). The table immediately
below is the **shared base**.

| Guarantee | Conformance arm |
|---|---|
| M1 mutual exclusion | `ConcurrentContention_OnlyOneLeader` — of four concurrent starters, exactly one leads |
| M1 agreement | `ConcurrentContention_AllCandidatesAgreeOnLeader`. **Provider-conditional:** where the claim IS a lock (`sp_getapplock`, `pg_try_advisory_lock`) the lock carries no holder identity, so a follower cannot name the leader and is not asked to. Those providers override this arm to assert what the primitive does guarantee — exactly one leader, and the leader can name itself |
| M2 acquisition | `StartAsync_AcquiresLeadership_WhenNoCompetition` |
| M2 renewal | `Leader_MaintainsLeadership_OverTime`, plus `Leader_DoesNotRaiseLostLeadership_WhileRenewing` as its safety twin |
| M2 transfer | `LeaderChange_NewCandidateBecomesLeader_WhenCurrentLeaderStops`, `LeaderChange_CompetitorReceivesLeaderChangedEvent` |
| Release | `StopAsync_RelinquishesLeadership`, `StopAsync_RaisesLostLeadershipEvent` |
| F1 fencing — **the no-token-issued half, all seven providers** | `FencingTokenProviderConformanceTestKit` — fourteen behavioral cases from nine behavior arms, plus one arm-wiring guard, derived once per real provider: in-memory (no infrastructure, so it runs on every unit pass) and Postgres, SQL Server, Redis, MongoDB, Consul and Kubernetes against real servers. The load-bearing arms are the two the whole provider family lacked: a resource for which no token was ever issued reads back as no token, and refuses **every** token presented against it -- the minimum of the signed 64-bit domain, `-1`, `0`, `1`, `2` and its maximum. Zero and one are the values the shipped inversions admitted; the maximum is there because the failure is an inversion and not an off-by-one, so a mark reported as a low value admits the top of the domain as readily as the bottom. The rest bind strict positivity, monotonicity across handovers, refusal of a superseded token, admission of the pinned incumbent — the liveness arm, without which a fence that refuses everything passes every safety arm while protecting nothing — and distinct tokens under concurrent minting. **There are two never-issued states and only the second detects the catalog-column inversion:** a store holding nothing at all, which the sequence-backed providers answer correctly whichever column they read, and a mark-bearing artifact that **exists and was never advanced**, which `UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken` constructs. That arm is gated on a declared property rather than on a silent absence, so which substrates have the state can be counted: Postgres, SQL Server, Kubernetes and MongoDB declare it — a sequence exists before it is drawn from, a Lease exists carrying a transition count of zero, and a MongoDB lock document can exist carrying no counter — and for the other three it is unreachable through the provider. **The arm count does not change when that gate flips**, because a gated arm asserts its own declaration and reports a pass; the declared property in source is the only signal that it tests anything, which is the cost of gating an arm on a substrate capability. Each arm is RED-proven against a mutation of the provider it guards, and each mutation reddens only that provider's suite |
| F1 fencing — **SQL Server**, the catalog-column inversion in detail | `SqlServerLeaderElectionFencingShould` — against a real SQL Server: the mint is strictly monotonic across handovers and issues 40 distinct tokens under concurrent minting, a superseded token is refused, a candidate that cannot mint never leads and frees the lock, the high-water mark reads back as the token last issued, and **a sequence that exists but was never drawn reports no token at all, so the fence refuses every token including the value the sequence's own `START WITH` would suggest**. That last arm is the RED detector for a fail-OPEN inversion: the per-resource sequence is created and first drawn in one batch with no enclosing transaction, so an interruption between the two leaves a created, never-drawn sequence — and a high-water read taken from the catalog's `current_value` (declared `NOT NULL`, documented as reporting `START WITH` when the sequence has never been used) answers 1 for that state and admits 1 and every value above it. Reading `last_used_value` (nullable, the last value actually generated) is what makes never-issued expressible |
| F1 relinquish-on-mint-failure — **Consul and in-memory** | `ConsulRelinquishesOnMintFailureShould`, `InMemoryLeaderElectionFencingShould` — a mint that fails for a cause **other than** domain exhaustion releases the lock the candidate just took and never declares leadership, which is the half both previously kept only for exhaustion. The in-memory provider holds a process-local dictionary entry rather than a lease, so it has nothing to time the stall out: a candidate that kept the entry blocked every other in-process candidate for the life of the process. Each binds three arms: the transient failure (the reachable one), exhaustion as a regression, and a liveness arm proving a successful mint leads and does **not** release — without which a provider that released unconditionally would pass the other two while leading nobody. MongoDB has no separate mint to fail; its exhaustion boundary is bound by `FencingTokenServerSideOverflowShould` (a counter at the maximum 64-bit value refuses the takeover and is not wrapped; at `long.MaxValue - 1` the candidate takes the final token) |
| F1 token order equals tenure order — **MongoDB, SQL Server, PostgreSQL, Redis, Consul** | `MongoDbFencingTokenFollowsTenureOrderShould`, `SqlServerFencingTokenOrderShould`, `PostgresFencingTokenTenureOrderIntegrationShould`, `RedisFencingTenureOrderShould`, `ConsulTokenOrderFollowsTenureOrderShould` — against each real store: candidate A claims and is stalled by an internal seam placed immediately after the claim step; A's claim is lost (lease expiry, killed session or backend, deleted key, destroyed session); B takes over and leads; A resumes. Each asserts the high-water mark is still B's token, B's token still validates, and any token A holds is smaller. Each was RED against the claim-then-mint code (the mark became A's later token) and each has an uncontested-leader liveness arm. `MongoDbLeaderElectionFencingShould` adds strictly increasing tokens across handovers, a counter that survives a graceful release, and distinct tokens for tenures begun under concurrent contention |
| G1 grace bound — **MongoDB** | `MongoDbLeaderRelinquishesWithinGraceShould` — a controllable clock and a store whose every write starts failing: the leader stops reporting leadership and raises `LostLeadership` once within `RenewInterval + GracePeriod`, and the liveness arm keeps a leader whose renewals succeed leading well past that point. The shared deadline itself is bound by `RenewalTenureDeadlineShould`. **For the other providers this document names no per-provider arm that binds G1 end to end; treat their G1 as UNVERIFIED here** |
| F1 exhaustion boundary — **Kubernetes**, acquisition and reader | `KubernetesElectionExhaustionRuleShould` + `KubernetesFencingTokenExhaustionShould` — `leaseTransitions` is a 32-bit counter. The election refuses an acquisition at the maximum because the next transition would overflow, and takes over when one value remains using the ownership CAS. The read-only provider exposes no mint capability and still reports and validates the final authoritative positive mark. The controls retain actor maximum refusal, maximum-minus-one takeover and reader agreement with both positive boundary values; a final mark is readable even though no further acquisition can advance it |
| F1 no-usable-token relinquish — **Kubernetes** | `KubernetesElectionRelinquishesOnUnusableTokenShould` — a Lease this candidate already holds that records no leadership transition yields no strictly-positive token, so the election gives the lease back and declares nothing, rather than reporting a token of zero. Five arms: it does not lead and raises no `BecameLeader` for a count of zero AND an absent count, it clears the holder in both, and a positive count still leads — the last being what stops the fix from being relinquish-always. The cost this closes was liveness, not safety: the provider refuses every token against a zero mark, so a consumer that pinned a zero had every protected operation refused for its whole tenure with nothing at acquisition saying why |
| F1 recovered-tenure token — **Kubernetes** | `KubernetesRecoveredTenureHasAUsableTokenShould` — the lost-race recovery route (a write the API server applied whose response was lost, replayed into a 409, then a re-read naming this candidate as holder) reaches the same question as acquisition by a different path and cannot see it. A recovered count that is absent, or zero, is not a usable token, so the lease is given back and no tenure is reported; a positive count still leads, which is what stops the fix being stand-down-always. Before this, an absent count left the no-token sentinel standing WHILE leadership was reported — and the sentinel renders as a NULL token, which is the documented signal for 'fencing is not configured', so the change-feed checkpoint guard admitted the write unconditionally. That is the fence being BYPASSED rather than un-advanced, and it is the one shape here whose cost is safety rather than liveness |
| Idempotence | `StartAsync_IsIdempotent`, `StopAsync_IsIdempotent`, `StopAsync_BeforeStart_DoesNotThrow` |
| M1 + M2 **through the public registration** | `SqlServerLeaderElectionMutualExclusionEndToEndShould` — two independently composed hosts contend for one resource against real SQL Server, exactly one leads, and the other takes over when it stops. Every kit binding above constructs its candidate directly, which proves the provider behaves when handed its dependencies and cannot observe whether a consumer's own registration yields a working election at all |


**F1's no-token-issued half was bound for one provider and is now bound for all seven.** Every provider already had a fencing test asserting that its mint is monotonic and that a candidate which cannot mint does not lead. None asserted the *other* half of fail-closed — that a resource for which no token was ever issued refuses **every** token rather than some plausible-looking default. That is the half three implementations got wrong independently, and the reason they could is that the test which would have failed existed in no suite their authors could copy from: validation is a high-water comparison of the form `token >= mark`, so a mark rendered as a low real-looking value admits everything, and the state that must admit nothing instead admits all. It is an inversion, not an off-by-one.

`FencingTokenProviderConformanceTestKit` now binds that half once, and **all seven providers derive it**. Kubernetes was the last and needed one thing settled first: its provider reads the Lease's own `leaseTransitions` rather than minting, so a mark is established by advancing the Lease rather than by calling the mint. The mechanism table's fencing column describes each mint; it does not establish that the absent-token state fails closed, which is what these arms do.

**Zero is unset, and that is the contract rather than a local choice.** Every fencing token is strictly positive, so for a provider reading a backing store's native counter an absent counter and a counter at zero are the same state: no transition has been recorded, so no token was ever issued. `KubernetesFencingTokenProvider` implements that — it answers no-token for both and refuses every token against them.

**The election once violated it and no longer does. Stated in the past tense deliberately: a fixed defect left in the present tense is a standing argument against its own fix.** It used to write a real token of zero on the already-holder path, reasoning in a comment that zero was the lesser evil against a sentinel the checkpoint guard would admit unconditionally. That weighed two bad options while a third was already specified: when no strictly-positive token can be issued the contract requires failing closed and relinquishing. Both acquisition and the lost-race recovery path now gate on `KubernetesFencingTokenProvider.IsUsableFencingToken` and give the lease back rather than declaring a tenure, and `KubernetesElectionRelinquishesOnUnusableTokenShould` and `KubernetesRecoveredTenureHasAUsableTokenShould` are the arms that keep it that way — including the liveness arm proving a positive count still leads, without which the fix would be relinquish-always. The cost it carried was liveness on the acquisition path — a consumer handed zero pinned it and had every protected operation refused for its whole tenure, with no error at acquisition — and safety on the recovery path, where the sentinel rendered as a null token, which is the documented signal for *fencing is not configured*.

**The arm that detects this provider's inversion is the unadvanced-mark one, not the two never-issued arms**, and the difference was measured rather than assumed. A fresh resource leaves no Lease at all, and an absent Lease is answered as no-token by the not-found path however the counter is interpreted — so against the two never-issued arms alone, reporting a transition count of zero as a real mark stays **green**. The reachable state is a Lease that *exists* carrying zero, which is its initial state and the state of a Lease at that name created by any other controller. That is what the unadvanced-mark arm constructs, and that is the arm the inversion reddens.

**The in-memory provider carries one additional arm outside the shared kit**, because it is the only
provider whose release paths are not serialised by a backing system:
`InMemoryLeaderElectionStaleReleaseShould` drives two of a leader's own release paths into each other
while a successor acquires between them, and fails if the successor is left believing it leads after its
record has been removed by someone else. **M1 admits no window here** — the exception clause in the
guarantee is bounded by lease expiry, and this provider has none — so any such interleaving is a plain
violation rather than a permitted transient. Its liveness twin asserts that stopping, disposing, and
stepping down still hand leadership on; a release predicate tightened until it never releases would
otherwise satisfy the safety arm while wedging the resource shut forever.

**A second additional arm, `InMemoryLeaderElectionStoppedAcquireShould`, binds the lifecycle half of the
same guarantee**: a candidate holds the resource only while it is running. Without expiry, a resource
taken by a candidate that has already stopped is held forever — its own dispose will not reclaim it,
because dispose stops first and a second stop returns without releasing — so every other candidate fails
permanently. The safety arms race a start against a stop, and a lease-renewal tick against a stop; the
liveness arms assert that a running candidate still acquires, still keeps the resource across renewal
ticks, and can still stand again after stopping, so a guard that released every acquisition would not
pass.

> ### All seven providers run this kit.
>
> **PostgreSQL, Redis, MongoDB, the in-memory provider, SQL Server, Consul and Kubernetes all derive the
> shared conformance base.** SQL Server is the second provider to need the follower-agreement override and
> for the same reason as PostgreSQL — `sp_getapplock` answers the session that attempted it and records no
> owner a third party can read back — so leader *discovery* is UNVERIFIED there by the nature of the
> primitive, while mutual *exclusion* is verified. Consul and Kubernetes bind the kit unchanged.
>
> **⚠ READ THE SCOPE OF THE SENTENCE ABOVE BEFORE QUOTING IT, because its predecessor was quoted without
> scope and cost three allocation decisions.** It is about *this* base, the one derived from
> `tests/Shared/**/LeaderElectionConformanceTestBase.cs`. **It was never the only kit binding mutual
> exclusion.** `Excalibur.Testing.Conformance`'s `LeaderElectionConformanceTestKit` carries
> `MultipleCandidate_OnlyOneBecomesLeader`, `MultipleCandidate_IncumbentShouldExcludeLaterCandidate` and
> `ConcurrentContention_ExactlyOneLeader`, and **ten classes derive it — including Kubernetes, SQL Server
> and Consul, each of which wires all three of those arms.** Measured rather than read: those three suites
> discover **64 arms** and run **64 passed, 0 skipped** against real Consul, SQL Server and k3s. So at the
> moment the
> predecessor sentence read "no arm of this kit enforces mutual exclusion or takeover on those three", that
> was true of *this* base and false of the subsystem. What this base added for those three was renewal and
> idempotence coverage, which the other kit does not carry — real, and not the split-brain gap it was read as.
>
> **MongoDB is the third, and it also binds the kit unchanged** — the lock document carries the holder's
> candidate id, so a follower can name the leader and the follower-agreement arm needs no override.
> Its candidates deliberately SHARE one client, unlike the PostgreSQL deriver's two: takeover is decided
> server-side inside a single `FindOneAndUpdate` whose update is an aggregation pipeline, so arbitration
> is a property of the document and the server's clock rather than of the connection — whereas
> `pg_try_advisory_lock` is session-scoped, and two Postgres candidates on one connection would hold one
> lock and could not contend at all.
>
> **Redis is the second cross-process provider under the kit, and it binds the kit UNCHANGED** — unlike
> PostgreSQL it needs no override of the follower-agreement arm, because Redis stores the candidate id as
> the lock's own value, so a follower genuinely can name the holder. Expiry is the server's `PX` TTL and
> each candidate opens its own multiplexer, so contention is between independent connections against one
> server. Non-vacuity is RED-proven against the trap the deriver documents: giving the candidates separate
> lock keys reddens `ConcurrentContention_OnlyOneLeader` and
> `ConcurrentContention_AllCandidatesAgreeOnLeader` and leaves the other fourteen arms green.
>
> ### ⚠ WHAT THESE DERIVERS ADD IS RENEWAL AND IDEMPOTENCE, NOT MUTUAL EXCLUSION — corrected after the fact
>
> **The sentences above are scoped to THIS kit and that scope is load-bearing. Read as a statement about the
> subsystem they would be false.** A second kit binds mutual exclusion for every provider and already did
> before any of these derivers existed: `LeaderElectionConformanceTestKit`, with eight container-backed
> derivers, 16 arms apiece, wiring `MultipleCandidate_OnlyOneBecomesLeader`,
> `MultipleCandidate_IncumbentShouldExcludeLaterCandidate` AND `ConcurrentContention_ExactlyOneLeader` —
> including for Redis and MongoDB.
>
> **So what the shared base adds, and the only thing it adds, is renewal and idempotence:**
> `Leader_MaintainsLeadership_OverTime`, `Leader_DoesNotRaiseLostLeadership_WhileRenewing`,
> `StartAsync_IsIdempotent`, `StopAsync_IsIdempotent` and `StopAsync_BeforeStart_DoesNotThrow`, none of
> which the other kit carries. That is worth having and it is not split-brain coverage.
>
> **Two measurement errors produced the overclaim and both are worth recognising.** The first was inherited:
> a known-gaps bullet had dropped the "of this kit" qualifier and generalised to the subsystem, so anyone
> allocating against it allocated against a gap that did not exist. The second was an instrument of this
> author's own — a regex enumerating wired arms as `=> Name()` reported the concurrent-contention arm as
> ABSENT for Redis, because that one call is written across two lines. **A pattern that assumes a layout
> returns a confident absence when the layout differs**, which is the same class as the search that found
> the duplication in the first place: it was found by an unrelated grep returning an unexpected directory,
> not by anyone asking whether a second kit existed.
>
> **PostgreSQL is the first *cross-process* provider under the kit, and `M1` holds there against a real
> container**: `ConcurrentContention_OnlyOneLeader` passes, which was the load-bearing unknown — a
> process-local implementation cannot exhibit the failure mode that matters, so the in-memory pass never
> evidenced it.
>
> ⚠ **THIS PARAGRAPH USED TO SAY THERE WERE "REMAINING" PROVIDERS WHOSE `M1` AND `M2` WERE UNVERIFIED, AND
> THAT "no failing test would report it if a future change broke them". BOTH HALVES ARE RETRACTED.** There
> are no remaining providers — all seven derive this base. And the second half was never scoped to this
> base: *no failing test* is a claim over the whole test population, which the ten derivers of
> `LeaderElectionConformanceTestKit` already falsified for every provider it named.
>
> **It is quoted rather than deleted because of HOW it survived.** The correction pass that fixed the
> Known-gaps bullet also walked this passage and updated its *count* from five to three while leaving the
> false assertion beside it intact. It is inside a block quote, which a prose pass reads as structure
> rather than as a claim — the same reason a false statement survives in a table cell or a bullet. After
> correcting a claim, re-enumerate mechanically and read every hit that is not flowing prose.
>
> The mechanism table above still describes mechanisms rather than proving them wired, which is why the
> conformance arms exist. That part always stood.

## Known gaps

- ~~**Three of seven providers are UNVERIFIED against the conformance kit.** This is the most significant gap
  in this subsystem and it is an evidence gap, not a known misbehaviour.~~ **WITHDRAWN, and it was wrong
  before it was closed.** All seven providers now derive the shared base, so the count is stale — but the
  claim was not merely stale, it was **unscoped**. The warning above it said "no arm of *this kit*", and this
  bullet dropped "this kit" and generalised to the subsystem. Mutual exclusion and takeover were bound on
  Kubernetes, SQL Server and Consul the whole time, by the eight classes deriving
  `LeaderElectionConformanceTestKit`. **An unscoped restatement of a scoped claim is how a pessimistic
  record becomes a work item**: three people read this bullet rather than the warning, and allocated
  derivers against a split-brain gap that did not exist. The coverage those derivers added is renewal and
  idempotence, which is worth having and is not what this bullet promised. When restating a scoped claim in
  a summary, carry the scope or do not restate it.
- **A suspended candidate can briefly remain the backing store's named holder while leading nothing.** H3 is a
  property of the local tenure, not of the store's lease record, because no atomic step spans the store's grant
  and this process recording a tenure. An unhealthy report arriving while an acquisition is in flight is
  refused a tenure, but the acquisition may already have written this candidate as holder. The obligation is
  liveness, not safety: the holder is released on retirement, and if that release fails the record expires on
  its own lease duration plus grace. **Consumer consequence: the leader-only work is correctly stopped — it is
  keyed on `IsLeader` — but a fleet view read from the store can name an unhealthy instance as holder for that
  window, and no other candidate leads during it.** Fence the protected resource rather than trusting the
  store's holder field.
- **H3 is example-verified, not model-checked, and its cross-provider evidence is uneven.** The conformance arm
  is RED-proven against Kubernetes on a real API server and against the in-memory provider; for the remaining
  providers the arm is wired and passing, but a conformance arm whose infrastructure is absent returns a PASS
  indistinguishable from an executed one, so their coverage of H3 is **UNVERIFIED** until a run with that
  infrastructure present reddens a mutant. No model of the report/acquire interleavings has been checked.
- **`MinimumHealthScore` carries no information and is not read by any eligibility predicate.** A health report
  is a boolean, so any score derived from it is 1 or 0, and the option's validated range admits 0 — at which
  point a `score >= minimum` test is universally true and stepping down would silently never happen while the
  configuration still read as though it did. The suspension therefore keys on the reported boolean alone.
  **Consumer consequence: setting `MinimumHealthScore` changes nothing; use `StepDownWhenUnhealthy` to turn
  the behaviour off.**
- **A follower cannot always learn who the leader is, and that is a contract-level gap rather than a provider
  bug.** `CurrentLeaderId` is documented as *the current leader's identifier*, but a provider whose acquire
  primitive answers only *"did I get it?"* has no way to satisfy it. PostgreSQL's `pg_try_advisory_lock`
  returns a boolean with **no owner identity**, so the field is populated on the instance that *won* and stays
  null on every follower. **SQL Server has the same limitation** — its `APPLOCK_MODE` probe reports the lock
  *mode*, not the holder.
  **Which providers can answer it, and how — the split is not what the acquire primitive suggests:**
  Kubernetes, MongoDB and Consul store the holder in the lease record, so a follower reads it directly.
  **Redis can also answer it**, despite acquiring through a plain set-if-absent: the candidate id *is* the
  value of the lock key, so on a lost race the follower reads the key and learns the leader. It is
  PostgreSQL and SQL Server — the two whose primitive answers only *"did I get it?"* — that cannot.
  **Consumer consequence: do not use `CurrentLeaderId` to route work to the leader, display which instance
  leads, or drive failover logic.** Treat a null as "unknown", never as "no leader". Use `CurrentLeadership`
  on the instance itself to answer *am I the leader*, which every provider answers correctly, and fence the
  protected resource rather than addressing the leader by identity.
- **MongoDB and Kubernetes cannot raise their counter to an observed high-water.** Their token is a native
  counter on the lock record (the MongoDB lock document's `fencingToken`, the Lease's `leaseTransitions`) that
  the claim itself advances and that identifies the held tenure, so raising it in place would change the
  identity the release matches on. On these two a relinquish after a fence refusal mints from the counter, and
  a counter far behind the fence takes one tenure per refusal to catch up. A custom `IFencingTokenIssuer`
  whose `AdvanceTokenAsync` returns `false` behaves the same way.
- **The in-memory provider has no lease expiry at all.** A leader that stops responding without disposing
  retains leadership indefinitely within its process. It is a development and testing implementation.
- **A hand-constructed election with an independent issuer does not keep token order.** The DI registrations of
  SQL Server, PostgreSQL, Redis and Consul refuse an independently registered `IFencingTokenIssuer`, but their
  public constructors accept any issuer, and one that is not the built-in provider is minted after the claim,
  so a stalled candidate can still push the mark past the current holder's token. This is not reported at
  runtime.
- **Redis counters do not share order across a mixed-version rolling upgrade.** The fencing counter for a lock key
  without a hash tag moved from `fencing:` + key to `fencing:{key}`. The new key is seeded from the old one, but an
  instance still running an earlier build keeps incrementing the old key, so during a rolling upgrade the two
  versions mint from two counters. Stop every instance of the old build before starting the new one.
- **Fencing is only as strong as the resource that honours it.** A fencing token that no downstream store
  validates provides nothing; the token is a mechanism for the protected resource to reject a superseded
  writer, not a property of the election on its own.
