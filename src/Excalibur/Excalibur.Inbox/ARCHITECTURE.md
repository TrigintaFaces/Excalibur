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

### The deduplication key — stated, because every row below argues about it

**The unit of at-most-once is the DISPATCH, not the handler.** The inbox stage runs before the handler
fan-out, so no handler identity exists where the key is composed: one claim covers every handler a
dispatch invokes. The term the store contracts call `handlerType` carries the **message's** name on every
path, and `InboxMiddleware` is its only writer — read it as the message term, and do not expect two
handlers of one message to deduplicate separately. They never have.

The key is composed once, by `InboxMiddleware`, from three terms:

| term | value | stable across a redelivery? |
|---|---|---|
| **tenant** | the resolved `TenantId`, or the reserved untenanted sentinel when no tenant context is registered or none is resolved. Always concrete, so the key's shape does not vary by deployment mode. | **No** — see the obligation below |
| **message id** | resolved by `InboxMiddleware.GetMessageId`, ranked by stability rather than cost (payload identity first, then the wire envelope, then `Items`, then an assigned context id; a context-minted value is refused). | Yes, by construction |
| **message name** | the name the message **declares** through `[MessageName]`; for a message that declares none, its CLR full name followed by `", "` and its assembly's simple name. | Yes for a declared name; **no** for the fallback |

**Light mode** (in-memory deduplication, no inbox store) has no composite column key and no store to emit
a tenant predicate, so it composes all three terms into one opaque string through the framework's single
injective encoding, under a reserved `inbox` namespace segment. **Full mode** keeps the store's composite
column key and supplies the tenant from the physical column the store detected at startup; the middleware
passes the message term. Both modes therefore key on the same terms.

**Why the name is declared rather than derived.** A CLR type name embeds the namespace, the type name and
the assembly, so moving the type or renaming the class changes an identity the consumer never chose: a
message handled before a deployment and redelivered after it misses its own entry and the handler runs
again. Every other stored identity in the framework — the event store's type names, the CloudEvents
`type` attribute — already keys on the declared name.

**Consumer obligation — declare `[MessageName]` on every message you deduplicate.** A message that
declares none is still deduplicated, because refusing it would trade a weaker guarantee the consumer can
see for a dropped message nobody can see. Its key is stable only while its namespace, type name and
assembly are unchanged; a rename, a namespace move or a move between assemblies re-opens the duplicate
window for every in-flight message of that type. **The two regimes can never collide**: the undeclared
form always contains a comma and a space, and the accepted shape of a declared name admits neither.

**Known gap — `[MessageNameAlias]` does not preserve the key.** The documented rename procedure keeps the
old name as an alias so stored data stays readable. The deduplication key reads the declared name only, so
following that procedure keeps your data readable and still changes the key, re-opening the duplicate
window for whatever is in flight at the time.

**Consumer obligation — the tenant term is resolved per delivery, so quiesce is required for a tenant
scope change.** Every other term is a property of the message; the tenant is read from ambient context.
A redelivery that arrives outside the scope its first delivery ran under resolves a different term and the
handler runs again — at-least-once, which handlers are already required to tolerate. The term is
nonetheless present, because omitting it makes two tenants sharing one producer-chosen message id collapse
onto one key, which acknowledges and discards the loser's message with nothing reporting it. The silent
failure is the worse one.

**Consumer obligation — an upgrade that changes any key term is a QUIESCED deployment, not a rolling
one.** The claim is the only source of mutual exclusion, and it excludes on the key. Two concurrently-live
builds that compose different keys claim **different rows**, so neither claim is refused and both handlers
run concurrently on one message — a state strictly worse than either build alone, and one no fence can
close because the two callers never contend. Before deploying a change to the tenant, id or name term:
stop the consumers, drain the inbox to no entry in `Processing` or `Failed`, deploy, restart. The
precondition is checkable; a rolling deployment through it yields concurrent double execution with nothing
raised anywhere.

**Quiescing bounds the CONCURRENT case and is NOT the whole violation.** Key agreement is a property of
the *message*, not of the string a particular build composes for it — that is what the `J1a` row below
states — so changing how a term is derived changes the identity of everything already stored under it.
The second violation therefore needs no concurrency, and the procedure above does not reach it. One
process at a time: a message handled and marked under the prior term is redelivered after the upgrade (a
crash before acknowledgement, a broker redrive, an offset reset, a dead-letter replay — all inside the
at-least-once delivery this document assumes), the stage composes the new term, finds no entry, and the
handler runs a **second time** with nothing raised. **Its duration is not the deployment; it is the
retention window `W`**, because a `Processed` mark under the prior term suppresses nothing under the new
one and nothing converts it — and `W` is **unbounded by default** on SQL Server, PostgreSQL, Oracle,
Firestore and Elasticsearch (see the retention table below). Draining `Processing` and `Failed` cannot
reach it, because the marks that suppress duplicates are exactly the `Processed` rows the procedure
leaves in place.

**So the upgrade procedure is THREE steps, and the third one is what closes this.** Those `Processed`
marks are *meaningless* after a key-term change — they sit under keys the new build will never compose,
so they suppress nothing and protect nobody. Discard them deliberately rather than leaving them to be
silently not-found:

1. **Stop the consumers and drain** to no entry in `Processing` or `Failed`.
2. **Purge the processed marks** — `IInboxStoreAdmin.CleanupAllTenantsProcessedEntriesAsync` with a
   cutoff of *now* removes every one of them, estate-wide. Step 1 is what makes this safe: nothing was
   in flight when it ran, so no mark being discarded was protecting a live delivery.
3. **Deploy and restart.**

Done in that order the lapse does not occur at all: there is no stale mark left to miss.

**The fallback, for a consumer who cannot purge:** skip step 2 and deduplication lapses to
**at-least-once** for one redelivery per message marked within `W` — which handlers are already required
to tolerate, since idempotency is this contract's standing consumer obligation. That is the degraded
path, not the expected one, and it is still strictly better than the concurrent double execution the
paragraph above describes, where two handlers run at the same instant and a check-then-act handler
passes its own check twice. Both are consequences of the change; only the concurrent one is closed by
the quiesce alone.

**Perform the drain check by enumerating rows, never by probing keys.** A build composing the new term
probes new-term keys while the entries it is looking for sit under the prior term, so every probe answers
"absent" and that zero reads as *drained*. `GetAllTenantsEntriesAsync` returns rows whatever their stored
term; a key probe cannot see them.

Evidence for the key's terms: `TheInboxDedupKeyCarriesEveryTermShould` (two message types sharing one
producer-chosen id do not collapse; two tenants sharing one do not collapse; two deliveries of one
message resolve one key; the declared name is used in both modes; a declared name cannot collide with
another type's CLR name; a message declaring no name is still deduplicated). Each arm names the mutation
that reddens it. **Both halves of the obligation above are `UNVERIFIED`, for different reasons.** The
concurrent half is a property of a deployment rather than of a build, and no arm in this repository can
construct two concurrently-live builds. The sequential half *is* constructible by a single arm — write a
mark under the prior term, upgrade the derivation, redeliver — and no arm constructs it, so nothing here
would detect its reappearance.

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
- **Deduplication is bounded by a RETENTION WINDOW W, and on five providers W defaults to 7 days.** The
  processed mark is what makes a redelivery a duplicate, so a mark that has expired cannot suppress
  anything: a redelivery arriving **after W** is indistinguishable from a first delivery, and the handler
  runs again and reports success. This is a *second*, much longer window than the lease window above, and
  the two are unrelated — the lease bounds how long a crashed processor holds a term, W bounds how long the
  framework remembers that the message was ever processed at all.

  | provider | W default | option | "never expire" |
  |---|---|---|---|
  | **SQL Server, PostgreSQL, Oracle** | **none by default** — see below | the compliance retention policy's `RetentionDays`, **not** an inbox option | the default |
  | **Redis** | 7 days | `RedisInboxOptions.DefaultTtlSeconds` (604800) | `0` |
  | **DynamoDB** | 7 days | `DynamoDbInboxOptions.DefaultTtlSeconds` (604800) | `0` |
  | **MongoDB** | 7 days | `MongoDbInboxOptions.DefaultTtlSeconds` (604800) | `0` |
  | **Cosmos DB** | 7 days | `CosmosDbInboxOptions.DefaultTimeToLiveSeconds` (604800) | **`-1`** |
  | **InMemory** | 7 days, **and only while automatic cleanup is on** — see below | `InMemoryInboxOptions.RetentionPeriod` (`TimeSpan.FromDays(7)`) | `EnableAutomaticCleanup = false` |
  | **Firestore, Elasticsearch** | **none by default** — nothing in either store expires a mark | the host's own inbox retention, as for the relational stores; neither provider exposes a TTL option | the default |

  **The relational stores never expire a mark on their own.** Nothing in the inbox schedules a delete; the
  only automatic reaper is the compliance **retention contributor**, which runs `CleanupAllTenants
  ProcessedEntriesAsync` with a cutoff of `AsOf - RetentionDays` and is a **no-op when `RetentionDays <= 0`**.
  So on a relational provider W is unbounded unless that contributor is registered and configured, and when
  it is, W is whatever the *compliance* policy says — a different option, in a different package, under a
  different name from anything the inbox exposes.

  **⚠ `ISqlServerInboxBuilder.DeduplicationWindow(TimeSpan)` does not set W.** It is documented with a
  7-day default and its stored value is read by nothing, so a consumer who calls it has configured
  nothing and still has an unbounded window. Setting W on a relational provider means configuring
  retention, not calling that method.

  **⚠ The in-memory store reaches its window by a SWEEP, not by a store-side TTL.** `RetentionPeriod`
  bounds nothing on its own: with `EnableAutomaticCleanup = false` nothing removes a mark and the window
  is the process lifetime. Neither option name says that about the other. And in the other direction, this
  store loses every mark when the process restarts, so it provides **no** deduplication across a restart
  at any retention period.

  **Each store states its own window at start-up**, once per process, when it is constructed — the store
  is a singleton, so this costs nothing per message. The line names the option, the effective window, and
  what a redelivery arriving after it does. This exists because **nothing reports the moment a mark
  expires**: without it an operator who never chose the number learns it from a handler that ran twice.
  **Known gap: Cosmos DB does not state its window at start-up.** The other four do. Its store class is at
  its class-coupling ceiling, so the disclosure cannot be added to it without decoupling work on that
  class or a separate start-up component in that package; until one of those happens, read the Cosmos row
  of the table above for the value.

  **⚠ The sentinel for "never expire" is `0` on three providers and `-1` on Cosmos DB.** That asymmetry is
  the store's own, not ours — Cosmos reads `-1` as "never" and a positive value as seconds — but it means
  the same intent is expressed by two different values, so a consumer who learns `0` from the Redis option
  and applies it to Cosmos has not disabled expiry.

  **Consumer obligation.** Any redelivery path whose latency can exceed W must not rely on the inbox for
  suppression: a dead-letter replay, a consumer-group offset reset, or a broker redrive performed more than
  W after the original processing will re-run the handler. Either raise W beyond the longest such window you
  operate, disable expiry on the providers that allow it, or make the handler idempotent independently of
  the inbox. **Choosing a short W for storage reasons is choosing a shorter deduplication guarantee**, and
  nothing reports the moment a mark expires.

- **Dead-lettering is AT-LEAST-ONCE: a dead-letter record does NOT mean the message was never handled.**
  The drain publishes to the dead-letter queue and *then* marks the entry
  (`Excalibur.Outbox/Inbox/InboxProcessor.cs` — `RouteToDeadLetterQueueAsync` calls
  `_deadLetterQueue.EnqueueAsync` before `RecordRecoveryDispositionAsync`). A processor that publishes and
  then stalls long enough for its lease to lapse can be overtaken: another drain re-claims the entry, its
  handler succeeds because the dependency recovered, and the entry becomes Processed. The first
  processor's mark is then correctly refused — the mark is fenced on the lease receipt and reports
  `StaleLeaseOrRetryState` — **but the dead-letter record it already published remains.** So an entry can
  be Processed *and* carry a dead-letter record, and an operator reading the queue cannot tell that record
  from a genuine failure.

  **No fence can close this, and it is not a missing guard.** The dead-letter publish is a write to a
  *different system*; no lease term reaches it, so there is no predicate any store could enforce. It is a
  property of spanning two systems without a transaction.

  **The order is deliberate and must not be reversed.** Marking first would let only the lease holder
  publish, which looks like the fix — but a crash between the two would leave the entry terminal with **no
  dead-letter record anywhere**. That trades a loud duplicate for a silent loss, and by this subsystem's
  own discriminator the silent failure is the worse one: a duplicate record is visible to whoever reads
  the queue, while a lost one is visible to nobody, ever.

  **Consumer obligation.** Deduplicate dead-letter consumption on `(MessageId, HandlerType)` — the same
  key the inbox deduplicates processing on — and treat a dead-letter record as *this message exhausted its
  attempts at least once*, never as *this message was never processed*. A workflow that compensates,
  refunds, or alerts on the strength of a dead-letter record alone will occasionally do so for work that
  succeeded. If you need to know whether the message was ultimately handled, read the inbox entry's status
  rather than inferring it from the queue.

- **Tenant isolation (opt-in).** With multi-tenancy enabled, the claim/dedup key carries the resolved
  `TenantId`, so two tenants presenting the same `(MessageId, HandlerType)` never deduplicate against each
  other. With multi-tenancy disabled the relational providers emit the bare pair and no tenant
  discriminator. Document providers, whose entry is addressed by a single id rather than by a composite
  column key, always carry a tenant term in that id — the reserved untenanted sentinel when multi-tenancy
  is off — so the id shape does not vary by deployment mode.

> **Consumer obligation:** message handlers **MUST be idempotent.** At-least-once delivery means a handler
> can observe the same message more than once across a crash; the inbox's dedup makes the *committed effect*
> once, but a handler must not assume it is invoked exactly once.

### Transport admission does not deduplicate

The transport's envelope admission stage performs no inbox read, claim, retry-count update, release,
or terminal mark. With operative inbox middleware, handler absence cannot be proved by the finite
standard-local shortcut: the delivery continues through restoration/deserialization and the inbox's
normal identity and ownership decision. Invalid envelope type/tenant metadata can still be refused
before restoration through the standard outer protected receiver.

The transport envelope's identifier is not a replacement for the inbox key. In particular,
`InboxMiddleware` takes an `IDomainEvent.EventId` ahead of context identity. After normal inbox
processing, `SuppressedAsDuplicate` acknowledges a completed duplicate; `InFlightElsewhere` requeues
and cannot be upgraded to completion by admission. An endpoint's `AcknowledgeUnhandledMessages` opt-in
permits transport removal of an unhandled delivery, not an inbox `Processed` mark.

Evidence: `EnvelopeAdmissionShould.ContinueThroughInboxForAnUnhandledMessage`, the benchmark's
`DefaultInboxDuplicate` and `StoreBackedInboxDuplicate` controls, and the existing pump tests for
completed/in-flight disposition. The native probe's default-inbox controls use its in-memory
deduplicator and do not certify durable provider ownership. See the
[transport admission contract](../../Dispatch/Excalibur.Dispatch.Transport.Abstractions/ARCHITECTURE.md#envelope-admission-and-payload-restoration)
and [native probe controls](../../../tests/harnesses/EnvelopeAdmissionAotProbe/README.md).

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
| **J1a** | Key AGREEMENT across deliveries *(safety)* | For any two deliveries `d1`, `d2` of the same logical message to the same handler, **no two resolve DIFFERENT keys** — where `key(d) = (MessageId(d), HandlerType(d)[, TenantId(d)])`. Violating it grants two leases for one message and runs two handler invocations concurrently, which voids D1 and S1 together. **The identity must be a property of the MESSAGE, never of the DELIVERY.** Enforced at `InboxMiddleware.GetMessageId`, whose resolution order is ranked by stability across a redelivery rather than by cost: a payload-borne identity (`IDomainEvent.EventId`, typed) first, then the wire envelope's id, then an id a middleware placed in `Items`, then an id ASSIGNED to the context, and only then a `MessageId` property by convention. **A context identifier the context minted for itself is refused, and the refusal is a property of the INTERFACE rather than of one implementation.** `IMessageContext.MessageIdWasAssigned` states whether `MessageId` was supplied by a producer or invented by the context; it defaults to `false`, and the resolver offers a context's identifier as a deduplication identity only when the context answers `true`. The default context type overrides it, because its `MessageId` mints a GUID in its own getter when nobody assigned one and a context is constructed per dispatch, so a minted value names this delivery. **The default is `false` because the failure modes are not symmetric:** read as `false`, an identifier is not trusted and a key is derived from a source whose meaning is unambiguous; read wrongly as `true`, a per-delivery value becomes the key, every redelivery produces a different one, and nothing detects a duplicate. **The trade is deliberate: `false` degrades to DERIVING a key, never to COLLAPSING two messages.** That is why the default is not `true`, and a reader who finds this later should not re-litigate it — `true` would make a per-delivery value a key, which drops messages silently on the success path, while `false` at worst declines to deduplicate and says so.

**Consumer obligation.** A consumer-supplied `IMessageContext` that assigns a producer identity MUST override `MessageIdWasAssigned` to return `true` for that identity. A context that does not override it is treated as carrying **no** producer identity, and the deduplication key is derived from the envelope or `Items` instead. **Consequence:** a redelivery of such a message is deduplicated only if one of those routes yields a stable key; if neither does, the delivery is passed through unkeyed and recorded, and the handler may run more than once.

*(Superseded wording, quoted so a reader who absorbed it recognises it: "A context that is not a `MessageContext` has no minting behaviour to distinguish, so its identifier is treated as assigned." That was admit-by-default inferred from the concrete type, and it was unsound — the question was asked of an interface while only one implementation could answer it, so the shipped wire-envelope context, which mints an identifier in its constructor, had that per-delivery value accepted as the message's identity. Testing for the types known to mint was considered and rejected: the set of implementations is open, so each test closes one case and leaves the next silently trusted.)* **The minted-value check is NECESSARY AND NOT SUFFICIENT, and the ordering is what carries the property:** "somebody assigned this" is a fact about the WRITE, while J1 needs a fact about the VALUE, and three reachable public paths assign a per-delivery value — `InMemoryTransportAdapter`, `CronTimerTransportAdapter`, and `MessageMetadata.CreateDefault()` composed with `ApplyToContext()`. A payload identity therefore outranks the context entirely. **Known gap:** a message carrying no identity of its own, received through one of those three paths, still resolves a per-delivery key; it is not refused, so J1 does not hold for it. Closing that requires refusing a message the inbox cannot key, which is tracked. `IMessageIdentityFeature.ExternalId` is **not** a substitute, and the reason is that it carries **two meanings**: its contract documents it as a correlation key for external systems, while the retry drain writes a per-message identity into it. The value carries no provenance, so a reader cannot tell which writer wrote it — and keying on it would therefore violate J2 the way a correlation id does, on the writes that mean a business key. *(Superseded wording, corrected because it was false on a world-visible surface: "nothing writes a per-message value into it". One writer does.)* |
| **J1b** | Key AVAILABILITY *(liveness)* | Every delivery the inbox is asked to deduplicate resolves a key at all. **Not currently held for every message**, and the failure is the quiet one: a message that resolves no identity is processed with no deduplication, so a deployment configured for effectively-once silently gets at-least-once for that message type and nothing in its configuration says so. J1a and J1b are stated separately because they FAIL DIFFERENTLY AND ARE CLOSED BY DIFFERENT CONTROLS, and a single "key stability" row conflated them — which is this document's own safety-paired-with-liveness discipline, missing from the row that exists to enforce it. A resolver that resolves NOTHING satisfies J1a perfectly. |
| **J1c** | The key's SECOND term is load-bearing | The `handlerType` term is part of the key, so it owes the same agreement property as the message id: two deliveries of one message must derive the same string. It is the **message's DECLARED name** (see *The deduplication key* above), which is a property of the message and therefore agrees across a redelivery by construction — where the fully-qualified CLR name it used to be did not, since a namespace move or a rename changed it. For a message declaring no name the term falls back to the CLR name plus its assembly and the old instability applies to that type alone, which is why declaring a name is a stated consumer obligation. **Both modes compose from this one term**, so light mode and the durable path agree rather than keying differently. Still written down because the convention is not *enforced* and a divergence IS expressible — `IHandlerRegistryEntry` exposes `MessageType` and `HandlerType` as distinct `Type`s, and the term's name says "handler" while it carries a message — so a future entry writer has nothing telling them the term decides a key. If the two strings ever disagree, the drain's own claim is unrecognised, the middleware treats the drain as a competitor, and the dispatch reports a suppressed duplicate while the handler never runs. *(Superseded wording, quoted so a reader who inherited it recognises it: "the middleware derives it as the message type's fully-qualified name and stores that same form". It no longer does, and the change is a key change — see the quiesce obligation above.)* |
| **J2** | Key separation across messages | For distinct logical messages `m != m'` delivered to the same handler, `key(m, h) != key(m', h)`. A correlation id is therefore never an identity: it names a CONVERSATION, so keying on it collapses every message in one conversation to a single entry and suppresses all but the first as duplicates. The `CorrelationId` arm that the resolver used to fall back to is removed. **A value is also not an identity merely because it can be rendered as text, and the resolver's two untyped sources are where that bites.** Both carry `object`, and converting one with `ToString()` admits types that carry no identity semantics at all: a type that does not override it returns its own type NAME, which is the same text for every instance, so every message of that type rendered ONE key and all but the first were suppressed. The accepted set is therefore closed — text, a GUID in canonical invariant form, and the integral types — and anything else yields no key and is recorded as undeduplicated instead. **A resolved identity is also bounded to the narrowest key width any shipped store declares (255 characters), at the resolver's single exit so every source is bounded by construction; a wider identity yields no key and is never truncated**, since a truncated key is one two messages can share. K1 (below) is the encoder-side half of this property; J2 is the resolver-side half, and K1 presupposed it. |
| **D1** | Single committed processing | For a given `(MessageId, HandlerType[, TenantId])`, at most one transaction ever commits the "processed" state transition. Concurrent duplicates serialize; the loser observes "already processed" and skips the handler. |
| **D1a** | Processed is absorbing | Once a `(MessageId, HandlerType[, TenantId])` has reached `Processed`, no store write moves it out of that state. Every write that would change the status of a processed entry — the failure mark and the in-flight processing mark alike — refuses the transition and leaves the entry as it found it, rather than reporting an error. This is what D1 rests on: a demoted entry is re-admittable, so a single overwriting write turns effectively-once processing back into repeated processing with no duplicate visible to any caller. |
| **D2** | Atomic handler+mark | On the transactional path the handler's writes and the processed-mark commit or roll back together — never one without the other — provided the handler enlists its writes through the supplied transaction/scope. |
| **L1** | Lease-bounded reclaim | A claimed-but-unprocessed message is not re-claimable within its lease, and **is** re-claimable after it. A crashed processor cannot strand a message forever (subject to the non-transactional tombstone gap below). |
| **R1** | Claim-path retry by removal | On the claim protocol, `TryClaim` is refused whenever an entry exists for the key — `Processing`, `Processed` or `Failed` alike — and retry is reached by `Release`, which removes the non-terminal row so the next redelivery claims it again. A `Failed` entry is owned by the estate-wide retry drain and is not re-claimable: the protocol carries no term, so a redelivery admitted alongside the drain could not be fenced against it and the handler would run twice. This differs from the lease protocol, where acquisition does re-admit a `Failed` entry because recording the failure clears the term. |
| **T1** | Tenant-keyed dedup | When multi-tenant, the lock-check, the conflict/merge key, and the synthesized insert all carry the resolved `TenantId`; two tenants sharing a message id can never collide. |
| **T2** | Estate-wide retry drain | `IInboxStoreAdmin.GetAllTenantsRecoveryEntriesAsync` applies **no** tenant term on any provider, by contract rather than by omission. The retry sweeper has no tenant of its own, so a tenant-confined variant would drain only whichever partition happened to be ambient and let every other tenant's failed entries accumulate unretried. The caller re-establishes each entry's own tenant from `InboxEntry.TenantId` before acting on it. |
| **S1** | Single in-flight invocation (retry drain) | For a given `(MessageId, HandlerType[, TenantId])`, at most one handler invocation is in flight at any instant — across concurrent drains, across a redelivery racing a drain, and across hosts. The drain is a **second, independent processor of the same rows** as the receive path, so this is not implied by the receive path's D1: two drains reading the same `Failed` entry would each dispatch it, and both marks would be idempotent, so nothing would report the duplicate. **Held only where the store declares the lease protocol** — the drain's read takes no term, so the store's atomic lease acquisition is the entire fence. On a store without that protocol S1 does **not** hold and the obligation to exclude other operations on each entry applies. |
| **S2** | Exactly one committed finalize (retry drain) | Every successful handler invocation performed by the drain is followed by **exactly one** committed `Processing → Processed` transition, recorded under that entry's own `(MessageId, HandlerType)` **and under that entry's own tenant**. Both halves are load-bearing and fail differently: a finalize under the wrong key addresses no row, and a finalize under the wrong tenant — including a *cleared* ambient, which means "no tenant was established" rather than "this row has no tenant" — is refused by a multi-tenant store after the handler has already run. **And the converse, which this row asserted only in one direction: a committed finalize implies an invocation.** The drain finalizes only where the deduplication stage reports that it ADMITTED the dispatch. A stage that refused - because a live lease on the entry is held elsewhere - leaves both the finalize and the deduplication record to the holder of that lease. Stating the guarantee one-way is what allowed a refusal to be recorded as a completion: a refusal and a completion are indistinguishable in the dispatch result, and because the entry's external identifier was ALSO recorded as deduplicated, a later redelivery of the same message was finalized without reaching a handler either - making the message unrecoverable by retry rather than merely lost once. |
| **S2′** | The processed mark is monotonic and recorded by whoever finishes *(both paths)* | On the lease protocol (`ILeasedInboxStore`) and in light mode (`IClaimableDeduplicator`), a completion is not fenced by the caller's term: a handler that returns after its lease or claim lapsed and was taken over still records `Processed` (or the completed claim), because its side effects have happened. The completion clears the lease term, so the successor's later `FailAsync` (or `ReleaseAsync`) matches nothing and cannot clear the mark; failure and release stay confined to the caller's own term, so a lapsed holder still cannot fail or release its successor's live claim. A third delivery is then refused as a duplicate. Evidence: `InboxStoreConformanceTestKit.LapsedHolderCompletion_MustBeRecorded_AndASuccessorsFailureMustNotClearIt` (every leased store, real infrastructure) and `InMemoryDeduplicatorShould.RecordALapsedHoldersCompletion_AndKeepItThroughTheSuccessorsRelease`. Consequence the consumer accepts: two deliveries whose leases overlapped may both have run the handler; the mark prevents a third. |
| **L2** | Unfinished recovery remains discoverable | Recovery inventory/admission omit the failure-count ceiling and exclude only acknowledged recovery dispositions. Receipt count selects handler work below MaxAttempts or DLQ-only work at/above it. Queue acknowledgement or explicit discard precedes an ownership/count-fenced disposition write. Unknown outcomes remain replayable; a just-failed final handler may also repeat before its failure is recorded. Progress requires eventual store/queue availability and advancing lease clocks. |
| **K1** | Injective dedup key | On a provider that addresses an entry by one composed id rather than a composite column key, distinct `(TenantId, MessageId, HandlerType)` triples never render the same id. Two halves, established differently. Against the **separator** it is structural: each term is percent-encoded, and the encoder's output alphabet excludes the separator, so it cannot occur inside a term and the id is decodable. Against the **encoder** it is guarded: the percent-encoder is not injective over all strings — it folds every unpaired surrogate onto one replacement character — so terms that are not well-formed text are refused rather than admitted. A term set whose composed id exceeds the provider's id limit is likewise refused, never truncated, since a truncated key is one two messages could share. A join that is merely *unlikely* to collide is not sufficient: a collision here is a silently dropped message on the success path, not an error. |
| **H1** | Fail-closed mode↔schema handshake | A store whose deployment mode disagrees with its physical schema (multi-tenant store on the pair schema, or single-tenant store on the triple schema) fails fast at startup rather than running a predicate-less or malformed query. |
| **H2** | Fail-closed context↔mode coupling | Registering a resolving tenant context while the deployment stays in single-tenant mode is rejected at startup, closing the silent cross-tenant-loss configuration. |
| **H3** | The validated store is the store the pipeline uses | The inbox middleware takes the store without a key and start-up validation reads the `"default"` key. Inbox delivery forwards the first to the second on every registration path, and a host whose own non-keyed registration makes them two different stores is refused at startup. When `RequireTransactionalExactlyOnce` is set, the store must offer `IScopedTransactionalInboxStore`, the seam the middleware takes its atomic path on; a store offering only `ITransactionalInboxStore` is refused. A host that sets the flag and has not placed the inbox middleware in its pipeline, enabled, is refused at startup too, since nothing else asks the store for the transactional path. On a container that cannot report what it holds, that last check does not run. |
| **S3** | A terminal mark implies an invocation *(safety, both paths)* | An entry reaches terminal `Processed`, and its identifier is recorded as deduplicated, only where a handler invocation for that entry committed. S2 states this for the retry drain; S3 states it for the composition, because the drain does not invoke a handler directly — it re-dispatches through the pipeline and the deduplication stage decides whether the handler runs. **The two cannot be stated as one row, because the refusal and the completion are indistinguishable in the dispatch result**: both surface as a succeeded dispatch, by design, so the only thing carrying the distinction is what the stage reports on the context. The mechanism is therefore a *reported* disposition rather than an inferred one, and the direction it fails in is the property: the stage marks REFUSED on entry to its deduplication decision and upgrades to ADMITTED only beside an actual handler invocation, so an exit that reports nothing reads as a refusal and costs a redelivery against an idempotent handler — loud and recoverable — rather than a silently swallowed message. **Known gap, and it is an obligation on a public extension point rather than a defect in this subsystem:** a middleware ordered BEFORE the deduplication stage that returns a succeeded result WITHOUT invoking the next delegate leaves no disposition at all, and the drain cannot distinguish that from a pipeline in which this stage is simply absent — where the handler did run. No first-party middleware does this. **A middleware ordered before the inbox stage MUST NOT return a succeeded result without invoking the next delegate.** |
| **L3** | Eventually HANDLED, not merely eventually terminal *(liveness)* | A message admitted to the inbox is eventually handled, not merely eventually brought to a terminal state. L2 requires unfinished recovery to remain discoverable; it does not bound actual executions across ambiguous outcomes, so **L2 is satisfied in full by a subsystem that dead-letters everything on its first attempt** — safe, bounded, and useless. L3 is the arm of the pair that such a subsystem fails. It is the liveness partner of S3 in the same way J1b is of J1a, and for the same reason: a one-directional statement of a delivery guarantee is satisfied by doing nothing, and this document's own discipline is that every safety row owes a liveness row that inaction fails. **Not held unconditionally, and the conditions are the consumer's:** a handler that always throws, a dead-letter ceiling reached, or a message whose identity the inbox cannot key (J1b) each end in terminality without a successful invocation. What L3 asserts is that none of those outcomes is produced by this subsystem's own mechanism — a refusal, a lapsed lease, a reclaim, or a disposition the drain could not read must never be the reason a message stops being retried. |

## What the guaranteed operation TRAVERSES

**Ownership and retry receipts:** Persistent leased stores use independent GUID terms; InMemory uses
a store-instance serial that survives row removal. Expiry alone is not an ownership identity: failed
readmission and deletion/recreation may produce equal deadlines. The retry pair on `ILeasedInboxStore`
returns `InboxRetryLease(Token, RetryCount)` from the admitting mutation and requires that receipt on
failure. Admission is existing-only and rechecks status, count, last-attempt floor and any supported
durable schedule. Failure increments once, clears ownership and preserves nonterminal message content.
Completion remains monotone and unfenced; Redis retains its existing terminal-stub representation.

These identities assume unique GUIDs and no rollback to prior store history. Stop old binaries before
granting new terms: an old deadline-only failure predicate cannot enforce the new identity. Relational
deployments must apply their shipped `002_AddLeaseToken.sql` migration before starting new writers.

**Acknowledged recovery is separate from successful handling:** `GetAllTenantsRecoveryEntriesAsync`
and `TryAcquireRecoveryLeaseAsync` admit unfinished Failed or expired leased Processing entries with
`RecoveryDisposition=None`, including exhausted counts and null last-attempt times. A supported future
retry schedule still defers admission. The drain checks the authoritative count before incrementing it
or consulting the handler circuit breaker. At/above the ceiling, it publishes without another handler
attempt; even `int.MaxValue` is recoverable without arithmetic overflow.

`RecordRecoveryDispositionAsync` records `DeadLetterAcknowledged` or explicit `Discarded` only after
that outcome. The leased operation checks Processing, ownership, receipt count and None atomically;
expiry alone does not reject the unreplaced holder. `recordFailure=true` increments once and stamps
LastAttemptAt; false preserves both count and timestamp. It clears ownership/schedule and preserves
message identity/content. Acknowledgement is governed by the chosen queue's retention contract; it
cannot imply durable custody for an implementation that intentionally discards.

The row remains Failed, and no new TTL or cleanup is introduced. Ordinary successful admission,
MarkProcessing and MarkFailed clear the marker as a new lifecycle without resetting the count.
Successful completion remains unfenced and dominant, clears the marker and records Processed.
The existing max-filtered inventory/admission APIs keep their old predicates; only the new recovery
APIs exclude acknowledged markers. A failed/unknown queue acknowledgement leaves the row replayable.
A just-failed final handler is charged after acknowledgement, so MaxAttempts bounds recorded failures,
not actual handler invocations across ambiguous queue/storage outcomes.

A nonleased recovery writer requires exclusive access to the whole entry lifecycle, including inbound
processing, administration and deletion/recreation. One drain instance is insufficient by itself.
Its administrative outcome operation checks status/count/None atomically but cannot fence an ABA race;
there is no runtime proof of this deployment obligation. Effective capability flags override decorator
interface presence.

Upgrade relational schemas with `003_AddRecoveryDisposition.sql` after the lease-token migration and
before starting new writers. Upgrade existing Elasticsearch mappings as its README describes. Legacy
missing markers mean None; never infer acknowledgement from RetryCount or LastError. Conservative
replay may repeat old DLQ publication, but does not silently hide unfinished work. Mixed-version writers
are not supported. The five shared recovery conformance arms, their faulty/healthy controls, all ten
provider adapters, the ordinary-inbound Redis detector and the native Redis probe cover these seams;
execution receipts belong to the verification artifacts, not to this architectural statement.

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
Within the leased branch the stage recognizes this borrowed settlement responsibility before any new
acquisition, even after the deadline expires. It returns the handler's result without recording failure;
the drain owns retry accounting and dead-letter publication. The scoped transactional branch retains
precedence. The context feature is trusted in-process metadata, not authentication from transport headers.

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
- **Clock agreement between hosts.** Atomic ownership does not establish clock agreement. Database/server
  clocks govern lease timing where supported; InMemory uses its TimeProvider, and DynamoDB uses application
  UTC timestamps and depends on synchronized application clocks. Retry floors also have provider timestamp
  precision: MongoDB may conservatively defer admission by less than one millisecond as cutoffs advance.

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
   Acquisition, fenced failure and readmission preserve an existing staged entry's message type, payload,
   metadata, identity and receipt time. Failure changes only its status, error, last-attempt time, retry
   count and ownership. An absent-key acquisition still receives only identity arguments and creates a
   placeholder; it cannot populate a message body. The shipped
   `FailedEntry_MustBeReAdmittedByTheLeasePath` arm checks persisted content at all three transitions.

   SQL Server, PostgreSQL and Oracle restore the persisted metadata in their shared row mappers, so
   direct reads and retry/admin queries agree. The JSON readers retain owned `JsonElement` values and
   nulls without reconstituting arbitrary CLR types; malformed metadata is a read failure, not an
   empty bag. Native parser probes establish this JSON path only, not native support for every driver.

   Firestore and Elasticsearch capture the tenant and compose the document key before activity or
   metadata callbacks and initialization awaits. All four creation paths (`CreateEntryAsync`, missing
   lease acquisition, `TryClaimAsync`, and `TryMarkAsProcessedAsync`) stamp that captured partition.
   Existing-entry acquisition preserves its stored tenant. This prevents new unstamped entries;
   previously stored documents without tenant identity require explicit repair before estate-wide replay.

   Redis prepares the transition with `JsonDocument`/`Utf8JsonWriter`, preserving numeric values, array
   shapes and unknown fields without materializing arbitrary metadata. Lua checks eligibility or the
   current term and the exact source bytes atomically before writing the replacement. A changed snapshot
   is read again; transport errors are propagated rather than retried as known conflicts. This costs an
   extra GET and linear JSON copying per attempt. Progress requires competing mutations to subside;
   cancellation is observed at retry checkpoints, not during an in-flight Redis command. Acknowledged
   writes return their applied outcome even if cancellation arrives afterward; cancellation cannot undo
   them. No latency bound is promised under continuous interference.
7. **Claim-path retry (R1)** — the claim protocol reaches retry by **removing the row**, not by readmitting
   a status. `TryClaim` inserts only when no entry exists for the key, so it is refused for a `Processing`,
   `Processed` **or `Failed`** entry alike; `Release` deletes the non-terminal row, and the next redelivery
   finds none and claims it again. A `Failed` entry on this path is owned by the estate-wide retry drain
   (T2) and is deliberately not re-claimable: this protocol carries no term, so nothing could fence a
   redelivery against the drain dispatching the same entry, and admitting it would run the handler twice.
8. **Drain single-in-flight (S1)** — the drain's read (`InboxProcessor.ReadRetryableEntriesAsync`) is a
   plain query: it writes nothing and takes no term, so two processors issuing it hold the same rows. The
   fence is applied per entry, immediately before dispatch, by `ILeasedInboxStore.TryAcquireRecoveryLeaseAsync` —
   one atomic compare-and-set inside the store, using its documented lease clock and timestamp precision. Exactly one caller
   moves the entry to `Processing` and receives a term; every other caller receives `null` and skips the
   entry without dispatching it. The success path then finalizes through `CompleteAsync`, which records
   `Processed` whoever holds the term by then (S2′); the failure path's `FailRetryAsync` applies only while the
   caller's term is still current, so a caller whose term lapsed cannot fail the entry another processor
   reclaimed.

   Two consequences are worth stating because they are easy to assume away. **A registration lifetime is
   not a fence** — making the processor a singleton bounds one container, while this race crosses hosts,
   processes and serverless invocations. And **the fence alone would break liveness**: it parks the entry
   in `Processing`, so a drain that dies mid-handler would strand it wherever the drain's read admits only
   `Failed`. That is why a store declaring the lease protocol is *required* to return expired-lease
   `Processing` entries from `GetAllTenantsRecoveryEntriesAsync` as well as unfinished `Failed` ones. The two halves are
   a pair: the acquisition supplies S1, the read admission preserves L2, and shipping either alone trades
   one property for the other. A store that does not declare the lease protocol has neither half, keeps the
   `Failed`-only read, and is covered by the obligation to exclude other operations on each entry below.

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
- **Lease, identity-only acquisition on an absent key**: the entry is recorded `Failed` with an
  **empty message type and payload**. An already-staged entry retains its message content instead. For the
  empty placeholder, the retry drain cannot resolve a type and spends its attempts until it reaches the attempt
  limit; it is then dead-lettered (or discarded when no dead-letter queue is configured) and is not selected
  again.

On every path, the same key arriving later as an allowed message **is admitted and its handler runs once**:
on SQL Server and PostgreSQL the lease protocol re-admits a `Failed` entry whatever its attempt count. Other
providers are not measured here. A refusal therefore never
suppresses a legitimate retry. What it costs on the lease path is the drain's attempts on an entry that
carries nothing to dispatch, and, with a dead-letter queue configured, a dead-letter record for it.

## Consumer obligations

- **A failed entry is not re-acquirable until its lease expires. The bound is the lease duration you
  configured** — `InboxConfigurationOptions.ProcessingTimeout` for the stage,
  `InboxOptions.BatchTuning.BatchProcessingTimeout` for the drain, both defaulting to five minutes.
  Expect this when debugging a retry that looks stalled: it is not stuck, it is waiting out a term. The
  admit statement's `Failed` disjunct tests the lease, so an entry that reached `Failed` while a term was
  still live — which `MarkFailedWithBackoffAsync` on SQL Server and Oracle, and `MarkFailedAsync` on
  DynamoDB and Firestore, all leave behind — is held until that term elapses rather than handed to a
  second processor. **Failed with no term recorded is the ordinary case and is admitted immediately**, so
  a failure through the lease-fenced path retries at once; only a failure that kept its term waits. The
  trade is deliberate: if the original holder is still inside its handler, holding the entry out is the
  point, and if it died, one lease duration is what a lease exists to bound. Set the lease longer than
  your slowest handler and shorter than the stall you are willing to absorb.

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
- **On a store without the lease protocol, run one drain and exclude competing operations on each recovering entry.** The drain's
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
| A Failed entry still holding a LIVE lease term is not admitted (and one holding none still is) | `InboxStoreConformanceTestKit.FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath`. Safety: one write of `Failed` must not re-admit an entry whose lease has not elapsed — the admit statement's Failed disjunct tests the lease term, not only the status, so the bad state is **unadmittable rather than merely unwritten**, and the property is no longer an enumeration over every writer of `Failed`. Liveness, paired in the same arm: a `Failed` entry whose term was cleared (the ordinary lease-fenced failure) **is** still admitted, so a store that refused every `Failed` entry would satisfy the safety half and strand every failure. **The fixture CONSTRUCTS the live-term state rather than assuming it**, through the `TryMarkFailedPreservingTheLeaseAsync` hook — every pre-existing Failed-staging arm reached `Failed` via the lease-fenced `FailAsync`, which clears the term, so those arms only ever built the state in which a hardened and an unhardened statement agree. **Bound on the FOUR providers where the state is constructible: SqlServer and Oracle** (through `MarkFailedWithBackoffAsync`, which deliberately preserves the lease column) **and DynamoDB and Firestore** (through both `MarkFailedAsync` overloads, which leave the lease fields standing where their own lease-fenced failure deletes them). RED-proven per provider against two distinct one-token mutations — replacing the lease test with a tautology reddens the safety half; dropping its absent-term half reddens the liveness half at a different assertion. On **Postgres, MongoDB, Redis, Elasticsearch and InMemory** every `Failed`-writer clears the term, so the state is not constructible and the arm reports itself **UNVERIFIED by construction** there rather than passing over a state it never built — the hook returns `false` and the arm declares the absence of a code path, not an assertion. An over-claiming override cannot hide: it yields an entry with no term, the acquire admits it, and the safety half fails |
| D1a under an interleaved mark (Elasticsearch) | `ElasticsearchInboxIndexFailedReadAndTransitionShould.KeepAnEntryProcessed_WhenAProcessingMarkReadItBeforeItWasProcessed` (safety: a processing mark reads the entry as received, a second writer then marks it processed, and only then is the first writer's write sent; the entry reads back `Processed`. The order is forced through the client's HTTP handler, with nothing timed) paired with `.MarkAnEntryProcessing_WhenAnotherWriterChangedItWithoutFinishingIt` (liveness: when the second writer records a failure instead, the mark is decided again and lands, keeping the failure's retry count, so a mark that gave up on any conflict cannot pass) and `.ReportAlreadyProcessed_ToTheSecondOfTwoInterleavedProcessedMarks`. Mechanism: `MarkProcessingAsync` and `MarkProcessedAsync` write with `if_seq_no`/`if_primary_term` from their own read (`ElasticsearchInboxStore.TryWriteIfUnchangedAsync`), and the store has no unconditional rewrite of an entry it read. The kit arm above issues the two writes one after the other and does not exercise this interleaving; no other provider has an interleaved arm — **UNVERIFIED** there |
| D2 atomic handler+mark across a crash | `…TransactionalInboxExactlyOnceShould.TransactionalInbox_CrashMidProcessing_RedeliversWithoutDuplicatingCommittedEffect` (SqlServer + Postgres) |
| T1 tenant-keyed dedup / isolation | `SqlServerInboxStoreDeploymentModeShould.Isolate_Rows_By_Tenant_On_The_Triple_Schema` + `Dedup_A_Genuine_Duplicate_Within_A_Single_Tenant_On_The_Triple_Schema` (+ Postgres `Isolate_Claims_By_Tenant_On_The_Triple_Schema`) |
| J1a key agreement / J2 key separation (J1b is UNVERIFIED and owed — see the control partition above) | `ADeduplicationKeyIsAPropertyOfTheMessageShould` — seven arms observing the identifier the middleware actually asks the store about, against a **real `MessageContext`** rather than a fake, which is load-bearing: a faked context has no minting behaviour, so a suite built on fakes cannot reach the defect. Safety (a minted identifier never becomes the key; a correlation id never becomes the key; two distinct events sharing a conversation get distinct keys) paired with liveness (an identity assigned by the wire deserializer IS used when the message carries none, so the arms cannot be satisfied by a resolver that resolves nothing). RED-proven by four mutations of the resolver: the original order restored, the typed identity arm removed, the correlation fallback restored, and the minted-value guard removed. **Not real-infrastructure, and it does not need to be** — the property under test is which identifier the resolver chooses, which no store participates in; the stores' own behaviour on a stable key is covered by the rows above. Paired with `ADeduplicationKeyIsDerivedOnlyFromARealIdentityShould`, which binds what may BECOME a key rather than which source it is read from: four arms over one store shared across deliveries, so suppression is observable and the consumer-visible fact asserted is whether the handler ran. Safety (two distinct messages whose identity renders identical text must BOTH be handled — the collision constructed rather than inferred; an identity wider than a store's key column yields no key) paired with liveness (a non-string identity still deduplicates a redelivery, and an identity at the width limit is still a key, so neither arm is satisfied by a resolver that refuses everything). It also binds the provenance contract: safety (a shipped context that mints an identifier in its constructor and states no provenance must not have it become a key) paired with liveness (a context that DOES attest its identifier is trusted — asserted through a fixture implementing `IMessageContext` directly and inheriting no first-party base, so the arm binds the interface's contract rather than re-testing the framework's own context class). RED-proven by five mutations, each reddening exactly its named arm and no other: the textual conversion restored, the GUID arm dropped from the accepted set, the width bound loosened, the interface default inverted to report every identifier as assigned, and the resolver reading the concrete context type instead of the interface member — that last one is why the liveness arm's fixture may not inherit a first-party base, since inferring provenance from the concrete type is the defect this contract replaced. The remaining arm — an identity supplied through `Items` still deduplicating whatever type the context is — carries no mutation of its own; it exists so the resolver's ranking is not the only thing asserting the higher-ranked route works. |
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
| S1 single in-flight invocation (retry drain) | Two halves, bound separately, because they fail under different mutations. **The drain asks for the term:** `InboxProcessorDrainFenceShould.DispatchAnEntryOnlyOnce_WhenTwoProcessorsDrainTheSameFailedEntry` — two processors over one real store and one failed entry, with a counting handler; a drain that omits the acquisition dispatches twice and fails. Its positive control `.DispatchTheEntry_WhenASingleProcessorDrainsIt` asserts one processor still dispatches, so a drain that dispatches nothing cannot pass the safety arm vacuously. **The store refuses the second asker:** `InboxStoreConformanceTestKit.LiveLease_MustNotBeReclaimableByAnotherProcessor`, bound by every provider's kit suite. **Not held, and deliberately untested, on a store that declares no lease protocol** — there is no fence there to assert; the obligation to exclude other operations on each entry is the mitigation |
| L2 liveness under the fence — the drain's read admits an abandoned lease | `InboxStoreConformanceTestKit.ExpiredLease_MustBeReadmittedByTheRetryDrainRead` (liveness — an entry left `Processing` under an expired lease is returned by the drain's read, so a dead processor's entry is retried rather than stranded) paired with `.LiveLease_MustNotBeReadmittedByTheRetryDrainRead` (safety — an entry under a live lease is **not** offered for retry). The pair is the point, and this is the arm the S1 fence depends on: a read that admits only `Failed` strands every entry the fence parks in `Processing`, and a read that admits any `Processing` entry hands the drain work a healthy processor is still doing. Loosen the predicate and the safety arm fails; tighten it and the liveness arm does |
| S2 exactly one committed finalize, under the entry's own key AND its own tenant | The two halves fail under different mutations and are bound separately. **Key half:** `InboxProcessorFinalizeKeyShould` (the T2 row above). **Tenant half:** `InboxProcessorDrainInvariantsShould.FinalizeUnderTheEntrysOwnTenant_WhenDrainedOnAMultiTenantHost` paired with `.FinalizeUnderTheUntenantedTerm_WhenTheEntryBelongsToNoTenant` — the fake store resolves each mark's partition through `TenantScope.FromContext`, the conversion a real provider routes every statement through, so a mark committed after the per-entry scope is disposed is observed failing closed rather than judged by inspecting a string. The pair is the point: binding the entry's tenant only when one is present passes the first arm and fails the second. **Converse half (a finalize implies an invocation): UNVERIFIED.** The arm must run against a store that leases but does not scope its claim to a transaction - a leased-and-transactional store takes a different branch, so a green there proves nothing - and must assert BOTH that the handler was invoked AND that the external identifier was not recorded as deduplicated. An arm checking only the entry's status passes a fix that still poisons the deduplication record |
| L2 recorded failure and recovery progress | `InboxProcessorFinalizeKeyShould` binds failure and outcome writes to the stored composite key. `InboxProcessorRetryCeilingShould.RecoverExhaustedWorkWithoutAnotherHandlerAttemptAndRetainItsAcknowledgement` covers exhausted counts, the integer limit, DLQ-only routing and retained acknowledgement across a new processor/higher ceiling. `InboxInboundRetryExhaustionShould` independently composes ordinary real-Redis middleware failures with a fresh drain and a below-ceiling sibling. Shared recovery conformance arms and `InboxStoreRetryArmsBindShould` bind count/term/state guards, lifecycle reset and visibility. These are named detectors; see execution receipts for their current results. `InboxProcessorCompositeInFlightKeyShould` retains sibling-handler coverage. |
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
| Oracle | `MERGE` on the composite key; `FOR UPDATE` claim-check; `BindByName` forced | dedup + claim path (see capability matrix) | ✅ held — insert-then-update lease CAS vs `SYSTIMESTAMP AT TIME ZONE 'UTC'`; drain read admits expired-lease `Processing` | ✅ deployment-mode + isolation |
| CosmosDb | single-partition `CreateItem` first-writer-wins (never `UpsertItem`) | ✅ transactional-batch exactly-once-state | ❌ **not held** — declares no lease protocol, so nothing fences two drains; the drain read stays `Failed`-only. Run one drain and exclude other operations on each recovering entry | ✅ concurrent-redelivery |
| DynamoDb | `PutItem` first-writer-wins under an `attribute_not_exists` condition on the partition key; condition-guarded finalize | none — no `IScopedTransactionalInboxStore` seam | ✅ held, **with a clock caveat** — conditional `UpdateItem` lease CAS on `lease_expires_at`, fenced by a random term (`lease_token`); DynamoDB has no server time in a condition expression, so expiry is compared on the caller's clock (see Known gaps); drain read admits expired-lease `Processing` | ✅ conformance kit + crashed-holder recovery (non-skipped LocalStack container) |
| MongoDB | `FindOneAndUpdate` upsert on the composite key | transactional path requires a replica-set multi-document transaction | ✅ held — two-stage lease CAS vs the server's `$$NOW`; drain read admits expired-lease `Processing` | 🚧 isolation verified; treat transactional exactly-once as **UNVERIFIED** without a replica set |
| Redis | Lua script (atomic read-decide-write) + leases | single-writer | ✅ held — Lua lease CAS vs the server's `TIME`; drain read admits expired-lease `Processing` | isolation + lease-reclaim verified |
| Firestore | `CreateAsync` first-writer-wins on the composed document id (constant-prefixed, so it cannot land in the provider's reserved `__.*__` id namespace); precondition-guarded conditional finalize/delete | none — no `IScopedTransactionalInboxStore` seam | ✅ held — lease start written as a server timestamp and compared, plus the lease length, against the server read time of the same snapshot; the takeover write is conditioned on that snapshot's update time and fenced by a random term; drain read admits expired-lease `Processing` | ✅ conformance + release-race + crashed-holder recovery (non-skipped real-infra emulator) |
| Elasticsearch | `OpType.Create` first-writer-wins on the composed document id; `IfSeqNo`/`IfPrimaryTerm` conditional delete | none — no `IScopedTransactionalInboxStore` seam | ✅ held — scripted-upsert lease CAS on `leaseExpiresAt` vs the node's `System.currentTimeMillis()`, fenced by a random term; drain read admits expired-lease `Processing` | ✅ conformance + claim-atomicity + release-race + crashed-holder recovery (non-skipped real-infra container) |
| InMemory | in-process lock + bounded dedup window | n/a (development / testing) | ✅ held — lease CAS under the store lock against the injected `TimeProvider`; drain read admits expired-lease `Processing`. Single-process only: it fences concurrent drains inside one process, which is the only scope this store has | ✅ unit |

> A cell marked **UNVERIFIED** means the guarantee is *intended* but the non-skipped real-infra arm proving it
> is not yet green for that provider / configuration — do not depend on it in production until it is.

## Known gaps

- **The retry drain cannot atomically commit a handler's external effects and its completion record.**
  After success, `InboxProcessor.ProcessBatchParallelAsync` gives deduplication and the processed mark one
  independent cancellation window of `BatchProcessingTimeout`, preserving that order. The known-duplicate
  branch likewise finalizes independently of caller or batch cancellation. A cooperative store is asked to
  stop when that window expires; a process crash or store failure can still leave completed work eligible
  for redelivery. Handlers must be idempotent. Regression coverage:
  `InboxProcessorFinalizationCancellationShould` exercises caller cancellation, an actual batch timeout with
  the host still running, known duplicates, leased and unleased stores, dedup-before-completion ordering,
  and cancellation of stalled cooperative finalization without consuming an attempt.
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
  bounded** by any lease or timeout and recurs on every pass. **Run one retry drain and exclude competing operations on each recovering entry on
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
