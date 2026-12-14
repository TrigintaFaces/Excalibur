# Architecture — Event Sourcing

This package is the event-sourcing subsystem: the event store contract and its decorators, the
aggregate repository, snapshots, erasure, and the read side — projections, materialized views, rebuild,
recovery and generation cutover (`Projections/`, `Views/`). Provider packages
(`Excalibur.EventSourcing.<Provider>`) implement the stores; provider projection stores live in the
`Excalibur.Data.<Provider>` packages.

**Which pattern this is.** Event sourcing: the stream is the state. An aggregate is rebuilt by folding its
events, and no row anywhere holds the current value as the authority. A snapshot is a cache of a fold. A
projection is a read model derived from the global stream and is eventually consistent with it.

**Consumer obligation that applies to everything below:** events are immutable once appended. A
correction is a new event, never an edit. Deleting or rewriting stored rows destroys the authority.

Each section states one guarantee in falsifiable terms, how it is achieved, the test that RED-detects a
violation, what the consumer must do, and what is not covered.

| Section | Guarantee in one line |
|---|---|
| Tenant isolation | an operation under tenant P observes and mutates only rows written under P |
| Atomic append | an append commits every event or none |
| Append batch identities | repeated event IDs within one append are rejected before provider I/O |
| Append reporting | success is reported iff this call's events are durably present |
| Stored message identity | the declared `[MessageName]` is the only stored identity |
| Event resolution | every reader hands its consumer the same shape for the same stored event |
| Global stream ordering | committed global positions are a contiguous prefix; delivery is contiguous |
| Position-conditional projection writes | a projection's stored position names exactly the prefix folded into it |
| Snapshot save | snapshot saves are a monotone upsert between deletions |
| Projection fold completeness and read-your-writes | a positioned projection folds every selected event once; a session read never reports Fresh early |
| Projection generation cutover | framework readers switch physical generation atomically and refuse stale pointers |
| Event-stream migration | the target stream is always a prefix of the plan output, and a reported count never exceeds what was confirmed |

---

## Append batch identities

An append containing the same `EventId` twice throws `ArgumentException` naming `events` and
persists nothing. Identity comparison is ordinal: case-distinct identifiers remain distinct events.
The concrete providers validate the owned batch used for the write, before database initialization
or commands. Oracle's shared capture also protects transactional outbox and projection callbacks.
The encryption decorator validates before key access, and tenant routing validates before resolving
the append's shard. Capability discovery is separate and can resolve a shard.

Routing also refuses an observed tenant change during input enumeration, shard resolution, or
transactional capability lookup before calling the inner append. The original tenant is compared
after each callback; the router never rewrites the ambient scope. Producer drift is rejected before
the resolver runs. Resolver or capability drift is rejected before append, but cannot undo effects
inside the callback itself. `RefuseCallbackTenantDriftBeforeAppending` exercises these boundaries
through framework ambient scopes and checks both tenant partitions in a real in-memory store.

`EventStoreDuplicateBatchShould` detects missing provider guards without usable storage;
`EncryptingEventStoreValidationShould` and `TenantShardRoutingShould` detect premature decorator
effects. The shipped `AppendAsync_DuplicateEventIdentities_ShouldRejectWholeBatch` conformance arm
checks an empty stream after rejection and then a successful case-distinct append with exact bytes
and contiguous versions. Removing the corresponding duplicate guard makes rejection tests fail.

Consumers assign distinct identities to new events and retain the original ordered batch when
retrying or reconciling an append. This invariant does not establish global event-ID uniqueness,
commit certainty, or cross-stream deduplication. Those require their own contracts and evidence.

# Architecture — Event Sourcing Tenant Isolation

## Guarantee

**Tenant confinement is a property of each store, not of the subsystem.**

**Stated so it can be falsified.** A store is *confining* when an operation performed under tenant partition P observes and mutates only rows written under P. Append three events for aggregate `a` under
tenant A, then load `a` under tenant B: a confining store returns zero events; a non-confining store
returns three.

The event-store container fixtures do not opt into graceful degradation
(`tests/Shared/Tests.Shared/Fixtures/ContainerFixtureBase.cs:141`), so a missing container fails that
provider's run rather than passing it by skipping.

| Store | Confining? | What holds the boundary | Established by |
|---|---|---|---|
| Event store — SQL Server, PostgreSQL, Oracle, SQLite | **Yes** | every statement binds a tenant term, and the term is inside the stream uniqueness constraint (`Excalibur.EventSourcing.SqlServer/Scripts/001_CreateEventStoreSchema.sql:103`) | the conformance kit's three tenant arms, inherited by each provider suite |
| Event store — Redis | **Yes** | the tenant is a segment of the stream key (`RedisEventStore.GetStreamKey`), so the version counter derived from it is per tenant | the same three arms, plus `RedisEventStoreTenancyConformanceShould` |
| Event store — in-memory | **Yes** | the tenant is a component of the stream dictionary key (`InMemoryEventStore.cs:43`) | the same three arms, run as a unit suite |
| Event store — Cosmos DB, DynamoDB, Firestore, MongoDB | **Yes** | the tenant is the leading `t:{tenantId}:` segment of the document key (`TenantKeyPrefix` in each store): the DynamoDB and Cosmos partition key, the Firestore document id prefix, and the MongoDB `streamId`, which sits inside the unique `(streamId, aggregateType, version)` index | the same three arms, against real DynamoDB, the Cosmos and Firestore emulators and MongoDB |
| Event store — tenant routing (sharding), SQL Server and PostgreSQL | **Yes**, for a one-to-one tenant-to-shard map | the routing store resolves the ambient tenant's shard on every operation (`Sharding/TenantRoutingEventStore.cs`) and the shard's store schema-qualifies every statement, so database-per-tenant and schema-per-tenant over one shared connection pool both hold | `TenantRoutedShardingE2EShould` (real SQL Server: database-per-tenant, schema-per-tenant, unmapped and missing tenant) and `TenantShardIsolationAgainstRealPostgresShould` (real PostgreSQL: database-per-tenant, schema-per-tenant). Each counts rows per database or schema directly, and a resolver that ignores the tenant turns them red |
| Event store — tenant routing (sharding), MongoDB, Cosmos DB, DynamoDB, Firestore | **UNVERIFIED** | the same routing store over each provider's resolver | source only |
| Snapshot store — SQL Server, PostgreSQL, Oracle, SQLite | **Yes** | the tenant is part of the upsert key | the snapshot conformance base's three tenant arms and the untenanted-double-write arm |
| Snapshot store — Cosmos DB, DynamoDB, Firestore, MongoDB, Redis | **Yes** | the tenant is composed into the document id or cache key | the same arms |
| Cold (archive) store — S3, Azure Blob, GCS | **UNVERIFIED** | the tenant is an encoded segment of the object key | source only |

### Identity is compared by BYTES, so a trailing space makes a different identity

**Guarantee (SQL Server, PostgreSQL, Oracle, SQLite).** Two identities differing only by trailing
whitespace are two identities. `"acme"` and `"acme "` are distinct tenants; `"order-1"` and `"order-1 "`
are distinct streams. Neither can read, block, or overwrite the other, on any of the four identity terms
(event id, aggregate id, aggregate type, tenant). The store does not silently canonicalise them into one,
and it does not refuse the padded one.

**How it is achieved.** ANSI trailing-blank padding in `=` is **not** disabled by a binary collation —
measured on SQL Server 2022, `'acme'` and `'acme '` compare EQUAL inside a UNIQUE index over an
`NVARCHAR … BIN2` column, because the index collapses the pad. Every identity column therefore carries a
`PERSISTED DATALENGTH` companion that sits **inside** the natural keys
(`Scripts/001_CreateEventStoreSchema.sql` → `UQ_EventStoreEvents_Stream`,
`UQ_EventStoreEvents_Identity`), and every read predicate compares byte lengths alongside the value so a
padded *parameter* cannot match an unpadded *row*. Without those terms the collapse surfaces to the
caller as an ordinary optimistic-concurrency conflict — silently, and a retry re-probes and collides
again, so it never converges.

**Per-engine determination — the mechanism above is SQL Server's, and only SQL Server needs it.** The
guarantee is claimed for four engines. Their bases are not the same, and three of the four reach it
without any help, so the length companions are **not** owed there:

| engine | identity column, as the shipped script pins it | pads on `=`? | why |
|---|---|---|---|
| SQL Server | `NVARCHAR(n) COLLATE …_BIN2` plus a `PERSISTED DATALENGTH` companion inside every natural key | **yes** | ANSI padding survives a binary collation; the companions and the predicates' length terms are what defeat it |
| PostgreSQL | `VARCHAR(n)`, no collation clause | no | trailing spaces are semantically significant in `character varying`; only `character(n)` pads, and no identity column uses it |
| Oracle | `VARCHAR2(n)`, no collation clause | no | `VARCHAR2` comparison is non-padded — equal only on identical characters *and* equal length — and non-padded also governs a bound parameter compared against a `VARCHAR2` column |
| SQLite | `TEXT`, no `COLLATE` clause | no | the default collating sequence is `BINARY`, a byte compare |

**Adding length companions to the other three would be wrong, not merely redundant** — a mechanism
against a hazard those engines do not have. Their four-column natural key
(`aggregate_id, aggregate_type, version, tenant_id`) already makes the uniqueness relation byte-exact.

**Consumer obligation.** None for correctness on the trailing-space axis: padded identities are isolated
rather than rejected, so an accidental trailing space costs a separate stream rather than a failure. If
you want padding refused, validate at your own boundary — `TenantId` already refuses surrounding
whitespace on the tenant term, and no equivalent guard exists for aggregate ids or types.

**Consumer obligation on PostgreSQL and Oracle — keep equality byte-exact, because the script does not
pin it.** Padding is not the only way the three relations can diverge. The .NET relation is
`StringComparison.Ordinal`, which is case- and accent-sensitive always; `TenantId` compares `Ordinal` and
does **not** fold case, so `"Acme"` and `"acme"` are two tenants in this framework. Whether they are two
tenants in the database is a deployment property on these two engines, and it is the one axis the shipped
scripts leave open:

- **PostgreSQL** compares `VARCHAR` under the column's collation, which these scripts do not set, so it
  inherits the database's. Under PostgreSQL's default **deterministic** collations equality is byte-wise
  whatever the locale, so the relations coincide. A **non-deterministic** ICU collation — created
  explicitly with `deterministic = false` and a case- or accent-insensitive ICU level — makes
  `'Acme' = 'acme'` true.
- **Oracle** compares `VARCHAR2` binary by default, but honours the session's linguistic-comparison
  settings, which are set outside this script and can be changed per session after it is applied. A
  session configured for case-insensitive comparison makes the same equality true.

In both cases the hazard is **reachable only by a deliberate, non-default choice**, and under the shipped
defaults the relations coincide — so this is an obligation to preserve rather than a defect to work
around. **If you do fold case at the database, you fold it on one side of identity only**, and the
consequence is worse than the padding case: a false conflict costs availability, while a folded tenant
term lets one tenant *read* another's events. SQL Server pins `BIN2` on every identity column for exactly
this reason and says so in its script; the equivalent pin is absent from the PostgreSQL and Oracle
scripts. **No arm in this repository constructs `'Acme'` against `'acme'` on either engine, and
`InMemoryEventStore` cannot exhibit it**, so the case axis is **UNVERIFIED** on those two engines in the
same sense the padding axis is unverified on the document stores. Pin a byte-exact collation on the
identity columns, or validate identity casing at your own boundary, before relying on tenant isolation
there.

**Maintenance invariant — THREE relations, ONE equality, and they must move together.** For every
identity column, three independent mechanisms decide what "equal" means, and the guarantee above holds
only while all three agree:

| relation | where it lives | how it reaches byte-exactness |
|---|---|---|
| **.NET** | `StringComparison.Ordinal` (e.g. `TenantId.Equals`) | by the language |
| **read predicate** | `BIN2 =` plus `DATALENGTH(col) = DATALENGTH(@p)` plus a `VARBINARY` compare (e.g. `GetCurrentVersionRequest.cs:68`) | by three terms in the WHERE clause |
| **uniqueness constraint** | the UNIQUE index, `BIN2 =` plus the `*Length` **key column** (`Scripts/001_CreateEventStoreSchema.sql`) | by the extra column inside the key |

They agree today, and each arrives there by a different route, maintained in a different file. **Nothing
asserts the agreement, so a change to one of them is not visibly a change to the relation.** Treat any
edit to a `*Length` key column, to a read predicate's length or `VARBINARY` term, or to an identity
comparison as a change to all three: land them in one commit, or land none.

**Why this is a correctness invariant and not index tuning.** `GetCurrentVersionRequest.cs:70` states that
the version read deliberately takes **no lock hint** because *"the constraint is the concurrency
control"*, and `:78-80` records that `UPDLOCK, HOLDLOCK` was removed along with `SERIALIZABLE` rather than
kept. The uniqueness relation therefore IS the event store's optimistic-concurrency semantics — the read
is advisory and the constraint decides. Changing it is not an access-path decision.

**What splitting them produces is worse than a duplicate — it is an unbounded false conflict.** Suppose
the constraint were changed to pad while the predicates stayed byte-exact. Tenant `"acme"` holds
`(order-1, Order, v0)`; tenant `"acme "` appends:

```
read   byte-exact predicate  ->  MAX(Version) = -1  ->  "this stream is empty"
write  padding constraint    ->  unique violation against "acme"'s row
         -> classified as an optimistic-concurrency conflict
caller reloads, reads -1 again, appends 0 again, violates again -- forever
```

The store reports *"someone else wrote your version"* for a stream that has no events and never will.

**And a consumer's own tenant-isolation test cannot detect it.** `InMemoryEventStore` keys on a
`ValueTuple` with the default ordinal comparer, so it **separates** `"acme"`/`"acme "` where a padding
constraint would **conflate** them. Blank-padding is a server-side rule of the `=` operator: no mock, no
in-memory store and no schema inspection exhibits it. Only an arm that constructs both values against a
real server can.

**Known gap.** The document stores (Cosmos DB, DynamoDB, Firestore, MongoDB) compose identity into a key
or document id rather than into a SQL index, and their padding behaviour is **UNVERIFIED** — no arm
distinguishes a padded identity from its neighbour on those providers.

**The conformance arms, and what reddens them.** `SqlServerEventStoreTenantIsolationShould`,
`SqlServerStreamIdentityShould` (its `variant: "space"` cases), `SqlServerBoundedStreamReaderShould` and
`SqlServerCoLocatedTenantIsolationShould` exercise the read path; `SqlServerEventStoreShippedScriptShould`
pins the schema itself. Removing a `*Length` term from either unique key turns them red with a duplicate
key. **Replacing the length columns with a `CHECK` that makes padding unstorable also turns them red, and
is a different contract** — it refuses the padded identity instead of isolating it, so
`AppendAsync("s ", "Order ", …)` starts failing. That substitution was attempted and reverted; the
`CHECK (RTRIM(col) = col)` spelling of it does not even work, because `=` pads both operands.

**What those arms do NOT cover, stated so the maintenance invariant above is not read as enforced.** They
are example-based and they pin the mechanism as it stands: they redden when a `*Length` term leaves a
unique key, which is the uniqueness relation. They assert nothing about the **.NET** relation, and they do
not assert the three-way coincidence as a property — so a change that alters the .NET comparison alone, or
that alters all three consistently but to a different relation, passes them. The arm the invariant actually
wants constructs the two values the relation must separate and checks read and write agree on them, against
a real server; that arm does not exist, so the coincidence is **documented and UNVERIFIED as a property**.

### The four document stores: the tenant is in the key, not in a filter

Two tenants writing the same aggregate id address two different keys, so they hold two document sets and
two independent version sequences. A filter would confine reads but leave both tenants on one version
counter: the second tenant to use an aggregate id would get a concurrency conflict on a stream it never
wrote. Composing the key makes a cross-tenant read unaddressable. The conformance kit's per-partition
version arm is the one that separates the two designs: a filter-only store passes both isolation arms and
fails it.

The tenant term is total. A host without multi-tenancy resolves the framework single-tenant default; an
untenanted row resolves the reserved untenanted sentinel. Every key therefore carries a tenant segment.
The constant leading segment also keeps the Firestore document id clear of that store's reserved `__.*__`
id shape.

Each document-store registration supplies the ambient tenant to the store and emits the `IEventStore`
capability in the same act, so the attestation cannot be present without the store having been built
with the ambient tenant, and a multi-tenant host may register any of the four. `IEventStore` is the only
store contract the document-database providers register; their change feed is a capability resolved
through `IEventStore.GetService`. Under
`Sharding`, routing to a per-tenant physical store is the physical half of confinement and the key is the
logical half.

### Upgrading documents written under the pre-tenant key shape

Documents written by an earlier package version carry `{aggregateType}:{aggregateId}` (MongoDB: a
`streamId` of `{aggregateId}`) with no tenant segment. No key the store composes matches them.

**The store refuses rather than reading them back as empty streams.** Each of the four probes its
collection or table at most once per store instance, the first time it would act on an absence of
documents (a whole-stream load that came back empty, a current-version read that found none, and on
Firestore an append at the head of a stream). If it finds a document whose key has no tenant segment it
throws, naming the collection and the offending key, and modifies nothing. A read that returns documents
is never probed, and nothing is probed at startup.

- Cosmos DB, Firestore and MongoDB probe with an ordered range read bounded to one document. DynamoDB has
  no ordered cross-partition access, so it reads one filtered `Scan` page; a table holding both shapes only
  beyond the first page is **not** detected.
- On MongoDB, an append at the head of a stream issued with no preceding load reports the refusal as a
  failed `AppendResult` rather than a throw, because that store's append converts exceptions into a failed
  result. Nothing is written either way.

There is no in-place migration tool, because which tenant owns an untenanted document is a fact about the
deployment. Per collection or table:

1. Stop writers.
2. Export every event document, preserving `version` order within each stream.
3. Re-key each document by prefixing `t:{tenantId}:`. A single-tenant deployment uses
   `TenantDefaults.DefaultTenantId`; a deployment with no ambient tenancy uses
   `TenantScope.UntenantedSentinel`. Copy the constants from the code rather than retyping them.
4. Re-import, then load one aggregate per tenant and compare its event count with the export.

A deployment that can rebuild its read models may instead start a fresh collection. Snapshot documents on
these backends already carried the tenant and need no migration.

### Partitions

| Partition | Meaning |
|---|---|
| A real tenant (`Scoped("<id>")`) | a tenant identifier; never null or whitespace |
| The default tenant (`Scoped(TenantDefaults.DefaultTenantId)`) | the single tenant of a single-tenant deployment that opted into ambient tenancy; a reserved value no real tenant can equal |
| Untenanted (`TenantScope.Untenanted`) | no ambient tenant; a distinct partition bound to the reserved `__untenanted__` term (`TenantScope.cs:71`) |

## How it is achieved (the seam)

### 1. One canonical default-tenant identifier (context layer)

The single-tenant default context and the configured fallback resolve to `TenantDefaults.DefaultTenantId`,
a reserved token wrapped in double underscores, so a tenant named `"Default"` cannot collide with it.
`Scoped()` rejects null and whitespace.

### 2. Untenanted encoding per store

- **Relational event stores (SQL Server, PostgreSQL, Oracle, SQLite), Redis and in-memory** route every
  scope through `KeyedTenantPartition`, which has no empty inhabitant, so an untenanted operation binds
  `__untenanted__` rather than omitting the column or predicate. The shipped schema declares
  `TenantId NOT NULL DEFAULT '__untenanted__'` inside the stream uniqueness constraint.
- **Relational snapshot stores** use the same non-empty sentinel in their `(aggregate, aggregate-type,
  tenant)` upsert key. `NULL` cannot serve: SQLite and pre-15 PostgreSQL treat `NULL` as distinct in a
  `UNIQUE` constraint, so every untenanted save would insert a new row. The empty string cannot serve
  either: Oracle folds `''` to `NULL`.
- **Document and key-value stores** compose the tenant into the key (above).

Under multi-tenancy, the row-discriminator composition (`TenantScopedEventStore`, applied by enabling
ambient multi-tenancy) throws `TenantRequiredException` before any read, append or erase that resolved no
tenant. Without that composition an operation that resolves no tenant runs in the untenanted partition.

### 3. Erase (right-to-erasure) stays within the partition

The erase binds the same tenant term as the reads: `tenant = @t` for a scoped tenant, the same predicate
bound to `__untenanted__` for an untenanted scope. Under multi-tenancy the tenant-scoping guard throws
`TenantRequiredException` before any erase that resolved no tenant, so a predicate-less erase across every
tenant cannot run. An erase therefore can neither miss the subject's rows nor reach another tenant's.

The erasure capability is **forwarded through the whole event-store decoration chain** so it is reachable via the supported dependency-injection composition. The shared decorator base forwards the erase to its inner store
by default, down to the terminal provider store, which tombstones. The tenant-scoping decorator overrides
the forward to apply the guard above. A decorator over a store without erasure reports the absence rather
than inventing it.

**Ask for the capability; never type-test for it.** Call `GetService(typeof(IEventStoreErasure))` on the
resolved event store and treat `null` as "this chain cannot erase". The decorator base declares the
interface unconditionally, so `is IEventStoreErasure` answers `true` for every decorator whatever it wraps.

### 3a. The snapshot is destroyed before the events, and an interrupted erasure resumes

**Guarantee.** No ordering of faults leaves the pre-erasure state readable through the repository while
the event rows are tombstoned. A fault mid-erasure is reported as partial, and re-running the erasure
resumes it.

The event store and snapshot store share no transaction. If events were tombstoned first and the snapshot
delete then failed, a snapshot at count `N` makes the load read only events after version `N-1`
(`Implementation/EventSourcedRepository.cs:359`), so zero event rows load, no tombstone is seen, and the
snapshot is returned as the aggregate. `Erasure/EventStoreErasureContributor.cs` therefore deletes the
snapshot first, then tombstones, then clears read models; its already-tombstoned check reports the
remaining steps rather than skipping them. Read-model clearing runs after the tombstone because a replay
before it would fold the live payload back.

A snapshot save already in flight can still land after the delete. The repository refuses to serve a
snapshot for an erased aggregate (`EventSourcedRepository.MustDiscardSnapshotAsErasedAsync`); see
*Snapshot Save*.

**Guarantee: the erasure deletes the snapshot a writer wrote.** After an erasure completes, a read of the
snapshot store with the provider's own client finds no payload-bearing snapshot for the erased aggregate,
and a snapshot belonging to a subject that was not erased is still there. In a host that requires a
tenant, erasing a subject in one tenant leaves another tenant's snapshot untouched. This holds for the ten
shipped snapshot stores and for a store a host wrote itself and registered as `ISnapshotStore`.

Two things make that true, and each is a way it could stop being true:

- **One store.** The built-in snapshot manager and the erasure contributor resolve their store through one
  function (`EventSourcingBuilderExtensions.ResolveSnapshotStore`): the keyed `default` `ISnapshotStore`
  every shipped registration publishes, or failing that the plain `ISnapshotStore` registration a host
  adds for a store of its own. They cannot hold different stores. A decorator added with
  `AddSnapshotCompression` or `AddSnapshotEncryption` wraps that one store, whichever side of the event
  sourcing registration the store was registered on, so both go through it.
- **One key.** A snapshot store keys a row on the tenant term it resolves from the host's tenant context at
  the moment of the call. The erasure opens its scope with the tenant the request was filed under, and a
  request is filed under the term that same context resolves, so the delete computes the key the save
  computed. A host with no tenancy configured resolves the single default tenant for both, whatever the
  ambient scope holds.

Bound on a real engine for each shipped store by `{Provider}SnapshotErasureAtRestShould`
(`SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest`,
`MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept`), and for a host's own plainly
registered store, on both sides of the event sourcing registration, by
`ConsumerPlainSnapshotStoreErasureAtRestShould` and
`ConsumerPlainSnapshotStoreRegisteredFirstErasureAtRestShould`. The host is composed through the public
registrations, the snapshot is written by `IEventSourcedRepository.SaveAsync`, the erasure is filed with
`IErasureService` and run by the scheduler, and the observation is the store's raw contents rather than
its own read, which hides an erased aggregate's snapshot whether or not the row is gone.
`SnapshotWriterAndErasureShareOneStoreShould` binds the one-store half without a container.

**Guarantee: an aggregate is not reported erased while a snapshot of it may exist that the erasure has no
store to delete from.** That state is a host that writes snapshots through an `ISnapshotManager` of its
own and registers no `ISnapshotStore`. The contributor fails that aggregate by name before any step runs,
tombstones none of its events, and the failure blocks completion; registering the store the manager
writes to and retrying completes it. A host with no snapshot manager, or with the built-in one and no
store (which writes nothing), is unaffected. Bound by `ErasureWithSnapshotsItCannotAddressShould`.

**Guarantee: an event store decorator a host asks for is on the path events are written through.**
`AddEventSourcingCryptoShredding` and `AddEventStoreThroughputMetrics` wrap the keyed `default` event
store every repository is constructed over, whichever side of the event sourcing registration the store
was registered on, and never the plain registration that only forwards to it. Asking for encryption
before any event store is registered wraps nothing, and the host is then refused at start-up rather than
left storing plaintext. Bound by `EventStoreDecoratorsReachTheWrittenStoreShould`, which reads the bytes
the store beneath holds and counts the measurement an append records, with an undecorated control for
each.

### 3b. A retried save is refused when the stream was erased after the append

**Guarantee.** When a save is recognised as a retry of an append that already committed, and the stream
has since been erased, the repository stages nothing to the outbox, notifies no projection, and throws
`ErasedStreamRepublicationException`, which names no aggregate, subject or payload.

Erasure rewrites rows and removes none, so a committed-append identity probe still finds the rows; what
stops being true is that they are retrievable. `AppendResult` carries `AppendOutcome.AlreadyCommitted`, and
`EventSourcedRepository` asks the store for `IEventStoreErasure` on that path only
(`Implementation/EventSourcedRepository.cs:1227`). An ordinary append pays no extra round trip.

### 3c. An aggregate type under a declared erasure retention is skipped entirely

**Guarantee.** When the host declares that an aggregate type must survive erasure, that type's events are
not tombstoned, its snapshots are not deleted and its read-model rows are not cleared, for any data subject
named in it, and the contributor reports the retention, naming the type and telling the requesting subject
that their data persists there. A type with no declaration is erased as in 3, 3a and 3b.

The check is at the top of the per-reference loop (`Erasure/EventStoreErasureContributor.cs:198`), before
anything destructive, so skipping the reference skips all three steps together. The declaration and the
key that keeps a retained record readable belong to the compliance package; see its architecture document.

### 4. Projections: erasure propagates by REPLAY, and which replay call works depends on the shape

A projection has no erase endpoint of its own. **A projection rebuilt after a subject's aggregate has been
tombstoned contains no trace of that subject in any row the rebuild re-folds**, because the replay skips
tombstones.

**Stated so it can be falsified.** Given a projection that applied events from subject S's aggregate and
from another subject T's: after S's aggregate is erased and the projection is rebuilt, the rebuilt state
contains none of S's data and all of T's.

**How.** A tombstoned event carries the reserved erasure-marker event type. Every stream reader — the
rebuild, live subscriptions, `AsyncProjectionProcessingHost`, `GlobalStreamProjectionHost<TState>`,
`MaterializedViewProcessor`, the ephemeral engine and projection recovery — recognises the marker
structurally (`ErasedEventMarker.IsErased`) before resolving or deserializing, delivers nothing for it and
advances past it. A reader that halted on a tombstone would stop permanently at the first erased event.
An event that is unresolvable for any other reason still halts the reader, so real data loss is not
mistaken for erasure. Aggregate rehydration refuses with `ErasedStreamException`, which names no aggregate,
instead of returning a partial or an empty aggregate, and workflow-journal replay refuses outright.

**Erasure clears per-aggregate projections itself.** For every aggregate it tombstones, the contributor
clears that aggregate's row from each registered persisted projection whose id is the aggregate id (no
`KeyedBy` selector), through a delegate bound at registration, after the tombstone. A projection the
erasure could not reach is named on the certificate and the erasure reports PARTIAL.

| what needs clearing | the call |
|---|---|
| the subject's own row on a projection keyed per aggregate (the default) | `IProjectionRecovery.ReapplyAsync<TProjection>(aggregateId, aggregateType, ct)`, which the erasure invokes; requires `UseProjectionRecovery()` |
| the subject's contributions to rows shared with others (`KeyedBy`, singleton) | a full rebuild |
| the subject's own row on a `KeyedBy` projection | a full rebuild. Recovery refuses rather than overwriting a shared key with one aggregate's fold |

An in-place rebuild **clears its destination first** (`IPositionedProjectionStore<T>.ClearAsync`), so a row
for an id the stream no longer produces is removed rather than left behind. A fully erased aggregate
produces no id, so the rebuilt destination holds no row for it. Retirement markers survive the clear, so a
key deleted through `DeleteAsync` stays deleted. The exception is a projection rebuilt on the fallback path
(below), which is additive and leaves such a row where the live path last wrote it.

**How recovery writes, stated so it can be falsified.** A recovery of an erased aggregate either writes
the re-folded state or fails loudly; it never reports success having written nothing. It reads the row's
position `readAt` before the replay:

```
highest > readAt  ->  ADVANCE  UpsertAtPositionAsync(expected: readAt, new: highest)
otherwise         ->  RE-FOLD  RefoldAtPositionAsync(atPosition: readAt)
readAt is none    ->  CREATE
```

`RefoldAtPositionAsync` rewrites the state at the position the row already holds and must not create a
row: an absent row was deleted, and recreating it would reinstate erased data. Its result type is
distinct from an advancing write's because the settle rules are opposite.

**Rebuild, stated so it can be falsified.** For a projection registered through `AddProjection` or
`AddImmutableProjection` (Async or Inline) over a store that resolves `IPositionedProjectionStore<T>`,
`IProjectionRebuildService.RebuildAsync<T>` produces exactly the rows an uninterrupted rebuild produces,
however many times it is interrupted and re-run, provided no other writer runs (consumer obligation
below). A re-run resumes after the last checkpointed page; it does not fold an event twice or skip one.

How (`Projections/ProjectionRebuildService.Durable.cs`):

- **Clear, then record progress.** With no progress recorded, the rebuild clears the destination and then
  binds a progress member under the subscription `rebuild:<live subscription name>`, keyed by the
  projection and the destination scope (`ProjectionRebuildProgress.Key`). The checkpoint store mints its
  binding id, which identifies this rebuild. A crash between the clear and the bind leaves no progress,
  so the next call clears again. Each run binds with its own fingerprint, so a second run that also found
  no progress is refused at bind instead of joining.
- **Fold through the live apply path.** Each page is resolved by the shared page loop and handed to the
  registration's apply delegate with `IsReplay = true`. Every row in the destination was written by this
  rebuild, so the delegate's "load the row, skip events at or below its position, fold the rest" is a
  replay on the first run and its continuation on a resumed one, including rows a crashed run wrote past
  its last checkpoint.
- **Checkpoint after the page.** After a page is written, its last position is checkpointed by
  compare-and-set on the binding id and the previous position. A run whose progress was replaced gets
  `Superseded` and stops. Completion releases the member; the next call starts a new rebuild.
- **Exclusion across processes.** When an `ILeaderElectionFactory` is registered, the rebuild holds an
  election keyed by the destination and its scope for its whole run (`ProjectionRebuildProgress.LeaseResource`),
  so every rebuild that can clear one destination draws its fencing token from one counter. It refuses to
  start when the tenure carries no fencing token.
  It refuses to start while another process holds it, and confirms the pinned tenure before the clear,
  after the clear, before each page is written, before each checkpoint and before the release. A run that
  cannot confirm it stops without checkpointing. Without a factory there is no exclusion between processes
  and no fence, so an in-place rebuild is refused at its start, before anything is released or cleared,
  unless `ProjectionRebuildOptions.SingleHost` states that no other process rebuilds the destination
  (`Projections/ProjectionRebuildService.cs`).
- **The clear is fenced at the destination.** `ClearAsync` receives the tenure's fencing token. The store
  compares it with the highest token recorded for that destination (a retired fence row in the same table,
  collection or index, per tenant partition) and refuses a lower one before deleting anything, then records
  the accepted token. SQL Server, PostgreSQL, Oracle and SQLite do this in one transaction; MongoDB in one
  multi-document transaction; DynamoDB, Cosmos DB and Firestore advance the fence first and then delete in
  transactions that each re-check it, so no deletion commits after a newer clear advanced the fence. A
  refused clear stops the rebuild with nothing changed. So a holder that stalled at its clear past its
  tenure, while another process rebuilt the destination, cannot remove that rebuild's rows (except on
  Elasticsearch and OpenSearch, whose delete is not conditional on the fence; see Known gaps).
- **Page writes are fenced at the destination too, under the progress's epoch.** Progress records an
  EPOCH, the token of the clear it rests on, inside its fingerprint (`ProjectionRebuildProgress.Epoch`);
  a resuming run adopts it. The rebuild folds through the live apply path, but hands it a projection
  store whose positioned advance calls the fenced overload of `UpsertAtPositionAsync` with that epoch
  (`Projections/RebuildFencedProjectionStore.cs`). The epoch, not the writer's own token, is what the
  write must present: a resumer holding a newer token than the fence would otherwise pass while
  continuing progress whose rows a later clear removed. The
  store compares the token with the fence in the same statement or transaction as the write, under the
  same lock or conflict detection a clear takes, and returns `Fenced` for a lower one; the rebuild then
  stops without writing or checkpointing. SQL Server holds the fence row under `UPDLOCK, HOLDLOCK` for the
  write's transaction; PostgreSQL holds it `FOR SHARE`, which a clear's `FOR UPDATE` waits on; Oracle and
  SQLite lock it with a no-op update; MongoDB writes the fence document inside the write's transaction so a
  concurrent clear conflicts; Cosmos DB replaces the fence on its ETag in the write's batch; DynamoDB puts
  the row in a transaction with a condition check on the fence item; Firestore reads the fence in the
  write's transaction. A write admitted by the fence either precedes a clear, which then deletes it, or is
  refused. An absent fence record is the epoch-0 fence: a rebuild write always presents the epoch of a clear
  that recorded a token, so against an absent record it is refused as `Fenced`, never admitted. The live
  apply path calls the unfenced overload and its statements are unchanged.
- **Progress whose clear was undone is retired, not resumed.** A write refused by the fence while the run
  is resuming means a newer clear removed the rows that progress describes: the run releases exactly that
  progress (conditionally on its binding) and starts over with its own clear, once. Progress recorded
  without an epoch is retired the same way under a fencing lease. When a run's bind finds progress another
  run recorded on an older clear while this one cleared, it replaces that progress conditionally on its
  binding; progress on a newer clear is left alone and the run stops.
- **Completion is fenced.** After releasing its progress, the run reads the fence
  (`GetRebuildFenceAsync`) and reports Completed only if it still records the progress's epoch. A newer
  clear in between means the destination is no longer this fold; a resumed run starts over, and a run
  that cleared itself stops without reporting completion.
- **Why the fence is needed on writes, and why the checkpoint carries none.** The row compare-and-set does
  not protect a stale writer's page. The interleaving: holder A passes its tenure check before page `(p, q]`
  and stalls; B resumes A's progress, folds to the end and releases it; C finds no progress, clears, binds and
  starts folding from the beginning; A wakes, reads row K as absent (C cleared it), folds only its page and
  inserts K at `q`; C later skips K's events at or below `q`, and completes with K missing its prefix. Nothing
  downstream detects it. The fenced write refuses A's insert because C's clear recorded a newer token. The
  checkpoint advance needs no token: it is a compare-and-set on the binding id and the previous position, so
  a stale advance against a released or replaced binding is `Superseded` and stops the holder, and an
  advance on its own live binding only moves the cursor over pages it wrote.
  *(Superseded wording, quoted so a reader who relied on it can recognise it: "A stale holder can write a
  page only while its progress member exists, and while it exists a successor resumes that member instead of
  clearing ... so a token there would add cost and no property." The member can be released and a new
  rebuild can clear while the stale holder is paused, which is the interleaving above.)*
- **Halts.** A poison event, a gap below the head, or a lost lease throws, and the status reports Failed.
  The pages before the halt stay checkpointed, so a re-run resumes at the halt.

**Rebuild operational facts.**

- Stop the projection's processor and every other writer before rebuilding it, and set
  `ProjectionRebuildOptions.OfflineRebuildAcknowledged`. The rebuild clears the destination, so readers
  see an empty or partial read model until it completes.
- The durable path holds one page of folded state at a time. The fallback path (a projection resolved
  only as a `MultiStreamProjection<T>` service, or a store with no positioned capability, admitted by
  `AllowUnpositionedProjectionRebuild()`) holds every folded projection until it writes, keeps no
  progress, does not clear, and starts again from position 0.
- `GetStatusAsync<T>` reports `Rebuilding` with the checkpointed share of the stream when an unfinished
  rebuild's progress is recorded, whichever process ran it; this process's own running or failed rebuild
  takes precedence. `GetAllStatusesAsync` reports this process's rebuilds only.
- To abandon an unfinished rebuild, release its member of `rebuild:<live subscription name>` through
  `ISubscriptionCheckpointStore.ReleaseSubscriptionMemberAsync`; the next call then clears and starts again.
- A rebuild serializes the projection type reflectively, so a trimmed or Native AOT host cannot run one
  (see *Projection Generation Cutover*, AOT boundaries).

### 5. Page acknowledgement and read visibility

**Guarantee, when a read-visibility barrier is required.** A processed page is acknowledged — its
checkpoint advanced — only after every fold that page observed is observable to a reader of the
projection store, including a fold skipped because another process had already written it. If visibility
cannot be established, the page is **not** acknowledged and is redelivered. Stated falsifiably: there is
no reachable state in which a reader observes the checkpoint at or beyond position *P* while a fold at or
below *P* committed by this page is not yet readable.

**Guarantee, when it is not required.** The page is acknowledged as soon as the folds commit. For an
immediately consistent store this is the same guarantee, reached without waiting: a committed write is
already readable by the primary-key read the apply path performs, so there is no window to close.

**How it is achieved.** A store advertises a visibility barrier through the projection store's
service-provider interface, and the processor awaits it after folding and before advancing the
checkpoint. Whether a *missing* barrier is a defect is the consumer's statement, not the store's, and is
made by registering the requirement — two checks, over two different populations:

| check | quantifies over | catches |
|---|---|---|
| at startup | every registered projection | a host composed against a store that cannot establish visibility at all; refused before any page is acknowledged, naming each projection |
| per apply | the store resolved for that call | a store that resolves capabilities per call — a sharded host where a tenant added after startup routes to a store the startup check never saw |

Neither subsumes the other. A startup-only check over a set that grows afterwards does not give a weak
guarantee; it gives the appearance of one.

**Why the requirement is declared and not inferred.** A store's options state what the store can do; only
the registration states what this projection path requires. Inferring the requirement from a store option
would make an unconfigured search-backed store indistinguishable from a relational one, and refusing
whenever a barrier is absent would refuse every relational, document and in-memory host — neither of which
is the consumer's decision to have made for them.

**Consumer obligations.** Declare the requirement when a projection's store has an asynchronous read path,
such as a search-backed store that makes a write searchable only after a refresh. Not declaring it accepts
that a reader may lag the acknowledged checkpoint. A barrier establishes *visibility*, not atomicity: it
does not make external effects transactional, and a failure or cancellation while establishing it prevents
acknowledgement rather than rolling the folds back — so a projection handler must remain idempotent.

**Provider obligation, and it is the one the contract cannot check.** Visibility must be **monotone**:
once a write is observable it stays observable. The barrier is established in one call and acted on in the
next step, so its correctness rests on that stability rather than on either step being atomic. A surface
that can lose visibility — an alias repointed to a different index, an index closed and reopened, a
replica refilled from a lagging copy — breaks the guarantee, and nothing in the barrier's result detects
it.

**Known gaps.**

- **The barrier names no write-set, so a store reporting success cannot be checked against what it made
  visible.** The call carries no page and no positions; a store that establishes nothing and returns
  normally is indistinguishable from one that waited. The guarantee is therefore only as strong as the
  provider's implementation, and is **UNVERIFIED** for any provider without a conformance arm of its own.
- **Visibility is established against the store this process writes through, which is not necessarily the
  surface a consumer queries.** A read model served from a read replica, a secondary region or a
  search alias can lag the writer regardless of the barrier, because the reader's routing is not
  expressible to the writer. A consumer reading through a separate surface must establish freshness there
  themselves. No arm exercises a replicated topology — **UNVERIFIED**.
- **One in-box store family advertises a barrier.** A search-backed store exposes one once its
  write-visibility or checkpoint-visibility option is enabled. A second search-backed store with the same
  asynchronous refresh window advertises none and offers no option to obtain one, so a consumer requiring
  visibility on it is refused at startup rather than silently acknowledged — correct, and still a missing
  capability rather than a satisfied one.

## Consumer obligations

- To operate multi-tenant, establish the ambient tenant per operation **and** enable ambient
  multi-tenancy, so an operation that resolves no tenant is refused. Single-tenant: do neither.
- Do not use the reserved default-tenant or untenanted values as real tenant ids.
- Probe erasure with `GetService(typeof(IEventStoreErasure))`, not a type test, and fail your own startup
  if you require erasure and the probe returns `null`.
- Read snapshots through the repository. A caller that reads `ISnapshotStore.GetLatestSnapshotAsync`
  directly performs no erasure check and can obtain a pre-erasure payload; resolve `IEventStoreErasure` and
  ask `IsErasedAsync` first if you must.
- Catch `ErasedStreamRepublicationException` if a save may race an erasure of the same aggregate; discard
  the instance and reload. Nothing was staged or notified.
- Choose the projection provider for the isolation you need. Elasticsearch and OpenSearch route each tenant
  to its own index; PostgreSQL and SQL Server confine rows by predicate; Cosmos DB, MongoDB, DynamoDB and
  Firestore projection stores declare themselves estate-wide, and wrapping one in the tenant-scoped
  decorator throws (`Sharding/TenantScopedProjectionStore.cs`).
- A projection destination belongs to one apply path. Declaring a projection `TransactionalInline` sets
  its destination kind; a store constructed directly, or registered for an unregistered projection, must
  state its kind at construction.
- Deferred registrations are initialised before capability inference. Transactional models require their
  transaction-enlisted capability and the AOT event serializer; Inline and Async models require generated
  positioned operations. Re-registration replaces validation too.
- Aggregate recovery and global-stream rebuild refuse transactional models before resolving their
  persistence dependencies.

- **The ETag overload is a precondition, and the append is the concurrency control.**
  `SaveAsync(aggregate, expectedETag, ct)` compares the caller's token with the ETag the repository gave the
  aggregate when it loaded it (`EventSourcedRepository.SaveAsync`, the ETag comparison); it does not read the
  store again. A writer that commits between the load and the save is refused by the store's expected-version
  check on append. Load the aggregate through the repository in the same request that saves it, and do not
  assign `ETag` yourself. Evidence: `EventSourcedRepositoryDepthShould` (a mismatched token is refused) and the
  transactional-inline sample's stale-token scenario. No conformance arm runs the overload per store; the
  per-store evidence is the expected-version arms.

## Evidence (conformance)

| Property | Proven by |
|---|---|
| Two tenants holding one aggregate id each see only their own events, all of them, and version independently | `TenantScopedLoad_MustNotSeeAnotherTenantsEvents`, `TenantScopedLoad_MustSeeItsOwnEvents`, `TenantPartitions_MustVersionTheSameAggregateIndependently` in the event-store conformance kit, inherited by every provider suite |
| Snapshot tenants cannot overwrite, discard or read each other's snapshots | `Should_Not_Let_Another_Tenants_Higher_Version_Overwrite_This_Tenant`, `Should_Not_Silently_Discard_A_Tenants_Save_Behind_Another_Tenants_Version`, `Should_Serve_Each_Tenant_Its_Own_Snapshot_For_A_Shared_Aggregate_Id` |
| A multi-tenant host over an event store that attests no tenant capability **refuses to start**, and one over a store that attests it **starts**, under both isolation strategies. Document providers (Cosmos DB, DynamoDB, Firestore, MongoDB) register under the single `IEventStore` contract and attest it, so they take the same gate. Order: an event or saga store (and, under row discrimination, a projection store) registered **after** `AddMultiTenancy` refuses to start, because the isolation that call applied does not cover it. Per store: at host start every registered tenant-owned store (event, snapshot, saga, projection and every other tenant-owned contract) is built in a scope, unwrapped through each `IStoreDecorator` to the store underneath, and refused unless the tenant-aware registration seam attested that store's type for its contract. So an unaware store beside an attested provider of the same contract refuses to start in either registration order and under either strategy, naming the contract and the store's type, where the per-contract marker alone used to admit it. A store that does I/O in its constructor does it at host start. The event-sourcing forwarding alias composed later is not a store and is admitted. Row discrimination with no store registered yet refuses at the call, naming the ordering | `RowDiscriminatorTenantCapabilityGuardShould`, `EventStoreTenantGateOrderAndStrategyShould` and `TenantCapabilityIsPerStoreShould` (each refusal arm paired with a start arm over a shipped or seam-registered provider under the same strategy, so a gate that refused everything would also fail; plus decorator-unwrapping and shadowed-registration arms) |
| A legacy-shaped document makes a load refuse and name the collection; a correctly keyed store still loads an absent aggregate as empty and writes it | the `{Provider}EventStoreLegacyKeyRefusalShould` pair per document store |
| The erasure probe answers `null` over a non-erasure inner and the decorator over an erasure-capable one | `IsolatingEventStoreDecoratorErasureProbeShould` |
| The snapshot is deleted before the tombstone, and a retry after a faulted snapshot delete destroys it | `ErasureDeletesTheSnapshotBeforeTheTombstoneShould` |
| After a completed erasure no payload-bearing snapshot of the erased aggregate is at rest, and another subject's or another tenant's snapshot is, for every shipped snapshot store and a host's own | `{Provider}SnapshotErasureAtRestShould` (ten stores, real engines), `ConsumerPlainSnapshotStoreErasureAtRestShould`, `ConsumerPlainSnapshotStoreRegisteredFirstErasureAtRestShould`, `SnapshotWriterAndErasureShareOneStoreShould` |
| An aggregate whose snapshots the erasure has no store to delete from fails by name and is not tombstoned; hosts with no snapshots keep erasing | `ErasureWithSnapshotsItCannotAddressShould` |
| Requested event store encryption and throughput metrics act on the store that is written through, in either registration order | `EventStoreDecoratorsReachTheWrittenStoreShould` |
| A recognised retry over an erased stream stages and notifies nothing; one over a live stream still does | `EventSourcedRepositoryErasedRepublicationShould` |
| A retained aggregate type survives erasure and is reported | `ARetainedAggregateSurvivesErasureShould` |
| A live subscription advances past a tombstone and still halts on an unresolvable event | `ErasedEventSubscriptionShould.DeliverEventsAppendedAfterAnErasedEvent`, `ErasedEventMarkerShould` |
| A rebuild through the documented host composition never hands an erased subject's event to the view builder, still hands another subject's, and completes | `SqlServerProjectionRebuildErasureEndToEndShould` (real SQL Server) |
| The same on the in-process rebuild service, while a corrupt non-erasure event still halts it | `ProjectionRebuildErasureShould`, `ProjectionPoisonHaltParityShould` |
| The rebuild writes the keys the apply path reads | `ProjectionRebuildKeyingShould` |
| A rebuild killed mid-run and restarted in a new process produces exactly the rows of an uninterrupted run and folds only what follows its checkpoint; a second process is refused while the first holds the lease and proceeds after it releases; a lost lease stops the first without checkpointing the page | `SqlServerProjectionRebuildDurabilityShould`, `PostgresProjectionRebuildDurabilityShould` (real databases and leader elections) |
| A holder that stalled at its clear past its lease, while another process rebuilt the destination, is refused at its clear and the other process's rows survive; another process reads an unfinished rebuild's progress through `GetStatusAsync` | `RefuseTheClearOfAHolderThatStalledPastItsLeaseAndKeepTheNewerRebuildsRows` and `ResumeAKilledRebuildAndProduceExactlyTheRowsOfAnUninterruptedRun` in `SqlServerProjectionRebuildDurabilityShould`, `PostgresProjectionRebuildDurabilityShould` |
| The same through the in-memory stores, and: rows written past the last checkpoint are skipped on resume, a rebuild removes rows the stream no longer produces and keeps retired keys retired, a run that bound while another cleared is refused, an unfinished rebuild of another scope does not block, a holder with an older tenure is refused at its clear, and immutable projections, including positional records, rebuild in place | `ProjectionRebuildDurabilityShould`, `ProjectionRebuildRefusesImmutableShould` |
| A clear under a token lower than the recorded one is refused and removes nothing; one under the recorded token, a newer one or none is applied; the fence is never read or counted as a row | `Refuse_a_clear_under_a_stale_fencing_token`, `Admit_a_clear_under_the_current_or_a_newer_fencing_token` in the positioned-projection conformance kit, all twelve store variants |
| A rebuild write under a token lower than the recorded one is refused as `Fenced` and writes nothing, for an insert and an advance; one under the recorded token or a newer one is applied and keeps the compare-and-set refusals | `Refuse_a_rebuild_write_under_a_stale_fencing_token`, `Admit_a_rebuild_write_under_the_current_or_a_newer_fencing_token` in the positioned-projection conformance kit, all twelve store variants |
| A rebuild write into a destination with no fence record is refused as `Fenced` and creates nothing, while the unfenced write into it is applied | `Refuse_a_rebuild_write_into_a_destination_with_no_fence_record` in the positioned-projection conformance kit, all twelve store variants |
| A host with no leader election refuses an in-place rebuild and leaves the destination unchanged unless `SingleHost` is set, and with it rebuilds and clears; a host with a leader election rebuilds without it | `ProjectionRebuildSingleHostShould`; the leased arms of `ProjectionRebuildDurabilityShould` |
| A holder that confirmed its lease, stalled before a page write, and woke after a second process resumed and released its progress and a third cleared the destination, is refused at its write; the third rebuild completes with exactly the rows of an uninterrupted run | `RefuseThePageWriteOfAHolderThatStalledPastANewerClearAndCompleteTheNewerRebuild` in `SqlServerProjectionRebuildDurabilityShould`, `PostgresProjectionRebuildDurabilityShould` |
| Resumed progress whose clear a newer clear undid is retired and the stream folded from the start; progress recorded on an older clear while this run cleared is replaced, and progress on a newer clear is never displaced; a destination a newer clear emptied before completion is not reported complete, and a re-run completes it | `RetireProgressWhoseClearWasUndoneAndRebuildFromTheStart`, `ReplaceProgressRecordedOnAnOlderClearWhileThisRunCleared`, `RefuseToReplaceProgressRecordedOnANewerClear`, `RefuseToReportCompleteADestinationANewerClearEmptied` in `ProjectionRebuildDurabilityShould` |
| The fence read returns the highest token a fenced clear recorded, and nothing before any | the fence arms of the positioned-projection conformance kit, all twelve store variants |
| The protocol is modelled: with the clear, the writes and completion fenced under the epoch, and lazy recovery, no reachable state holds a row missing a prefix or a Completed report over an incomplete destination, and a rebuild started after the stalls stop completes; unfenced writes, the writer's own token instead of the epoch, unfenced completion, an unfenced clear, and no recovery are each refuted by the checker | `spec/tla/ProjectionRebuildFence.tla` (`bash spec/tla/check-models.sh`) |
| A clear removes every live row and keeps every retirement marker, and the destination accepts a fresh insert afterwards | `Clear_removes_every_live_row_and_keeps_retirement`, `Accept_a_fresh_insert_after_a_clear` in the positioned-projection conformance kit |
| Recovery of an erased aggregate writes the re-fold or fails; it never reports success having written nothing | `ErasedProjectionRecoveryShould` |
| One store instance never offers both the transactional and the positioned contract | `ProjectionStoreCapabilityResolutionShould`, `SqlServerTransactionalAppendAtomicityShould.RejectGlobalPositionedWritesToTransactionalTables` |
| The destination kind is derived from the registered mode | `TransactionalInlineProjectionShould.DeriveTheDestinationKindFromTheRegisteredMode` |

## Personal data at rest, by persistence path

**With crypto-shredding registered, a `[PersonalData]` member written through the event store or the
snapshot store is encrypted, or the write and the host are refused by name, or the host declared that type
as stored unencrypted.** The projection store and the paths outside this package do not encrypt on that
attribute.

| Persistence path | With crypto-shredding registered, is a `[PersonalData]` member encrypted at rest? | If it is not | Evidence |
|---|---|---|---|
| Event store, member is a writable `string` or `byte[]` on a type with a `[DataSubjectId]` member | **Yes, per data subject.** Destroying the subject's key makes it unreadable | n/a | `EncryptAPersonalMember_OfAnEventThatNamesItsDataSubject`, `EncryptThroughAStoreOfTheHostsOwn_RegisteredBeforeEventSourcing`; control `StoreThePersonalMemberInTheClear_WhenNoEncryptionWasAskedFor` |
| Event store, type carries `[PersonalData]` and no `[DataSubjectId]` | No: there is no subject key | **Refused at start-up** for a registered event type and **refused at the write**, naming type and member. Accepted per type by `StorePersonalDataUnencrypted<T>()` | `RefuseTheHostAtStartUp_NamingARegisteredEventTypeAndItsMember`, `RefuseTheWrite_OfAPersonalMemberOnATypeThatNamesNoDataSubject`, `StoreItInTheClear_WhenTheHostDeclaredThatTypeAsStoredUnencrypted`, `KeepRefusingAnotherType_ThanTheOneTheHostDeclared` |
| Event store, member is not a writable `string` or `byte[]` (a number, a date, a nested object, a collection, no setter) | No: it cannot hold ciphertext | Same refusal and the same per-type acceptance | `RefuseTheWrite_OfAPersonalMemberThatCannotHoldCiphertext`, the start-up arm above |
| Event store, type with no `[PersonalData]` member | Nothing to encrypt; stored byte for byte as given | n/a | `StoreAnEventWithNoPersonalDataExactlyAsItWasGiven` |
| Event metadata | **No.** Metadata is not inspected | Not refused. Keep personal data out of event metadata | UNVERIFIED by an arm; read from `EncryptingEventStoreDecorator` |
| Snapshot store | **Yes, whole payload, one configured key** (not per subject) | A snapshot store registered after encryption was requested is **refused at start-up** | `EncryptASnapshot_AndReadItBack`, `ReadASnapshotStoredBeforeEncryptionWasRequested`, `RefuseTheHostAtStartUp_WhenTheSnapshotStoreWasRegisteredAfterEncryptionWasRequested`; control `StoreASnapshotInTheClear_WhenNoEncryptionWasAskedFor` |
| Outbox payload, inbox payload | **Yes, whole payload, one configured key** (not per subject) | A registered store left unwrapped is **refused at start-up** | `ShapeBOutboxEncryptionAtRestShould`, `ShapeBInboxEncryptionAtRestShould` |
| Outbox headers and message type, inbox metadata | **No** | Not refused. Keep personal data out of headers | UNVERIFIED by an arm; read from the two decorators |
| Projection store | **No**, with or without `AddProjectionEncryption<T>()`: that selects `[EncryptedField]` and `[Sensitive]` members only | **Not refused. Stored in the clear, silently.** Add `[EncryptedField]` to the member | `LeaveAPersonalDataOnlyProjectionMemberInTheClear_BecauseProjectionEncryptionSelectsEncryptedField` |
| Saga state, dead-letter stores, scheduled messages, cached handler results, claim-check payloads, materialized views, messages sent to a broker | **No** | **Not refused. Stored in the clear, silently** | UNVERIFIED by an arm on these paths; read from the stores, none of which reads the attribute |

Arms: `PersonalDataIsNeverStoredUnencryptedSilentlyShould`; natively,
`tests/harnesses/PersonalDataEncryptionAotProbe`. Seams: `Encryption/Decorators/EncryptingEventStoreDecorator.cs`
(`EncryptSubjectFieldsAsync`), `DependencyInjection/CryptoShreddingWiringValidator.cs`,
`Snapshots/Security/ProviderSnapshotEncryptor.cs`.

## Cosmos DB event-store change feed: delivery and checkpoint

**At-least-once. A stop at any point redelivers from the start of the last page whose final event had not
yet been handed to the consumer; it never resumes past an event that was not handed over.** A feed page's
continuation token resumes after the whole page, and every event of the page carries it. The subscription
(`CosmosDbEventStoreChangeFeedSubscription`) hands events over in whatever groups its internal channel holds,
which can end mid-page, so it checkpoints a page's token only once the page's last event has been handed
over: the producer marks that event, and the consumer side advances the checkpoint on it alone. Handlers
must be idempotent; the duplicate window is one page.

Evidence: `CosmosDbEventStoreChangeFeedPageCheckpointShould` (no checkpoint after two of a page's three
events, exactly one after the third; only the last event of a page is marked, including when the page ends
in a framework bookkeeping document). Unit-level, over doubles of the feed and the checkpoint store, and
mutant-proven on both sides. UNVERIFIED against the Cosmos emulator or the service: no arm there stops
mid-page, because whether a group ends mid-page there depends on timing.

An event read from `ReadChangesAsync` exposes the page's token in `ContinuationToken`. A consumer that
checkpoints for itself must use it only after the last event carrying that token.

## Known gaps

- **With eventually-consistent staging, a process that stops between the event append and the outbox
  staging loses the integration event, and nothing durable records that one was owed.** The domain events
  are stored; the integration events raised with them are never staged and never published. This is the
  strategy `Auto` selects whenever an outbox store is registered without a store and event store that
  share a transaction, so it is the default for most compositions. The repository remembers an owed
  staging only in process memory (at most 1,024 operations), which is what lets a retry in the SAME
  process stage without re-appending; a restart forgets it. An owed staging whose admission has expired is
  also never dropped from that memory and counts against the 1,024 until the process restarts. Arms:
  `EventuallyConsistentStagingRecoveryShould` and `EventSourcedRepositoryDisposedOutboxStoreShould` hold
  the in-process half (a failed staging is never taken for success and the retry does not re-append). No
  arm kills a process between the two writes: the loss is established by reading, not by a run. A host
  that cannot accept it must use transactional staging (SQL Server, or the in-memory stores for tests),
  or reconcile integration events against the event stream itself.
- **Which isolation kind each projection provider declares is not asserted by any test.** A provider
  changing its declaration would not redden anything.
- **The snapshot-before-tombstone ordering is not exercised against a real engine dying between two
  statements.** The arms bind the contributor's ordering and resume behaviour, which are
  provider-independent. The in-memory store holds one lock across its erase and so cannot witness the
  fault.
- **A resurrected snapshot is ignored, not removed.** It survives at rest until a later erasure pass or
  the store's own retention removes it; neither is guaranteed to run.
- **Snapshot payloads are encrypted whole, never per data subject.** With crypto-shredding registered the
  snapshot store is wrapped and each payload is encrypted under the one configured key
  (`Snapshots/Security/ProviderSnapshotEncryptor.cs`). Destroying a subject's key therefore does nothing to
  a snapshot: the erasure's delete is the only thing that removes the subject's state from the snapshot
  store. Snapshot metadata is not encrypted.
- **A snapshot written somewhere other than the registered snapshot store is not erased.** The erasure
  deletes from the one store the host registered. A host whose own snapshot manager writes to a second
  place while a store is registered is not detected: the registered store is addressed, and the other
  copy stays. **Consumer obligation:** write snapshots only through the registered `ISnapshotStore`.
- **A snapshot store of your own that keys on the raw ambient tenant is not erased in a host with no
  tenancy configured.** There a save runs with no ambient tenant, while the erasure runs inside a scope
  that names the default tenant. `ITenantContext` resolves the same term for both, which is what every
  shipped store keys on. A store that reads `TenantContextHolder.Current` instead writes under one key and
  is asked to delete another: the delete removes nothing and the erasure completes. **Consumer
  obligation:** take the tenant term from the injected `ITenantContext`.
- **Nothing rewrites what an earlier version stored.** Events and snapshots stored unencrypted or
  uncompressed because a decorator was not on the written path stay as they were written, and a snapshot
  left behind by an erasure that completed before the store was visible to it stays until it is deleted.
- **The outbox is not purged by erasure.** Messages an earlier successful attempt staged before the erasure
  still drain and carry pre-erasure payloads.
- **A `KeyedBy` projection is not cleared by erasure**, and cannot be by replay: which rows a subject
  contributed to is a fact about the events that produced each row. Treat one carrying personal data as
  needing your own erasure mechanism.
- **A batch read before the erasure and applied after the clear can reintroduce the payload.** The window
  is the batches in flight at erasure time. Re-run the per-aggregate call, or quiesce the processor.
- **A selective (category-scoped) erasure clears no projection**: event-store erasure is whole-aggregate
  and refuses such a request, and every persisted read model is reported unreached.
- **No projection-store read returns a store key.** Every read returns `TProjection`, and nothing obliges
  a projection type to carry its own id.
- **Tiered (hot/cold) erasure covers the hot tier only.** Startup validation rejects a host that enables
  both cold-tier archival and erasure; a host composed without `IHost` rejects it when the erasure
  contributor is first resolved.
- **Under tenant sharding, only the event store routes by shard; the saga store routes only with a resolver
  the consumer supplies.** No snapshot, projection, outbox or inbox store routes by shard, and no provider
  ships an `ITenantStoreResolver<ISagaStore>`. The Elasticsearch and OpenSearch projection resolvers are
  registered but nothing consumes them: `Sharding/TenantRoutingProjectionStore.cs` is never registered. With
  `AddMultiTenancy` and the sharding strategy, startup refuses any tenant-owned store that does not declare
  `ITenantShardRoutedStore`, naming it, so these stores cannot be composed into a sharded host silently. A
  host that calls `EnableTenantSharding` without `AddMultiTenancy` is not checked.
- **The shard map is read as fixed.** Routed stores cache one store per shard id for the life of the
  process, so a changed connection string for an existing shard id is not observed, and moving a tenant to
  another shard leaves its existing rows where they were written.
- **Event-store erasure is refused under tenant sharding.** The routing store does not route an erase to
  the subject's shard, so startup validation rejects a host that enables both, and the failure names
  sharding (`DependencyInjection/ShardingErasureGuard.cs`). The cold-tier gate does not probe a sharded
  host's routing store, so a partly composed sharding host is not reported as a resolution error instead.
- **A cold store is refused under multi-tenancy.** No cold-store registration attests a tenant capability,
  so a multi-tenant host that registers one fails at startup naming `IColdEventStore`.
- **Relational snapshot rows written under the earlier empty-string untenanted encoding are not found**
  on SQL Server, PostgreSQL and Oracle; the aggregate rebuilds from events. Run the snapshot sentinel
  migration script shipped with the provider package. SQLite reconciles on first use: it adds the tenant
  column to a table that lacks one, converges empty-string rows onto the sentinel, and refuses at startup,
  naming the table and aggregate, when both encodings exist for one aggregate. That reconciliation needs
  table-creation rights; a centrally provisioned schema must be re-provisioned.
- **A single-tenant deployment can hold its own rows under both `__untenanted__` and `__default__`.** A
  read under one does not find rows under the other. SQLite converges them at store construction when
  `TenantContextOptions.RequireTenant` indicates single-tenant mode; SQL Server, PostgreSQL and Oracle do
  not, because a static script cannot enforce that it runs only on a single-tenant host.
- **Shard readiness is a bounded read**, not schema or write validation. A successful empty relational
  read does not prove existing rows, write columns, snapshots or projections are usable, and empty
  schemaless namespaces prove nothing about event fields.

---

# Architecture — Atomic Append

## Guarantee

**An append is all-or-nothing, on every provider.** `IEventStore.AppendAsync` commits every event in the
batch or none. A batch larger than the provider can write atomically is refused before any write with
`EventBatchTooLargeException`, carrying `ActualCount` and `MaxBatchSize`.

**Falsifiable form:** appending `limit + 1` events to an empty stream leaves it empty and raises
`EventBatchTooLargeException`; appending exactly `limit` succeeds. A provider with no limit commits any
size whole or not at all.

A torn prefix would be undetectable: no read distinguishes a stream that stopped early from one never
written further.

## How it is achieved (the seam)

| Provider | Atomic limit | Seam |
| --- | --- | --- |
| DynamoDB | 100 (`TransactWriteItems`) | `DynamoDbEventStore.AppendAsync` |
| Cosmos DB | 100 (`TransactionalBatch`) | `CosmosDbEventStore.AppendAsync` |
| Firestore | 500, lowerable via `MaxBatchSize` | `FirestoreEventStore.AppendAsync` |
| SQL Server, PostgreSQL, Oracle, SQLite, MongoDB, Redis, in-memory | none — one transaction (Redis: one Lua script) | provider `AppendAsync` |

The limit is enforced at the boundary, so each provider's transactional path only receives a batch it can
commit in one operation. There is no non-atomic opt-out on any provider. A single-event append uses a plain
conditional write, which is atomic by itself.

## Evidence (conformance)

`EventStoreConformanceTestKit.AppendAsync_AboveTheAtomicLimit_ShouldRefuseWholeOrAppendAtomically`, run by
every provider suite. A provider declares its ceiling through the kit's atomic-limit hook and the arm holds
it to that answer: refuse above the ceiling with the stream untouched, or append any size when none is
declared. It appends exactly the limit first, so a store that cannot write a large batch at all cannot pass
for the wrong reason.

## Consumer obligations

- Split large appends yourself; the exception carries the counts.
- Do not retry the refusal unchanged. It derives from `ArgumentOutOfRangeException` and the identical call
  cannot succeed.

## Known gaps

None known for atomicity itself.

---

# Architecture — Append Reporting

## Guarantee

**An append is reported successful if and only if its events are durably present.** `AppendAsync`
returns success exactly when records carrying this call's event identifiers are in the stream, including
when an earlier attempt by the same caller put them there, and returns a concurrency conflict exactly when
the targeted version was taken by somebody else.

**Falsifiable form:** append one event to a new stream, then present the same event, with the same
identifier, at the same expected version again. The second call reports success and the stream holds
exactly one event.

Reporting a conflict for an append that is already present is a duplicate generator: the documented
response to a conflict is reload-and-retry, which appends the business event again at the next version,
where no uniqueness key catches it. A lost acknowledgement (connection reset, command timeout) produces
this state without any concurrency.

## How it is achieved (the seam)

Before classifying a failure, the store asks which records are present by identity. It asks before the
write, when the version has already moved (an earlier invocation committed), and after a failed write
(this invocation committed and lost its acknowledgement). The probe witnesses the **last** event of the
batch, because events are written in version order. Firestore reads the slot after the expected version
inside its transaction and compares stored identifiers there (`FirestoreEventStore.AppendAsync`). SQL Server
probes after a failed write (`SqlServerEventStore.AppendAsync`). DynamoDB uses the service's own
idempotency: a deterministic `ClientRequestToken` on `TransactWriteItems`, derived from the stream, the
expected version and the first event identifier. Redis records each append's identity in a companion
sorted set inside the same Lua script, because a stream offers no keyed read by event identifier.

**The property this rests on.** The store is append-only: once a row carrying event identifier `e`
exists, it exists in every later state. So a probe read outside the write transaction can only be stale in
the direction that yields a conflict. Erasure, retention trimming and compaction must preserve or remove
event identifiers and never reassign them.

## Evidence (conformance)

`EventStoreConformanceTestKit.ReAppendingTheSameEventsReportsSuccessAndDoesNotDuplicate`, wired by every
provider suite and run against real infrastructure. It asserts both success and exactly one stored event.

## Consumer obligations

- An event identifier names a business event, not an attempt. Retry with the same identifier.
- A caller that mints a fresh identifier per attempt gets a conflict on retry and must be idempotent
  downstream.
- Never reuse an identifier for a different business event: the store will report success and not write
  the second event.

## Known gaps

- **Redis recognises a retry only within a bounded window**: a retry of any of a stream's last
  `RedisEventStoreOptions.RetryRecognitionWindow` appends (default 64). An older retry is reported as a
  conflict. The other stores probe the events themselves and have no bound.

---

# Architecture — Stored Message Identity

## Guarantee

**One identity, declared once, used by every path that names the message.** A message type declares its
name with `[MessageName("...")]`; that name is the event store's event-type column, the outbox
`MessageType`, and the CloudEvents `type`.

- **A stored event resolves if and only if its type declares the stored name, or an alias for it, and
  that type was registered.** Namespace, assembly and version changes are not observable in stored
  identity.
- **Two registered types claiming one name are refused at registration.** Uniqueness holds over the
  registered set only (see Known gaps).
- **A message type with no declared name cannot be registered.** There is no derived fallback.
- **A stream is addressed by a declared aggregate name and an invariant-formatted key.** An
  `AggregateRoot<TKey>` reports its `[StreamName]` as `AggregateType`; its stream key is the id formatted
  with the invariant culture (`string` as is, otherwise `IFormattable`). `AddRepository` refuses an
  aggregate with no declared name, or a key type that is neither. `[MessageName]` names a MESSAGE and does
  not name a stream: an aggregate is never dispatched or serialized as itself, so it never joined the
  message-type registry and never received that attribute's uniqueness guarantee.
- **A repository addresses exactly ONE stream category, fixed by the type it was registered for, and
  refuses any instance that reports a different one.** The category is resolved once from
  `typeof(TAggregate)`; an instance reporting another — a subclass declaring its own `[StreamName]`, or a
  registered factory returning a subtype — is refused at the operation that presents it, rather than
  having its events written under a category no read through that repository would address. **The
  refusal, not the property, is what provides this.** `AggregateType` resolves from the instance's runtime
  type and the attribute is not inherited, so a subclass genuinely reports its own category; making the
  property non-virtual prevents another SOURCE being substituted and does not make the value uniform
  across a hierarchy.
  - **Consumer obligation:** a type implementing `IAggregateSnapshotSupport` directly supplies its own
    category and is responsible for the guarantees that attribute's validation would otherwise establish —
    non-empty, within the length bound, letters and digits at both boundaries.
    `StreamNameAttribute.ThrowIfNotAddressable` is public so that obligation can be discharged, and the
    repository applies it to the first category such a type reports.
  - **Known gap:** events written under a category before this refusal existed are not repaired by it. A
    key whose events sit under an unaddressed category reads as empty, and recovering them is a migration
    rather than a retry.
  - Conformance: `SubtypeStreamCategoryShould`. **UNVERIFIED at the property-based and model-checked
    rungs** — the arms that pass are sampling-class and say nothing about the state space.

Fault model: crash-stop processes, N instances at mixed build versions, one shared store. Every clause
holds for every reader at every build currently or recently deployed, which is why a rename takes two
deployments.

## How it is achieved (the seam)

- `MessageNameHelper.GetName(Type)` (`src/Dispatch/Excalibur.Dispatch.Abstractions/MessageNameHelper.cs`)
  is the single source of the declared name and throws when a type declares none. Every writer uses it.
- `EventTypeRegistry.Register(Type)` requires the declared name and refuses a second type claiming it.
  Aliases are indexed for reading only, so writes always use the canonical name.
- `EventTypeRegistry.ResolveType(string)` is an exact lookup.
- CloudEvents `type` is the declared name at emit, except on a receive-then-re-emit round trip, where the
  inbound type is preserved (`CloudEventEnvelopeConverter`).

## Consumer obligations

- Declare a name on every registered event type and choose it once, e.g.
  `<Publisher>.<BoundedContext>.<EventName>`. Never put a version in it.
- **Rename in two deployments.** Never write a name some live reader cannot resolve:

  ```
  Phase 1   [MessageName("old")]  [MessageNameAlias("new")]     deploy everywhere, wait for full rollout
  Phase 2   [MessageName("new")]  [MessageNameAlias("old")]
  ```

  A one-step rename makes new instances write a name old instances cannot read, and rolling back strands
  everything the new build wrote.
- Keep every retired name as an alias forever, and do not reuse a name across types or packages.

## Evidence (conformance)

`StableEventTypeIdentityShould` RED-detects each registry clause (unnamed type, two types on one name, an
alias leaking into writes, a name needing escaping) and checks that an unregistered type is still refused
with assembly scanning off. `DeclaredStreamIdentityShould` binds the stream-addressing clause.

## Known gaps

- **Uniqueness is not enforced across unregistered types.** Writers ask the type for its name without
  consulting the registry, so two types declaring one name, only one registered, write identical bytes and
  both read back as the registered one.
- **Audit labels fall back to the simple type name** when a request type declares no name, because an
  audited request passes no registration seam. Renaming such a type records two labels.
- **An unresolvable stored event halts the projection that reads it** and is retried; skipping it would
  corrupt an accumulating view.

---

# Architecture — Event Resolution

## Guarantee

**Every reader of the event store hands its consumer the same shape for the same stored event.** For a
stored event `e` and upcasting configuration `U`, the repository, `AsyncProjectionProcessingHost`,
`GlobalStreamProjectionHost<TState>`, projection rebuild, projection recovery, the ephemeral engine,
`MaterializedViewProcessor` and `EventStoreLiveSubscription` all produce `resolve(e, U)`. An upcaster that
returns something other than an `IDomainEvent` fails the read.

**Every stored payload is the host serializer's encoding, whichever provider stores it.** An
`IEventStore` receives `EventData` and persists its payload, metadata, type name and timestamp byte for
byte; no provider serializes. The repository, the workflow journal and every other framework writer
build `EventData` through one `EventDataEncoder`, constructed from the host's `IEventSerializer` (the
serializer every reader above decodes with) and the type-info resolver `AddAotEventSerializer`
registers. An event type that resolver does not declare is refused before anything is appended.

## How it is achieved (the seam)

`StoredEventResolver.Resolve` (`StoredEventResolver.cs`) is the one path from a `StoredEvent` to a domain
event: erasure check, type resolution, deserialization, upcast. It returns null exactly for a tombstone,
and each reader decides what a tombstone means for it. `UpcastingOptions.EnableAutoUpcastOnReplay` is the
single switch; there is no per-aggregate switch.

`EventDataEncoder.Encode` (`src/Excalibur/Excalibur.EventSourcing.Abstractions/EventDataEncoder.cs`) is the
one path from a domain event to stored bytes: declared name, resolver check, `IEventSerializer.SerializeEvent`,
and canonical-JSON metadata. `AddEventSourcing` registers one encoder per host; `EventSourcedRepository`
encodes every pending event before it appends or stages anything, so a refused event leaves nothing
written.

## Evidence (conformance)

`EveryReaderUpcastsShould` stores one V1 event in a real container with one V1-to-V2 upcaster and reads it
through each of the eight readers, asserting V2 arrives; making the resolver skip the upcast reddens all
eight. Its liveness arm turns the switch off and asserts the stored shape survives, and another arm asserts
a non-event upcast result is refused.

`EventSerializationAboveTheStoreShould` saves through a repository over a store built with no serializer
and a host serializer that prefixes a byte no JSON encoding produces: the stored payload carries that byte
and the aggregate reloads. Its encoder arms assert the payload is the serializer's output, an undeclared
event type or metadata value type is refused, metadata is byte-identical with and without a resolver, and
an undeclared event saved through the registered repository writes nothing (with a liveness arm for a
declared one). `EventStoresWriteWithTheConfiguredEventSerializerShould` (in-memory and a real SQLite file)
and `RedisEventStoreWritesWithTheConfiguredEventSerializerShould` (a real Redis container) append through
the registered encoder and assert the same byte.

`StoredPayloadCompatibilityShould` binds compatibility with events already stored. Its fixtures are rows
SQL Server, PostgreSQL, Oracle and SQLite each wrote, against a real database, while each provider still
serialized its own events, with and without a resolver. Against the same real databases, the read arm puts
those bytes back and loads the aggregate through the repository, and the write arm encodes the same events
through the registered encoder and asserts every stored payload, metadata blob, type name and timestamp
equals the captured row. The document stores (MongoDB, Redis, Cosmos DB, DynamoDB, Firestore) have no
captured-row fixture.

## Consumer obligations

- Keep every old event CLR type registered while events of that shape are stored: upcasting is
  object-to-object.

## Known gaps

- Upcasting runs on every read; nothing writes the upcast shape back.
- A caller that appends to `IEventStore` directly supplies the bytes. Encoding them with anything other than
  the registered `EventDataEncoder` (or the host's serializer) writes events the readers cannot decode; the
  store cannot tell.
- Metadata is always canonical JSON, because `IEventSerializer` has no metadata member.

---

# Architecture — Global Stream Ordering

## Guarantee

**Stated so it can be falsified.** At every instant, the set of committed global positions is a
contiguous prefix `1..k`, and every reader that advances a checkpoint does so only over a contiguous run
of positions.

**Test:** append an event and note its position; force a second append to abort after it has allocated;
append a third. The third event's position is the first plus one. An identity column or sequence gives the
first plus two.

Every reader that writes a checkpoint (`AsyncProjectionProcessingHost`, `GlobalStreamProjectionHost`, `MaterializedViewProcessor`, `ProjectionRebuildService`) walks each page through one shared loop, `Projections/GlobalStreamPageLoop.cs`: it applies the contiguity rule (`Queries/GlobalStreamContiguity.cs`), covers an erasure tombstone without applying it, halts at the first event that cannot be applied, and returns the one position the caller's checkpoint may advance to. A gap above a caller's bound does not hold the walk; an unordered page throws before anything is applied; a cancellation raised by the apply step itself is a failed apply that is retried, not a shutdown. Evidence: `GlobalStreamPageLoopShould`, `GlobalStreamProjectionHostContiguityShould`, `ProjectionRebuildContiguityShould`, `ProjectionPoisonHaltParityShould`.

Density alone does not make delivery safe. A scan `WHERE Position > @cp ORDER BY Position` that is not
atomic with respect to concurrent commits can pass a slot while it is uncommitted and later return a
higher position that committed meanwhile; a high-water mark advanced past it never redelivers the skipped
event. Under statement-level snapshot semantics (SQL Server with `READ_COMMITTED_SNAPSHOT` on; PostgreSQL
and Oracle READ COMMITTED) the scan is atomic. Under SQL Server's locking READ COMMITTED, the self-hosted
default, it is not. The defence below does not depend on the isolation configuration.

| | property | falsifiable statement | how it holds |
|---|---|---|---|
| **S1** | density | `committed` is a contiguous prefix `1..k` | transactional allocation, commit-ordered visibility, positions never deleted |
| **S2** | uniqueness | no position hosts two rows | `PRIMARY KEY CLUSTERED (Position)`, independently of the counter lock |
| **S3** | no rewind | a checkpoint never decreases | negative or descending proposals throw before storage access; the advance is an atomic compare-and-set |
| **S4** | no silent skip | no committed event stays undelivered below a checkpoint | the contiguous read below |
| **S5** | replay honesty | `IsReplay = true` iff the delivery is a deliberate re-fold (rebuild, recovery, on-demand build); the live subscription never sets it | the re-fold paths pass `true` and the live host passes `false` |
| **S6** | causal delivery | if `e1` happens-before `e2`, every projection applies `e1` first | allocation is serialised to commit (see below); **UNVERIFIED** |
| **L1** | allocation liveness | every allocated block is committed or returned, and the counter lock is released | the allocation is inside the appending transaction |
| **L2** | delivery liveness | every committed event is eventually delivered to every subscription | the contiguous read makes progress once the in-flight append resolves |
| **E1** | handler effect delivery | **at-least-once.** Duplicate window after a crash: at most `CheckpointInterval + BatchSize - 1` events (599 at the defaults of 100 and 500), because a whole page is applied before the checkpoint threshold is tested. If the checkpoint store refuses writes the host rewinds to its last durable mark, holding the span to one page. A second concurrent reader widens it to that reader's unchecked span | handlers with effects outside projection state must be idempotent on the event identifier. `IsReplay` is `false` on a crash redelivery and is not a deduplication signal |

**S6 rests on mutual exclusion, not density.** A total, dense order does not by itself give causal
delivery: if writer B reserves position 1, writer A commits `e1` at 2, and B derives `e2` from `e1` and
commits it at 1, ascending consumption applies `e2` first. Here allocation is serialised to commit, so
allocation order equals commit order and that interleaving is unreachable. No test observes causal order,
and no count of positions can.

**Obligations a sparse or partitioned design would take on.** Any proposal to drop the counter or
re-scope positions (per partition, tenant or bucket) must state how it keeps S4 (a read protocol whose
bound has visible committed contents), S5 (a replay boundary taken from a freshly read committed head, not
a watermark), S6 (causal order implies position order) and a liveness rule that eventually commits or
fences every reservation. A watermark alone provides none of these.

### Inline projections and the subscription roster

`.Inline()` does not add a second writer. A save drives the same ordered processor and waits for it to
reach the save's committed position, so each projection row still has one writer and S1-S6 apply.

| | property | falsifiable statement | how it holds |
|---|---|---|---|
| **S7** | inline receipt and read verdict | `SaveResult.Projections == Attested` means every required `Inline` projection was observed at or past `SessionToken` against the durable roster as read at that moment. `ProjectionRead.Freshness == Fresh` additionally means that, re-read after the data read, the roster identity, the member's `BindingId`, its destination and `Position >= SessionToken` all still hold; any change yields `BoundExpired` | `ProjectionAttestation` carries roster identity, covered keys and binding ids (`AsyncProjectionProcessingHost`); `ProjectionSessionReader` takes its own witness, reads, then compares, defaulting to `BoundExpired` |
| **S8** | behind is reported, never thrown | a save that cannot establish S7 returns `SaveResult.Projections == BoundExpired` with its events already committed, and logs at Warning (Error for a store that reports no positions) | every non-caught-up exit returns `BoundExpired` |
| **L3** | inline completion is independent of unrelated projections | one cursor per registration; a page read is shared only by registrations at the same durable cursor (`AsyncProjectionProcessingHost.cs:445`), so a stuck projection neither holds back a healthy one nor is handed a page past its own gap | grouping is recomputed from durable cursors on every page |

**The roster is a property of the subscription, not of the process.** The required set for an
attestation is the union of local registrations that consume a committed event type and every durable
roster member this process does not host. A member that is not hosted here cannot be attested here, so the
save reports `BoundExpired`. Adding a projection binds that member alone and folds it from zero; removing,
renaming or moving one affects only that member; `ReleaseSubscriptionMemberAsync` retires a member and its
checkpoint in one durable step. Changing scope or revision still changes every member's fingerprint.

`IProjectionProcessor.ProcessPendingAsync` reads the same roster (`InlineProjectionCoordinator`) and
reports `ProjectionProcessingOutcome.Halted` with `ProjectionHaltReason.SubscriptionMembersNotHosted` while
the subscription binds a member this process does not host. That halt is terminal here: drive the processor
in the deployment that hosts the member.

Only `ProjectionHaltReason.PrefixUnavailable` (the next contiguous prefix is not readable yet) is retried
inside a save's budget. `ProjectionFaulted`, `EventUndeserializable` and `CheckpointWriteFailed` are not
retried.

## How it is achieved (the seam)

Positions come from a single counter row updated **inside the appending transaction**:

| Provider | Seam | Mechanism | Same command as the insert? |
|---|---|---|---|
| SQL Server | `AllocateAndInsertEventsRequest.cs` | `UPDATE ... WITH (ROWLOCK) SET @First = Value + 1, Value = Value + @AllocCount` | yes |
| PostgreSQL | `AllocateAndInsertEventsRequest.cs` | `UPDATE ... RETURNING` in a data-modifying CTE | yes |
| Oracle | `OracleEventStore.cs` | PL/SQL `UPDATE ... RETURNING ... INTO` | no: the insert uses array binding, which would repeat the allocation per row |
| SQLite | `SqliteEventStore.cs` | `UPDATE ... RETURNING` | no: in-process and already writer-serialised, so there is no window to narrow |
| In-memory | `InMemoryEventStore.cs` | `Interlocked.Add` under the append lock | n/a |

The increment rolls back with the transaction, so an aborted append consumes nothing, and the row lock is
held to commit, so allocation order is commit order. A multi-event append allocates its block in one
update. Outbox staging runs before the allocation, so staging round trips are not spent holding the
counter row.

### Which stores report a position, and on which paths

A global position is reported only by a store that measured one, and the same event reports the same
value on every path. The global-stream read returns `PositionedEvent`, whose constructor rejects a
position below 1, so a value on that path is always measured. `StoredEvent.GlobalPosition` is `long?`:
it carries the store's position where the store has one and is `null` where it does not. `0` is never
reported for an event; it is only the cursor value meaning "nothing delivered yet".

| Store | `AppendResult` positions | `StoredEvent.GlobalPosition` on per-aggregate reads | `IGlobalStreamQuery` |
|---|---|---|---|
| SQL Server, PostgreSQL, Oracle, SQLite, in-memory | the allocated block | the allocated position, on every per-aggregate read (`LoadAsync`, the stream reader where the store has one, the transactional-projection history) | yes |
| MongoDB | `null` | `null` | no |
| Cosmos DB, DynamoDB, Firestore, Redis | `null` | `null` | no |

MongoDB reserves a block from a counter document before it writes the events, so two writers can commit
their blocks in the opposite order. The numbers are not a commit-ordered prefix, so it does not offer them
as global positions; the counter only anchors an append's identity for the idempotent-retry check.

**Evidence:** `EventStoreConformanceTestKit.LoadAsync_ShouldReportThePositionTheAppendReported` (every
provider suite), `MongoDbEventStoreCommitOutcomeShould`.

**Recovery over a positioned projection needs a position.** `ProjectionRecoveryService` writes the highest
position it folded so the live processor can advance the row afterwards. When a folded event has no
position (the store reports none), recovery throws before it writes anything, naming the store; it never
writes a row with no position. Evidence: `ProjectionRecoveryPositionShould`.

**The contiguous read.** `ContiguousGlobalStreamQuery` (`Queries/ContiguousGlobalStreamQuery.cs`)
decorates `IGlobalStreamQuery` and delivers only the contiguous run starting at the caller's position + 1,
stopping at the first gap. Because committed positions are a contiguous prefix, a missing position belongs
to an append still in flight, so stopping defers events rather than dropping them. Every provider that
assigns global positions registers it: SQL Server
(`EventSourcingBuilderSqlServerExtensions.cs:368`), PostgreSQL
(`EventSourcingBuilderPostgresExtensions.cs:213`), Oracle
(`OracleEventSourcingServiceCollectionExtensions.cs:73`), SQLite
(`SqliteEventSourcingServiceCollectionExtensions.cs:191`) and in-memory
(`InMemoryEventSourcingServiceCollectionExtensions.cs:88`). It is registered with `TryAdd`, so a host
that registers its own `IGlobalStreamQuery` first replaces it. Each projection host therefore applies
the same rule (`Queries/GlobalStreamContiguity.cs`) before it advances its checkpoint:
`AsyncProjectionProcessingHost` refuses a gapped page, `GlobalStreamProjectionHost` and
`MaterializedViewProcessor` cut the page at its first missing position, and `ProjectionRebuildService`
cuts its replay pages the same way, so a rebuild over a missing position fails instead of completing.

**Positions are allocated on every append, whether or not a global reader is registered.** "A global
reader is registered" is a property of one process's container while the database is shared by every
writer; an append made without a position would be invisible to every global reader forever. An
application that uses aggregates only therefore still pays the serialised append interval.

**A permanent gap stalls rather than skips, and the stall is reported.** A gap that persists longer than
`ProjectionHealthCheckOptions.GlobalStreamGapWindow` (default one minute, `ProjectionHealthCheckOptions.cs:50`)
reports the subscription Degraded, naming the position it waits on. A single short gap is the normal
signature of an append in flight and is not reported. The window must exceed one polling interval.

**Archival preserves positions.** On SQL Server and PostgreSQL, archival tombstones a row (payload moved to
cold storage, `ArchivedAt` stamped) and never deletes it, so the position survives. `ArchivedAt`
distinguishes an archived payload (retrievable) from an erased one (gone). `TieredEventStoreDecorator`
restores archived payloads on `IEventStore.LoadAsync`; global-stream readers composed with a cold store use
`TieredGlobalStreamQuery`.

## Evidence (conformance)

| Property | Arm |
|---|---|
| An aborted append burns no position (PostgreSQL, Oracle, SQLite, each with a same-version race whose loser fails after allocating) | `PostgresGlobalStreamPositionShould`, `OracleGlobalStreamPositionShould`, `SqliteGlobalStreamPositionShould` |
| Distinct ascending positions; paging never repeats or skips | `InMemoryGlobalStreamQueryShould` |
| Archived payloads are restored and erased ones are not | `TieredEventStoreDecoratorShould` |
| A persisting gap reports Degraded and clears on a contiguous read; a gap's first-seen instant is not re-stamped | `ProjectionHealthCheckShould` |
| A roster member this host does not host is not attested | `CooperativeProjectionProcessingShould.AdmitAnAddedProjectionButRefuseToAttestItFromAHostThatDoesNotHostIt` |
| The pull API halts on an unhosted roster member and reports caught-up with an empty roster | `InlineCompletionConsultsTheRosterShould.RefuseCaughtUpWithNoLocalProjectionWhileTheRosterHasAnUnhostedMember`, `InlineCompletionConsultsTheRosterShould.StillReportCaughtUpWithNoLocalProjectionWhenTheRosterIsEmpty` |
| Per-registration cursors and transient-prefix retry | `PerProjectionCursorShould` |
| No host advances its checkpoint past a gap when the contiguity decorator is displaced; a contiguous stream still advances | `ProjectionCheckpointContiguityShould`, `GlobalStreamProjectionHostContiguityShould`, `MaterializedViewProcessorShould.RefuseToCheckpointPastAGapWhenTheContiguityDecoratorIsDisplaced`, `ProjectionRebuildContiguityShould` |

## Consumer obligations

- Run the shipped schema script; it creates and seeds the counter table. Do not replace the position with
  an identity column or sequence, and do not add a second counter row (a `CHECK` constraint forbids it).
- Do not delete rows from the events table.
- Keep append transactions short: no remote call or unbounded work inside an append. The atomic
  append-plus-outbox staging callback runs inside the append transaction, before the allocation.
- Size for serialised appends: the counter interval bounds the append rate of one ordered stream. Measure
  your own append path under representative load; this document quotes no throughput figure. A host that
  needs more than one ordered stream can carry should shard and accept that there is no cross-shard order.
- Register a durable checkpoint store. Registering an event store does not register one; without it the
  checkpoint is held in memory and every projection replays from the beginning on restart.
- Make handlers with external effects idempotent on the event identifier (E1).

## Known gaps

- **SQL Server density is UNVERIFIED by a test.** `SqlServerEventStoreGaplessPositionShould` aborts its
  append from the outbox-staging callback, which runs before the allocation, so the aborting append never
  holds a position and the arm would pass against an identity column. The mechanism is the same as on the
  three providers whose arms do establish it.
- **S6 is UNVERIFIED**; see above.
- **Oracle and SQLite do not implement archival.**
- **R3 and R4 are unmet for this seam.** A TLA+ model of the allocation is checked and passes, but it
  grants mutual exclusion as a constant, so additional writers add no search depth; the premise it relies
  on is a database-engine property no model can discharge.
- **Ambient leader election does not gate the async projection worker.** Two instances processing one
  subscription both run; the checkpoint compare-and-set and positioned writes admit one fold per position,
  and handler external effects fall under E1.
- **Every composition that registers an inline projection names exactly one bearer of the cursor
  obligation, and the bearer is decided from state the composition root can see.** Three bearers exist:
  a background cursor (`EnableProjectionProcessing`, or the default when neither host-level method is
  called), or the consumer's own `IProjectionProcessor.ProcessPendingAsync` (`AddProjectionProcessor`,
  which stands the background cursor down). The predicate is
  `InlineRegistered ⇒ (BackgroundCursorRegistered ∨ PullProcessorRegistered)` and it is decided at
  StartAsync — where the whole collection is known — so registration order cannot change the answer.
  **The set of compositions with no bearer is empty by construction, not by documentation:** a host
  that calls neither method keeps its cursor, so the published default cannot become bearerless by
  omission. Seam: `Projections/ProjectionCursorBearer.cs`, read by
  `InlineProjectionHostedService.StartAsync`.
  - **Liveness is a property of the BEARER, not of the subscription.** A host that stands its cursor
    down recovers an interrupted fold on its next save and at no other time; if its saves stop, its
    read model stops. This is the pull processor's existing contract, now reaching the inline cursor
    too, and it is the whole cost of opting out.
  - **Reducing the number of cursors is a CONTENTION argument and never a correctness one.** The fold
    invariant below does not mention the driver count: the row's compare-and-set is the fence, which
    is why N cursors were never unsafe and why going from N to one buys only wasted work and quieter
    logs.

---

# Architecture — Position-Conditional Projection Writes

## Guarantee

For a projection `x` with stored position `P(x)`:

```
state(x) = fold(apply, init, { e : pos(e) <= P(x) })
```

**Stated so it can be falsified.** For an accumulating handler (`Total++`): re-delivering an already
folded batch leaves state and position unchanged; a batch overlapping the folded prefix folds only the
events above `P(x)` and advances to the highest applied; of two writers that both read at `P` and compute a
higher position, exactly one commits.

The guarantee holds on a store that provides `IPositionedProjectionStore<T>`. Every shipped projection
store does: SQL Server, PostgreSQL, MongoDB, Cosmos DB, DynamoDB, Firestore, Elasticsearch, OpenSearch,
and `InMemoryProjectionStore<T>` in this package. `AsyncProjectionProcessingHost` refuses at startup an
`Async` projection whose store is not positioned (`AsyncProjectionProcessingHost.cs:753`).
`RequirePositionedProjectionWrites()` extends the startup refusal to every registered projection; it is
opt-in.

## The two conjuncts

A committed write requires both: (1) the stored position equals the position the caller read, which
orders concurrent writers; and (2) the new position is strictly greater than the stored one, which refuses
a re-delivery. Monotonicity alone admits a stale read naming a high position; compare-and-set alone admits
a re-delivery, because the caller read its expected value. Removing either conjunct from a store reddens a
disjoint set of conformance arms.

## How it is achieved (the seam)

- Contract: `Excalibur.EventSourcing.Abstractions/IPositionedProjectionStore.cs` — a read returning state
  and position together, a conditional write, and outcomes `Applied`, `Superseded`, `Vanished`,
  `Unplaceable`.
- Protocol, in one place: `Projections/PositionedProjectionWriter.cs`.
- The store expresses the condition atomically: a guarded `MERGE` (SQL Server), a CTE (PostgreSQL), a
  condition expression (DynamoDB), a filtered replace (MongoDB), a transaction (Firestore). Cosmos DB,
  Elasticsearch and OpenSearch read a version token and condition the write on it.
- **A row with no usable position is refused, not adopted.** A positioned write against an existing row
  that carries no number returns `Unplaceable`, and the writer throws naming the projection.
  `RebuildAtPositionAsync` is the repair: fold the stream and write state and position together. Insert
  into an absent row needs no expected position.
- **Terminal refusals are never reported as `Superseded`.** The advancing write reports `Unplaceable` and
  the re-fold reports `RequiresRebuild`. The read reports which no-number state a row is in
  (`ProjectionPositionKind`), because a write result read after the fact can be stale.
- **Deletion is terminal within a physical generation.** `DeleteAsync` replaces the payload with a durable
  retirement marker; `GetWithPositionAsync` returns `(null, ProjectionPosition.Retired)`, ordinary reads
  hide it, conditional writes return `Vanished` and blind writes throw. Marker keys must not expire or be
  physically removed while the generation can receive writes.

## Evidence (conformance)

`PositionedProjectionStoreConformanceTestKit` (in `Excalibur.Testing.Conformance`), run against real
engines for the ten provider stores — Cosmos DB, DynamoDB, Firestore, MongoDB, PostgreSQL, SQL Server,
Oracle, SQLite, Elasticsearch and OpenSearch — and in the unit shard for the in-memory store
(`InMemoryPositionedProjectionConformanceTests`) and its tenant-scoped variant
(`TenantScopedPositionedProjectionConformanceTests`). That is the twelve store variants the guarantee
table above cites. The derivations fail rather than skip when their
infrastructure is unavailable, and the kit's completeness arm names any arm a derivation omits. Arms of
note:

- `Refuse_a_position_that_does_not_advance`, `Refuse_a_stale_expected_position`,
  `Admit_exactly_one_of_two_writers_racing_from_one_read`
- `Refuse_a_row_that_carries_no_position`, `Rebuild_repairs_a_row_that_carries_no_position`,
  `Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable`
- `Read_the_state_and_its_position_as_one_observation` (establishes pairing, not atomicity)
- Re-fold: `Refold_the_state_at_the_position_the_row_already_holds`,
  `Refuse_a_refold_when_the_row_advanced_after_the_read`,
  `Refuse_a_refold_at_a_position_the_row_does_not_hold`,
  `Report_requires_rebuild_for_a_row_with_no_established_position`,
  `Report_requires_rebuild_for_a_refold_against_an_unnumbered_row`,
  `Apply_the_same_refold_twice_without_changing_the_result`,
  `Report_a_refold_against_an_absent_row_as_vanished_without_creating_it`
- Apply path: `Refuse_an_async_page_that_carries_no_position` in `PositionedProjectionApplyShould`
- Cursor ownership: `InlineProjectionCursorBearerShould` composes through the real registration entry
  points and partitions all three states — pull-only stands down, background runs, neither runs. The
  third arm is the regression guard: a draft that removed the cursor from the inline registration
  outright would have frozen the published default composition's read model with no error anywhere, and
  that arm reddens on it.
- Contention is halted but not called a fault:
  `AsyncProjectionProcessingHostShould.HaltOnContentionWithoutCallingItAFault`. Two arms over one
  fixture differing only in the exception thrown. Both assert the halt is identical — the checkpoint is
  not advanced and the batch is redelivered — and they diverge only on whether projection health is
  marked. The fault arm is the control: it asserts health IS still marked, so the contention arm's
  silence cannot be satisfied by a host that stopped recording health altogether.

Generated schedules: `PositionedProjectionProperties.Never_fold_an_event_twice_across_generated_delivery_schedules`
and `PositionedProjectionProperties.Hold_the_fold_invariant_across_generated_delivery_schedules` generate
overlapping, repeated and gapped batches, existing rows carrying no position, and deletions, check the fold
equation, and assert that the unnumbered and deletion preconditions were sampled.

## Start-up schema check (relational stores)

**A host whose relational projection table exists without the position column does not start.** Each
projection store registered through `AddSqlServerProjectionStore`, `AddPostgresProjectionStore`,
`AddSqliteProjectionStore` or `AddOracleProjectionStore` is probed once when the host starts, with one
catalog query per registered table and nothing added to any read or write:

| the catalog says | the host |
|---|---|
| table present, column present | starts |
| table present, column absent | throws `InvalidOperationException` from start-up, naming the table, the column, its declaration and the create script |
| cannot be determined: the table is absent, or the catalog query fails for any reason other than the host's own start being cancelled | starts, and logs one error per table naming the table, the cause, the column and the create script |

Only a definite answer refuses. The undetermined row starts on purpose: no relational store creates its
own table, so a table that a later start-up step creates is indistinguishable here from one that was
never provisioned, and a database that is unreachable or a catalog the login may not read says nothing
about the schema. The logged cause is the exception's type and message, never a connection string.

Seam: `ProjectionSchemaValidationHostedService` decides; each store answers the probe through
`IProjectionSchemaProbe`.

Evidence, each against a real engine through the provider's registration and a started host, with the
stale table produced by dropping the column from a table the shipped script created:
`SqlServerProjectionSchemaStartupShould`, `PostgresProjectionSchemaStartupShould`,
`SqliteProjectionSchemaStartupShould`, `OracleProjectionSchemaStartupShould`. The failing-query half of
the undetermined row runs against an unreachable SQL Server only, in
`SqlServerProjectionSchemaStartupShould`; on the other three engines it is UNVERIFIED beyond the decision
arm. The decision alone, over a faked catalog answer: `ProjectionSchemaValidationHostedServiceShould`.

## Start-up schema check (event store and snapshot store)

**A host that opts in, and whose relational event-store or snapshot table is missing a column the store's
statements bind, does not start.** The check is opt-in — `AddEventStoreSchemaValidation()` and
`AddSnapshotStoreSchemaValidation()` — and a host that calls neither is unchanged: nothing is registered
and no round trip to the database is taken. A consumer who provisions schema out of band, or runs against a
read-only replica, registers nothing.

Opting in costs one catalog query per opted-in store at start-up and nothing on any append, load or save. A
schema is a deployment fact settled once; re-establishing it per operation would be a worse design and is
refused.

| the catalog says | the host |
|---|---|
| table present, every required column present | starts |
| table present, a required column absent | throws `InvalidOperationException` from start-up, naming the store, the table, **every** missing column and the script that declares them |
| cannot be determined: the table is absent, or the catalog query fails for any reason other than the host's own start being cancelled | starts, and logs one error naming the store, the table, the cause and the script |

Only a definite answer refuses. The undetermined row starts on purpose: no relational store creates its own
table, so a table that a later start-up step creates — a migrator hosted service ordered after this one — is
indistinguishable here from one never provisioned, and an unreachable database says nothing about the
schema. The logged cause is the exception's type and message, never a connection string.

**What it verifies and what it does not.** Presence of the table, and presence of every column in the
provider's own exported list. Not widths, not nullability, not collations, not indexes. A column list is
answerable from the catalog in one round trip and names a delta an operator can act on; the others are not
reportable as a remedy. The list is each provider's, exported beside its table-name helper — nothing in the
core package knows any schema.

Seam: `StoreSchemaValidationHostedService` decides; each store answers the probe through `IStoreSchemaProbe`,
resolved from the store via `GetService` so a decorator that forwards capabilities is probed and a store that
cannot verify its own schema answers `null`. Providers that answer: SQL Server and PostgreSQL, for both
stores. Oracle and SQLite answer `null` — SQLite's table initializer reconciles an existing table at start-up,
which is a stronger remedy than refusing to start.

Evidence. The decision, over a faked catalog answer: `StoreSchemaValidationHostedServiceShould` — nine arms,
including the liveness arm that a guard refusing every schema would fail. That the probe is reached through
the real container and the real decorator chain, for both providers and both stores:
`StoreSchemaValidationWiringShould`. That each provider's exported column list agrees with the DDL the
package ships, in both directions: `PostgresEventStoreSchemaShould`, `SqlServerEventStoreSchemaShould`.
**The catalog queries themselves are UNVERIFIED against a real engine** — no arm points either probe at a
real database with a column dropped, so that each query reports the delta it is written to report rests on
inspection rather than on a run.

## Consumer obligations

- On a store you supply, implement `IPositionedProjectionStore<T>`, or make handlers assignment-shaped.
- A decorator must forward `GetService`; otherwise it hides the capability.
- Relational projection tables carry `LastAppliedPosition` / `last_applied_position`
  `NOT NULL DEFAULT -2`. `-2` means "never established"; `0` is a real position and `-1` means "a caller
  asserted this is a complete fold". A row written before the column existed is refused on its next
  positioned write: backfill a justified position or rebuild.
- Treat `IProjectionStore.UpsertAsync` on a positioned projection as an administrative operation: it
  leaves the row `Unplaceable` until rebuilt. Alert on the apply path's `Unplaceable` exception; it is the
  only signal that a projection stopped advancing.
- **Do not alert on contention; alert on its rate.** When more than one writer advances a projection, the
  loser's fold is discarded and recomputed on redelivery. That is the guarantee working, not a fault, so
  it is logged at `Warning` under event id 113209, counted on
  `excalibur.projection.contention.count`, and deliberately **not** recorded against projection health or
  `excalibur.projection.error.count`. An occasional count is normal with more than one writer. A
  sustained one means more hosts are running a background projection cursor than the deployment intends.

## Known gaps

- **Nothing rebuilds an `Unplaceable` projection automatically.**
- **The start-up schema check needs a started host.** A consumer who builds a service provider and never
  starts a host is not checked, and still meets the provider's own missing-column error on first use. It
  checks the position column only, not the table's other columns, and a store hidden behind a decorator
  that does not forward `GetService` is not probed.
- **Capability reachability is checked once.** A store that resolves per request from ambient state can
  answer differently at startup and at write time, and a sharded topology must be homogeneous in the
  capability.
- **Cosmos DB, Elasticsearch and OpenSearch read state and position in two round trips**, so read
  atomicity is UNVERIFIED there; their version token makes the write safe. Any unrelated write moves the
  token, so they can report `Superseded` spuriously (an extra round trip, not a wrong answer).
- **The re-fold translation on those three providers is not reached by any arm with a numberless row**,
  because reaching it needs a concurrent writer inside the write window.
- **A recovery replay that derives no position writes the row unnumbered.** A later positioned write is
  refused (`Unplaceable`) rather than adopting it; the projection stops until rebuilt.
- **A permanently losing writer redelivers forever rather than losing events.** When a refused write's
  store is behind the fold's target, the async host declines to advance and the batch is redelivered. This
  is logged and recorded against projection health on every pass.
- **R3 and R4 are unmet for the seam.** The generated suite covers the fold equation only.

---

# Architecture — Snapshot Save

## Guarantee

Monotone upsert, scoped to the interval since the last deletion. After `SaveSnapshotAsync` returns
normally, the version readable for `(aggregateId, aggregateType)` in the ambient tenant is at least the
version passed; a save at or below the stored version is a successful no-op. Deletion
(`DeleteSnapshotsAsync`, `DeleteSnapshotsOlderThanAsync`, provider expiry) removes versions, after which a
lower version may become readable. Saves and deletions on one key are unordered. Unresolvable contention is
reported as `ConcurrencyException`, never as success.

**Snapshots are derived state.** A missing or stale snapshot costs a slower rehydrate.

**Erased aggregates are never served from a snapshot.** Whenever hydration loads a snapshot and the event
store presents `IEventStoreErasure`, it asks whether the aggregate is erased and, if so, discards the
snapshot and rebuilds from the stream so the load is refused as erased
(`EventSourcedRepository.MustDiscardSnapshotAsErasedAsync`). The check is not conditioned on an empty
event tail, a failure to answer discards the snapshot and logs a warning, and a host without erasure pays
nothing. The stream-reaches-snapshot probe does not detect this state: erasure leaves `Version`
unchanged.

## Evidence (conformance)

- `Should_Handle_Concurrent_Writes` in the snapshot conformance base asserts the postcondition after ten
  concurrent writers. It detects abandonment only when the interleaving occurs.
- `CosmosDbSnapshotStoreContendedSaveShould` scripts the contended interleaving deterministically.
- `ASnapshotSaveAfterAnErasureShould` saves a pre-erasure snapshot after an erasure and asserts the load
  is refused with exactly `ErasedStreamException`, with the stream-reaches-snapshot probe off and on; its control asserts that
  without an erasure the same fixture loads from the snapshot.

## Consumer obligations

- A host that trims its own event store below a snapshot must enable the stream-reaches-snapshot probe.

## Known gaps

- **Abandoned-save detection is RED-proven on Cosmos DB only;** other providers are UNVERIFIED.
- **A resurrected snapshot row is not deleted**, only ignored on read.
- R3 UNVERIFIED.

---

# Architecture — Projection Fold Completeness and Read-Your-Writes

## Guarantee

1. **Fold completeness.** For an `Async` projection on a positioned store and two aggregates whose events
   key to the same row: after both saves commit and the host has applied past both, the row contains both
   contributions and its position equals the highest folded. A write that cannot establish this is refused
   visibly.
2. **Read-your-writes.** `SaveAsync` returns a `SaveResult` whose `SessionToken` is the global position of
   the last event the save committed. `IProjectionSessionReader.ReadAsync(id, saveResult, ct)` reports
   `ProjectionFreshness.Fresh` only if the projection reached the token, otherwise `BoundExpired`; with no
   token it reports `NotRequested`.

A save does not wait for any async projection. A caller that needs its own write carries the token to the
read.

## How it is achieved (the seam)

- `AsyncProjectionProcessingHost` applies events in position order and advances its mark only after a
  batch applies. `EventNotificationBroker.NotifyAsync` runs notification handlers only; projections are not
  written during `SaveAsync`.
- `PositionedProjectionWriter.WriteAsync` routes the fold through `UpsertAtPositionAsync`, so a racing
  writer from a stale read is refused.
- `EventSourcedRepository.SaveAsync` carries `AppendResult.LastEventPosition` into `SessionToken`.
- `ProjectionSessionReader` waits on the larger of the in-process applied mark and the durable checkpoint:
  the first knows only this process, the second persists only every `CheckpointInterval` events.

## Evidence (conformance)

- The event-store conformance kit requires a many-event append's reported last position to equal
  `firstPosition + Count - 1`.
- `ProjectionSessionConsistencyShould`, `ProjectionHandlerSessionConsistencyShould` and
  `ImmutableProjectionSessionConsistencyShould` save, drive the processor, read through the session reader
  and assert both the data and `Fresh`.
- `EventNotificationBrokerShould` asserts the notification handler runs and the apply delegate is never
  invoked.
- `SqlServerToElasticsearchSessionConsistencyShould.ObserveAWriteThroughTheSessionTokenAfterTheProcessorRuns`
  folds the aggregate id in a handler and asserts it survives the store round trip.
- `ProjectionRebuildServiceShould` and `ProjectionRebuildRefusesImmutableShould` assert a rebuild never
  returns normally without having rebuilt.
- All example-based; no generated interleavings and no model check this guarantee.

## Consumer obligations

- Run the projection host, or call `IProjectionProcessor.ProcessPendingAsync` on your trigger. The pull
  API drives every registered mode, Inline included.
- An Inline composition that cannot complete (no global positions, no checkpoint store) is refused at
  startup by a prerequisite validator that also runs in hosts with no hosted services.
- Pass the session token to a read that must see its own write, and handle `BoundExpired`. Do **not**
  retry the command on `BoundExpired`: the events are committed and a retry appends them again.
- Set your projection's own id in a handler if it has one. The apply path creates rows with
  `new TProjection()` and stores the key out of band, so an id no handler wrote reads back as the
  property's default.

## Known gaps

- **On a non-positioned store, a rebuild can silently regress a row.** `ProjectionReplayFold` upserts
  unconditionally when no positioned capability is present (`Projections/ProjectionReplayFold.cs:288`), so
  a rebuild replaying to `P` while the host applies `P+1` overwrites the newer state. Rebuild, recovery, a
  second `GlobalStreamProjectionHost` and any holder of `IProjectionStore<TProjection>` all write the same
  rows.
- **Elasticsearch and OpenSearch fence the clear and the page writes only up to the operation.** Neither has
  a transaction spanning two documents. The fence document is advanced by compare-and-set and a lower token
  is refused, but the delete-by-query that follows is not conditional on the fence, and a rebuild write reads
  the fence and then writes. A holder that passed either check and then stalled, while a newer rebuild
  cleared and wrote rows, can still remove those rows or write a tail-only row among them.
- **Single-host mode is the consumer's statement, not a check.** With `ProjectionRebuildOptions.SingleHost`
  and no leader election, exclusion is in-process only and the clear records no token, so a second process
  that also rebuilds the destination, or a fleet where only some hosts register the factory, is not detected.
- **A MongoDB clear runs in one multi-document transaction**, so a destination too large to delete within
  the server's transaction lifetime limit cannot be cleared; the rebuild fails loudly rather than starting.
- **Erasure is a second writer during a rebuild.** Clearing an erased aggregate's contribution writes through
  the unfenced recovery path. Do not run erasure against a projection while it is being rebuilt; whether an
  overlap can leave a row inconsistent is UNVERIFIED.
- **A crash between the durable append and the notification phase loses that notification**; it is not
  re-invoked. Projections are unaffected because the host re-reads from its checkpoint.
- **Recovery cannot repair a row on a store that records no positions**; `ReapplyAsync` refuses and the
  remedy is a full rebuild.

---

# Architecture — Projection Generation Cutover

Scope: selecting the physical generation framework readers read. Population, replay, snapshots, native
search aliases and deletion of retired data are separate operations.

## Guarantee

`ProjectionGenerationCutover` switches a stable reader name to a new subscription member through the
checkpoint backend's atomic `IProjectionGenerationStore`, and `ProjectionGenerationReader<T>` resolves the
selected destination on every read. Writer stores keep their configured destination.

- A cutover is refused when the target member has no cursor, or when `head - cursor` exceeds the
  caller's maximum lag. There is no universal threshold.
- The switch compares the expected reader revision and verifies that the target binding still exists and
  its checkpoint still meets the minimum derived from the observed head. Known transaction conflicts return
  a not-applied result; unknown commit failures propagate.
- A pointer references a live binding, which cannot be retired while referenced.
- A framework read opens the selected destination, checks its scope, reads, then re-validates the pointer
  revision and binding; on a change it retries up to three times, then fails. A→B→A has a new revision.
- Cutover keeps the previous member, cursor and destination. Rollback requires the current revision.

| Projection provider | Framework generation reads |
|---|---|
| SQL Server, PostgreSQL, Cosmos DB, DynamoDB, Firestore, MongoDB | exact destination reader factories selected by the durable pointer |
| Elasticsearch, OpenSearch | exact concrete-index readers through the same pointer; alias administration is separate |

A reader advertises its actual storage scope, tenant-confined stores bind the tenant partition into the
handle and reject reuse across tenants, and decorators preserve or refuse the capability.

## Backend and AOT boundaries

Durable routing backends are SQL Server, PostgreSQL, Oracle and SQLite; the in-memory backend is
volatile. There is no distributed transaction between the routing backend and the projection store.

Generated reader overloads require `IAotProjectionGenerationReaderFactory<T>` and generated JSON metadata;
a missing generated capability is refused, never replaced with reflection. Conventional overloads carry
trimming and dynamic-code annotations.

A rebuild persists through `IProjectionStore`, which serializes reflectively, so
`IProjectionRebuildService.RebuildAsync<T>` and the search providers' re-fold request factory carry
trimming and dynamic-code annotations. The replay fold does not consult `IAotProjectionStore<T>`. A trimmed
or Native AOT host cannot re-fold, and therefore cannot discharge projection erasure by rebuild: run
rebuilds from a host that permits reflection.

## Evidence (conformance)

`GenerationRoutingAcceptance`, invoked by the six no-alias provider integration fixtures against real
destinations with SQLite pointer transactions: missing cursor, excessive lag, permitted lag, cutover,
stale-revision refusal, retained prior binding, target retirement refusal, rollback, and the writer
staying on its original destination.

## Consumer obligations

- Keep the subscription name stable. A change to persisted projection semantics declares a new
  `ProjectionVersion`, which populates its own member and destination.
- Only framework generation readers follow the pointer; direct SDK reads, native aliases and writer
  stores do not.
- Keep required schema constraints and indexes installed. Give retired destinations a retention policy
  that covers in-flight reads and rollback, and never delete rows or markers to reset a projection.

## Known gaps

- A lag check is against an observed head; later appends increase lag immediately, and a generation can
  still be filling when admitted. Use a session read when a particular write must be observed.
- No lifecycle model covers generation pointers; this is R2 evidence only.

---

# Architecture — Event-Stream Migration

`Migration/` copies one event stream into another through `IEventBatchMigrator` (one plan) and
`IMigrationRunner` (a set of plans).

## Guarantee

Let S be the source stream, M the plan output in source-version order (filter, then transform), and T the
target stream.

- **Safety (prefix).** In every reachable state T is a prefix of M, by event identifier and by bytes
  (event type, payload, metadata). Nothing else is written to T by a migration.
- **Safety (count).** A reported `EventsAppended` never exceeds the number of events of M that an append
  confirmed in T during that run. When the outcome is `Unknown` it is a lower bound.
- **Liveness (resume).** After any interruption, running the same plan again against a source that is no
  longer being written eventually makes T equal to M.

**Verified against the in-memory event store only.** The guarantee depends on the store enforcing the
expected version on append and reporting the next one. No model of this invariant has been written or
checked, and no generated-schedule (property) suite covers it; both are owed.

## How it is achieved (the seam)

- **Deterministic target identity** (`EventBatchMigrator.cs:211`, used at `:105`): lowercase hex SHA-256
  over the length-delimited source type, source id, source version, source event id, target type and
  target id. The source identifier cannot be kept, because stores keep event identifiers unique across
  streams; a random one would give a resumed run nothing to verify.
- **The target is the checkpoint** (`EventBatchMigrator.cs:116-138`): the whole output M is computed
  first; then T is loaded and every T[i] is compared with M[i] on identifier, event type, payload bytes and
  metadata bytes. A mismatch, or more events in T than in M, fails the plan before any write. There is no
  separate checkpoint record.
- **Chained conditional appends** (`EventBatchMigrator.cs:158`, `:184`): M[|T|..] is appended in batches.
  The first expects version |T| - 1 (for an empty target, -1, which the store treats as "must not exist"),
  each later one expects the version the previous append reported. There is no read-then-append emptiness
  check; the conditional append is the claim.
- **Stop on the first unconfirmed append** (`EventBatchMigrator.cs:168`): any outcome other than success
  ends the plan with the count confirmed so far. An append whose outcome is unknown, or that threw, ends it
  as `Unknown`.
- **A source event with no payload fails the plan** (`EventBatchMigrator.cs:97`) before any write, because
  the output is computed before the first append.
- **The runner refuses overlapping plans** (`MigrationRunner.cs:47`) before anything runs: two plans with
  one target, or a target that is a source in the same run.

## Evidence (conformance)

`tests/unit/Excalibur.EventSourcing.Tests/Core/Migration/EventStreamMigrationShould.cs`, against the real
in-memory event store (a pass-through wrapper injects only a refused or unconfirmed append, a thrown
append, and a payload-less event):

- prefix: `RefuseToResumeWhenTheTransformNoLongerProducesWhatTheTargetHolds` (payload, metadata, type),
  `RefuseATargetThatHoldsAnEventThePlanDidNotProduce`, `RefuseATargetThatIsLongerThanThePlansOutput`,
  `AppendEveryBatchWhenTheStreamSpansSeveral`, `FailThePlanBeforeWritingWhenASourceEventHasNoPayload`;
- count: `StopAndReportOnlyConfirmedEventsWhenAnAppendIsRefused`,
  `StopWithALowerBoundCountWhenAnAppendOutcomeIsUnknownAndCompleteOnTheNextRun`,
  `ReportTruncatedWhenMaxEventsCutsTheRunShortAndResumeFromThere`;
- resume: `CompleteTheCopyWhenRunAgainAfterACrashBetweenBatches`,
  `ReportNothingAppendedWhenTheCopyIsAlreadyComplete`;
- identity: `GiveEachMigratedEventANewIdentifierSoTheCopyIsAcceptedBesideItsSource` (pins a value computed
  independently of this code), `DeriveDifferentIdentifiersWhenAFieldBoundaryMoves`.

`MigrationRunnerShould` covers the runner: no plan, overlapping plans, a throwing plan, `NotRun`, a
truncated plan that does not stop later plans (`StartLaterPlansAfterOneThatOnlyReachedItsLimit`), and
resolution through the real container.

## Consumer obligations

- Stop writers to the source for the duration. Events appended after the source is read are not part of
  that run; `LastSourceVersionRead` reports where it stopped, and a later run copies the rest.
- Keep the plan filter and transform deterministic. A resumed run evaluates them again and refuses a target
  that no longer matches.
- Migrated events are new events with new identifiers and new global positions. Every global-stream
  projection and subscriber sees them as new.
- Keep `BatchSize` within the provider atomic append limit.
- Treat the copy as a separate stream for erasure.

## Known gaps

- Verified against the in-memory store, and by one arm against SQL Server
  (`SqlServerEventStreamMigrationShould`: a copy within one store, a crash at the third append, a resume).
  Not verified against any other provider. Whether each provider keeps event
  identifiers unique across streams, and how each bounds an atomic append, is not established here.
- Whether the bytes read back equal the bytes written through the encrypting, tiering and tenant-routing
  decorators is not established. If a decorator changes stored bytes between write and read, a resumed run
  refuses the target rather than continuing.
- An erasure of the source stream does not reach a migrated copy.
- Both streams are read whole into memory.
- `AppendOutcome.AlreadyCommitted` is counted as confirmed. No test reaches it, because a resumed run never
  resends events the target already holds.
- A dry run verifies the target as it stood; it cannot make the claim the first conditional append makes.
