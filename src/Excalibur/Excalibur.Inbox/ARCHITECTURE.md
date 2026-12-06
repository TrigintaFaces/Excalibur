# Architecture — Excalibur.Inbox

## Which event-driven pattern this is

NONE OF THE FOUR, BY DESIGN. The inbox is the CONSUMER-SIDE carrier: it deduplicates and records what
arrived, whatever that was, so the pattern is the one the PUBLISHER chose and this contract is agnostic to
it.

WHAT THAT MEANS FOR A CONSUMER: the inbox makes handling idempotent, and idempotence is necessary for both
patterns and sufficient for neither. If the message is a notification, a duplicate is harmless once
deduplicated. If it carries state, ORDER matters as well as uniqueness, and the inbox does not order --
so a consumer applying state transfer must establish ordering itself or accept a silently wrong replica.

The distinction is not cosmetic and it decides a CONSUMER OBLIGATION. An event NOTIFICATION says
something happened and carries only enough to identify it, so a consumer may ignore it or call back for
detail. EVENT-CARRIED STATE TRANSFER carries the state itself, so a consumer may keep a local replica
and must apply it to stay correct. Reading one as the other is how a consumer either calls back
needlessly or silently serves stale data.


> **Guarantee contract for the transactional inbox (deduplication / idempotent receiver).** This document
> is the source of truth for *what processing guarantee the inbox provides and how it is achieved*. It is a
> contributor + integrator reference. Keep it current: any change to a claim / dedup / mark / schema-emission
> path updates this file, verified at architectural review.

## Guarantee

The inbox turns **at-least-once delivery** from a transport into **effectively-once processing** of each
`(MessageId, HandlerType)` — per tenant when multi-tenancy is enabled.

- **At-least-once delivery.** The transport may deliver the same message **more than once** (a consumer that
  crashes after committing but before acknowledging is redelivered). The inbox does **not** make delivery
  exactly-once.
- **Exactly-once *state transition*.** On the transactional path, the handler's side effects and the
  processed-mark commit as **one atomic unit** on a single local transaction — there is no window in which a
  handler's writes are committed but the message is not marked processed, or vice versa. A redelivered
  duplicate is detected by the processed-check and the handler is **not** re-invoked.
- **Duplicate window bounded by the lease, on the lease protocol.** A processor that acquires a lease and
  then crashes before marking it holds the term only until its lease/visibility window expires; after that
  the message is re-claimable. The window is **bounded by the configured lease**, not eliminated. On the
  claim protocol there is no lease and no such window: the claim never auto-expires, the caller governs its
  lifetime, and an abandoned claim is stranded rather than re-admitted (see Known gaps).
- **Tenant isolation (opt-in).** With multi-tenancy enabled, the claim/dedup key carries the resolved
  `TenantId`, so two tenants presenting the same `(MessageId, HandlerType)` never deduplicate against each
  other. With multi-tenancy disabled the relational providers emit the bare pair and no tenant
  discriminator. Document providers, whose entry is addressed by a single id rather than by a composite
  column key, always carry a tenant term in that id — the reserved untenanted sentinel when multi-tenancy
  is off — so the id shape does not vary by deployment mode.

> **Consumer obligation:** message handlers **MUST be idempotent.** At-least-once delivery means a handler
> can observe the same message more than once across a crash; the inbox's dedup makes the *committed effect*
> once, but a handler must not assume it is invoked exactly once.

Sub-guarantees (invariants):

> **WHICH CONTROL CLOSES WHICH FAILURE**, because J1a has two independent failure modes and they are not
> fixed in the same place:
>
> | failure | mechanism | closed by |
> |---|---|---|
> | J1a, source-switching | the resolver reaching a different source on different paths — the reflective arm versus the assigned context id | removing the reflective arm |
> | J1a, per-delivery assignment | a caller assigning a freshly fabricated identity to the context before the resolver runs | the authoring sites that fabricate one; this is the **silent** mode |
> | J1b | nothing resolves an identity | refusing the message makes it **visible**; validating at startup makes it **early** |
>
> Only the first is a property of the resolver. The others are upstream of it, which is why a guard inside
> the resolver cannot close them and why the resolution ORDER rather than a guard carries J1a today.

> **D1 IS CONDITIONAL ON J, AND THAT CONDITION WAS NOT WRITTEN DOWN UNTIL NOW.** Without J1a, D1 can be
> satisfied by two concurrent invocations under two different keys. Without J1b it is
> vacuously true and operationally empty — at most one entry commits per key, and every delivery gets its
> own key, so no duplicate is ever detected and the handler runs every time. Without J2, D1 suppresses
> messages that were never duplicates. Both failures are **silent**: the dispatch reports success and
> nothing downstream learns, which is this subsystem's catastrophic class by its own discriminator.
>
> This document previously argued the correctness of a key whose definition appeared nowhere in it. The
> gap was found by an independent concurrency review, which stated it as prior to every other finding in
> the cluster, and it is the reason a resolver defect survived a specification this detailed: no row
> required the property, so no arm checked it. The resolver had **zero** arms.


| # | Property | Statement |
|---|---|---|
| **J1a** | Key AGREEMENT across deliveries *(safety)* | For any two deliveries `d1`, `d2` of the same logical message to the same handler, **no two resolve DIFFERENT keys** — where `key(d) = (MessageId(d), HandlerType(d)[, TenantId(d)])`. Violating it grants two leases for one message and runs two handler invocations concurrently, which voids D1 and S1 together. **The identity must be a property of the MESSAGE, never of the DELIVERY.** Enforced at `InboxMiddleware.GetMessageId`, whose resolution order is ranked by stability across a redelivery rather than by cost: a payload-borne identity (`IDomainEvent.EventId`, typed) first, then the wire envelope's id, then an id a middleware placed in `Items`, then an id ASSIGNED to the context, and only then a `MessageId` property by convention. **A context identifier the context minted for itself is refused**, because `MessageContext.MessageId` mints a GUID in its own getter when nobody assigned one — and a context is constructed per dispatch, so a minted value names this delivery. **The minted-value check is NECESSARY AND NOT SUFFICIENT, and the ordering is what carries the property:** "somebody assigned this" is a fact about the WRITE, while J1 needs a fact about the VALUE, and three reachable public paths assign a per-delivery value — `InMemoryTransportAdapter`, `CronTimerTransportAdapter`, and `MessageMetadata.CreateDefault()` composed with `ApplyToContext()`. A payload identity therefore outranks the context entirely. **Known gap:** a message carrying no identity of its own, received through one of those three paths, still resolves a per-delivery key; it is not refused, so J1 does not hold for it. Closing that requires refusing a message the inbox cannot key, which is tracked. `IMessageIdentityFeature.ExternalId` is **not** a substitute, and the reason is that it carries **two meanings**: its contract documents it as a correlation key for external systems, while the retry drain writes a per-message identity into it. The value carries no provenance, so a reader cannot tell which writer wrote it — and keying on it would therefore violate J2 the way a correlation id does, on the writes that mean a business key. *(Superseded wording, corrected because it was false on a world-visible surface: "nothing writes a per-message value into it". One writer does.)* |
| **J1b** | Key AVAILABILITY *(liveness)* | Every delivery the inbox is asked to deduplicate resolves a key at all. **Not currently held for every message**, and the failure is the quiet one: a message that resolves no identity is processed with no deduplication, so a deployment configured for effectively-once silently gets at-least-once for that message type and nothing in its configuration says so. J1a and J1b are stated separately because they FAIL DIFFERENTLY AND ARE CLOSED BY DIFFERENT CONTROLS, and a single "key stability" row conflated them — which is this document's own safety-paired-with-liveness discipline, missing from the row that exists to enforce it. A resolver that resolves NOTHING satisfies J1a perfectly. |
| **J1c** | The key's SECOND term is load-bearing | `HandlerType` is part of the key, so it owes the same agreement property as the message id: two deliveries of one message to one handler must derive the same handler-type string. Held today **by convention, stated at the seam**: the middleware derives it as the message type's fully-qualified name and stores that same form, so an entry it created, the value the drain carries into its claim, and the comparison that admits the drain's own claim all agree by construction, and no writer was found that stores a resolved handler's FQN instead. Written down because the convention is not enforced and the divergence IS expressible — `IHandlerRegistryEntry` exposes `MessageType` and `HandlerType` as distinct `Type`s — so a future entry writer has nothing telling them the term decides a key. If the two strings ever disagree, the drain's own claim is unrecognised, the middleware treats the drain as a competitor, and the dispatch reports a suppressed duplicate while the handler never runs. |
| **J2** | Key separation across messages | For distinct logical messages `m != m'` delivered to the same handler, `key(m, h) != key(m', h)`. A correlation id is therefore never an identity: it names a CONVERSATION, so keying on it collapses every message in one conversation to a single entry and suppresses all but the first as duplicates. The `CorrelationId` arm that the resolver used to fall back to is removed. K1 (below) is the encoder-side half of this property; J2 is the resolver-side half, and K1 presupposed it. |
| **D1** | Single committed processing | For a given `(MessageId, HandlerType[, TenantId])`, at most one transaction ever commits the "processed" state transition. Concurrent duplicates serialize; the loser observes "already processed" and skips the handler. |
| **D1a** | Processed is absorbing | Once a `(MessageId, HandlerType[, TenantId])` has reached `Processed`, no store write moves it out of that state. Every write that would change the status of a processed entry — the failure mark and the in-flight processing mark alike — refuses the transition and leaves the entry as it found it, rather than reporting an error. This is what D1 rests on: a demoted entry is re-admittable, so a single overwriting write turns effectively-once processing back into repeated processing with no duplicate visible to any caller. |
| **D2** | Atomic handler+mark | On the transactional path the handler's writes and the processed-mark commit or roll back together — never one without the other — provided the handler enlists its writes through the supplied transaction/scope. |
| **L1** | Lease-bounded reclaim | A claimed-but-unprocessed message is not re-claimable within its lease, and **is** re-claimable after it. A crashed processor cannot strand a message forever (subject to the non-transactional tombstone gap below). |
| **R1** | Claim-path retry by removal | On the claim protocol, `TryClaim` is refused whenever an entry exists for the key — `Processing`, `Processed` or `Failed` alike — and retry is reached by `Release`, which removes the non-terminal row so the next redelivery claims it again. A `Failed` entry is owned by the estate-wide retry drain and is not re-claimable: the protocol carries no term, so a redelivery admitted alongside the drain could not be fenced against it and the handler would run twice. This differs from the lease protocol, where acquisition does re-admit a `Failed` entry because recording the failure clears the term. |
| **T1** | Tenant-keyed dedup | When multi-tenant, the lock-check, the conflict/merge key, and the synthesized insert all carry the resolved `TenantId`; two tenants sharing a message id can never collide. |
| **T2** | Estate-wide retry drain | `IInboxStoreAdmin.GetAllTenantsFailedEntriesAsync` applies **no** tenant term on any provider, by contract rather than by omission. The retry sweeper has no tenant of its own, so a tenant-confined variant would drain only whichever partition happened to be ambient and let every other tenant's failed entries accumulate unretried. The caller re-establishes each entry's own tenant from `InboxEntry.TenantId` before acting on it. |
| **S1** | Single in-flight invocation (retry drain) | For a given `(MessageId, HandlerType[, TenantId])`, at most one handler invocation is in flight at any instant — across concurrent drains, across a redelivery racing a drain, and across hosts. The drain is a **second, independent processor of the same rows** as the receive path, so this is not implied by the receive path's D1: two drains reading the same `Failed` entry would each dispatch it, and both marks would be idempotent, so nothing would report the duplicate. **Held only where the store declares the lease protocol** — the drain's read takes no term, so the store's atomic lease acquisition is the entire fence. On a store without that protocol S1 does **not** hold and the single-instance consumer obligation applies. |
| **S2** | Exactly one committed finalize (retry drain) | Every successful handler invocation performed by the drain is followed by **exactly one** committed `Processing → Processed` transition, recorded under that entry's own `(MessageId, HandlerType)` **and under that entry's own tenant**. Both halves are load-bearing and fail differently: a finalize under the wrong key addresses no row, and a finalize under the wrong tenant — including a *cleared* ambient, which means "no tenant was established" rather than "this row has no tenant" — is refused by a multi-tenant store after the handler has already run. **And the converse, which this row asserted only in one direction: a committed finalize implies an invocation.** The drain finalizes only where the deduplication stage reports that it ADMITTED the dispatch. A stage that refused - because a live lease on the entry is held elsewhere - leaves both the finalize and the deduplication record to the holder of that lease. Stating the guarantee one-way is what allowed a refusal to be recorded as a completion: a refusal and a completion are indistinguishable in the dispatch result, and because the entry's external identifier was ALSO recorded as deduplicated, a later redelivery of the same message was finalized without reaching a handler either - making the message unrecoverable by retry rather than merely lost once. |
| **S2′** | The processed mark is monotonic and recorded by whoever finishes *(both paths)* | On the lease protocol (`ILeasedInboxStore`) and in light mode (`IClaimableDeduplicator`), a completion is not fenced by the caller's term: a handler that returns after its lease or claim lapsed and was taken over still records `Processed` (or the completed claim), because its side effects have happened. The completion clears the lease term, so the successor's later `FailAsync` (or `ReleaseAsync`) matches nothing and cannot clear the mark; failure and release stay confined to the caller's own term, so a lapsed holder still cannot fail or release its successor's live claim. A third delivery is then refused as a duplicate. Evidence: `InboxStoreConformanceTestKit.LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt` (every leased store, real infrastructure) and `InMemoryDeduplicatorShould.RecordALapsedHoldersCompletion_AndKeepItThroughTheSuccessorsRelease`. Consequence the consumer accepts: two deliveries whose leases overlapped may both have run the handler; the mark prevents a third. |
| **L2** | Bounded attempts to terminal (retry drain) | Every `Failed` entry reaches a terminal state — `Processed`, or dead-lettered — within a bounded number of attempts. Each drain of an entry must consume exactly one attempt (a transient short-circuit that never reached the handler consumes none), and an entry that is re-admitted without its attempt count advancing is unbounded, not merely slow. |
| **K1** | Injective dedup key | On a provider that addresses an entry by one composed id rather than a composite column key, distinct `(TenantId, MessageId, HandlerType)` triples never render the same id. Two halves, established differently. Against the **separator** it is structural: each term is percent-encoded, and the encoder's output alphabet excludes the separator, so it cannot occur inside a term and the id is decodable. Against the **encoder** it is guarded: the percent-encoder is not injective over all strings — it folds every unpaired surrogate onto one replacement character — so terms that are not well-formed text are refused rather than admitted. A term set whose composed id exceeds the provider's id limit is likewise refused, never truncated, since a truncated key is one two messages could share. A join that is merely *unlikely* to collide is not sufficient: a collision here is a silently dropped message on the success path, not an error. |
| **H1** | Fail-closed mode↔schema handshake | A store whose deployment mode disagrees with its physical schema (multi-tenant store on the pair schema, or single-tenant store on the triple schema) fails fast at startup rather than running a predicate-less or malformed query. |
| **H2** | Fail-closed context↔mode coupling | Registering a resolving tenant context while the deployment stays in single-tenant mode is rejected at startup, closing the silent cross-tenant-loss configuration. |
| **H3** | The validated store is the store the pipeline uses | The inbox middleware takes the store without a key and start-up validation reads the `"default"` key. Inbox delivery forwards the first to the second on every registration path, and a host whose own non-keyed registration makes them two different stores is refused at startup. When `RequireTransactionalExactlyOnce` is set, the store must offer `IScopedTransactionalInboxStore`, the seam the middleware takes its atomic path on; a store offering only `ITransactionalInboxStore` is refused. A host that sets the flag and has not placed the inbox middleware in its pipeline, enabled, is refused at startup too, since nothing else asks the store for the transactional path. On a container that cannot report what it holds, that last check does not run. |
| **S3** | A terminal mark implies an invocation *(safety, both paths)* | An entry reaches terminal `Processed`, and its identifier is recorded as deduplicated, only where a handler invocation for that entry committed. S2 states this for the retry drain; S3 states it for the composition, because the drain does not invoke a handler directly — it re-dispatches through the pipeline and the deduplication stage decides whether the handler runs. **The two cannot be stated as one row, because the refusal and the completion are indistinguishable in the dispatch result**: both surface as a succeeded dispatch, by design, so the only thing carrying the distinction is what the stage reports on the context. The mechanism is therefore a *reported* disposition rather than an inferred one, and the direction it fails in is the property: the stage marks REFUSED on entry to its deduplication decision and upgrades to ADMITTED only beside an actual handler invocation, so an exit that reports nothing reads as a refusal and costs a redelivery against an idempotent handler — loud and recoverable — rather than a silently swallowed message. **Known gap, and it is an obligation on a public extension point rather than a defect in this subsystem:** a middleware ordered BEFORE the deduplication stage that returns a succeeded result WITHOUT invoking the next delegate leaves no disposition at all, and the drain cannot distinguish that from a pipeline in which this stage is simply absent — where the handler did run. No first-party middleware does this. **A middleware ordered before the inbox stage MUST NOT return a succeeded result without invoking the next delegate.** |
| **L3** | Eventually HANDLED, not merely eventually terminal *(liveness)* | A message admitted to the inbox is eventually handled, not merely eventually brought to a terminal state. L2 bounds attempts to terminality and is stated in exactly those terms, so **L2 is satisfied in full by a subsystem that dead-letters everything on its first attempt** — safe, bounded, and useless. L3 is the arm of the pair that such a subsystem fails. It is the liveness partner of S3 in the same way J1b is of J1a, and for the same reason: a one-directional statement of a delivery guarantee is satisfied by doing nothing, and this document's own discipline is that every safety row owes a liveness row that inaction fails. **Not held unconditionally, and the conditions are the consumer's:** a handler that always throws, a dead-letter ceiling reached, or a message whose identity the inbox cannot key (J1b) each end in terminality without a successful invocation. What L3 asserts is that none of those outcomes is produced by this subsystem's own mechanism — a refusal, a lapsed lease, a reclaim, or a disposition the drain could not read must never be the reason a message stops being retried. |

## What the guaranteed operation TRAVERSES

A guarantee contract that names only where an operation starts and ends leaves the composition in the
middle unspecified, and on this subsystem the composition is where the defects have been. Stated
explicitly, once:

**The retry drain does not invoke a handler. It re-dispatches through the full pipeline**, which means
it re-enters the deduplication stage that it is itself coordinating with. So one drain of one entry
traverses: the drain's own lease acquisition on the entry; the dispatcher; every middleware ordered
before the deduplication stage; the stage, which takes its own deduplication decision and may refuse
the very caller that holds the entry's lease; the handler, if the stage admits it; and then the drain's
own finalize. **Each of those is a place the entry's identity must agree with itself**, which is why
J1a, J1c and S3 exist as separate rows rather than as consequences of D1.

**Where a component re-enters a pipeline it is part of, that re-entry is a named property or it is
unspecified.** Here it is named: the drain presents the term it already holds, the stage recognises it
and admits the holder rather than treating it as a competitor, and the stage reports back what it did.

### Axes this document does NOT cover

Stated so that silence is not read as a guarantee:

- **Ordering.** Nothing here promises messages are handled in the order they were received, within a
  key or across keys. The drain selects by retry eligibility, not by arrival.
- **Latency.** No bound is given on the interval between admission and handling, nor on drain frequency.
- **Handler semantics.** Whether a handler's own effects are idempotent, transactional, or reversible is
  the consumer's property, not this subsystem's — and D2's atomicity holds only for writes the handler
  enlists through the supplied scope.
- **Cross-subsystem exactly-once, except the one composition below.** The inbox deduplicates DELIVERIES
  to a handler. It says nothing about effects that handler produces in other subsystems. **The exception:**
  when the relational inbox hands the dispatch its transaction (`SqlInboxTransactionScope`) and the outbox
  store offers transactional preparation (`ITransactionalOutboxPreparer`, today SQL Server registered with
  generated header metadata), the framework's `OutboxStagingMiddleware` stages the dispatch's outbound
  messages through that transaction, so the processed mark and the emitted rows commit or roll back
  together. A prepared write refuses a transaction on a different server or database, so a split composition
  fails the dispatch (nothing commits, the delivery is retried) rather than committing half. Where the outbox
  store offers no transactional preparation (PostgreSQL, Oracle, the reflection-metadata SQL Server
  registration, any non-relational store), staging falls back to its own commit with a warning, and a crash
  between the two commits can lose or duplicate the emitted messages. Evidence:
  `InboxAndOutboxCommitTogetherShould` (real SQL Server; a failure after staging leaves neither the mark nor
  the row, red against the pre-change middleware; a success leaves both).
- **Poison-message policy.** What a dead-lettered entry means, who drains it, and whether it is ever
  replayed are the dead-letter subsystem's concerns.
- **Clock agreement between hosts.** No admission decision compares a local clock against a timestamp
  another host wrote. The receive path admits only through a store-side atomic step (the scoped
  transaction, the lease compare-and-set on the store's clock, or the first-writer-wins claim), and a store
  offering none of them is refused at the first deduplicated message rather than run.

## How it is achieved (the seam)

1. **Deduplicated processing (D1·D2)** — `IScopedTransactionalInboxStore.TryProcessTransactionallyAsync`
   (per provider, e.g. `SqlServerInboxStore` / `PostgresInboxStore`) runs the claim-check, the handler, and
   the processed-mark on **one connection and one local transaction** (no distributed coordinator). The
   claim-check takes a key/range lock (`UPDLOCK, HOLDLOCK` on SQL Server; `FOR UPDATE` on Postgres/Oracle) so
   a concurrent processor of the same key blocks until the first commits or rolls back, then observes the
   committed "processed" status and skips. Non-transactional receivers use `TryClaim` + `TryMarkAsProcessed`,
   where the processed-mark is the idempotency point.
   **The middleware's admission order is fixed:** the scoped transaction, else the lease
   (`ILeasedInboxStore`), else the claim (`IClaimableInboxStore`: claim, then `MarkProcessed` on success or
   `Release` on failure). There is no fourth path. A refused admission returns a succeeded duplicate only
   when the entry is `Processed`; otherwise a failed `InFlightElsewhere` result. Evidence:
   `InboxClaimProtocolAdmissionShould` (a `Processing` entry whose last attempt looks expired on the local
   clock is NOT re-admitted; exactly one of two concurrent deliveries runs; a failed handler releases the
   claim and the redelivery is admitted; a store with no atomic admission is refused).
   **Light mode (in-memory deduplication, no inbox store) follows the same rule.** A successful handler
   completes its claim (`IClaimableDeduplicator.CompleteAsync`); a refused claim returns the succeeded
   duplicate only when `IsCompletedAsync` reports that claim completed, and otherwise `InFlightElsewhere`.
   Evidence: `InboxInFlightDuplicateShould` light-mode arms (an earlier delivery still running refuses the
   redelivery as a failure; when that earlier delivery then throws, the next redelivery runs the handler;
   a completed delivery suppresses the redelivery as a succeeded duplicate; a foreign term cannot complete
   a live claim).
2. **Tenant-keyed emission (T1)** — the tenant discriminator is emitted from the **actual physical column**
   the store detected at startup (`_hasTenantColumn`), never from the mode flag. The store can neither name a
   tenant column that is absent nor omit one that is present. `TenantScope.FromContext` yields the resolved
   tenant in multi-tenant mode, `None` (no predicate, no fragments) in single-tenant mode, and **fails
   closed** when multi-tenant is active but no tenant is resolved — it never reaches a predicate-less query.
3. **Estate-wide retry drain (T2)** — the scope is stated in the operation's name, matching the three
   sibling admin operations that are also estate-wide (`GetAllTenantsEntriesAsync`,
   `GetAllTenantsStatisticsAsync`, `CleanupAllTenantsProcessedEntriesAsync`). The conformance kit's
   `GetAllTenantsFailedEntriesAsync_MustReturnEveryTenantsFailedEntries` arm stages a failed entry under two
   tenants and reads with one of them ambient: an implementation that scoped this read by ambient tenant
   returns only one and fails. `InboxProcessor` re-enters each drained entry's own tenant scope before
   dispatching it, so a cross-tenant read never becomes a cross-tenant dispatch. Where it finalizes at all
   it does so under **that entry's own `(MessageId, HandlerType)`**, carried through from the drained
   `InboxEntry` rather than re-derived from the message handed to the pipeline: that message carries the
   *message* type (the short type name, not the handler type's fully qualified name) and, on the envelope
   payload path, an id read back out of the payload. Either substitution addresses a row that does not
   exist, so the drain would neither finalize a succeeded entry nor record an attempt against a failed
   one, and the entry would be re-admitted and its handler re-run on every subsequent drain.

   The drain has **one** consumer path at every parallel-processing degree; a degree of `1` is the
   degree-1 case of the batch path, not a separate algorithm. A second, separately written sequential
   branch — reachable by default, and recording no outcome of any kind — is what previously left S2 and
   L2 unheld, and two implementations of one invariant is why they drifted. **S2 and L2 hold for the
   drain. S1 holds only on a store that declares the lease protocol** — see item 8 below. The
   receive-path guarantees (D1, D1a, D2, T1) are unaffected — they are enforced inside the store and the
   conformance kit fails a provider that breaks them.
4. **Mode↔schema handshake (H1)** — `InboxSchemaContract.Verify`
   (`Excalibur.Inbox/DependencyInjection/InboxSchemaContract.cs`) centralizes the four-combination check as
   pure logic; `InboxSchemaValidationHostedService` runs it at startup so a mismatch fails before the first
   message. The per-store `EnsureSchema` check is the host-less floor.
5. **Context↔mode coupling (H2)** — `TenantContextConsistencyValidator`
   (`Excalibur.Dispatch.Abstractions/ContextValues`, wired by `AddDefaultTenantContext` via
   `IValidateOptions<TenantContextOptions>` + `ValidateOnStart`) rejects a resolving `ITenantContext`
   registered while `RequireTenant` is false — the configuration that would apply the single-tenant schema yet
   route multiple tenants through the same keyed rows. The refusal names the registration method that installed
   the context (`TenantContextRefusalNamesItsRegistrationShould`). Unlike the H1 mode↔schema handshake — which also has a
   per-store first-use floor (`EnsureSchema`) — this guard is **startup-only** via `ValidateOnStart` and has
   **no** per-store floor, so it does not fire in host-less wiring (see Known gaps).
6. **Lease reclaim (L1)** — `TryAcquireLease` stamps a lease; acquisition readmits a failed entry for
   retry, and a crashed processor's claim is reclaimable once the lease elapses. Both properties belong to
   the lease protocol (`ILeasedInboxStore`): `TryClaim` stamps no lease and readmits nothing.
7. **Claim-path retry (R1)** — the claim protocol reaches retry by **removing the row**, not by readmitting
   a status. `TryClaim` inserts only when no entry exists for the key, so it is refused for a `Processing`,
   `Processed` **or `Failed`** entry alike; `Release` deletes the non-terminal row, and the next redelivery
   finds none and claims it again. A `Failed` entry on this path is owned by the estate-wide retry drain
   (T2) and is deliberately not re-claimable: this protocol carries no term, so nothing could fence a
   redelivery against the drain dispatching the same entry, and admitting it would run the handler twice.
8. **Drain single-in-flight (S1)** — the drain's read (`InboxProcessor.ReadRetryableEntriesAsync`) is a
   plain query: it writes nothing and takes no term, so two processors issuing it hold the same rows. The
   fence is applied per entry, immediately before dispatch, by `ILeasedInboxStore.TryAcquireLeaseAsync` —
   one atomic compare-and-set inside the store, decided against the store's own clock. Exactly one caller
   moves the entry to `Processing` and receives a term; every other caller receives `null` and skips the
   entry without dispatching it. The success path then finalizes through `CompleteAsync`, which records
   `Processed` whoever holds the term by then (S2′); the failure path's `FailAsync` applies only while the
   caller's term is still current, so a caller whose term lapsed cannot fail the entry another processor
   reclaimed.

   Two consequences are worth stating because they are easy to assume away. **A registration lifetime is
   not a fence** — making the processor a singleton bounds one container, while this race crosses hosts,
   processes and serverless invocations. And **the fence alone would break liveness**: it parks the entry
   in `Processing`, so a drain that dies mid-handler would strand it wherever the drain's read admits only
   `Failed`. That is why a store declaring the lease protocol is *required* to return expired-lease
   `Processing` entries from `GetAllTenantsFailedEntriesAsync` as well as `Failed` ones. The two halves are
   a pair: the acquisition supplies S1, the read admission preserves L2, and shipping either alone trades
   one property for the other. A store that does not declare the lease protocol has neither half, keeps the
   `Failed`-only read, and is covered by the single-instance consumer obligation below.

### When the store fails during the retry drain

The inbox background service (`InboxService`) runs one drain: it reads retryable entries until the store
returns none, dispatches them, and ends. If that drain throws — the store's read failed, for any provider —
the service logs the exception at error level, records it in the processing-error metric, waits five seconds
and runs the drain again; it repeats until a drain completes or the host stops. It does not rethrow, so the
failure does not stop the host. Between two attempts at least the whole wait elapses on the service's clock,
so a store that keeps failing is asked once every five seconds and no faster. A failed drain is not recorded
as activity in the service's health state, so `InboxHealthCheck` reports degraded and then unhealthy by
inactivity while every drain fails. A drain that failed handed nothing to a handler that it then lost: the
entries it had not dispatched are still in the store in the state the read found them, and the next drain
reads them again (`InboxProcessor` gives each run its own queue, so a run after a failed one dispatches).
Evidence, through a real generic host with the default background-service exception behaviour and a
controllable clock: `InboxServiceStoreFailureShould.KeepTheHostRunning_AndDrainOnTheNextAttempt_WhenTheStoreFailsOnceAndRecovers`,
`.KeepTheHostRunning_LogEachFailure_AndWaitBetweenAttempts_WhenTheStoreAlwaysFails`,
`.StopPromptly_WhenTheHostStopsDuringTheWait`. The service does not poll after a drain that completed; that
is unchanged.

### When the caller cancels after the handler returns

Once a handler has returned, the inbox stage records its outcome without the caller's cancellation token.
A caller cancels for its own reasons — a client disconnect, a transport's handler timeout, a host stopping —
and none of them can undo an effect that already happened; all a cancellation could still do is stop the
outcome from being recorded, which leaves the entry unsettled and lets the next delivery run the handler
again. The recording write is bounded instead by `ProcessingTimeout`, the span the lease runs for
(`InboxMiddleware.CreateFinalizationCancellation`). Per admission path:

- **Lease** (`ExecuteHandlerAndFinalizeUnderLeaseAsync`): `CompleteAsync` or `FailAsync` runs under the
  bounded token. If it fails or times out, the failure is logged with the message id (event 30831), the
  handler's own result or exception is what the caller sees, and the entry is left to its lease: after the
  lease expires a redelivery can run the handler again, which is the at-least-once window the lease already
  defines.
- **Claim** (`ExecuteHandlerAndFinalizeUnderClaimAsync`): `MarkProcessedAsync` or `ReleaseAsync` runs under
  the bounded token. A write that fails is logged the same way; a claim that was not released stays
  `Processing` and every redelivery is refused as in flight, as for a crashed holder on this path.
- **Scoped transaction** (`ProcessWithScopedTransactionAsync`): the store's token follows the caller until
  the handler starts, so a caller that has cancelled before admission never runs its handler (armed:
  `NotRunTheHandler_WhenTheCallerCancelledBeforeAdmission`). That a caller who cancels WHILE waiting on another
  processor's row lock stops waiting is **UNVERIFIED**: the arm uses a token that is already cancelled, and no arm
  holds the lock from a second connection while the caller cancels. From the moment the handler starts the store's token no longer
  follows the caller, and once the handler returns it is bounded by `ProcessingTimeout`. The mark and the
  commit therefore complete even if the caller cancels as the handler returns. A commit that fails still
  propagates, unlike the two paths above, because on this path the handler's enlisted writes roll back with
  the mark and the message must be delivered again.

A handler's own exception is never replaced by a cancellation raised while recording it.

Measured on real SQL Server and PostgreSQL before the change, with the caller's token cancelled by the
handler as it returned and the message redelivered: the handler ran twice on the scoped and lease paths,
and on the claim path the claim was never released, so the message was refused as in flight on every
redelivery. A handler's exception or failed result was replaced by `OperationCanceledException` on all
three paths.

### What a message refused before its handler leaves behind

The inbox stage runs before authentication, validation and authorization, so it admits a message that one of
those stages then refuses. Those stages refuse by throwing, which the inbox handles like any handler
exception. Measured on real SQL Server and PostgreSQL, refused by authorization and by validation:

- **Scoped transaction** (the path SQL Server and PostgreSQL take): the transaction rolls back and **no row
  remains**.
- **Claim**: the claim is released and **no row remains**.
- **Lease**: the entry is recorded `Failed` with an **empty message type and payload**. The retry drain
  selects it, cannot resolve an empty type, and spends its attempts on it until it reaches the attempt
  limit; it is then dead-lettered (or discarded when no dead-letter queue is configured) and is not selected
  again.

On every path, the same key arriving later as an allowed message **is admitted and its handler runs once**:
on SQL Server and PostgreSQL the lease protocol re-admits a `Failed` entry whatever its attempt count. Other
providers are not measured here. A refusal therefore never
suppresses a legitimate retry. What it costs on the lease path is the drain's attempts on an entry that
carries nothing to dispatch, and, with a dead-letter queue configured, a dead-letter record for it.

## Consumer obligations

- **Give every store call a cancellation deadline, and do not expect a provider's retry settings to supply
  one.** A store's resilience options bound what the provider's own client lets them bound — for the
  document stores that is rate-limited (HTTP 429) retries — and **none of them bounds a connection failure
  or a timeout**. Those are governed by the client's internal endpoint-retry behaviour, where an attempt
  against an unreachable endpoint fails in roughly no time, so a per-attempt response timeout cannot bound
  a loop whose attempts are free. The consequence is the one this document's D0 row records as a known
  gap: an operation can neither return nor throw, which a caller cannot distinguish from slowness. **Every
  operation here accepts a `CancellationToken`; a deadline on it is the only bound that holds for a
  transport failure**, and a host that passes `CancellationToken.None` has chosen to wait indefinitely.

- **Acknowledge a delivery only on a succeeded result, and settle a failed one as retryable.** A delivery
  whose entry is held by another processor that has not finished it returns a **failed** result with
  `MessageDisposition.InFlightElsewhere`; only an entry that is already `Processed` returns the succeeded
  `MessageDisposition.SuppressedAsDuplicate`. The transport subscribers settle on the `MessageAction` your
  handler returns, so the mapping is yours: map a failed result to `Requeue` (or let the lock lapse), never
  to `Acknowledge` or `Reject`. Acknowledging an in-flight duplicate deletes from the broker a message whose
  only holder may still crash, and nothing would ever re-run it. This holds in light mode too: a
  redelivery that reaches the same process while the first delivery is still running is a failed
  `InFlightElsewhere`. Evidence: `InboxInFlightDuplicateShould`
  (two processors against a real leased store, two in-process deliveries in light mode, safety and liveness) and the drain arm
  `ConsumeNoAttempt_WhenTheInboxStageRefusesBecauseTheEntryIsHeldElsewhere`.
- **On SQL Server, Postgres and Oracle a slow handler holds a database row lock for its whole duration,
  and `ProcessingTimeout` does not bound it.** These three reach the scoped transactional path, where the
  exactly-once state transition is achieved by holding a row lock (`UPDLOCK, HOLDLOCK` or `FOR UPDATE`)
  from the claim-read, **through the handler**, to the processed-mark commit, on one connection in one
  local transaction. That lock is what makes a second processor block rather than run the handler twice,
  and it is strictly stronger than the drain's lease — which is why the lease fence is redundant on these
  stores rather than violated.
  The consequence is a liveness cost, and it is yours to size: the drain's `ProcessingTimeout` bounds
  nothing here, so a handler that blocks indefinitely holds that row indefinitely and every redelivery of
  the same message waits behind it. **Bound the handler itself** — a timeout inside the handler, or a
  cancellation token it honours — rather than relying on `ProcessingTimeout` to bound it for you. A
  handler that performs a long outbound call is the shape to watch.

- **A domain event's `EventId` MUST be the same value on every delivery of that event, and two ways of
  writing one break that.** It is the identity the inbox deduplicates on (Invariant J1a), and
  `DomainEvent.EventId` is declared `public virtual string { get; init; }` with a fresh-UUID initializer.
  So: **(a)** the initializer fires whenever the deserialized payload omits the field, which means a
  foreign producer that does not emit it — or a serializer configured not to — mints a new identity on
  every delivery and no duplicate is ever detected; and **(b)** overriding `EventId` as a *computed*
  property returns a value that is never deserialized, which is the idiom the base class teaches three
  lines further down, where `CorrelationId` and `CausationId` are both `virtual` and derived from
  `Metadata`. An `EventId` written in that style has no setter, is recomputed per instance, and defaults
  to null when `Metadata` is absent. Ensure the field is emitted and round-trips, and keep `EventId` a
  stored value rather than a derived one.
- **Handlers MUST be idempotent** (at-least-once delivery ⇒ a handler can see a message more than once across
  a crash/redelivery).
- **Set the lease / visibility timeout greater than the maximum expected processing duration.** If a
  processor pauses mid-processing long enough for its lease to expire, a redelivery can be re-claimed while the
  first attempt is still in flight; a lease longer than the worst-case processing time keeps that window closed
  to normal operation.
- **For multi-tenant deployments, enable multi-tenancy through the supported composition** (`AddMultiTenancy`,
  which sets required-tenant mode and the triple key). Registering a custom resolving tenant context without it
  is rejected at startup (H2), not silently accepted.
- **On the non-transactional `TryClaim` path, finalize or release every claimed message.** Mark it processed
  on success and **release** it on failure — release removes the row so a redelivery is re-claimed. Recording
  a failure instead hands the entry to the retry drain and makes it un-claimable by a redelivery, which is
  correct only when the drain is the intended retry path. A processor that claims and then crashes without
  doing either leaves a Processing row that nothing reclaims, because this protocol has no lease (see Known
  gaps). On the lease protocol the equivalent stall is bounded by the lease.
- **In host-less / serverless wiring, a consumer MUST ensure `RequireTenant` matches their `ITenantContext`
  registration** (a resolving context requires multi-tenant mode) — the startup consistency guard (H2) does
  not fire without an `IHost`.
- **On a store that does NOT declare the lease protocol, run the retry drain single-instance.** The drain's
  read takes no ownership term, and on such a store nothing else does either, so two drains running
  concurrently — a second host, a second process, a second serverless invocation — will both dispatch the
  same failed entry and **both will run its handler**. Neither reports a conflict, because both of their
  marks are idempotent, so the duplicate is invisible to every caller and to every metric. **The duplicate
  window is unbounded**: it is not narrowed by a lease or a timeout, and it recurs on every drain pass for
  as long as the entry stays retryable. Confining the drain to one instance is the only mitigation, and
  handlers must be idempotent regardless. On a store that declares the lease protocol this obligation does
  not apply — the store's atomic lease acquisition fences the drain across hosts (S1).
- **Do not raise a store's lease duration above the drain's batch-processing timeout.** The drain takes its
  lease for exactly that timeout, which is also the longest it will hold an entry, so the term cannot lapse
  under a handler that is still running. Lengthening the lease without lengthening the timeout only delays
  recovery from a drain that died.

## Evidence (conformance)

Each guarantee is bound to a **real-infrastructure** test (a live container; the arms are not skipped when
infrastructure is present) that RED-detects a violation. Guarantee → test:

| Guarantee | Conformance test |
|---|---|
| D0 durability fault model — a persistence failure throws, never a silent no-op | `InboxStoreConformanceTestBase.ThrowNotNoOpOnPersistenceFailure` (safety: with a real, provider-side fault injected — never a mocked client — `CreateEntryAsync` throws AND a fresh store instance reads back nothing durable; liveness: with the fault removed, the identical call succeeds and IS durably readable from a second fresh instance, so a store that simply throws on everything cannot pass). Wired against real infra for SqlServer and Oracle (renames the backing table out from under the store), Postgres (same), MongoDB (a document validator no write can satisfy), Redis (`ACL … -@write`/`+@write`), DynamoDb (deletes and, on repair, recreates the table through the store's own auto-create path), and ElasticSearch (`index.blocks.write`). Verified RED, not just asserted: MongoDB, Redis, and ElasticSearch were each independently confirmed to fail this arm against a deliberately catch-and-swallow variant of `CreateEntryAsync` before being accepted. Firestore now exercises the arm through a test-owned severable TCP route to the real emulator: existing data survives the fault, a fresh direct client verifies no partial write, and the same write succeeds after restoration. Its 35 conformance arms passed locally with no skips, including under the nightly required filter (2026-10-12). The faulted Commit has a five-second RPC deadline and one attempt; streaming-read deadlines apply per attempt. The missing-hook RED was executed before this repair; a Firestore catch-and-swallow mutation has not been verified. **UNVERIFIED on CosmosDb, and the defect was in THIS ARM rather than in that provider.** Two superseded wordings, kept so a reader who absorbed either recognises it: *"exercised through a separate harness this arm does not reach at all"*, and then *"the CosmosDb fault severs the client's route, which that client treats as retriable … so a per-request timeout cannot bound the loop."* The first was simply false — the deriver sits in this suite and is discovered with the others. The second described a real hang and drew the wrong conclusion from it. **This arm passed a cancellation token of None, which is no bound at all**, and that store propagates the token it is given (`CreateEntryAsync` receives it; `CreateItemAsync` is handed it). So nothing was ever cancelled on the faulted path, and the measurement could not have established whether that client honours a deadline — it never set one. An unbounded token means an unbounded wait on every substrate, against every honest store. What was measured twice on consecutive scheduled runs is real and remains the reason this mattered: the test host was killed by its inactivity timeout and the whole integration suite aborted part-way, so one unbounded arm cost every test after it, which is strictly worse than being uncovered because an absence is visible in a report and this was not. It was also why **D0 as written could not detect it**: the row's liveness half proves only that the identical write succeeds once the fault is removed, which a store that hangs under fault satisfies perfectly — the same one-directional defect this document names at J1a and L2, in the row that exists to enforce the pairing. **That clause is now part of D0 and the arm enforces it.** A persistence failure must surface **within a finite time**, the bound is the deadline on the `CancellationToken` the caller passes, and the arm now passes one: a store that observes it and terminates loudly conforms; a store that outlasts it is reported as `HUNG`, naming the deriver and both bounds, instead of letting an unterminating call abort the run. This is the bound the provider's own vendor documentation specifies — the token is described as spanning the entire operation across all network requests and retries, while the per-request timeout is described as per-request and explicitly *not* end-to-end — and no vendor setting bounds a connectivity retry sequence, so there was never a provider-side knob to reach for. **The arm's own behaviour is proven without infrastructure**, by an eight-shape probe suite (`InboxDurabilityFaultArmShould`) that drives this base against stores which throw terminally, throw their own timeout, hang while observing the token, hang while ignoring it, return success having written nothing, write the row and then throw, report a successful repaired write that persists nothing, and throw a malformed-argument error without reaching a store. **Coverage there is counted by ASSERTION, not by shape**: this arm has four failure points, a shape that merely passes one does not exercise it, and the eight shapes exist because five of them reddened only two — both of the unexercised ones were the persistence assertions, so the suite proved the arm classified termination modes and proved nothing about whether it can see a row. Three mutations of this base each redden exactly one shape and no other. **Still UNVERIFIED against the CosmosDb emulator** — the arm is now bounded and will report rather than hang, but nothing here has yet observed it do so against that real container, and the verdict it prints is what will say whether that client honours a caller's deadline. |
| A failed read is an error, never "not processed" (Elasticsearch) | `ElasticsearchInboxIndexFailedReadAndTransitionShould.ThrowFromTheProcessedCheck_WhenElasticsearchRefusesTheRead_AndAnswerOnceItCan` (real Elasticsearch under an index read block: `IsProcessedAsync`, `GetEntryAsync`, both estate-wide reads, the statistics and the cleanup each throw; with the block lifted the processed entry reads as processed and an entry that never existed still reads as absent, so a store that throws on every read cannot pass). `IsProcessedAsync` returns `false` only when Elasticsearch answers that there is no entry (`InboxDocumentTransport.GetAsync`). Not bound for the other providers — **UNVERIFIED** there |
| D1 single committed processing / concurrent duplicates | `SqlServerTransactionalInboxExactlyOnceShould.TransactionalInbox_ConcurrentDuplicates_ProcessExactlyOnce` (+ Postgres, Cosmos equivalents) |
| D1a Processed is absorbing under the processing mark | `InboxStoreConformanceTestKit.ProcessedEntry_MustNotBeDemotedByTheProcessingMark`, bound by every provider's kit suite (SqlServer, Postgres, Oracle, CosmosDb, MongoDB, Elasticsearch, DynamoDB, Firestore, Redis, InMemory) — finalizes an entry, issues the durable processing mark over it, and reads the status back. A store whose mark writes over `Processed` fails; a store that does not implement the mark reports the arm as unverified rather than passing it. The claim-path half of the same property is `ProcessedEntry_MustNotBeReadmittedByTheClaimPath`; the two fail under different mutations |
| D1a under an interleaved mark (Elasticsearch) | `ElasticsearchInboxIndexFailedReadAndTransitionShould.KeepAnEntryProcessed_WhenAProcessingMarkReadItBeforeItWasProcessed` (safety: a processing mark reads the entry as received, a second writer then marks it processed, and only then is the first writer's write sent; the entry reads back `Processed`. The order is forced through the client's HTTP handler, with nothing timed) paired with `.MarkAnEntryProcessing_WhenAnotherWriterChangedItWithoutFinishingIt` (liveness: when the second writer records a failure instead, the mark is decided again and lands, keeping the failure's retry count, so a mark that gave up on any conflict cannot pass) and `.ReportAlreadyProcessed_ToTheSecondOfTwoInterleavedProcessedMarks`. Mechanism: `MarkProcessingAsync` and `MarkProcessedAsync` write with `if_seq_no`/`if_primary_term` from their own read (`ElasticsearchInboxStore.TryWriteIfUnchangedAsync`), and the store has no unconditional rewrite of an entry it read. The kit arm above issues the two writes one after the other and does not exercise this interleaving; no other provider has an interleaved arm — **UNVERIFIED** there |
| D2 atomic handler+mark across a crash | `…TransactionalInboxExactlyOnceShould.TransactionalInbox_CrashMidProcessing_RedeliversWithoutDuplicatingCommittedEffect` (SqlServer + Postgres) |
| T1 tenant-keyed dedup / isolation | `SqlServerInboxStoreDeploymentModeShould.Isolate_Rows_By_Tenant_On_The_Triple_Schema` + `Dedup_A_Genuine_Duplicate_Within_A_Single_Tenant_On_The_Triple_Schema` (+ Postgres `Isolate_Claims_By_Tenant_On_The_Triple_Schema`) |
| J1a key agreement / J2 key separation (J1b is UNVERIFIED and owed — see the control partition above) | `ADeduplicationKeyIsAPropertyOfTheMessageShould` — seven arms observing the identifier the middleware actually asks the store about, against a **real `MessageContext`** rather than a fake, which is load-bearing: a faked context has no minting behaviour, so a suite built on fakes cannot reach the defect. Safety (a minted identifier never becomes the key; a correlation id never becomes the key; two distinct events sharing a conversation get distinct keys) paired with liveness (an identity assigned by the wire deserializer IS used when the message carries none, so the arms cannot be satisfied by a resolver that resolves nothing). RED-proven by four mutations of the resolver: the original order restored, the typed identity arm removed, the correlation fallback restored, and the minted-value guard removed. **Not real-infrastructure, and it does not need to be** — the property under test is which identifier the resolver chooses, which no store participates in; the stores' own behaviour on a stable key is covered by the rows above. |
| K1 injective dedup key | `ElasticsearchInboxDocumentIdShould` + `FirestoreInboxDocumentIdShould` — safety (triples the previous join merged now render distinct ids; every id decodes back to its exact terms) paired with liveness (one triple renders one id; an ordinary triple stays legible), so neither a colliding join nor a per-call-unique id passes |
| Metadata shapes do not conflict (Elasticsearch) | `ElasticsearchInboxIndexFailedReadAndTransitionShould.CreateEntriesWhoseMetadataShapesConflict_AndReadEachBackWhole`, `.CreateItsIndex_WithMetadataUnindexed_AndOnlyTheFieldsItQueriesMapped`, `.RefuseAnIndexItDidNotCreate_NamingTheIndexAndTheRemedy_AndUseItOnceRecreated`, `.RefuseToStartAHost_WhoseIndexTheStoreDidNotCreate` (real Elasticsearch). The store creates its index with metadata stored and not indexed (`InboxIndex`); an index with any other mapping is refused at start-up and on every store operation, including the ones that address one entry |
| Lease contention that was never decided is an error (Elasticsearch) | `ElasticsearchStorePartialAnswerShould.ThrowWhenALeaseRequestLosesEveryAttempt_NotReportItAsALeaseHeldElsewhere` paired with `.ReportALeaseHeldElsewhereAsNull_AndALapsedLeaseAsFalse_WhenElasticsearchAnswers`. `TryAcquireLease`, `Complete` and `Fail` throw when every attempt was refused because the entry changed first, instead of returning the `null` or `false` that means a lease is held elsewhere or has lapsed. The conflicts are supplied by a canned transport, because a real node cannot be made to conflict a fixed number of times; that a real node conflicts this way under contention is not bound here — **UNVERIFIED** |
| Non-MT default deployment (liveness) | `SqlServerInboxStoreDeploymentModeShould.Claim_And_Dedup_A_Non_Multi_Tenant_Message_On_The_Pair_Schema` + `Read_Back_A_Non_Multi_Tenant_Entry_On_The_Pair_Schema` |
| H1 fail-closed mode↔schema | `SqlServerInboxStoreDeploymentModeShould.Fail_Closed_When_A_Multi_Tenant_Store_Runs_The_Pair_Schema` + `Fail_Closed_When_A_Non_Multi_Tenant_Store_Runs_The_Triple_Schema` (+ Postgres) |
| H2 fail-closed context↔mode | `TenantContextConsistencyGuardShould` (unit; safety arm throws on resolver+single-tenant, liveness arm starts clean on the default and on required-tenant mode) |
| H3 the validated store is the store used | `ExactlyOnceMessagingOverProviderRegisteredStoresShould` (unit): `ResolveTheValidatedInboxStoreAsTheStoreThePipelineIsGiven` (both registration overloads resolve one instance), `RefuseStartWhenThePipelinesInboxStoreIsNotTheValidatedOne`, `RequireTheTransactionalSeamTheMiddlewareBranchesOn` (refuses the unbranched seam, admits the branched one), `RefuseTheTransactionalGuaranteeWhenTheInboxIsNotInThePipeline`. End to end, real SQL Server: `ExactlyOnceMessagingCompositionE2EShould.RedeliveryAfterAProcessRestart_ThroughTheComposedPipeline_DoesNotRunTheHandlerAgain` dispatches a message through the composed pipeline, replaces the container, redelivers the same message, and requires one handler run and a suppressed-duplicate result; it fails, with two handler runs, when the middleware does not use the durable store. **Not covered by it:** the handler's effect is a counter, not a write enlisted in the inbox transaction, so it shows durable deduplication across a restart and not that an effect and the processed mark commit together under a crash; that atomicity is exercised at the store's seam only, not through the pipeline. SQL Server only. |
| Fail-closed on unresolved tenant | `PostgresInboxStoreFailsClosedOnNullAmbientTenantShould.FailClosed_BeforeTouchingSql_WhenMultiTenantAndAmbientTenantIsNull` |
| L1 lease reclaim / retry readmit | `SqlServerInboxStoreLeaseReclaimShould.Reclaim_the_message_after_the_lease_expires` + `Readmit_and_retry_a_failed_entry_on_redelivery` (+ Postgres) |
| T2 drain finalizes under the entry's own key | `InboxProcessorFinalizeKeyShould` — a namespaced entry is staged under the key both production writers use (the handler type fully qualified, the message type short), drained, and its persisted status / attempt state read back on the success, retry and dead-letter paths. A drain that finalizes with the message type addresses no row and fails all three. The positive-control arm asserts the probe type is namespaced, since a global-namespace probe has `FullName == Name` and would pass every arm vacuously |
| S1 single in-flight invocation (retry drain) | Two halves, bound separately, because they fail under different mutations. **The drain asks for the term:** `InboxProcessorDrainFenceShould.DispatchAnEntryOnlyOnce_WhenTwoProcessorsDrainTheSameFailedEntry` — two processors over one real store and one failed entry, with a counting handler; a drain that omits the acquisition dispatches twice and fails. Its positive control `.DispatchTheEntry_WhenASingleProcessorDrainsIt` asserts one processor still dispatches, so a drain that dispatches nothing cannot pass the safety arm vacuously. **The store refuses the second asker:** `InboxStoreConformanceTestKit.LiveLease_MustNotBeReclaimableByAnotherProcessor`, bound by every provider's kit suite. **Not held, and deliberately untested, on a store that declares no lease protocol** — there is no fence there to assert; the single-instance consumer obligation is the mitigation |
| L2 liveness under the fence — the drain's read admits an abandoned lease | `InboxStoreConformanceTestKit.ExpiredLease_MustBeReadmittedByTheRetryDrainRead` (liveness — an entry left `Processing` under an expired lease is returned by the drain's read, so a dead processor's entry is retried rather than stranded) paired with `.LiveLease_MustNotBeReadmittedByTheRetryDrainRead` (safety — an entry under a live lease is **not** offered for retry). The pair is the point, and this is the arm the S1 fence depends on: a read that admits only `Failed` strands every entry the fence parks in `Processing`, and a read that admits any `Processing` entry hands the drain work a healthy processor is still doing. Loosen the predicate and the safety arm fails; tighten it and the liveness arm does |
| S2 exactly one committed finalize, under the entry's own key AND its own tenant | The two halves fail under different mutations and are bound separately. **Key half:** `InboxProcessorFinalizeKeyShould` (the T2 row above). **Tenant half:** `InboxProcessorDrainInvariantsShould.FinalizeUnderTheEntrysOwnTenant_WhenDrainedOnAMultiTenantHost` paired with `.FinalizeUnderTheUntenantedTerm_WhenTheEntryBelongsToNoTenant` — the fake store resolves each mark's partition through `TenantScope.FromContext`, the conversion a real provider routes every statement through, so a mark committed after the per-entry scope is disposed is observed failing closed rather than judged by inspecting a string. The pair is the point: binding the entry's tenant only when one is present passes the first arm and fails the second. **Converse half (a finalize implies an invocation): UNVERIFIED.** The arm must run against a store that leases but does not scope its claim to a transaction - a leased-and-transactional store takes a different branch, so a green there proves nothing - and must assert BOTH that the handler was invoked AND that the external identifier was not recorded as deduplicated. An arm checking only the entry's status passes a fix that still poisons the deduplication record |
| L2 bounded attempts to terminal (retry drain) | A chain, each link with its own arm. **An outcome is recorded at all, on the shipped default degree:** `InboxProcessorDrainInvariantsShould.RecordAnOutcome_OnTheDefaultParallelProcessingDegree` — deliberately left at the default, since an arm that raises the degree tests a branch a default deployment does not run; it asserts the dispatch happened before asserting what was recorded, so a drain that dispatched nothing cannot pass. **Each drain consumes exactly one attempt, and the ceiling is terminal:** `InboxProcessorFinalizeKeyShould.RecordARetryAgainstTheEntry_WhenDispatchFailsBelowTheDeadLetterCeiling` and `.RecordTheDeadLetterOutcomeAgainstTheEntry_WhenDispatchFailsAtTheCeiling`. **No entry is stranded between the two ceilings:** `InboxProcessorRetryCeilingShould.PassConfiguredMaxAttemptsAsTheReFetchCeiling_NotAHardcodedLiteral` — a re-fetch ceiling below the dead-letter ceiling excludes an entry from re-selection while it is still short of terminal. **Every handler's entry for one message is drained in one run:** `InboxProcessorCompositeInFlightKeyShould.DrainEveryHandlerEntryForOneMessageInASingleRun`, with `.SeedTwoDistinctRowsForOneMessage_SoThereIsASiblingToSkip` as its positive control — an in-flight set keyed on the message id alone silently drops every sibling entry from the batch, and a dropped entry is never finalized |
| S3 a terminal mark implies an invocation (the composition) | **Stage side: BOUND, both directions.** `AnUnmarkedInboxExitMustReadAsRefusedShould.ReportRefused_WhenLightModeSuppressesADuplicate` asserts that a suppressed dispatch reports a refusal on the context, paired with `.ReportAdmitted_WhenLightModeRunsTheHandler` so a stage that reported a refusal unconditionally cannot pass the safety arm while stranding every message. Both RED-proven against their own mutations: removing the entry-level default reddens the refusal arm and leaves the liveness arm green; removing the upgrade beside the handler invocation reddens the liveness arm and leaves the refusal arm green. **Drain side: UNVERIFIED, and the S2 row above states exactly what that arm owes** — it must run against a store that leases without scoping its claim to a transaction, and must assert both that the handler was invoked AND that the external identifier was not recorded as deduplicated. The arms here bind what the STAGE reports; nothing yet binds what the DRAIN does with a refusal it reads. **The known gap in the property row is not covered by any arm and cannot be closed by one here:** a middleware ordered before the stage is consumer code, so the obligation is stated rather than enforced |
| L3 eventually handled, not merely eventually terminal | **UNVERIFIED. No arm binds it, and this row exists to say so rather than to let the L2 rows above read as covering it.** The arm would have to show a message admitted to the inbox reaching a SUCCESSFUL invocation, not merely a terminal state — which means its mutation is a subsystem that dead-letters on first attempt, since that is precisely what satisfies every L2 arm and fails this one. It is not a variant of the existing drain arms: each of those asserts that an outcome was recorded, and a dead-letter outcome is an outcome. Noting also what such an arm must NOT assume, because the property is conditional on the consumer: a handler that always throws, a dead-letter ceiling reached, and a message whose identity the inbox cannot key (J1b) each end terminally without a successful invocation and are not violations |
| R1 claim-path retry by removal | `InboxStoreConformanceTestKit.FailedEntry_MustNotBeReadmittedByTheClaimPath` (safety — a staged `Failed` entry is refused by `TryClaim`, with the staged status read back so a store whose failure mark did nothing cannot pass vacuously) paired with `InboxStoreConformanceTestKit.ReleasedClaim_MustBeReadmittedForRedelivery` (liveness — a released entry is claimed again), both bound by every provider's kit suite. The pair is the point: safety alone passes on a store whose claim always returns false, and liveness alone passes on one that admits everything |
| R1 a release that did not happen surfaces (Elasticsearch) | `ElasticsearchInboxIndexFailedReadAndTransitionShould.SurfaceAReleaseElasticsearchRefused_KeepTheClaim_AndReleaseItOnTheNextAttempt` (real Elasticsearch under an index write block: `ReleaseAsync` throws, the entry is still `Processing`, `TryClaim` and `TryAcquireLease` are both refused; with the block lifted the repeated release removes the entry and the message is claimed again) and `.SurfaceAReleaseThatLostEveryAttempt_AndReleaseOnceUncontended` (every conditional delete loses to a writer that left the entry unfinished: throws; the same release uncontended succeeds; and a release whose entry was finished in the window returns normally). Whether the other providers' releases surface a refused delete is not bound by an arm — **UNVERIFIED** there |
| F1 a completed handler's outcome is recorded despite caller cancellation | `SqlServerInboxFinalizationUnderCallerCancellationShould.NotRunTheHandlerAgain_WhenTheCallerCancelsAsTheHandlerReturns` (+ Postgres), on the scoped, lease and claim paths against the real store; the lease and claim paths are reached by hiding the store's other capabilities. The handler cancels the caller's token as it returns, the lease is expired on the row, and the message is redelivered: one handler run, a suppressed duplicate, a `Processed` row. Paired with `.NotRunTheHandler_WhenTheCallerCancelledBeforeAdmission` (a caller that cancels first still stops the handler, on every path) and `.RunAnUncancelledDispatchOnce`. RED-proven: restoring the caller's token at the lease complete, the claim mark, or the scoped store call reddens that path's arm; dropping the scoped path's link to the caller before admission reddens the before-admission arm |
| F2 a handler's own outcome reaches the caller | `.ReportTheHandlersFailedResult_WhenTheCallerCancelsAsItReturns` and `.SurfaceTheHandlersException_WhenTheCallerCancelsAsItThrows` (every path; each also requires a retry to run the handler again), and `.SurfaceTheHandlersException_WhenTheFailureWriteNeverAnswers` (lease and claim). RED-proven on the lease path by letting a cancellation from the failure write escape; the claim path's release is not mutated |
| F3 recording is bounded | `.ReturnWithinTheBound_WhenTheFinalizingWriteNeverAnswers` (lease and claim): the finalizing write never answers and the caller has cancelled; the dispatch returns the handler's result after `ProcessingTimeout` and not before. RED-proven by removing the bound. The scoped path's bound is not exercised by a store that hangs — **UNVERIFIED** there |
| Refused before the handler (authentication, validation, authorization) | `.AdmitARefusedKeyLater_AfterTheRetryDrainIsExhausted` (SQL Server + Postgres, every path, refused by authorization and by validation): reads the stored row, runs the retry drain past its attempt limit, then delivers the same key allowed and requires one handler run and a `Processed` row. Measured result is in "What a message refused before its handler leaves behind" |

## Provider maturity

| Provider | Dedup / claim primitive | Transactional exactly-once-state seam | Drain single-in-flight (S1) | Real-infra conformance |
|---|---|---|---|---|
| SqlServer | `MERGE … WITH (UPDLOCK, HOLDLOCK)` on the composite key; `UPDLOCK, HOLDLOCK` claim-check | ✅ `IScopedTransactionalInboxStore` (single local transaction) | ✅ held — `MERGE` lease CAS on `LeaseExpiresAtUtc` vs `SYSUTCDATETIME()`; drain read admits expired-lease `Processing` | ✅ full (deployment-mode, exactly-once, lease-reclaim suites) |
| Postgres | `INSERT … ON CONFLICT` on the composite key; `FOR UPDATE` claim-check | ✅ `IScopedTransactionalInboxStore` | ✅ held — lease CAS on `lease_expires_at` vs `NOW()`; drain read admits expired-lease `Processing` | ✅ full |
| Oracle | `MERGE` on the composite key; `FOR UPDATE` claim-check; `BindByName` forced | dedup + claim path (see capability matrix) | ✅ held — insert-then-update lease CAS vs `SYS_EXTRACT_UTC(SYSTIMESTAMP)`; drain read admits expired-lease `Processing` | ✅ deployment-mode + isolation |
| CosmosDb | single-partition `CreateItem` first-writer-wins (never `UpsertItem`) | ✅ transactional-batch exactly-once-state | ❌ **not held** — declares no lease protocol, so nothing fences two drains; the drain read stays `Failed`-only. Run the drain single-instance | ✅ concurrent-redelivery |
| DynamoDb | `PutItem` first-writer-wins under an `attribute_not_exists` condition on the partition key; condition-guarded finalize | none — no `IScopedTransactionalInboxStore` seam | ✅ held, **with a clock caveat** — conditional `UpdateItem` lease CAS on `lease_expires_at`, fenced by a random term (`lease_token`); DynamoDB has no server time in a condition expression, so expiry is compared on the caller's clock (see Known gaps); drain read admits expired-lease `Processing` | ✅ conformance kit + crashed-holder recovery (non-skipped LocalStack container) |
| MongoDB | `FindOneAndUpdate` upsert on the composite key | transactional path requires a replica-set multi-document transaction | ✅ held — two-stage lease CAS vs the server's `$$NOW`; drain read admits expired-lease `Processing` | 🚧 isolation verified; treat transactional exactly-once as **UNVERIFIED** without a replica set |
| Redis | Lua script (atomic read-decide-write) + leases | single-writer | ✅ held — Lua lease CAS vs the server's `TIME`; drain read admits expired-lease `Processing` | isolation + lease-reclaim verified |
| Firestore | `CreateAsync` first-writer-wins on the composed document id (constant-prefixed, so it cannot land in the provider's reserved `__.*__` id namespace); precondition-guarded conditional finalize/delete | none — no `IScopedTransactionalInboxStore` seam | ✅ held — lease start written as a server timestamp and compared, plus the lease length, against the server read time of the same snapshot; the takeover write is conditioned on that snapshot's update time and fenced by a random term; drain read admits expired-lease `Processing` | ✅ conformance + release-race + crashed-holder recovery (non-skipped real-infra emulator) |
| Elasticsearch | `OpType.Create` first-writer-wins on the composed document id; `IfSeqNo`/`IfPrimaryTerm` conditional delete | none — no `IScopedTransactionalInboxStore` seam | ✅ held — scripted-upsert lease CAS on `leaseExpiresAt` vs the node's `System.currentTimeMillis()`, fenced by a random term; drain read admits expired-lease `Processing` | ✅ conformance + claim-atomicity + release-race + crashed-holder recovery (non-skipped real-infra container) |
| InMemory | in-process lock + bounded dedup window | n/a (development / testing) | ✅ held — lease CAS under the store lock against the injected `TimeProvider`; drain read admits expired-lease `Processing`. Single-process only: it fences concurrent drains inside one process, which is the only scope this store has | ✅ unit |

> A cell marked **UNVERIFIED** means the guarantee is *intended* but the non-skipped real-infra arm proving it
> is not yet green for that provider / configuration — do not depend on it in production until it is.

## Known gaps

- **The retry drain still records outcomes with the batch's cancellation: the host stopping OR the batch
  processing timeout.** The inbox stage no longer lets a cancellation stop the record of a completed handler
  (see "When the caller cancels after the handler returns"), but `InboxProcessor` finalizes a drained entry with
  the batch's linked token, which is cancelled by host shutdown and also by `BatchProcessingTimeout` (5 minutes
  by default, the same span as the drain's lease). So no shutdown is needed: a batch whose combined work outlasts
  that timeout cancels the finalize of whichever item returns last. The cancelled finalize is then misreported as
  a dispatch failure, its failure write is cancelled too, the entry stays under the drain's lease, and the next
  drain after that lease expires runs the handler again. Read from the code and not measured. **UNVERIFIED** — no
  arm exercises it.
- **No inbox store routes by tenant shard.** Every store keeps every tenant's processing records in the one
  database its options name, confined by the tenant column. `AddMultiTenancy` with the sharding strategy
  refuses to start while an inbox store is registered (`ShardingRefusesSharedStoresShould.RefuseASharedInboxStore`),
  because that strategy promises each tenant's rows are in its own shard.
- **The Cosmos DB inbox offers no lease.** It declares the claim protocol only. A lease
  requires the expiry comparison and the write it gates to be decided in one atomic step against the
  store's own clock, because that is the only clock every competing processor agrees on. Cosmos exposes
  no item-level conditional write that reads server time: an ETag makes the *write* atomic without making
  the *decision* correct, so two processors whose clocks differ by more than the remaining lease can both
  conclude the lease has expired, and the one whose write lands is not necessarily the one that reasoned
  correctly. A lease built that way would reclaim a live lease and run the handler concurrently — turning
  a stall into a double-execution, which is worse than the gap it closes. The server-side script that
  could decide it correctly is not a mechanism this store can rely on going forward.
  **The scope of that argument is a lease whose expiry a client clock decides, and that is the only
  construction it rules out.** It says nothing against a lease whose expiry the *server* decides — one
  where the store itself removes the term once it elapses, so no participant compares timestamps. None
  is implemented for this provider today, and the provider table records the lease protocol as not
  held, so the consequence below is the current behaviour rather than a permanent limit.
  **Consequence:** an entry whose processor dies mid-handler stays `Processing` until an operator clears
  it, and the message is not re-admitted. **What holds regardless:** the terminal mark is still
  single-committed — the claim is a first-writer-wins insert, so two processors never both finalize one
  entry. This is a liveness gap, not a correctness one. **If you need a bounded stall, choose a provider
  that declares the lease protocol** (see the provider table).
- **The DynamoDB lease expiry is decided on the processors' clocks.** A DynamoDB condition expression has
  no server time function, so the acquiring processor supplies both "now" and the expiry it writes. Two
  processors whose clocks differ by `d` can see a lease end up to `d` early, and a holder still running
  inside that window can have its entry taken over, running the handler a second time. The term is a random
  token compared for equality, so skew never lets the earlier holder finalize or fail the successor's entry;
  it moves only the instant of takeover. **Keep host clock skew well below the processing timeout** (NTP
  keeps it to milliseconds). Firestore and Elasticsearch decide expiry on the store's own clock and carry no
  such caveat.
- **Delivery is at-least-once, not exactly-once.** The inbox makes the *committed effect* once via dedup;
  duplicate deliveries still reach the receiver and are filtered. Idempotent handlers make this correct.
- **Context↔mode enforcement (H2) is startup-only.** The H2 guard fires via `ValidateOnStart`, which runs
  when an `IHost` is started. In host-less / serverless wiring (Azure Functions, AWS Lambda, a manually
  driven `IOutboxProcessor`) the guard does not fire, and there is **no** per-store first-use floor for
  context↔mode (unlike the H1 schema handshake, which the per-store `EnsureSchema` still enforces). The
  silent cross-tenant-loss configuration — a resolving `ITenantContext` left in single-tenant mode — is
  therefore not caught in that path; the consumer obligation above is the mitigation.
- **Non-transactional `TryClaim` tombstone.** A processor that claims a message and crashes before calling
  `TryMarkAsProcessed` / `Release` leaves a Processing row behind. On the **lease** protocol the lease window
  bounds the stall and a replacement processor reclaims it. On the **claim** protocol there is no lease and no
  reaper, so the row is stranded until an operator removes it and the message is not re-admitted. Stated
  so that it can be shown false: for as long as an entry taken with `TryClaim` exists and is not `Processed`,
  every `TryClaim` for its key returns `false` and every `TryAcquireLease` for its key returns `null`,
  whatever time has passed, because the entry records no lease end for any clock to compare; it leaves that
  state only by a write addressed to that entry (`MarkProcessed`, a failure mark, `Release`) or by deletion
  of the entry, never by the passage of time. On Elasticsearch a `Release` that
  was refused, or that lost every attempt, throws instead of returning, and a repeated `Release` that reaches
  Elasticsearch removes the claim (`ElasticsearchInboxIndexFailedReadAndTransitionShould.SurfaceAReleaseElasticsearchRefused_KeepTheClaim_AndReleaseItOnTheNextAttempt`
  asserts the refusal by claim and by lease, then the recovery); a consumer
  that needs a bounded stall should choose a provider declaring the lease protocol. Every shipped store except
  Cosmos DB declares it, and the middleware prefers it, so this gap is reached on Cosmos DB or by a caller
  driving `TryClaim` directly.
- **On a store that declares no lease protocol, two concurrently running inbox processors will both
  dispatch the same failed entry (S1).** The drain's read is a plain query, not a claim: it selects failed
  entries and dispatches them without taking a term on any of them. Where the store offers
  `ILeasedInboxStore`, the drain now takes that term per entry immediately before dispatch, and the store's
  atomic compare-and-set admits exactly one processor — so S1 holds there, across hosts. Where the store
  offers no lease protocol there is nothing to take: both processors dispatch, both marks are idempotent,
  and neither reports a conflict, so the duplicate is invisible to every caller. The window is **not
  bounded** by any lease or timeout and recurs on every pass. **Run the retry drain single-instance on
  those providers** (see the provider table for which). This is a property of the *drain*, not of the
  stores: the receive path's D1 is unaffected either way.
- **A drain fenced by a lease depends on its store's read admitting expired leases, and only leased
  providers implement that.** Taking a term parks the entry in `Processing`. A read that admitted only
  `Failed` would then never select that entry again if the drain died mid-handler, turning a bounded
  duplicate into permanent silent loss. Every provider declaring the lease protocol therefore also returns
  expired-lease `Processing` entries from its estate-wide failed-entry read, and the conformance kit fails
  one that does not. A consumer supplying a **custom** `IInboxStore` that declares `ILeasedInboxStore` owes
  the same behaviour; a custom leased store whose read stays `Failed`-only will strand entries, and the kit
  is what detects it.
- **Optional capabilities are not uniform across providers.** Not every provider implements every optional
  inbox capability (the scoped transactional exactly-once-state seam, backoff-scheduled retry). A consumer that
  requires a specific capability should confirm the chosen provider advertises it rather than assuming parity.
- **Transactional exactly-once-state requires a transaction-capable backing store.** Providers whose
  transactional seam needs infrastructure that may be absent (for example a MongoDB replica set) fall back to
  the non-transactional dedup path, which is at-least-once delivery with idempotent dedup but not the single
  atomic handler+mark transition — treat the transactional guarantee as unavailable there until verified.
  **MongoDB checks this at startup, not on first use.** Setting `MongoDbInboxOptions.EnableTransactions` true
  against a deployment that is not a replica set or sharded cluster fails options resolution (a `hello`
  round trip against the configured server, run once via `IValidateOptions` + `ValidateOnStart`), naming the
  option and the reason — a consumer never learns this from a live message failing under load. A
  builder-supplied `IMongoClient`/client factory is unprobed: that consumer owns the client's connection and
  is responsible for pointing it at a topology that supports the flag.

## How long a processed message is remembered

Deduplication holds only while the processed entry exists. **A redelivery that arrives after the entry is gone
runs the handler again.** The window is a property of the store, and it is not the same on every provider:

| Store | What removes a processed entry | Window |
|---|---|---|
| Redis | key expiry set on the terminal write | `RedisInboxOptions.DefaultTtlSeconds`, 7 days |
| Cosmos DB | per-item time-to-live on terminal entries | `CosmosDbInboxOptions.DefaultTimeToLiveSeconds`, 7 days |
| DynamoDB | table time-to-live on terminal entries | `DynamoDbInboxOptions.DefaultTtlSeconds`, 7 days |
| MongoDB | TTL index on the processed timestamp, created at initialization | `MongoDbInboxOptions.DefaultTtlSeconds`, 7 days |
| In-memory | a timer sweep | `InMemoryInboxOptions.RetentionPeriod`, 7 days |
| SQL Server, PostgreSQL, Oracle, Firestore, Elasticsearch | **nothing, unless the host enables inbox retention** (below) or calls `IInboxStoreAdmin.CleanupAllTenantsProcessedEntriesAsync` itself | unbounded by default |

Two consequences a host must act on:

- **The window must be longer than the time over which the transport can redeliver a message.** The framework
  cannot know that horizon (a broker's retention, a dead-letter redrive, a replay), so nothing checks it.
- **On the five stores in the last row, the inbox grows without bound unless something removes entries, and
  the retention bound a host sets for erasure is also its deduplication window.** A host that sets inbox
  retention to one day has set deduplication to one day.

In light mode (no store), the in-process deduplicator remembers a message for
`InboxConfigurationOptions.DeduplicationExpiryHours`, 24 hours, and forgets everything when the process stops.

## Retention (GDPR right-to-erasure via bounded age)

Inbox entries can carry data-subject content in their payload, and this surface carries no per-subject
encryption key -- the encryption seam here is single-context, documented as such on `AddInboxEncryption`.
So the erasure guarantee on this surface is **bounded retention provably elapsing**, not key destruction:
a processed entry is deleted once it has aged past a configured retention bound, independent of which
subject it belongs to.

**Stated so it can be falsified.** Given `AddInboxRetention` is registered (in addition to
`AddRetentionEnforcement`) with `RetentionDays = N`: after an enforcement pass evaluated at time `T`,
every entry whose `ProcessedAt` is at or before `T - N days` is absent from the store, while an entry
whose `ProcessedAt` is after that bound is unaffected and still present.

**How it is achieved.** `InboxRetentionContributor` (`Excalibur.Compliance`) is registered against the
`IRetentionContributor` seam that `IRetentionEnforcementService` already orchestrates and schedules --
the same seam the erasure side's `IErasureContributor` plugs into. On each pass it computes the cutoff
from `InboxRetentionOptions.RetentionDays` and calls the store-agnostic
`IInboxStoreAdmin.CleanupAllTenantsProcessedEntriesAsync(cutoff, cancellationToken)` -- the same
estate-wide, age-based deletion primitive every first-party inbox provider already implements. A dry
run, or `RetentionDays <= 0`, never deletes and reports zero records cleaned, honoring
`IRetentionContributor`'s "never report success while deleting nothing" contract.

**Consumer obligation.** Retention on this surface is opt-in: call `AddInboxRetention()` in addition to
`AddRetentionEnforcement()`. Without it, enforcement runs honestly inert for the inbox -- it logs a
warning and reports zero records cleaned rather than silently claiming success.

**Known gap.** Deletion is by age only, not by data subject: a specific subject's entry cannot be erased
on demand ahead of the retention bound elapsing. A consumer with a strict per-request erasure SLA on
inbox payloads should set `RetentionDays` short enough to satisfy it, or avoid placing
subject-identifying data in inbox payloads.

**Evidence.** `InboxRetentionContributorShould` -- safety: an entry past its retention bound is gone;
liveness: an entry still within the bound survives -- run against the real in-memory inbox store.
