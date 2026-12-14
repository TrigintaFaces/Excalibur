# Architecture — Excalibur.Saga

## Which event-driven pattern this is

NONE OF THE FOUR. A saga is a PROCESS MANAGER: it CONSUMES events and ISSUES commands to coordinate a
long-running transaction across services, with compensation rather than rollback. It is a consumer and an
orchestrator of the four patterns, not an instance of one.

THE DISTINCTION THAT MATTERS TO A CONSUMER: a saga holds state, and that state is the authority for where
the process has reached. It is NOT event-sourced here -- the state is stored and updated, not folded from a
stream -- so a consumer cannot reconstruct a saga's history by replaying events, and the state machine's
transition record is what has to be read instead.


> **Guarantee contract for saga state persistence.** This document is the source of truth for *what tenant
> isolation and concurrency guarantees the saga stores provide, per provider, and how each is achieved*. It is
> a contributor + integrator reference. Keep it current: any change to a keyed read, a version-gated write, or
> a tenant predicate updates this file, verified at architectural review.

## Tenant isolation guarantee

**The guarantee is stated per provider, in one of exactly two forms. A single sentence covering both is
forbidden, because the difference is material rather than cosmetic.**

| Form | Statement | What is true |
|---|---|---|
| **Server-side** | *A tenant's read cannot **retrieve** another tenant's row.* | The tenant term is in the query the database evaluates. The row never leaves the database. |
| **Client-side** | *A tenant's read cannot **return** another tenant's row; the row is retrieved and discarded before it reaches the caller.* | The row **leaves the database and enters this process** before being rejected. That changes what is true for compliance, for memory, and for a crash dump. |

Where a server-side predicate is achievable it is **required**. Client-side discard is acceptable only where
the provider genuinely cannot express the predicate — a point read that addresses a document by identifier
cannot carry one — and there it is **a stated gap with a test**, not a design preference.

### A server-side predicate is not enough on its own — the COMPARISON must be exact

**`WHERE TenantId = @TenantId` is the predicate anyone would write, and on SQL Server it does not mean what
it reads as.** The SQL standard requires `CHAR`/`VARCHAR`/`NCHAR`/`NVARCHAR` comparison to pad the shorter
operand with spaces, so `'acme'` and `'acme   '` compare **equal**. A tenant whose identifier differs from
another's only by trailing whitespace is therefore not isolated by a predicate of that shape, however
correctly the predicate is placed server-side. Case- and accent-insensitive collations widen the same hole
further: under a `CI` collation `'acme'` matches `'ACME'`.

So the guarantee has three parts, not two, and the third is the one a reader supplies from habit and gets
wrong:

| | the question | the failure if omitted |
|---|---|---|
| 1 | is there a tenant term at all? | any tenant reads any row |
| 2 | is it evaluated **server-side**? | the row enters this process before being discarded — see the table above |
| 3 | is the comparison **exact**? | a tenant whose identifier is another's plus trailing whitespace, or differs only in case under a CI collation, reads and writes the other's rows through a predicate that looks correct |

**How part 3 is achieved.** Each relational statement that compares a tenant identifier carries two further
terms beside the equality:

```sql
WHERE TenantId = @TenantId
  AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
  AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
```

`DATALENGTH` compares the stored byte length, which padding changes and `=` ignores. The `VARBINARY`
conversion compares the bytes themselves, which makes the match independent of the column's collation — so
the predicate behaves identically on a case-insensitive database and on a binary one. Both are needed:
`DATALENGTH` alone still admits a case difference at equal length, and the binary conversion alone is
sufficient in principle but is stated with the length term so the intent survives a reader who removes one.

The terms are present on the saga store's and the timeout store's tenant comparisons — the request types
under `Excalibur.Saga.SqlServer/Requests/` and `SqlServerSagaTimeoutStore.*.cs`.

**Three things this does NOT claim**, because each would be a different guarantee:

- **It is not a reason to add a tenant term to a statement already addressed by a primary key.** A tenant
  term there selects a subset of at-most-one-row, so it cannot admit a foreign row and its only reachable
  effect is turning the correct row into zero rows. Exactness applies to the comparisons that are
  load-bearing, never as a uniform sweep.
- **It says nothing about the document stores.** A provider that addresses a document by identifier has no
  statement to carry these terms, and its isolation is the client-side form in the table above.
- **It is not verified by a conformance arm today.** The terms are present in the relational providers and
  read as correct; no arm constructs two tenants differing only by trailing whitespace and asserts that
  one cannot reach the other's saga. **Until one exists this part of the guarantee is `UNVERIFIED`** — the
  acceptance criterion for closing it is that a new relational provider which omits the terms FAILS, never
  that every statement carries them.

### Identity and match are two different questions

**A reader who conflates them concludes that two tenants can coexist at one saga identifier when they cannot.**
They are separate properties and this document states them separately:

| Question | What it decides | What it cannot do |
|---|---|---|
| **Does the IDENTITY carry the tenant?** | Which rows can *exist*. Two tenants at one saga identifier are two rows, or they are one. | Nothing, if the answer is no — no later check can manufacture a second row. |
| **Does the MATCH carry the tenant?** | Whether a statement is *willing* to touch a row it addressed. | Create a row for the second tenant. It can only ever *subtract*. |

The saga identifier is a business correlation key — an order number, a customer reference — so two tenants
legitimately run a saga at the same one. When the identity does **not** carry the tenant, both tenants address
a single row, and the match term is the only defence available: it correctly refuses the cross-tenant
overwrite, and in doing so it also refuses the second tenant a saga of its own. The isolation control
degenerates into an estate-wide uniqueness constraint on the saga identifier, and the refusal surfaces to the
second tenant as a concurrency or isolation failure on a saga it is creating for the first time.

**Both properties now hold on every shipped provider.** The identity carries the tenant, so a cross-tenant
write is unaddressable rather than merely refused; the match term is retained on top of it.

| Provider | Identity carries the tenant | Match carries the tenant | Identity as stored |
|---|---|---|---|
| SQL Server | **Yes** | Yes | `PRIMARY KEY CLUSTERED (TenantId, SagaId)` |
| PostgreSQL | **Yes** | Yes | `PRIMARY KEY (tenant_id, saga_id)` |
| Oracle | **Yes** | Yes | `PRIMARY KEY (TenantId, SagaId)` |
| MongoDB | **Yes** | Yes | `_id` = `t:{tenantId}:{sagaId}` |
| Firestore | **Yes** | Yes (ownership comparison) | document id = `t:{tenantId}:{sagaId}_{sagaType}` |
| Cosmos DB | **Yes** | Yes (ownership comparison) | `id` = `t:{tenantId}:{sagaId}`; partition key remains the saga type |
| DynamoDB | **Yes** | Yes (write condition) | `PK` = `SAGA#t:{tenantId}:{sagaId}`; `SK` remains the saga type |

The tenant segment is total: a host with no tenancy resolves the framework single-tenant default and a
genuinely untenanted saga resolves the reserved untenanted sentinel, so no identifier can be produced without
one.

**Why the match term is retained where the identity already carries the tenant.** For any row a store wrote
itself the two cannot disagree — identity and stored owner are assigned once, from the same scope, and the
owner is never re-stamped — so the term subtracts nothing. It is kept because it is the only term that still
applies to a row the store did **not** write: one at a colliding identifier whose stored owner differs is
excluded rather than matched. It is not, on its own, what makes coexistence work.

### Read direction, per provider

| Provider | Form | Mechanism | Seam |
|---|---|---|---|
| SQL Server | **Server-side** | Tenant term in the keyed read and in the `MERGE` match | `Excalibur.Saga.SqlServer/Requests/LoadSagaRequest.cs:64` |
| PostgreSQL | **Server-side** | Tenant term in the predicate | `Excalibur.Saga.Postgres/Requests/LoadSagaRequest.cs:75` |
| Oracle | **Server-side** | `MERGE … ON` includes the tenant equality, so another tenant's row cannot match | `Excalibur.Saga.Oracle/Requests/SaveSagaRequest.cs:83` |
| MongoDB | **Server-side** | The `_id` addressed by a keyed read carries the tenant, and a tenant equality filter is composed on top | `MongoDbSagaStore.cs` — `BuildDocumentId` |
| DynamoDB | **Server-side** | `GetItem` is keyed by partition/sort key, and the partition key carries the tenant, so another tenant's item cannot be addressed. The ownership comparison after the fetch is retained | `DynamoDbSagaDocument.cs` — `CreatePK` |
| Cosmos DB | **Server-side** | `ReadItem` addresses id + partition key; the id carries the tenant (the partition key remains the saga type). The ownership comparison after the fetch is retained | `CosmosDbSagaDocument.cs` — `CreateId` |
| Firestore | **Server-side** | The document id fetched carries the tenant. The ownership comparison after the snapshot returns is retained | `FirestoreSagaStore.cs` — `GetDocumentId` |

Line references are anchors for a reader auditing the claim, not a stable contract — re-locate by the
described mechanism if a line has moved.

### Write direction, stated separately

**The write direction is not implied by the read direction.** A cross-tenant *overwrite* is the case a reader
most readily assumes is covered by a read-side sentence, and it is not — so each provider's write guarantee is
stated on its own:

Read this table together with the identity/match table above. **The first column is why a cross-tenant write
cannot be addressed at all; the second is what would refuse it if one ever were.** Neither column alone is the
guarantee, and the second column on its own was, before the identity carried the tenant, also the mechanism
that denied the second tenant its own saga.

| Provider | Unaddressable, because the identity carries the tenant | Refused, if a write did reach a foreign row |
|---|---|---|
| MongoDB | The `_id` is `t:{tenantId}:{sagaId}`, so a save under one tenant cannot name another's document | The update match binds tenant + document id + version together; it matches zero documents and falls to the no-resurrect failure |
| DynamoDB | The partition key is `SAGA#t:{tenantId}:{sagaId}` | A conditional expression carrying the tenant term is evaluated **server-side** on the update path. The fresh-insert path is guarded by an attribute-not-exists condition, which rejects any pre-existing item regardless of owner |
| Firestore | The document id carries the tenant | The ownership comparison runs *inside* the Firestore transaction that performs the write, so check and write are atomic — client-side, but race-free |
| Cosmos DB | The `id` carries the tenant | The existing document is read and ownership compared before the write is issued — client-side, and resting on that comparison rather than on the engine |
| SQL Server / PostgreSQL / Oracle | The tenant is a leading column of the primary key, so a save under one tenant cannot address another's row | The tenant term is part of the matching condition **unconditionally** — never contingent on whether the caller resolved a tenant. This distinction is the whole guarantee: a term added only for a scoped caller leaves an unscoped save matching on the saga identifier alone, and a match is a *write*, so it would update another tenant's row. The match term and the persisted term are both resolved through the keyed partition, so the untenanted case binds a reserved sentinel rather than a null — a null bind matches nothing and would write the row where no scoped read looks. |

### Estate-wide operations are deliberate, not gaps

Purging across every tenant is a separate, explicitly named operation. **All four document stores implement a
genuine per-tenant scoped purge**: the tenant is a first-class field on the document/item, so the scoped purge
applies it as a real server-side equality predicate alongside the completion/age filter, exactly as MongoDB
already did. It never refuses — the tenant term (`TenantScope.TenantId`) is total, so untenanted, the
single-tenant default, and a real tenant all bind a concrete predicate value. `PurgeAllTenantsCompletedBeforeAsync`
is the separate, explicitly named all-tenants sweep: it carries no tenant term **by design** and is an
operator-level operation, reachable only by calling it directly — keep it out of tenant-reachable code paths.

## Event dedup guarantee

**Replay protection applies ONLY to a delivery that carries a message identity, and the protection it gives
is a bounded window rather than exactly-once.** Stated falsifiably, as three separate conditions:

1. **A delivery carrying a message identity** (`IMessageContext.MessageId`) is deduplicated on that
   identity. A second delivery presenting the same identity to the same saga is ignored: the handler is not
   invoked and no state is written.
2. **The remembered set is bounded at 1000 identities per saga instance and evicted FIFO.** Past that bound
   a redelivery of an evicted identity **re-executes the step**. This is a bounded window, not an
   approximation of exactly-once.
3. **A delivery carrying NO message identity is processed and NOT deduplicated.** For such a delivery the
   saga is **at-least-once** and its handlers **MUST be idempotent**. The framework does not invent an
   identity for it, does not guess one from the payload, and does not reject it.

The identity is a property of the **delivery**, not of the payload. It is neither derived from nor influenced
by the event type, the saga id, or `ISagaEvent.StepId`. Every send this framework makes stamps a message id,
so condition 1 is the normal case; condition 3 is reachable only for an inbound message from a producer that
sends no id of its own.

**What the log tells an operator, and what it does not promise the business.** The first time an event type
arrives with no identity, the coordinator emits a **Warning** naming that type, and it emits it once per type
per process. Every such delivery also increments the counter `excalibur.saga.undeduplicable_deliveries`,
tagged with the event type — so a producer that never sends an id is visible in metrics rather than only in a
log line from startup. **That visibility is for an operator; it is not a guarantee to the business.** A
duplicated saga step is silent downstream, so the contract above states which deliveries are protected and
which are not, rather than resting on someone reading the warning.

### Why the identity is not derived from the payload

It was, and the derivation lost events. The key was `{Type.FullName}:{SagaId}:{StepId}`, or
`{Type.FullName}:{SagaId}` when no step id was set. `StepId` is a nullable property on a public interface
that nothing enforces — no analyzer, no validation, no registration-time check — so **every event of one
type reaching one saga composed the same key**: the first was processed and every later one was discarded as
a duplicate and **never executed**, silently, while the log line said "skipped duplicate event".

That failure direction matters, and it is the reverse of the bounded window's. The window's failure is
**re-execution**, which an idempotent handler absorbs. A collapsed key's failure is **zero execution**, which
no consumer obligation recovers: idempotency protects a step from running twice and does nothing for a step
that was never handed its event.

### Upgrading a saga that is already running

**The remembered identities are persisted inside saga state, and the format changed.** An identity written by
the superseded scheme cannot be produced again, so an entry already in a saved saga's set can never match a
new delivery. Those entries are **left in place, untranslated and inert** — every key this scheme writes
begins with a marker (`#`) that no superseded key can begin with, because those began with a
namespace-qualified CLR type name.

The consequence, stated plainly: **a saga that was mid-flight across the upgrade may run one step a second
time** if a delivery it had already recorded is redelivered. That is the at-least-once direction, and the
standing obligation that saga steps be idempotent covers it. The alternative — honouring the old keys — would
have re-created the collapse for every upgraded saga and kept dropping events indefinitely, which nothing
covers.

**There is no migration to run, and none is supplied.** The superseded entries are not merely stale, they are
**ambiguous**: a key that two distinct events collapsed onto records that *a* delivery of that type was
processed and cannot say which, or how many were discarded behind it. Nothing can decompose it, so nothing
rewrites it. A consumer who wants to avoid the one re-execution described above drains the saga before
upgrading; a consumer who does not is at at-least-once for one delivery per in-flight saga, which handler
idempotency already covers.

**Events already dropped by the superseded scheme are a different matter, and idempotency is no help with
them.** They were never handed to a handler, so there is no execution to make idempotent — the step ran zero
times. Recovering them is a replay, and it is evidence-based because the framework holds no record of what it
discarded:

- **Do not look in the remembered set for evidence.** A collided key appears exactly once however many
  events collapsed onto it, so the set's size is not the count of deliveries a saga processed. That is the
  ambiguity above, and it is why the set cannot be used to identify what is missing.
- **The determination is against your own stream and your own saga state.** The shape to look for is a saga
  that received more than one event of a single type while that type carried no step id. Compare the events
  your stream holds for that saga against the progress its state actually records; the difference is what was
  discarded. Nothing in the framework can make that comparison for you.
- **Re-deliver the missing events on this version.** Each delivery now carries its own identity, so a replay
  of two events of one type is two events and no longer collapses — which was not true before, where a
  re-delivery would have been discarded exactly as the original was. A saga too far diverged to replay into
  is advanced by hand.

**Consumer obligation:** saga steps **MUST be idempotent**. If a saga can process more than 1000 events, or
you need dedup with no bound, or your producers do not send message ids, place the transactional inbox in
front of the saga — the saga's own set is not a substitute for it.

The framework does not ship a durable dedup backstop for saga steps, and that is deliberate rather than
unfinished: message delivery is at-least-once one level down, the transactional inbox already owns unbounded
deduplication, and a second, saga-local copy of it would promise exactly-once where nothing else does.

Coordinator-owned identity evictions emit the `excalibur.saga.dedup_evictions` counter
and the `SagaDeduplicationEntryEvicted` warning after positive state-write acknowledgement.
The only metric label is `mode` (`ordinary` or `atomic`); identities and payloads are not logged.
An ordinary write is reported before subsequent timer recovery. An atomic retry reports only
after the same immutable batch is acknowledged as committed. Refused speculative attempts and
duplicate deliveries do not count. This is best-effort process telemetry: a crash or lost write
acknowledgement can omit a real commit; it is not a durable exactly-once eviction ledger.
Direct collection mutation and deserialization are outside these coordinator diagnostics.

### Evidence (conformance)

Two arms exercise the real coordinator rather than the id set in isolation: a safety arm redelivering an event
still inside the window and asserting the step does not run again, and a liveness arm driving one saga past the
bound and asserting that a redelivery of the evicted first event **does** run again. The liveness arm is the
load-bearing one — it fails the moment the bound or the eviction policy changes without this paragraph changing
with it.

**Both of those arms hold the state in memory, so neither can observe a store that loses the set.** They
hand the coordinator the same object on every load, which is the right shape for testing the dedup
decision and the wrong shape for testing whether the decision survives persistence. A third arm covers
that half: it round-trips a derived saga state through the serializer every durable store persists
through and asserts the remembered ids come back, with a plain settable property asserted first as a
control so a broken round trip cannot be mistaken for a lost set.

**Why that arm is load-bearing rather than redundant.** The remembered ids live in a get-only collection,
which the serializer writes and then discards on read unless the property can be populated. When that
happens the set returns empty, every event looks new, and the bound stated above is not 1000 but zero —
the guarantee reads as satisfied while nothing is deduplicated anywhere durable.

A further group of arms binds the identity condition itself, each RED-proven against a mutant of the
coordinator:

- **Three deliveries agreeing on type, saga and step, differing only in message identity, all execute.** Red
  against the superseded derivation.
- **A redelivery presenting the same identity executes once.** This is the non-vacuity control: without it
  the arm above is satisfied by a coordinator that deduplicates nothing at all.
- **Identity-less deliveries all execute, record nothing, warn once per type, and increment the counter once
  per delivery.** Four deliveries across two event types are asserted to produce four executions, an empty
  remembered set, exactly two warnings, and per-type counts of three and one. Red against a coordinator that
  falls back to the derived key, against one that warns once per process, and against one that counts once
  per type.
- **A superseded-format key seeded into a saga's set does not block a new delivery, is not removed, and the
  key written alongside it carries the scheme marker.**
- **The key written contains no part of the event type name, namespace, or saga id.** This is the structural
  arm: it goes red if any payload-derived component is reintroduced, including a qualification prefix added
  for readability, which is how the collapsed key arrived the first time.

**What is NOT verified.** These arms run against an in-memory store, so they bind the coordinator's decision
and not the persistence of the new key format across each of the eight saga stores. The remembered set is a
collection of opaque strings and its round trip is already covered by the arm above, so the format change
does not alter what the stores serialize — but no arm exercises a real store across the format change, and a
real-infrastructure conformance arm per store remains owed.

## Consumer obligations

- **The document stores compose the tenant into the stored key, so upgrading to this behaviour is a
  storage-format change.** A saga document written by an earlier release is keyed on the saga identifier
  alone and is **not addressable** under the current key shape. The stores detect this and refuse rather
  than proceed — see the next obligation — but nothing rewrites those documents for you. Before upgrading a deployment
  with sagas in flight on MongoDB, Firestore, Cosmos DB or DynamoDB, drain them or re-key them — export each
  document, prefix its stored key with the tenant segment shown in the identity table above, and re-import.
  The relational stores are unaffected: their tenant column already exists and the tenant is part of the
  primary key.
- **All four document stores now REFUSE rather than restart when they find an unmigrated document, so the
  re-key procedure above is enforced and not merely documented.** Left undetected, an unaddressable document
  fails silently and in the worst available way: the store reports no saga in flight, the caller treats a
  saga that is already part-executed as new and starts it again — re-firing every compensating action and
  every external call that has already happened — while a continuation event for that saga is instead
  **dropped**, leaving its progress stranded rather than repeated. On the create path the conditional-create guard
  *succeeds*, because from the store's view nothing is there, so a second saga is written beside the
  original. Each store now probes for a legacy-shaped key at the first point it would act on the **absence**
  of a document, and throws naming the collection, container or table and the offending key. Read the
  refusal as an instruction to run the re-key procedure, not as a transient fault: it is permanent until the
  documents are migrated, and a retry cannot clear it.
- **Do not register the all-tenants purge for tenant-facing injection.**
- **Keep a completed saga for at least its redelivery horizon.** A completed saga's stored state is the only
  thing that refuses a later start event for the same saga id (`SagaCoordinator.cs`, the `Completed` check
  after load). The purge deletes that state and leaves no tombstone, so a start event delivered after the
  purge (a dead-letter replay, an outbox republish) finds no saga, creates fresh state, and runs the completed
  process again. The automatic cleanup enforces this: with `EnableAutomaticCleanup`, a `SagaRetentionPeriod`
  shorter than `CompletedSagaDedupWindow` (default 14 days) is refused at startup by `SagaOptionsValidator`
  (`SagaRetentionDedupWindowShould`). A threshold you pass to `PurgeCompletedBeforeAsync` or
  `PurgeAllTenantsCompletedBeforeAsync` yourself is not checked: it must be older than your longest
  redelivery horizon.
- A saga's tenant is bound at creation. Saving an existing saga under a different tenant is refused, not
  merged — treat that failure as an escalation, not a retry.

## Evidence (conformance)

**TWO conformance artifacts bind this contract, and a coverage claim anywhere in this file must say which
one it measures or be measured against the UNION of both.** They are
`Excalibur.Testing.Conformance/Conformance/SagaStoreConformanceTestKit.cs`, which ships to consumers, and
`tests/Shared/Tests.Shared/Conformance/Saga/SagaStoreConformanceTestBase.cs`, which is internal. Neither is
a superset of the other.

This is stated because the identical structure in another subsystem of this framework cost four
work-streams: one gap bullet dropped a three-word qualifier from a sentence that was true a few lines
above it, asserting over the contract what was only true of one kit, and work was allocated against a gap
that did not exist. **An unscoped restatement of a scoped claim is more dangerous than a stale claim,
because the correctly scoped original sits nearby and nothing about the file looks wrong.**

The gap bullets below that say *no conformance test detects it* were checked against BOTH artifacts and are
true of both — neither covers emitted-message loss, dispatch failure during a flush, or timeout retirement.
That is a measurement rather than an assumption, and it is recorded so the claims do not have to be
re-derived. They remain true only while that holds: anyone adding coverage to either artifact owes a pass
over these bullets.

Each provider carries a dedicated tenant-isolation suite with **both** arms — a safety arm proving one tenant
cannot load another's saga, and a liveness arm proving a caller still loads its **own** saga. The liveness arm
is load-bearing: a store that returned nothing to anybody would satisfy the safety arm alone.

| Provider | Suite | Gating |
|---|---|---|
| MongoDB | `MongoDbSagaStoreTenantIsolationShould` | **Non-skipped** — asserts container availability rather than skipping, so the tenant filter is evaluated by the real engine |
| Cosmos DB | `CosmosDbSagaStoreTenantIsolationShould` | Real emulator via container fixture |
| DynamoDB | `DynamoDbSagaStoreTenantIsolationShould` | Real container fixture |
| Firestore | `FirestoreSagaStoreTenantIsolationShould` | Real container fixture |
| Oracle | `OracleSagaStoreTenantIsolationShould` | Real container; also asserts another tenant cannot match or overwrite a same-id row |
| PostgreSQL | `PostgresSagaStoreTenantIsolationShould` | Real container |

**The legacy-key refusal carries its own per-provider suite**, each with the same two arms. The safety arm
seeds a document under the pre-tenant key through the raw provider client — the store can no longer write
that shape — and requires both a load and a create to refuse, naming the collection, container or table, and
requires the seeded document to be still exactly where it was afterwards. The liveness arm is what makes the
first mean anything: a probe that refused unconditionally would satisfy the safety arm on its own, so the
liveness arm seeds a correctly-keyed document and requires an absent saga to load as "not found" and a new
saga to then be creatable.

| Provider | Suite |
|---|---|
| MongoDB | `MongoDbSagaStoreLegacyKeyRefusalShould` |
| Cosmos DB | `CosmosDbSagaStoreLegacyKeyRefusalShould` |
| DynamoDB | `DynamoDbSagaStoreLegacyKeyRefusalShould` |
| Firestore | `FirestoreSagaStoreLegacyKeyRefusalShould` |

**Coexistence at a shared saga identifier is proven by its own arm**, in the shared conformance kit rather
than per provider: `TenantPartitions_MustNotOverwriteEachOthersSagaWithTheSameId`. Its order is the point.
Two tenants save a saga at the **same** identifier; the arm first asserts the second tenant reads back **its
own** state, and only then that the first tenant's state is untouched. Asserting the second half alone would
be satisfied by a store that refused every write — which is precisely the failure mode that a tenant term
without a tenant-carrying identity produces, so the liveness half is what distinguishes a working isolation
control from a denial of creation.

Version-gated concurrency — no-overwrite and no-resurrect — is enforced separately by the per-provider
concurrency conformance suites against real containers.

## Compensation guarantee

A saga is a long-running transaction with **compensation rather than rollback**, so what the framework
guarantees about undoing committed work is part of its contract rather than an implementation detail.

> **C1 — a registered undo for a committed step runs, in reverse order, and the obligation survives a
> reload.** A step that records an obligation by name is undone by the action registered under that
> name; the undos run most-recent-first; and the obligation lives in the **persisted** state, so an
> instance loaded fresh after a crash still owes it.

> **C2 — every owed undo is attempted, and an undo leaves the persisted state only when it succeeded.**
> One failing undo does not stop the others; the failures are aggregated and thrown only after all have
> been attempted. After a pass the state owes **exactly the undos that have not yet succeeded**, in their
> original order, and the coordinator saves that state **even when the pass ends in failure, before the
> failure propagates**. A redelivery, or a later event that compensates, therefore runs only what is still
> owed. **An undo is at-least-once, and undos MUST be idempotent:** an undo that succeeded is run again if
> the process stops, or the save is refused by a version conflict, before the state recording its success
> is stored. This holds on the ordinary state-only profile; the selected atomic profile does not save on a
> failed handler, so there a failed pass leaves every obligation owed and every undo is repeated.

> **C3 — the compensated counter increments once per compensation pass that had something to undo, and
> not at all for a saga that owed nothing.** It counts passes, not actions undone, so two reversed steps
> are one increment, and a pass that is retried because an undo failed is counted again.

> **C4 — declared steps run in order, and a failed step compensates the completed steps in reverse
> together with itself.** `RunStepsAsync` runs each declared step that the state does not record as
> completed, in ascending order. A step is recorded as completed only after it returns. When a step
> throws, the owed undos run through the same pass as C1 and C2, most recent step first, and the call
> returns `Compensated`. When every step returns, the call returns `Completed` and no undo runs. When a
> step throws and nothing at all is owed, its exception propagates unchanged and the step is not recorded
> as completed.
>
> **A step that throws is treated as POSSIBLY COMPLETED, so its own undo is owed.** A faulted step says
> the step's code failed; it does not say the step's external effect does not exist, and nothing in the
> framework can establish that it does not — an abandoned local socket after the server committed, and a
> throw after the step's first write, are indistinguishable here from a step that did nothing. The
> framework therefore errs toward running the undo, because an un-undone effect is unrecoverable and
> invisible, while a repeated undo is a case every undo must already tolerate (C7).
>
> **The one process entitled to say nothing happened is the one that declared the step**, and it says so
> by declaring `SagaStepFailureEffect.None` on that step. The runner then withdraws the stored record and
> owes no undo for the step. **Whether the step is retried depends on what else the saga owes:** with
> nothing owed the failure propagates, the delivery is offered again and the step runs again; if an
> earlier step owes an undo, that failure still compensates the saga, so the declaration spares this
> step's own undo without making the saga resumable. Declaring it for a step that can fail *after*
> committing loses that step's undo, which is why `SagaStepFailureEffect.Unknown` is the default.

> **C5 — no undo runs before the store records that compensation started, and once it is recorded no
> later run executes a forward step.** The first compensation pass sets `CompensationStarted` and
> **saves the state before its first undo runs**: the flag, the completed steps and every obligation,
> all still owed. If that save is refused, by a version conflict for instance, the refusal propagates
> and no undo has run. The flag is never cleared. A later `RunStepsAsync`, in this process or any other
> that loads the stored state, only continues the undos still owed, whatever ended the first pass: a
> failed undo, a handler that threw or declined after the pass, a cancellation, or a process that
> stopped. What is not stored until the handler's own save is which undos have since **succeeded**, so a
> pass that is cut short repeats them, in reverse order again because the order is derived from the
> stored state every time.

> **C7 — a declared step is recorded as starting before it runs, and a step left in that state is
> compensated, never run again.** Before `RunStepsAsync` executes a step it sets `DeclaredStepStarted`
> to the step's name and **saves the state**; that save also stores the completion of the step before
> it. A run that ends with the step in flight, because its process stopped or its token was cancelled,
> leaves that record in the store. The next run does not know whether the step did its work, so it
> treats the step as possibly completed: it records the step's undo as owed with the others, runs the
> undos in reverse order (C5 applies), and returns `Compensated`. **An undo therefore also runs for a
> step whose work never happened, and must tolerate that.** A handler whose steps all succeed makes
> exactly one save per step more than a handler that runs none.
>
> **When that step declares no undo and nothing else is owed, there is nothing to compensate and nothing
> safe to re-run.** The saga stops at that step: the runner records the step's name in the persisted
> `UnresumableStep`, increments `dispatch.saga.unresumable_total`, logs at `Error`, and returns
> `SagaStepsOutcome.Unresumable`. Every later run finds that record and returns `Unresumable` without
> executing a forward step or an undo.
>
> **`Unresumable` is a distinct outcome and a distinct stored field on purpose, and it is not a success.**
> Recording this case in `CompensationStarted` would assert that a compensation pass began when none did,
> leaving nothing — outcome, state, counter or log — able to tell a saga that *refused to act* from one
> that compensated cleanly. **`MarkCompleted` and `MarkCompletedAsync` refuse a saga in this state** with an
> `InvalidOperationException`: a completed saga is never loaded again, so completing one here would retire
> an outstanding obligation in silence. Ask `CanMarkCompleted` rather than catching that exception, which
> cannot be told apart from any other invalid operation.

> **C10 — completion is refused while a compensation pass has left an obligation it did not discharge,
> and the question asked is whether anything is OWED rather than how the saga was authored.** A pass
> records what it is about to attempt in the persisted `UndischargedCompensations` before its first
> action and removes each entry as that entry's action succeeds, so what the state owes is readable from
> the stored row at every moment, including while a pass is running. `MarkCompleted`,
> `MarkCompletedAsync` and `CanMarkCompleted` read that set: a non-empty one refuses completion with an
> `InvalidOperationException`.
>
> **This holds identically for both ways of authoring a saga, and that is the point.** A saga driven
> through declared steps and one driven through `RegisterCompensation` and `CompensateAsync` reach the
> same state by the same route — a pass ran and an undo threw — so the refusal cannot key on the
> authoring style. **It also admits the case a lifetime latch would refuse forever:** a saga whose pass
> SUCCEEDED, which then takes an alternative route on a later event and records a fresh undo for work
> that committed, owes nothing undischarged and completes normally. The obligations it carries are
> available undos, not undischarged ones.
>
> **Because the record is persisted rather than held in memory, it survives the process.** The delivery
> that attempts completion is routinely not the one whose pass failed, and an outcome held only on the
> instance that ran the pass is gone by then.
>
> **A row that carries no record of any pass's outcome is read CONSERVATIVELY.** Every store persists the
> whole state as one serialized value, so a row written before that record existed deserializes with none
> — and an absent record and an empty one are the same count. Reading absent as empty would assert that a
> pass discharged every obligation when it may have failed all of them, so instead the most conservative
> reading available from the rest of the row is used: a latched compensation start with obligations still
> listed refuses completion. **Known gap, stated as a consumer obligation:** that reading refuses a saga
> whose pass in fact succeeded and which then recorded an available undo, if its row predates the record
> — a state reachable only by upgrading with such a saga in flight. Such a saga is refused completion
> until its remaining obligations are discharged or a pass records an outcome for it. The trade is
> deliberate: refusing a saga whose pass succeeded is recoverable, and retiring committed work whose undo
> never runs is not.
>
> **Enforcement is at the call that decides to complete, not at the write that persists it.** A handler
> that marks the saga completed and then records a fresh obligation before returning is not refused, and
> a store write that sets completion does not re-evaluate this. Treat `CanMarkCompleted` as the question
> to ask and complete the saga as the last thing a handler does.

> **C8 — the coordinator DECLINES a delivery to a stopped saga, so an outcome a handler ignores cannot
> hide it.** A new outcome cannot be made safe by relying on consumers to notice it: a `switch` written
> before `Unresumable` existed falls through to its default, which is the expected consequence of widening
> the set and not a consumer's mistake. So the coordinator checks the loaded state before any handler
> runs: a saga naming an `UnresumableStep` whose effect nobody has established has its delivery
> **declined**, not handled — nothing is recorded, nothing is saved, the event stays deliverable, and the
> saga middleware reports the dispatch unsuccessful so the consumer's own retry policy carries it to their
> dead-letter path. That is loud and bounded; a handler reporting the event handled would retire the
> message identity and leave the saga stuck invisibly.
>
> **And the counter is paired with a gauge, because one reports an event and the other a condition.**
> `dispatch.saga.unresumable_total` increments once, when a saga first stops, so from the next delivery a
> stuck saga is indistinguishable from a healthy one. `dispatch.saga.stopped` is a gauge of sagas this
> process has seen stop and not seen released, and is still true tomorrow. It is per-process and resets
> with the process: a deployment-wide count needs a store query, which no meter can answer.

> **C9 — only an operator releases a stopped saga, and the release is recorded with the saga.**
> `RecordStepEffectEstablished(stepName, establishedBy)` records that somebody established what the
> stopped step actually did outside the saga — which nothing inside the framework can find out — and
> writes `UnresumableStepEffectEstablishedBy` and `...At` to the **persisted state**, not merely a log,
> because an override of a guard protecting external effects is what an auditor asks about afterwards and
> logs rotate. `UnresumableStep` is deliberately **not** cleared: which step the saga stopped at is part
> of that record. Naming the step is a precondition rather than a formality — it is what keeps the
> operation from being used as a blind reset by a caller who established nothing.
>
> **It grants completion, not resumption.** The steps after the one the saga stopped at never ran, and
> nothing here may decide to skip them, so `RunStepsAsync` still runs no forward step and still returns
> `Unresumable`. What changes is that the coordinator stops declining and `MarkCompleted` is permitted, so
> a saga whose business process was finished by hand can leave the store instead of being answered
> forever. Arranging any remaining work is the operator's.

> **Where C5 and C7 hold.** Both saves are made through the saga coordinator on the ordinary state-only
> profile, and by the internal saga manager. Under the atomic profile `RunStepsAsync` throws
> `NotSupportedException`: that profile commits once per delivery, with the messages the delivery
> prepared, and has no save to make while a handler runs. `CompensateAsync` called directly under the
> atomic profile is unchanged: a failed handler stores nothing there, so every undo is repeated. A saga
> constructed and driven directly, with no coordinator, makes no save of its own; whoever drives it
> owns every save.

> **C6 — a step's undo is declared one way.** A step whose undo is declared by `[SagaCompensation]` or
> through `DeclareSteps` cannot also have one registered with `RegisterCompensation`. A constant step
> name is refused at compile time (diagnostic `SAGA006`); any other is refused with an
> `InvalidOperationException` the first time the saga's steps or compensations are used.

**There are two ways to declare an undo and one engine that runs it.** An undo must run LATER — when
some different message fails — so it cannot be a delegate captured on the failing message's handler.
`RegisterCompensation` registers it by name in the saga's constructor, which runs fresh on every load.
`[SagaStep]` and `[SagaCompensation]` declare the same thing on the methods themselves: the source
generator reads the attributes at compile time and emits a `DeclareSteps` override that hands each
method to the saga as a delegate, and those delegates are placed in the same lookup the registered ones
use. Either way **nothing is serialized and nothing is resolved by reflection**: that is what keeps
compensation working under trimming and Native AOT. The knowledge that a step actually ran lives in the
persisted state; the knowledge of how to reverse it lives in code.

### How it is achieved (the seam)

| Step | Where |
|---|---|
| Register an undo under a step name | `SagaBase.RegisterCompensation` (`Orchestration/SagaBase.cs:337`) |
| Record that the step committed and the undo is owed | `SagaBase.RecordPendingCompensation` (`:364`), persisted via `SagaState` |
| Take the owed set and run the undos in reverse | `SagaBase.CompensateAsync` (`:421`) |
| Record that a step is starting, and store it before the step runs | `SagaBase.RunStepsAsync` (`Orchestration/SagaBase.DeclaredSteps.cs:162`), persisted via `SagaState.DeclaredStepStarted` |
| Compensate a step an earlier run left recorded as starting | `SagaBase.RunStepsAsync` (`Orchestration/SagaBase.DeclaredSteps.cs:129`) |
| Refuse declared steps under the atomic profile | `SagaBase.RunStepsAsync` (`Orchestration/SagaBase.DeclaredSteps.cs:108`) |
| The same mid-handler save for the saga manager | `SagaManager.HandleEventAsync` (`Orchestration/SagaManager.cs:92`) |
| Record that compensation has started, and store it before the first undo | `SagaBase.CompensateAsync` (`:447`), through the save the coordinator supplies at `Orchestration/SagaCoordinator.cs:448` |
| Save a failed pass under no cancellation, so an undo that succeeded leaves the stored state | `SagaCoordinator.HandleEventInternalAsync` (`Orchestration/SagaCoordinator.cs:555`) |
| Emit the step and undo delegates from the attributes | `SagaMetadataGenerator.GenerateStepDeclarations` (`Excalibur.Dispatch.SourceGenerators/Saga/SagaMetadataGenerator.cs:324`) |
| Read the declarations once and put declared undos in the registered lookup | `SagaBase.EnsureStepsDeclared` (`Orchestration/SagaBase.DeclaredSteps.cs:245`) |
| Run the steps not yet completed; refuse a forward step once compensation started | `SagaBase.RunStepsAsync` (`Orchestration/SagaBase.DeclaredSteps.cs:93`, the refusal at `:119`) |
| Refuse a step declared both ways | compile time `SagaMetadataGenerator.cs:393`; run time `SagaBase.DeclaredSteps.cs:265` and `SagaBase.cs:344` |

### Evidence (conformance)

Unit arms in `SagaCompensationShould`, each with the mutation that reddens it:

- reverse order — `UndoEveryCommittedStepInReverseOrder_WhenALaterStepFails`
- nothing owed, nothing undone — `UndoNothing_WhenNoStepRecordedAnObligation`
- durability of the obligation — `SurviveAPersistAndReload_SoAFreshInstanceStillOwesTheUndo`
- an owed step with no registered action fails LOUDLY rather than silently skipping —
  `Throw_WhenAnOwedStepHasNoRegisteredAction`
- C2, every undo attempted, and only the failed one still owed — `AttemptEveryUndoAndAggregate_WhenOneOfThemFails`
- C2, the persisted state, read back through the registered saga store by `SagaCompensationPersistenceShould`:
  `PersistOnlyTheFailedUndo_BeforeTheFailurePropagates` (the failure escapes, the stored state owes only
  the failed undo, and the redelivery does not repeat the one that succeeded) and
  `KeepTheFailedUndoOwed_WhenTheHandlerCatchesTheFailure` (a handler that swallows the aggregate does not
  thereby discharge the undo). Their liveness partner is `OweNothing_OnceEveryUndoHasSucceeded`, without
  which a pass that never discharged anything would satisfy both. These arms run against the in-memory
  saga store; no arm exercises the failure-path save against a durable provider or under the atomic
  profile, so C2 is **UNVERIFIED** there.
- C3, both directions — `IncrementTheCompensatedCounter_WhenUndosActuallyRun` and
  `LeaveTheCompensatedCounterUntouched_WhenNoStepOwedAnUndo`
- C4, in `SagaDeclaredStepsShould`: `CompensateCompletedStepsInReverse_WhenTheThirdStepFails` (run the
  owed undos oldest first and it goes red), `LetTheStepFailurePropagate_WhenNoCompensationIsOwed`, and
  `TreatAStepThatOutlivesItsTimeoutAsFailed_AndCompensate`. The liveness partners are
  `RunNoCompensation_WhenEveryStepSucceeds` and `NotRunACompletedStepAgain_OnALaterRun`: a runner that
  executed nothing would satisfy every "does not run" arm.
- C4, a thrown step treated as possibly completed, **both sides of the declaration**:
  `CompensateAStepThatThrewPartWayThroughItsOwnWork` and, through the coordinator and the in-memory
  store, `CompensateAFailedStepOnTheSameDelivery_WhenNothingDeclaresTheThrowEffectFree` — drop the
  thrown step's own obligation and both go red. The opt-out side is
  `NeverCompensateAStepWhoseAuthorDeclaredThatAThrowLeavesNothingBehind`,
  `RetryAFailedFirstStep_WhenItsAuthorDeclaredThatAThrowLeavesNothingBehind` and
  `TryAFailedStepAgainOnRedelivery_WhenItsAuthorDeclaredTheThrowLeavesNothingBehind` — ignore the
  declaration and those three go red while the first two stay green. The declaration reaching the
  generated step is bound by `CarryTheDeclaredFailureEffectIntoTheGeneratedStep` in
  `SagaStepDeclarationGenerationShould`.
- C5, in `SagaDeclaredStepsShould`, every later run being a new instance over state that went through the
  serializer: `ResumeOnlyTheUndoStillOwed_AndRunNoForwardStep_AfterAPassThatFailed` (stop recording that
  compensation started and the failed step runs again),
  `RepeatTheUndosInReverseOrder_WhenTheProcessStoppedBeforeTheirSuccessWasStored`,
  `RunTheUndosInReverseOrderOnEachHost_WhenTwoHostsResumeTheSameStoredState`,
  `KeepEveryUnfinishedUndoOwed_WhenCancelledDuringCompensation`, and through the coordinator and the
  in-memory store `StoreWhatCompleted_ThroughTheCoordinator_AndResumeFromTheStore`.
- C5, the save before the first undo, through the coordinator and the in-memory store:
  `StoreThatCompensationStarted_BeforeTheFirstUndoRuns` reads the store from inside the first undo
  (remove the save and it goes red), and
  `RunNoForwardStepOnRedelivery_WhenTheHandlerFailedAfterEveryUndoSucceeded` redelivers after a handler
  that threw once its undos had all succeeded. `StoreTheUndoThatSucceeded_WhenTheHandlerIsCancelledDuringALaterUndo`
  binds the save of a cancelled pass (issue it under the handler's token and it goes red). The liveness
  partner is `SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation_WhenEveryStepSucceeds`. The same
  redelivery arm runs through the saga manager as `RunNoForwardStepOnRedelivery_ThroughTheSagaManager`.
- C7, through the coordinator and the in-memory store, in `SagaDeclaredStepsShould`:
  `StoreThatAStepIsStarting_BeforeTheStepRuns` reads the store from inside each step;
  `CompensateAStepWhoseRunStoppedBeforeAnyLaterSave` abandons a run inside step two, once after the
  step's effect and once before it, and delivers again (remove the save before the step and both go
  red); `ApplyTimersRequestedByTwoSteps_AcrossTheSavesBetweenThem` requests a timer in each step; and
  `RefuseDeclaredSteps_UnderTheAtomicProfile` binds the refusal, on a saga handed an atomic emission
  preparer directly and not through a registered atomic store.
- C7, the nothing-owed path, in `SagaDeclaredStepsShould`:
  `ReportUnresumable_WhenTheStepLeftInFlightOwesNothingThatCouldBeUndone` (restore the old
  `CompensationStarted` latch and it goes red, because the saga then reports a compensation that never
  ran), `ReportUnresumableOnEveryLaterDelivery_WithoutRunningAnything`, and the counter in both
  directions — `IncrementTheUnresumableCounter_WhenTheSagaStopsAtAStepItCannotResumeOrUndo` and its
  over-count partner `LeaveTheUnresumableCounterUntouched_OnALaterDeliveryToAnAlreadyStoppedSaga`.
- The completion refusal, in `SagaDeclaredStepsShould`:
  `RefuseToMarkCompleted_WhenTheSagaStoppedAtAnUnresumableStep` and
  `RefuseToMarkCompleted_WhileACompensatingActionIsStillOwed`, with the liveness partner
  `MarkCompleted_WhenNothingIsOwedAndNoStepIsUnresumable` — without it, a guard that refused every saga
  would satisfy both safety arms. In `SagaCompensationShould`,
  `RefuseCompletionFromInsideACompensationPass_WhereTheStateDoesNotYetSayWhatIsOwed` binds the one case
  the state-reading clauses are blind to, because a pass holds the obligation log in a local.
- C10, both directions, in `SagaDeclaredStepsShould`. The refusal reads what a pass left owed and is
  independent of how the saga was authored, so the pair that binds it is one arm for the state it must
  REFUSE and one for the state it must ADMIT:
  `RefuseToMarkCompleted_WhenADirectApiSagasCompensationPassLeftAnUndoOwed` and
  `LetADirectApiSagaCompleteAfterAPass_WhenItTookAnAlternativeRouteAndCommittedNewWork`, with
  `StillRefuseCompletionOfADeclaredStepsSagaInItsUndoPhase` binding the same property for a saga that
  declares steps. Stop the pass recording what it owes and the admitting arm goes red, because the
  refusal then falls back to a latched start that is never cleared and the saga can never finish. Remove
  the discharge of a successful undo and the same arm goes red, along with every arm whose saga
  compensated cleanly.
- C10 across the process boundary:
  `RefuseToMarkCompleted_WhenAReloadedDirectApiSagaCarriesAFailedPassesObligation` runs a pass that
  fails, puts the state through the serializer, and attempts completion on a fresh instance — the case an
  outcome held in memory answers in the process that failed and nowhere else.
- C10's conservative reading of a row carrying no outcome, both directions:
  `RefuseToMarkCompleted_WhenARowStoredBeforeTheOwedSetExistedStillListsObligations` against
  `LetASagaCompleteWhenARowStoredBeforeTheOwedSetExistedOwesNothing` and
  `LetASagaCompleteWhenARowStoredBeforeTheOwedSetExistedNeverCompensated`. Read an absent record as an
  empty one and the first goes red, together with
  `RefuseToMarkCompleted_WhenADeclaredStepsSagaOwesAnObligationFromAnEarlierEvent`. The fixture builds the
  stored value by hand rather than round-tripping one, because current code always writes a value for
  that record and so cannot produce the row being modelled — a round trip is the one test shape
  structurally blind to this.
- That an absent record stays distinguishable from an empty one through the serializer every durable
  store persists through, in `AnAbsentOwedSetIsDistinguishableFromAnEmptyOneShould`. Initialize the
  backing field to an empty collection — the shape this state's non-nullable collections use — and
  `ReadAnAbsentCollectionBackAsNullRatherThanEmpty` goes red, because an absent value never invokes the
  initializer and the field's own default survives.
- C8, in `SagaDeclaredStepsShould`, through the coordinator and the in-memory store:
  `DeclineTheDeliveryInTheCoordinator_WhenTheSagaIsStoppedAtAnUnresumableStep` asserts that no handler
  runs and **the message identity is not retired** — retiring it is what makes a stuck saga permanent and
  invisible. Its liveness partner `HandTheDeliveryToTheHandler_OnceTheStopHasBeenReleased` asserts the
  identity IS retired afterwards, so a coordinator that declined everything would not satisfy both.
- C9, in `SagaDeclaredStepsShould`:
  `LetTheSagaBeCompleted_OnceAnOperatorHasEstablishedWhatTheStoppedStepDid` (clear `UnresumableStep`
  instead of recording the establishment durably and it goes red),
  `RefuseToEstablishAStepTheSagaDidNotStopAt`, and
  `RefuseToEstablishAnythingOnASagaThatHasNotStopped`.
- The compensation-failure seam, in `SagaCompensationShould`:
  `ReportEachFailedUndoToTheHandler_WithItsStepNameAndCause` and
  `StillReportTheUndoFailure_WhenTheHandlerHookItselfThrows`.
- C7 against real stores, through the saga coordinator, each host a separate service provider:
  `SqlServerSagaDeclaredStepsCrashResumeShould` and `PostgresSagaDeclaredStepsCrashResumeShould` run
  `CompensateAStepThatRanAndWasNeverRecorded_AfterARestart` for a run that stopped after the step's
  effect and for one that stopped before it, and
  `SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation`, which asserts the stored version is the number
  of steps plus one.
- C5 against real stores, each host a separate service provider with only the database row in common:
  `SqlServerSagaDeclaredStepsCrashResumeShould` and `PostgresSagaDeclaredStepsCrashResumeShould` run
  `ResumeOnlyTheUndoStillOwed_OnASecondHost`, `RefuseTheSecondHostsSave_WhenTwoHostsResumeOneSaga`,
  `UndoInReverseOrder_OnASecondHost_FromTheOrderTheStoreHolds` (the only one of these that goes red when
  the undos run oldest first) and the liveness partner
  `StoreEveryCompletedStep_AndOweNoRun_WhenAllStepsSucceed`. These arms save the
  state themselves where the coordinator would; the coordinator's own save on a failed pass is exercised
  only against the in-memory store. C4 and C5 are **UNVERIFIED** on the other five providers and under
  the atomic profile.
- C6 — compile time: `SagaStepDeclarationGenerationShould.RefuseAStepCompensatedByAttributeAndAlsoByRegisterCompensation`,
  with `AllowRegisterCompensationForAStepWithNoDeclaredCompensation` as its liveness partner; run time:
  `SagaDeclaredStepsShould.RefuseAStepWhoseCompensationIsDeclaredAndAlsoRegistered` and
  `RefuseRegisteringACompensationForADeclaredStep_AfterTheStepsWereRead`, with
  `RunARegisteredCompensationForAnUndeclaredStepOnTheSameEngine` as the partner.
- The generated code itself: `SagaStepDeclarationGenerationShould.EmitADeclareStepsOverrideThatBindsEachMethodAsADelegate`
  pins the emitted text and `EmitCodeThatCompiles` compiles it. `tests/harnesses/SagaCompensationAotProbe`
  publishes a saga declared by attribute only as a Native AOT executable. It dispatches the starting
  message through the dispatcher, so the saga is activated and driven by the saga coordinator over a
  saga store that keeps source-generated JSON: three steps complete in four saves, and a failed third
  step undoes step two then step one. The publish reports no diagnostic against a framework type; it
  does warn at the application's call to `AddSaga<TSaga, TSagaState>` and on its `ISagaStore.SaveAsync`
  implementation, which are annotated as requiring dynamic code.

### Consumer obligations

- **Register the undo under the same name you pass when recording the obligation.** A mismatch is not
  silently ignored: compensation throws, naming the step, because work that committed with no reachable
  undo is the condition this mechanism exists to prevent.
- **Register in the constructor, not inside a handler.** A registration made only on the path that
  commits the step is absent from the instance that loads later and has to reverse it.
- **Make every compensating action idempotent.** C2 is at-least-once: an undo that already succeeded can
  run again after a crash or a refused save. An undo that is not idempotent refunds twice.
- **Write every undo so that it tolerates a step whose work never happened.** C7 compensates a step
  that was recorded as starting and never confirmed, and such a step may have stopped before it did
  anything. An undo that fails when there is nothing to undo stays owed forever.
- **Make every declared step idempotent too.** A step that threw with nothing owed is tried again on
  redelivery, and it may have done part of its work before it threw.
- **Declare each undo one way** (C6), and declare the saga class `partial` when using the attributes: a
  class the generator cannot extend is refused at compile time (`SAGA002`) instead of compiling into a
  saga whose declarations do nothing.
- **Honor the cancellation token in a step that declares a timeout.** The limit cancels the token; a
  step that ignores it is not interrupted and is not treated as failed.
- **Let the aggregate propagate, or compensate again later.** The failed undos stay owed in the saved
  state. If the failure propagates, the redelivery of the same message retries them. If the handler
  catches it and reports the event handled, nothing redelivers: the undos stay owed until a later handler
  calls `CompensateAsync` again.

## Limitations

- **There is no save between undos.** The state is stored before each step (C7), when compensation
  starts (C5) and when the handler ends. A process that stops during compensation repeats the undos of
  that pass.
- **A step that declares `SagaStepFailureEffect.None` and then fails after committing loses its undo.**
  The declaration is the consumer's assertion that a throw from that step leaves nothing behind, and the
  framework has no way to check it. Nothing undoes work committed by a step declared that way. The
  default, `Unknown`, has no such hole: the undo runs (C4).
- **A step that is still running in ANOTHER HOST cannot be told apart from one whose process stopped.**
  Two hosts that load the same version are safe: each stores that a step is starting under the version it
  loaded, so the second is refused before its step runs. But a delivery that arrives while another host
  is still inside a step loads a state that records the step as starting, and compensates it (C7). The
  slow host's next save is then refused, and **work its step commits after the undo ran is not undone**.
  Nothing here holds a lease or fencing token on the saga row.
  **This is not recovered by handler idempotency**, which covers re-execution; the failure here is an
  effect that is never undone, and no consumer obligation recovers one. Keep the transport's redelivery
  delay longer than the longest step, and bound steps with `TimeoutSeconds`. Closing it needs a fence the
  step's own external calls carry, which is not available for a resource the consumer does not own.
  **Documented UNVERIFIED: no conformance arm detects this interleaving.**
- **Each declared step costs one store round trip.** Measured once through the coordinator on the
  test containers, forty sagas of three steps against forty that run none: about 7.5 ms per step on
  SQL Server and about 1.3 ms per step on PostgreSQL. One sequential run on one machine, not a
  benchmark; `SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation` prints the figures and asserts
  only the number of saves.
- **Declared steps do not run under the atomic profile**, and the refusal is exercised only on a saga
  handed an atomic emission preparer directly, not through a registered atomic store.
- **`RunStepsAsync` compensates everything the state owes**, not only its own steps: an obligation
  recorded with `RecordPendingCompensation` on an earlier event is undone in the same pass when a
  declared step fails.
- **Declared steps take no arguments and return nothing.** A step or compensation method is
  `Task Method(CancellationToken)`; what it needs it reads from the saga state. Any other signature is
  refused at compile time (`SAGA005`).
- **Compensating actions have no time limit of their own.** A step's `TimeoutSeconds` bounds the step,
  not its undo; an undo runs under the handler's cancellation token only.
- **No formal model covers compensation.** The saga model under `spec/tla` covers timer-recovery
  pruning within one state incarnation and nothing about steps or undos, so C4 to C6 rest on the arms
  above and on no model check.
- **Lifecycle metrics are best-effort observations.** `dispatch.saga.compensated_total` increments (C3
  above). `dispatch.saga.handler_duration` measures each invoked handler, including exceptions and
  declined outcomes, in the manager and ordinary/runtime/generated atomic coordinator paths. It excludes
  persistence, retry delays, and deliveries skipped before invoking a handler. Timeout handlers use the
  same boundary. Recording is best effort: listener failures cannot replace the handler outcome, and
  no timing sample is collected when the instrument is disabled at invocation. Started and completed
  count acknowledged state transitions in the manager and coordinator; ordinary recording
  occurs before subsequent timer recovery, so its failure does not erase an acknowledged transition.
  Atomic recording accepts only an acknowledged original batch and counts it once within its pending
  attempt, including reconciliation from an unknown result. A competing delivery receipt is not a
  successful transition by this attempt. Lifetime duration uses persisted `StartedAt` and `CompletedAt`
  from the injected `TimeProvider`, measured at acknowledged completion. It includes time between
  deliveries and across reloads; it is wall-clock elapsed time, not cumulative handler time or exact
  database commit latency. Missing start times and negative intervals produce no duration sample.
  Failed counts dispatches that exit their retry policy unsuccessfully, including failures after state
  commit; it does not assert a persisted terminal failed saga. Recovered retries and caller cancellation
  do not increment it. Do not treat lifecycle metrics as complete population counts or alert on their
  absence. A crash between commit and recording can lose a measurement. Handler timing does not
  certify NativeAOT compatibility of the selected SQL client. Managed typed SQL execution and
  generated state serialization have separate verification from native publishing.
- **The legacy-key refusal refuses; it does not migrate.** Which tenant owns an existing untenanted document
  is a question about the deployment rather than about the data, so no store can decide it. Nothing is
  modified: the refusal converts a silent restart into a loud failure while the saga state and its
  correlation are still intact, and the re-key procedure under *Consumer obligations* remains manual.
- **The refusal fires at the first decision that turns on absence, not at startup.** A store that has not
  yet been asked for a saga it cannot find has not probed, so a process can start cleanly against an
  unmigrated collection. This is deliberate — probing at initialisation would cost a query on every process
  start, on every serverless cold start, forever, to detect a condition that can only hold across a one-time
  upgrade — and it costs nothing in coverage: a legacy document is by definition absent from the store's
  point of view, so the load that would restart the saga is exactly the call that triggers the probe.
- **On DynamoDB the check reads a single scan page.** The tenant appears only in the partition key and
  DynamoDB offers no ordered access across partitions, so the check is a filtered scan rather than an index
  range read, bounded to one page so a large correctly-keyed table does not pay for a full scan. A table
  upgraded in place carries the old shape on every saga item, so the first page cannot miss it; a table that
  holds both shapes and whose legacy items all fall beyond the first page — which takes a partial rollback
  to produce — is not detected.
- **On the document stores, confinement is now a property of the key rather than of a predicate.** A point
  read cannot carry a tenant predicate on Cosmos DB, Firestore or DynamoDB, which is why the tenant was moved
  into the identifier the read addresses: another tenant's document is not filtered out after arriving, it is
  never named. The ownership comparison after the fetch is retained as a check on documents these stores did
  not write, not as the confinement mechanism.
- **Coexistence is proven, not merely permitted.** The conformance arm that covers this asserts the liveness
  half first — the second tenant must save and read back **its own** saga at the shared identifier — before
  it asserts that the first tenant's state is untouched. A store that refused every write would satisfy the
  overwrite assertion alone, which is exactly the failure this ordering exists to catch.
- **The cross-tenant overwrite guarantee is engine-enforced on some stores and code-enforced on others.** The
  table above says which. On the code-enforced stores the guarantee depends on a comparison in this
  repository, so treat any refactor of a saga write path as touching a security boundary.
- **A populated tenant identifier is not proof of enforcement.** It records the owner; it does not describe
  which of the two forms the store implements.

## Message dispatch guarantee

### Selected primary SQL atomic profile

The explicitly selected primary SQL durable-transition profile provides **at-least-once command
emission; duplicates possible on recovery; command handlers MUST be idempotent**. Commands and events
are prepared before the transaction, then their original encoded payloads and identities are written
to the selected SQL outbox in the **same transaction and commit** as saga state and processed-delivery
evidence. A failure before commit rolls back both state and effects. After commit, the existing outbox
publisher can independently discover and deliver the original commands even if the coordinator fails
before dispatch; repeating the original delivery does not invoke the handler or mint another batch.
Outbox delivery and downstream business processing are separate outcomes; this is not exactly-once
delivery or a promise that broker acceptance means the consumer has completed its work.

Select durable transitions explicitly with source-generated state/payload metadata and the matching
SQL saga, outbox-preparation and, when configured, timeout participants. Apply the complete supported
schema before starting writers. The primary SQL profile requires an owned connection-string saga
registration and its supported table binding; a borrowed connection factory, an unsupported participant
or a different selected logical backend must not silently fall back to a state-only commit. See the
SQL provider README and `samples/04-reliability/PrimarySqlAtomicSaga` for the concrete composition.

Configured schedule/cancel mutations and completion's cancel-all participate in that transaction.
A profile without a configured timeout store or timer effects needs no fabricated timer participant.
Retained original timeout authority, rather than payload presence, gates receiver admission: queue
retirement can remove a payload before the receiver runs, and public cancellation still revokes that
queued authority. The profile preserves consumer routing and partition/group/sequence metadata;
private intent ordinals do not promise FIFO or a global delivery head. Retained commit evidence also
survives ordinary outbox payload cleanup; its identity/history must not be independently discarded
while the original delivery can recur.

**Enforcing real-SQL controls.**
`SqlServerSagaCommandOutboxRecoveryShould.PreserveCommittedCommandsAcrossPostCommitFaultAndSameDelivery`
injects a fault after independently confirmed commit, verifies both original commands remain
claimable, and subsequently delivers them with the actual outbox publisher, with no repeated handler,
replacement rows or work on the next drain.
`RollBackRealStateReceiptTimerAndBothCommandsThenAllowHealthyTransition` injects a controlled failure
on the second real outbox insertion, requires state and every provisional effect to roll back, then
proves healthy retry and actual delivery. `KeepHealthyCommandEmissionAndCompletionOnRealSqlState`
retains the ordinary no-crash liveness control; additional profile controls exercise mixed
commands/events/timers, backend mismatch, no-timeout completion and queued public cancellation.
These are primary SQL guarantees, not all-provider, NativeAOT, database-restore or every-crash
certification. Other profiles retain the limitations below.

### Ordinary state-only profile

Commands and events emitted by a saga step are dispatched **after** the saga state is committed, and
are **not** part of that commit. The saga buffers them in memory; the coordinator saves the state and
then flushes the buffer.

A process failure between those two steps loses those messages permanently. The commit records the
triggering event as processed, so redelivery is skipped by the deduplication check and the messages
are never re-emitted. This is **at-most-once relative to the state commit**, a known residual of
the ordinary state-only profile. The selected atomic profile above does not upgrade this path.

**A failure DURING the flush needs no process failure at all, and it is still a loss — but it is no
longer SILENT.** The flush calls the dispatcher per buffered message. A dispatch can fail by RETURNING an
unsuccessful result rather than by throwing — the timeout middleware with throw-on-timeout disabled, and
a tripped rate limiter, both do exactly that. That result used to be **discarded**, so such a failure was
neither retried, recorded, logged nor counted, and a lost saga message was indistinguishable from a
delivered one at every log level.

It is now reported. Each unsuccessful dispatch is logged at **Warning** under event id
`SagaEmittedMessageNotDispatched` with the saga identifier, the message type, and the dispatcher's own
error text (`SagaBase.cs`, inside the flush). The loop still does **not** stop, and the message is still
**not** retried: both are deliberate. The state is already committed and the triggering event is already
marked processed, so the redelivery that raising would provoke is the one the deduplication check
refuses — raising would surface an error for durably committed work without recovering anything, while
abandoning the remaining messages.

**So the loss is unchanged and only its DETECTABILITY improved. Do not read the log entry as a
guarantee.** An arbitrary subset of a step's messages can still be lost while the saga durably records
the step as complete; what changed is that each loss now names itself. Recovery is still **UNVERIFIED**:
no conformance test detects the loss, and nothing re-emits the message.

**Evidence for the reporting half only.** `SagaBaseShould.ReportAnEmittedMessageTheDispatcherCouldNotDeliver`
RED-detects the discard, and its liveness partner
`SagaBaseShould.StaySilentWhenAnEmittedMessageWasDelivered` pins that a delivered message is not reported
— without which a flush that cried wolf on every dispatch would satisfy the first arm.

**A dispatch that THROWS is a separate case and is deliberately left alone.** It aborts the loop, so the
remaining messages are never attempted, and the exception reaches the host. That is loud and recoverable
by the host's own error handling, which is a materially different situation from a result quietly
discarded; the discriminator applied here is silence, not severity.

*Superseded, quoted so a reader who absorbed it recognises it: "A failure part-way through the flush has
the same shape on a smaller scale. Messages already dispatched stay dispatched, the remainder do not, and
nothing retries them." That described a flush that STOPS at the first failure, leaving a prefix and a
remainder. The flush does not stop, so there is no remainder, and a reader reasoning about a
dispatched-prefix/undispatched-suffix split was reasoning about a shape this code does not have.*

**The timer intents sit on the SAME side of the commit as the messages, and the apply runs first.**
Scheduling a timeout, cancelling one, and the cancel-all that completion performs are buffered during the
handler (`SagaBase.cs:92`) and applied by the coordinator only after the state commit returns
(`SagaCoordinator.cs:419` then `:426`), ahead of the message dispatch at `:431`. So a refused commit
applies no timer effect at all: the row a schedule would have created does not exist, and the row a
cancellation would have retired is still there and still deliverable. A store raising a concurrency
conflict is the normal operating mode of an optimistically concurrent store under multi-instance
deployment, and that case no longer strands or orphans a timer.

Timers are applied before messages because a dispatched message can return as a new delivery. A
reply-driven cancellation running against a row that does not exist yet would retire nothing, and the
schedule would then land behind it as a row no state references.

**Evidence.** `SagaCoordinatorTimeoutStoreShould.WriteNoTimeoutRowWhenTheStateCommitIsRefused` and
`SagaCoordinatorTimeoutStoreShould.RetireNoTimeoutRowWhenTheStateCommitIsRefused` RED-detect the
pre-commit timing, driving a real `ConcurrencyException` out of the state store. Their liveness partner
is `SagaCoordinatorTimeoutStoreShould.ApplyTheTimerBeforeDispatchingWhenTheStateCommitSucceeds`, which
pins the order and without which a coordinator that applied nothing at all would satisfy both safety
arms. All three go RED when the apply is moved back ahead of the commit.

**Ordinary timer recovery is conditional on the selected state and timeout stores.** The coordinator
persists the original ordered timer journal with state and processed-delivery evidence, then applies it
through the selected timeout store's `ISagaTimerRecoveryStore` facet. Recovery runs before completed
and duplicate-delivery short-circuits, preserving the original IDs without invoking the handler again.
An uncertain application acknowledgement retains the journal for exact receipt reconciliation rather
than minting replacement timers. State saves compare lifetime incarnation and version; pending journals
are protected from purge. For application-managed updates, call `LoadAsync`, change business fields on
the returned snapshot, then call `SaveAsync`. This preserves opaque lifetime and version metadata
automatically. A new object with only a copied saga ID and version is not an equivalent expected-state
update and can conflict; do not replace its concurrency metadata with values guessed at save time. Receiver cancellation cutoffs and retained retirement authority prevent an
older journal from resurrecting cancelled or already retired work.

This requires durable state, a mediated receiver capability on the actual selected timeout store, and
matching schema. Apply SQL Server state `05-SagaTimerRecoveryState.sql` and receiver
`06-SagaTimerRecovery.sql`, PostgreSQL state `02-SagaTimerRecoveryState.sql`, or Oracle state
`02-SagaTimerRecoveryState.sql` and receiver `03-SagaTimerRecovery.sql` after their base schemas.
Quiesce old writers during migration; the framework does not auto-migrate. In-memory recovery exercises
the same protocol only within its process lifetime and is not durable across process loss.

**Enforcing controls.**
`SagaCoordinatorTimeoutApplyRecoveryShould.RecoverTheCommittedTimerOnSameDeliveryWithoutRehandlingOrMintingAnotherId`
retains its one-shot fault before timer insertion after committed state/dedup, and requires a new
coordinator to recover the original timer without rehandling. Its healthy controls preserve timer-before-
message dispatch with and without a command. `OrdinaryTimerRecoveryAuthorityShould` checks own-batch
ordering, external cancellation, newer-timer preservation, retirement, lifetime recreation and fence
pairing. Provider controls must verify their own persistence boundary; these contracts and unit controls
do not certify every cloud provider, database deployment or NativeAOT driver.

This repairs the historical ordinary timer-apply gap, not the separate ordinary command/event dispatch
boundary. Ordinary messages remain outside the state transaction and retain their at-most-once dispatch
residual after a lost acknowledgement or postcommit failure. The explicitly selected primary SQL profile
instead commits its prepared command/event rows and configured timer effects with state. Timeout delivery
remains at least once for eligible work and requires idempotent handlers; the selected-store failure
holds and explicit recovery below are separate from journal recovery.

*Superseded, quoted so a reader who absorbed it recognises it: "The timer intents are on the OTHER side
of the commit... Scheduling and cancelling a saga timeout are written to the timeout store immediately,
inside the handler - they are not buffered like messages." Both are now buffered and the apply is gated
on the commit, so the pre-commit effects that wording described are prevented. The ordinary timer journal now addresses
that post-commit recovery boundary under the capability and persistence conditions above.*

**Consumer obligation.** Do not rely on a saga-emitted message as the sole trigger for work that must
not be lost. Trigger such work from a durable record — the event store or an outbox written in the
same transaction as the state — rather than from the dispatch.

**Known ordinary-profile gap.** Its messages are not written in the same atomic unit as saga state.
Use a supported durable-transition composition for work that depends on that guarantee; selecting the
primary SQL profile does not confer atomic participation on another provider or an ordinary state-only
registration.

## Timeout delivery guarantee

**Provider scope.** Every saga provider registers a durable timeout store through its saga builder:
SQL Server and Oracle (relational tables), and PostgreSQL, MongoDB, Cosmos DB, DynamoDB and Firestore
(the scope-document store below). `UseX()` registers the store with `TryAdd`, so it must be called before
`WithTimeouts()`, which otherwise adds the in-memory default first. The in-memory timeout store is
process-local even when saga state is durable. **A host that pairs the in-memory timeout store with a
saga store that is not in-memory is refused at startup**
(`DependencyInjection/SagaTimeoutStorePrerequisiteValidator.cs`), because every pending timeout would be
lost on restart while the saga state waiting for it survives. The refusal is lifted by registering a
durable timeout store before timeout delivery is registered, or by setting
`SagaTimeoutOptions.AllowVolatileTimeoutStore`. Two limits: the in-memory default is added only when no
timeout store is registered yet, so a provider registered after timeout delivery does not replace it and
that host is refused too; and the check recognises the in-memory timeout store only, so a custom
non-durable timeout store is not detected. Evidence: `SagaTimeoutStorePrerequisiteShould`, through the
production registration methods and the built container, with
`RefuseADurableSagaStoreWithTheInMemoryTimeoutStore` and
`RefuseSqlServerSagas_WhenTimeoutDeliveryWasRegisteredBeforeTheProvider` as the safety arms and four
liveness arms for the compositions that must still start (in-memory with in-memory, the same behind a
store decorator, SQL Server state with the SQL Server timeout store, and the opt-out); for the five
scope-document providers, each provider's `RegisterADurableStoreThatHostedDeliveryAccepts` arm resolves
the store from `UseX().WithTimeouts()` and runs the startup validator.
Choose state and timeout storage separately within a supported composition; state-provider
parity is not a durable-timer guarantee.

A scheduled saga timeout is delivered **at-least-once**. The duplicate window is **one timeout's
delivery outlasting the claim lease** (120 seconds by default; `LeaseTimeoutSeconds` on the SQL Server
and Oracle stores, `TimeoutLeaseSeconds` on the other providers' saga options). A processor claims a batch of up to `BatchSize` due timeouts under one lease and
delivers them one at a time; before delivering each timeout after the first, it renews that timeout's
lease (`ISagaTimeoutClaimRenewal`, `Services/SagaTimeoutDeliveryService.cs`, `ProcessDueTimeoutsAsync`).
Renewal is conditional on the claim token and restarts the lease on the store's clock
(`SYSDATETIMEOFFSET()` on SQL Server, `SYSTIMESTAMP` on Oracle, `now()` on PostgreSQL, `$$NOW` on
MongoDB, `GetCurrentTimestamp()` on Cosmos DB, the read time on Firestore, the host `TimeProvider` on
DynamoDB and in memory; see the clock table below), so
the time spent on earlier timeouts in the batch no longer counts against later ones, and a timeout another
processor re-claimed in the meantime is skipped rather than delivered a second time. What remains: if a
single delivery (or a stall during it) outlasts the lease, another processor may re-claim and deliver that
timeout. A custom store that does not offer `ISagaTimeoutClaimRenewal` keeps the wider window: the time
taken to deliver the claimed batch. **Timeout handlers must therefore be idempotent.**
Evidence: `SagaTimeoutClaimRenewalShould` (production registration, in-memory store, fake clock advanced
past the lease during the first delivery): `NotLetAnotherProcessorClaimALaterTimeout_WhileEarlierOnesInTheBatchAreDelivered`
(safety: a competing claim finds nothing; liveness: both timeouts delivered and retired) and
`SkipATimeoutWhoseClaimWasTakenOver_BeforeItsTurnInTheBatch`. Per store, the conformance kit's
`TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable` and
`TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne`, and on SQL Server
`RestartTheLeaseOnTheServerClock_WhenTheCurrentClaimIsRenewed`. The Oracle renewal statement is
**UNVERIFIED** against a live Oracle server: its conformance deriver inherits the arms but was not run. A timeout delivered twice is inside this contract; a
timeout delivered zero times and then retired is not.

### Durable timeout stores over one scope document (PostgreSQL, MongoDB, Cosmos DB, DynamoDB, Firestore)

These five stores share one implementation of the protocol (`Storage/Durable/SagaTimeoutScopeEngine.cs`,
driven by `Storage/Durable/DurableSagaTimeoutStore.cs`): the in-memory store's claim, failure-hold and
timer-recovery rules, applied to **one document per saga scope (tenant, saga)**. The document holds the
scope's pending timeouts with their claim, lease and hold state, and its timer-recovery receiver
authority. Each operation reads that document, applies the rule, and writes it back only if the stored
version is still the one it read (`MutateAsync`); a lost race re-reads and re-applies. Because every
multi-timer step (a recovery batch, a hold that must observe receiver authority, a cancel that must record
its cutoff) touches one document, no store needs a multi-document transaction, and MongoDB needs no
replica set.

- **Claim, retirement and renewal are conditional on the per-claim token.** A claim mints a fresh token
  per timeout and stamps `lease expiry = store clock + lease`. Retirement and renewal succeed only while
  that token is still stored (`Retire`, `Renew` in the engine), so a processor whose lease was taken over
  is refused (`Superseded`, or `false` from renewal). An unclaimed or held timer stores no token and is
  never matched by an absent one (`SagaTimeoutScopeEngineShould`).
- **Discovery uses derived index fields**, rewritten from the document on every write
  (`SagaTimeoutScopeIndex`): the earliest unclaimed due instant, the earliest lease expiry, the earliest
  due instant, and whether anything is held. Discovery only nominates candidates. The decision is re-made
  against the document under the conditional write, so a stale or lagging index (DynamoDB's indexes are
  eventually consistent) can delay a claim and cannot duplicate one.
- **PostgreSQL claims under `FOR UPDATE SKIP LOCKED`** in one transaction, so concurrent processors take
  disjoint rows (`Excalibur.Saga.Postgres/PostgresSagaTimeoutStore.cs`, `ClaimDueTimeoutsAsync`). Its
  other operations write with `WHERE version = @read`. Schema: `Scripts/03-SagaTimeoutStore.sql`, which
  the store does not apply. MongoDB, Cosmos DB, DynamoDB and Firestore create their collection, container
  or table on first use unless their options disable it.
- **Holds survive restart** (`HoldsSurviveProcessRestart` is `true`). A hold token names the scope it was
  issued in, and a resume is honoured only for the current tenant and only while that scope still stores
  the token.
- **Timeout identifiers are unique within their saga**, which is how every caller addresses them.
- **Retention.** A scope document is kept after its last timeout retires, because it carries the receiver
  authority that stops an older journal resurrecting cancelled or retired work. Nothing deletes it, which
  matches the SQL Server and Oracle receivers' scope rows.
- **The SQL Server and Oracle receivers prune by the same rule.** After each applied batch they delete a
  tracked timer row with no payload row whose delivery is obsolete forever, and a cancellation-only row
  below the batch's observed revision. They record the highest pruned batch on the scope, keep only the
  two retired fence tokens a journal of the replaced incarnation can present, and refuse a journal below
  the floor. SQL Server does this in `PruneRecoveryAuthorityRequest` and `RotateRecoveryRetirementRequest`
  (`SqlSagaTimerRecoveryRequests.cs`). Oracle does it in `PruneRecoveryAuthorityAsync` and
  `RotateRecoveryRetirementAsync` (`OracleSagaTimeoutStore.TimerRecovery.Requests.cs`). The SQL Server
  atomic profile writes untracked rows with no cancellation fence into the same table, and the
  cancellation-only arm cannot reach them. The columns this needs are added by re-running SQL Server
  `06-SagaTimerRecovery.sql` or Oracle `03-SagaTimerRecovery.sql`. Both scripts are idempotent, and until
  they have run the receiver refuses to mutate with a message naming the script.
- **Pruning.** Each applied batch removes the receiver authority the recovery fence dominates
  (`SagaTimeoutScopeEngine.Prune`), and the removal is invisible: every delivery-current answer and every
  Schedule decision is the one the unpruned document would give. A timer's authority is removed only when
  no row references it and its answer is obsolete forever: it was cancelled in an earlier batch, or it
  belongs to the incarnation the current fence replaced. The document records how far it pruned, and a
  delivery inside that record answers obsolete rather than "authority missing". A cancellation is removed
  once it is below the observed revision of the batch just applied and no retained timer depends on it;
  that is sound because a journal that observed the receiver before the batch it follows is refused. Only
  the two fence tokens a journal of the replaced incarnation can present are retained (its own, and the one
  its first journal observed), so a journal of an earlier incarnation is refused as unknown (it admits
  nothing) instead of being told it was superseded. **Kept until consumed:** a retired timer of the current
  incarnation that was never cancelled, because a handler may still validate its delivery after retirement
  (queue acceptance is not cancellation).
- **A fired timer is consumed by the commit of its handler.** When a handler acts on a delivered owned
  timer, the coordinator appends a Cancel intent for that timer to the journal of the same state commit
  (`SagaCoordinator`, after the handler; `SagaBase.ConsumeDeliveredTimeout`). Once that journal applies,
  every later delivery of the timer is reported obsolete and is not handled again, including after the
  saga's bounded dedup set has evicted the delivery's entry. The timer's authority then becomes prunable.
  So a timer that fired and was handled stops occupying the scope document. Retiring the claim afterwards
  finds the row already removed and reports `Superseded` (event 121209, Debug), which the retirement
  contract defines as "no row was retired". The consumed mark is a journal intent and applies to every
  receiver (SQL Server, Oracle and in-memory too), not only to the scope-document stores. Only the
  ordinary profile does this: the atomic profile never produces an ordinary timer journal
  (`SagaAtomicAttemptExecutor` refuses one) and validates deliveries against its own transition store.
- **An unknown delivery identity answers obsolete only for an incarnation this receiver applied.** Inside
  the pruned range, an absent entry answers obsolete. That cannot name a timer another receiver issued.
  A receiver admits an incarnation's journals only from its first batch (`Apply` refuses a fresh
  incarnation at any other sequence), and only when the journal presents this receiver's own fence token.
  Any other token is refused as unknown. So every batch of an incarnation that this receiver applied was
  applied here and nowhere else, and only a fabricated identity can be absent inside that range.
- **A scope that cannot be claimed is skipped, not fatal.** When one nominated scope fails during a claim
  poll (an unreadable document, a write over the database's item limit, or 32 lost write races), the poll
  logs it (event 121211, naming the tenant and saga), counts it (`excalibur.saga.timeout_scope_faults`),
  skips that scope for one lease on this host, widens discovery by the scopes it is skipping, and returns
  what it claimed from every other scope (`DurableSagaTimeoutStore.ClaimDueTimeoutsAsync`). The skipped
  scope's timers stay stored and are claimed once it can be read and written. The back-off does not tell a
  permanent fault from a transient one, so a scope that hit a transient error waits up to one lease, which
  is the same delay a crashed claimer causes; a failure of discovery itself still fails the poll. On PostgreSQL, a document
  that cannot be read or claimed is skipped the same way; a database error on the claiming `UPDATE` still
  fails the whole poll, because it aborts the claiming transaction.

**Which clock judges a lease.** A lease is stamped and judged on one clock. Where the database exposes its
own time, that is the clock, and host clock skew plays no part.

| Store | Clock | Skew bound |
|---|---|---|
| PostgreSQL | `now()`, the start time of the claiming transaction | none from hosts |
| MongoDB | `$$NOW`, read with the scope and compared in claim discovery | none from hosts |
| Cosmos DB | `GetCurrentTimestamp()`, read with the scope and compared in claim discovery | none from hosts |
| Firestore | the server read time of the snapshot | none from hosts |
| DynamoDB | **the host's `TimeProvider`**: DynamoDB has no server clock in a read, a condition or an update | a host whose clock runs ahead of the claimer's by `d` sees a lease end `d` early, so a timeout can be delivered twice when the time between two stamps of its lease (the claim, then each renewal) outlasts `lease - d`. Keep host skew far below the lease; at skew of a lease or more, a claim gives no exclusion. |

The clock is read before the conditional write lands, so a lease is shorter than configured by the time
between that read and the write (on PostgreSQL, the whole claiming transaction), never longer. "None from
hosts" is not zero skew: after a database failover the lease is judged on a different server's clock, so
the bound is the database servers' own clock synchronization.

**Evidence.** Each provider runs the shared claim kit (`SagaTimeoutStoreConformanceTestKit`) and the
durable kit (`SagaTimeoutDurableStoreConformanceTestBase`: holds, timer recovery, store-clock lease
restart, stale-holder retirement, fresh-process durability, registration) against the real database:
PostgreSQL and MongoDB containers, the Cosmos DB Linux emulator, LocalStack DynamoDB and the Firestore
emulator (`tests/integration/Excalibur.Integration.Tests/Data/Saga/*SagaTimeoutStoreConformanceShould.cs`).
`HoldTheLeaseAgainstAHostSkewedBelowTheLease_AndLoseItToOneSkewedBeyondIt` pins the DynamoDB skew bound in
both directions. These mutations turn arms RED: renewal not restarting the lease
(`RestartTheLeaseOnTheStoreClock_WhenTheCurrentClaimIsRenewed`), a vacuous token check on retirement or
renewal (`RefuseAStaleHoldersRetirement_AfterItsLeaseWasTakenOver`,
`TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne`), a vacuous version condition on the write
(`ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce`), and claim discovery
that ignores expired leases. `SkipAndReportAScopeThatCannotBeWritten_AndStillClaimTheHealthyScope`
corrupts one scope's stored document and asserts, on every provider, that the healthy scope's timer is
claimed in the same poll, that the skip is logged and counted, and that the failing scope is not retried
and reported on the next poll; it fails if the per-scope fault escapes the poll or if the back-off is
removed. Pruning is checked over its whole modelled state space by `spec/tla/SagaTimeoutScopePruning.tla`
(run by `spec/tla/check-models.sh`; read its SCOPE block, which excludes incarnation rotation), whose three
must-fail arms prune a still-current retired timer, prune a cancellation a retained timer depends on, and
prune nothing; and by `SagaTimeoutScopePruningShould`, whose arms fail if a retired-uncancelled timer is
pruned, if the floor refusal is removed, or if an unknown identity outside the pruned range answers
obsolete. `Recovery_ConsumeAFiredTimer_SoItsAuthorityIsPrunedAndARedeliveryDoesNotRunItAgain` drives six
fired timers through the real coordinator. It then redelivers the first under a fresh delivery id and
asserts two things: the handler does not run again, and the store retains authority for at most two
timers (document entries, or SQL Server and Oracle rows). It runs on every scope-document provider, and on
SQL Server and Oracle through `SagaTimerConsumptionConformanceTestBase`. Without the consumed mark, the
redelivery ran the handler a seventh time; without relational pruning, SQL Server and Oracle retained
seven rows. Its liveness partner,
`Recovery_KeepARetiredButUnhandledTimerCurrentAcrossLaterBatches`, retires a timer without handling it,
applies two later batches, and asserts that the delivery is still current and that its handler still runs. The model's
`noConsume` and `pruneConsumedMark` arms fail `InvRunsOnce` and `InvNoResurrection`. Two reachability
controls prove that a handler runs, and that a consumed timer's authority is pruned, in the shipped
configuration. **UNVERIFIED** against the managed services: the emulators and LocalStack stand in for Cosmos
DB, DynamoDB and Firestore.

**Known gaps in the scope-document stores.**

- **A fired timer whose handler never commits keeps its entry.** If the handler declines the timeout, or
  the dispatch is accepted by something that never runs the saga coordinator, the timer is never consumed.
  Its authority then stays in the scope document, and the scope still grows by one entry per such timer.
  When a document reaches its database's item limit, that scope is skipped and reported rather than
  stalling every other scope. How many such entries fit before the limit is **UNVERIFIED**; it has not been
  measured.
- **Pruning releases a cancelled or consumed identity to raw public Schedule.** Once such a timer's
  authority is pruned, `ScheduleTimeoutAsync` with that identifier is no longer refused. It creates an
  ordinary untracked timer, delivered without a receiver check. Refusing it again would mean remembering
  every pruned identifier, which is the growth pruning removes. Reaching it needs a caller to reuse a saga
  timer's identifier on purpose; saga timer identifiers are fresh GUIDs.
- **A fabricated delivery identity can answer obsolete.** An identity that no batch of this receiver
  issued answers obsolete instead of "authority missing" when it names a batch inside the pruned range of
  the current incarnation, or the incarnation the current fence replaced. Another receiver's identity
  cannot land there (see above), so this needs an identity that was constructed rather than claimed.
- **Cosmos DB claim discovery is unordered**, so under a sustained backlog a due scope has no bound on how
  long it waits behind others.
- **A write whose commit is not acknowledged** reaches the caller as an exception. Retrying a retirement
  that did commit reports `Superseded` for the caller's own success; a claim that did commit waits a full
  lease before it is claimed again. Delivery stays at-least-once.
- **MongoDB 5.1 or later** is required for `$$NOW` inside `$documents`.

**How the floor is held.** A timeout row is retired only after a dispatch that both returned *and*
reported success. This distinction is load-bearing, because a dispatch can fail **without throwing**:
the timeout middleware returns an unsuccessful result rather than raising when its throw-on-timeout
option is disabled, and the rate-limiting middleware returns one when the limit is exceeded. Retiring
on the strength of "the call returned" would delete a timeout that was never delivered, leaving the
saga waiting forever for something that no longer exists. The delivery service inspects the result and
does **not** retire an unsuccessful one. A failed untyped result has no canonical retry evidence and is
retained as Unknown through the selected store's hold protocol. Thrown faults use the configured failure
classifier: Transient and Uncertain retain normal lease-based retry, while Permanent, Poison and Unknown
are held for explicit recovery. A retirement or cleanup fault after a successful dispatch is not
reclassified as a new handler failure; caller cancellation does not grant a successful disposition.

**A timeout the saga DECLINED is not delivered, and is not retired.** A saga handler that returns
`Declined` under its own guard records nothing, so that the event stays deliverable. On the ordinary
state-only profile the saga middleware now reports that dispatch as **unsuccessful**
(`Orchestration/SagaHandlingMiddleware.cs`, after the coordinator returns), where it previously returned
the handler's successful result and the row was deleted. The unsuccessful result takes the same route as
any other: the row is retained and held as Unknown for explicit recovery. It is **not** retried on the
lease, so a timeout that is declined because it arrived early needs an operator to resume it; that is the
bounded choice, because a timeout whose guard can never hold would otherwise be re-polled forever. For an
ordinary message the same unsuccessful result is what the retry middleware retries while attempts remain,
and what a transport does not acknowledge. A timeout handled through `ISagaTimeout<T>` has no guard and
cannot decline.

**A continuation whose saga does not exist is not delivered either.** On the ordinary profile the
coordinator runs the registered not-found handler and leaves the outcome on the context
(`Orchestration/SagaNotFound.cs`); the saga middleware then reports the dispatch as **unsuccessful**,
whatever the handler did. A continuation that arrives before its start event has committed is therefore
retried by the retry middleware and not acknowledged by the transport, and is dead-lettered by the
transport's policy once that bound is spent; a timeout whose saga no longer exists is retained and held
as Unknown. Evidence, in `DeclinedSagaEventIsNotAcknowledgedShould`:
`ReportAContinuationThatArrivesBeforeItsStartAsUnsuccessful_AndRedeliverIt` (unsuccessful first, then
handled once the start event commits) and `LeaveATimeoutForAMissingSagaInTheStore`, with
`ReturnTheHandlersOwnResult_WhenTheSagaActed` and `RetireATimeoutTheSagaActedOn` as liveness partners.

This closes the case where the dispatch *reported* a failure. It does not establish that a handler ran —
see the first known gap below, which is the wider hole and is not yet closed.

**Evidence.** `SagaTimeoutDeliveryServiceShould.NotMarkDelivered_WhenDispatchReturnsFailedResultWithoutThrowing`
covers the returned-but-unsuccessful path, and
`SagaTimeoutDeliveryServiceShould.NotMarkDelivered_WhenDispatchFails` covers the throwing path. Their
liveness partner is `SagaTimeoutDeliveryServiceShould.ProcessDueTimeouts_WhenTimeoutsExist`, which
asserts that a successful dispatch still retires the row — without it, a service that never retired
anything would satisfy both safety arms.

The declined path is covered by `DeclinedSagaEventIsNotAcknowledgedShould`, which resolves the saga
store, the timeout store, the coordinator, the saga middleware and the delivery service from a container
built by the production registration methods: `ReportADeclinedEventAsUnsuccessful_AndLeaveItDeliverable`
and `LeaveADeclinedTimeoutInTheStore` are the safety arms, and `ReturnTheHandlersOwnResult_WhenTheSagaActed`
and `RetireATimeoutTheSagaActedOn` are their liveness partners. They run against the in-memory stores and
the ordinary profile only.

Ownership is covered by
`InMemorySagaTimeoutStoreShould.RefuseAStaleClaimantAfterTheLeaseWasTakenOver_AndStillLetTheLiveOneRetire`,
which constructs the stale-claimant interleaving directly — claim, let the lease lapse, re-claim, then
attempt the first claim's retirement — and asserts both halves: the stale claimant is refused and the
row survives, and the live claimant still retires it. Cross-tenant confinement of the same call is
covered by `InMemorySagaTimeoutStoreTenantIsolationShould.ConfineAMarkDeliveredToTheCallingTenant`,
which shows that holding a valid claim is not sufficient when the ambient tenant does not own the row.

### Selected-store failure holds and explicit recovery

Before pumping, hosted timeout delivery obtains `ISagaTimeoutFailureStore` from the actual selected
`ISagaTimeoutStore` and awaits `ValidateFailureStorageAsync`. An unrelated separately registered facet
cannot satisfy this gate. Unsupported custom stores or unusable selected-target schema refuse startup;
standalone manual store APIs retain their documented legacy-schema behavior.

Confirmed holds retain original payload, timeout/saga identity and due time and exclude that work from
normal claim acquisition. Diagnostic reads still expose retained payloads. InMemory holds are
process-local (`HoldsSurviveProcessRestart` is false); supported SQL Server/Oracle stores persist their
hold state. State-store durability on another provider does not confer timeout-hold durability.
Provision SQL Server `07-SagaTimeoutFailureHolds.sql` or Oracle `04-SagaTimeoutFailureHolds.sql` for an
existing selected base timeout table; fresh provider timeout schemas include the fields. Standalone
nonowned timeouts do not require SQL receiver migration06. Apply only the authority/recovery schemas
required by the selected owned-timeout or coordinator profile, as its provider instructions specify.
Follow the actual-table/offline rollout instructions; there is no automatic migration.

A failed or uncertain hold write is not a delivery acknowledgment or proof of rollback. The worker
reconciles the original operation inputs, retaining at most `BatchSize` pending observations. At capacity,
it keeps reconciling/rebinding existing work but defers new dispatch without retiring claimed payloads;
normal lease expiry preserves later eligibility. These are bounded local observations, not a process-
durable blacklist. The selected store remains the authority for held/current/ended/refused outcomes.

After repairing the cause, an authorized operator uses bounded `GetHeldFailuresAsync` query pages in one
exact tenant partition (optionally one saga), then `TryResumeHeldFailureAsync` with the inspected token
and a retained command ID. Tokens/cursors are target/partition-bound expected-state handles, not access
credentials. Null resume means refusal. A successful resume preserves original ID/payload/due, rotates
the delivery cycle once and leaves normal claiming to obtain a fresh lease; same-command replay does
not rotate again. Canceled/replaced work and stale cycles cannot be resurrected. Retained receipt scope
is bounded source/latest-cycle metadata, not an indefinite command ledger. Held work is not automatically
retried until explicit resume; this mechanism is not a positive certificate that a saga handler acted.

`SagaTimeoutFailureOwnershipShould.RetainNonRetryableOriginalWithoutDispatchingItAgain` covers
Permanent/Poison/Unknown through normal real-store claim cycles;
`RetryKnownTransientThroughARealFreshClaimThenRetireOnSuccess`, healthy delivery and caller-cancellation
partners retain liveness and no false acknowledgment.
`InMemorySagaTimeoutFailureStoreShould` covers retained payload/claim exclusion, partition/target/epoch
refusal, conditional replay/resume and cancellation. SQL/Oracle owning controls establish their own
physical persistence boundaries. Existing hosted pending-capacity/reconciliation controls do not certify
arbitrary backend failover, every deployment or driver NativeAOT.

See [consumer hold and recovery composition](../../../docs-site/docs/sagas/index.md#recovering-held-timeout-deliveries).
The existing primary SQL sample's optional recovery demo uses the actual public storage protocol; it is
not a hosted-classifier end-to-end or Native-driver proof. Its default workload remains separate.

### Known gaps

- **A successful dispatch is not proof that a handler ran, and the row is retired anyway.** Inspecting
  the result closes the case where the dispatch reported failure; it does not establish that a timeout
  handler was reached. Four reachable paths end in a successful result with no handler invocation and the
  row deleted: a registered timeout type that is dispatchable but is not a saga event is ignored by the
  saga middleware; a saga that does not handle the event returns without acting; a host that composes the
  timeout delivery service without the saga handling middleware silently delivers nothing at all; and a
  delivery suppressed as a duplicate by an inbox reports success while the competing attempt may still
  fail. The first three are deterministic and need no concurrency. The common cause is that each of those
  layers can decline to act and none of them can report that it declined, so the caller cannot
  distinguish "handled" from "ignored". **UNVERIFIED**, and the widest of the gaps listed here.
- **Under the selected atomic profile, a declined event and a continuation whose saga does not exist
  still return the handler's successful result.** Only the ordinary profile reports either as
  unsuccessful. **UNVERIFIED.**
- ~~Retirement is not claim-conditional.~~ **Closed.** Retirement now requires the claim it is
  completing. `ClaimDueTimeoutsAsync` returns each timeout paired with a per-claim token, and retirement
  takes that pair and reports whether it retired the row or found the claim superseded. Every store makes
  the ownership test and the removal one atomic step — a single conditional `DELETE … AND ClaimedBy = …`
  on the relational stores, one lock on the in-memory store — so there is no window between testing
  ownership and acting on it. A processor that stalls past its lease is refused and cannot destroy the
  live claimant's retry. The retirement call is only reachable from a claim, so retiring a timeout you do
  not hold is not expressible: the diagnostic read returns bare timeouts and claims nothing.
- **A timeout whose type cannot resolve is retained as Unknown, not retired.** Resolution remains
  limited to registered types; no arbitrary assembly/type scan is introduced. An older deployment that
  cannot construct a registered dispatch message requires operator repair and conditional resume as
  described above. This preserves source data, not automatic handler reachability or cross-version
  compatibility. `SagaTimeoutDeliveryServiceShould.RetainUnknown_WhenTimeoutTypeCannotBeResolved`
  and the non-dispatchable/no-constructor partners exercise the retained paths.
- **A dispatch satisfied without invoking a handler counts as delivered.** A result that succeeds
  because it was served from cache, or suppressed as a duplicate, currently retires the row even though
  no timeout handler ran. Treating those as undelivered is not simply a tightening: if the suppression
  is durable, the row would never retire and the timeout would be re-polled forever, so the correct
  rule has to preserve liveness as well as safety. **UNVERIFIED.**

**Consumer obligation.** Make timeout handlers idempotent, and do not rely on a timeout firing exactly
once. If a timeout drives work that must not be lost, have the handler record its own completion
durably rather than inferring it from the timeout having been delivered.
