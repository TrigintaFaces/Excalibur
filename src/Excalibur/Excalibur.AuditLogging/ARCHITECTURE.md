# Architecture — Excalibur.AuditLogging

## Which event-driven pattern this is

EVENT SOURCING, OF THE AUDIT TRAIL ITSELF. An audit record is an immutable fact, never updated, and the
sequence of records IS the state -- there is no separate aggregate the log is derived from. The hash chain
is what makes that sequence the authority: a record cannot be altered or removed without breaking it.

It is NOT event notification: the records are not published to tell anybody anything, they are retained as
evidence and read by an auditor. Consumer obligation follows from that -- a reader must enumerate, never
sample, and must treat a verification failure as evidence of tampering rather than as a transient error.


> **Guarantee contract for the tamper-evident audit trail.** This document is the source of truth for
> *what `VerifyChainIntegrityAsync` establishes, what it does not, and which providers establish it
> today.* It is a contributor + integrator reference. Keep it current: any change to a hashing,
> chain-writing, or verification path updates this file, verified at architectural review.
>
> **Read the provider table before relying on the guarantee.** The guarantee below is the contract the
> subsystem is written against. It is **not** uniformly delivered — the table states, per provider, which
> half is implemented. A provider that implements one half is not "mostly tamper-evident"; it is blind to
> an entire class of tampering, and this document exists to say which class.

## The guarantee

Audit records are **tamper-evident**: an alteration of the stored trail is *detected*, after the fact, by
a verification pass. Tamper-evidence is not tamper-*proofing* — nothing here prevents a writer with
database access from altering rows. It establishes that the alteration cannot pass verification unnoticed.

Tamper-evidence requires that **two distinct properties** hold, D1 and D2 below. They are established by a
single keyed check rather than by two — the MAC covers the record's contents *and* its predecessor's tag
together — but they are stated separately because they fail separately, and a store that establishes one
while omitting the other is blind to a whole class of tampering rather than partly covered. D3 is a third,
narrower check over a value the MAC does not cover. Each is stated so that it can be falsified by a test:

| # | Detection | Falsifiable statement |
|---|---|---|
| **D1** | **Content integrity** | For every record in scope, the stored keyed MAC verifies against that record's **live, re-canonicalized fields** together with its **stored prior tag**. Alter any integrity-covered field of a stored record and verification reports a violation naming it. |
| **D2** | **Chain linkage** | For every record in scope, the stored keyed MAC verifies against the tag of the record **actually preceding it in the store** — not against the predecessor the record itself names. Both edges of the range are pinned the same way: the first record against the record immediately preceding the range, or as the partition's genesis; the last record against the record immediately following the range, where one exists. Insert, delete, or reorder a record within the range, or delete records from either end of it, and verification reports a violation. |
| **D3** | **Stored linkage agreement** | For every record in scope, the prior tag stored on the record equals the tag of the record actually preceding it. Alter that stored value alone and verification reports a violation naming the record. |

### Neither detection alone is tamper evidence

This is the sentence the rest of the document exists to carry.

**D1 without D2 cannot detect a deletion.** A record's tag is computed over the tag of whatever preceded it
at the moment it was written, and that same value is *copied* into the record's own row. Verify each record
against the copy and every survivor of a deletion still verifies: the copy names a record that is gone, and
nothing in the surviving row says so. D1 examines each row in isolation, and there is no isolated row in
which a deletion is visible. A store implementing only D1 will report `Verified` over a trail from which
records have been removed.

**Linkage without D1 cannot detect a mutation.** This is why D2 is a keyed check and not a comparison of
two stored values. A store that established linkage by comparing each record's stored prior tag against its
predecessor's stored tag would be comparing a stored hash to a stored hash: neither value is recomputed from
the record's live content, so altering a covered field without touching either column leaves every link in
agreement, and the store reports `Verified` over a trail whose contents have been rewritten. That shape is
rejected here — D2 verifies the MAC, which is recomputed from the live record every time.

The two failure modes are disjoint. Establishing one property and calling the result tamper-evident
overstates the guarantee by exactly the class of attack the other one covers.

**D3 is not what detects deletion, and must not be mistaken for D2.** The stored prior tag is a *copy* of a
MAC input, not the input itself. Altering the copy moves nothing the MAC covers, so comparing the copy proves
nothing about the chain, and a store that performed only that comparison would be implementing D2 in name
alone. Deletion detection comes entirely from verifying each record against the predecessor actually present.
D3 exists for a narrower and real reason: the stored value is read by auditor-facing exports, and a value
nothing verifies is a value that can be rewritten for free. Before D3, altering it was invisible to
verification while remaining visible to whoever read the export.

**The same comparison also does a second job, and previously did only that one.** Once D2 reports a break,
comparing the record's stored claim against the predecessor actually present is what separates a record whose
*contents* were rewritten from a record whose *predecessor is missing* — a distinction the MAC alone cannot
draw, because it covers both together, and one a reader needs because the two call for different responses.
That classifying role came first. What D3 adds is running the comparison on every record rather than only
after a failure, which turns a classifier into a check: a classifier reached only after a break can say
nothing about a trail where the only thing altered was the value it reads.

### Scope is part of the result, and must be named

A verification result is meaningless without knowing what it examined. Two scopes are coherent, and the
providers below do not agree on which they use:

- **Estate-wide** — every record in the time range, across all tenants and applications.
- **Ambient tenant partition** — only records belonging to the caller's ambient tenant.

**Scope must match the chain partition, or D2 produces false violations.** A store that writes one chain
per tenant but verifies estate-wide will order records from interleaved chains together, compare each
record's prior tag against a neighbour from a *different* chain, and report tampering on a trail that is
intact. The converse — verifying a narrower scope than the chain partition — cannot produce false
violations, but slices the chain, which is what makes the boundary anchoring in D2 load-bearing.

### Three outcomes, not two

Verification reports `AuditIntegrityOutcome`: `Verified`, `ViolationsDetected`, or `NoEventsInScope`.

**`NoEventsInScope` is not a pass.** An operation that examined no records has attested nothing. A window
that is unexpectedly empty may itself be evidence that audit records are not reaching the store — the
condition a compliance reader most needs to see. Collapsing it into `Verified` puts an unearned assurance
in front of an auditor, and the result type makes that collapse unrepresentable: `Verified` rejects a
count below one, so a successful verification over zero events cannot be constructed.

### A log that is being written verifies clean, and the result says how far it looked

The window a caller asks for is a request. `IAuditLogger.VerifyIntegrityAsync(start, DateTimeOffset.UtcNow)`
is the ordinary call — the SOC 2 audit-log control makes it on every run — and on a deployment that is
writing audit records while it runs, the present instant is not a place the log has stopped. Four
statements hold for the SQL Server and PostgreSQL stores, and each is stated so a test can falsify it:

| # | Property | Falsifiable statement |
|---|---|---|
| **L1** | **One chain, many writers** | However many application instances append to one chain partition at once, every committed record names the record committed immediately before it in that partition. Two instances that both read the same head cannot both append to it: the second is refused by the database, signs its record again over the head the first one left, and offers it again. Write a chain from two instances with the second starting between the first one's head read and its insert, and verification reports `Verified`. |
| **L2** | **A verification never accuses a write in progress** | A verification that runs while records are being appended — including one whose reads straddle the commit of a record that had already taken a position inside the range — reports `Verified` on a log nobody altered. Hold a verification at any one of its reads while an append completes behind it, and the result is `Verified`. |
| **L3** | **The result states what it examined** | A result other than `NoEventsInScope` carries `FirstSequenceNumber`, `LastSequenceNumber` and `CoveredAsOf`. Every record committed before `CoveredAsOf`, at a position from the first to the last, in the chains the store verifies, was examined. A record appended after the verification began lies beyond `LastSequenceNumber` or was committed after `CoveredAsOf`, and is not attested. |
| **L4** | **Partitions are exact** | Two application names that differ only by letter case, or only by a trailing space, are two chains on both engines, on write and on read. |

**What a clean result attests to, in one sentence:** that no record at a position from
`FirstSequenceNumber` to `LastSequenceNumber`, as committed before `CoveredAsOf`, was altered, removed,
inserted or reordered — and, where a record follows that range in its partition, that none was removed
from the end of it.

**What it does not attest to**, and no reading of the result may supply:

- **Records appended after the verification began.** They are the next verification's.
- **That `LastSequenceNumber` is still the end of the log.** Remove the newest records of a chain together,
  with nothing written after them, and nothing remains that names them: the removal cannot be told from
  records that were never written. Comparing the last position in two successive results does not detect
  it either, because writes that resume after such a removal take higher positions and the next result
  reports a later last position than the one before. See the known gap below for what does detect it.
- **Records removed by retention.** See the known gap below: a verification whose range reaches back to a
  chain's oldest surviving record reports a violation there after retention has removed that record's
  predecessor.
- **Records written by other chains than those the store verifies.** `InMemoryAuditStore` verifies the
  ambient tenant's chain only, so its positions describe that chain's records.

**What each kind of tampering produces**, on both SQL stores, with the record named in
`FirstViolationEventId`:

| Done to the stored log | Reported as | Record named |
|---|---|---|
| A covered field of one record rewritten | integrity tag mismatch | the rewritten record |
| One record removed from inside the range | chain link broken | the record that followed it |
| Two records exchanged in write order | chain link broken | the first record now out of place |
| The last records of the range removed, a later record surviving | chain link broken, at the record following the range | that following record |
| The newest records of a chain removed, nothing written after them | **not detected** | — |

## The enumeration guarantee

Reading the trail is a separate guarantee from trusting it, and the two fail separately. A verification
pass establishes that what you read was not altered; it says nothing about whether you read all of it. An
export that silently omits records is the worst failure available here, because the omission is invisible
from outside — a short answer and a complete one look identical to the caller. So the query contract is
stated in the same falsifiable terms as D1–D3:

| # | Property | Falsifiable statement |
|---|---|---|
| **E1** | **Completeness, exactly once** | A full enumeration — from no token, until a page returns no token — yields every record matching the query that was committed before the first page was read, each **exactly once**. Drop a record, return one twice, or stop early, and the conformance arm fails. |
| **E2** | **Termination is signalled, never inferred** | The enumeration continues while, and only while, a page carries a continuation token. A page may hold fewer records than requested — or none at all — and still continue. A caller that stops on a short page loses records. |

### What a STORE owes the enumeration, and what the framework no longer trusts it for

A store is a pluggable provider, so E1 and E2 rest on code the framework does not own. Two obligations,
and the framework is defensive about exactly one of them because the other cannot be made safe at the
boundary:

1. **Return no token when the enumeration is exhausted.** A **blank** token — empty or whitespace — is
   normalised to none, so returning `""` to mean "no more pages" is safe rather than catastrophic. This
   is not courtesy: without it, every drain loop spelled `while (token is not null)` treats an empty
   string as a position and never terminates. Measured here before it was normalised: **68 GB of working
   set at 92% CPU over eighty minutes**, with no exception, no timeout and no log line — the only symptom
   was a machine out of memory, in a process nobody was watching.
2. **Advance.** Each non-final page returns a token that positions the *next* page. A store that reissues
   a token it has already issued cannot be rescued by normalisation — the value is well-formed — so the
   framework's own drains detect the repeat and report it instead of waiting. Verification reports it as
   a Critical failure rather than throwing, because a compliance read that dies on a provider defect is
   less useful than one that names it.

**A caller writing their own loop gets the first protection and not the second**, which is why the first
lives in `AuditPage` rather than in each loop: normalisation at the boundary reaches every loop ever
written against this contract, including the ones outside this repository.

### A limited query reads only as far as its limit

The security event bridge (`SqlSecurityEventStore.QueryEventsAsync`) applies a severity filter the audit
store has no column for, so it filters after reading. It filters each page as it arrives and stops once it
holds the caller's `MaxResults`; it does not stop at a page the filter emptied, and it runs to an absent
token when the store holds fewer matches than the limit. The rows returned are the first `MaxResults`
matches in page order. Memory and pages read are therefore bounded by the limit and by how sparse the
matches are, not by the size of the matching set.

Evidence: `SecurityEventExportPagingShould` (one page for an unfiltered limit; four pages when three are
emptied by the filter; every page when the store holds fewer than the limit), resolved through the
production registration over a faked audit store. The emptied-page arm is mutant-proven.

### A security event query returns only security events

The audit store is shared with every other audit writer, and a security event query with no event type asks
it for every record in range. The bridge stamps a severity entry on every record it writes and skips any
record without one, so an ordinary audit record is never rendered as a security event.

Evidence: `SecurityEventQueryOverASharedAuditStoreShould`, through the production registration; it fails
with the skip removed.

### The set is closed at the first page

E1 is scoped to records committed **before the first page was read**, and that bound is deliberate. A page
is served against a watermark captured when the enumeration opened, so records written while the caller is
still paging are **not** in the set. This is what makes exactly-once achievable at all: an enumeration whose
set grows underneath it cannot promise either completeness or termination, because every page can admit new
work. Records written after the first page are picked up by running a later enumeration as an explicit
delta — the caller chooses when, and knows which bound they asked for.

### Why there is no skip count

An offset names a **count of rows to step over**, so it is defined relative to whatever the set contains at
the moment the page is served. Insert or purge a record below the cursor between pages and every later row
shifts: the same record is returned twice, or never, and nothing in either result says so. The direction of
the error depends on the sort, which makes it reproducible in neither direction.

A continuation token names a **position** instead, which no other writer can move. That is the whole reason
the offset was removed rather than kept alongside: an unsound mechanism left reachable is a mechanism a
consumer will reach.

### The chain's order and the page's order are NOT the same order

This is the one property here that is counter-intuitive, and it is load-bearing for anyone re-verifying an
export.

| concern | sorts on | why |
|---|---|---|
| **chain linkage** (D2, D3) | `sequence_number` alone | the chain is linked in the order records were **inserted**; that is what a predecessor *is* |
| **paging** (E1, E2) | `timestamp`, then `sequence_number` | a caller asks the trail *when* something happened, and the timestamp is caller-supplied |

Both orders are total, which is what each mechanism needs — but they are **different orders**, because
`Timestamp` is supplied by the caller and may be earlier or later than that of the record inserted before
it. A keyset cursor must therefore name the composite `(timestamp, sequence_number)`: a cursor on the
sequence alone, over a timestamp-ordered page, skips every record whose sequence is lower than the page's
last but whose timestamp is higher. That shape is reachable on the first retried or batched write, not
only in theory.

**So a paged export is not the chain in linkage order.** Do not re-derive linkage from the order pages
arrived in; verify through the store's own verification pass, which reads the chain's order directly.

### Sequence numbers have permanent gaps, and a gap is NOT evidence of deletion

`sequence_number` is a `BIGSERIAL` on PostgreSQL
(`src/Excalibur/Excalibur.AuditLogging.Postgres/Scripts/001_CreateAuditSchema.sql:18`) and a
`BIGINT IDENTITY(1,1)` on SQL Server
(`src/Excalibur/Excalibur.AuditLogging.SqlServer/Scripts/001_CreateAuditSchema.sql:27`). Both are
**non-transactional by design**: a number drawn by a transaction that then rolls back is consumed and never
reissued, and SQL Server's identity cache can additionally skip a block after an unclean shutdown. The
counter is also **one counter per table**, shared by every tenant and application in it, so any single
partition sees the numbers drawn by the others as gaps in its own run.

Consequently:

- **A gap is normal.** It means a write was attempted and not committed, or another partition wrote, or the
  server restarted. It does not mean a record was removed.
- **Deletion is still detected** — by linkage (D2), which compares each record against the record *actually*
  preceding it, not by contiguity of the numbering. That is why D2 is stated over the store's real
  predecessor rather than over `sequence_number − 1`.
- **An auditor must not treat the numbering as a count.** Reading a gap as a deleted record produces a false
  accusation; expecting contiguity and finding it produces no additional assurance.

## How it is achieved (the seam)

1. **Canonicalize** — `AuditEventCanonicalizer.Canonicalize`
   (`src/Excalibur/Excalibur.AuditLogging/AuditEventCanonicalizer.cs:33`) renders the integrity-covered
   fields to deterministic, length-prefixed, version-stamped bytes. Seventeen fixed fields plus metadata,
   ordered by key. `TenantId` is covered, so a record cannot be moved between tenants without breaking
   its tag. Fields outside this set are **not** covered and their alteration is not detected.
2. **Tag on write** — `IAuditIntegrityStrategy.ComputeTagAsync`
   (`src/Excalibur/Excalibur.AuditLogging.Abstractions/IAuditIntegrityStrategy.cs`) computes a keyed HMAC
   over the canonical bytes concatenated with the length-prefixed prior tag, emitted as `v1:{keyId}:{mac}`.
   The signing key lives outside the audit store. Key acquisition **fails closed**: there is no unkeyed
   fallback, so a store cannot silently degrade to a forgeable tag.
3. **Chain on write** — each store reads the current head of the chain partition and passes its tag as the
   prior tag, so the new record's MAC is bound to its predecessor. **The head is read from the partition the
   row is written under, never a different one.** Under an ambient tenant that is the ambient tenant: an event
   naming no tenant is written there, and an event naming another tenant is refused with
   `InvalidOperationException`, because writing it would put a row into another tenant's trail. With no tenant
   in force the event's own tenant is its partition. (`BindToAmbientTenant` in `SqlServerAuditStore` and
   `PostgresAuditStore`; evidence: `SqlServerAuditStoreIntegrationShould.Refuse_an_event_naming_a_tenant_other_than_the_ambient_one`,
   `PostgresAuditUntenantedRangeVerificationShould.ChainEventsLoggedForATenantFromAnUntenantedJobIntoThatTenantsTrail`.)
4. **Verify (D1)** — the store reloads the records in range, re-canonicalizes each one's **live** fields,
   and calls `VerifyAsync`
   (`src/Excalibur/Excalibur.AuditLogging.Abstractions/HmacAuditIntegrityStrategy.cs:55`) with the
   record's stored prior tag and stored tag. Comparison is constant-time; a missing, malformed, or
   unknown-key tag is a violation, never a pass.
5. **Verify (D2)** — the walk carries the prior tag forward from the record that actually precedes each
   record, seeded at the left edge from the anchor. Where the range has a successor, the store supplies it
   and its MAC is verified against the range's last record, pinning the right edge.
6. **Verify (D3)** — the same walk compares each record's own stored prior tag against the tag it carried
   forward, so altering the stored value alone is reported rather than passing unread.
7. **Authorize** — `RbacAuditStore.VerifyChainIntegrityAsync`
   (`src/Excalibur/Excalibur.AuditLogging/RbacAuditStore.cs:160`) requires the Compliance Officer or
   Administrator role, and writes a meta-audit record of the verification itself before delegating.
8. **Encrypt (optional)** — `EncryptingAuditEventStore`
   (`src/Excalibur/Excalibur.AuditLogging/Encryption/EncryptingAuditEventStore.cs:115`) encrypts covered
   fields *before* the inner store tags them, and delegates verification unchanged. Integrity therefore
   covers the encrypted-at-rest representation, and verification needs the signing key but not the
   encryption key.
   The tenant is part of the associated data, so it must be the tenant the row is recorded under: an event
   naming no tenant is encrypted under the ambient tenant (the decorator takes the same `ITenantContext` the
   store resolves, as `UseAuditLogEncryption` registers it), because the SQL Server and Postgres stores record
   such an event under the ambient tenant and a value encrypted under none would fail authentication on every
   read. **Evidence:** `AuditExportOutboxConformance.Deliver_encrypted_fields_encrypted_behind_the_encrypting_decorator`
   (liveness half, both providers, through `UseAuditLogEncryption`) — RED without the binding. A caller who
   constructs the decorator with the three-argument constructor gets no binding and must set the event's tenant.
   **The actor index.** The SQL Server and Postgres stores write, on every insert, an actor index beside the
   actor id (`ActorIdHash VARBINARY(32)` / `actor_id_hash BYTEA`): HMAC-SHA256 of the plaintext actor id under a
   key derived with HKDF-SHA256 from the audit signing key for the tenant the row is stored under, with the id
   of that signing key beside it
   (`src/Excalibur/Excalibur.AuditLogging/AuditActorIndex.cs:48`). Behind the decorator the store receives the
   encrypted record and the plaintext actor together, through an internal store capability
   (`EncryptingAuditEventStore.cs:161`), so the index is computed from the value a lookup will name. The stored
   `ActorId` and `IpAddress` are unbounded (`NVARCHAR(MAX)` on SQL Server, `TEXT` on Postgres) and not indexed;
   each provider's shipped `001_CreateAuditSchema.sql` adds the index column and widens the columns of an
   existing table in place, and is safe to re-run. **Evidence:**
   `AuditActorBlindIndexConformance.Store_an_encrypted_record_and_find_it_by_actor_on_the_shipped_schema` and
   `…Keep_reading_a_record_written_before_the_index_and_upgrade_the_schema_in_place`, both providers, real
   containers, shipped script, default encryption (actor id and IP address encrypted) through
   `UseAuditLogEncryption`. RED before the change: SQL Server failed the encrypted write with a truncation error
   on `ActorId`; Postgres refused the actor lookup.
9. **Refuse (encryption only)** — the same decorator refuses a query filtering on a field it encrypts and
   cannot serve, throwing `NotSupportedException` naming the field, rather than forwarding a comparison it
   knows cannot match. The cipher is randomized, so equal plaintext does not produce equal stored bytes and an
   equality predicate on the stored value matches nothing. Forwarding it returned an empty result set — a
   caller could not distinguish "this actor did nothing" from "this query cannot work", which on an audit trail
   is the worst available answer. Two fields have both an encryption switch and a matching query filter.
   `IpAddress` refuses while encrypted, on `QueryAsync` and on `CountAsync` alike. `ActorId` is served through
   the actor index when the store beneath keeps one (SQL Server, Postgres): the store matches the index of the
   supplied actor under the tenant the read is scoped to, and matches a row written before the index existed
   (index NULL, plaintext actor id) by its actor id. Over a store that keeps no index — the in-memory store, or
   a custom store — an encrypted `ActorId` filter still refuses.

### How an append stays one step across instances, and why verification reads in the order it does

**The invariant.** Within one chain partition, at every instant, the committed records in sequence order
are an unbroken run of the chain: each names the one before it, and a run only ever grows at its end.

**How the append establishes it.** A record is signed over the head of its chain, so the head must be read
before the record can be inserted, and those two steps must be one step as seen by every other writer of
the same chain. A lock inside one process cannot give that — a second application instance holds a
different one. Both SQL stores therefore insert *conditionally*, in one command and one transaction
(`SqlServerAuditStore.TryAppendToChainAsync` in
`src/Excalibur/Excalibur.AuditLogging.SqlServer/SqlServerAuditStore.cs`;
`PostgresAuditChainAppend.TryAsync` in
`src/Excalibur/Excalibur.AuditLogging.Postgres/PostgresAuditChainAppend.cs`):

1. take a database lock named for the table and the partition (`sp_getapplock` owned by the transaction;
   `pg_advisory_xact_lock`), so the same lock is taken by every instance;
2. read the partition's head again, in a statement issued after the lock is granted (on PostgreSQL, the
   inserting statement itself, which reads it once);
3. insert the record only if that head is the one the record was signed over;
4. commit, which releases the lock in the same act that makes the record visible.

If the head has moved, nothing is written and the command returns the head that is there; the caller signs
the record again over it and repeats. The lock is held for the duration of that one command on the server
and never across a round trip, and never while the signature is being computed.

**What an append costs.** Two round trips, as before: one to read the head the record is signed over, one
to insert. The second now reads the head once more, under the lock, with the same query. For a chain that
is being written, that read ends at the first index entry it looks at; for a chain whose last record lies
far back in the table it costs what the first read cost, so such an append pays for it twice. Instances
appending to the same chain take turns; an instance whose record was refused because another got there
first signs and offers it again, one further round trip each time.

The transaction's isolation level is stated in the command's own text (`READ COMMITTED`) because the
property depends on it: under a level that fixes the transaction's view at its first statement, step 2
would see the table as it was before the wait for the lock. The lock is named by the table's identity as
the database resolves it, so two hosts that spell one table differently still take one lock, and by a
digest of the partition (`src/Excalibur/Excalibur.AuditLogging/AuditChainLock.cs`); two partitions whose
digests collide wait for each other and nothing else.

A semaphore inside each store still queues that process's own appends. It decides nothing about the chain;
it keeps one process from racing itself into the retry.

**How verification relies on it.** `VerifyChainIntegrityAsync` issues four reads, each seeing the table at
its own instant: the bounds of the window, the record *following* the range in each partition, the range,
and the record *preceding* it. That order is the guarantee. If a record following the range is visible,
every record it was written to follow was committed before it, so the range read afterwards cannot miss
one; a partition has a record in the range only once everything before it was committed, so the record
preceding the range, read last, cannot change. Read in the other order — the range, then the record that
follows it — an append that had taken a position inside the bounds and committed between the two reads
leaves the walk holding a following record that names a predecessor the range never contained, which is
reported as records removed from the end of the range. No isolation level is required of the consumer's
database for this to hold.

**Partitions are compared exactly on both engines.** The SQL Server store groups and matches on the
application name by length and bytes, as it already did for the tenant, so the database's collation —
which on a stock server ignores letter case and trailing spaces — has no say in which chain a record
joins.

### The chain primitive that implements D2, and the three stores that drive it

`IAuditIntegrityStrategy.VerifyChainAsync`
(`src/Excalibur/Excalibur.AuditLogging.Abstractions/IAuditIntegrityStrategy.cs:116`, implemented at
`HmacAuditIntegrityStrategy.cs:136`) walks an ordered chain carrying the prior tag **from the preceding
link**, rather than from the record's own stored claim. That is the correct shape for detecting deletion.

Three stores now drive it through the shared `AuditChainVerifier`
(`src/Excalibur/Excalibur.AuditLogging/AuditChainVerifier.cs`): `InMemoryAuditStore`, and the Postgres and
SQL Server stores in `Excalibur.AuditLogging.*`. They previously each carried their own inline comparison,
which is how they came to disagree; consolidating removed the divergence rather than correcting three
copies of it.

A fourth audit store, in `Excalibur.Data.Postgres`, has been **removed**. It hashed with an unkeyed digest
over five fields, wrote into the same table as the Postgres store above, and provisioned that table with a
narrower column set — so which of the two ran first decided whether audit logging worked at all. Repairing
it would have converged it onto the store it duplicated. Consumers use `Excalibur.AuditLogging.Postgres`.

The left edge of a verified range is now anchored rather than assumed. `VerifyChainAsync` takes the tag of
the record immediately preceding the range and seeds the walk with it; passing `null` is the explicit
assertion that the first record in range is the partition's genesis. The parameter is required, so a caller
cannot omit the decision — and deleting records from the front of a range is reported instead of being
indistinguishable from a range that legitimately starts at genesis.

**The right edge is now pinned too, and the asymmetry it removes was the more dangerous one.** Delete records
from the end of a range and the survivors chain perfectly to one another and to the anchor: the walk holds,
and nothing in the records presented mentions the removed suffix, so there is nothing left inside the range
to detect. `VerifyChainAsync` therefore also takes the *successor* — the record immediately following the
range in the same partition — and verifies its MAC against the range's last record. That MAC was computed
over the tag of the record the successor was written to follow, and it cannot be recomputed without the
signing key, so removing anything from the end of the range breaks it. The stores resolve the successor with
the mirror of the anchor query.

This matters more than its symmetry suggests: an attacker who can delete rows deletes the most recent ones,
because those are the ones describing what they just did. What remains unpinned is the case where the range
runs to the end of the chain and there is no successor to supply — see **Known gaps**, which states in plain
terms what verification does and does not establish about records written after the last one present.

## What each provider actually does today

| Store | D1 content | D2 linkage | Verification scope | Chain-write partition | Tag |
|---|---|---|---|---|---|
| `InMemoryAuditStore`<br/>`Excalibur.AuditLogging/InMemoryAuditStore.cs` | yes | yes, via the shared verifier | ambient tenant | tenant | keyed HMAC |
| `PostgresAuditStore`<br/>`Excalibur.AuditLogging.Postgres/PostgresAuditStore.cs` | yes | yes, via the shared verifier | estate-wide, enumerated per partition | tenant + application | keyed HMAC |
| `SqlServerAuditStore`<br/>`Excalibur.AuditLogging.SqlServer/SqlServerAuditStore.cs` | yes | yes, via the shared verifier | estate-wide, enumerated per partition | tenant + application | keyed HMAC |
| `RbacAuditStore` | delegates | delegates | delegates | — | — |
| `EncryptingAuditEventStore` | delegates | delegates | delegates | — | — |

The `D2 linkage` column covers D3 and both edge pins as well: all of them are performed by the same shared
walk, so no provider can have one without the others.

**Every remaining provider now implements these detections through one shared code path**, so they can no
longer drift apart per store. What differs between them is not the algorithm but the evidence: see the
table below for which providers have had that behaviour demonstrated against real infrastructure, and
which have not.

Three consequences follow directly from the table, and each is a behaviour a consumer will observe:

- **Deletion is detected.** Each record's MAC is verified against the prior tag taken from the record that
  actually precedes it, so removing a record is reported as `ViolationsDetected`. Verifying each record
  against its own stored claim — which survives the removal of the record it names — cannot see this, and
  was the previous behaviour of the in-memory store.
- **An intact multi-tenant trail verifies clean.** Both SQL stores write one chain per tenant and
  application, and verification now enumerates each partition separately. Previously it compared records
  drawn from different chains and reported `ViolationsDetected` on an untampered estate — a false positive
  that makes a verifier useless as evidence, because a check that cries wolf on healthy data gets switched
  off and takes the real detections with it.
- **An untenanted record verifies against its own tag.** The tag is computed over the record as supplied,
  where an untenanted event carries no tenant; the column cannot store that absence and holds a reserved
  term instead. Verification folds the stored term back to the value that was signed. Without that fold
  every untenanted record failed its own verification — the store reported tampering on a trail nobody had
  touched. Records written before this fold remain verifiable; the tag never changed, only the reading of
  it.

## Durable export (SQL Server and Postgres)

`AddSqlServerAuditExport` and `AddPostgresAuditExport` feed every registered `IAuditLogExporter` from the store.
It is an outbox, so the guarantee is the outbox's and not exactly-once. One forwarder (`AuditExportForwarder`, in
this package) drives both providers through one internal contract (`IAuditExportOutbox`), so the delivery
protocol exists once; each provider supplies only its outbox statements.

**Which stores forward, and which do not:**

| Store | Forwards to exporters | Why |
|---|---|---|
| `SqlServerAuditStore` | yes, with `AddSqlServerAuditExport` | relational transaction holds the row and its intents |
| `PostgresAuditStore` | yes, with `AddPostgresAuditExport` | relational transaction holds the row and its intents |
| `InMemoryAuditStore` | no | nothing durable to commit an intent with; a restart loses both |
| a consumer's own `IAuditStore` | no | the framework cannot enlist its write; drive exporters from a job that reads the store |
| `RbacAuditStore`, `EncryptingAuditEventStore` | as the store they wrap | decorators pass the write through |

The table names below are SQL Server's (`SqlServerAuditExportOutbox`, `SqlServerAuditStore`); the Postgres seams
are the same members on `PostgresAuditExportOutbox` and `PostgresAuditStore` (`InsertWithExportIntentsAsync`;
the purge deletes intents in the same statement through a data-modifying CTE).

| | Guarantee | Seam |
|---|---|---|
| X1 | **Atomic enqueue.** An audit row commits if and only if its export intents commit: one per exporter registered when the row was written. | `SqlServerAuditStore.InsertAuditEventAsync`: insert and enqueue in one `SqlTransaction` |
| X2 | **At-least-once delivery.** An intent is deleted only after its exporter reports success. A crash, or an exporter that outlives its lease, can deliver an event again; the exporter dedupes on `EventId`. | `AuditExportForwarder.DeliverAsync`, `SqlServerAuditExportOutbox.CompleteAsync` |
| X3 | **Fencing.** Every renew, complete and fail names the claim token the intent was claimed under. A forwarder whose lease lapsed can neither BEGIN a delivery (the lease is renewed under the token, and must still be live, immediately before each exporter call) nor settle its successor's intent. A delivery already in flight is abandoned before the lease that renew set ends: its budget is the lease less a margin (a tenth, at most five seconds), measured from before the renew was sent. An exporter that ignores cancellation can still finish after that, which is the at-least-once duplicate. | `SqlServerAuditExportOutbox.RenewAsync`, `CompleteAsync`, `FailAsync`; `AuditExportForwarder.DeliverAsync` (`renewedFrom`, `LeaseMargin`) |
| X4 | **Isolation.** An exporter's failure never fails or rolls back the audit write. Each exporter's intents are delivered on their own sequence, concurrently with the others, and a call is abandoned at the end of its lease even if the exporter ignores cancellation, so a hung exporter delays only itself. | `AuditExportForwarder.RunOnceAsync`, `ExportWithinLeaseAsync` |
| X5 | **Bounded retry.** Each claim counts as an attempt, so an intent whose delivery crashes the process still runs out of attempts. After `MaxAttempts` it is dead-lettered, kept with `LastError`, and never retried. Intents for an exporter this process does not have are left for a process that has it. | `SqlServerAuditExportOutbox.ClaimAsync` (sweep, then claim filtered by exporter name) |
| X7 | **Claims under contention.** A claim takes at most `BatchSize` intents, never waits behind an intent another transaction holds (another claim, or an audit write still committing), and never takes one: it skips it and claims the rest. Postgres claims with `FOR UPDATE SKIP LOCKED` in a CTE that runs once and rechecks each row's due and lease predicates against its newest version; SQL Server with `READPAST, UPDLOCK, ROWLOCK` on both the sweep and the claim. | `PostgresAuditExportOutbox.ClaimAsync`, `SqlServerAuditExportOutbox.ClaimAsync` |
| X6 | **Retention.** Purging an event deletes its intents in the same transaction, because each intent carries a full copy of the event. | `SqlServerAuditStore.PurgeExportIntentsSql` |

**Contract: an exporter receives what the store holds.** An intent carries the event exactly as the store
recorded it, so behind `EncryptingAuditEventStore` the encrypted fields (actor id and IP address by default)
reach every exporter as ciphertext. This is deliberate: an audit export is a third-party sink, and shipping
decrypted personal data to a SIEM by default would undo the minimisation the encryption exists for. There is no
option to export plaintext. **Evidence:**
`AuditExportOutboxConformance.Deliver_encrypted_fields_encrypted_behind_the_encrypting_decorator` (both
providers; liveness: the decorator still reads the stored value back in the clear).

**Consumer obligations.** Apply `002_CreateAuditExportOutbox.sql` (the forwarder refuses to start without the
table). Exporters MUST be idempotent on `EventId`. `LeaseDuration` MUST exceed the slowest exporter call, or
deliveries are abandoned and retried. Exporter names MUST be 1 to 200 characters (refused at startup). There is
**no ordering guarantee**: retries reorder events per exporter.

**Known gaps.**
- Lease decisions use the database server's clock. A failover to a replica with a different clock can lapse a
  lease early or late; the effect is a duplicate or a delay, never a lost or misattributed intent.
- A dead-lettered intent is kept until an operator replays it (dead-letter time cleared and attempts reset to 0)
  or the event is purged. Nothing alerts on it beyond the error log entry.
- Claims take due intents without an order, so under sustained load at full throughput an individual intent can
  wait longer than its peers. It cannot wait forever while the forwarder keeps up.
- A purge that runs while an intent's export is in flight deletes the intent, but the exporter already holds the
  payload and may still deliver it: retention can be followed by one last export of the purged event. Closing it
  would need the export to hold a lock the purge waits on, which is not done.
- An export that overruns its lease on its last attempt can deliver successfully after the sweep has dead-lettered
  the intent ("Abandoned"). Nothing is lost; a replay of that intent delivers it again.
- Processes configured with different `MaxAttempts` dead-letter by the lowest: the sweep of a process with a lower
  value marks intents another process would still retry.


## Evidence

Per the standing rule, a guarantee with no test that RED-detects its violation is documented **UNVERIFIED**
and is not asserted.

| Guarantee | Test | Status |
|---|---|---|
| D1 — `InMemoryAuditStore` | `InMemoryAuditStoreChainIntegrityShould.Detect_tampered_event_hash`, and `InMemoryAuditStoreChainDeletionShould.Detect_a_record_whose_content_changed_while_both_hash_columns_were_left_intact` | verified |
| D2 — `InMemoryAuditStore` | `InMemoryAuditStoreChainDeletionShould.Detect_a_record_deleted_from_the_middle_of_an_intact_trail` — RED against the store before the shared verifier was adopted | verified |
| Left-boundary anchoring — `InMemoryAuditStore` | `InMemoryAuditStoreChainDeletionShould.Detect_records_deleted_from_the_front_of_the_verified_range` — RED before anchoring existed | verified |
| Scope correctness under multi-tenancy — `InMemoryAuditStore` | `AuditStoreConformanceTestKit.VerifyChainIntegrityAsync_IntactTrailInterleavingTwoTenants_ShouldReportVerified` | verified |
| D1 — SqlServer | `SqlServerAuditStoreIntegrationShould.Verify_chain_integrity_detects_tampering` (real container) | verified |
| **L1** one chain, many writers — SQL Server, PostgreSQL | `Verify_clean_when_two_instances_append_to_one_chain_at_once` in `SqlServerAuditLiveLogVerificationShould`, `SqlServerSnapshotReadAuditLiveLogVerificationShould` and `PostgresAuditLiveLogVerificationShould` (real containers). Two separate stores over one table; the second appends while the first is held between reading the head and inserting, twelve times over. **RED when the insert is not conditional on the head**: the first iteration reports a broken chain link on both engines. Paired with `Verify_clean_when_two_tenants_are_written_by_two_instances_at_once`, which verifies repeatedly while four writers run, and with the kit arm `VerifyChainIntegrityAsync_AppendsFromTwoInstancesAtOnce_ShouldReportVerified`, surfaced by every provider's conformance class | verified |
| **L1** a refused append leaves the chain open | `Keep_appending_to_a_chain_after_an_append_to_it_was_refused` (real containers, both engines) — a duplicate event id is refused and the next two appends, from two instances, complete | verified |
| **L2** a verification never accuses a write in progress — PostgreSQL, and SQL Server with read-committed snapshot on | `Verify_clean_when_an_append_completes_between_two_of_its_statements` in `PostgresAuditLiveLogVerificationShould` and `SqlServerSnapshotReadAuditLiveLogVerificationShould` (real containers). The verification's reads pass through a gate the test holds; it is stopped at each of its four reads in turn while a record that had taken its position commits and a further record is appended behind it. **RED with the range read before the record following it**, at two of the four stops on each engine, reporting records removed from the end of the range. `Verify_clean_when_an_append_arrives_while_another_is_in_flight_on_its_chain`, in the same two classes, holds an append's turn on a chain open while a second instance arrives, and asserts the second waits, then joins after the first; `PostgresAuditLiveLogVerificationShould.Verify_clean_when_the_connection_defaults_to_repeatable_read` repeats it on connections whose default isolation is repeatable read — **RED when the append leaves its isolation level to the default** | verified |
| **L2** on SQL Server at its default isolation | not driven statement by statement: there a reader waits for a writer's uncommitted row, so a verification cannot observe an append that has taken its position and not committed. The same read order applies | verified by `Verify_clean_when_two_tenants_are_written_by_two_instances_at_once` in `SqlServerAuditLiveLogVerificationShould` only, which does not force the interleaving |
| **L3** the result states what it examined | `State_the_positions_it_examined_and_as_of_when` (real containers, both engines), the assertions on `CoveredAsOf` and `LastSequenceNumber` in the L2 arm above, and the kit arm `VerifyChainIntegrityAsync_ValidChain_ShouldReportTheExaminedRange`, surfaced by every provider's conformance class | verified |
| **L4** partitions are exact | `Verify_clean_when_two_application_names_differ_only_by_case_or_a_trailing_space` (real containers). **RED on SQL Server when the application name is compared under the column's collation** | verified |
| Tampering is still reported, and names the record, on a log two instances wrote | `Report_a_record_whose_content_was_altered_naming_it`, `Report_a_removed_record_naming_the_record_that_followed_it`, `Report_two_reordered_records_naming_the_first_one_out_of_place` and `Report_a_truncated_tail_naming_the_record_that_follows_the_gap`, in all three live-log classes (real containers); each asserts the log verified before it was altered | verified |
| The kit's own arms for L1, L3 and the right-edge pin can fail | `AuditStoreLiveVerificationArmsBindShould` runs each of the three arms against one store with a single behaviour switched off, and again with it on | verified |
| Durable export arms | every `AuditExportOutboxConformance` arm runs twice, as `SqlServerAuditExportOutboxShould` and `PostgresAuditExportOutboxShould`, each on its real container and resolved through that provider's `Add*AuditExport` | verified on both |
| X1 — durable export, atomic enqueue | `AuditExportOutboxConformance.Roll_back_the_record_when_its_export_intents_cannot_be_written` and `Write_no_intents_when_the_record_itself_is_refused` (real container) — RED when the enqueue runs outside the row's transaction | verified |
| X2 — durable export, delivery | `AuditExportOutboxConformance.Deliver_a_stored_event_to_every_registered_exporter` (real containers, resolved through `Add*AuditExport`) — RED when no intent is written | verified |
| X3 — durable export, fencing | `AuditExportOutboxConformance.Refuse_to_let_a_lapsed_claimant_deliver_or_settle_its_successors_intent` — RED without the claim-token predicate, and RED when renewal ignores a lapsed lease | verified |
| X4 — durable export, isolation | `AuditExportOutboxConformance.Abandon_an_exporter_that_never_returns_without_delaying_its_sibling` — RED when exporters share one sequence, and RED when a call is not abandoned | verified |
| X3 — in-flight bound | `AnExportCallEndsBeforeItsLeaseShould.Abandon_a_hung_call_before_the_lease_measured_from_the_renew_request_ends` (a fake clock; the renew takes two simulated seconds) — RED when the budget is the full lease measured from after the renew | verified |
| X7 — claims under contention | `AuditExportOutboxConformance.Skip_an_intent_another_claimant_holds_and_claim_the_rest` and `Claim_no_more_than_the_batch_size` (both providers, real containers) — RED without `SKIP LOCKED`, without `READPAST` on the SQL Server claim or sweep, and without the batch limit | verified |
| X5 — durable export, bounded retry | `AuditExportOutboxConformance.Retry_then_dead_letter_a_failing_exporter_without_touching_the_record_or_its_sibling`, `Dead_letter_an_intent_whose_every_attempt_was_claimed_and_never_settled`, `Dead_letter_an_undecodable_intent_at_once_and_never_retry_it`, `Leave_intents_for_an_exporter_this_process_does_not_have` | verified |
| X6 — durable export, retention | `AuditExportOutboxConformance.Delete_an_events_intents_when_retention_purges_the_event` | verified |
| D2 — SqlServer | `SqlServerAuditUntenantedRangeVerificationShould.StillReportViolations_WhenARecordIsRemovedFromAnUntenantedWindow` — a record genuinely deleted from inside the window, executed against a real container | verified |
| D2 right-edge pin — SqlServer | `SqlServerAuditStoreIntegrationShould.Verify_chain_integrity_reports_a_record_deleted_from_the_end_of_the_range` and `…_reports_several_records_deleted_from_the_end_of_the_range` (real container) — RED with the successor withheld | verified |
| D2 right-edge pin does not accuse an untouched range — SqlServer | `SqlServerAuditStoreIntegrationShould.Verify_chain_integrity_verifies_an_untouched_range_that_has_a_successor` and `…_verifies_an_untouched_two_tenant_range_that_has_successors` (real container) | verified |
| D3 — SqlServer | `SqlServerAuditStoreIntegrationShould.Verify_chain_integrity_detects_chain_link_break` — RED against the store before the stored-claim comparison existed — and `…_reports_a_rewritten_stored_prior_tag_and_passes_an_untouched_one`, which pairs it with its liveness arm (real container) | verified |
| D1 — `Excalibur.AuditLogging.Postgres` | `AuditStoreConformanceTestKit.VerifyChainIntegrityAsync_RecordContentRewritten_ShouldReportViolations`, surfaced by `PostgresAuditStoreConformanceTests`, executed against a real container. Rewrites a record's `Action` field out-of-band while leaving its hash columns intact, and asserts the intact trail verifies before the rewrite | verified |
| D2 — `Excalibur.AuditLogging.Postgres` | `PostgresAuditUntenantedRangeVerificationShould.StillReportViolations_WhenARecordIsRemovedFromAnUntenantedWindow` — a record genuinely deleted from inside the window, executed against a real container | verified |
| D2 right-edge pin — `Excalibur.AuditLogging.Postgres` | `PostgresAuditUntenantedRangeVerificationShould.ReportViolations_WhenARecordIsRemovedFromTheEndOfTheWindow` (real container) — RED with the successor withheld, paired with `ReportAnUntouchedTrailVerified_WhenTheWindowDoesNotEndAtTheLastRecord` | verified |
| D3 — `Excalibur.AuditLogging.Postgres` | `PostgresAuditUntenantedRangeVerificationShould.ReportViolations_WhenOnlyTheStoredPriorTagIsRewritten`, which asserts the untouched trail verifies before it rewrites anything (real container) | verified |
| D1-only, chaining disabled — SqlServer | `SqlServerAuditStoreIntegrationShould.Verify_chain_integrity_with_hash_chaining_disabled_verifies_an_untouched_trail` (liveness) and `…_still_detects_a_rewritten_record` (safety), real container. The liveness arm is RED against a version of the store that carries every record's tag forward regardless of the chaining setting — the false-accusation shape this design avoids | verified |
| **E1** completeness, exactly once — all four providers | `QueryAsync_Pagination_ShouldEnumerateEveryRecordExactlyOnce`, derived by the Postgres, SQL Server, RBAC and encrypting suites over real containers. **RED-proven against real Postgres**: replacing the composite cursor `(timestamp, sequence_number)` with `sequence_number` alone makes it fail with *"a full enumeration returned a record more than once"*. The fixture stores timestamps OUT OF ORDER relative to insertion for exactly this reason — written ascending, the two orders coincide and the arm passes against a cursor that loses records | verified |
| **E2** termination is signalled, not inferred | The same arm fails if the enumeration stops before the token is absent, and separately refuses to terminate past a page bound. `global::Excalibur.Dispatch.Security.Tests.AuditLogging.InMemoryAuditStoreShould.QueryAsync_ExhaustedEnumerationIssuesNoToken` holds the other direction — an exhausted enumeration must not offer a continuation | verified |
| A blank continuation token is not a continuation | `AnAuditPageShould.Treat_a_blank_continuation_token_as_no_continuation` over empty, space, tab and CRLF, paired with `Preserve_a_real_continuation_token` so normalising everything to none would fail. `Normalise_through_a_with_expression_too` covers the copy path, which is how every provider builds its next page — it was RED against a property-initializer implementation that had already satisfied the five direct-construction arms | verified |
| A store that does not advance is reported, not waited on | `ErasureVerificationDrainGuardShould.Refuse_a_store_that_keeps_reissuing_the_same_continuation_token`. **RED-proven**: disabling the repeat check makes the arm hang until an external timeout kills it at 180 s, against 137 ms green with the check. Paired with `Still_drain_a_store_that_advances_normally`, which requires three distinct tokens be followed to exhaustion — without it a guard that refused every multi-page enumeration would pass | verified |
| D1-only, chaining disabled — `Excalibur.AuditLogging.Postgres` | `PostgresAuditUntenantedRangeVerificationShould.VerifiesAnUntouchedTrail_WhenHashChainingIsDisabled` (liveness) and `StillDetectsARewrittenRecord_WhenHashChainingIsDisabled` (safety), real container | verified |
| Left-boundary anchoring — SQL providers | `SqlServerAuditUntenantedRangeVerificationShould` and `PostgresAuditUntenantedRangeVerificationShould` verify windows that begin after the trail's first record, against real containers | verified |
| Untenanted records verify against their own tag | the `…UntenantedRangeVerificationShould` classes on both SQL providers, including the arm mixing both spellings of "no tenant" in one trail, executed against real containers | verified |
| `NoEventsInScope` reported for an empty window | `AuditStoreConformanceTestKit.VerifyChainIntegrityAsync_EmptyRange_ShouldReportNoEventsInScope`, surfaced by every provider's conformance class, real containers for SQL Server and Postgres | verified |
| A detected violation outranks an empty scope | `AuditChainVerifierPrecedenceShould.ReportTheViolationWhenNothingWasExaminedButTheSuccessorLinkIsBroken` — a partition carrying no in-range records but a successor whose link is broken is the one shape in which nothing is examined AND a violation is found. RED against a verifier that decides the verdict by testing the empty case first, which reported the truncated tail D2 promises to detect as nothing-to-see. Paired with `StillReportAnEmptyScopeWhenThereIsNoFailureAndNothingToExamine`, without which the arm is satisfied by a verifier that never reports an empty scope at all | verified |
| Intact chain reports `Verified` | `AuditStoreConformanceTestKit.VerifyChainIntegrityAsync_ValidChain_ShouldReportVerified`, surfaced by every provider's conformance class, real containers for SQL Server and Postgres | verified |
| An unservable filter is refused, never answered emptily — encryption decorator; an encrypted actor id is served through the actor index | `EncryptingAuditStoreConformanceTests.QueryAsync_ByEncryptedIpAddress_ShouldRefuseRatherThanReturnEmpty` (refusal), and the kit arm `QueryAsync_ByActorId_ShouldFilter` plus `…CountAsync_ByEncryptedActorId_ShouldCountThroughTheActorIndex` (the encrypted actor found and counted, another actor not), over a real Postgres container with real AES-256-GCM. The refusal arm is RED against the forwarding decorator, which returned an empty list; the actor arms are RED against a store that compares the stored ciphertext, which returns nothing and counts zero. Paired with the liveness arms in `EncryptingAuditEventStoreFilterRefusalShould`, which prove a field left in the clear is still filtered and a query naming no encrypted field is still forwarded — without them a guard that refused everything would pass | verified |
| **An annotation another actor owns counts toward neither a match nor a NOT-match.** An annotation is evaluated only when it is `Shared` or was written by the querying actor — and the negative arms are the load-bearing half: an event whose only bookmark belongs to another actor reads as having NO bookmark and therefore MATCHES `IsBookmarked = false`. The term is applied to the annotation set BEFORE the query is evaluated, not to the identifiers afterwards, because a post-filter can only remove an identifier and never restore one — which is why a decorator cannot supply this and why two stores previously answered the same query differently | `AnAnnotationAnotherActorOwnsIsInvisibleToAQueryShould`, four arms. RED both ways: dropping the term reddens the two negative/positive safety arms, and narrowing it from *Shared OR mine* to *mine* reddens `StillMatchASharedAnnotationWrittenByAnotherActor` — the arm that catches a term which would silently partition the trail per actor and read as enforcement. `SqlServerAuditAnnotationStore` applies the same predicate inside its existence subquery | verified |

**The shared conformance kit now tests tamper detection.** It previously did not: its two integrity arms
asserted that an intact chain verifies and that an empty window reports `NoEventsInScope`, and both are
liveness arms — each is satisfied by a store that detects nothing at all. A provider could therefore pass
conformance in full while implementing neither detection.

The kit also holds a provider to the properties of a log that is being written: a trail appended to by two
store instances at once must verify, records removed from the end of a window that has a successor must be
reported, and a clean result must state the positions it examined. The second instance comes from a hook the
kit declares as **required** (`CreateAdditionalInstance`), because the only default available — the same
instance again — would turn the arm into a test of one process.

Three arms close that hole — a record deleted from the middle, a record rewritten with both hash columns
left intact, and an intact trail interleaving two tenants. The first two require the fixture to tamper with
the provider's storage directly, so the kit declares those hooks as **required** rather than optional: a
provider cannot be certified without supplying them, which means the tamper arms cannot be quietly skipped
by the providers most likely to fail them.

**Two cautions about reading this section.** An arm that is defined in the kit is not thereby run: each
provider surfaces the arms it executes, and an arm a provider does not surface is invisible rather than
failing. And an arm that has never been executed against real infrastructure proves nothing about that
provider — which is why the rows above distinguish *wired* from *verified*.

## Consumer obligations

To obtain the guarantee, a caller must:

1. **Configure a keyed integrity strategy and protect the signing key.** Tamper-evidence rests entirely on
   the verifier holding a key the writer does not. A trail whose signing key is stored alongside the audit
   data is not evidence against anyone who can reach that data.
2. **Hold the Compliance Officer or Administrator role.** Verification through `RbacAuditStore` throws
   `UnauthorizedAccessException` below that, and records a meta-audit entry for each attempt.
3. **Drain the enumeration on the token, not on page length.** Continue while `NextPageToken` is
   non-null; stop only when it is null. A loop that stops because a page came back shorter than
   `MaxResults` truncates its own export, and nothing in the result says it did. Treat the records
   written after the first page as a separate, later enumeration rather than expecting them to
   appear in this one.
4. **Do not read `SequenceNumber` as a count, or a gap in it as a deletion.** See the enumeration
   guarantee above: the numbering is non-transactional and shared across partitions, so gaps are
   normal. Deletion is established by verification, not by arithmetic on the numbering.
5. **Pass a valid range.** `startDate` after `endDate` throws `ArgumentException`
   (`src/Excalibur/Excalibur.AuditLogging/DefaultAuditLogger.cs:90`). Both bounds are inclusive.
6. **Branch on all three outcomes.** Treat `NoEventsInScope` as *no conclusion*, never as a pass. Where the
   result is transcribed into compliance evidence, report the unexamined window as unexamined; an empty
   window presented as a passing check is a misstatement to whoever reads the report.
5. **Not infer coverage from `EventsVerified`.** It counts records examined in the range under the
   provider's scope, which is not necessarily the caller's tenant, and is not a count of records that
   *should* have been present.
6. **Verify the range they mean to attest.** Verification examines only the supplied window; records
   outside it are not examined and their alteration is not reported.

   **And report the range that was examined, not the one that was asked for.** Read
   `FirstSequenceNumber`, `LastSequenceNumber` and `CoveredAsOf` from the result and carry them into
   whatever is handed to an auditor. A window ending at the present instant is examined up to the records
   committed when the verification began; the result says where that was.
7. **Choose, per field, between encryption at rest and the ability to query by it.** Where field encryption
   is in use, a field it covers cannot be filtered on — except the actor id over the SQL Server and Postgres
   stores, which is served through the actor index — and the query is refused, naming the field. Decide which
   questions the trail must be able to answer and leave those fields unencrypted, accepting that they are then
   readable by anyone holding the database. Apply the provider's shipped `001_CreateAuditSchema.sql` to an
   existing table before upgrading the package. A caller
   that treats the refusal as a transient failure and retries will retry forever; it is a statement about
   the configuration, not about the store's health.

8. **Dispatch an audited operation inside a request scope when using the scoped audit context.** The
   middleware registered by `AddAuditContext()` fills the scoped `IAuditContext` — correlation id, tenant,
   actor — from the scope the message is processed in. A message dispatched from a provider that is not a
   scope has no such context to fill, so entries its handler records carry no correlation id, no tenant and
   an actor of "unknown". The framework logs that gap rather than binding one context for the life of the
   container, which would attribute every later message to the first caller. Entries so recorded are still
   chained and still tamper-evident; what is absent is the attribution, not the integrity.

9. **Expect one signing-key resolution per key rotation the range spans, not one per record.** A
   verification pass resolves each distinct key identifier it encounters once and reuses it for the
   remainder of that pass. This is stated because it is observable through a custom
   `IAuditSigningKeyProvider`: a provider backed by a key-management service is called once per
   rotation boundary, not once per audit record, so a range of a million records does not produce a
   million key requests. Two consequences follow. Size any rate limit or quota on the rotation count
   rather than the record count. And note that a key revoked *while a pass is running* is not observed
   by that pass; it is resolved again on the next one. Revocation is therefore effective between
   verifications, not within one. Nothing about detection changes: an unresolvable key still fails
   closed, and a record signed by a key the provider will not return is still reported as a violation
   rather than skipped.

10. **Run every writer of a chain on a build that appends conditionally.** The guarantee that two
    instances cannot fork a chain is given by each writer, not by the table. An instance on an earlier
    build of these packages reads the head and inserts as two steps, and can still append a record naming
    a head another instance has already built on. Upgrade every application that writes to an audit table
    before relying on L1, including applications that write to it under no application name: those share
    one chain per tenant.

11. **Leave the position column allocating in increasing order.** The chain's order is the order of
    `SequenceNumber` / `sequence_number` within a partition. An identity reseeded to a lower value, or a
    sequence altered to hand out cached blocks per session, lets a later record sort before an earlier
    one, and verification then reports a broken link.

12. **Keep hash chaining switched the same way on every instance writing one table.** An instance with
    chaining off writes records that name no predecessor into partitions other instances are chaining.

## Known gaps

Each of these is present in the code as written today.

- **Only the SQL Server and Postgres stores forward to exporters.** Their `Add*AuditExport` writes one export
  intent per registered `IAuditLogExporter` in the audit row's own transaction and delivers it from a background
  forwarder, at-least-once with retry and dead-letter (see "Durable export" above). With any other store
  nothing in the framework calls an exporter, and a consumer that wants its SIEM fed must run its own job
  that reads the store from a persisted cursor and advances it only on acknowledgement.
- **The watermark bound (E1's "committed before the first page") is reasoned, not yet arm-covered.** No
  conformance arm writes a record *while* an enumeration is in flight and asserts it is absent from the
  remaining pages, nor purges one and asserts the enumeration still terminates. The bound is implemented
  and is what the cursor comparison establishes, but the statement a reader should attach to it is
  *verified by construction, not by test* — which is weaker than every row in the evidence table above,
  and is recorded here rather than left to be inferred from the arms that do exist.

- **Only the actor id is both encrypted and searchable, and only on the relational stores.** The encryption
  decorator uses randomized authenticated encryption, so two records holding the same value hold different
  stored bytes and no server-side equality can find them. The actor id is searchable anyway through the blind
  index above, which leaks equality within a tenant (a reader of the database can see that two rows share an
  actor, never which actor) and cannot be recomputed without the signing key. The IP address has no index:
  while it is encrypted it is readable at rest or filterable, not both, and the filter fails loudly rather
  than returning an empty result that reads like an answer.
- **A key rotation does not hide records, and a missing key refuses rather than omits.** Each row records the id
  of the signing key its index was computed under (`ActorIdHashKeyId` / `actor_id_hash_key_id`). An actor lookup
  reads the distinct key ids the rows name and matches one (key id, index) pair per key, so records indexed before
  a rotation are found after it. If the signing-key provider no longer returns a key that rows name, the lookup
  throws `InvalidOperationException` naming the key, rather than answering without those rows. The list of key ids
  is read from the whole table, without a tenant term, on every actor lookup. **Evidence:**
  `AuditActorBlindIndexConformance.Find_an_actor_on_both_sides_of_a_signing_key_rotation` (RED against a lookup
  that hashes under the current key only) and `…Refuse_an_actor_lookup_when_a_key_that_indexed_records_is_gone`.
  **Consumer obligation:** keep every signing key that indexed stored records available through
  `IAuditSigningKeyProvider.GetSigningKeyAsync` for as long as those records are retained.
- **A record written before the index existed is indexed by `IAuditActorIndexMaintenance.ReindexActorsAsync`,
  and until then an encrypted actor lookup refuses.** The SQL Server and Postgres stores expose the operation
  through `GetService`; behind the encrypting decorator it is the decorator's, which decrypts each actor id (or
  takes it as stored when it is not an encryption envelope) and indexes it under the row's tenant. While a record
  in the read's tenant scope carries no index, the decorator refuses an actor lookup with
  `InvalidOperationException` naming the operation, because such a record holds ciphertext and could not be
  matched. Without encryption a pre-index record's plaintext actor id is matched directly and nothing refuses.
  **Evidence:** `…Refuse_an_actor_lookup_over_unindexed_encrypted_records_until_they_are_reindexed`, and the
  plaintext re-index inside `…Keep_reading_a_record_written_before_the_index_and_upgrade_the_schema_in_place`.
- **Every write to the SQL Server and Postgres stores needs the audit signing key for the actor index**, as it
  already does for the integrity tag. A host that registers a custom `IAuditIntegrityStrategy` which does not
  use `IAuditSigningKeyProvider` still needs a key from that provider, or every write fails, naming it.

- **Verification establishes nothing about records written after the last one present in the chain.** This is
  the one edge that cannot be pinned from inside the stored trail, and it is stated here rather than left to
  be inferred from the absence of a claim. Where a verified range has a successor, records removed from the
  end of that range are detected. Where the range runs to the end of the partition's chain there is no
  successor to check against: delete the most recently written records and the survivors chain perfectly to
  one another and to the anchor, the walk holds, and nothing in the data presented mentions the removed
  suffix. There is nothing left to detect. This is the classic and unavoidable gap in a bare hash chain, and
  it has a known remedy that is **not implemented here** — a separately attested head, a signed tuple of
  partition, record count, head tag and watermark, written where the audit writer cannot rewrite it, and
  handed back to the verification so the walk can confirm that tag at that position. A value kept in the
  same database does not serve: whoever can remove the newest records can read the head beforehand and
  put it back afterwards. `LastSequenceNumber` on the result states where a verification stopped; it is
  not such an anchor, because writes that resume after a removal take higher positions. Durable export
  (above) is the copy of the trail this framework can place outside the store today. Until
  that exists, the honest statement of the guarantee is: *verification establishes that the records present
  in scope are exactly the records written, in order, from the anchor forward — and, where a successor
  exists, that none were removed from the end of the range. It establishes nothing about records written
  after the last one present.* Read the gap against the threat before discounting it: an attacker who can
  delete rows deletes the most recent ones, because those are the ones describing what they just did.
- **The stores read the whole verified range into memory before verifying it.** The verification contract
  does not require this — it takes a stream and folds it carrying one accumulator, so it runs in constant
  space — but all three stores currently materialize their query results and hand over a list. Space
  therefore still grows with the number of records in the range, not with the chain's shape. The contract is
  the part that could not be changed later without a breaking change; the stores can be moved onto lazy reads
  at any time without one.
- **The anchor lookup scans the history before the range, not the range.** Resolving each partition's anchor
  runs a window function over every record written before the verified window, so verifying one day at year
  five reads five years to recover a handful of tags. The cost is in that query rather than in the
  verification walk, which is where anyone measuring this should look first.

- **A chain partition is a tenant and an application together, and a record carrying no application name
  belongs to its own partition.** A deployment that writes some records with an application name and some
  without, under one tenant, previously threaded them into a single interleaved chain that no verification
  could separate. Records written that way before this change will not verify as one chain.
- **Verification of a time range examines the contiguous run of the chain spanning that range**, including
  records written inside it whose timestamps fall outside — otherwise a clock skew would leave a gap
  indistinguishable from a deletion. `EventsVerified` therefore counts what was examined, which can exceed
  the number of records whose timestamps lie in the window.
- **After retention has removed a chain's oldest records, verification of a range that reaches the oldest
  surviving record reports a violation that no tampering caused.** That record was signed over the record
  retention removed. A verification whose range contains it finds no record preceding it, takes it for the
  first record its chain ever held, and reports a broken link there. Retention removing the front of a
  chain and somebody deleting the front of a chain leave the same rows behind, and nothing stored says
  which happened. Retention also selects records by their timestamp, which the writer supplies, not by
  their position, so where timestamps are not in write order it can remove a record from the middle of a
  chain, with the same result. A window that begins after a chain's oldest surviving record is unaffected.
  **Until retention leaves evidence of what it removed, a violation naming the oldest surviving record of
  a partition, on a store where retention runs, is not by itself evidence of tampering**: compare the
  named record's timestamp with the retention cutoff before treating it as an incident.
- **Records written by more than one instance on a build that inserted unconditionally may already hold a
  fork, and a fork does not heal.** Two records in one partition name the same predecessor; verification
  of any range containing the second reports a broken chain link there, every time. It can be recognised
  in the table: both records carry the same prior tag, and each still verifies against it. Removing
  either record would be tampering; the trail stays as it is, and the finding is explained by the write
  history rather than cleared.
- **An append made inside a caller's ambient transaction on SQL Server holds its chain until that
  transaction ends.** The connection enlists in an ambient `System.Transactions` transaction, so the
  record is committed, and its chain's lock released, only when the caller's transaction completes; other
  appends to that chain wait for it up to the command timeout. PostgreSQL connections do not enlist by
  default.
- **Verification on the SQL stores examines every tenant's chains, whoever asks.** The result's counts, its
  positions and the event it names are estate-wide, not confined to the caller's ambient tenant. Restrict
  who may call it — `RbacAuditStore` requires the Compliance Officer or Administrator role — and do not
  hand a tenant a result produced this way as though it described that tenant alone.
- **Chaining is optional on the SQL stores, and verification honors the setting.** With hash chaining
  disabled, `StoreAsync` signs every record independently against a null prior tag, and
  `VerifyChainIntegrityAsync` verifies each record the same way it was written — as its own single-record
  partition, asserting D1 (content integrity) against that null prior tag. D2 (linkage) is not established:
  there is no chain, by the store's own configuration, so deletion, insertion, and reordering are
  undetectable while chaining is disabled. That is the configuration's tradeoff, made explicitly by setting
  `EnableHashChain = false`, and it is why a `Verified` result under that setting means D1 held — not that
  the full D1+D2 guarantee this document leads with was established. A result never reports the mixed
  guarantee as if it were the whole one.
- **Only the enumerated canonical fields are covered.** A field added to the audit record but not to the
  canonicalizer is invisible to verification, and nothing fails when the two drift apart.
- **`CompromisedChainCount` is not comparable across providers.** Some stores count every failing check
  and continue; at least one returns on the first violation, so its count is always one and its
  `EventsVerified` is a partial count of the range.
- **`CompromisedChainCount` is in a different unit depending on whether the store chains.** With chaining
  on it counts chains, and two altered records in one chain count once. With chaining off the store
  supplies one partition per record, so the same field counts records. `IsHashChained` on the result says
  which, and a store that does not chain must be reported in record vocabulary rather than through the
  chained one — "no compromised chains" would otherwise read as evidence against deletion, insertion and
  reordering, none of which an unchained trail can test.
- **On a reported violation, `EventsVerified` counts what the walk consumed, not the size of the range.**
  The walk stops at a partition's first break, so a compromised partition contributes only the records
  examined up to it. This is deliberate — records after a break are unverifiable rather than independently
  sound, and counting them as verified would put an unearned number in front of a reader — but it means the
  count on a violating result is not the number of records in the window.
