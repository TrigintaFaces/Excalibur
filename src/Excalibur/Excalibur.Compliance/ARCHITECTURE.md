# Architecture — Excalibur.Compliance (erasure, legal hold, and SOC 2 attestation)

## Which event-driven pattern this is

NONE OF THE FOUR. This is a compliance subsystem -- erasure, legal hold and attestation -- and it
publishes NO events. What it emits about a request is audit records -- one per destroyed key and one for
the outcome, only when an audit store is registered -- together with log entries and metrics. None carries
state a consumer is expected to replicate. It notifies nobody: not a data subject, not a handler, not
another service.

THE DURABLE ARTIFACT HERE IS THE CERTIFICATE, NOT AN EVENT, and that is the distinction to carry: a
consumer's obligation is to retain the certificate as evidence. There is no stream of erasure events to
reconstruct state from. Nothing in this subsystem is replayable, by design -- an erasure destroys keys, so there is
no sequence of facts from which the prior state could be rebuilt. That is the opposite of event sourcing
and it is deliberate.


This document states what the erasure and legal-hold subsystem guarantees, how it achieves it, and —
just as importantly — what it does **not** yet prove. It is a contract, not a description: every claim
below is meant to be falsifiable, and where we cannot falsify one we say so rather than assert it.

## Guarantees

### Tenant isolation

**Under multi-tenancy, a read of an erasure request or a legal hold returns rows owned by the ambient
tenant, plus rows explicitly recorded as estate-wide. It returns no other tenant's rows.**

This holds for all six shipped stores — SQL Server, PostgreSQL and in-memory, for both contracts.

**A SOC 2 report store confines all five of its operations to the ambient tenant, and the tenant term is
part of the identity key rather than a filter applied after the lookup.** So a report identifier alone
resolves nothing outside the caller's tenant, and `DeleteReportAsync` with another tenant's identifier
removes nothing and reports `false`. `ListReportsAsync` and `GetReportCountAsync` confine before any
caller-supplied `ReportFilter.TenantId` is applied, so that argument narrows within the ambient tenant and
cannot widen across tenants; a default `ReportFilter()` returns the caller's own reports and no others.
Two tenants may hold the same report identifier and are two distinct rows, so neither save overwrites the
other. The audience for these artifacts is a third-party auditor reviewing one consumer's controls, which
is why a cross-tenant delete is treated as destruction of evidence its owner is required to retain rather
than as a lost cache entry. This is the guarantee for the in-memory store, which is the only shipped
`ISoc2ReportStore`; a consumer supplying their own store owes the same confinement, and nothing in the
framework enforces it on their behalf.

**Evidence.** `Soc2/ASoc2ReportIsConfinedToItsTenantShould.cs` — six safety arms (identity-addressed read,
identity-addressed delete, default-filter list, default-filter count, a filter naming another tenant, and
the same-identifier collision) each paired with a liveness twin asserting the owning tenant still reads,
lists, counts and deletes its own report. The twins are what make the safety arms non-vacuous: a store
returning nothing to anybody satisfies every safety arm. The fixture shares one store and one movable
ambient context between two tenants, because a store-per-tenant fixture constructs only the state in which
confined and unconfined code agree. Measured: resolving the tenant term to the untenanted sentinel
regardless of ambient context reddens all six safety arms and leaves all four twins green; dropping only
the list-path confinement predicate reddens exactly the three list and count arms and leaves the
identity-addressed arms green, which is why the two groups are separable rather than redundant.

**A caller-supplied `tenantId` can only narrow that result, never widen it.** The argument is ANDed onto
the ambient term rather than replacing it, so two equality terms can only intersect: a caller naming
another tenant gets the empty set, and a caller naming none still gets their own ambient scope. Widening
would require changing an `AND` to an `OR`, which is a one-token change a reviewer can see.

**The comparison is ordinal, and the argument is matched against the recorded OWNER.** It folds no case,
trims no padding, and matches no prefix, because the owner term is composed into the per-subject key
handle exactly as stored — so two identifiers differing only in case are two tenants, and a comparison
that folded them would offer one tenant a request whose execution destroys the other's key. It is matched
against `ErasureStatus.TenantId`, never `ErasureStatus.TenantPartition`; the two answer different
questions and an implementation filtering on the partition appears correct wherever they coincide. The
full contract is stated on `IErasureQueryStore.ListRequestsAsync`.

**An erasure request with no owner is inexpressible, not merely refused.** `ErasureStatus.TenantId` is a
required non-nullable member, so a request carrying no owner cannot be constructed — the compiler rejects
it, at no runtime cost, and the public API baseline records the member's shape so a reversion fails the
build rather than passing quietly. This is structural because the owner is the term the per-subject key
handle is composed from: a request naming no owner names no key, so its erasure would destroy nothing and
still attest completion, and nothing downstream would learn otherwise. A read path that cannot establish
an owner for a stored row raises `ErasureStoreNotProvisionedException` — the column is `NOT NULL` in every
shipped schema, so an absent value means the row predates it or the query was narrowed, and both relational
stores refuse rather than substituting a value. Substituting the reserved untenanted marker would be the
specific defect this forbids: it is a legitimate recorded identity for a host that has one, so a row given
it by default is indistinguishable from a row that genuinely carries it.

**Evidence.** `Conformance/ErasureStoreConformanceTestKit.cs` holds three arms, and they are separable
rather than redundant — each detects a defect the others pass:
`ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant` reads back the owner the store itself recorded
and fails against a filter that is ignored or inverted; `ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest` files two requests under two
resolved owners, the first a strict prefix of the second, and is the only arm that fails against a prefix or "starts with" match; and
`ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding` is the only arm that fails against a
case-folding comparison — including one folded by a database collation rather than by code. Measured
against the in-memory store: dropping the argument reddens all three, folding case reddens only the
ordinal arm, and prefix-matching reddens only the cross-owner arm.

A fourth arm, `ListRequestsAsync_WhenTheFilteredSetExceedsOnePage_ShouldPageOverTheFilteredSet`, certifies
that the page window is taken over the filtered and ordered set rather than over an unfiltered page that is
then filtered. It seeds more non-matching rows ahead of the first match than the page holds, which is the
property that makes it non-vacuous: a store applying its window before the filter returns a well-formed
short page and no error, losing matching rows silently once the matching set exceeds one page. Measured
against the in-memory store: moving the window ahead of the filters reddens this arm and leaves the three
above green, which is why it is separable rather than redundant.

**Known gaps in that evidence.** The two cross-owner arms need the suite to resolve a named tenant, which
it declares by overriding `BeginOwnerScope`; a suite that does not reports an unverified arm rather than
passing silently, so cross-owner isolation is **UNVERIFIED** for any store whose suite leaves it
unoverridden. And no arm
exercises a tenant filter together with an ambient tenant term, because no shipped suite activates
multi-tenancy; the interaction those stores' own comments are most confident about is the one with no
test behind it.

### Legal holds block erasure, and a missing tenant does not lift them

**An active legal hold covering a data subject blocks that subject's erasure, and a hold check made
without a tenant consults estate-wide holds rather than none.**

The second half is the load-bearing part. An estate-wide hold carries no data-subject identifier, and the
subject query matches on that identifier — in SQL a null never equals a value — so the subject path can
never return one. If the estate-wide lookup is also skipped, the check sees **zero** holds and reports
nothing blocking. Erasure is irreversible, so that failure is unrecoverable in the direction that matters.

### A legal hold that arrives while an erasure is running

Three guarantees, stated separately because they have different strengths, and one thing none of them is.

**CERTIFICATION: an erasure is never recorded `Completed`, and no clean completion certificate is written,
by a run that could have read an active hold.** The hold store is read before the run destroys anything,
before EVERY key, again after the last key, again immediately before any outcome is decided, and again
before the confirmation pass completes a request that was awaiting its provider's destruction
(`ErasureService.ExecuteAsync`, `ExecuteKeyDeletionsAsync`, `ObserveHoldAfterDestructionAsync`,
`ConfirmKeyDestructionAsync`). A hold read after destruction began ends the run `PartiallyCompleted` with
an error that names the hold and lists the key handles already destroyed, and the erasure contributors are
not invoked. On the confirmation path the request stays `AwaitingKeyDestruction` with the same statement
and completes on the first pass after the hold is released. *Until this was added the loop read the hold
only BEFORE each key, so a hold committed after the last key's read and before that key's destruction was
read by nothing and the run certified a clean erasure; a single-key subject is always the last key.*

**WHAT THAT IS NOT. It does not prevent the destruction.** The key provider takes no token from this
framework, so a key whose destruction was already sent cannot be recalled by a hold that commits
afterwards. The guarantee is about what the framework CERTIFIES, and the destroyed handles are named on the
request so an auditor reads what happened.

**ORDERING, WHERE THE HOLD STORE AND THE ERASURE STORE ARE ONE DATABASE: a hold whose placement commits
before a key's destruction decision commits always blocks that key.** The decision is the staged intent
for the key's generation. Its transaction takes a lock SHARED, the hold store is read while that lock is
held, and the staged row is written and committed in that same transaction
(`IHoldOrderedKeyDestructionStore.StageKeyDestructionUnlessHeldAsync`; `PostgresErasureHoldOrdering`,
`SqlServerErasureHoldOrdering`). Every hold placement takes the same lock EXCLUSIVELY in the transaction
that inserts the hold (`PostgresLegalHoldStore.SaveHoldAsync`, `SqlServerLegalHoldStore.SaveHoldAsync`).
So a placement that commits first is visible to the decision's read and the key is never sent to the
provider, and a placement that starts while a decision is open waits for it. The hold read itself goes
through the hold service on its own connection; what makes it sound is the lock, under which no placement
can commit between the read and the decision's commit. One lock for the database, not one per subject: a
hold need not name a subject, and a tenant-wide or estate-wide hold must be ordered against the same
decisions. EVERY hold write is ordered, placement and update alike (`SaveHoldAsync`, `UpdateHoldAsync`): an
update writes the active flag and the expiry, so it can put a released hold back in force or extend one that
has lapsed, and either is a hold coming into force.

**PRECEDENCE: the hold is read before the claim is tested.** A caller whose claim has been superseded AND
whose subject is under a hold is answered `Held`, not `ClaimLost`. Nothing is staged either way.

**A hold write that had to wait says so.** The exclusive lock is first asked for without waiting; when it
is not free, the hold store logs a Warning naming the hold after it commits. The lock is database-wide, so
the line says that A key destruction decision or another hold write was open in that database. It does not
say which data subject's: answering that would need the hold store to read the erasure store's staged
intents, which it does not.

**THE CAPABILITY BELONGS TO THE FRAMEWORK'S OWN STORES, AND IT CANNOT BE PRESENTED WITHOUT THE LOCK.**
`IErasureHoldOrdering` and `IHoldOrderedKeyDestructionStore` are internal. The lock is private to each
provider, so a store written outside the framework has no way to take it and therefore no way to keep the
promise; the type being internal makes that inexpressible rather than documented. Inside a provider, the
object a legal-hold store answers `GetService` with IS the lock it writes every hold under
(`PostgresErasureHoldOrdering`, `SqlServerErasureHoldOrdering`), and that object is only ever made from a
connection string that names its database.

**NO CAPABILITY UNLESS THE DATABASE IS WRITTEN DOWN.** A connection string with no `Database` (PostgreSQL,
where it defaults to the user name) or no `Initial Catalog` (SQL Server, where it is the login's default)
lands wherever the login points, so two stores given the same string need not be in one database. Such a
store presents no ordering at all, and takes no ordering lock.

**The comparison can miss an ordering; it never claims one.** The domain is the server as spelled plus the
named database, compared ordinally. `.`, `localhost`, `(local)` and `tcp:host,1433` are one server and four
domains. Nothing canonicalises them: spell the server the same way in both connection strings.

**ABSENCE IS VISIBLE.** The erasure service uses the ordered decision only when both stores name the same
domain, and reports which it is (`ErasureService.HoldOrdering`: in force or not, and the reason). When it is
not in force the same reason is logged once at start-up as a Warning
(`ErasureDiscoverySourceValidator`): the two stores name different databases, one of them names none or is
not one of the framework's SQL stores, or the registered `ILegalHoldService` is decorated or replaced. A
deployment registered with `AddNoLegalHolds()` logs nothing; there is nothing to order. Without the ordering
a hold committed between a key's hold read and its staged decision does not block that key. The
certification guarantee above still holds in full. A handle with no readable material stages nothing and so
has no ordered decision; there is nothing at it to destroy.

**Evidence, against real PostgreSQL and SQL Server, in `PostgresErasureConcurrencyShould` and
`SqlServerErasureConcurrencyShould`:** `NotCertifyOverAHoldCommittedBeforeTheFinalDestruction` places a real
hold from inside the provider's delete call and requires the run not to complete and to name the destroyed
handle, with `CompleteAndCertifyAnErasureWithNoHold` as its liveness twin.
`BlockAKeyWhoseHoldCommittedBeforeItsDecision` places the hold between the per-key read and the decision and
requires that the provider was never asked to delete. `MakeAHoldPlacementWaitForAKeyDecisionAlreadyInFlight`
starts a placement inside an open decision and waits until the database's own lock view shows it blocked,
then requires it to commit and the next decision to be held.
`NotBlockTheKeyButStillNotCertifyWhenHoldsLiveInAnotherStore` is the absent capability as behaviour.
`WithholdTheCompletionForAHoldPlacedDuringTheDestructionWindow` covers the confirmation pass and the
release. `MakeAHoldReactivationWaitForAKeyDecisionAlreadyInFlight` does the same for an update that puts a
released hold back in force. `PresentNoHoldOrderingUnlessTheConnectionNamesItsDatabase` requires both stores
to present nothing on a connection that names no database and the same domain when it does.
`SayWhenAHoldPlacementWaitedForAKeyDecision` requires the Warning for a placement that waited and its
absence for one that did not, and `SayWhyHoldOrderingIsNotInForce` the service's stated reason. The reasons
and the single start-up line are bound by `ErasureHoldOrderingStateShould`. At the store,
`ErasureStoreConformanceTestKit.HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce`
runs on both SQL stores; `ErasureStoreKeyJournalArmsShould` shows it failing against five wrong stores.

### Reading and mutating a hold are asymmetric, deliberately

**A tenant sees an estate-wide hold. A tenant cannot modify one.**

A tenant must see it, because it blocks that tenant's erasures. A tenant must not modify it: a mutation
matching an estate-wide row would let one tenant re-home an estate-wide preservation order into its own
partition, silently lifting it for every other tenant — whose next erasure then proceeds and reports
success. Reads use *owned-or-estate-wide*; mutations use strict ownership.

### Releasing a hold is a compare-and-set, so a hold extended under a sweep is not released

**An update to a legal hold is applied only while the stored record still carries the `LegalHold.Version`
the caller read. If the record moved in between, the write is refused, nothing is stored, and
`LegalHoldConcurrencyException` is raised. In particular: a hold whose expiry is extended between the
expiration sweep's read and its write REMAINS ACTIVE, with the extended expiry, and the sweep reports the
conflict at warning level rather than absorbing it.**

Releasing is a read-modify-write — read the hold, decide, write the whole record back — so without a
version check the decision lands over whatever the record became in the meantime. A hold is the authority
that stops an erasure destroying records a controller is legally obliged to keep, so the consequence of the
lost update is not a lost hold but lost records, irreversibly. And it is silent: the released record is
well-formed and carries a plausible reason, so an auditor inspecting it afterwards sees a legitimate
auto-release with no trace that an extension ever existed.

The comparison is a term of the same statement that writes (`version = @ExpectedVersion` in the relational
providers' `UPDATE`; `ConcurrentDictionary.TryUpdate` against the compared instance in memory), never a
read the store performs first — a store that reads the version, compares it, then writes has only moved the
race a few microseconds later.

**On a conflict, callers re-read and re-decide; they do not retry.** Repeating the same write against a
fresh version reinstates the lost update. The expiration sweep re-reads and, if the hold is no longer
expired, makes no change at all — the correct outcome when an operator has just extended it.

**The sweep reports every outcome, and on an instrument an operator can alert on.** It logs each conflict
at warning level with the hold and case, and counts every hold it considered on
`dispatch.legal_hold.expiration.outcomes`, tagged `outcome` = `released` / `extended` / `contended` /
`missing` / `failed`. The counter exists because the log alone is not enough: a log line is read by
somebody already looking, and a hold whose release keeps losing a concurrency check is exactly the
condition nobody is looking at — left unresolved it stays active past the period it was filed for.
**Alert on a sustained non-zero `contended`**; `extended` is normal operation.

How it is verified: `LegalHoldStoreConformanceTestKit.UpdateHoldAsync_StaleVersion_ShouldThrowAndLeaveHoldIntact`
binds the refusal for every provider (the reader takes a copy, a second writer extends the expiry, the
reader's stale release is refused and the extension survives), with
`UpdateHoldAsync_Succeeding_ShouldIncrementVersion` as its liveness twin — an uncontended update is still
applied and advances the version, so a store that refuses everything cannot pass. At the sweep level,
`ExtendingAHoldDuringTheExpirationSweepShould` asserts both halves against the real in-memory store: the
hold stays active with its extended expiry and the conflict is reported, and a genuinely expired hold with
no contending writer is still released.

Consumer obligation: round-trip `LegalHold.Version` unchanged. Building the record to write with a `with`
expression over the one that was read carries it across; constructing a fresh `LegalHold` from parts
discards it and the write will be refused rather than silently applied.

Known gap: a database provisioned before the version column existed has no column for the store's
statements to bind. The store's schema verification fails closed at startup and names the missing column;
it does not migrate the table.

### Every write that commits a terminal erasure status is a compare-and-set, and its refusal is reported

**No shipped store commits a terminal erasure status — Completed, Cancelled, Failed, PartiallyCompleted or
CompletedExceptConcurrentWrites — without carrying its concurrency predicate in the same statement as the
write, and without reading the result to decide what the caller is told.** A write refused because the
request moved or its claim moved returns an outcome saying so; it is never reported as applied.

**How it is achieved.** The predicate lives in the statement, so check and write are one indivisible act
rather than a read followed by a decision. The relational stores put it in the `WHERE` clause of the
`UPDATE` and branch on the affected-row count; the in-memory store performs the comparison and the write
inside one lock on the request's own transition gate.

Both completion overloads are listed separately below, because the sealed overload is a different
statement with its own predicate and the ordinary one does not represent it.

| store | write | statement + result |
|---|---|---|
| SQL Server | status write (Failed, PartiallyCompleted, CompletedExceptConcurrentWrites) | `SqlServerErasureStore.cs:357`, read back through `StatusWriteVerdict.ToOutcome` |
| SQL Server | completion | `SqlServerErasureStore.cs:1901`, affected-row count |
| SQL Server | completion, sealed | `SqlServerErasureStore.cs:1637`, in a transaction that rolls back when the count is zero |
| SQL Server | cancellation | `SqlServerErasureStore.cs:1999`, affected-row count |
| PostgreSQL | status write | `PostgresErasureStore.cs:1473`, read back through `StatusWriteVerdict.ToOutcome` |
| PostgreSQL | completion | `PostgresErasureStore.cs:1804`, affected-row count |
| PostgreSQL | completion, sealed | `PostgresErasureStore.cs:1192`, in a transaction that rolls back when the count is zero |
| PostgreSQL | cancellation | `PostgresErasureStore.cs:1899`, affected-row count |
| in-memory | status write, completion, cancellation | `InMemoryErasureStore.cs:406`, `:706`, `:1495`, each comparing and writing inside one lock |

The two cancellation writes carry a status predicate and no claim term. That is deliberate rather than an
omission: cancellation is admitted only from the two statuses that precede execution, and a request an
executor holds has left them, so there is no custody for a claim term to fence.

**The shape that would violate this guarantee, named so it stays re-checkable.** A status write whose
`WHERE` clause carried only the request identifier while the method still inspected an affected-row
count — because the count cannot be zero for a row that exists, so the check could not fail, and the
method would report every refusal as applied. That shape is absent from all nine writes above. A reader
re-checking this guarantee should look for it directly rather than for the presence of a result check,
which both the sound and the unsound form have.

**Consumer obligation, and the boundary of what the table above establishes.** `IErasureStore` is a public
interface a consumer may implement. The guarantee is therefore a property of the three stores shipped
here and says nothing about a store written elsewhere: a consumer implementation that read the request,
decided, and then wrote unconditionally would satisfy its own tests and lose a terminal outcome under
contention. The published conformance kit is the only instrument that binds an implementation this
framework did not write, and its arms cannot be declined.

**Known gap.** The conformance kit has no arm asserting that a terminal write is refused once the claim
has moved, so for a consumer's own store this property is **UNVERIFIED** — it is stated here as measured
for the shipped stores only. The shipped stores are also three independent implementations with no shared
write helper, so the invariant holds in three places rather than one.

### Field encryption is idempotent, so a retried write cannot double-wrap a value

**Encrypting an annotated record twice yields the same stored value as encrypting it once. A caller that
retries the same instance after a failed write does not produce a value wrapped in two envelopes.**

This matters because `SubjectFieldCryptor.EncryptFieldsAsync` encrypts the object it is handed in place,
and a caller that encrypts its own instance is then followed by a write that can fail. When it does, the
caller still holds an instance whose annotated fields have already been replaced by envelopes, and the
natural response to a transient fault is to retry that same instance. (The encrypting event-store
decorator is not such a caller: it encrypts a copy decoded from the event's bytes, so the event the
caller passed in keeps its plaintext.) A
write path that could not tell an envelope from plaintext would encrypt it a second time, and the stored
value would then decrypt in one pass to an envelope string rather than to the subject's data — a
corruption that presents as a *successful* decryption, which is the worst shape it could take.

The guard keys on the envelope marker, not on the presence of a value. An **unmarked** value is the
legacy form written before the marker existed, so it is still encrypted rather than skipped; treating
unmarked as already-encrypted would leave personal data in the clear for exactly the records written
earliest.

### A completed erasure in one tenant never renders another tenant's personal fields unreadable

**For tenants T and U where U is not T, a completed erasure of data subject s in tenant T leaves every
personal field of tenant U readable -- including the fields of U's own data subject whose
consumer-supplied identifier is also s.** The per-subject crypto-shred key handle is injective in the
tenant, so T's subject and U's subject are two keys, and the destruction of one is not the destruction of
the other.

This is falsifiable in one observation, and the observation is two ordinary writes and one ordinary
erasure with no race and no crash: tenant T writes a personal field for its subject `42`, tenant U writes
one for ITS subject `42`, tenant T's erasure of `42` completes, and tenant U's field must still decrypt to
its plaintext. A `null` there would be this framework stating that U's data was lawfully erased, over data
no erasure request ever named -- irreversible, because the key is gone, and silent, because a tombstone is
indistinguishable from a lawful erasure to everything downstream.

The reason the handle has to carry the tenant rather than be filtered by one is that **a key handle is the
one identity in this subsystem with no row beside it.** Every other pseudonymised identifier is a column on
a record whose query carries a tenant term; a handle is a name in a key store, and there is nowhere to put
a tenant column, so the name itself must carry the tenant. Data-subject identifiers are supplied by the
consumer from their own entities, so customer numbers, employee identifiers and e-mail addresses repeat
across tenants in ordinary multi-tenant deployments -- the collision is the common case, not the exotic one.

**How it is achieved.** One derivation, reached by both paths, refusing to produce a handle without a
tenant: `SubjectKeyHandle.ForSubjectHash` (`Erasure/SubjectKeyHandle.cs:164`) keys an HMAC over a
**escaped segment** composition of the tenant identifier and the subject's pseudonymisation token,
using `SegmentedKey.Compose`. Escaping preserves segment boundaries: plain concatenation makes tenant
`a` with subject `bc` one input with tenant `ab` and subject `c`, which would introduce a cross-tenant
collision in the act of removing one. The result is 64 uppercase hexadecimal characters -- the same width and character set as
the handle it replaced, so no key-store object-name constraint moves, and no tenant identifier appears
anywhere it could be case-folded or rejected.

**The tenant is an explicit parameter of the derivation and is never read from ambient state inside it,
because the two callers have two different authoritative tenants.** The write path's is the ambient tenant
of the request doing the write, resolved at `CryptoShredding/FieldEncryptor.cs:111` and passed on to
`CryptoShredding/SubjectKeyManager.cs:89`. The erasure's is the tenant its own REQUEST recorded, resolved
at `Erasure/ErasureService.cs:572`; an erasure runs from a background processor whose ambient tenant is
usually nothing and is never authoritative for a request somebody else filed earlier. A derivation reading
ambient state would silently derive the wrong handle there, and a wrong handle on the erasure path destroys
nothing while reporting a completed erasure -- the mirror of the defect above, and just as silent. The
destruction is queued at `Erasure/ErasureService.cs:661`, and the destruction-confirmation pass derives the
same handle at `Erasure/ErasureService.cs:1609`.

**The exact resolved owner is preserved**, through `SubjectKeyHandle.OwningTenant`.
The explicit default tenant and the untenanted storage partition remain distinct owners. Missing or
blank owners are rejected, not normalized or silently replaced. The write path supplies its captured
owner; erasure supplies the owner persisted on its request. Both paths must therefore name the same
owner deliberately, rather than relying on ambient context when background processing runs.

**The owner a request records is resolved from the HOST, and a request naming a different one is
refused.** This paragraph previously stated the sentence above as a requirement and nothing enforced it:
each erasure store resolved the persisted owner from the value on the incoming request, so a request
naming any other tenant was accepted and became the owner the destruction derived its handle from. The
write path had encrypted under the host's resolved term, so the two disagreed and the erasure destroyed a
handle nothing had minted -- no key found, no error recorded, request completed, certificate signed, data
still readable. A requirement with no enforcement site is the shape this document exists to prevent, and
it had one here.

Resolution is now a single function, `Erasure/ErasureRequestOwner.cs`, called by all three erasure stores
rather than computed inline in each -- the in-memory, PostgreSQL and SQL Server stores previously carried
the same expression character for character, which is one contract implemented three times and an error in
it replicated three times. Under multi-tenancy the resolved ambient scope is authoritative; otherwise the
ambient context's own resolved identity is, because that is the term `CryptoShredding/FieldEncryptor.cs`
encrypts under. **The ambient SCOPE and the ambient CONTEXT are not interchangeable here**: in
single-tenant mode the scope is the reserved untenanted partition while the context resolves the
deployment's default identity, so resolving from the scope would reintroduce the same divergence with the
signs reversed. A request whose tenant is unset accepts the resolved owner; one naming a different tenant
is rejected by name rather than silently corrected, because substituting the right term without a word
would discard what the caller asked for and tell them nothing.

**Evidence.** `tests/unit/Excalibur.Compliance.Tests/Erasure/AnErasureOwnerComesFromTheHostNotTheRequestShould.cs`
RED-detects a violation: its safety arm fails against the previous resolution, and it is paired with two
liveness arms so a resolver that refused every request -- which would satisfy the safety arm while making
every erasure unfileable -- does not pass. **Known gap:** those arms exercise the shared resolver through
the in-memory store only. The other two providers are covered because they call the same function, not
because an arm ran against a database, so a provider that stopped calling it would not be caught there.

**The AES-GCM associated data binds the tenant transitively**, because the handle is written into it
length-prefixed. The `TenantId` field of the encryption context is populated as well, on the write at
`CryptoShredding/FieldEncryptor.cs:132` and on the read at `CryptoShredding/FieldEncryptor.cs:200`; it was
previously left unset on this path, so a field documented as preventing cross-tenant associated-data
ambiguity produced the same value for every tenant. It is **not** the control that separates two tenants --
the handle is -- and binding it without fixing the handle would have converted a silent tombstone into a
loud authentication failure while the key was still destroyed: the same unrecoverable loss, with a
different symptom. The read rebuilds it from the ENVELOPE, never from the reader's ambient tenant, because
a legitimate read happens from places with no ambient tenant at all and the associated data must be
byte-identical to what the write bound.

### A null from a field read means erased, and it is produced only when the LEDGER says so

**`IFieldEncryptor.DecryptAsync` returns `null` for a personal field only when this deployment's
append-only destruction ledger holds a row for the key HANDLE AND the key GENERATION that field's envelope
names. A row is written only after an irreversible destruction this deployment performed has already
completed, so a row's existence IS the destruction statement. The absence of a row is "not destroyed" and
the read then attempts the decrypt; an inability to READ the ledger is an exception, never "not destroyed".
An envelope that names no generation is refused before the ledger is consulted.**

The HANDLE is part of the ledger's key, not a filter applied around it, and it is the component that makes
the guarantee hold for a provider this framework did not write. **Falsifiable in one observation: record a
destruction at handle H for generation g, then ask about a different handle H' and the same g — the answer
must be "not destroyed".** Keyed on the generation alone, the oracle rests on a second invariant nothing
enforces: that one generation identifies key material uniquely across every handle. Every shipped provider
satisfies it, because each mints 128 bits from a cryptographic random source through one shared entrance —
but `KeyGeneration` constrains the SHAPE of a generation and not its ENTROPY, and says so in its own
documentation. A consumer-supplied `IKeyManagementProvider` that DERIVED its generation from the data
subject would hand two tenants' distinct keys one identifier, one row would answer for both, and one
tenant's erasure would report the other's live personal data as lawfully erased. With the handle in the key
that state is unreachable whatever a provider does, so the obligation disappears rather than being
documented somewhere a future provider author must remember to read.

**Keying on the pair keeps what the generation alone bought.** Many generations may exist at one handle, so
a destroyed generation stays destroyed whatever is provisioned at that handle afterwards, and a SECOND
destruction at one handle is a different generation and therefore a distinct row rather than a dropped one.
That last property is why keying on the HANDLE ALONE would be wrong, and the schema comments that argued
against the handle were arguing against exactly that — correctly, and not against the pair.

Achieved at `Erasure/InMemoryErasureStore.cs:405` and the two SQL stores' composite primary key, asked at
`CryptoShredding/FieldEncryptor.cs:285`, which takes the handle from `EncryptedData.KeyId` — the envelope's
own value, not one re-derived from the subject, so it names the material actually being read.

This is the guarantee that makes a `null` readable as a lawful crypto-shred, and it is falsifiable in one
observation: destroy a key through any path that writes no ledger row -- a soft-delete that leaves the
material recoverable, or a destruction performed outside this framework -- and the read must not answer
`null`. Nothing else in the system can restate it afterwards --
the tombstone reaches the consumer as a loaded aggregate with a field cleared, and nothing downstream ever
learns whether the data was erased or merely out of reach.

Absence is not the predicate, and cannot be, because the two are indistinguishable on backends with a
recovery window: Azure Key Vault answers a soft-deleted key with 404 for the whole retention period while a
single recover call restores it. Nor is the key handle, and nor is the version ordinal: a subject's handle is
derived from the subject, so the next ordinary write after an erasure provisions new material at the same
handle and the ordinal restarts from the beginning. Both then answer "not destroyed" **truthfully, about
material the reader is not holding.** The question is therefore asked of the **key generation** — an
identifier minted per provisioning from a cryptographic random source, which a later provisioning at the
same handle cannot reproduce. It is bound into the AES-GCM associated data, so a holder of the ciphertext
cannot rewrite it.

The generation is read from the **encryption context** on both the write and the read path, never from key
metadata when writing. That is what keeps the envelope formats separable: a caller whose envelope has
nowhere to carry a generation supplies none, binds none on either side, and is unaffected — which the store
decorators rely on. The field path's refusal of an absent generation is what makes that conditional binding
safe: without it, an envelope with the property stripped would re-read as the no-generation form and
authenticate correctly, a downgrade anyone could perform by deleting one JSON field.

**The encrypted audit log carries a generation and is no longer an instance of the no-generation case.**
Its envelope is a compact binary frame rather than JSON, so it had nowhere to carry one until its format
version was raised to 2, which added a length-prefixed generation field; `Audit/AuditLogEncryptionService.cs`
resolves the generation from `KeyMetadata.Generation`, supplies it on the context so the provider binds it,
and stores the value the provider returns, so the frame cannot carry a generation its authentication tag
was not computed over. Its read takes the generation from the frame. A frame written in an earlier format
version is refused by name rather than read as the current layout.

**An encrypted audit field sealed by a key service that only wraps is readable, and before format version 3
it was not.** A cloud KMS or an HSM deliberately never exports key bytes, so the data key protecting the
field exists in exactly one place after the write: the frame. Format version 3 carries it there, with its
wrapping-key identity and its algorithm, each length-prefixed and bounds-checked before use as an offset;
a key service that exports raw key material records a zero blob length instead, so the two key paths are
distinguished in the data rather than inferred. Before that, the frame recorded only the key handle and
version — which names a key a wrapping-only service cannot hand back — so the write succeeded and every
read of it threw. **That ordering is why this is stated as a guarantee rather than a limitation: the write
was the only moment the consumer could still have acted, and it was silent.** Evidence:
`Audit/AnAuditFieldSealedByAWrappingOnlyKeyServiceShould`, whose fixture is a key service implementing
`IKeyWrappingProvider` and deliberately not the internal key-material interface — the material-exporting
fixture the sibling suite uses constructs only the state in which the correct and the defective frame
agree, which is why the defect shipped under a green suite. Measured: dropping the wrapped key from the
frame reddens the three wrapping-only arms and leaves the raw-material twin green; dropping only the
wrapping-key identity reddens exactly one arm.

**A key escrowed on a key service that only wraps is recoverable, and before the escrow row carried the
wrapped data key it was not.** `Excalibur.Compliance.SqlServer`'s key-escrow store persists the wrapped
data key, its wrapping-key identity and its algorithm alongside the ciphertext, in both of the two places
the path encrypts: the escrow row itself, read back when a custodian batch is wrapped, and the outer layer
of that batch wrap, read back at recovery. A key service that exports raw key material records a null blob
instead, so the two key paths are distinguished by the row rather than inferred from how the reader happens
to be configured. Before this, both reads rebuilt their envelope from columns that held no wrapped key, so
the escrow write succeeded and the recovery it exists for could not run — discovered at the one moment
escrow exists to survive. **VERIFIED BY A RUN against real SQL Server, provisioned from the shipped script
with default options.** Evidence:
`Compliance/SqlServer/AnEscrowSealedByAWrappingOnlyKeyServiceShould`, whose fixture is a key service
implementing `IKeyWrappingProvider` and deliberately not the internal key-material interface. Measured:
dropping the wrapped key from the escrow-row read reddens the recovery arm and the column arm and leaves
the exported-material twin green; dropping it from the batch-wrap read alone reddens exactly the recovery
arm, so the second round trip is separately load-bearing rather than riding on the first.

**An encrypted ElasticSearch field sealed by a key service that only wraps is readable, and before its
result type carried the wrapped data key it was not.** `EncryptedFieldResult` carries the wrapped data key
whole, as the framework's own wrapped-key type rather than as loose members, so it cannot be half-persisted.
**A caller that stores this result MUST store that member with it**: on a wrapping-only key service it is
the only surviving copy of the data key, and a stored field without it cannot be decrypted by anything,
including the process that wrote it. Null is the exported-material path and is a legitimate value.
**VERIFIED BY A RUN.** Evidence:
`ElasticSearch/Security/Encryption/AFieldSealedByAWrappingOnlyKeyServiceShould`, including a fresh-encryptor
arm over a fresh key service, so the stored result is the only thing crossing the boundary, and an arm for
the integrity-validation route, which rebuilds the same envelope by a second path. Measured: dropping the
wrapped key reddens four of five arms and leaves the exported-material twin green; dropping only the
wrapping-key identity reddens exactly one.

**Known gap — the combination is still not refused at start-up.** A host pairing a wrapping-only key
service with a persisted format that cannot carry a wrapped key starts cleanly, and all three formats this
framework writes now carry one — so the gap is a guard against the next format rather than a live defect in
these. Building it needs a capability declaration the persisting components do not yet expose; without one
a validator has nothing to read.

The audit path records no generation in exactly one case, which it
states in its own surface: when it is constructed without an `IKeyManagementProvider`, or when the provider
names none for the key. **Its refusal of an absent generation is NOT the field path's** — the audit path
records the absence and binds nothing on either side, so an auditor-facing read still succeeds; the field
path refuses. The two differ because the field path consults the destruction ledger and the audit path does
not, so only the field path has a question that an absent generation would make unanswerable.

Achieved at `CryptoShredding/FieldEncryptor.cs:158` (the format-version refusal), `:176` (the
absent-generation refusal, before any key is resolved and any associated data is computed), `:172` (the
affirmative destruction predicate at `:209`, asked before a decryption is attempted because a
re-provisioned handle
fails its authentication tag rather than reporting a missing key) and `:272` (the predicate itself, which
reads the ledger and nothing else). The generation enters the associated data at
`Encryption/AesGcmEncryptionProvider.cs:638`, inside the builder at `:617`.

The refusal when nothing can state a destruction is no longer a branch to be found. The ledger is a required
constructor dependency (`CryptoShredding/FieldEncryptor.cs:93`), so a composition with no way to answer the question fails at service
resolution rather than at a read -- and start-up refuses it before that, at
`CryptoShredding/CryptoShreddingLedgerWiringValidator.cs`.

The read path and the erasure path now agree. Erasure verification already refuses to certify a deletion a
provider cannot confirm (`Erasure/ErasureVerificationService.cs:377`); before this, erasure said "not yet
irrecoverable" while reads of the same subject said "erased", and the read is what a consumer sees.

RED-detected by `tests/unit/Excalibur.Compliance.Tests/CryptoShredding/AnAbsentKeyIsNotAnErasureTombstoneShould.cs`
— the safety arm (absent but recoverable must not tombstone), the liveness arm (a stated destruction still
degrades open), the refusal arm (no capability names what to implement), and an arm binding the trigger to
the error the real AES-GCM provider raises.

The generation half is RED-detected by
`tests/unit/Excalibur.Compliance.Tests/CryptoShredding/AnEnvelopeWithNoKeyGenerationIsRefusedShould.cs` —
the absent-generation refusal and its early-refusal assertions (the key store is never asked and no
decryption is attempted), the empty-string shape of the same absence, the format-version refusal, a liveness
arm so refusing everything cannot pass, and three arms over real AES-GCM: ciphertext written under one
generation does not open under another, does not open for a reader that omits the generation, and a caller
supplying none on either path still round-trips. The re-mint case itself — an erased subject's earlier record
still tombstoning after a later write re-mints the subject's key — is covered by
`CryptoShredding/CryptoShredTwoSubjectShould.cs`, which also covers the full real-stack path.

Providers are held to the generation-scoped contract by
`KeyManagementProviderConformanceTestKit`, whose load-bearing arm asks about a generation the backend has
never held **at a live key handle** and requires "destroyed" — a provider that answers the handle instead of
the generation fails it.

**Consumer obligation:** a host whose key provider does not implement `IKeyDestructionStatusProvider`
cannot load an erased subject's aggregate — degrade-open does not apply to it. The exception names the
capability. This is the deliberate direction: a failed read is loud and recoverable, a fabricated erasure
tombstone is neither.

**Known gaps:**

- **A provider that supplies no generation cannot be used for crypto-shredded fields.** `KeyMetadata.Generation`
  is nullable, so such a provider compiles and every other capability works; its field writes produce
  envelopes the read path then refuses. The refusal names the cause. Nothing establishes at startup that a
  configured provider supplies one.
- **A provider must destroy whatever records the generation when it destroys the key.** Where the generation
  lives in a sidecar record rather than being intrinsic to the backend's own versioning, that record dying
  with the key is the provider's obligation, and a provider that leaks it hands the next provisioning at the
  same handle the destroyed generation's identifier. The shipped providers do this; a consumer-authored one
  is not checked.
- **The Azure Key Vault provider is verified against an emulator, not the service.** Its generation is a tag
  it writes on each key version and carries across rotations; the key-management conformance suite runs
  against it over the real Azure SDK and a Key Vault emulator. Nothing here has been run against Azure
  itself.
- **After concurrent first provisioning on Azure Key Vault, versions of one key can carry different
  generations, and an erasure records only one of them.** Key Vault has no conditional create, so callers
  that provision the same absent key at the same moment each create a version, and each version gets its own
  generation. An erasure records the generation of the key's current version. An envelope sealed under one
  of the other generations then names a generation the ledger does not hold: after the erasure it **fails to
  decrypt with an error rather than reading as erased**. The data is unreadable either way, because the key
  is destroyed with all its versions; what is wrong is the answer, an error where a null is owed.
  **Provision each key once, at deployment or before the first write, rather than from several callers at
  start-up.** A key provisioned by a single caller has one generation and is unaffected.
- **Ciphertext written before the envelope carried a generation cannot be read.** It is refused by format
  version rather than mis-read, and there is no read path for it: the generation it would need was never
  written down.

### Where a `[PersonalData]` member is encrypted at rest, and what happens where it is not

**With crypto-shredding registered, a `[PersonalData]` member written through the event store or the
snapshot store is encrypted, or the write and the host are refused by name, or the host declared that type
as stored unencrypted. On the other paths below the attribute encrypts nothing, and on five of them nothing
says so at run time.** "Registered" means `AddEventSourcingCryptoShredding()`.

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

The arms are in `PersonalDataIsNeverStoredUnencryptedSilentlyShould` (event-sourcing unit project) unless
another class is named. Each "not in the clear" arm reads what the store beneath the decorators holds, and is
paired with a control that finds the marker when nothing asked for encryption. The same properties hold in
a published Native AOT executable: `tests/harnesses/PersonalDataEncryptionAotProbe`.

How it is achieved: the refusal is one type-level test in `SubjectFieldCryptor.EncryptFieldsAsync`
(`CryptoShredding/SubjectFieldCryptor.cs`), reached for every event type that carries the attribute at all;
the start-up form runs it over `IEventTypeRegistry.RegisteredEventTypes` in the event-sourcing package's
`CryptoShreddingWiringValidator`. A type with no `[PersonalData]` member costs the one cached lookup it
already cost.

Consumer obligations: nothing re-encrypts what was already stored. Events of a type that carried
`[PersonalData]` with no `[DataSubjectId]`, and members that could not be encrypted, written before this
refusal existed, are still in the clear in the event store; so are snapshots written before snapshots were
encrypted.

### Encrypting a store does not change what that store can do

**Wrapping an outbox store for encryption preserves the capabilities the store already had. A capability
that reports on the store's own shape is answered by the store underneath, never by the wrapper.**

The one that matters in practice is whether the store retains a successfully-sent message as a countable
row or deletes it on send. The relational delete-on-sent stores report that they do not; the tracking
stores report that they do. A wrapper that failed to pass the question through would make a delete-on-sent
store indistinguishable from a tracking one for exactly the consumers who enabled encryption, and callers
— including the conformance kit — would then go looking for a row that store had already deleted.

A capability is passed through unmediated only when no member of it, declared or inherited, carries
message content: those members move identifiers, reasons, sequence numbers and fencing tokens. A
capability whose surface *can* carry a payload is resolved to a mediating view instead, so that reaching
it cannot become a way around the encryption — and one that is neither is denied rather than guessed at.
The forwardable set is enumerated by name at
`Encryption/Decorators/EncryptingOutboxStoreDecorator.cs:56` and supplied to the base decorator at `:92`.

**Both outbox preparation capabilities are mediated, not denied — and denying one of them did not degrade a
feature, it made the host unstartable.** The event-sourced repository stages integration events through
`IOutboxPreparer` on its default strategy, and its start-up validator reads an unresolved capability as one
the store does not have. So while ordinary preparation was denied, a consumer who enabled outbox encryption
over any store that can prepare was refused at start-up — and the refusal named the store underneath, which
is the component that *had* the capability. Encryption over the outbox is the configuration a consumer with
a compliance obligation reaches for first, so this was a total, consumer-reachable failure of the composition
rather than a missing convenience.

Ordinary preparation is mediated by encrypting an owned snapshot of the already-encoded message and
delegating, which is the same transformation the staging path applies; the admission deadline passes through
untouched because it participates in canonical submission identity. The transactional preparer instead
routes through the store's own payload-transform facet, because its enqueue member serializes a caller
object the decorator cannot encode. No ordinary payload-transform contract is needed and none was added.
Nothing plaintext escapes through the prepared handle: it exposes the message identifier, the tenant, and
the canonical wire bytes, which are the provider's encoding of what it was given.

**Evidence, and the distinction the arms are built around.** `AnEncryptedOutboxStillOffersOrdinaryPreparationShould`
and `AnEncryptedOutboxResolvedFromTheContainerCanPrepareShould`. Making the capability merely *resolve* —
by forwarding the store's own preparer — would start the host and stage plaintext through the object that
promised to encrypt it, which is strictly worse than refusing to start. So the arms assert that the prepared
submission's canonical bytes do not contain the plaintext, paired with liveness twins for a key service in
`Disabled` mode and for a store that genuinely cannot prepare (where a view over nothing would be a promise
the operation will be performed when it cannot be). Measured: withholding the capability reddens six of the
eight arms and leaves the two cannot-prepare boundary arms green; *forwarding* it instead of mediating
reddens exactly the two arms that assert ciphertext, which is why presence and mediation are separate
properties here.

**Known gap in the evidence, stated rather than implied.** No arm runs the repository's own start-up
validator over a decorated store; that validator is internal to its own package, and its behaviour over a
store that offers or withholds this capability is pinned by its own arms. The link that was previously
exercised by nothing — that the object a host resolves after enabling encryption offers the capability at
all — is the one covered here. Every per-store staging arm in the repository composes that validator with a
**bare** store, which is why eleven green arms did not see this.

### Key management: rotation never strands ciphertext and nothing reports work it did not do

- **The re-encryption sweep counts only fields it rewrote.** `ReEncryptionService` decrypts each field and
  encrypts it under the target; a field whose new envelope names the same key id, version and generation
  from the same provider is left byte-for-byte unchanged and is not counted. There is no short-circuit on
  the key id, because a same-provider rotation keeps the key id. **Evidence:**
  `ReEncryptionReportsOnlyWhatItRewroteShould`.
- **Automatic rotation is single-flight and bounded for an undated key.** `RotatingEncryptionProvider`
  re-reads the active key under a gate before rotating, so concurrent encrypts past `MaxKeyAge` rotate once;
  a key the backend reports no creation instant for is dated from this process's own rotation of it, so it is
  rotated once per `MaxKeyAge` rather than on every encrypt. Age is measured on the injected `TimeProvider`.
  **Evidence:** `AutoRotationRotatesOncePerDueKeyShould`.
- **Multi-region key wrapping follows the region in service.** `MultiRegionKeyProvider` answers
  `GetService(typeof(IKeyWrappingProvider))` with a router that resolves the active region's wrapping on
  every call, so a failover reaches wraps and unwraps resolved before it; it answers `null` when the active
  region cannot wrap. **Evidence:** `MultiRegionWrappingFollowsTheActiveRegionShould`.
- **An Azure Key Vault version's number never changes while the version exists, and is the same from every
  process.** It is the low 31 bits of SHA-256 of the version's Key Vault identifier, which the service assigns
  when the version is created and never changes. Nothing is stored to produce it: no tag, no counter, no
  clock, so a tag a consumer edits cannot renumber a version, and a rotation is one create request with no
  window in which the new version reports a different number. Two versions of one key can share a number
  (about n squared in 4.3 billion for a key with n versions); a version whose number is already shared when
  it is created is not handed out, and a lookup by a shared number is refused, naming both, rather than
  answered about the wrong version. Numbers reported by earlier prereleases are not carried.
  **Evidence:** `AnAzureVersionNumberComesFromItsVersionIdShould`, `AnAmbiguousAzureVersionNumberIsRefusedShould`,
  and the provider's conformance suite against a Key Vault emulator. UNVERIFIED against the service.
- **An AWS KMS lookup of version 1 never answers about another version.** Each version has an alias of its
  own. A key provisioned before those aliases existed has only its unversioned alias, so a lookup of version
  1 that finds no alias falls back to the current key, and answers with it only when that key itself reports
  version 1. Once the key has been rotated the current key is a later version and the lookup answers `null`.
  **Evidence:** `AwsKmsVersionOneFallbackShould`, against the LocalStack KMS API: a rotated key with no
  version-1 alias answers `null`; a never-rotated one is still found. UNVERIFIED against AWS itself.
- **Cost of an Azure Key Vault encrypt.** Each encrypted value wraps a data key, and the wrap resolves its
  version by number. The first wrap under a given version lists the key's versions once; the resolved version
  is then remembered for `MetadataCacheDuration`, so later wraps cost one read of that version and the wrap
  call itself, whatever the number of rotations. A number that resolves to no version or to more than one is
  never remembered. **Evidence:**
  `AnAmbiguousAzureVersionNumberIsRefusedShould.ListTheKeysVersionsOnceForRepeatedWrapsUnderOneVersion` and
  `.RefuseAnAmbiguousNumberEveryTimeItIsAsked`. No throughput benchmark has been run.
- **A wrapped envelope is decrypted under the exact version that wrapped it, never under a version chosen by
  number.** Every AES-GCM envelope written through `IKeyWrappingProvider` records the wrapping version in
  `WrappedDataKey.WrappingKeyId` (for Azure Key Vault, the versioned key URI). The decrypt asks
  `IKeyWrappingProvider.GetWrappingKeyVersionAsync` for that version first and gates on its status; only when
  the provider does not identify versions that way, or the envelope records none, does it look the key up by
  the envelope's integer number, which still refuses a number two versions share and names both. So a shared
  number never makes a wrapped value unreadable, and no path decrypts under a different version than the one
  that wrapped. **The wrap itself uses the version the encrypt resolved**, so the envelope's number and its
  recorded wrapping version always name the same version: Azure Key Vault fetches the version the number
  names (refusing a number two versions share), and Vault Transit encrypts with that `key_version` (which
  Transit refuses below the key's minimum encryption version rather than substituting the latest). AWS KMS
  exposes one addressable key per identifier, so its version argument has nothing to select.
  **Evidence (wrap):** `AnAmbiguousAzureVersionNumberIsRefusedShould.WrapUnderTheVersionTheCallerResolvedRatherThanTheCurrentOne`
  and `RefuseToWrapUnderANumberTwoVersionsShare` (SDK model factory); `VaultEnvelopeKeyWrappingShould.Wrap_under_the_requested_version_and_never_silently_under_the_latest`
  (real Vault). **Evidence:** `AWrappedEnvelopeResolvesItsKeyByTheWrappingVersionShould` (including behind
  `MultiRegionKeyProvider`) and `AnAmbiguousAzureVersionNumberIsRefusedShould.ResolveTheRecordedWrappingVersionEvenWhenItsNumberIsShared`,
  against the SDK's model factory.
- **The in-memory key escrow is refused at startup unless accepted.** `AddKeyEscrow` registers a startup
  validator that fails when `KeyEscrowBackupService` is the resolved `IKeyEscrowService` and
  `KeyEscrowBackupOptions.AllowVolatileEscrow` is false. **Evidence:** `AVolatileKeyEscrowIsRefusedAtStartupShould`.
- **A master-key backup wraps the key's own material or is refused, and it is never satisfied with
  material the service invented.** `InMemoryMasterKeyBackupService.ExportMasterKeyAsync` and
  `GenerateRecoverySplitAsync` resolve the key's material through one seam
  (`Encryption/InMemoryMasterKeyBackupService.cs`, `AcquireKeyMaterialAsync`): material the host
  registered or a restore recovered is used, otherwise the key service is asked for the bytes, and a key
  service that does not export key material — a cloud KMS or an HSM — yields a refusal
  (`MasterKeyBackupException`, `MasterKeyBackupErrorCode.KeyNotFound`) rather than a substitute. This is
  what makes the recorded `KeyHash` and the Shamir recovery shares name the consumer's key rather than
  bytes generated at export time. **Evidence:**
  `InMemoryMasterKeyBackupServiceShould.Refuse_to_export_a_key_whose_material_it_does_not_hold`
  (constructing the state where the key exists and only its material is absent, which a fixture that
  registers material first cannot reach) and
  `Export_a_key_whose_material_only_the_key_service_holds` for the admitted case.
- **A backup reports itself valid only if it can still be unwrapped to the material its hash names.**
  `VerifyBackupAsync` decrypts `EncryptedKeyMaterial` and compares a recomputed SHA-256 against the
  recorded `KeyHash`; a backup that cannot be unwrapped, or that unwraps to different material, reports
  `IsValid` and `IntegrityCheckPassed` false with the reason in `Errors`. Observing that the hash and
  ciphertext fields are populated is not an integrity check, because a backup wrapping the wrong bytes
  populates them identically. **Evidence:**
  `InMemoryMasterKeyBackupServiceShould.Report_a_backup_whose_material_does_not_match_its_hash_as_invalid`
  and `Report_a_backup_that_cannot_be_unwrapped_as_invalid`; the expiry and format arms additionally
  assert `IntegrityCheckPassed` is true, so each invalid verdict names the one field that caused it.
- **KNOWN GAP — the in-box master-key backup is not durable, and nothing refuses it at startup.**
  `InMemoryMasterKeyBackupService` holds its backups, shares and recovered material in process memory, so
  a host that restarts has nothing left to restore from. Unlike the in-memory key escrow there is no
  startup refusal, because the framework registers no `IMasterKeyBackupService` at all: a host that wants
  one constructs it, which is the point at which the type's own documentation states the limitation.
  Treat it as a development and test implementation; a deployment that must survive a restart supplies its
  own `IMasterKeyBackupService` over durable storage and can verify it against
  `MasterKeyBackupServiceConformanceTestKit`.
- **Recovery tokens generated without a quorum are split with the configured one, and a key is released
  to exactly that threshold of shares and to no fewer.** `IKeyEscrowService.GenerateRecoveryTokensAsync`
  takes a nullable custodian count and threshold; each `null` resolves to the provider's configured default
  (`KeyEscrowBackupOptions.TotalShares` / `SplitThreshold`, `SqlServerKeyEscrowOptions.DefaultCustodianCount`
  / `DefaultThreshold`) and the resolved pair is validated in one place for both providers
  (`KeyManagement/QuorumRecoverySeam.cs`, `ValidateQuorum`) before any state is read: a threshold below 2,
  a threshold above the share count, or more than 255 shares is refused, including when an explicit value
  conflicts with a configured default. The configured default is not a floor: an explicit threshold lower
  than it is honoured. The same bounds are refused at startup for the configured values.
  **Evidence:** `KeyEscrowConfiguredQuorumShould` (in-memory provider, at 3 of 5, 4 of 7 and 2 of 2: the
  threshold recovers the key, one share fewer cannot be combined);
  `KeyEscrowServiceConformanceTestKit.GenerateRecoveryTokensAsync_NullQuorum_ShouldApplyConfiguredDefault`;
  `SqlServerKeyEscrowDefaultQuorumShould` (resolution and refusal, without a server);
  `SqlServerKeyEscrowQuorumRecoveryShould.RecoverKey_WithTheConfiguredDefaultQuorum_WhenTheCallerNamesNone`
  (real SQL Server, a configured 4 of 6).
- **Automatic rotation attempts a failing key a bounded number of times and never goes quiet about it.**
  A key whose rotation fails is retried `KeyRotationRetryOptions.MaxRetryAttempts` times after the first
  attempt, no sooner than `RetryDelay` apart, and not at all when `RetryFailedRotations` is false
  (`KeyRotation/KeyRotationService.cs`, `CheckAndRotateCoreAsync`). Once retries are used up the key is
  still overdue, and every later check lists it in the batch result's errors and logs it; it is attempted
  again only after a restart or a forced rotation. **Evidence:** `KeyRotationRetryAndMetricsShould`.

### Retention enforcement acts only on the scope the host declares

**The retention policies handed to a retention contributor are exactly those of the types the host
declared, through `AddRetentionPolicies<T>()` or `AddRetentionPoliciesFromAssembly(assembly)`. A type the
host did not declare is never in that set, whether or not it is annotated with `[PersonalData]` and
whether or not its assembly is loaded.**

The population is computed from the named type or assembly when it is declared
(`Retention/RetentionPolicyDeclaration.cs:23`, `:40`) and the enforcement service acts on their union and
nothing else (`Retention/RetentionEnforcementService.cs:55`). It is never discovered by scanning the
process's loaded assemblies. Enforcement deletes, so a spurious member of an ambient population is a
deletion nobody asked for, in a scope nobody can enumerate.

- **In scope:** every `[PersonalData]` public instance property with a positive `RetentionDays` on a
  declared type. Declaring a type or assembly that yields no such property is refused at registration.
- **Never deleted by a policy:** data of any undeclared type; data inside its retention period as of the
  pass's evaluation time (`RetentionContributorContext.AsOf`, read from the registered `TimeProvider`);
  anything at all on a dry run.
- **Not silently switched off:** with enforcement enabled and nothing declared, host startup fails
  (`Retention/RetentionEnforcementOptionsValidator.cs:38`). The one exception is a host whose only
  contributors are the built-in outbox and inbox ones, which delete by their own age bound and never read
  the declared policies. Enforcement is off only when the host sets `Enabled = false`.
- **Legal holds are not consulted by the enforcement pass.** A retention policy names a type and a
  period, not a data subject, so the pass has nothing to check a hold against. A contributor that deletes
  subject data must check `ILegalHoldService` itself before deleting (see consumer obligations).
- **Registering retention enforcement is the only way the pass starts.** No other registration in this
  package starts it.

### A declared aggregate retention survives an erasure whole, readable, and named on the record

**Guarantee: an aggregate type declared through `AddErasureRetention` **in the view of the instance that
executes the erasure** is not tombstoned, its snapshots are not deleted, its read-model rows are not
cleared, its `[PersonalData]` fields written while that declaration was held still DECRYPT after the
subject's key is destroyed, and the erasure record names the type with the lawful basis, the written
justification, and the period it is kept under. This holds for EVERY data subject named inside a retained
type, not only the one the obligation was written with in mind. An aggregate type that is NOT named is
erased exactly as it is with no retention declared at all — **unless the executing instance is stale,
in which case nothing is erased at all; see the next paragraph.**

**AN UNNAMED TYPE IS NOT ERASED "NORMALLY" ON A STALE INSTANCE — THE WHOLE REQUEST IS WITHHELD.** The
refusal described below is not per type: when the deployment-wide record holds a live declaration the
executing instance does not hold, that instance destroys NOTHING and the request reaches no terminal
state, so every type in scope is left as it was — including the ones no declaration names. This is
deliberate and it is a safety property rather than a simplification. Sparing per type would leave the key
decision and the row decision free to disagree: the key for a declared type would survive while the
erasure contributors, which read only this instance's own declarations, tombstoned that type's rows and
cleared its read models. A spared key over deleted data protects nothing and the record would say the
type was retained.

*The sentence above previously ended at "erased exactly as it is with no retention declared at all",
unqualified. That is true of an instance whose view is current — the ordinary case — and false of a stale
one, where nothing is erased. The unqualified form therefore described the one configuration a reader
most needs warning about as though it behaved like every other.*

**What a consumer should expect from a withheld erasure:** the request is not discharged, nothing is
destroyed, and it is re-offered. Treat a withheld request as outstanding work, not as a completed one —
an erasure obligation that has not been met is its own breach with its own deadline, so a request that
stays withheld needs an operator, not patience.

**THE QUALIFIER IS LOAD-BEARING AND THIS SENTENCE USED TO OMIT IT.** It read *"written while the
declaration was in force"*, unqualified, and **"in force" has no deployment-wide referent**: each process
builds its retention registry in its own constructor from declarations written IN CODE, and nothing
compares one instance's set against another's. There are only per-instance views, so the unqualified
sentence quantified over an instant that does not exist, and it was therefore FALSE during any rolling
deploy that adds a retention. The guarantee above is the true one; the superseded wording is quoted here
because it is the sentence a reader may have acted on.

**THE WINDOW, in falsifiable terms.** During a deploy that ADDS a retention declaration, with more than one
instance live, an instance that does not yet hold the new declaration can execute an erasure and
irreversibly destroy the key, the escrow and the recovery tokens for an aggregate type the deploy declares
retained — and certify it `Completed`, because by its own view the erasure was correct. The loss is
confined to types declared in that deploy and to subjects erased inside that window. **A single-instance
deployment cannot reach it**, because there is no other view to be behind.

**Consumer obligation, and it is CONDITIONAL on one registration.** The refusal described below is
performed by a gate that reads a durable, deployment-wide record of declared retentions. That record is
resolved OPTIONALLY, and when it is absent the gate passes everything — which is correct for a
single-instance deployment, and silently unprotective for a multi-instance one. The gate cannot tell those
two cases apart, so the deployment has to say which it is.

- **Using a shipped provider store** (`AddPostgresErasureStore`, `AddSqlServerErasureStore`, or the
  `Add*Compliance` registration that calls one): nothing to do. The record is registered alongside the
  store, so the refusal below is live.
- **Running more than one instance with a store you implemented yourself:** register an
  `IErasureRetentionDeclarationLedger`. Until you do, the gate refuses nothing, and the obligation is the
  pre-gate one — quiesce erasure execution across a deploy that adds a retention declaration, or ensure
  every instance holds the new declaration before any instance serves.
  The framework cannot tell how many instances you run, so it does not refuse this configuration. It
  reports it: with a retention declared, no record, and any store other than the in-memory one, each
  erasure that proceeds logs a warning (event 92805). Arms:
  `AStaleRetentionViewWithholdsDestructionShould.Warn_when_it_proceeds_with_no_record_over_a_store_other_processes_can_share`
  and its two silence arms, each mutant-proven. A warning is not a refusal; the obligation stays yours.
- **Running exactly one instance:** no record is needed. There is no other view to be behind.

*(An earlier revision of this paragraph read "Consumer obligation until the deployment-wide record lands",
while the section below already described the refusal in the present tense. Both sentences were true of
different deployments and a reader acted on whichever they opened first — and neither said that the record
had to be registered, which nothing in the tree did. A consumer who read the refusal and stopped quiescing
had no gate.)*

**A STALE INSTANCE NOW WITHHOLDS THE DESTRUCTION, and the predicate is CONTAINMENT.** A durable,
deployment-wide record holds the declared `(tenant, aggregate type)` pairs. Before any destruction the
executing instance refuses when **the record holds a live declaration it does not hold**.

> **AN INSTANCE RECORDS ITS DECLARATIONS ONLY IF THE ERASURE SCHEDULER IS REGISTERED, AND THAT IS A
> SEPARATE REGISTRATION FROM ERASURE ITSELF.** This passage read *"Each instance records its own once
> per process"* until 2026-11-21, and that sentence is FALSE for a host which registers erasure and
> declares a retention without also registering the erasure scheduler. The advance to the
> deployment-wide record has exactly one trigger and it is the scheduler, so such a host never writes to
> the record. The record then stays empty, the containment predicate above holds TRIVIALLY, and a key
> covering newly retained data is destroyed irreversibly while the request is attested complete. There
> is no race in this: it happens on every erasure that host performs.
>
> **AND A REGISTERED SCHEDULER THAT IS DISABLED REACHES THE SAME END STATE, which the startup refusal
> could not see until 2026-12-11.** `ErasureSchedulerBackgroundService.ExecuteAsync` returns at its first
> statement when `ErasureSchedulerOptions.Enabled` is false, before the advance runs, so the record stays
> empty exactly as it does with no scheduler at all — while a probe that inspects service *registration*
> reports the host sound. The flag is public, settable, shipped, and constrained by no options validator,
> so the configuration is one line of a consumer's composition, and it is the more dangerous of the two
> because the registration looks correct. The refusal now reads the flag as well as the registration, and
> names the flag rather than telling an operator who already registered the scheduler to register it.
> Evidence: `ADeclaredRetentionNothingWillPublishRefusesToStartShould` — a safety arm for registered-and-
> disabled and a liveness twin for registered-and-enabled, without which a validator refusing every host
> that configures the scheduler at all would pass. A host that registers no scheduler options keeps
> starting: the option defaults to true, so an absent binding is an enabled scheduler. Measured: dropping
> the flag read reddens exactly the registered-and-disabled arm and leaves the other six green.
>
> **THIS IS A PROTOCOL GAP, NOT A REGISTRATION GAP, AND THE DISTINCTION DECIDES WHETHER A FIX WORKS.**
> This passage read *"CONSUMER OBLIGATION, until the two registrations are made indivisible: a host that
> declares a retention MUST also register the erasure scheduler"* until 2026-11-21. That sentence names a
> real obligation and then mis-describes the remedy, in the direction that makes an insufficient fix look
> complete: no arrangement of registrations inside one process can order that process's write to the
> record against a sibling instance's destruction.
>
> **WHAT IS GUARANTEED.** An instance refuses to destroy a key for a tenant when the deployment-wide
> record holds a live declaration for that tenant which the instance's own code does not hold.
>
> **WHAT IS NOT GUARANTEED — and this is the shape of the mechanism rather than a defect in it.** That
> the record holds every declaration every live instance holds. Each instance writes its own
> declarations on its own schedule; no instance can enumerate the live instances, and none can establish
> that a concurrently-starting sibling has written yet. Every pair an instance writes is a pair it
> already holds, so writing can only ever tighten the predicate **for other instances** and contributes
> nothing to the writer's own refusal. The refusal therefore NARROWS the window — from the whole deploy
> to the interval between a new instance becoming able to serve and its write completing — and does not
> close it. A deployment whose record has never been written satisfies the predicate TRIVIALLY and
> refuses nothing.
>
> **CONSUMER OBLIGATION, and registering the record does NOT discharge it.** Across a deploy that ADDS a
> retention declaration, either record the new declarations in the deployment-wide record **before any
> instance of the new version serves**, or quiesce erasure execution until every live instance holds the
> new declaration.
>
> **LIVENESS, stated because fail-closed is not free on a path whose job is destruction.** After a
> rollback the record is ahead of every live instance, so every instance is known-stale and every
> erasure is withheld until an operator withdraws the declaration explicitly. A withheld request is
> re-pollable and does not consume the request's fault budget, so it is not lost — but it is also not
> progressing, and a subject not erased is its own breach with its own deadline. Monitor withheld
> erasures; do not read a quiet scheduler as a completed one.
>
> **Treat the guarantee as UNVERIFIED** for any host that does neither of the two things named above,
> and for any host that registers erasure without the erasure scheduler — the write to the record has
> exactly one trigger and it is the scheduler's poll.

**Containment, not "the local set is a strict subset of the record" — and that distinction is a reachable
counter-example rather than a preference.** The subset form conjoins the real hazard with a condition that
is not a safety condition at all (that this instance knows nothing the record does not), and that second
conjunct OPENS the gate precisely when an instance is behind in one pair and ahead in another:

```
v2 declares {A, C}   advances fully                 record = {A, C}
v3 declares {A, B}   advance records A, FAILS on B  record = {A, C}
strict subset: is {A,B} a subset of {A,C}?  No  -> PASSES -> v3 destroys C's key
containment:   does v3 hold C?              No  -> REFUSES
```

A partial advance is reachable by construction, because SQL Server has no single-statement
insert-if-absent and records pair by pair.

**Containment makes a PARTIALLY FILLED record sound to compare against. It does NOT make the advance's
completion irrelevant to safety, and the earlier wording of this paragraph said it did.** Superseded, quoted
so a reader who absorbed it recognises it: *"Containment also makes the advance's COMPLETION irrelevant to
safety, which matters because N inserts cannot be made atomic."* What containment actually buys is that a
prefix never produces a FALSE REFUSAL and never makes the comparison unsound with respect to what is
recorded — which is the part that matters, because N inserts cannot be made atomic. But an **unrecorded**
pair is invisible to every instance, so for that pair no stale instance can detect its own staleness, and
the destruction proceeds. Completion is therefore safety-bearing for the pairs that did not land, which is
precisely why the latch closes only on complete success. A model check refutes the latch-on-prefix design in
three steps: one instance declares a retention, its advance writes none of it, the latch closes anyway, and
a second instance holding no declarations passes containment against an empty record and destroys the
retained type.

**The comparison runs twice, and only the later one is the safety mechanism.** The record only grows, so
the earlier read observes a subset of what the later one observes and can only ever refuse LESS. The
pre-claim comparison is a LIVENESS device: it refuses before the execution claim, so the request stays
scheduled and a current instance takes it on the next poll — where a refusal after the claim would have
nowhere to put the request. The comparison immediately before the first destruction is the whole safety
property, and ONE refusal there covers both readers of the declaration set, the key spared by the executor
and the rows spared by the event-store contributor. Per-key refusal would be unsound: a key destroyed
while the rows are spared leaves retained records present and permanently unreadable.

**A REFUSAL IS A DELAY, NOT A FAULT.** It is reported as a refusal rather than a failure, so it does not
spend the request's retry budget — which, at exhaustion, would have written a terminal status that no pass
enumerates and converted a correct withholding into a permanent non-erasure.

**The advance is recorded from the scheduler's poll, not before this instance's first erasure.** The
advance protects OTHER instances from this one, so anchoring it to this instance's first erasure would
begin that protection days after the deploy in a low-volume deployment, and would leave the first
post-deploy erasure decided by poll timing. It is deliberately not a readiness check: a compliance-store
outage withholds this instance's erasures and does not stop it serving. **A PARTIAL advance never counts
as advanced** — an unrecorded pair is a pair for which no stale instance can detect its own staleness,
with no tell anywhere — so the latch closes only on complete success and retries on the next poll.

Bound by `AStaleRetentionViewWithholdsDestructionShould` — six arms, each mutant run and attributed:
replacing containment with strict subset reddens the incomparable-state arm; treating a tombstone as live
reddens the withdrawn arm; closing the latch before the record confirms reddens the retry arm. Its
liveness arms assert that an instance holding MORE than the record proceeds, and that a deployment with no
record proceeds — without them every arm here is satisfied by a gate that refuses everything, which is its
own regulator's finding.

**WHAT IT DOES NOT CLOSE, and this is a property of the problem rather than of the design.** The window
narrows to "until the first instance has recorded its declarations"; it does not close. At the instant
before any instance has recorded anything, *"the pair was declared and nothing recorded it"* and *"the pair
was never declared"* differ in no variable any running process can observe, so no mechanism confined to the
fleet can separate them. The consumer obligations below are what close the remainder, and they survive the
mechanism.

**ALSO NOT DONE: an instance does not act on a TOMBSTONE.** A withdrawn declaration correctly stops making
an instance look stale, but an instance whose own code still declares a withdrawn retention continues to
spare that type. Refusing the erasure there would be the wrong direction — the harm prevented is
over-retention of one type's key, while the harm caused is the subject not being erased at all — so acting
on it means dropping that one obligation, which is a change in two packages and is tracked separately.

Note the word: this is the opposite direction from the retention *enforcement* pass above, which
DELETES after a period. This one WITHHOLDS destruction because the law requires the data kept — the
Article 17(3) case, where the obligation covers the subject's identity and not merely the transaction.

**The unit is the aggregate type, WHOLE, and that is a legal fact rather than a simplification.** An
obligation to keep a record attaches to the RECORD: a statute requiring sales records to be kept does
not require the buyer and permit deleting the salesperson, because a partly-erased record is a mutated
record and a mutated record has no evidentiary value — which was the entire reason for keeping it. So a
retained type is never tombstoned, for anyone, and every subject named inside it keeps their key for it.
A subject who appears in a retained aggregate is not erased from it, and the record names the retained
type, the lawful basis, the written justification and the period it is kept under. It does **not** tell
the requesting subject that their own personal data is what persists in that type — see the known gap
below, which is the authoritative statement of what the record does and does not say. *(This sentence
read "and is told so on the record" until it was corrected here. That was the assertion the known-gap
section already records an earlier version of this document as having made: the correction reached the
disclaimer and not this section conclusion, 166 lines above it, which is the half a reader meets first.)*

**How it is achieved.** It is implementable at this unit because an event belongs to exactly one
aggregate: an aggregate boundary is therefore an event boundary, and a retention can be honoured
without ever splitting a stored row, whose erasure is total — all fields and its type name together.
One branch in the event-store contributor's per-reference loop skips the whole destructive triple —
snapshot delete, tombstone, read-model clear — for a declared type
(`Erasure/EventStoreErasureContributor.cs:187` in `Excalibur.EventSourcing`). The event store is unchanged and knows nothing about retention; it is told
which aggregate to erase and has no opinion about which ones it is asked for.

Readability is what makes the surviving record worth keeping, and it comes from the key handle rather
than from new cryptography. A key handle is a NAME, and the provider mints random material at whatever
name it is given, so widening the handle with the aggregate type yields a second, independently
destroyable key with no envelope machinery (`CryptoShredding/SubjectKeyManager.GetOrCreateKeyAsync`).

**EVERY aggregate type's handle is widened, declared or not, and the write path reads no retention
declaration at all.** The superseded design widened only a DECLARED type's handle, and this document
asserted the consequence as a guarantee -- *"every other value stays under the subject's own handle, which
is the one the erasure destroys unconditionally and the only one it can enumerate."* That sentence is
quoted here because it was WRONG and a reader may have absorbed it. Widening only for a type declared AT
WRITE TIME puts every non-aggregate write and every undeclared-aggregate write on the SAME handle, so a
retention declared afterwards binds two obligations to one key with opposite required values: destroying
it makes legally retained data unreadable, and sparing it leaves personal data recoverable for a subject
reported erased. That is reachable with no concurrency at all.

**So the erasure no longer re-derives the handles it destroys; it ENUMERATES them.** The write path
records every handle in a durable ledger BEFORE minting the key at it
(`IKeyMintLedger.RecordMintIntentAsync`, called from `SubjectKeyManager.GetOrCreateKeyAsync`), and the
erasure destroys the union of the handles it can derive from declared retentions and the handles that
ledger reports (`IKeyMintLedger.ListHandlesAsync`, read in `Erasure/ErasureService.ExecuteAsync`).
Recording before minting is the load-bearing order: the reverse admits a crash leaving live key material
with no row, which nothing would ever enumerate. A row with no key behind it is handled -- the provider
answers not-found and nothing is attested from the absence. The erasure additionally refuses to destroy a
discovered key that resolves to a retained handle. The decrypt path needs no change, because the envelope
carries the handle that produced it.

**A WRITE THAT LANDS WHILE AN ERASURE RUNS IS DETECTED, AND THE ERASURE REFUSES TO CERTIFY.** The
mechanism is a two-state row, and the reasoning behind it is worth stating because the obvious remedies do
not work. The ledger row is written BEFORE the key is created, so while a write sits between those two
steps it is invisible to both observables an erasure has: the ledger's handle set is unchanged since the
erasure read it, and the key material reads absent because it genuinely is not there yet. That state is
**observationally identical** to a writer that crashed between its row and its mint -- which is safe and
correctly ignored -- and the two diverge only after the certificate is signed. So re-reading the handle
set buys nothing, and no number of material probes separates them: the key store cannot tell "not yet
created" from "destroyed".

What separates them is the row itself. `RecordMintIntentAsync` writes it as PENDING;
`MarkMintedAsync` confirms it once the key exists (`SubjectKeyManager.GetOrCreateKeyAsync`). A row is in
one of three states: pending, confirmed, or abandoned. An erasure attempts every handle on the ledger in
all three. **With a store that presents the subject seal, a pending row no longer withholds a completion:**
the erasure abandons it under the seal and completes -- see *An erasure seals its data subject while it
destroys the subject's keys*. **With a store that presents no seal, the earlier behaviour stands:** the
erasure re-reads the ledger at attestation and raises an error for every handle still pending, which makes
`Completed` unreachable and yields `CompletedExceptConcurrentWrites` naming those handles. The superseded
text of this section is quoted below, because it described the gap as open and a reader may have acted on
it.

> *"A write for an obligation class with no declared retention, recording its handle after that read and
> minting after the destruction loop, leaves a live key holding this subject's personal data under a
> certificate that reports `Completed` and does not name it."*

**Confirming a mint FAILS CLOSED.** The confirmation is also the writer's validation: the store answers,
in one step, whether the subject's epoch is still the one the writer read with its intent and the subject
is unsealed. A refusal, or a failure to ask, returns no key and nothing is encrypted; the writer receives
`SubjectSealedForErasureException` and may retry.

> **Superseded, quoted because a reader may have relied on it:** *"Confirming a mint FAILS OPEN,
> deliberately ... A consumer's personal-data write is never failed because a confirmation could not be
> recorded. The consequence is that erasures for that subject report a concurrent write until some later
> mint at the same handle confirms the row, and the framework logs that at `Error` when it happens."* A key
> returned without that answer may already have a destruction record, so the value encrypted under it
> read back as erased. The log event that reported a lost confirmation is no longer written.

**A writer that stopped between its row and its key used to make its data subject uncompletable, and with
the subject seal it no longer does.** The row stayed pending with no later mint coming, there was no
abandon record, and every later erasure of that subject reported `CompletedExceptConcurrentWrites`. Two
things now resolve a pending row: the writer's own refused validation abandons it in the same step, and
the erasure holding the subject's seal abandons every row still pending when it lists the handles. An
abandoned row keeps its handle on the ledger and is still attempted, because a key may exist behind it.
**With a store that presents no subject seal the earlier behaviour is unchanged:** a row whose writer died
stays pending, and its data subject cannot reach `Completed`.

> **Superseded:** *"rows are insert-only and permanent by contract, there is no abandon record, and no
> operator remedy exists ... That subject can never reach `Completed`."* Rows are still never deleted. A
> row's state does change: pending to confirmed, pending to abandoned, and abandoned back to pending when a
> later writer records the intent again.

**THE ATTESTATION QUANTIFIES OVER WHAT THE LEDGER HOLDS, NOT OVER WHAT THIS PASS DESTROYED.** Before the
attestation signs anything it re-reads the subject's mint ledger and probes every confirmed handle on it,
less two sets: the handles this erasure deliberately retained, and the handles that already raised an
error of their own during the destruction. A handle holding live material that is in neither raises an
error, which makes `Completed` unreachable, and the outcome says a write arrived alongside.

**The second subtraction is the handles that REPORTED, never the handles the pass LOOKED AT**, and the
difference is load-bearing rather than pedantic. Subtracting everything the erasure enumerated was tried
and is wrong: the destruction's absent branch is an idempotent no-op by design — a handle whose key never
existed has no ciphertext this erasure could have made unreadable — so it raises no error and records no
coverage. A handle whose ledger row existed before the enumeration and whose key was created after the
destruction attempt is therefore enumerated, acted on, and reported by nothing. **Enumerated is an
intent; destroyed is a fact**, and the set where they differ is the blind spot of any check that
subtracts the enumerated set.

The predicate is *is the key material gone*, never *is this handle in a list the pass kept*, and that
choice is what keeps a retry honest: a handle an earlier pass destroyed probes as absent and is excused by
the probe itself, where a list-membership formulation would have to carry every earlier pass's handles and
would indict its own first pass the moment it forgot one.

> **This superseded a narrower check, and the superseded wording is quoted because a reader may have
> absorbed it:** *"the window is one round trip wide instead of spanning the whole
> enumeration-to-attestation period, and the dominant case -- a write already in flight when the erasure
> begins -- is caught."* Both halves were true of a write already IN FLIGHT and false of one that started
> **and finished** inside that period. For such a handle the window was the whole period, and the handle
> was in none of the three sets anything examined: not in the enumerated set, which predates it; not in
> the destroyed set, so the re-occupation probe never reached it; and not pending, because its mint
> completed, so the two-state row never reached it either. The certificate was signed over live key
> material with nothing raised. It was found by removing two grants from the formal model, not by a test.

**For a store that presents the subject seal, a concurrent write is now EXCLUDED during the final phase,
and the completion write is conditional at the store.** Both gaps this paragraph used to record are closed
there: the completion is one step that requires the seal and no pending row, and a subject under
continuous writes completes because key provisioning is refused while the final phase runs. The guarantee,
its cost and what it does not cover are in *An erasure seals its data subject while it destroys the
subject's keys*.

**For a store that presents no subject seal the gap is unchanged, and it is a gap: the erasure DETECTS a
concurrent write and does not EXCLUDE one.** The attestation re-read and the completion write are two
steps, so a row inserted between them is not seen, and the window is the whole probe loop rather than one
round trip. Nothing orders a concurrent write against the erasure, so a subject under continuous write
load can keep receiving `CompletedExceptConcurrentWrites` and never reach `Completed`.

> **Superseded:** *"KNOWN GAP -- it DETECTS a concurrent write, it does not EXCLUDE one. Two parts remain
> open."* True of every store when it was written; true now only of a store without the seal.

**One case is reported less precisely than it could be, stated rather than left to be discovered.** A
handle this request's own record says it destroyed, found live again, is excluded from the
concurrent-writes outcome and falls to a partial outcome instead -- including when this pass genuinely
destroyed it and a second write re-occupied it. The concurrent-writes outcome asserts that everything the
erasure set out to destroy is gone, and the request's own record contradicts that, so the imprecision runs
in the direction of not claiming success.

**Consumer obligations.** Quiesce writes for a data subject before executing their erasure: a write
racing the erasure makes that erasure report a concurrent write rather than complete, and an erasure that
must terminate by a deadline cannot be left to chance. Do not rotate the key your `IDataSubjectHasher`
derives from -- every pseudonymisation token changes at once, and every mint row recorded before the
rotation becomes unfindable while remaining perfectly durable, so an erasure after a rotation enumerates
nothing for every subject at once.

This subsystem's blast radius is catastrophic and its rigor floor is R4; **R3 and R4 are UNVERIFIED** for
the enumeration. The formal model under `spec/tla/` no longer grants the two checks it used to -- the
coverage set is the set the request enumerated, as the implementation's is, and there is no conjunct
barring certification while a write is mid-flight. Removing them turned both shipped-design arms red on
a reachable violation, which is how the gap quoted above was found. The arms now separate the mechanisms
one at a time: one refutes the design without the two-state mint row, one refutes it with the attestation
scoped to the enumerated set alone, one refutes it with the attestation re-read and the certificate as
separate actions, and one requires a useful certificate to stay reachable so the others cannot be
satisfied by a design that reports a concurrent write for everything and erases nothing.

**The rung is still UNVERIFIED and a green suite is not a discharge.** One grant remains and is a declared
constant rather than an assumption built into the model's shape: the attestation re-read and the
certificate are one action there and two in the code, which is the first remaining gap above. Read the
model's scope statement before citing any arm.

What was kept reaches the signed certificate beside the framework's own store-kind exemptions
(`Erasure/ErasureService.cs:720`). This is the part that makes the behaviour detectable from outside: a
certificate reporting a clean completion over data deliberately kept cannot be told from one over data
destroyed, and nothing downstream ever learns which it was.

**KNOWN GAP -- UNVERIFIED: the entry does NOT carry a subject-scoped statement, and an earlier version
of this document asserted that it did.** The entry carries the basis, the declared justification, the
period and the retained key handle (`ErasureException`). It carries no member and generates no text
saying that the REQUESTING subject's own personal data is what persists in the named type. The declared
justification is written about the RECORD, so on its own it does not tell the person reading it that
THEY are what survives inside it. Whether a subject-scoped notice is owed, and what it must say, is a
requirements question and is not settled here.

*Superseded wording, quoted so a reader who inherited it recognises it: "The entry states, in its own
words, that the requesting subject's personal data was not erased and lawfully persists in the named
type." That was false when written -- no such statement is produced.*

**Expiry is declared and reported, never promised — and releasing it is not yet a supported operation.**
The period is required, so it cannot be left unsaid, and startup validation rejects zero and below; an
absurdly long period is still constructable and is the declaring party's statement to defend. The instant
a particular record's obligation lapses depends on facts the framework does not hold (the transaction
date, the jurisdiction, whether the period was extended), so acting on someone else's statutory clock is
not a promise it can keep.

**The exit is NAMED ON THE RECORD, and that is what makes the period actionable.** Removing a declaration
does not destroy anything it protected: the retained key is not the subject's handle, so nothing in the
erasure path ever queues it, and a completed request is terminal and will not run again. The retained
record therefore survives until someone destroys that key BY NAME — so the erasure record names it. Each
retention entry carries `ErasureException.RetainedKeyHandle`, the handle still protecting THIS data
subject inside THAT aggregate type, in the form `IKeyManagementAdmin.DeleteKeyAsync` accepts. When the
statutory period ends, destroying it is the whole of the release.

It is written on the SAME pass that decides which handles to spare (`Erasure/ErasureService.cs:600`), from
the same map, so the set the erasure excluded and the set the record names are one iteration and cannot
disagree. It discloses nothing new: the handle is composed from the data-subject hash the payload already
states and a digest of the aggregate type the entry already names.

An entry with a NULL handle is a signal rather than a blank — a contributor spared a type this erasure made
no key decision about. It is left absent rather than invented, because a fabricated handle would be
destroyed with confidence.

**Evidence for the release path.** `TheRecordNamesTheHandleThatReleasesARetentionShould` (compliance unit
suite) binds it by USING the handle, not by matching a string: one arm asserts the recorded handle is
byte-for-byte the one the real write path put on a real envelope, and one destroys the recorded handle
through the real key admin and shows the retained data becomes unrecoverable. A third proves an entry the
erasure made no key decision about carries no handle. A plausible-but-wrong handle reddens all three.

**Evidence.** `ARetainedAggregateSurvivesErasureShould` (event-sourcing unit suite) binds the skip, the
per-type reporting, the subject-facing disclosure on the entry, the tenant scope, the read-model half,
and — as its non-vacuity controls — that an undeclared type and a host with no declarations are erased
unchanged. `ARetainedAggregateTypeKeepsItsOwnKeyShould` (compliance unit suite) binds the key half
against a real in-memory key provider and real AES-GCM: destroying the subject's handle leaves a
declared type's fields decryptable and an undeclared type's unrecoverable, a SECOND data subject named
in the same retained type stays readable through their own erasure, and a declaration belonging to
another tenant protects nobody here.

**Known gaps.**

- **Declaring a retention protects only what is written afterwards.** Events written before the
  declaration were encrypted under the subject's shared handle, which the erasure destroys, so they
  survive the tombstone with their personal fields no longer decryptable. Re-encrypting them is a
  migration the framework does not perform. **The signed certificate does not assert otherwise:** a
  retention entry states that the erasure did not TOMBSTONE the record, names the obligation it is kept under, and
  says nothing about whether this data subject's fields inside it are still readable, because the pass
  that writes the entry cannot establish that. Read the entry as *this record was kept*, never as *your
  data in it is intact*.
- **A contributor constructed with no retention registry honours no retention.** The constructor takes
  it explicitly, so a host that passes `null` tombstones everything the mapping returns. There is no
  overload that omits it silently.
- **Coverage is judged per LOCATION. A declared store kind ROUTES the request and never answers it.**
  A discovered personal-data location counts as covered only when a contributor names its
  table-and-field pair in `DischargedLocations`. A contributor's declared store kinds decide which
  registered obligations are put to it (`Erasure/DeclaredObligations.cs:41`) and establish nothing
  about what it erased.
  > **Superseded, quoted so a reader who absorbed it recognises it:** *"Coverage is judged per store
  > kind, not per aggregate type. A discovered personal-data location in the event store counts as
  > covered because a contributor declares that store kind, whether or not the particular aggregate
  > behind it was retained."* That was the behaviour and it was a defect, not a limitation: one
  > contributor declaring a kind discharged every location of that kind in every data category,
  > including rows it had never heard of, so a contributor that ran and erased nothing satisfied the
  > gate. The claim a certificate rests on is per table-and-field pair and the gate evaluated a
  > per-store-kind one. (It is NOT a per-ROW claim: `ErasureSummary` carries counts and table/category
  > name lists, never rows. An earlier revision of this bullet said per-row, which overstated the
  > document in the direction that made the defect sound worse than it was.)
  > The evaluator no longer receives the contributor list at all, so a declaration cannot reach the
  > coverage decision. Arms: `CoverageIsWhatAContributorErasedShould` — one refusing a contributor
  > of the right kind that erased nothing, one accepting a contributor that named the location, and
  > one pinning that two locations of the same kind are judged separately.
- **A retention that lapses does not reopen the erasure it blocked.** A retention is time-bounded, so
  once it expires the pass could act on the records it was barred from and discharge the obligation
  honestly. Nothing drives that. A partial erasure is a state no scheduler picks up again: the
  re-evaluation that exists reopens a request a LEGAL HOLD blocked and returns it to the scheduled
  state, and there is no counterpart for a retention. So the controller is left to raise a fresh
  erasure request after expiry, with nothing in the framework prompting it, while a hold in the same
  position is prompted automatically. Consumer obligation: if you declare a retention with a finite
  term, track its expiry yourself and re-request erasure for the subjects it blocked.
- **Two different gaps block completion, and they need DIFFERENT remedies.** The error names the store
  kinds and the table-and-field pairs and leaves the cause open, deliberately, because the right
  action depends on which gap you have and only your own registry can tell you.
  1. *Discovered, never registered.* Discovery reads a subject-scoped store independently of the
     registry, so a row can exist in a table nobody declared. No contributor is ever offered the pair,
     because contributors are offered only registered obligations. **Remedy: register the pair.**
  2. *Registered, under a store kind no contributor covers.* The pair is in the registry, but no
     registered contributor declares its store kind, so it is offered to nobody and is outstanding in
     both the discovered and the declared arm at once. **Remedy: register a contributor for that store
     kind.** Registering the pair again changes nothing — it is already registered.
  There is no third shape, and no configuration in which a pair the consumer never declared can be
  covered: a contributor can only report on obligations it was offered, which is what keeps a declared
  store kind a routing fact rather than an answer.
- **Verification class.** This guarantee is established by example-based tests. The seam's blast radius
  is catastrophic; property-based and model-checked rungs are UNVERIFIED for it.

### An erasure seals its data subject while it destroys the subject's keys

Applies when the erasure store presents `IErasureSubjectSealStore` AND the object it hands back is the very
object registered as `IKeyMintLedger`. The in-memory, SQL Server and PostgreSQL stores are both, so the
shipped registrations qualify. In any other composition -- a mint ledger registered apart from the erasure
store, or an erasure store behind a decorator that does not hand the seal through `GetService` -- the
erasure service does not seal at all: it enumerates through the registered ledger and runs as described
under the mint ledger above, detecting a write instead of excluding it. Start-up logs a warning naming the
store when a durable store could seal and the host will not use it
(`TheSubjectSealIsNeverSilentlyUnusedShould`, and
`Report_a_write_made_during_the_erasure_when_the_mint_ledger_is_not_the_store_that_seals`).

**Guarantee 1 -- a completion covers every key a writer was told it may use.** At the instant a completion
is recorded, every key generation whose provisioning was validated before that instant has a destruction
record. Arms, on SQL Server and PostgreSQL: `NotHandAWriterTheKeyAnErasureDestroyedBeforeItValidated`,
`DestroyAKeyProvisionedBetweenThePassesBeforeItCompletes`, `ReplaceAStoppedSealHolderWhichThenCanDoNothing`.

**Guarantee 2 -- a writer is never told it may use a key that already has a destruction record.** Without
this a writer's new value reads back as erased. Arms: `RefuseAWriterThatValidatesDuringTheFirstDestructionPass`,
`NotHandAWriterAnExistingKeyAnErasureDestroyedBeforeItValidated`,
`NotLetASupersededEraserDestroyAKeyItEnumerated`, `NotLetASupersededEraserDestroyAKeyCreatedAfterItLooked`.

**Guarantee 3 -- some erasure of the subject completes.** With finitely many writers and an erasure that
keeps being executed, the subject reaches `Completed`, including when a writer stopped between recording
its intent and creating its key, and when the erasure holding the seal stopped. Arms:
`CompleteASubjectWhoseWriterStoppedMidProvision`, `ReplaceAStoppedSealHolderWhichThenCanDoNothing`,
`LeaveTheSubjectUnsealedWhenAPassEndsEarly`.

**Guarantee 4 -- the cost a consumer sees.** While a subject is sealed, provisioning a key for it is
refused with `SubjectSealedForErasureException`, and nothing is created. Arms:
`RefuseAWriterDuringTheFinalPhaseAndAdmitItsRetry`, `LeaveAWriterAloneWhenNoErasureIsRunning`.

Each of those is one arm body in `ErasureSubjectSealControls`, run by `SqlServerErasureConcurrencyShould`
and `PostgresErasureConcurrencyShould`. The store's own steps are held one by one by the six
`SubjectSeal_*` arms of `ErasureStoreConformanceTestKit`, which run against all three stores.

**How it is achieved.** Per owner and data subject the store keeps an *epoch* and at most one *seal*.

What is relied on is not that each step is one statement. It is that each step decides on ONE read of the
seal row taken inside the call, writes in the same statement or transaction as that read, and that every
write an erasure makes while sealed presents the holder and the epoch again.

| step | what it does | refused when |
|---|---|---|
| seal | raises the epoch by one and records the erasure's claim as holder | another claim's seal is recorded whose lease has not lapsed by the store's clock |
| writer's intent (`RecordMintIntentAsync`) | tests the seal, reads the epoch, records the intent | the subject is sealed: nothing is created |
| writer's validation (`MarkMintedAsync`) | confirms the row only if the epoch is the one read with the intent and the subject is unsealed | either changed: no key is returned, and the writer's pending row is abandoned |

On SQL Server each of the two writer steps is a batch in which exactly one statement gives the answer: a
read-only statement when the row needs no change, and the writing statement otherwise. Which of the two
runs is chosen by a probe that decides nothing else. On PostgreSQL each is a single statement.

| step | what it does | refused when |
|---|---|---|
| any status write for the request | clears the seal that request holds, in the transaction that writes the status | — |
| enumerate under the seal | lists every handle and abandons the intents that never completed | the seal was taken over: nothing is read or changed |
| stage a destruction | records the generation about to be destroyed | the seal or the claim was lost |
| read the seal again | immediately before each call that destroys a key | the seal was lost: the erasure stops |
| complete | records the completion and releases the holder's seal, together | the seal was lost, the claim was lost, or an intent is unresolved |
| release | clears the holder's seal and no other; the epoch does not move | the caller does not hold it |

An erasure runs two sealed passes. The first seals, enumerates, destroys and releases, with no completion.
The contributors then erase records from the consumer's stores **unsealed**. The second seals again,
enumerates again, destroys what is live, asks the key provider about every candidate handle, and records
the completion. A key provisioned while the contributors ran was validated against an unsealed subject, so
it is live material, and the second pass destroys it. Every key-destruction pass is sealed because the
epoch moves only when a seal is taken: a key destroyed with no seal taken would leave the epoch where a
writer read it, and that writer would then validate a destroyed key.

The seal's lease is the lease of the erasure request's claim (`ErasureOptions.Execution.ClaimDuration`),
judged by the database's clock inside the sealing statement. A lapse does not release a seal and does not
admit a writer. It lets another execution take the seal.

**What the consumer pays, and what bounds it.**

- **Two refusal windows per erasure.** Key provisioning for the subject is refused during the first pass
  and during the second. Each lasts for the subject's key destructions at the key provider plus a handful
  of statements at the erasure store; neither includes contributor work. A write for any other data
  subject is unaffected.
- **A refused write is retried by the caller.** The framework does not retry it. `IFieldEncryptor.EncryptAsync`
  throws `SubjectSealedForErasureException`; nothing was encrypted.
- **A write that succeeds after the erasure is new personal data.** It is encrypted under new key material
  at the same handle. What was erased stays erased, and the new value is not erased until the subject is
  erased again.
- **A recorded seal always names a request some executor will claim again.** Every write that takes a
  request out of its run -- a partial or failed outcome, completed-except-concurrent-writes, a legal hold,
  the hand-off to the provider's own destruction window, the completion -- clears that request's seal in
  the same transaction as the write. A process that stops, or a release that cannot reach the store, after
  such a write therefore leaves no seal. Arm, on all three stores:
  `SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal`.
- **If the erasure's process stops INSIDE a sealed pass**, before any outcome is written, the subject stays
  sealed and the request is still in progress. With the erasure scheduler running it is offered again once
  its claim has lapsed, so the refusal lasts at most the claim duration plus one scheduler polling interval
  (`ErasureSchedulerOptions.PollingInterval`) plus that execution's first pass. **With no scheduler running,
  the subject stays refused for key provisioning until that request is executed again.** The exception
  carries `ErasureRequestId`, which names it.
- **A request that stops its process every time it is executed keeps its subject sealed almost
  continuously.** The scheduler's retry budget is counted in the process that dies, so nothing caps the
  attempts, and nothing in the framework bounds this case.
- **A release that fails while the run continues** leaves this run's own seal recorded. The run seals again
  under the same claim at the next epoch; it is not refused by itself.
- **The seal's lease is the claim's and is not renewed.** A final pass that begins after the claim has
  lapsed takes a seal that is lapsed from the start: the holder keeps working, and another erasure of the
  same subject may take the seal over, in which case the first ends superseded and is executed again.
- **The write path makes no more round trips to the store than it did.** There is no key cache above the
  key manager, so every encrypted field asks it for the subject's key. A first provisioning made two round
  trips before the seal and makes two now. Every later one made four and makes two, and writes nothing.
  Measured with an in-memory key backend against local containers on a shared machine, median of five
  rounds, with the spread of the rounds in brackets: PostgreSQL, existing key 669 before and 734 after per
  second (466-687, 390-752), first provisioning 1087 before and 646 after (581-1337, 380-762); SQL Server,
  existing key 563 before and 447 after (379-643, 357-723), first provisioning 100 before and 84 after
  (78-116, 60-101). The first provisioning of a subject is slower on both engines and the difference on
  PostgreSQL is outside the spread; the per-field case is within it.
- **How long a refusal lasts**, measured the same way as an upper bound that includes a few unsealed
  statements: with one key, the first pass 15 ms and the final pass 8 ms on PostgreSQL, 49 ms and 26 ms on
  SQL Server; with three keys, 37 ms and 9 ms, and 82 ms and 22 ms. A real key provider adds its own
  delete latency once per key to the first pass, and to the final pass only for keys written in between.

**Consumer obligations.**

- Catch `SubjectSealedForErasureException` where personal data is written, and retry or surface it.
- Register the erasure store itself as the mint ledger, the same object. With any other ledger the erasure
  does not seal, and start-up says so.
- A decorator around `IErasureStore` does not see the sealed staging and completion writes unless it also
  answers `GetService(typeof(IErasureSubjectSealStore))` with a decorated seal store.
- A custom erasure store that presents the seal runs the `SubjectSeal_*` conformance arms and overrides
  `PresentsSubjectSeal`.

**What this does NOT cover.**

- **Deletion is by handle, and a superseded erasure can make exactly one more delete per loss.** The key
  provider deletes whatever generation a handle holds when the call arrives. The erasure reads its seal
  again immediately before the escrow revocation and before each delete, which is a read followed by an act
  at another system: an erasure that loses its seal between that read and the call still makes that one
  call, then stops. The call removes the generation then at the handle, which may be one a later writer was
  told it may use, and no destruction record is written for that generation. One delete per loss of the
  seal, never more, and not closable from this side.
- **A handle with more than one resolvable version.** A key provider without an atomic create can leave two
  versions of one handle. The erasure stages one generation and the delete removes the handle whole, so a
  validated generation can lose its material with no destruction record.
- **Unbounded writers.** The completion guarantee is for finitely many writers. What bounds a real
  deployment is the refusal: no key can be provisioned while a pass is sealed.
- **The confirmation pass reports live material; it does not destroy it.** A request that waited for its
  provider's destruction window is completed under a seal, and each ledger handle is asked of the key
  provider first. A handle found live ends the request as `CompletedExceptConcurrentWrites`. A key provider
  that cannot report whether a key is destroyed ends it as `PartiallyCompleted`, saying so: "cannot say" is
  never read as "none live". A multi-region provider answers "not destroyed" for a region that cannot
  report, so such a handle counts as live. Arm, both engines:
  `NotCompleteAConfirmationOverAKeyWrittenWhileItWaited`.
- **A statement is atomic as the database makes it.** On PostgreSQL, and on SQL Server with read-committed
  snapshot isolation, a writer's statement reads the seal as of the statement's start. A writer validated
  by such a statement is validated as of that instant, before the seal it did not see, and the erasure that
  took that seal enumerates and destroys the writer's key like any other. An intent recorded by such a
  statement after the sealed enumeration is refused at validation, and it withholds the completion as
  `CompletedExceptConcurrentWrites` until the next erasure abandons it.
- **A key the key store created for a writer that was then refused** holds no data and may outlive the
  completion. It is destroyed by the next erasure of the subject, or used by the next writer.
- Legal holds, snapshots, retention and the confirm-after-purge window are other mechanisms with their own
  sections.

**Formal model.** `spec/tla/ErasureSubjectSeal.tla` models this mechanism at design time: one subject, two
handles, two writers, two erasers, and one refuted configuration per shortcut. It abstracts the key
provider's delete to a generation, the enumeration to one step, and has no clock; it is evidence about the
design, not about this code. Run `bash spec/tla/check-models.sh` and read what it prints.

### An erasure completion certificate — what it asserts, and what it does not

**Guarantee: AT MOST ONE certificate attesting COMPLETION is ever written per request, and no certificate
attests an erasure the controller cancelled. A COMPLETION certificate exists only for a request that
reached `Completed`, and `Completed` is reachable only when every one of the following held. Any one of
them unmet records an error, and the branch that issues a completion certificate is the only branch that
does not run while an error exists.**

> **Scoped to COMPLETION certificates, and the scope is load-bearing.** A request may legitimately carry
> **two** certificates: a partial one attesting the work that succeeded, and later a completion one. So
> *"at most one certificate per request"* is **false as a requirement** and must not be written here — it
> would forbid the partial path, which exists so a partial outcome is evidenced rather than merely logged.
> An earlier revision of this guarantee said exactly that and had to be corrected; the uniqueness claim
> belongs to the completion document alone.
>
> The clause was added at all because its absence let a defect ship: the guarantee previously stated only
> the CONDITIONS FOR ISSUING a certificate, which every issuance on the duplicate route satisfied
> individually — so the route violated the guarantee in substance while satisfying it by the letter, and
> **nothing falsifiable existed for a conformance arm to bind.** It is upheld by the finished-request guard
> described under *Releasing a hold* above.

> **The uniqueness clause was added after its absence let a defect ship, and the absence is the lesson.**
> This guarantee previously stated only the CONDITIONS FOR ISSUING a certificate, which every issuance in
> the duplicate-certificate route satisfied individually — so the route violated the guarantee in
> substance while satisfying it by the letter, and **nothing falsifiable existed for a conformance arm to
> bind.** A guarantee that enumerates preconditions and omits the cardinality is not a weaker guarantee;
> it is a different one, and it is silent about the case that matters. Uniqueness is upheld by terminality
> at the store's own guard — see *Releasing a hold* above for the route that bypassed it and the arm that
> now detects it.

> **Amended.** This previously read that *the* certificate-issuing branch is the only branch that does
> not run while an error exists. That is still true of a **completion** certificate and is no longer true
> of certificates generally: a request that reached `PartiallyCompleted` now also receives one, and it is
> issued from a branch where errors exist by definition. The two are different documents making different
> claims, and the sentence above was correct only while the second did not exist.

- A data-inventory discovery source is registered, or the host explicitly opted into
  `ErasureOptions.KeyShredOnlyErasure`. Coverage that was never looked for is not coverage.
- At least one data location is registered. An empty registry is an absence of evidence, so a certificate
  is not issued over one (`Erasure/ErasureService.cs:790`).
- Every registered data location was reported erased by a named contributor. A contributor that reports
  success without naming the table-and-field pairs it erased discharges nothing.
- No discovered location was left uncovered by a key destruction, by a contributor that NAMED its
  table-and-field pair, or by a declared store-kind exemption.
- The `[PersonalData]` annotation scan completed. A scan that could not run leaves the annotated set a
  lower bound, and an unknown category is indistinguishable from a covered one.
- Every key destruction the framework attempted was reported irrecoverable *now* by the key-management
  provider. A key merely scheduled for destruction is still recoverable and records an error.

**Guarantee: a request that reached `PartiallyCompleted` also receives a certificate, and that certificate
records what the erasure did NOT reach, distinctly from what it lawfully retained.**

An erasure that partly succeeded used to receive nothing: the call refused, and because the request is
terminal it could never be produced afterwards. What the consumer was left with is the status row's error
text — unsigned, unstructured, mutable, with no retention and no canonical form. Refusing the document
does not make the failure legible; it destroys the only durable signed record that the work which DID
happen happened.

The certificate for a partial carries a list of unreached locations, and each entry states four things:
the kind of store still holding the data, the mechanism by which the erasure did not reach it, an
**explicit** statement that no lawful basis is claimed for that retention, and the controller's remaining
obligation together with its operational cost. That list is a sibling of the Article 17(3) exemptions and
nothing appears in both — an exemption carries a legal basis, and presenting an unmet obligation as one
would turn a failure into a defensible retention.

Two properties of the surrounding behaviour are part of this guarantee, because without them it is
unsafe:

- **A partial certificate is the one written on the execution path, never a reconstruction.** The
  persisted status keeps counts and a single joined error string, so a certificate rebuilt later cannot
  name which store kind went unreached — it would attest an incomplete erasure while being silent about
  the incomplete part. Reconstruction of a partial is refused.
- **Failing to write the certificate cannot fail the erasure.** Writing it signs a payload and resolves a
  store, so it can throw; that throw is caught and the erasure still reports the keys it destroyed. An
  erasure that destroyed a key and then reported as never having happened would leave a consumer unable
  either to redo it — the key is gone and the request is terminal — or to prove it was done. The
  erasure's outcome is decided by what the erasure did, never by whether the document about it was
  written.

**Evidence.** `APartlySucceededErasureStillProducesEvidenceShould` — four arms: a certificate is produced
at all; it names the store not reached; it claims no lawful basis and the unreached store never appears
among the exemptions; and the keys destroyed are still reported when the certificate write throws. Each
is RED-detecting: removing the execution-path write reddens the first three, and removing the fail-open
catch reddens the fourth.

**Consumer obligation.** The remedy named on the certificate takes the affected read model offline for
its duration and must not be run against a live projection processor — a rebuild interrupted part-way
leaves the subject cleared from some rows and not others with no record of which.

**Known gap, and the rung.** This makes the EVIDENCE honest. It does not make the erasure reach further
than the table under the projection guarantee above states -- cleared for an aggregate-keyed read model,
named for the rest -- and it remains whole-aggregate. *(This sentence read "erasure still does not
propagate to projections", which was true when written and is now false for the cleared cases.)* This
seam's blast radius
is catastrophic and its rigor floor is R4. **The rungs are now PARTLY discharged, and the split matters
more than either half.**

For the ONE property *a request that has once been terminal is never re-offered* — which is what makes
the uniqueness clause above true — **R3 and R4 are MET.** R3 is an exhaustive enumeration of the one-step
transition relation driven through each real provider and compared against a single statement of the
rule, so a divergence between the three dialects cannot ship silently; it covers 80 cells and reports
the unreachable remainder rather than passing over them. R4 is a model check over SEQUENCES of status
writes with the durable instants as state, which is the rung that matters here because both defects this
seam had were sequence-shaped and no single step in either was illegal on its own. Read the model's own
`SCOPE:` statement before citing it: it models the status field, the two durable instants and the fence
exemption, and abstracts away tenancy, claim identity, expiry and the certificate payload.

For every OTHER condition in the list above — the discovery scan, the registry coverage, the contributor
reports, the annotation scan — **R3 and R4 remain UNVERIFIED.** Those arms are example-based and say
nothing about the state space. A reader who takes the paragraph above as discharging the whole seam has
over-read it: what is proved is that a finished erasure is never offered again, not that an erasure
reached everything it should have.

**Guarantee: `Verification.Verified` is `true` only when the framework itself established the destruction
the certificate attests — every identifier in `Verification.DeletedKeyIds` was reported irrecoverable by
the key-management provider. `false` means *not established*, for any reason.** It is not a claim that the
erasure failed: `false` is the ordinary value for an erasure discharged entirely by record deletion, where
the framework recorded what its contributors reported and verified nothing itself. `Verified` and
`Verification.Methods` are derived from one value in `PersistCompletionCertificateAsync`, so a certificate
reading `Verified = true, Methods = None` — verified by nothing — is inexpressible rather than unlikely.

**Guarantee: `VerificationResult.Verified` is `true` only when some configured verification method
actually substantiated THIS execution and nothing was recorded against it.** Formally,
`Verified ⟹ Methods ≠ None ∧ Failures = ∅`. `false` means *not established*, for any reason, and is
never a claim that the erasure itself failed. The seam is `ErasureVerificationService.cs:207`, where
both conjuncts are evaluated together, so a result reading `Verified = true, Methods = None` —
verified by nothing — is inexpressible rather than unlikely. The liveness half matters as much: an
erasure the framework DID substantiate still reports `true`, so "refuse everything" is not a
conforming implementation.

This is the same property the certificate producer above holds, stated for the other producer. The
two were previously enforced differently: the certificate derives both fields from one value, while
this verdict filtered its recorded failures by severity and waived anything below `Critical`. That
filter was correct for the set of failures that existed when it was written and did not change when a
lower-severity producer was added, so an erasure with no key deletions on record could report
`Verified = true` while carrying a failure whose own text said key destruction could not be verified.
Both producers now express the property directly.

**Evidence.** `NonVacuousErasureVerificationShould` carries three arms that RED-detect a violation:
one for a recorded failure being waived, one for a method that could not substantiate being reported
as used, and one for the configuration in which no method runs at all. The third is the arm that
distinguishes the predicate from the property — it stays red if only the severity half is corrected.

**Known gaps, by behaviour.**
- `VerificationSeverity.Error` has no producer, so the three-state severity enum does not currently
  discriminate at this seam. The verdict no longer depends on it.
- `Verified` is a `bool` over a three-valued question: it cannot distinguish *we looked and it failed*
  from *nobody looked*. `Methods` and `Failures` together carry that distinction, and a consumer that
  needs it must read them rather than the boolean.
- A verification method set of `None` is accepted by configuration validation. The verdict refuses
  rather than reporting success, so the outcome is honest, but the configuration is not rejected at
  startup.
- These arms are sampling-class and run against fakes; they bind the verdict algebra and say nothing
  about key-destruction semantics. **This seam's blast radius is catastrophic and its rigor floor is
  R4; R3 and R4 remain UNVERIFIED and the arms above discharge neither.**

**Guarantee: a completion is recorded only over a request that is still IN the run, so a legal hold or a
cancellation recorded while the contributors were working is never overwritten by a signed `Completed`.**
Holds are re-checked once, before a contributor pass that is long by design, so the window between that
check and the completion write is real. The store closes it rather than the service: `RecordCompletionAsync`
writes only where the status is one of the permitted source states, and refuses otherwise. The permitted
set is stated positively, so a status added to the enum later refuses rather than inheriting permission.
A refused completion attaches no certificate to the request, and a certificate is issued only for a
request that reached `Completed`.

**Guarantee: coverage is judged against the data locations REGISTERED with the data inventory, never
against the annotations on a type.** `[PersonalData]` classifies a property; it does not say which table
and field hold it, so it cannot become a data location. It drives a separate arm — an annotated category
the inventory never located blocks completion — and registration remains an explicit act
(`IDataInventoryService.RegisterDataLocationAsync`). The obligation set is the whole tenant registry, read
once per erasure (`Erasure/DataInventoryService.cs:101`), never a subject-scoped slice.

**Guarantee: an erasure never reaches `Completed` while a registered read model is known to still hold
the subject.** What erasure DOES reach is narrower than "the event store" and wider than "nothing":

| Projection | Does erasure reach it? |
|---|---|
| `Ephemeral` | Not applicable — it persists nothing and is replayed on demand, so a tombstoned stream already yields a clean result. |
| `Async` or `Inline`, whole-subject scope | **Cleared, per aggregate**, by the event-store contributor as part of the erasure. |
| `TransactionalInline` | **Never.** The projection builder grants a clear delegate only to `Async` and `Inline`, so this mode always carries none. |
| Any mode, under a SELECTIVE scope | **Not reachable.** A selective request is refused at submission (see *Only the whole-subject scope is accepted*). One filed by an earlier release and recovered mid-run is finished as the whole-subject erasure it started as, and this row applies to it: it is not cleared. |

Everything in the "never" and "not cleared" rows is NAMED in the erasure result, and a named projection
is an error, and `Completed` requires zero errors. **So the gap is real and it is never reported as
success — which is the property this guarantee actually holds.**

> **⚠ CORRECTED. This passage read:** *"a host with registered projections cannot reach `Completed`,
> because the framework cannot erase a read model and will not report that it did. Erasure tombstones
> event rows in place and notifies nothing, so a projection that already folded a subject's events keeps
> them."* **Both halves are now false.** Erasure clears aggregate-keyed projections, and a host whose
> projections are all of that shape CAN reach `Completed`. The superseded wording was true of every
> projection when it was written, and the contributor that reports the residue had already corrected the
> same sentence in its own source file — this document kept the old one. **Its direction mattered: a
> consumer reading it would hand-roll clearing the framework already performs, and would not learn that
> `TransactionalInline` is the one mode never reached.**

**AND CRYPTO-SHREDDING DOES NOT REACH READ MODELS AT ALL — do not design against the assumption that it
does.** Destroying a data subject's crypto-shred key does NOT render that subject's projection rows
unreadable. The projection encryption decorator resolves key material through the provider registry
scoped by TENANT; the shred key handle is scoped by SUBJECT; the two never meet, and the decorator takes
no subject-scoped dependency at all. A tenant key is shared with other subjects and erasure must not
destroy it, so there is no key whose destruction makes one subject's projection row unreadable while the
others stay readable. Projection erasure is therefore CLEARING plus NAMING, as tabled above — never
shredding. Subject-scoped projection field encryption is a capability this framework does not have.

The mechanism reuses the fail-closed path rather than adding one: an erasure contributor covering NO
store kind reports failure whenever persisted projections are registered, a contributor failure is an
error, and `Completed` requires zero errors. It stands down in the three cases where reporting a gap
would be false — no projections registered; only EPHEMERAL projections, which are computed on demand and
persist nothing, so a tombstoned stream already yields a clean result; and a consumer who has registered
their own contributor declaring `DataStoreKind.Projection`, who has taken the responsibility on.

**Why this needed saying at all, and it is the coverage guarantee above seen from its blind side.**
Coverage is judged against locations the CONSUMER registered. Nothing registers a projection store as a
location, and nothing can — the framework cannot enumerate a consumer's read models. So the coverage gate
had nothing to fail on, and a certificate over untouched read models was not merely possible, it was the
default. **A gate that is conservative over the inventory it is given is not conservative about an
omission from that inventory.**

**Consumer obligation — narrowed, because the framework now does part of this.** Clearing the rows in
the "never" and "not cleared" rows above is yours to drive; the `Async`/`Inline` whole-subject case is
not. For a projection keyed per aggregate that erasure did not reach — a selective scope, or a
`TransactionalInline` registration — `IProjectionRecovery.ReapplyAsync` for the subject's aggregate
rewrites that row from the tombstoned stream; for rows the subject shares with others, rebuild the
projection. *(The previous wording ended "Neither is reached by the erasure path", which is no longer
true of the first case.)*

**The remedy has THREE cases and only two of them have a call.** The event-sourcing guarantee document
carries the mechanism and the arms; this is the summary a compliance reader needs:

| what needs clearing | the remedy |
|---|---|
| the subject's OWN row, on a projection keyed per aggregate (the default) | `IProjectionRecovery.ReapplyAsync` for that aggregate |
| the subject's contributions to rows SHARED with other subjects (a `KeyedBy` projection, a singleton) | a full rebuild |
| the subject's own row on a `KeyedBy` projection | **no supported call** — recovery REFUSES rather than guessing |

> **⚠ CORRECTED. A caveat stood here claiming the per-aggregate remedy strands the row, and it is FALSE
> at HEAD.** The superseded wording: *"For a FULLY erased aggregate the replay yields no position … the
> write falls to the unconditional surface and leaves the row with no established position … the next
> batch finds a row with no position to advance from and is REFUSED, so the projection stops advancing
> until it is rebuilt. Use the call for erasure, then rebuild that projection."* Recovery now reads the
> row's position BEFORE the replay and chooses: it ADVANCES when the replay folded events the row had
> not seen, and otherwise RE-FOLDS at the position the row already holds — which is exactly the
> fully-erased branch, because an erased aggregate's empty state IS the true fold for any prefix. The
> position is preserved, nothing is stranded, and no rebuild follows. Two service-level arms and six
> store-level conformance arms across eight providers bind it.
>
> **The direction this was wrong in is the expensive one:** it told a compliance reader to rebuild a
> projection after every per-aggregate erasure remedy — work the framework does not need — and its own
> closing sentence pointed at the document that already contradicted it.

**Guarantee: an EMPTY registry and an UNREADABLE registry are different facts and are answered
differently, because only one of them is a misconfiguration.** An empty registry does not fail host start —
a clean install is empty by definition, and refusing to boot would deadlock the host that must start in
order to register — it is logged at startup and refuses certificate *issuance*. A registry that cannot be
read fails host start (`Erasure/DependencyInjection/ErasureDiscoverySourceValidator.cs:128`) and, if it
becomes unreadable later, surfaces the read failure at execution rather than reporting that nothing is
registered.
### Erasure certificate integrity — what a signature on a certificate proves

**Guarantee: a certificate's signature covers every claim the certificate makes, not a selection of them.
Two certificates that disagree about anything — what was destroyed, whether anything was verified, which
exemptions were claimed and on what legal basis, when the document was generated, which format version it
declares — cannot share a signature. Verification either establishes that the payload presented is
byte-for-byte the payload that was signed, or it establishes nothing; there is no third answer and no
tolerant mode.**

**What it does NOT guarantee.** That the claims were true when they were made. A certificate can be
faithfully signed and still attest to a verification nobody performed. Integrity and truthfulness are
different properties, and a signature can only carry the first. The section above records separately what
a generated attestation may be read to assert.

**How it is achieved.** The claims live on `ErasureCertificatePayload`, a type with no signature member;
`ErasureCertificate` is the envelope carrying that payload plus the tag. The signed input is a canonical
serialization of the payload *whole* — `ErasureCertificateCanonicalizer`, over a source-generated context
whose every byte-affecting option is pinned rather than inherited. Nothing enumerates fields, so a claim
added to the payload is covered because there is nowhere else for a claim to live. The format version sits
*inside* the payload and is therefore signed: a version marker beside the signature would let whoever holds
the document choose which scheme a verifier applies to it, which is a downgrade oracle. The tag itself
carries its scheme (`v2:{mac}`), so a verifier selects a canonical form without first parsing a payload it
has not authenticated, and refuses any scheme it does not implement rather than falling back to an older
one. `ErasureCertificateVerifier.Verify` recomputes over the same canonical form and compares with
`CryptographicOperations.FixedTimeEquals`. Issuing a certificate with no signing key configured is refused:
an unkeyed hash is recomputable by anyone and is not a signature.

**Storage is part of the guarantee, and it is where it was previously lost.** Signing the payload whole
makes a demand of a store that did not exist while the signature covered three identity fields: a stored
certificate must come back byte-for-byte, or its tag can never be recomputed. Reconstructing the document
from a column per claim does not satisfy that, because a column has a type and a type may be unable to
hold the value it is given — measured on Postgres, `TIMESTAMPTZ` keeps microseconds where a .NET
`DateTimeOffset` carries hundreds of nanoseconds, so three of a certificate's instants came back rounded
and the document no longer matched its own signature. The Postgres store therefore persists the canonical
form verbatim and restores it whole; its remaining columns are indexes for querying and nothing reads them
back into the document. The SQL Server store's `DATETIMEOFFSET` is lossless for this type and it continues
to project into columns; the conformance arm below is what establishes that, for each store, against a
real engine rather than by argument.

**Why a false "altered" would be worse than no verifier.** On a compliance record, a report that the
document was interfered with is a finding a consumer may be obliged to escalate or investigate. A verifier
shipped against a store that cannot round-trip a payload would produce that report on correct data — and
the honest reading is not that the alarm is false but that *we* are the party altering the document. That
is why the tolerance a team reaches for first is refused: a verifier lenient about the fields we know we
drop is a verifier that certifies our own alteration.

### SOC 2 attestation — what a generated report may be read to assert

**Guarantee: a generated report attests only to criteria that a registered validator actually assessed.
Every other criterion is reported as not assessed, is excluded from the compliance percentage — from the
numerator and the denominator both — and does not move the auditor opinion.**

This section previously read `UNVERIFIED` in its stronger sense: the behaviour had been *measured to
contradict* the target. That measurement is no longer current. The value set can now hold the fact, the
aggregation honours it, and two arms bind the one-token mutant that would undo it.

**How it is achieved.** `CriterionOutcome` carries three states — `NotAssessed`, `Met`, `NotMet` — and
`ControlSection.Outcome` is typed by it (`Soc2Report.cs`), replacing a `bool` in which "nobody assessed
this" and "we assessed it and it failed" were the same value. `Soc2ReportGenerator` derives the state from
whether any validation result exists at all, rather than from whether the results were favourable; the
compliance percentage is computed over assessed sections only; the exception loop takes `NotMet` sections
and skips both `NoExceptions` and `NotTested`, so a criterion nobody examined raises no finding against
the consumer; and an unassessed criterion instead receives an entry whose text attributes the gap to this
framework's coverage rather than to the consumer's controls. Where nothing at all was assessed the report
is `Unknown`, not `NonCompliant` — the latter reached an adverse opinion for a host that had simply
registered no validators.

**The enforcing arms, and the one-token mutant they bind.** The violating mutant named below was applied
and measured, not predicted: collapsing the three-state derivation back to `validationResults.Count > 0
&& …` — which maps the not-assessed state onto the failing one — turns
`Soc2ReportGeneratorShould.Report_an_unassessed_criterion_as_NotAssessed_rather_than_NotMet` and
`Soc2ReportGeneratorDepthShould.Section_is_not_assessed_rather_than_not_met_when_no_validator_is_registered`
RED, and only those. Both directions of the biconditional are covered: a criterion with no registered
validator is reported not-assessed, and a criterion whose validator ran and failed is still reported
not-met.

**Consumer obligations.** Validators are opt-in. A report generated with none registered for a criterion
is not a deficient report — it is a report that says, in the document handed to an assessor, that this
framework did not assess that criterion. Substantiating it is the consumer's to arrange. Because that
state is legitimate, it is never a startup failure: a host whose enabled categories include one that no
registered validator can assess starts normally and logs a warning naming the category and the
registration that would cover it. The signal reaches the person who wrote the configuration, and the
report remains the contract.

**Closed gap, recorded because this section previously bounded the guarantee on it.** This paragraph
used to read that one layer below the criterion layer a control validator reported effectiveness as a
`bool`, so a validator whose own check could not run — it threw, or had nothing in scope — had no way to
say so and had to spell the outcome as either effective or deficient. That is no longer true, and the exit
condition stated here at the time — *until that type carries the third state too* — has been met.

**Guarantee: a control validator reports a verdict only about a control it actually examined. A control
outside its declared `SupportedControls` is reported as not verified — never as deficient, which would
reach an assessor as a finding against the consumer that this framework never made.**

**How it is achieved.** `ControlOutcome` carries three states — `Deficient`, `NotVerified`, `Effective` —
ordered so a proven deficiency can never rank above a control nobody examined, because a finding is
knowledge and an absence of examination is not. Each shipped validator's unknown-control branch passes the
unverified band explicitly rather than relying on the default score, which was zero and therefore mapped to
the worst available verdict: omitting one optional argument used to state *examined, mechanism absent,
failing* about work that never happened.

**What binds it.** `EveryControlValidatorReportsNotVerifiedForAnUnsupportedControlShould` asserts the
property over every shipped validator, one case each, and guards its own premise by first asserting the
validator does not declare the probe identifier — so a case cannot silently stop being about an unsupported
control. `ControlValidatorConformanceKitLivenessShould` proves the shipped conformance kit's own arm can
REJECT a validator answering `Deficient` or `Effective` and ACCEPTS one answering `NotVerified`; restoring
the pre-fix predicate reddens the deficient case and no other.

**Closed gap, recorded because this section previously bounded the guarantee on it.** The guarantee now
covers both operations. `RunTestAsync` was bound only against fabricating a *pass* — its conformance arm
rejected `NoExceptions` for an unsupported control and permitted every other outcome, so a validator could
report a control it never examined as tested-and-failed: the same unearned accusation in the sampling
operation's vocabulary, reaching the generated report through the same path. That arm now requires
`NotTested`, matching its `ValidateAsync` sibling's single-value shape rather than excluding one value and
permitting the rest — which matters because the accusation is reachable through more than one member of
`TestOutcome`, so a blocklist would have left it expressible.

**The enforcing arms.** `ControlValidatorConformanceKitLivenessShould` proves the tightened arm REJECTS a
validator answering `ControlFailure` (nothing examined, exceptions asserted) and one answering
`SignificantExceptions`, and ACCEPTS one answering `NotTested`. Restoring the pre-fix predicate reddens
exactly those two cases and no others. The framework's own base is already conforming:
`BaseControlValidator.RunTestAsync` returns `NotTested` unconditionally, because the control verdict
travels on `ControlSection.ValidationResults` and this field is therefore free to report only what the
*test* did.

### An erasure whose key the provider has only scheduled is never Completed, and is confirmed per generation

**SAFETY: a request is `Completed`, and has a completion certificate, only once every key it destroys has
been confirmed irrecoverable by the key-management provider.** A key the provider has scheduled for
destruction is still recoverable (AWS KMS `CancelKeyDeletion`, Azure Key Vault recover), and the execution
step registers it as an error (`ErasureService.ExecuteKeyDeletionsAsync`, the `ScheduledIrreversible` case),
so `Completed` is unreachable at execution while one exists.

**LIVENESS: a request whose only outstanding work is a scheduled key is `AwaitingKeyDestruction`, not
`PartiallyCompleted`, and reaches `Completed` on the first completion pass after the provider destroys the
key.** `ErasureService.ExecuteAsync` enters that state only when every error is a scheduled key; any other
error keeps the existing `PartiallyCompleted` / `Failed` outcome. `IErasureCompletionProcessor`
(`ErasureCompletionProcessor`) lists every waiting request and calls `ErasureService.ConfirmKeyDestructionAsync`,
which settles each key handle execution recorded as awaiting the provider (`ConfirmHandleAsync`) and completes
and certifies the request, through the same certificate path an immediate erasure uses, only when every
recorded handle is destroyed or was absent and no legal hold is in force. It never deletes, schedules or
re-executes. The optional scheduler calls the processor each cycle; a host with no background service calls
it itself. **Liveness is conditional on something calling it** and on an `IErasureVerificationService`
being registered; without one, waiting requests are logged and stay waiting.

**THE CONFIRMATION IS SCOPED TO THE GENERATION THAT WAS STAGED, so a re-provisioned handle no longer holds
a request for ever.** A handle is a name. If an ordinary write creates new material under it after this
request's material was destroyed, a question about the HANDLE is answered about the new material for ever.
The confirmation therefore asks about the generations this data subject's erasures staged for the handle:

- **The provider states the handle holds no recoverable copy** (`IKeyDestructionStatusProvider`): every
  generation that was ever at it is gone, each staged generation is recorded, and the handle is `Destroyed`.
- **The handle holds something, and the provider answers per generation**
  (`IKeyGenerationDestructionStatusProvider`): each staged generation it states irrecoverable is recorded,
  and the handle is `Destroyed` once all are. A staged generation it states still recoverable keeps the
  request waiting. The new material at the handle is never recorded.
- **The handle holds live material of a generation nobody staged, and the provider cannot answer per
  generation:** the handle is recorded `CannotBeConfirmed`, naming why, and the request stops waiting on it.
  The staged generation is NOT recorded as destroyed: the provider has not said so, and on a provider whose
  names can be re-pointed while the old material is still recoverable it would not be true.

**SAFETY: a destruction-ledger row is written only on a provider statement that the generation is
irrecoverable.** **LIVENESS: a request awaiting key destruction whose staged material is gone leaves that
state on the next confirmation pass**, as `Completed` when every handle is destroyed or was absent, or as
`PartiallyCompleted` naming each handle that cannot be confirmed. It is not revisited after that.

**Which providers answer per generation.** The in-memory provider does. The HashiCorp Vault, Azure Key
Vault, AWS KMS and multi-region providers do not implement `IKeyGenerationDestructionStatusProvider`, so on
those a handle re-provisioned between the scheduled destruction and its confirmation ends
`CannotBeConfirmed` and the request `PartiallyCompleted`. That is a named, terminal state and not a wait,
and it is a gap: on a provider that reserves a name for the whole recovery window the earlier generation is
in fact gone by then.

**Evidence, against real PostgreSQL and SQL Server:**
`CompleteAReprovisionedHandleWhenTheProviderAnswersPerGeneration` (completes, records the staged generation
and not the new one), `NotConfirmAReprovisionedHandleWhileItsStagedGenerationIsRecoverable` (the name is
re-used while the staged generation can still be recovered, and nothing is recorded until it cannot),
`EndAReprovisionedHandleNamedWhenTheProviderCannotAnswerPerGeneration`, and
`CompleteAScheduledDestructionOnceTheBackendConfirmsIt` as the liveness twin with no re-provisioning.

*Superseded wording, quoted so a reader who absorbed it recognises it: "THE THIRD CONDITION, and a waiting
request CAN be stuck when it does not hold: no write may re-provision the handle between destruction and
confirmation ... Until the confirmation contract is generation-scoped, treat a request that stays in
`AwaitingKeyDestruction` across several completion passes as a candidate for this case." The confirmation is
generation-scoped now. A request that stays waiting across passes is waiting on material the provider still
reports recoverable.*

**The provider is the authority on destruction; the reported instant is not.** The time the provider gave
when it scheduled the key is written to the request's message for operators and is never read by
confirmation. `VerifyKeyDeletionAsync` confirms a key only through the provider's
`IKeyDestructionStatusProvider`, and a provider that does not implement it is never confirmed: the request
stays `AwaitingKeyDestruction`, and a Warning names the provider at startup and again on first use. There is
no fallback to the key lookup, because a lookup that reports a recoverable key as absent cannot confirm
anything. Azure Key Vault is such a lookup: a soft-deleted key answers 404. Every shipped provider implements
the capability: in-memory and Vault Transit have no recovery window, so a key they do not hold is destroyed. The
Key Vault provider answers from its deleted-keys collection, read on both sides of the live read so a
recovery between reads cannot make a key look destroyed. The AWS KMS provider answers from every alias of the
key, the per-version aliases included, because rotation leaves each superseded CMK enabled; and its deletion
schedules every version, not only the current one. The multi-region provider answers "destroyed" only when
every region does.

**One certificate per request, even with several confirmers.** A certificate issued at confirmation has an id
derived from the request id (`ScheduledKeyDestructions.ConfirmationCertificateId`), so the certificate insert
gives DEDUP: a second confirmer's insert is refused as a duplicate and it adopts the existing certificate. The
scheduler never resets a request to `Scheduled` when it is `InProgress`, `AwaitingKeyDestruction`, `Completed`
or `Cancelled`, because it cannot tell its own failure from another instance's ownership.

**Guarantee: a certificate exists only for an outcome the run's own claim recorded.** On every path that
issues one (full completion on execution and on confirmation, partial completion, and completion except for
concurrent writes) the fenced status write comes FIRST, and the certificate is written only after that write
reports `Applied`. A run superseded before its outcome is recorded writes no certificate, so
`IErasureCertificateStore.GetCertificateAsync` cannot hand out a signed certificate for a request another
instance still holds. If the certificate write fails after the outcome is recorded, the outcome stands and the
failure is logged (`ErasureCompletionCertificateNotWritten` on the full paths, which `GenerateCertificateAsync`
can reproduce under the recorded id; the partial-certificate log on the other two, whose returned error names
it). **Evidence:** `ASupersededRunLeavesNoCompletionCertificateShould` (full and partial paths) and
`ACertificateAssertsOnlyWhatTheErasureEstablishedShould.Leave_no_certificate_when_superseded_before_recording_a_concurrent_write_outcome`.

*Superseded wording, quoted so a reader who absorbed it recognises it: "the certificate insert **is the
claim**". It is not, and the distinction became load-bearing when custody acquired columns of its own. The
derived id DEDUPLICATES; the claim EXCLUDES. Both are kept and they do different jobs.*

### Every key handle an erasure enumerates ends with a recorded outcome

**Guarantee: a request is `Completed` only when every key handle it enumerated is recorded as `Destroyed`
or `Absent` on the request's own record (`ErasureStatus.HandleOutcomes`). The erasure service enforces
this; a store records what it is given.** The destruction
loop writes an outcome for each handle it settles (`IErasureStore.RecordHandleOutcomeAsync`): `Destroyed`,
`Absent` when the provider holds nothing live or recoverable there and no erasure of the subject staged a
generation for it, `AwaitingProviderDestruction` when the provider scheduled it, `CannotBeConfirmed`
with the reason, or `DestructionCancelled` (below). A handle that ends an execution with no outcome and no error of its own adds an error, so
the request does not complete over it.

**What this closed.** A handle already deleted-but-recoverable when an erasure reached it was invisible to
the key lookup, so no generation was read and nothing was staged, and one of two things followed.

- *The provider scheduled it.* Once purged there was nothing a destruction record could be written under.
  Another handle's staged intent satisfied the completion test, which asked only whether the request had
  recorded anything at all, and the request completed with nothing on file for the first handle: every read
  of data under it failed from then on, behind a certificate. Such a handle is now recorded
  `CannotBeConfirmed` at execution, the other handles are still confirmed and recorded, and the request ends
  `PartiallyCompleted` naming it.
- *The provider answered not-found to the delete while still reporting a recoverable copy.* Both answers
  read as absence, no error was raised, and the erasure completed over recoverable material. That is now an
  error and the request does not complete.

**Staged intents are visible across the requests of one data subject**
(`IErasureStore.GetStagedKeyGenerationsAsync`). A handle one request scheduled for destruction reads as
holding nothing when the next request of the same subject reaches it; that request now reads the earlier
request's intent, records the destruction once the provider confirms it, and completes. Recording clears the
intent for every request of the subject. A request of a different subject does not see it.

**The confirmation pass reads these outcomes instead of re-deriving a handle list.** It used to examine the
subject's own handle plus whatever the inventory names, which omitted every handle that came from the mint
ledger: a request whose scheduled keys were all of that kind was refused completion on every pass, and their
generations were never recorded.

**Evidence, against real PostgreSQL and SQL Server:**
`NotReachACleanCompletionOverAnUnstagedRecoverableHandle`, `NotCompleteOverARecoverableHandleReportedNotFound`,
`LetALaterRequestSeeTheGenerationAnEarlierRequestStaged`, and
`NotBlockCompletionOnAHandleThatNeverHeldMaterial` as the liveness twin, which also requires the `Absent`
outcome to be on the record. At the store: `ErasureStoreConformanceTestKit.GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject`.

### An erasure is never executed inside its grace period

**Guarantee: no key is destroyed for a request whose `ScheduledExecutionAt` is later than the store's
clock.** The grace period is the window in which a data subject or controller can still cancel, and a
cancellation succeeds only while the request is `Scheduled`. So the execution claim is the enforcement
point: `ClaimForExecutionAsync` from `Scheduled` grants custody only when `ScheduledExecutionAt <= now`,
and otherwise answers `ErasureClaimOutcome.NotDue`, leaves the request `Scheduled`, and mints no identity.
`ErasureService.ExecuteAsync` maps that to a refusal that destroys nothing. This holds for every caller of
`IErasureExecutor` — the background scheduler, a serverless trigger, or an operator endpoint.

**How:** the claim predicate in `SqlServerErasureStore.ClaimForExecutionAsync`,
`PostgresErasureStore.ClaimForExecutionAsync` and `InMemoryErasureStore.ClaimForExecutionAsync`. The
instant compared against is the store's injected `TimeProvider` — the same source `ErasureService` used to
compute `ScheduledExecutionAt` and the scheduler's due query reads. Across machines that source is each
process's own clock, so **the grace period is honoured to within the clock skew between the instance that
filed the request and the instance that claims it**; with a grace period measured in hours or days and
NTP-synchronised hosts the shortening is seconds, and a refusal is never permanent because the claimer's
clock keeps advancing. A request with no recorded execution time is not due. Claim lapses are still decided
by the database clock, which answers a different question (who holds custody).

**Evidence:** `ErasureStoreConformanceTestKit.ClaimForExecutionAsync_InsideTheGracePeriod_ShouldBeRefusedAsNotDue`
(safety: a request scheduled seven days out is refused and stays `Scheduled`; liveness: a due request is
granted), run against the in-memory store and the real SQL Server and PostgreSQL engines; and
`AnErasureInsideItsGracePeriodIsNotExecutedShould` (no key deletion is attempted and a later cancellation
succeeds).

**Consumer obligation:** a host that wants immediate execution sets `ErasureOptions.MinimumGracePeriod` and
the request's `GracePeriodOverride` (or `DefaultGracePeriod`) to zero; that is the only way to waive the
window, and it is attributable to the configuration and the request.

### Only the whole-subject scope is accepted, because it is the only one execution performs

**Guarantee: a request whose `Scope` is not `ErasureScope.User` destroys nothing.** Execution destroys the
subject-wide key and tombstones whole aggregates, so it cannot honour `Selective` (fewer categories) or
`Tenant` (a different subject). `RequestErasureAsync` refuses both with `ErasureOperationException` and
files nothing. A request of either scope already on file is ended `Failed`, with the reason, right after
the claim and before any key is enumerated — unless it is being recovered from a lapsed in-progress claim,
in which case an earlier run may already have destroyed keys and it is finished rather than recorded as if
nothing had been erased. **How:** `ErasureService.ValidateRequest` and the scope check after
`ClaimForExecutionAsync` in `ErasureService.ExecuteAsync`. **Evidence:** `AnErasureScopeThatIsNotExecutedIsRefusedShould`.

### Discovered locations reach destruction and verification

**Guarantee: a location recorded with `IDataInventoryStore.RecordDiscoveredLocationAsync` under the
subject's raw identifier is in the execution set, and its key is destroyed.** Execution holds only the
subject's hash, so it discovers with `DataSubjectIdType.Hash`, and `DataInventoryService.DiscoverAsync`
reads that through `IDataInventoryQueryStore.GetDiscoveredLocationsByHashAsync`, which compares the hash
as-is (the SQL Server, PostgreSQL and in-memory stores all implement it). **Evidence:**
`DataInventoryStoreConformanceTestKit.GetDiscoveredLocationsByHashAsync_ShouldFindLocationsRecordedUnderTheRawId`
on all three stores (the real engines included) and `ADiscoveredLocationIsReachedByTheSubjectHashShould`.

**Guarantee: `VerificationMethod.DecryptionFailure` fails while any discovered location's key is live.** It
reads the inventory by hash and requires every discovered key to be confirmed destroyed by the provider,
except a key the certificate names as a declared retention (`ErasureException.RetainedKeyHandle`).
**Evidence:** `DecryptionFailureVerificationCannotPassOverALiveKeyShould`.

### What an erasure does to an event-sourced aggregate's snapshots

**Guarantee: the event-store contributor deletes each mapped aggregate's snapshot before it tombstones the
aggregate's events, from the store and under the tenant key the snapshot was written with.** After a
completed erasure a read of the snapshot store's raw contents finds no payload-bearing snapshot for the
erased aggregate; another subject's, and another tenant's, is untouched. The mechanism and its two
preconditions are stated in the event sourcing guarantee document. **Evidence:**
`{Provider}SnapshotErasureAtRestShould` on a real engine for each of the ten shipped snapshot stores, and
`ConsumerPlainSnapshotStoreErasureAtRestShould` for a store a host registered itself.

**Guarantee: where a snapshot may exist that the contributor has no store to delete from, the aggregate
fails and the request does not complete.** A host that writes snapshots through a snapshot manager of its
own and registers no `ISnapshotStore` gets a named failure for each such aggregate and no tombstone.
**Evidence:** `ErasureWithSnapshotsItCannotAddressShould`.

**This is a delete, not a key destruction.** Snapshot payloads are not encrypted per data subject in any
shipped configuration, so destroying the subject's key leaves a snapshot readable. Completion of the
event-store contributor is what removes it.

### Cascade erasure files what the caller declared

**Guarantee: a related subject is filed only under the legal basis the caller declared for it.**
`CascadeErasureOptions.RelatedSubjectLegalBasis` has no default; a cascade that reaches a related subject
without it files nothing and reports failure. Identifier type, tenant and requester come from the options,
identifiers are compared ordinally (the data-subject hasher is case-sensitive, so `Bob` and `bob` are two
subjects), and a caller's cancellation propagates. **Evidence:** `CascadeErasureFilesWhatTheCallerDeclaredShould`.

### The durable stores read the same clock the service schedules with

**Guarantee: whether a request is due, and every instant a store stamps, comes from the registered
`TimeProvider`.** The SQL Server and PostgreSQL erasure and legal-hold stores take it through their
registration; claim lapses alone are still decided by the database clock. **Evidence:**
`SqlServerErasureStoreDecidesDueOnTheInjectedClockShould` and `PostgresErasureStoreDecidesDueOnTheInjectedClockShould`
(a request seven days out is not offered on a clock at "now" and is offered and granted on one ten days ahead).

## Custody: who holds an erasure, and what a superseded holder may still write

**Guarantee: an erasure request records WHO holds it and UNTIL WHEN, and a write that advances the
attestation is applied only for the holder of the claim the request currently carries.** A caller whose
claim has been superseded is told so and writes nothing. Custody lives in two columns of its own
(`claim_identity`, `claim_expires_at`), paired all-null-or-all-non-null by a check constraint, and is
taken through exactly one member — `IErasureStore.ClaimForExecutionAsync`. Writing the claimed status
through the general status member is refused outright, so custody cannot be granted to a caller that has
no identity to be given.

**What this replaced, stated because the shape is the lesson.** The claim was already atomic: one
conditional UPDATE, exactly one caller of N. What it did not carry was an owner or a deadline, so an
execution interrupted by a host shutdown stayed in-progress forever — every query that looks for work
correctly excluded it, nothing threw, nothing logged, and the subject's data was not erased. The status
column was being asked to carry two independent facts, OUTCOME and CUSTODY, and no new status value was
added: custody moved to its own axis instead, which is why a recovered request stays in the claimed
status, carrying no live claim, and is re-offered by the lapse predicate rather than reset.

**A LAPSE DOES NOT REVOKE; A RE-CLAIM REVOKES.** Nothing tells a holder its lease elapsed, and nothing
needs to. A holder whose run outlasted its own lease but whom nobody superseded still holds the identity
the row carries, and its attestation writes still apply — otherwise an executor that had already
destroyed a subject's keys could be refused its own completion, leaving the erasure performed and no
certificate able to attest it. The expiry is therefore consulted in the CLAIM's predicate and in the
recovery path, and never in a fenced write, which compares the identity and only the identity.

**The expiry is written and compared BY THE STORE.** The SQL providers use the database's own clock inside
the claiming statement; the in-memory store takes a `TimeProvider`. A caller-computed instant would make a
lapse a comparison between two machines' clocks, which is the one comparison that may never decide
anything: a fast clock hands its holder a claim that has already expired, and a slow one holds a claim
nobody else can take.

**THE FENCE NOW STOPS A SUPERSEDED EXECUTOR BEFORE ITS NEXT KEY, and what it cannot stop is stated.**
Three writes an executor makes around each key present its claim identity and answer
`ErasureJournalWriteOutcome.ClaimLost` once the request no longer carries it: the staged intent
(`StageKeyDestructionAsync`), the destruction record (`RecordKeyDestroyedAsync`) and the per-handle outcome
(`RecordHandleOutcomeAsync`). The staged intent and the outcome are written only for the holder. The
destruction record is the exception, below. A request that does not exist is a `KeyNotFoundException` from
all three, never a returned value, and the service treats any answer other than `Applied` and `ClaimLost` as
a fault rather than as a takeover.

- **The staged intent comes BEFORE the key provider is called**, so an executor whose claim a successor has
  taken is refused before it destroys anything. Until this was fenced, an executor paused past its lease
  resumed, staged and destroyed whatever its next handle held by then, which could be material written
  after its successor had completed and certified the request.
- **A refused write ends the run as `ErasureExecutionOutcome.Superseded`.** Nothing further is sent to the
  key provider and nothing is written to the request: no status, no terminal failure, no certificate. The
  scheduler spends no fault budget on it.
- **RESIDUE, and it is one call: a claim lost after a key was staged and before its destruction still lets
  that destruction through.** The staged intent and the destruction are two steps, the key provider takes no
  token from this framework, and no check sits between them. The record of that destruction is answered
  `ClaimLost`, which stops the run, and the outcome names the key.
- **THE DESTRUCTION RECORD IS WRITTEN FOR A STAGED INTENT WHOEVER HOLDS THE CLAIM.** The statement writes the
  ledger row when the request carries the caller's claim OR when this request's own staged intent for that
  (handle, generation) exists, and answers `ClaimLost` whenever the claim does not match. An executor that
  staged a generation, was told by the key provider that it is destroyed and then lost its claim is the only
  holder of that answer; with a provider that cannot report destruction status afterwards, a refused record
  was a destruction no pass could ever put on the ledger and a request that could never complete. An intent
  is removed only after its ledger row exists.
- **WHAT THE EXECUTOR OWES FOR THAT: it records only what it read before its call to the key provider.** The
  staged set for a handle is read once per key, before the delete, and never again in that iteration
  (`ExecuteKeyDeletionsAsync`). The generation this pass staged is recorded first; any other generation in
  that set is recorded only on the provider's own statement that the handle holds no recoverable copy. A
  generation another instance stages afterwards, under the same request, is not in the set. At the
  not-found door and at the confirmation pass the set is likewise read BEFORE the provider's statement about
  the handle is asked for, so that statement covers every generation in it.
- **The rows stay shared across claims on purpose.** A later claim on the request, and any other request of
  the same data subject in the same tenant, reads a staged intent. The ledger is keyed on (handle,
  generation), so two claims recording one pair produce a single row. That is how a retried erasure attests
  what an earlier pass achieved.

*Superseded wording, quoted so a reader who acted on it recognises it: "THE FENCE PROTECTS THE ATTESTATION,
NOT THE DESTRUCTION ... `RecordKeyDestroyedAsync` and `StageKeyDestructionAsync` record a physical act that
has ALREADY happened. Refusing a superseded writer there would destroy the only evidence that material is
gone." And, after that: "the record of that destruction is then refused ... the refusal leaves the staged
intent in place, and the holder of the request records the destruction from it once the provider confirms
the material is gone." The second holds only for a key provider that can be asked afterwards.*

**Evidence, against real PostgreSQL and SQL Server:** `DestroyNothingOnceItsClaimWasTakenOver` has a successor
claim the request during the first key's generation read and requires that no key was sent for destruction,
nothing was staged and the outcome is `Superseded`. `LetOneBackendCallThroughAfterALostClaimAndNoMore` loses
the claim inside the first destruction and requires exactly one call, the outcome naming that key, and that
key recorded as destroyed. `StillRecordADestructionAnsweredBeforeTheClaimWasLost` loses the claim AFTER the
provider answered, with a provider that cannot report destruction status, and requires the generation on the
ledger and the successor to settle the handle `Destroyed`;
`CompleteAfterItsFirstEraserLostTheClaimPastTheDestruction` is the same sequence ending `Completed`.
`RecordOnlyWhatASupersededEraserStagedBeforeItsDestruction` has another instance stage a newer, live
generation at the same handle between the superseded eraser's destruction and its record, and requires the
destroyed generation on the ledger and the live one absent. `StillDestroyAndRecordEveryKeyWhenNobodySupersededIt` is the liveness twin, run with
a claim that has already lapsed and that nobody took. At the store, on the in-memory, PostgreSQL and SQL
Server stores: `ErasureStoreConformanceTestKit.StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing`,
`RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost`,
`RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim`,
`KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused` (a claim a legal-hold block cleared, not one a
successor replaced), `KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException` and
`GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant`. Each of those arms is shown
failing against a deliberately wrong store in `ErasureStoreKeyJournalArmsShould`, which also binds the
in-memory store's record to one critical section (`RecordADestructionAndTestItsClaimInOneCriticalSection`).

One member is deliberately OUTSIDE the fence:

- A write of `BlockedByLegalHold` is admitted regardless of custody. A hold is a superior authority, and
  refusing one would drop it silently and let the run complete over data the controller has asserted a
  legal basis to retain. The asymmetry is this subsystem's own: withholding an erasure is recoverable by
  releasing or narrowing the hold, and destroying held records is not.

**INVARIANT: THE CLAIM TOUCHES ONLY THE CUSTODY COLUMNS, AND THIS IS WHAT MAKES RE-EXECUTION SAFE.** A
request may legitimately be executed twice — once by a holder that lapsed, once by its recoverer — and
that is safe only because the destroyed-handle and staged-generation sets are durable per request,
appended to and never replaced. A recoverer therefore inherits the coverage an earlier pass established
and can attest it. **A recovery write that also cleared those sets would convert a safe re-offer into a
permanently uncertifiable request**: the generations are gone from the key provider, because the earlier
pass destroyed them, so no successor can re-establish what they covered and the subject's erasure can
never be certified by anybody.

Nothing in the type system prevents it, so it is stated here as an invariant rather than left as a
comment. The claim's own statement sets `claim_identity`, `claim_expires_at` and `updated_at`, and
advances `status` and `executed_at` **only** under a condition that fires when claiming from
`Scheduled` — which is why a confirmation pass claiming an already-staged request does not un-stage it.
It touches no attestation table. Any future recovery or reset path is bound by the same rule.

**NO EXECUTION DEADLINE, AND THE ABSENCE IS A RULING RATHER THAN AN OMISSION.** One was specified,
built, landed and removed in the same session. The ruling it implemented said *the lapse must cause the
owner to stop*; an adversarial review of the built article showed that it does not survive contact with
the destruction loop, and the measurement agreed.

Three reasons, in the order they bite:

- **It never stopped the owner.** The per-key handler in the destruction loop catches every exception,
  `OperationCanceledException` included, and continues to the next key. A fired deadline therefore
  converted each remaining key into a spurious "failed to delete" error and drove the request terminal,
  which is worse than not firing.
- **It could fire between an irreversible act and its record.** A key is destroyed at the provider and
  then recorded in the ledger; a cancellation landing between those two leaves material destroyed with
  no durable record that it was. Once a pass has destroyed something, cancellation is not a safety
  device — it is what creates the unrecorded state.
- **It bought no safety.** The fence already makes a late write safe: a superseded identity is refused,
  and a lapse does not revoke. So a SLOW holder is harmless, while a STOPPED holder is the one state
  nothing can repair. The deadline's only mechanical effect was to fire earlier, deeper inside the loop,
  which is precisely where the unfenced damage is.

**What the lapse needs to cause is a SUCCESSOR, not a stop**, and that is what the entry guard now
provides: `ErasureService.ExecuteAsync` admits a request in the claimed status and lets the store decide
availability in one indivisible step.

*Superseded wording, quoted so a reader who absorbed it recognises it: "THE LEASE IS ALSO THE EXECUTION
DEADLINE, which is what stops a holder from working past its own custody ... The work is cut off at
`ClaimDuration` minus `ClaimDeadlineMargin`." That option no longer exists, and neither does the
deadline.*

**If a deadline is wanted later**, it belongs at the TOP of the destruction loop, between keys, where no
irreversible act is waiting for its record — and the claim must RETURN its expiry rather than have a
caller re-derive it from a local clock, since the expiry is computed by the store and a derived deadline
is a second source of truth for a fact the store already owns.

**LIVENESS: a request whose executor died is offered again once its claim lapses, and the next pass
EXECUTES it rather than refusing it.** Stated falsifiably, because the vague version is what let this go
wrong twice: within one `ClaimDuration` of the holder's last heartbeat-free moment, the request appears
in `IErasureQueryStore.GetScheduledRequestsAsync`; a caller passing it to
`ErasureService.ExecuteAsync` is GRANTED custody and runs the erasure to a terminal, certified status;
and no sequence of calls grants CUSTODY to two callers at once, because the claim is one conditional
update that tests custody before status and exactly one of N callers wins.

**CUSTODY IS NOT EXECUTION, and the difference is a consumer obligation rather than a nicety.** The
claim bounds how many callers may hold the request, not how many may still be running it: a holder whose
claim has lapsed is not notified and learns it lost the request only when its next fenced write is
refused, by which time it may already have asked the key provider to destroy keys. So a lapsed holder
and its successor can be executing the same request concurrently. **Every destruction side effect must
therefore be idempotent per request** — a key provider's destroy call, a read-model clear, a downstream
notification. The guarantee that makes this safe is the per-request durable destroyed-handle set
described above, not an absence of overlap.

*(Superseded wording, quoted because it said the opposite and a consumer may have acted on it: "no
sequence of calls hands the same request to two executors at once". That sentence contradicted
**THE FENCE PROTECTS THE ATTESTATION, NOT THE DESTRUCTION** seventy lines above it, which states plainly
that a superseded executor may already be destroying keys and that this is accepted. A reader who
believed the removed sentence would conclude their key provider needs no idempotence, which is the one
inference this section must not invite.)*

**How it is achieved.** Three parts, and each failed on its own at some point: the claim records an owner
and a server-side expiry (`claim_identity`, `claim_expires_at`); the scheduled-request query returns a
request in the claimed status whose expiry has passed, as well as one past its grace period; and
`ErasureService.ExecuteAsync` admits the claimed status at its entry guard and claims with that status,
so the store — not the caller — decides availability. **Remove any one and the request is stranded
while the other two look correct**, which is exactly how the first two landed without the third and the
guarantee read as satisfied.

**Liveness is conditional on something calling the executor, and on nothing else.** The optional
scheduler does it each cycle. **A host with no background service calls
`ErasureService.ExecuteAsync` itself** — from a timer, a scheduled job or an admin endpoint — for each
request `GetScheduledRequestsAsync` returns; that enumeration is the whole contract, and a caller needs
no knowledge of custody to honour it, because a request another instance is actively erasing is refused
by the store and simply reported as not executed. There is no separate recovery entry point and
deliberately so: a second door would need its own exclusivity argument.

**Evidence.** `ALapsedErasureIsActuallyReexecutedShould` binds both halves against the in-memory store:
a request stranded in the claimed status with a lapsed lease is executed to `Completed`, and one whose
lease is still live is refused and left exactly as its holder left it. RED-proven by restoring the
pre-fix entry guard, which fails the liveness arm with the defect verbatim — `Invalid status:
InProgress` — while the safety arm stays green. The provider tier is bound by the conformance kit's
claim and fence arms, green on real PostgreSQL and real SQL Server.

**KNOWN GAP on this property.** The window is bounded by `ClaimDuration` and nothing shortens it: there
is no heartbeat, so a host that dies one second into a fifteen-minute lease leaves the request invisible
for the rest of it. That is a deliberate trade — a renewing lease cannot distinguish a wedged-but-live
owner from a healthy one, and the lapse must fire on the wedged one — but it means the worst-case delay
before a subject's erasure resumes IS this option's value, and a consumer choosing it is choosing that
delay.

**Consumer obligation.** Configure `ErasureOptions.Execution.ClaimDuration` comfortably longer than a real
erasure takes. **It is NOT a timeout on the work** — a holder whose run outlasts it still completes and
still certifies, because a lapse does not revoke custody and only another instance actually taking the
request does. What a short value costs is a second instance recovering a request whose first holder is
merely slow: safe, because the destruction is idempotent and the attestation is fenced, but wasted work
and a superseded executor that stands down part-way.

*This paragraph has now been corrected TWICE IN OPPOSITE DIRECTIONS, which is worth more than either
version. It originally said the lease is not a timeout on the work; a pass narrowed that when the
execution deadline landed; this pass restored it when the deadline was removed. Both corrections were
right about the tree they were written against. The lesson is the one the second correction already
recorded about the first — a claim in a sibling paragraph survives the pass that fixes its twin — and
the remedy is to re-read the artifact for the CLAIM rather than for the text just written.*

**Evidence, in two tiers.** At the PROVIDER tier, `ErasureStoreConformanceTestKit` binds custody against
every store a consumer can plug in, and its three derivers run those arms against the in-memory store,
real PostgreSQL and real SQL Server. RED-proven: answering a second contender with a status mismatch
instead of ALREADY CLAIMED — the one-token defect that strands a request which is still coming back —
reddens exactly that arm and nothing else.

At the IN-MEMORY tier, `TheClaimFenceRefusesASupersededWriterShould` binds the contract with
both halves of every property: a completion presenting a superseded claim is refused AND the current
holder's completion applies; a lapsed-but-unsuperseded holder still completes; a second contender is told
ALREADY CLAIMED rather than wrong-status, because the two oblige different things of the caller; a
recoverer takes a lapsed request AND is refused while the lease is live; and taking custody through the
general status member throws. The fixture state that discriminates is `claimDuration: TimeSpan.Zero`,
which the contract admits for exactly that reason — a fresh request per arm only ever produces "nothing
is claimed", and in that state the fenced and unfenced code agree. RED-proven by two mutants: dropping the
identity term from the completion reddens the superseded arm, and deriving the identity from the request id
instead of minting a fresh one reddens two arms, which is the mutant that leaves the fence structurally
present and semantically inert.

**RETRACTED. THE STRANDING IS NOT CLOSED, AND THIS SECTION CLAIMED IT WAS.** The discovery queries do
now carry the lapse predicate, so a recovered request is OFFERED — and `ErasureService.ExecuteAsync`
refuses it. Its entry guard admits only `Scheduled` (`ErasureService.cs:554`), and the only two
production calls to `ClaimForExecutionAsync` expect `Scheduled` (`:587`) or `AwaitingKeyDestruction`
(`:2125`). **Nothing claims from the in-progress status, so a lapsed request is offered on every poll
and executed on none.** Enumerated, not assumed: those are the only two call sites in `src/`.

So the lease makes recovery possible, the predicate makes it VISIBLE, and no consumer acts on it. That
is the same defect one level up from the one this section was written about, and the correction is owed
a successor rather than another query. **Until a pass can claim from the in-progress status, treat an
interrupted erasure as STRANDED.**

*Superseded wording, quoted because it is the dangerous kind of wrong — a false CLOSED stops anybody
looking again: "CLOSED, and recorded rather than deleted because a reader who absorbed the gap needs to
see it go. The discovery queries now carry the lapse predicate ... Until that landed, a lapsed request
was re-CLAIMABLE but was never re-OFFERED by a background pass, so the lease made recovery possible
without making it happen." Every clause of that is true except the verdict. The author measured the
query and never measured its CONSUMER.*

**What the predicate did achieve, stated so the work is not misread as useless.** The discovery queries
now carry the lapse predicate. `GetScheduledRequestsAsync` returns a request whose
claim has lapsed as well as one past its grace period, and `GetAwaitingKeyDestructionRequestsAsync`
excludes a request a confirmer currently holds while including one whose claim has lapsed. Both are
decided against a clock the STORE reads. Until that landed, a lapsed request was re-CLAIMABLE but was
never re-OFFERED by a background pass, so the lease made recovery possible without making it happen
— the stranding was narrowed and not closed, and this section said so in the present tense.

**KNOWN GAPS, and they are the reason this section does not claim more.**

- **The conformance kit now binds the FENCE as well as custody, and the arms are wired in all three
  derivers.** Three arms were added: a completion presenting a SUPERSEDED claim is refused while the
  current holder's applies; a holder whose lease elapsed but whom nobody superseded still completes; and
  a legal hold under a live claim is admitted and releases custody. Each is RED-proven against the
  in-memory store by its OWN mutant, and the pair is what pins the contract: dropping the identity
  comparison reddens the superseded arm alone, and ALSO comparing the expiry — the obvious reading, and
  the dangerous one — reddens the lapsed-holder arm alone. Neither mutant reddens both, so the two arms
  bind independent properties rather than restating one.

  **AND THEY NOW EXECUTE GREEN AGAINST REAL ENGINES: 57 of 57 on PostgreSQL and 57 of 57 on SQL
  Server, 0 skipped, through the container fixtures.** The first such run found THREE defects that no
  unit suite could see, because the in-memory store cannot express any of them:

  - both verdict statements aliased their counts in snake_case while the types reading them used
    PascalCase, and Dapper's underscore matching is enabled only by a package this one does not
    reference — so every property stayed at its default of ZERO. A blank claim verdict reads as
    "request not found", so **ClaimForExecutionAsync answered NotFound for every request that
    existed, and no erasure could be claimed on PostgreSQL at all.** Silent: no exception, no
    warning, and a plausible-looking outcome;
  - five doubled-brace placeholders in the PostgreSQL status write emitted a literal brace, so the
    statement died with a syntax error. Loud, which is the only merciful thing about it;
  - BOTH providers conflated an ABSENT request with a SUPERSEDED claim, because one query filtered on
    the id and the identity together and zero was read as a lost claim. A completion for a request
    that does not exist was therefore reported as an ordinary race the caller stands down from,
    instead of the exception this member's contract states and the in-memory store throws.

  The arms were written to catch a two-executor attestation race and instead caught total
  non-function, which is what a conformance kit is for: it does not care which defect it finds.

  *Superseded wording, quoted so a reader who absorbed it recognises it: "The conformance kit binds
  CUSTODY against every provider; it does NOT yet bind the FENCE ... Those three properties are bound on
  the in-memory store only." The arms now exist for every provider; only their EXECUTION against the two
  SQL engines is outstanding.*

- **The former gap, kept for the shape of it.** The kit
  takes custody through `ClaimForExecutionAsync` wherever an arm needs a claimed request, and asserts
  that custody is exclusive, that the loser is refused as ALREADY CLAIMED rather than wrong-status, that
  a refused claim carries no identity, and that the claim stamps `ExecutedAt`. All three derivers wrap
  those arms, so they run against real PostgreSQL and real SQL Server. **What the kit does not yet
  assert is the fence itself** — that a completion presenting a superseded identity is refused, that a
  lapsed-but-unsuperseded holder still completes, and that a legal hold is admitted regardless of
  custody. Those three properties are bound on the in-memory store only.

  **Both SQL providers' statements have now been exercised by hand against a real engine**, each on a
  fresh database with all nine migration scripts applied in order. PostgreSQL: a wrong identity on a
  fenced status wrote zero rows, and a legal hold with no identity under a live claim wrote one and
  released custody. SQL Server: the claim from scheduled granted one; a second claim under a live one
  wrote zero; a fenced write presenting the WRONG identity wrote zero; a fenced write presenting NO
  identity under a live claim wrote zero; the row was still held by the first holder afterwards; the
  legal-hold exemption wrote one and cleared both custody columns; and the pairing check constraint
  refused each half alone with error 547.

  **Two controls were part of that run and both matter more than the eight results.** A positive control
  asserts the probe row exists, because every other arm expects ZERO rows and an empty table satisfies
  all of them — which is precisely what happened on the first attempt, when the insert failed on a
  non-null column and four arms reported success against nothing. And the legal-hold exemption is run
  twice, once with a non-hold status, because its predicate is a disjunction whose first term is true
  for a hold: without the second run the arm is a tautology that cannot fail.

  **This NARROWS the gap; it does not close it.** What was verified is the STATEMENTS, not the C# that
  builds them, and a by-hand check is not a standing arm — nothing re-runs it, and it will not catch
  a later edit. The fence therefore remains **UNVERIFIED at the conformance tier** for both SQL
  providers until the kit carries these assertions and the derivers run them.

  *Superseded wording, quoted so a reader who absorbed it recognises it: "The equivalent assertions
  against real PostgreSQL and SQL Server are NOT yet in the store conformance kit." That was true of
  the whole contract when written and is now true of only the fence half.*
- **The in-memory store serialises custody with a per-request lock.** That is stronger than it needs to be
  and is stated so nobody reads it as the contract: what the contract requires is that the status test,
  the status write, the identity and the expiry become visible together, which the SQL providers get from
  a single conditional UPDATE.

**When a request reaches `Completed` depends on the provider and its configuration:** at once on the
in-memory and Vault providers and for AWS KMS imported key material; after AWS's pending-deletion window
(7 to 30 days) for a KMS-generated key; at once on Azure Key Vault when purge protection is off and the
credential may purge, because the provider purges the soft-deleted key when asked for immediate destruction;
otherwise after the vault's retention period. A refused purge degrades to `ScheduledIrreversible`, never to
`Completed` and never to an exception.

Locked by `ErasureAwaitingKeyDestructionShould` (enters the state; no certificate while waiting; stays
waiting while the provider holds the key; a past reported instant is not proof; completes on confirmation;
a genuine failure stays on the failure path; not re-executed; not cancellable; no verifier leaves it waiting),
`AwsKmsErasureReachesTerminalShould`, `AzureKeyVaultErasureReachesTerminalShould` (purge accepted completes;
purge refused falls back; soft-deleted is not destroyed; purged completes),
`MultiRegionKeyDestructionReachesEveryRegionShould`, `ErasureCompletionConcurrencyShould` (one certificate
under racing confirmers; and the scheduler's own read-then-check declines to reset a request whose status it
observes as owned or finished — see the next section for why that check is not what establishes the
property), and the store conformance arm
`AwaitingKeyDestruction_ShouldBeListable_NotRescheduled_AndNotCancellable`.

*(The second parenthetical previously read "no reset of an owned or finished request". That is the property
the system needs and it is not what the arm measures: its store is a fake whose status read returns one
fixed value for every call, so the status cannot change between the guard's read and its write and the
interleaving that defeats the guard is unrepresentable in the fixture. The arm is correct about the check;
the sentence was wrong about the system.)*

### A claimed erasure is never re-offered, so two instances cannot run one erasure

**SAFETY: a request that an executor has claimed, or that has reached a terminal outcome, cannot be put
back to `Scheduled`.** `Scheduled` is the only state the execution claim succeeds from, so writing it is
not the recording of an outcome — it is a grant of permission to the next caller. Writing it over a claimed
request re-offers an erasure somebody is already executing, and the second caller's claim then succeeds,
because it is not a second claim at all. Both callers destroy the subject's keys and both sign a completion
certificate, one of them attesting destruction its own pass found nothing left to perform. A signed
certificate is evidence a consumer hands an auditor, so the false one is an authenticated false statement.

**How it is achieved.** The write of `Scheduled` is conditional on the state the store finds, in one
indivisible operation, exactly as the claim is: `InMemoryErasureStore.UpdateStatusAsync` (a
compare-and-swap loop against the observed status, refusing the owned and terminal set), and a predicate on
the single `UPDATE` in `PostgresErasureStore.UpdateStatusAsync` and `SqlServerErasureStore.UpdateStatusAsync`.
Refused states are `InProgress` and `AwaitingKeyDestruction` (owned — an executor is mid-run, or the
key-management provider holds keys it has irreversibly scheduled) and `Completed` and `Cancelled`
(terminal). `Pending`, `Scheduled`, `BlockedByLegalHold`, `Failed` and `PartiallyCompleted` remain
resettable, which is how a transient failure is retried at all.

**AND A LEGAL HOLD MAY NOT BE WRITTEN OVER A TERMINAL REQUEST, because the two permissions above compose
into a forbidden one.** `BlockedByLegalHold` appears in the resettable list, correctly — releasing a hold
is how a held request is offered again. The hold write is also exempt from the claim fence, correctly — a
hold recorded while an executor holds the claim must land. Neither is wrong. Together they were: nothing
refused `Completed` as a *source* for `BlockedByLegalHold`, so a hold raised over a finished erasure
**laundered a terminal status into a resettable one**, and the legitimate release path then re-offered it.
The request is claimed again, erased again, and a second completion certificate is signed over one
erasure.

So the hold's own source rule is `NOT (Completed OR Cancelled)` — **terminal only, and deliberately not
the owned statuses**, because the claimed mid-run request is the case a hold matters most for and the
exemption exists to reach it. A hold over a finished erasure can withhold nothing: the keys are destroyed
and the records are gone, so refusing it costs the controller no capability.

**The property is one of the relation's CLOSURE, not of any pair in it** — which is why a store can hold a
correct single-step transition table and still admit this, and why reviewing the table pair by pair does
not find it.

**AND THE STATUS PARTITION IS NOT THE PRIMARY GUARD, because it cannot be.** The paragraph above closes
one route out of the terminal set. It does not close the general case, and the general case is the one that
matters.

**Every unconditional target that is not itself terminal is a one-step exit from the terminal set**, and
`BlockedByLegalHold` is merely one of four — `Failed`, `PartiallyCompleted` and
`CompletedExceptConcurrentWrites` are the others. So `Completed` → `Failed` → `Scheduled` is two ordinary
supervisor writes with no hold, no exemption and no defect in either step. **And its second step may not
be forbidden:** resetting a genuinely failed request is how a transient failure is ever retried, and the
conformance kit positively requires it. The only thing separating *failed, retry it* from *completed, then
relabelled failed* is what happened **before** the current status — which is history, and no predicate over
a status pair can see history.

**So the governing invariant rests on a durable, monotone fact about the request's own history: a request
that has FINISHED is never offered for execution again, whatever status it currently carries.** Finished
means it carries a completion instant or a cancellation instant. Both are written only by the paths that
END a request and neither is ever cleared, so no relabelling can erase them. It closes every laundering
route at once because it never consults the status, and it is a term of the same `UPDATE`, so it is one
indivisible act with the write it guards.

**It is deliberately NOT keyed on whether a certificate exists, and that distinction is the whole
difficulty.** A PARTIAL erasure holds a certificate too, so an evidence-keyed guard refuses to re-offer it
— and the locations that pass could not reach are then **never erased by anybody**. That is a data
subject's erasure request going unfulfilled, which is the opposite failure direction from the duplicate
certificate and not obviously the lesser one. The discriminator has to be *did this erasure finish*, never
*does evidence exist*.

**Cancellation is included for the opposite harm, and it is the worse of the two.** A cancelled request has
no certificate at all, so an evidence-keyed guard could not see it — and re-offering one destroys the keys
of a data subject whose erasure the controller called off. `CancellationReason` and `CancelledBy` survive
the relabelling, so the end state would be a completed erasure carrying a cancellation reason.

`CompletedExceptConcurrentWrites` records a completion instant, because that outcome FINISHES the request:
the keys are destroyed, a certificate is signed, and its own detail message tells the consumer to erase the
subject again once the writes have stopped — which means a **new request**, never a re-offer of this one.

> **Corrected twice, and both corrections went the same way — toward admitting a second certificate.**
> An earlier revision said `CompletedExceptConcurrentWrites` *"is treated as resettable, which is the
> behaviour its name implies."* Wrong. A later one keyed the whole guard on certificate existence, which
> closed that route and **stranded every partial erasure** — trading a duplicate-certificate hazard for an
> unfulfilled-erasure one. The instants are what separate the three cases, which is why the guard is keyed
> on them and not on the evidence.

**Evidence.** `ErasureStoreConformanceTestKit.UpdateStatusAsync_ReOfferingACertifiedRequest_ShouldBeRefused`
binds the governing invariant for every provider and is the arm that matters: it drives a request to
`Completed`, relabels it `Failed` — using **no legal hold at all** — and requires the reset to be refused.
`UpdateStatusAsync_LegalHoldOverATerminalRequest_ShouldBeRefused` binds the narrower hold route, with
`UpdateStatusAsync_LegalHoldOverAClaimedRequest_ShouldLand` as its liveness twin.

**The narrow arm is not sufficient on its own and is kept only because the status it protects is evidence.**
A provider can refuse the hold route and still admit `Completed` → `Failed` → `Scheduled`; that was
measured against this repository's own first fix, which passed the hold arm and failed the certificate arm.
An arm that binds one route out of four reads as coverage and is not. The twin is load-bearing
rather than decorative: without it a store passes the safety arm by refusing every hold that meets a
non-resettable status, which would break the exemption the safety arm exists to preserve. Both arms assert
the returned outcome AND the resulting status, because a store that reports a refusal and writes anyway is
the worst of the three outcomes.

**LIVENESS: a request that failed on a transient fault is still resettable, so it is retried rather than
left terminal.** A store that refused every reset would satisfy the safety half completely and make every
transient failure permanent.

**Why the caller's own check does not establish the safety half.** The scheduler's retry path reads the
current status and declines to reset an owned request. That read and the subsequent write are two
operations, so a claim landing between them is invisible to it: the check narrows the window and cannot
close it. The store's refusal is the authority, and the retry path now treats a `false` return as "another
instance owns this" and stops.

**Evidence.** `ErasureStoreConformanceTestKit.UpdateStatusAsync_ResetToScheduledOfAClaimedRequest_ShouldBeRefused`
binds the safety half for every provider, with
`UpdateStatusAsync_ResetToScheduledOfAFailedRequest_ShouldSucceed` as its liveness twin. Both arms assert
the returned value AND the resulting status, because a store that reports a refusal and writes anyway is
the worst of the three outcomes. RED-proven on all three providers by removing the predicate: each reports
`returned True and left the status Scheduled`.

**Consumer obligation.** A custom `IErasureStore` must make the write of `Scheduled` conditional. The
contract on `UpdateStatusAsync` states the partition — a status is unconditionally writable only if it is
terminal or blocked — and the two conformance arms above fail a store that ignores it.

**And a cancelled erasure is never enrolled in key destruction.** `AwaitingKeyDestruction` is the
completion pass's discovery predicate, so writing it is not the recording of an outcome either — it enrolls
the request in a pass that asks the key-management provider to confirm destruction and then completes and
certifies it. That write now succeeds only from `InProgress` or from `AwaitingKeyDestruction` itself, so a
cancelled request cannot be enrolled and certified as erased. The source set includes the target because
the completion pass rewrites the detail while the provider still holds the keys; permitting only
`InProgress` would break that pass, which is why the liveness arm asserts the rewrite.
Bound by `UpdateStatusAsync_ResetToAwaitingKeyDestructionOfACancelledRequest_ShouldBeRefused` with
`UpdateStatusAsync_AwaitingKeyDestructionFromTheClaimedWindow_ShouldSucceed` as its twin, RED-proven on
all three providers in both directions: removing the guard lets a cancelled request be enrolled, and
narrowing it to `InProgress` only breaks the completion pass's rewrite.

**And an erasure interrupted mid-flight records a terminal outcome rather than staying claimed.** The
write that records what happened runs on a bounded token of its own, never the caller's. A graceful
shutdown cancels the caller's token before the execution handler runs, and both SQL stores open their
connection with `OpenAsync(cancellationToken)`, so the outcome write previously threw instead of landing
and the request stayed claimed with no status, no error and no certificate. Neither a throw nor a refusal
escapes that write: an exception raised there would replace the original fault, and a refusal is reported
rather than discarded, both through a Critical log naming the request. Bound by
`AnInterruptedErasureRecordsItsOutcomeShould.RecordATerminalStatusWhenTheHostCancelsMidExecution`,
RED-proven — restoring the caller's token to that write makes the cancellation escape the execution
instead of being recorded.

**A LAPSED legal hold does not block an erasure, on any provider, with or without the expiration sweep
registered.** In force is the conjunction of two independent facts: whether the hold was RELEASED (an act,
with an actor, a time and a reason) and whether its stated period has LAPSED (the passage of time). Neither
implies the other and neither is a proxy for the other. Both SQL providers previously filtered on the
release flag alone in all three in-force statements, so a hold whose stated expiry had passed was reported
in force forever and refused an erasure that should have proceeded — while the in-memory reference store
derived expiry correctly, which is the direction that hides, because anything built and unit-tested against
the reference store was green in every test and inert on both shipped providers. The instant is supplied
by the caller and passed as a parameter, so one answer cannot straddle an expiry boundary mid-statement. Bound
by `ActiveHoldQueries_ShouldExcludeALapsedHoldAndStillReturnIndefiniteAndFutureOnes` in the shared kit,
which carries three discriminating rows per member — a past expiry that must be absent, a null expiry that
must be present because an indefinite hold is the commonest kind and without it a provider returning
nothing passes the safety half, and a future expiry that must be present because that is what catches an
inverted comparison. Measured RED on real PostgreSQL and real SQL Server before the fix and green after,
with the in-memory store green throughout as the control.

**THE INSTANT IS PART OF THE CONTRACT, SO THE ANSWER IS DECIDABLE.** The three in-force members take the
instant they are asked about and read no clock of their own. "The holds in force at `asOf`" is decidable;
"the holds in force at a time the store chooses" is not, so two sound implementations could disagree and
neither would be wrong. Two consequences follow for callers that must agree with themselves:

- The erasure gate reads subject-specific holds and tenant-wide holds and UNIONS them. One instant is
  pinned before both reads, so the union is one coherent answer rather than two sets that were never
  simultaneously true — which is what two independent clock reads straddling an expiry boundary produce.
- A caller may ask the same question twice and get the same answer, which is what makes a hold decision
  reproducible in an audit rather than merely repeatable in the same second.

Bound by `ActiveHoldQueries_ShouldDeriveInForceAgainstTheGivenInstant`, derived for all three stores. Its
fixture is one hold whose expiry is in the FUTURE, so it has not lapsed in real time and the two halves
differ only in the argument: asked as of an instant before the expiry it must be returned, asked as of one
after it must not. A provider reading its own clock returns it in both. Mutants RUN rather than recorded —
replacing the parameter with the provider's own clock reddens the arm on all three stores, and separately
for the listing member on each SQL provider, five mutants in all against green baselines.

**THE INSTANT BOUNDS LAPSE AND NOTHING ELSE; ARRIVAL IS ALWAYS READ LIVE.** "In force" hides two facts
that want opposite treatment. Whether a hold has ARRIVED is a property of the world, and every in-force
read answers it from the store as it stands when the read runs: no in-force statement in any of the three
stores carries a creation-time term, so a hold created after the supplied instant is still returned.
Whether an observed hold has LAPSED is a property of the hold, and it is judged against the supplied
instant. The instant is therefore not a point-in-time view of the store, and a store or hold service that
treated it as one — excluding holds created after it — would hide a newly placed hold from a caller that
re-checks before an irreversible act.

**DURING AN ERASURE PASS: every hold check reads the store afresh, and every hold check judges lapse
against ONE instant taken before the pass's first hold check.** Falsifiably:

- *Arrival is not pinned.* A hold placed after a pass began is observed by the next per-key check, and no
  later key is destroyed.
- *Lapse is pinned.* The set of keys a pass destroys does not depend on whether the clock moved past a
  hold's expiry between two key destructions. A hold observed during the pass is judged at the pass's
  instant for every remaining key, so the pass never acts on a hold set that was never simultaneously
  true.
- *The pin errs toward withholding.* Judging lapse at an earlier instant can only report more holds, never
  fewer. A hold that arrives mid-pass and genuinely expires before the next key still stops the pass; the
  request does not reach `Completed`, and a later execution takes a new instant and proceeds. Withholding
  is recoverable and destruction is not.

How it is achieved: `ILegalHoldService.CheckHoldsByHashAsync` and `CheckHoldsAsync` take a required
`lapseEvaluatedAt` and read no clock of their own. `ErasureService.ExecuteAsync` takes one instant from its
`TimeProvider` immediately before the run-level hold check and passes it to that check and to the per-key
check inside `ExecuteKeyDeletionsAsync`. `LegalHoldService.CheckHoldsByHashAsync` hands the same instant
to both store reads it unions. The deferred-request revisit takes one instant per pass on the same terms,
and a request for erasure takes one for its single check.

Evidence:

- Arrival: `AHoldArrivingBetweenKeyDestructionsStopsTheNextOneShould` — removing the per-key check destroys
  every key. Any active hold stops the next destruction, including one that retains only some categories:
  the key is scoped to the subject, so destroying it cannot spare a category. The same arm covers that
  case; stopping only on a hold with no retained categories reddens it.
- Lapse: `AHoldLapsingBetweenKeyDestructionsDoesNotFlickerShould`, against the real hold service and the
  in-memory store on a controllable clock. A hold is placed and the clock moved past its expiry from
  inside the first key's destruction; the destroyed set must equal the one produced when the clock does
  not move. Taking a fresh instant per key reddens it. Its liveness twin asserts that a hold already lapsed
  when the pass began does not block the pass.
- Both halves at the service, per store:
  `LegalHoldStoreConformanceTestKit.HoldCheck_ShouldObserveArrivalLiveAndJudgeLapseAtTheSuppliedInstant`,
  derived for the in-memory, SQL Server and PostgreSQL stores. Its fixture is one hold that straddles:
  created after one supplied instant and expired before another.

**This is example-based evidence only.** The seam is irreversible destruction; no generated-input suite and
no model covers the interleaving of hold arrival, hold lapse and key destruction, so anything beyond the
arms named above is UNVERIFIED.

Consumer obligations: an `ILegalHoldService` or `ILegalHoldQueryStore` implementation must not filter on a
hold's creation time against the supplied instant. A caller of the hold check passes one instant per
logical operation — the current time for a single check, and the instant taken before the first check for
an operation that checks repeatedly.

**The complementary sweep keeps its own clock, deliberately.** `GetExpiredHoldsAsync` asks which holds
have lapsed while still unreleased — the opposite question — and it is the thing that ACTS on the passage
of time rather than a thing asked about a moment. A member's predicate follows from the question it asks,
which is why "add an expiry term everywhere" would be wrong by this contract.

**A REFUSAL IS REPORTED AS A REFUSAL, AND IT SPENDS NO FAULT BUDGET.** An execution result names its
outcome rather than carrying a single success flag, and five returns that were reported as failures are
refusals: the erasure was never attempted, so nothing was destroyed and the request is unchanged. A legal
hold deferring an erasure is the one a consumer sees — it was told the erasure FAILED when the law
required the data kept.

The behavioural half is that the scheduler reads the outcome. A refusal routed into the failure path
increments a per-process retry counter and, at exhaustion, writes a terminal failed status that the
scheduler's own query never returns and no pass enumerates — so a correct withholding became a permanent
non-erasure within the configured attempt limit. Bound by
`ErasureSchedulerBackgroundServiceShould.Not_spend_the_fault_budget_on_a_refusal_the_executor_never_attempted`,
whose fixture is deliberately a request that is STILL SCHEDULED: the failure path already exempts the
deferred status and the owned-or-terminal set by reading the request back, so a refusal in any of those
states would pass the arm whether or not the outcome is consulted. RED-proven by disabling the outcome
branch, which reddens that arm and no other.

A status re-read for the deferred case is retained alongside it, because the failure path is also
reachable from the exception path rather than only from a returned result.

**A lawful deferral is recorded as a deferral, never as a failure.** A request a legal hold defers is
exempt from the retry and failure path, so it neither spends the request's fault budget on a state no
retry can change nor has its status overwritten by a terminal failure. The terminal "failed after N
attempts" record it used to receive is indistinguishable from a genuine execution failure — a key provider
outage, a broken store — and overwrote the only durable statement of WHY, leaving the hold's lawful basis
and case reference inside an error string. Bound by
`ErasureSchedulerBackgroundServiceShould.Neither_retry_nor_fail_a_request_a_legal_hold_has_deferred`, with
`Handle_failed_erasure_execution` as its liveness twin: without that twin the exemption would be satisfied
by a scheduler that stopped marking anything failed at all.

**A DEFERRED ERASURE BECOMES EXECUTABLE AGAIN ONCE NO HOLD BLOCKS IT, which is the liveness half of a
lawful deferral.** A legal hold DEFERS an erasure rather than failing it, so a deferred request is not
finished and the controller's obligation to erase is not discharged. `ErasureHoldReevaluationProcessor`
reads every deferred request estate-wide through `IErasureBackgroundQueryStore.GetHoldDeferredRequestsAsync`,
re-reads the hold store under each request's own recorded tenant, and returns the ones no hold blocks to
`Scheduled`. The scheduler runs it before its execution pass, so a request it resumes is picked up in the
same poll. **The reportable property is that the request becomes EXECUTABLE again; the statutory clock is
the consumer's and this framework holds no authority over it.**

A partial hold leaves the request deferred exactly as a full one does, because neither mechanism the
executor runs can exclude a category from destruction — the per-subject key is scoped to the subject and
the event-store pass is whole-aggregate — so resuming on a partial hold would hand the executor a request
it must immediately refuse.

**The pass grants ELIGIBILITY, never permission to erase, and that is what keeps it cheap to get wrong.**
It writes the scheduled status and nothing else. Safety rests on the executor's run-level and per-key hold
checks, so the pass must never acquire a shortcut: no writing the claimed status itself, no bypassing the
execution entry point, no widening its accepted-status gate. A hold arriving between discovery and
execution costs one wasted claim cycle — liveness, never safety.

**Its liveness DERIVES from the hold-expiry parity above rather than assuming it.** While a lapsed hold was
reported as in force forever on both SQL providers, this pass would have been green in every unit test
against the in-memory reference store and INERT on both shipped providers: it would have re-read the hold,
been told it still blocked, and deferred the request again on every poll, permanently.

Bound by `ADeferredErasureIsReturnedToTheQueueShould` — five arms: the liveness arm, the still-held arm,
the partial-hold arm, an arm asserting a claimed request is left alone, and an END-TO-END arm that blocks
an erasure by a hold, releases the hold, runs the pass and asserts the erasure actually COMPLETES. That
last arm is the one that distinguishes this guarantee from the weaker claim it would be easy to make:
becoming executable again is not the property a data subject is owed; being erased is. Each is RED-proven: dropping
the partial-hold half of the check, dropping the hold check entirely, resuming to the claimed status
instead of the scheduled one, and discovering by the sibling member's status each redden a named arm.
The estate-wide query itself is bound across all three stores by one parameterised conformance arm,
`ErasureStoreConformanceTestKit.BackgroundDiscovery_AcrossOwners_ShouldReturnEveryRowOfItsOwnStatusUnscoped`,
which runs multi-tenant with two owning tenants under no ambient scope — the shape that detects an
ambient-tenant term, whose effect would be an empty discovery set and work silently never done.

**Scope bound, stated rather than implied: this covers the STORED deferrals only.** A request refused at
filing time is refused synchronously and never persisted, so no discovery query can find it by
construction — the caller holds a result whose request ID has no stored request. That is defensible,
since nothing was accepted, but it means "every deferred erasure becomes executable again" is true of the
stored half and vacuous for the other, and a reader should not infer the wider claim.

**Known gaps, and the rung.** This closes the re-offer path, the cancelled-enrolment path, the
interrupted-outcome path, the lapsed-hold path, the dishonest-deferral path and the deferred-liveness
path. It does not make the erasure lifecycle's liveness complete, and one gap is open by behaviour:
- A request CLAIMED by a process that then stops — a crash, an eviction or a scale-in — stays claimed
  permanently. No query enumerates it, the executor refuses it, and the claim carries no lease, owner
  identity or expiry by which another instance could establish that the owner is gone. Keys may already
  be destroyed. A graceful shutdown now records a terminal outcome, so that variant is visible; the crash
  variant is not, and a terminal status is not re-enumerated by any discovery query either, so neither
  variant is re-executable without an operator or a leased claim.

**TWO INVARIANTS THAT NOTHING STATED, and both are cheap to record now and unrecoverable later.** Each was
found by an adversarial contract review of the deferral design rather than by a test, and each is a
property the current code HAS and nothing protects.

1. **No irreversible act may occur between the execution claim and the hold re-check that follows it.**
   The claim is at `ErasureService.cs:541` and the re-check at `:552`; every destructive step — the key
   queue, the contributors, the event-store pass — is inside the block that begins after `:587`. This is
   what makes returning a hold-deferred request to an executable state safe: a deferred request performed
   no irreversible work, so re-entry is idempotent. **The day a key destruction moves above that
   re-check, returning a deferred request to the executable state silently becomes a double destruction,
   and the re-evaluation that returns it is the mechanism.** The ordering is the invariant, not the line
   numbers.

2. **Safety against erasing under a hold is discharged by the EXECUTOR, never by whatever re-evaluates a
   deferral.** The run-level check at `ErasureService.cs:552` and the per-key check immediately before
   each irreversible destruction at `:1262` are the two places that refuse. A pass that returns a
   deferred request to an executable state therefore grants ELIGIBILITY and not permission: a hold
   arriving in that window is caught by those checks, the request returns to the deferred state, and the
   cost is one wasted cycle — liveness, never safety. **The corollary binds whoever writes that pass: it
   must never take a shortcut past the executor** — not by writing the claimed status itself, not by
   widening the executor's accepted-status gate, not by bypassing it. Those would move the safety
   decision to a place that carries no safety obligation.

**AND A THIRD, OWED RATHER THAN HELD, recorded because the lease design turns on it.** The claim is a
genuine atomic claim — one conditional UPDATE with the expected state in its own WHERE clause — but it
prevents only a second CLAIM. Three writes that advance a request's attestation are today unconditional
on ownership: the completion record, the terminal status write, and the staging and destruction records,
which are keyed by request alone. With one executor that is sound and is documented as deliberate. **With
two it is not, and the harm is entirely in the attestation rather than in the destruction** — key
destruction is idempotent by construction, which is why the provider answers a self-destroyed key and a
never-held key identically. So any mechanism that can hand one request to a second executor owes a fence
on every attestation write, not only on the claim. Until then, the single-executor property rests on an
invariant nothing states: **the destroyed-handle set read when a request is claimed is complete with
respect to every destruction that request has performed.**

By the partition rule above `Pending` is also an enabling status — cancellation succeeds because a request
is `Pending` or `Scheduled` — and its write is not yet conditional. Nothing in this framework writes
`Pending` after creation, so no in-box path reaches the bad state; a caller of `UpdateStatusAsync` could.

This subsystem's blast radius is catastrophic and its rigor floor is R4; **R3 and R4 remain UNVERIFIED** —
the arms above are example-based, and no model checks the status machine's reachable states. The two gaps
above are exactly the shape a model would find. Each provider's own answer is
locked beside it: `InMemoryKeyManagementProviderShould` and the `IsKeyDestroyedAsync_*` arms of
`VaultKeyProviderShould` (a held key is not destroyed; an absent key is; a vault that cannot be asked throws
rather than answering; the read bypasses the metadata cache).

### A changed data-subject hashing key is refused, not silently absorbed

**Guarantee.** The durable **erasure store** (`PostgresErasureStore`, `SqlServerErasureStore` — which is
also the key-mint ledger, the key-destruction ledger and the certificate store) records a non-reversible
fingerprint of the data-subject token function the first time it is used. The record is **write-once**. A
process whose own token function fingerprints differently **cannot complete initialisation of that store**,
and therefore cannot read or write any token-keyed row in it.

**Scope of that guarantee, stated precisely rather than generously.** The legal-hold store and the
data-inventory store are registered separately and **each take their own connection string**, so they may
sit on different databases from the erasure store. They do **not** yet carry this record. Therefore:

| deployment | covered? |
|---|---|
| one database for all compliance stores (the common case, and the shipped default shape) | **yes** — the erasure store's check refuses startup before any token-keyed row is touched, and there is one hashing key per process |
| erasure store on database A, legal-hold or inventory on database B | **partially** — a changed key is still caught by the erasure store, but a database holding *only* holds or inventory rows has no fingerprint of its own |

The second row is a real gap and is listed under *Known gaps* below. It is narrower than it looks — one
process has one token function, so the erasure store's refusal stops that process entirely — but it is not
nothing: a host that registers only the legal-hold store, with no erasure store at all, performs no check.

**Why this is a guarantee and not a convenience.** Every durable record here — erasure requests, the
key-destruction ledger, the key-mint ledger an erasure enumerates from, legal holds, the data inventory —
is keyed by a pseudonymisation token derived from a data-subject identifier under a secret key. Change
that key and every key changes at once, with four consequences and **no error on any of them**:

| what happens | why nothing reports it |
|---|---|
| the mint-ledger enumeration returns empty | empty is a legitimate answer; it means "no personal fields were written" |
| the erasure destroys only what it can derive, then **signs a completion certificate** | the certificate attests the pass that ran, and that pass did complete |
| a **legal-hold lookup returns empty**, so the erasure proceeds over data the law requires kept | an absent hold is indistinguishable from no hold |
| personal data already encrypted stops being decryptable | a null field read is this framework's own assertion of a lawful erasure |

**Ordinary quarterly secret-rotation hygiene applied to the hashing key is sufficient to cause all four.**
A regulated consumer is left holding a signed erasure certificate for data that is still readable, and a
destroyed record that the law required them to retain.

**How it is achieved.** The fingerprint is derived by hashing one fixed canary identifier through the
*registered* hasher and running the result through HKDF
(`Erasure/DataSubjectPepperFingerprint.cs`), then claimed through
`IDataSubjectTokenFingerprintLedger.ClaimTokenFingerprintAsync` — an atomic insert-if-absent followed by a
read of what is now recorded. The comparison runs as the last step of each store's initialisation funnel
(`PostgresErasureStore.InitializeCoreAsync`, `SqlServerErasureStore.InitializeCoreAsync`), which every one
of that store's operations already awaits, so *every token-bound statement happens-after the check* by
construction rather than by review.

**It fingerprints BEHAVIOUR, not configuration**, because this interface is public and registered
first-one-wins: a consumer's own hasher can be the one producing tokens while the configured key is read
by nobody. Fingerprinting output therefore also detects a *replaced implementation*, which a configuration
check cannot see at all.

**Write-once is enforced at the database**, by a trigger the provisioning scripts install, not merely by
this framework declining to offer an update path. Initialization verifies an enabled trigger on the
fingerprint table covering both UPDATE and DELETE. SQL Server replaces its runtime-provisioned guard
inside one transaction, preserving the previous guard if replacement fails. These catalog checks verify
the required trigger shape; they do not prove arbitrary replacement trigger bodies. Use the shipped
provisioning scripts and keep privileged DDL access restricted. The guard rejects ordinary UPDATE and
DELETE; a trusted database owner can still disable/drop it or use administrative operations such as
TRUNCATE. Missing protection plus external mutation could let a process holding the wrong key replace
the fingerprint while an already-initialized process continues using the original token function.

**Initialization owns its durability boundary.** Schema verification/provisioning and fingerprint
claims execute independently of a caller's ambient business transaction. A later caller rollback must
not remove the fingerprint while leaving the process's initialization latch satisfied. Both PostgreSQL
and SQL Server suppress ambient enlistment only during initialization and fingerprint claims; ordinary
store operations retain their existing transaction participation. The caller's ambient context is restored
on success, failure and cancellation.

**The fingerprint carries no tenant term, and its table has no tenant column.** The token function belongs
to the process, not to a tenant. A per-tenant fingerprint would be worse than none: a tenant onboarded
after a rotation would record the new key as correct while every earlier tenant's records were already
orphaned, and the check would then pass forever on exactly the deployment where the damage is worst.

**Evidence.**
`PostgresTokenFingerprintShould` and `SqlServerTokenFingerprintShould` bind this against real database
instances and are never skipped — the properties under test are substrate behaviour that no mock
reproduces. Each suite proves the refusal, its liveness counterpart, the database-enforced write-once,
that exactly one of two concurrently starting processes with different keys may proceed, and that the
recorded value does not vary with the ambient tenant.
`TokenBoundStoreOperationsAwaitTheFunnelTests` asserts structurally that every public operation of such a
store awaits the funnel, so an operation added later that skips the check fails the build rather than
shipping.
`DataSubjectPepperFingerprintShould` pins the derivation against vectors computed by an independent
RFC 5869 implementation, and proves two hashers with the *same* key but different constructions
fingerprint differently.

**Consumer obligation.** Treat the hashing key as a **permanent derivation parameter for the life of the
data it protects**, not as a credential to rotate. If it must change, migrate every token-keyed record
before the change: afterwards the old token cannot be recomputed from anything that remains.

**Known gap — this covers RECORDS, not key NAMES.** A per-subject encryption key is named by a handle in a
key vault, which has nowhere to hold a fingerprint beside it. So personal data already encrypted under a
handle derived from the old token function remains undecryptable, and no check reports it. A consumer told
"a changed hashing key is detected" and given "detected for records only" has been misled by omission,
which is why it is stated here. A purely in-memory store records no fingerprint either, and needs none:
its records do not outlive the process, so no later process can be orphaned by them.

## How it is achieved

- **One derivation point per store.** Each store exposes a single private ambient-scope property, and
  every tenant-facing statement reads it. Nothing binds a tenant by hand, so there is no per-call-site
  opportunity to bind a nullable value and produce a predicate that silently matches nothing.
- **Deployment mode decides the shape**, and it is read from the multi-tenancy configuration rather than
  inferred from whether a tenant context is registered — the framework always registers a single-tenant
  default, so presence would make every deployment look multi-tenant and strand existing rows.
- **The capability marker cannot be separated from the dependency.** Stores register through the
  tenant-scoped registration seam, which resolves the tenant context itself and hands it to the factory.
  A store built without it is inexpressible through that seam, so a store cannot carry a truthful-looking
  isolation marker while never having received the dependency.
- **The startup check fails closed.** Both contracts are in the set the multi-tenancy registration
  verifies, so a multi-tenant host registering an unscoped implementation fails at startup rather than
  leaking at runtime.

### Failure reporting is discriminable

**A caller can tell "this erasure request is already stored" from every other reason a save can fail, by
exception type alone, and without referencing a database provider.**

`SaveRequestAsync` raises `DuplicateErasureRequestException` when — and only when — a request with that
identifier is already stored; `SaveCertificateAsync` raises `DuplicateErasureCertificateException` on the
same terms. Every other terminating condition carries its own type, and the one most easily mistaken for a
duplicate sits outside the `InvalidOperationException` hierarchy altogether:
`ErasureStoreNotProvisionedException` for a schema that is absent or missing columns the store binds,
`TenantRequiredException` for an unresolved ambient tenant, `ObjectDisposedException` for a disposed store.

The distinction is load-bearing, not cosmetic. The readings demand opposite responses: "already stored"
means the request is safe and the caller should stop, while every other condition means nothing was stored
and the caller must re-file. A caller that cannot tell them apart, and takes the first reading, silently
discards erasure requests — and an erasure request is a data subject's exercise of a statutory right, so
nothing downstream reports the loss.

`GetStatusAsync` and `UpdateStatusAsync` stay total over lookup: a request that is not there is reported
as `null` and `false` respectively, never as an exception. The only condition under which they do not
return is a store whose schema cannot answer at all.

### Schema provisioning is settled at startup, not on the write path

**A host whose erasure schema is absent or stale fails to start, rather than failing one erasure request
at a time.** Each provider store contributes an `IErasureSchemaValidator`, and the hosted service
registered alongside it verifies every one during startup. Provisioning is a property of the deployment,
so it is checked once, where the fault is attributable — not on the path of a data subject's request,
where it is not.

A first-use check remains inside each store as the fail-closed floor for consumers that never run that
hosted service: a store constructed directly, or a serverless host with no startup pipeline. It raises the
same provisioning type, so the floor and the startup check report the same condition the same way.

## Consumer obligations

- **Remove a retention declaration by WITHDRAWING it first, then deploying.** Deleting a declaration
  from your code without an administrative withdrawal leaves the deployment's record holding it, so every
  instance holds fewer declarations than the record and **all erasure for that tenant stops — permanently,
  with no deploy that can fix it**, because the record only grows. The withdrawal is the one supported way
  to shrink it. This obligation is easy to reach by editing options, which is why it is stated first.
- **Never re-declare a pair that has been withdrawn.** A withdrawal tombstones the pair and the tombstone
  occupies the key, so a later declaration of the same `(tenant, aggregate type)` is silently dropped and
  the record keeps reading as withdrawn. A new obligation over the same data takes a NEW aggregate type
  name. Without this, a deliberate re-declaration and a stale instance are indistinguishable in every
  readable variable, and the two call for opposite actions.
- **Quiesce erasure execution across a deploy that ADDS a retention declaration.** Declarations live in
  your code and are read into each instance's own registry at construction, so during a rolling deploy an
  instance running the previous version holds a smaller set and will erase a newly-retained type as though
  no declaration existed — irreversibly, and certified Completed, because by its own view it was right.
  Stop the erasure scheduler across such a deploy, or ensure every instance holds the new declaration
  before any instance serves. Adding a declaration is the only trigger: removing one, or deploying
  anything else, is not. A single-instance deployment cannot reach it. **This obligation survives the
  deployment-wide record described in the guarantee above**, which narrows the window and cannot close it.

- **Set the ambient tenant; do not rely on the argument.** Scope comes from the ambient tenant context.
  The `tenantId` parameter can narrow a result but cannot select a tenant.
- **Always supply a tenant when checking legal holds in a multi-tenant deployment.** Omitting it widens
  the check to estate-wide holds, which is safe but broader than you probably intend, and is reported at
  warning level when it changes the outcome.
- **Do not scope the background sweeps.** Expiry of holds and draining of scheduled erasure requests are
  estate-wide by design. Scoping them to one tenant would stall erasure for every other tenant and make
  expired holds permanent.
- **Single-tenant deployments need no action for the row-level tenant term.** It applies only when
  multi-tenancy is configured; existing rows are untouched and no migration is required.
- **Record a consumer-performed destruction under the handle your envelopes NAME.**
  `IKeyDestructionLedger.RecordDestroyedGenerationAsync` requires the handle as well as the generation, and
  the read asks about the handle the envelope carries. A destruction recorded under a different spelling of
  the handle leaves those reads FAILING rather than reporting the erasure — the safe direction, and not the
  one you intended. There is no way to record a destruction that answers for every handle, deliberately:
  that is the shape that would let one key's destruction tombstone another's data.
- **A custom `IKeyManagementProvider` MUST mint its generations from a cryptographic random source**, never
  derive them from the handle, the data subject, a counter or a clock. `KeyGeneration.Mint` is the supported
  entrance. The ledger's composite key means a derived generation no longer causes a false erasure claim
  across handles, but a generation reused at ONE handle still would: it is how a re-provisioned key is told
  from the material that was destroyed.
- **An erasure request must name the same tenant the data was written under.** The per-subject
  crypto-shred key handle carries the tenant as part of the key's identity, so an erasure filed for tenant
  T destroys only T's key. In a multi-tenant deployment with `RequireTenant` enabled, the store records the
  ambient tenant of the call that filed the request, so establishing the tenant scope is sufficient and
  nothing further is required. With `RequireTenant` disabled, the store records the `TenantId` the request
  carries, and a request naming a different tenant from the one whose ambient scope wrote the data will
  destroy nothing while reporting a completed erasure. A request naming no tenant at all is treated as the
  single-tenant default identity, which is the identity a single-tenant write resolves.
- **Catch `DuplicateErasureRequestException`, never `InvalidOperationException`, to detect a re-filed
  request.** The base type is also raised by conditions meaning the request was *not* stored, so a caller
  branching on it treats an unprovisioned database as a request already on file and drops it.
- **Declare the retention scope explicitly.** Call `AddRetentionPolicies<T>()` for each type whose
  retention you want enforced (or `AddRetentionPoliciesFromAssembly` for a whole assembly). A contributor
  must delete only data of the types in `RetentionContributorContext.Policies`, and only records older than
  the policy's `RetentionDays` as of `AsOf`.
- **Check legal holds in your retention contributor.** The enforcement pass does not; a contributor that
  deletes a held subject's data deletes it.
- **Check a certificate's signature with `ErasureCertificateVerifier.Verify`, and treat its three outcomes
  as three different findings.** `Verified` means the claims are as signed. `SignatureMismatch` means the
  document was altered after issue — investigate the custody of the store it came from. `NotVerifiable`
  means the certificate carries no signature this framework can check, which is **not** evidence of
  tampering and must not be escalated as one: its claims were never covered, no later check can establish
  them, and re-issuing is the only remedy. A certificate issued under an earlier scheme reports
  `NotVerifiable`.
- **Do not read the certificate's version field to decide how to verify it.** The verifier takes its scheme
  from the tag and requires the signed version to agree. Selecting a scheme from a field you have not yet
  authenticated is the downgrade path this design exists to close.
- **Keep the signing key in a secret manager, and pass the issuing host's key when verifying.** Verifying
  with no key is refused rather than reported as a failure, so a missing setting cannot masquerade as an
  altered document.
- **Apply the shipped migration before deploying a build that persists the certificate payload.** On
  Postgres the certificates table gains a `payload` column; the store verifies its own schema at startup
  and fails closed if it is absent, so an un-migrated database is reported at deployment rather than on a
  data subject's request.
- **Run the host's startup pipeline in production.** Startup is where a provisioning fault is reported as
  a provisioning fault. A consumer that skips it still fails closed on first use, but learns about a
  mis-provisioned database from a data subject's request rather than from a failed deployment.

- **Something must call the erasure completion processor.** `AddErasureScheduler()` does. Without it, call
  `IErasureCompletionProcessor.CompletePendingErasuresAsync` from a timer, a scheduled job or an admin
  endpoint. Register `AddErasureVerificationService()` so it can ask the provider. A request awaiting key
  destruction that is never revisited stays in that state. It is honest, not completed.
- **Choose Azure Key Vault purge protection knowingly.** Immediate erasure there requires purge protection to
  be off and a credential with the `purge` permission. Purge protection is the vault's defence against
  accidental or malicious key deletion, and turning it off to erase sooner is a trade-off the consumer makes.
  The framework does not make it for them.

## Evidence

- **Erasure interleavings, constructed against real databases** -- `PostgresErasureConcurrencyShould` and
  `SqlServerErasureConcurrencyShould` run one shared body per property (`ErasureConcurrencyControls`) against
  the real erasure store and the real legal-hold store. The key backend is scripted, so each interleaving is
  built by a hook at the exact provider call the executor makes -- a hold placed inside the delete, a claim
  taken over inside the generation read -- and none is raced for or waited on. The arms are named in the
  sections above: a hold arriving while an erasure runs, the claim fence around each key, per-generation
  confirmation, and a recorded outcome for every enumerated handle. Every safety arm has a liveness twin
  beside it, because each of those guards is satisfied by an executor that erases nothing. Measured, not
  predicted: each guard was disabled in turn on the final code and its named arm failed on both engines.
- **The ledger row names its handle** -- `ALedgerRowNamesItsHandleShould`:
  `NotReportADestructionAtOneHandle_AsADestructionAtAnother` records a destruction at one handle and requires
  a different handle's identically named generation to report NOT destroyed, with the liveness half in the
  same arm so a ledger answering false for everything cannot satisfy it;
  `NotTombstoneAnotherHandlesCiphertext_WhenAProviderDerivesOneGenerationForBoth` asks the same question
  through the read path's own inputs, which is where a consumer meets it as a tombstone;
  `RecordBothGenerations_WhenOneHandleIsDestroyedTwice` keeps the property the generation-alone key bought,
  which keying on the handle ALONE would have lost; and `RequireAHandle_OnTheConsumerAssertedWrite` binds the
  public write's refusal of an absent handle. Per provider and against real infrastructure, the same property
  is `ErasureStoreConformanceTestKit.IsGenerationDestroyedAsync_ShouldNotReportOneHandlesDestructionForAnother`,
  run by the in-memory, PostgreSQL and SQL Server conformance suites. Measured, not predicted: keying the
  in-memory ledger on the generation alone turns three of the four unit arms and the conformance arm RED,
  while every other arm in both suites stays green -- so nothing else in the suite was covering this.
- **Cross-tenant crypto-shred isolation** -- `ATenantQualifiedSubjectKeyHandleShould`:
  `TenantBsFieldsStillDecrypt_AfterTenantAErasesTheSameSubjectId` runs the interleaving named in the
  guarantee above over the real stack -- the real keyed hasher, the real AES-GCM provider over a real
  in-memory key store, and the real erasure service writing the real destruction ledger -- and requires
  tenant B's field to still decrypt after tenant A's erasure of the same subject identifier has completed.
  `TombstoneTenantAsOwnFields_WhenTenantAErasesItsSubject` is the liveness half, without which an erasure
  that destroyed nothing at all would satisfy the first arm perfectly.
  `MintADifferentKey_ForEachTenantSharingOneSubjectId` asserts the premise separately, so that a handle
  collision and the data loss it causes are distinguishable failures rather than one aborted arm.
  `DeriveDifferentHandles_ForTenantAndSubjectSplitsThatConcatenateIdentically` binds the unambiguous segment
  composition against the collision plain concatenation would introduce, and
  `ATenantQualifiedSubjectKeyHandleShould.RefuseAnUnresolvedOwner` binds an unresolvable owner as
  INEXPRESSIBLE rather than defaulted -- a `null`, empty or whitespace tenant throws instead of folding to
  a shared handle -- and `ATenantQualifiedSubjectKeyHandleShould.KeepDefaultAndUntenantedOwnersIndependent`
  binds the default tenant and the untenanted sentinel as SEPARATE owners, so erasing one leaves the
  other's ciphertext decryptable. Measured, not predicted: a derivation that
  ignores its tenant argument turns the first and third arms RED -- the first naming tenant B's field as
  `null` -- while the liveness arm stays GREEN, because under one shared key the erasing tenant's own
  fields are still tombstoned. That is why both halves exist, and it is why a liveness-only arm could not
  have caught this.
- **Certificate integrity, claim by claim** — `EveryClaimOnTheCertificateIsSignedShould`:
  `Change_the_canonical_bytes_when_any_single_leaf_changes` varies each of the 26 leaves the payload and
  its nested records declare and requires the signed bytes to differ;
  `Cover_every_leaf_the_payload_declares` reflects the leaf set off the types and requires a mutator for
  each, so a claim added later reddens until somebody covers it;
  `Produce_identical_canonical_bytes_for_an_unchanged_payload` is the liveness half, without which a
  non-deterministic canonical form would satisfy the first arm while proving nothing.
  `Distinguish_an_absent_exemption_list_from_an_empty_one` keeps "no exemptions were claimed" and
  "exemptions were considered and none applied" as different documents, and
  `Distinguish_two_payloads_whose_claims_differ_only_in_where_a_boundary_falls` binds the collision the
  per-leaf arm structurally cannot see. Measured, not predicted: dropping one leaf of the summary from the
  canonical form turns the per-leaf arm RED naming exactly that leaf while
  `ErasureCertificateSignatureShould.Distinguish_two_certificates_that_disagree_about_what_was_erased`
  stays GREEN — which is why both arms exist.
- **Certificate verification** — `ErasureCertificateVerifierShould`: an unaltered certificate verifies; an
  altered claim, a removed exemption record and a wrong key each report `SignatureMismatch`; an earlier
  scheme's bare tag, an unimplemented scheme, a payload version disagreeing with its tag and a malformed
  tag each report `NotVerifiable`; verifying with no key is refused outright. Measured: a verifier
  returning `Verified` unconditionally turns 10 of these 14 arms RED.
- **Certificate storage round-trip** — `ErasureStoreConformanceTestKit`:
  `SaveCertificateAsync_ShouldRoundTripACertificateThatStillVerifies` signs a certificate, stores it,
  reads it back and requires it to still verify, against the in-memory store and both SQL engines;
  `SaveCertificateAsync_ShouldNotVerifyACertificateWhoseClaimsWereAltered` is its non-vacuity half. This
  is the arm the other certificate arms cannot replace — they compare identifiers, so a store dropping
  every claim satisfies all of them. Measured against a real Postgres engine: before the payload column
  landed this arm reported `SignatureMismatch` on every stored certificate.
- **Claims have somewhere to live** — `EveryPayloadClaimHasSomewhereToLiveShould`: a unit-level tripwire
  that reddens when a claim is added to the payload with no column in the SQL Server store, which restores
  from columns. It runs without a database; the conformance arm above is the real proof.
- **Retention scope** — `RetentionDeclaredScopeShould`: `NeverDeleteAnAnnotatedLoadedTypeOutsideTheDeclaredScope`
  (safety: an annotated, loaded, expired but undeclared type is absent from the policies and its record
  survives, with an in-pass control that the declared record of the same age is deleted) and
  `DeleteADeclaredRecordPastItsRetentionBound_AndKeepOneWithinIt` (liveness). Reintroducing a scan of the
  loaded assemblies turns the safety arm red; handing contributors an empty policy set turns both red.
  `FailAtStartupWhenEnabledWithNothingDeclared` pins the startup refusal.
- **SQL Server and PostgreSQL, both contracts** — `SqlServerErasureStoreTenantIsolationShould`,
  `SqlServerLegalHoldStoreTenantIsolationShould`, `PostgresErasureStoreTenantIsolationShould`,
  `PostgresLegalHoldStoreTenantIsolationShould`: tenant-isolation suites run against real containers, with
  safety arms (a tenant that owns nothing must read nothing) and liveness arms (the owning tenant must
  read its own row — a store that returns nothing to everybody passes safety trivially).
- **Capability transparency through the encrypting decorator** —
  `EncryptingDecoratorCapabilityTransparencyShould`: `ForwardTheStoreShapeCapability_ToACapableOutboxInner`
  pins that a delete-on-sent inner still reports that it does not track sent messages once wrapped, and its
  twin `NotAdvertiseTheStoreShapeCapability_OverAnInnerThatLacksIt` pins that an inner which reports nothing
  resolves to nothing rather than to a decorator-supplied default. The payload-bearing capabilities are
  covered separately by `EncryptingOutboxStoreCapabilitySafetyShould`, whose
  `ResolveEveryPayloadBearingCapability_AsAMediatingView_NeverTheRawInner` is the arm preventing a
  capability from becoming a way around the encryption, with
  `ResolveWrappedCapabilities_ToAWorkingMediatingView_OverACapableInner` as its liveness arm.
- **Non-vacuity:** the safety arms were verified RED against a one-token revert of the deployment-mode
  flag, and the read/mutation asymmetry against a revert of the mutation predicate to the read form. Both
  cycles rebuilt the implementation and test projects explicitly; a run against a stale binary proves
  nothing.
- **Encrypt idempotence across a failed write** — `EncryptIsIdempotentAcrossAFailedAppendShould`: the
  safety arm fails the first write, retries the *same* instance as a caller would, and asserts the value
  decrypts in a single pass to the subject's original data; it asserts the retry actually happened, so a
  double that never throws cannot make the arm vacuous. Two liveness arms carry the weight here — an
  ordinary first write must still encrypt, and an **unmarked** legacy value must still be encrypted rather
  than skipped — because a guard that skipped everything would satisfy the safety arm while persisting
  personal data in the clear.
- **Duplicate discrimination, both SQL providers, real containers** — `PostgresErasureDuplicateTranslationShould`,
  `SqlServerErasureDuplicateTranslationShould`, `InMemoryLegalHoldStoreDuplicateSignalShould`: a genuine duplicate must raise the
  specific type and preserve the provider's own exception as its inner exception (liveness), while a
  provider failure that is not a uniqueness violation must not be translated at all (safety). The paired
  arms fail both a blanket catch and a filter narrowed until it never fires.
- **Provisioning faults, both SQL providers, real containers** — `PostgresErasureProvisioningFaultShould`,
  `SqlServerErasureProvisioningFaultShould`: an unprovisioned store must raise the
  provisioning type, and that type must not be assignable to `InvalidOperationException` (safety), while a
  provisioned store must still start and still store (liveness). The startup arms resolve the hosted
  service through the real registration path rather than constructing it, so a registration that
  contributes no validator fails rather than passing quietly.

- **SOC 2 attestation: NO EVIDENCE EXISTS, and the distinction matters.** No conformance arm, unit test
  or governance check RED-detects a report that asserts a verdict on a criterion nothing assessed. This
  is **not** the ordinary "unverified" case — a guarantee we believe and have not yet proven. It has been
  **measured false**: the behaviour described under the attestation guarantee above was reproduced by
  reading the enumeration and aggregation paths, and the affected set is the default configuration rather
  than an exotic one. Treat every statement a generated report makes about an unassessed criterion as
  unsupported until an arm exists that fails when the report asserts one. **Do not cite this subsystem's
  reports as evidence of coverage.**

- **Two Azure Key Vault versions of one key can share a number.** The number is 31 bits of a hash of the
  version identifier, so a collision is possible, though unlikely. A lookup of a shared number is refused
  rather than answered about the wrong version, and a wrapped envelope is unaffected because it records the
  versioned key URI. A caller that stores only the number cannot resolve either version by it; rotating the
  key and re-encrypting under the new version removes the ambiguity.
- **`MultiRegionKeyProvider.SyncKeysToRegionAsync` copies no key material.** A wrapped data key can be
  unwrapped in the secondary region only if the two regions share the wrapping key (for example a
  multi-region KMS key); the provider routes the call, it does not replicate keys.
- **Erasure completeness is established, not merely uncontradicted.** An erasure is reported `Completed`
  only when the `[PersonalData]` annotation scan that underwrites its coverage **actually ran to
  completion**. The scan reports whether it was established alongside what it found, and an unestablished
  scan blocks completion rather than contributing an empty set of gaps.

  The distinction is the guarantee. The uncovered-annotated set is derived from the categories the scan
  returned, so a category the scan never observed is absent from that set for exactly the same reason a
  properly covered one is — making a narrowed scan and a clean one the same observation. That is the state
  a trimmed or ahead-of-time host produces, where whole-domain reflection cannot see what the trimmer
  removed, and reading it as coverage is a certificate attesting to an absence of evidence.

  Enforced at the value set rather than by inspection: the scan result carries its own establishment, so a
  caller cannot obtain the categories without it. Locked by
  `ErasureCoverageGateShould.RefuseToCompleteWhenTheAnnotationScanWasNotEstablished`, with
  `StillCompleteOnAnUnestablishedScanWhenErasureIsCryptoShredOnly` as its liveness partner and
  `ReflectionAnnotationScanReportsEstablishmentShould` binding the producer, so the flag cannot be
  satisfied by a scan that never sets it.

  **Consumer obligation.** Crypto-shred-only erasure is exempt, because coverage there is established by
  destroying the key rather than by locating annotated data. Every other configuration must run erasure on
  a host where reflection over the domain model is available; this is an administrative compliance path,
  not a hot path.

## Known gaps

These are stated because a guarantee with no enforcing test is documented, never asserted.

- **Scheduled key rotation is not coordinated across instances.** `KeyRotationService` allows one rotation
  pass at a time within a process and takes no lock another instance can see. Two instances that both run
  it list the same due key and each ask the key provider to rotate it, so one due key can gain two new
  versions in one interval; whether the second request is refused is the provider's behaviour, not this
  package's. **Consumer obligation:** run the rotation service on one instance, for example behind leader
  election or by enabling it on one instance only.

- **A snapshot outside the registered snapshot store is not erased, and the request can still complete.**
  That is a snapshot a host's own snapshot manager wrote somewhere other than the store it registered, and
  a snapshot saved by a writer that was already in flight when the delete ran. The second is refused on
  read by the repository but stays at rest. Neither is encrypted per subject, so key destruction does not
  cover either.
- **A legal hold cannot recall a destruction already sent to the key provider.** The hold is read before
  every key, after the last key, before any outcome and before the confirmation pass completes, so no clean
  erasure is certified over a hold that could have been read. Where the hold store and the erasure store are
  one database a hold that commits before a key's decision also blocks that key. What remains is the key
  whose decision committed first: it is destroyed, the provider cannot roll it back, and the request ends
  naming it. **Consumer obligation:** if a hold may be placed against a subject whose erasure is already
  running, treat the handles named on the request as gone; no replay restores them.
- **Where legal holds and erasure requests live in different databases, nothing orders a hold placement
  against a key's destruction decision.** A hold committed between a key's hold read and its decision does
  not block that key. This is the declared-absent capability described above, not an error.
- **One call to the key provider can follow a lost claim.** An executor whose claim a successor takes after
  it staged a key and before it destroyed that key still destroys it. It stops there, the outcome is
  `Superseded` and names the key, and the destruction is recorded by the run that performed it.
- **A handle re-provisioned between a scheduled destruction and its confirmation cannot be confirmed on the
  Vault, Azure Key Vault, AWS KMS and multi-region providers.** They do not answer per generation, so the
  handle ends `CannotBeConfirmed`, the request `PartiallyCompleted`, and the staged generation is not on the
  destruction ledger even where it is in fact gone. Reads of data under that generation fail.
- **A scheduled destruction cancelled at the provider ends the request; it is not destroyed again.** The
  confirmation pass finds the staged generation at its handle with a status other than pending destruction,
  records the handle `DestructionCancelled`, and the request ends `PartiallyCompleted` naming it
  (`EndARequestNamedWhenItsScheduledDestructionWasCancelledAtTheProvider`). The material stays live until a
  new erasure request for the subject destroys it. This rests on the key provider never reporting material
  that is still scheduled for destruction as active; a provider that did would have its ordinary wait read as
  a cancellation.
- **A staged handle the provider reports nothing at, on a provider that cannot report destruction status,
  cannot be settled.** It is recorded `CannotBeConfirmed` and the request does not complete
  (`GiveAStagedHandleAnOutcomeWhenItsDestructionCannotBeConfirmed`). This is what remains of the
  lost-evidence case when the executor crashed, rather than lost its claim, between the destruction and its
  record.
- **A handle whose material was already deleted-but-recoverable, with no generation staged by any erasure of
  the subject, can never have a destruction record.** It is recorded `CannotBeConfirmed` and the request does
  not complete; reads of data under it fail once the provider purges it.
- **Retention enforcement is not hold-aware.** No legal hold blocks a retention deletion unless the
  contributor performing it checks one. The built-in outbox and inbox contributors delete messaging records
  by age and do not check holds.
- **Key confirmation is proven against provider test doubles, not live key stores.** The arms drive the real
  providers with faked SDK clients: the Key Vault `KeyClient`, the AWS KMS client and the Vault Transit engine.
  Whether a live vault answers a purged key with 404 on its deleted-keys collection, whether AWS removes a
  deleted key's alias, or whether Transit's delete really leaves no recoverable copy, is taken from the
  providers' published behaviour and is not verified here.
- **A key provider that does not implement `IKeyDestructionStatusProvider` leaves erasures waiting
  indefinitely.** This is the safe direction: such a provider is never confirmed early, but an erasure that
  destroys its keys never completes. The startup Warning is the only signal.
- **Records affected are not carried across the wait.** A request completed at confirmation records the
  keys it confirmed and zero records affected, and its certificate says so in a warning. The counts from
  execution are in the request's message.
- **The confirmed key set is re-derived at confirmation, not recorded at execution.** It is the subject key
  plus every key the inventory associates with the subject at that time, by logical name. A host that confirms
  without the data-inventory wiring the executing host had, or an inventory that forgets a location, shrinks
  that set to the subject key, and a location key still pending destruction would then go unchecked. Closing
  this requires recording the scheduled keys' provider identities durably when the request enters
  `AwaitingKeyDestruction`, which is an erasure-store change not made here.
- **A name that stops resolving is read as destroyed.** Confirmation asks by alias or key name. If an alias is
  deleted by hand while its CMK is still pending deletion, or a Key Vault key is in neither collection
  mid-recovery across all three reads, confirmation can succeed early. Recording provider identities (above)
  closes it.
- **A key re-created under its id leaves the request waiting indefinitely on a provider that answers neither
  per generation nor for the handle.** A scheduled key that is cancelled or recovered is detected (above). If
  the subject key is re-created under its deterministic id by a later encryption, the provider never reports
  the handle destroyed. The request stays `AwaitingKeyDestruction`, visible but with no deadline and no
  transition to a failure state.
- **Confirmation needs an ambient tenant under multi-tenancy.** Listing waiting requests is tenant-confined,
  so a background pass with no tenant cannot find them; the host must drive the processor per tenant. The
  scheduled-execution pass has the same property today.
- **The scheduler's reset is still a read followed by a write.** The guard above removes the observed
  interleavings, but a store-level conditional transition is what would make it atomic.
- **The annotation scan cannot detect a trimmer that removed annotations without raising.** Establishment
  is cleared when reflection is unsupported, when an assembly's types cannot be loaded, and when an
  attribute read throws. A host that trims annotations away *silently* — leaving a scan that runs cleanly
  over fewer members — is not distinguishable from inside the scan. The published contract for such a host
  is therefore the exemption above, not a detection.
- **The producer's negative paths are unproven.** The arm binding the scan establishes the positive
  direction in a just-in-time host. The ahead-of-time case is a different publish mode, and the two
  skip paths need an assembly whose types deliberately fail to load; neither is reachable from the
  existing suite.

- **PostgreSQL is fixed but unverified.** The structural change is in place, but no test runs against a
  real PostgreSQL server, so nothing would RED-detect a regression there.
- **Two safety arms are not proven non-vacuous.** The arms covering a caller who names another tenant
  pass under the mutant for an incidental reason — the seed row carried no tenant before the fix, so the
  named-tenant filter matched nothing either way. They bind the contract going forward; they are not
  evidence that it was broken before.
- **The in-memory store has no schema, so the provisioning guarantee is vacuous for it.** It cannot be
  mis-provisioned and contributes no validator; the guarantee binds the SQL providers only.
- **The data-inventory store is a different contract and is not covered by this document.**
- **The audit store and the general compliance store hold tenant-owned rows and are neither verified nor
  covered by the startup check.** They are excluded deliberately rather than gated blind: failing a host
  closed on a store whose isolation has not been demonstrated would trade a real outage for an unproven
  guarantee.
  The general compliance store — consent records, erasure logs and subject-access requests — ships in exactly
  two implementations, enumerated here because the guarantee above does not cover them: a Postgres store in
  `Excalibur.Compliance.Postgres` and a MongoDB store in `Excalibur.Compliance.MongoDb`. There is no
  in-memory implementation of this contract, and after the provider split **this package ships none of them**,
  which is what keeps the MongoDB and Postgres drivers out of a consumer that uses neither. The split moved
  assemblies and changed no behaviour: the tenant term each store binds is unchanged by it. Both stores
  partition by tenant — the tenant participates in the MongoDB document key and in the Postgres uniqueness
  constraint, so it is the upsert conflict target rather than a filter applied afterwards — but neither is
  exercised against a real server here, so that is described, not asserted.

### Erasure certificate and data-location registry — known gaps

- **No annotation registers a data location.** `[PersonalData]` classifies a property; it carries no
  table and no field, so nothing derives a data location from it. Registration is an explicit call to
  `IDataInventoryService.RegisterDataLocationAsync`, which means a certificate covers exactly the
  locations a host registered. Personal data in a store the host annotated but never registered is not
  erased, and nothing on the certificate distinguishes that from a store that held nothing.
- **A contributor's report is recorded, not verified.** A registered location is discharged when a
  contributor says it took responsibility for that table-and-field pair and resolved it — including
  resolving it as "there was nothing here". The framework does not re-read the store to check. This is
  why `Verification.Verified` is `false` on a certificate whose erasure was discharged by record
  deletion: the certificate says plainly that the framework verified nothing itself.
- **A completion refused because the request moved is reported as a not-found request.** The store
  refuses to stamp `Completed` over a status that took the request out of the run, and says so in the
  message — but it raises the same exception type it raises for a request that does not exist. A caller
  that branches on the type alone cannot tell "a legal hold stopped this" from "no such request".
