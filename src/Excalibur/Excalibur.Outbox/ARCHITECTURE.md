# Architecture — Excalibur.Outbox

This document states the delivery guarantee of the transactional outbox, how each store achieves it, what
a consumer must do, and which test fails when a guarantee breaks. Each guarantee is stated once. Where no
test enforces a statement, it is marked **UNVERIFIED**.

**Scope.** The polling outbox family: stores implementing `IOutboxStore`
(`src/Dispatch/Excalibur.Dispatch.Abstractions/Outbox/IOutboxStore.cs`) — SQL Server, PostgreSQL, Oracle,
MongoDB, Redis, Marten, Elasticsearch and InMemory — and the two shipped drains that consume them,
`OutboxProcessor` and `MessageBusOutboxPublisher`. The change-feed family (`ICloudNativeOutboxStore`:
Cosmos DB, DynamoDB, Firestore) makes weaker promises and is stated separately under *The change-feed
family*. A store belongs to exactly one family; `OutboxCapabilityMatrixShould` fails otherwise.

**Notification or state transfer is the publisher's choice.** The outbox never inspects a message body, so
whether a message is an event notification or event-carried state transfer is decided by whoever writes
it. State which one your message is in the message's own documentation: a consumer cannot infer it from
the envelope, and the at-least-once guarantee below obliges the consumer to be idempotent in either case.

## Delivery guarantee

**At-least-once.** Every staged message is handed to its transport at least once. Under a dispatcher
crash, a pause past the claim lease, or a retry, a message can be handed to its transport more than once.
The outbox is not exactly-once. **Handlers MUST be idempotent.**

**A bounded store refuses rather than discards.** The in-memory store holds at most `MaxMessages`
messages and reclaims capacity only from messages whose delivery is over (sent or dead-lettered). When
every message present is still awaiting delivery, `StageMessageAsync` throws, so the caller — whose own
transaction has not committed — learns the message was not accepted.

### The properties

| # | Property | Statement |
|---|---|---|
| **D1** | Lease before dispatch | A shipped drain hands a message to a transport only from a claim it won in one atomic action at the store. **UNVERIFIED**: true by reading the three publisher loops and the processor (each reaches the transport only through a claimed batch), but no test fails if a drain path dispatches without claiming. A consumer that selects rows with its own query and dispatches them is outside D1; a store cannot see a dispatch it was never asked to authorise. |
| **S1** | Disjoint claims | Two concurrent claims never return the same message. |
| **R1** | Retry floor | A message whose failure is recorded by a shipped drain is not re-claimable before the floor **F** has elapsed, and is re-claimable after it. A caller-computed backoff longer than F is kept; a shorter one is raised to F. |
| **R2** | Claim-scoped completion | A shipped drain records a failure, a backoff or a dead-letter transition only through the store's claim-scoped member, which applies the write only while the caller's own claim is current: the stored claim identity equals the one the claim returned, byte for byte, and its lease has not expired on the store's clock. Every polling store mints a fresh identity on every claim, so two claim cycles of one process are distinguished. A refusal is returned as `ClaimLost`. |
| **R2′** | Mark-sent is not claim-scoped | A transport acceptance is recorded as Sent whoever holds the claim now. A drain asks the claim-scoped mark-sent first and, only when it returns `ClaimLost`, records the send through the member that carries no claim term — `IFencedOutboxStore.MarkSentAsync(id, token)` when fencing is active, `IOutboxStore.MarkSentAsync(id)` otherwise. A publish that outlasted its lease is therefore not republished because the row was re-claimed; it is republished only if the second claimant also published it before the mark landed. |
| **R2″** | A batch stops at its lease budget | On a store that reports its claim lease (`IOutboxClaimLease`: Elasticsearch, InMemory, Marten, MongoDB, Oracle, PostgreSQL, Redis, SQL Server), both drains start no publish once four fifths of the lease has elapsed since the claim was sent; unreached rows stay claimed and are re-claimed when the lease lapses. This bounds when a publish starts, not how long it runs: a publish longer than a fifth of the lease can finish after the lease lapsed, and R2′ then records it. |
| **R3** | Attempts advance and never decrease | Recording a failure stores the maximum of the stored and reported attempt counts, and every recorded failure advances it, so a repeatedly failing message reaches the dead-letter ceiling in bounded attempts. A scheduled message resumes its stored attempt count. |
| **R3′** | Deliveries are bounded, including ones that never report back | Every claim increments a stored delivery count in the claim statement (SQL Server, PostgreSQL, Oracle, InMemory). `OutboxProcessor` dead-letters a claimed row whose count exceeds `OutboxDeliveryOptions.MaxDeliveryCount` (default 10) with `DeadLetterReason.PoisonMessage` before publishing it, so a message that takes the process down is not re-claimed forever. A claim released without an attempt (open circuit breaker, lease-budget stop, shutdown) also counts. |
| **T1** | Terminal states are terminal | Sent and dead-lettered are never reversed by a later completion. Every claim-scoped completion returns `AlreadyTerminal` for such a row (`MessageNotFound` on the stores that delete a sent row) and changes nothing. |
| **F1** | Leadership fencing (when a leader election is registered) | A claim, mark-sent, mark-failed or dead-letter presented with a token below the store's durable high-water is refused and changes nothing; the high-water only advances. Fenced stores: SQL Server, PostgreSQL, Oracle, InMemory. |
| **W1** | Admission is provider-authorized and atomic | `StageAsync` returns an `OutboxStageResult`, and `OutboxStageResult.Staged` means the message rows, the transport rows and the receipt evidence were accepted in one atomic action under the owning provider's storage-lifetime guarantee. The provider's own clock authorizes admission against the submission's deadline, in the same action. Client clock skew can cost availability or retention; it cannot authorize an insert after the deadline has passed. **UNVERIFIED across providers**: `SqlServerPreparedSubmissionShould` and `InMemoryPreparedSubmissionShould` assert it for the two stores that offer the capability, but no conformance kit arm binds it, so a third implementation can satisfy the interface and break this row without a test failing. |
| **W2** | Acceptance is established by evidence, never inferred | `AlreadyStaged` is returned only when an authoritative receipt matched the **complete** immutable submission. A duplicate-key violation, an exception type, or the absence of a row never establishes that an equivalent submission was accepted. Where acceptance cannot be established, the result is `Unknown` and stays `Unknown`: the submission is preserved for reconciliation rather than reported as either outcome. `Conflict` means the retained identity belongs to a **different** immutable submission. |
| **W3** | The prepared handle is the identity | The deadline passed to `PrepareMessageAsync` participates in canonical submission identity and is readable back as `IPreparedOutboxStage.AdmissionExpiresAt`, normalized to UTC without losing tick precision. A retry must therefore reuse the retained handle rather than prepare again: re-preparing can change encoded metadata, ciphertext, timestamps and identity, and the new submission would not reconcile against the first one's receipt. Preparation encodes and copies caller-owned values and persists nothing. |
| **W4** | Expiry does not prove absence | `AdmissionExpired` means the provider's clock passed `AdmissionExpiresAt` with no acceptance evidence found. It does **not** establish that an earlier attempt never committed. A retained receipt can establish acceptance after the deadline; what the deadline forbids is a *new* insert without evidence. |

## How it is achieved

### Claim (S1)

`GetUnsentMessagesAsync` is an atomic claim, not a read. Each store uses its own primitive and stamps a
per-claim identity on every row it returns (`OutboundMessage.DispatcherId`):

| store | atomic claim | per-claim identity minted at |
|---|---|---|
| SQL Server | `UPDATE … OUTPUT` with `READPAST, UPDLOCK, ROWLOCK` | `{processor}:{guid}` — `Requests/GetUnsentMessagesRequest.cs:144` |
| PostgreSQL | `FOR UPDATE SKIP LOCKED` inside one claim CTE | `{dispatcher}:{guid}` — `Requests/ReserveOutboxMessages.cs:118`, `Requests/FencedReserveOutboxMessages.cs:149` |
| Oracle | `FOR UPDATE SKIP LOCKED` on a cursor in a PL/SQL block; the row cap sits on the fetch and the claimed rows are read back by claim token | `{dispatcher}:{guid}` — `Requests/ReserveOutboxMessages.cs:136`, `Requests/FencedReserveOutboxMessages.cs:164` |
| Marten | `INSERT … ON CONFLICT (message_id) DO UPDATE … WHERE … RETURNING` on a claims table the store owns (not in the Marten document, whose property names follow the consumer's serializer) | `{dispatcher}:{guid}` — `MartenOutboxStore.cs:210` |
| MongoDB | per-document `FindOneAndUpdate` | `{process}:{guid}` — `MongoDbOutboxStore.cs:230` |
| Redis | one Lua script (read, decide, write) | `{processor}:{guid}` — `RedisOutboxStore.cs:609` |
| Elasticsearch | painless script under `if_seq_no` / `if_primary_term` | `{owner}:{guid}` — `ElasticsearchOutboxStore.cs:317` |
| InMemory | in-process lock | a fresh GUID per message — `InMemoryOutboxStore.cs:275` |

Elasticsearch is a near-real-time index: a claim must follow a refresh after staging or it can miss rows.

**A claim whose search failed is an error, never an empty batch (Elasticsearch).** When Elasticsearch refuses
or does not answer the claim's search (a 403, an index read block, a mapping or shard failure),
`ElasticsearchOutboxStore.GetUnsentMessagesAsync` throws `InvalidOperationException` carrying the response; it
returns an empty batch only when the search was answered and matched nothing. The same holds for the failed
and scheduled reads, the statistics counts and the cleanup: none reports a refused request as empty or zero,
and a completion reports a message as not found only when Elasticsearch answered that it is absent
(`OutboxDocumentTransport.cs`, whose search, count and read have no return value for a failed request). A
search is sent with `allow_partial_search_results=false`, and a count or cleanup whose answer reports a failed
shard, a timeout or a failure list is refused, so a batch or a count computed without every shard is not
taken for the whole. That Elasticsearch refuses such a search is its documented behaviour and has not been
produced against a real cluster here — **UNVERIFIED**; the request the store sends and its reading of a
partial count are pinned by `ElasticsearchStorePartialAnswerShould`. Both
drains propagate the exception from a cycle: the processor's producer faults that run and is reusable for the
next, and `OutboxBackgroundService` logs it, records a processing error, waits one polling interval and polls
again. An outbox that cannot read its index therefore logs an error every interval instead of looking idle.
Whether every other store's claim tells a failed read from an empty one is not bound by an arm —
**UNVERIFIED** outside Elasticsearch.

**One message's headers never decide whether another can be staged (Elasticsearch).** The store creates its
index with headers stored and not indexed, and with only the fields its own queries filter and sort on
mapped (`OutboxIndex.cs`), so a header name carrying a number in one message and text in another conflicts
with nothing. An index that exists with any other mapping is refused: the host does not start, and every
store operation throws naming the index, before anything is read from or written to it. Existing indices are
not migrated; deleting one to let the store recreate it deletes every message in it, including staged messages
that have not been sent.

### Completion (R2, R2′, R3, T1)

Both drains require the claim-scoped capability and refuse to start without it.
`MessageBusOutboxPublisher` throws at construction when the store does not expose
`IClaimScopedOutboxStore` (or `IFencedOutboxStore` plus `IFencedClaimScopedOutboxStore` when fencing is
active) — `MessageBusOutboxPublisher.cs:154-162`. The processor's startup check additionally requires
`IClaimScopedDeadLetterableOutboxStore` — `OutboxFencingStartupInvariant.cs:68-78`. Neither drain falls back
to the message-id-only failure members of `IOutboxStore`.

The claim-scoped comparison, per store:

| store | identity comparison | lease expiry judged on |
|---|---|---|
| SQL Server | exact bytes, `Requests/SqlServerClaimCompletionRequest.cs:43-46` and `:52-56` | `SYSUTCDATETIME()` |
| PostgreSQL | exact UTF-8 bytes, `Requests/ClaimScopedOutboxCompletion.cs:90-92` | `clock_timestamp()` |
| Oracle | exact raw bytes, `Requests/OracleClaimCompletionRequest.cs:68-80` | `SYSTIMESTAMP` after the row lock |
| Marten | `dispatcher_id = @Acquisition`, `MartenOutboxClaims.ClaimCompletion.cs:110-111` | `clock_timestamp()` |
| MongoDB | `$eq` on `leasedBy`, `MongoDbOutboxStore.ClaimCompletion.cs:58-61` | `$$NOW` |
| Redis | `owner ~= claim` refuses, `RedisOutboxStore.ClaimCompletion.cs:37` | `redis.call('TIME')` |
| Elasticsearch | `leasedBy != params.claim` refuses, `ElasticsearchOutboxStore.ClaimCompletion.cs:17-18` | the node's `System.currentTimeMillis()` |
| InMemory | ordinal equality, `InMemoryOutboxStore.ClaimCompletion.cs:76-77` | the process clock |

Each claim-scoped write is one atomic action that checks terminal status first (T1), then the claim (R2),
then applies the transition: on failure it frees the lease, writes the next-attempt gate and stores the
maximum attempt count in the same statement, so a crash cannot leave a message lease-free without a floor
or with a lost count. Marten performs the claims-table transition and the document update in one
transaction on one connection.

Mark-sent (R2′) is `OutboxProcessor.MarkSentFencedAsync` (`OutboxProcessor.cs:154-188`) and
`MessageBusOutboxPublisher.MarkSentFencedAsync` (`MessageBusOutboxPublisher.cs:210-236`). On SQL Server,
MongoDB, Redis, Marten, Elasticsearch and InMemory a sent row is retained with status Sent; on PostgreSQL
and Oracle mark-sent deletes the row, so a late failure report finds no row and T1 holds by construction
(both report `IOutboxStoreCapabilities.SupportsSentTracking` as false).

The `IOutboxStore` failure members that take only a message id remain on the contract for consumer code.
No shipped drain calls them, and their ownership check is per store: SQL Server matches the stored owner's
process prefix (`Requests/OutboxFailureMark.cs:110-112`), and PostgreSQL's carries no ownership term.

### Retry floor and backoff (R1)

`F` is `FailureBackoffFloorSeconds` per store (default 30 s, validated to exceed the poll interval). The
publisher records a failure with no schedule, so its gate is the floor alone. The processor computes a
schedule from `IBackoffCalculator` (default: exponential, 1 s base, jitter) and passes it to the
claim-scoped member, which stores the later of the caller's schedule and the floor:

| store | how the gate is written |
|---|---|
| SQL Server, PostgreSQL, Oracle, MongoDB, Redis, Elasticsearch, Marten | the caller's instant is converted to a delay on the dispatcher, the maximum of that delay and F is taken, and the result is anchored on the store's clock, so no dispatcher clock reaches the persisted gate (Marten: `clock_timestamp() + GREATEST(F, delay)`, `MartenOutboxClaims.ClaimCompletion.cs:108-109`; RED-detected by `MartenOutboxClaimClockSkewShould.ARetryDelayFromAClockRunningAhead_IsMeasuredOnTheDatabaseClock`) |
| InMemory | the process clock on both sides |

A delay shorter than F cannot be expressed through ordinary use: relaxing the floor requires inverting the
maximum. `IBackoffSchedulableOutboxStore` is still implemented by six stores and forwarded by decorators;
no shipped drain calls it.

### Leadership fencing (F1)

**When fencing is active.** When an `ILeaderElection` is registered or an `ILeaderProcessingGate`
resolves, and `OutboxDeliveryOptions.SingleActiveWriter` is not set (`AsSingleWriter()`), the host refuses
to start unless a gate is present and the store implements `IFencedOutboxStore`,
`IFencedClaimScopedOutboxStore` and `IFencedDeadLetterableOutboxStore`
(`OutboxFencingStartupInvariant.EnsureFencingCapableStore`, `OutboxFencingStartupInvariant.cs:52`, called
from `OutboxPrerequisiteValidator` and the processor constructor). Registration is probed with
`IServiceProviderIsService`, so the election is not constructed merely to be validated.

| store | fencing |
|---|---|
| PostgreSQL, Oracle | the fence row is locked and advanced in the same statement or block as the claim or completion it authorises |
| SQL Server | a dedicated `OutboxFence` table, advanced by `MERGE … WITH (UPDLOCK, HOLDLOCK)` in the same transaction as the guarded write (`SqlServerOutboxStore.ClaimCompletion.cs:86-96`); cleanup never touches it |
| InMemory | one in-process lock spans the high-water check and the mutation it guards |
| MongoDB, Redis | none. They can express the comparison but cannot keep the high-water durable across failover or replica promotion, so they do not offer the fenced contract. Under a leader election they require `AsSingleWriter()` |
| Elasticsearch, Marten | none. Under a leader election they require `AsSingleWriter()` |

**A refusal is a returned value.** Fenced members return `OutboxCompletionOutcome`. `FenceRefused` is
tenure-scoped: a newer tenure exists, and the caller stops writing for the rest of the cycle.
`ClaimLost`, `AlreadyTerminal` and `MessageNotFound` are row-scoped: the caller records the outcome and
continues with the rest of its batch. The fence is judged before the row-level terms, because a
superseded tenure fails those too and must not be reported as a lost row. Infrastructure faults throw.
`OutboxFenceRefusedException` (and its subtypes `StaleOutboxFencingTokenException`,
`OutboxFencingTokenUnavailableException`) is still recognised by both drains for consumer stores that
throw; no first-party store throws it.

**Captured authority.** An `OutboxProcessor` run captures one leadership token and presents it for its
claim and every completion; a later token reported by the gate never relabels an old claim. Once a store
reports a tenure refusal, new admissions at that token or an older one stop, across every processor and
publisher sharing the same `ILeaderProcessingAuthorityDomain.AuthorityDomain` object (reference identity,
so unrelated elections with equal numeric tokens do not affect each other). Work admitted before the
refusal may still complete and is joined. The returned count is accepted dispatches, not durable
completions (`OutboxProcessor.Tenure.cs`).

**A fenced-out leader relinquishes.** When the fence refuses a token the gate still reports as current,
both drains read the store's recorded high-water (`IFencedOutboxStoreDiagnostics`) and pass it to
`ILeaderProcessingGate.RelinquishAsync(observedHighWater, …)`; on an election that can raise its counter
(`IFencingTokenFloor`: SQL Server, PostgreSQL, Redis, Consul, InMemory) the next token is
`max(counter, high-water) + 1`, so one relinquish resumes delivery (`RelinquishAboveTheFenceHighWaterShould`).
A row-scoped refusal does not relinquish.

**What the fence does not do.** A superseded leader still delivers; the fence refuses its completion
afterwards and cannot recall the transport send. The multi-transport completion members
(`MarkTransportSentAsync`, `MarkTransportFailedAsync`, `MarkTransportSkippedAsync`,
`UpdateAggregateStatusAsync`, SQL Server only) take no token.

**Diagnostics.** Stores implementing `IFencedOutboxStoreDiagnostics` (discovered through
`store.GetService`) expose `GetFencingHighWaterAsync()` and `ResetFencingHighWaterAsync(newHighWater,
force, ct)`. Lowering the mark requires `force: true` and re-admits any leader below the new value.

### The drains

`OutboxBackgroundService` is opt-in: `EnableBackgroundProcessing()` on the outbox builder or
`AddOutboxHostedService()`. It drives a registered `IOutboxPublisher`, or otherwise the registered
`IOutboxProcessor`, resolving each in its own asynchronous scope. **A host that seats the worker with nothing it can drive refuses to start**
instead of starting and failing every poll: no `IOutboxProcessor` and no `IOutboxPublisher` (or, when partitioned,
no processor, since the partition loops never use the publisher), and likewise the framework's default processor
with no `IDeadLetterQueue` registered. The refusals are a start-up validator registered ahead of the worker; they
ask the container what is registered and construct nothing, so a consumer's own processor is never activated by
the check and is never refused for lacking a dead-letter queue. `AnOutboxDrainWithNothingToDriveRefusesToStartShould`
and `ADefaultProcessorWithNoDeadLetterDecisionRefusesToStartShould` hold both sides: each refused configuration
fails at start, and each working one (a consumer processor, a consumer publisher, the builder path, a disabled
worker) still starts and is driven. `MessageBusOutboxPublisher` runs three
loops — `PublishPendingMessagesAsync`, `PublishScheduledMessagesAsync` (`ProcessScheduledMessages`, default
on) and `RetryFailedMessagesAsync` (`RetryFailedMessages`, default on) — and each delegates to
`DrainClaimedBatchAsync`, whose first act is the atomic claim. The floor is part of every claim predicate.
Where a tenure is active and no token is available, the publisher fails closed rather than using the
unfenced members.

**Lease budget (R2″).** `OutboxClaimLeaseBudget` reads the elapsed time on the dispatcher's monotonic clock,
started before the claim is sent, so it can only over-count the time the store has charged; it decides when
to stop starting publishes, never whether a row is claimable, so D2 is unaffected.

**Delivery ceiling (R3′).** `OutboxProcessor.ResumePendingDispositionAsync` compares the claimed row's
delivery count with `MaxDeliveryCount` before publishing. `MessageBusOutboxPublisher` has no dead-letter path
and does not apply the ceiling.

**Staging inside the relational inbox's transaction.** When a dispatch carries the relational inbox's
transaction (`SqlInboxTransactionScope`) and the outbox store offers `ITransactionalOutboxPreparer`, the
staging middleware stages each message on that transaction, so the inbox's processed mark and the emitted
rows commit or roll back together; a transaction on a different server or database fails the dispatch.
SQL Server's store offers it. PostgreSQL, Oracle and the reflection-metadata SQL Server registration do not:
they stage in a separate commit and log a warning, so a failure after staging can leave emitted rows whose
processed mark rolled back, and a redelivery emits them again.

**Wake.** A message staged in this process by the outbox staging middleware signals
`OutboxDispatchSignal` after the staging batch commits, waking the background drain at once. A message
staged by another process, through `MessageOutbox`, or by an `ITransactionalOutboxWriter` inside the
consumer's transaction waits up to `PollingInterval`, except on PostgreSQL with
`PostgresOutboxStoreOptions.NotificationChannel` set (opt-in): every stage then also issues `pg_notify` in
the staging statement batch (`Requests/InsertOutboxMessage.cs`), so it is delivered on commit and never for
a rolled-back stage, and each host's `PostgresOutboxNotificationListener` holds one dedicated connection that
`LISTEN`s and raises `OutboxDispatchSignal`, waking every listening drain. A notification lost while the
listener reconnects (capped exponential backoff, a wake after every resubscribe) costs at most one interval,
so polling stays the recovery path; a scheduled stage is not notified. Signals coalesce; with partitioned
processing one partition wakes per signal. Evidence: `OutboxBackgroundServiceWakeShould`,
`OutboxStagingWakesTheDrainShould`, and `PostgresOutboxNotificationWakeShould` (real PostgreSQL, real DI: a
stage from a second instance is dispatched in milliseconds with the channel, and only on the 8 s poll
without it).

**Staging stage presence.** When an outbox store or `IOutboxStagingCapability` is registered, some
registered implementation type takes `IOutboxWriter` or `IScheduledOutboxWriter` in a public constructor,
and no composed pipeline seats `OutboxStagingMiddleware`, the host refuses to start
(`src/Dispatch/Excalibur.Dispatch/Configuration/OutboxStagingPresenceValidator.cs`). An outbox written only
outside handlers — for example by event-sourcing repositories — starts. A writer consumer created by a
factory or a service locator is not seen by this check.

### Persisted retry ownership and classification

Each persisted outbox attempt owns the retry budget for its exact message and context. Both drains
establish ownership around the dispatch or adapter send; nested framework retry middleware does not start a
second budget for that identity, while different nested messages keep their own policy. Each transport
delivery has a separate identity, and ownership ends before completion is persisted. The facade's retry
count excludes the initial attempt; a registered `IBackoffCalculator` takes precedence over the fixed
calculator.

Failure classification travels back through an attempt-local ledger keyed by result reference, so a copied
result cannot borrow another's classification and a late report from an earlier attempt cannot change the
current one. A failed fanout is terminal by classification only when every failed destination is
established permanent or poison. `MessageFailureKind.Uncertain` (an acknowledgement that does not establish
acceptance) takes bounded retry. An unclassified failure is `Unknown`: the worker persists version-1
disposition evidence `Unknown`/`Unknown` with the observed attempt count under its current claim and fence,
and later drains hold that source for explicit review instead of republishing, acknowledging, discarding or
retiring it. `RetryFailedMessagesAsync` does not clear the hold; recovery means stopping competing drains,
acquiring fresh authority and replacing the marker through a claim-scoped conditional failure write,
resuming only after `Applied`. Legacy `Unknown`/`MaxRetriesExceeded` evidence keeps the exhausted
disposition.

If the dead-letter disposition faults, the processor persists the attempt count and pending-disposition
evidence in `LastError` under the original claim, and a recovered claim retries the disposition without
another transport send. Retirement records the maximum of the reported and stored attempt counts.

Caller cancellation observed before classification propagates without recording a delivery failure or a
breaker failure, including when a transport wraps it; an independent transport timeout with an uncancelled
caller is a delivery failure. A successful delivery followed by a failed mark-sent write leaves the claim
for recovery and can be redelivered. SDK-internal retries inside a transport call are outside this
accounting.

### A row that cannot be decoded

In `OutboxProcessor`, a row whose body cannot be decoded — empty body, unresolvable type name, payload not
of its declared shape, unbindable metadata — is dead-lettered on first encounter with a deserialization
reason, and the circuit breaker is neither entered nor charged, because the decode happens before the
breaker. Healthy rows in the same batch are still delivered. `MessageBusOutboxPublisher` restores its own
`IPayloadSerializer` format before calling an adapter; an invalid row there follows its failed-attempt
reporting and is never marked sent or handed to an adapter.

The staged body is the serialized message, written as its runtime type; identifier, type name and metadata
travel beside it on the row. `MessageBusOutboxPublisher` stages only `IDispatchMessage` instances. New rows
prefer the declared `MessageName`; an unnamed contract stores the runtime type's full name and assembly
name without version, so durable generic contracts should declare a stable name. A worker must register
its durable message types itself (and, under Native AOT, the serializer's generated metadata); registration
performed while staging in another process does not carry over.

### Dead-letter disposition

The default processor has no dead-letter default: resolving it without a registered `IDeadLetterQueue`
throws `InvalidOperationException`. Register a durable queue (`AddSqlServerDeadLetterQueue`, or
`WithSqlServerDeadLetterQueue` on the outbox builder) or `NullDeadLetterQueue.Instance` to choose discard.

**Order: enqueue, then mark.** The dead-letter entry is written before the row's terminal transition.
A crash between the two leaves an entry for a row that is still claimable — a visible duplicate on redrive —
rather than a terminal row with no entry, which would be a silent loss.

**S-c — an entry is actionable only while its message is not claimable. UNVERIFIED.** When the terminal
transition is refused synchronously (any non-`Applied` outcome), the processor withdraws the entry
(`OutboxProcessor.CompensateDeadLetterEntryAsync`). That holds only when: (1) the queue instance the
processor holds implements the admin surface that exposes withdrawal — a type test sees only the outermost
object, so a consumer decorator that does not re-declare it disables withdrawal, and `IDeadLetterQueue`
has no `GetService` probe; (2) the withdrawal succeeds — a failure is logged, not retried; (3) it
completes within its own bounded timeout, which the drain's cancellation does not cancel; (4) the enqueue
does not throw after writing — that call is not inside a `try`, so a throw after the external write leaves
no handle to withdraw. Nothing reconciles an entry against its message later, so a broken instance of S-c
is never repaired.

**L1 — a message is never both delivered and actionable in the dead-letter queue.** Derived from S-c and
D1, both UNVERIFIED, so L1 is UNVERIFIED.

**L2 — a dead-letter replay fires at most once per entry. UNVERIFIED.** `ReplayCoreAsync`
(`Excalibur.Outbox.SqlServer/SqlServerDeadLetterQueue.cs`) first sets replayed where the entry is not
already replayed, and only the caller whose update changed a row invokes the handler. A handler that throws
releases the claim. If the process stops between winning the claim and delivering, or the release fails,
the entry stays flagged replayed without having been delivered, and that state is indistinguishable from a
successful replay; the read that resolves an entry carries no replayed predicate, so such an entry can
still be replayed by id.

### Ordering

A claim hands out messages ordered by `PartitionKey`, then `SequenceNumber`, then creation time on SQL
Server, PostgreSQL and Oracle. By default that is a sort, not a per-key guarantee: a leased, backing-off or
scheduled row is skipped, so sequence 2 of a key can be published while sequence 1 is undelivered. The
in-memory store orders by priority, then creation time.

**Opt-in per-key ordering.** `EnforcePartitionOrder` (off by default; `SqlServerOutboxProcessingOptions`,
`PostgresOutboxStoreOptions`, `OracleOutboxStoreOptions`) adds a claim term: a row with a partition key is
not claimed while an earlier undelivered row of the same tenant and key exists (by sequence number, then
creation time, then id). On SQL Server an earlier row blocks while it is Staged, Sending, Failed or
PartiallyFailed. With it on, a key delivers in sequence order across claims, drains and retries, at the cost
of one message in flight per key and head-of-line blocking until the head is sent or dead-lettered. Rows
without a partition key are unaffected.

### Prepared submission (W1-W4)

A caller that must decide *whether a message was accepted* — rather than fire and forget — asks the
selected store for `IOutboxPreparer`, freezes one submission with `PrepareMessageAsync(message,
admissionExpiresAt, ct)`, and executes it with `StageAsync(ct)`. The split exists so that encoding,
which is caller-visible and can fail, happens before anything is durable, and so that a retry presents
the *same* bytes and the *same* identity rather than a freshly encoded equivalent.

**Which stores offer it.** SQL Server, whose receipt evidence is the shipped `[dbo].[OutboxSubmissions]`
table, and InMemory, which retains evidence only for the lifetime of its store instance and therefore
provides no crash recovery — it is a test substrate, not a durable one. The remaining stores in the
polling family do not offer the capability; a host that asks for it on one of those does not get a
silently weaker path, because the capability is discovered on the outer store rather than assumed.

**Decorators mediate, never bypass.** The capability is discovered on the selected *outer* store, so a
decorator either forwards it or withholds it. A caller that reaches past a decorator to an inner
concrete provider loses that decorator's configured payload transform — which is why resolving an inner
store to obtain this capability is not supported.

**What a caller does with each `OutboxStageResult`.** `Staged` and `AlreadyStaged` are both success: the submission
is durable exactly once. `Conflict` is a programming error — the identity was reused for different
content — and retrying cannot fix it. `Unknown` and `AdmissionExpired` are *unresolved*, not failed: the
message may or may not be in the outbox, and the only sound responses are to retain the handle and
reconcile, or to let the reconciliation service below do it.

## Fault model

The guarantees above hold under process crash, process pause, transport failure and duplicate delivery,
given the assumptions below.

**D2 — single-clock decisions.** Every polling store decides lease expiry, floor and schedule eligibility on
one clock shared by all its dispatchers:

| store | clock | mechanism |
|---|---|---|
| SQL Server, PostgreSQL, Oracle | database server | the predicate and the stamp are terms of one statement |
| Marten | PostgreSQL server | `clock_timestamp()` for the claim cutoff, the stamp and the floor. Candidates are pre-filtered by the dispatcher's clock and re-checked against database time after the claim (`MartenOutboxStore.cs:219-226`), so a scheduled message is never delivered early; a dispatcher clock running behind the database defers a due scheduled message by up to the skew |
| MongoDB | MongoDB server | `$expr` over `$$NOW`; every instant on `MongoDbOutboxDocument` is a BSON date |
| Redis | Redis server | `redis.call('TIME')` inside the claim and completion scripts |
| Elasticsearch | the Elasticsearch node | painless scripts reading `System.currentTimeMillis()` |
| InMemory | the hosting process | single process by construction; development and testing only |


## The change-feed family (`ICloudNativeOutboxStore`)

Cosmos DB, DynamoDB and Firestore implement `ICloudNativeOutboxStore`, which does not derive from
`IOutboxStore`. S1, R1, R2, R3 and F1 do not apply to them. They are built for the change-feed pattern:
write the message in a transactional batch, let the provider's change feed trigger a function, publish,
mark published. Concurrency is decided by the trigger infrastructure (one lease per partition) when the
trigger is the platform's (an Azure Functions or Lambda event source). The in-process subscription these
packages return holds no lease and gives no delivery guarantee; see *Push subscriptions* below.
`GetPendingAsync` is a plain read: **two processes polling it on one partition receive the same
messages.**

**Ordering.** `GetPendingAsync` and `ClaimPendingAsync` return messages in staging order: Cosmos DB and
Firestore order the query by `createdAt`; DynamoDB reads a global secondary index keyed on partition and
creation time. That index is eventually consistent, so a just-staged message can be absent from the next
read (a latency property; the row is durable on the base table). **UNVERIFIED**: no test locks this
ordering.

**A DynamoDB pending read finds an unsent message whatever sits ahead of it, and reads in proportion to
what is pending.** A DynamoDB query's `Limit` caps the entries it reads, before its filter runs, so a page can
match nothing without being the end. Two mechanisms, both in `DynamoDbOutboxStore`:

- *The index is sparse.* It is keyed on `createdAt`, and the write that publishes a message removes that
  attribute (`MarkAsPublishedAsync`, `BuildMarkPublishedTransactItem`), so a published message is absent from
  the index. The creation instant is kept in `createdOn`.
- *The read pages.* `GetPendingAsync` and the claim's nomination follow the continuation until the batch is
  full or the index is exhausted, so entries that are read and filtered out (messages leased by another
  claimant, and messages an earlier version published without removing the key) do not hide what is behind
  them.

Evidence, against DynamoDB Local (`DynamoDbOutboxStoreClaimAtomicityShould`): an unsent message behind more
published ones than a batch is read and claimed; a published message is absent from the index, read directly;
an unleased message behind 1,001 leased ones is claimed; publishing twice succeeds. The second and third are
each mutant-proven. Not run against the AWS service.

Limits: messages published by an earlier version keep `createdAt` and stay in the index until their TTL
removes them, so reads cost more until then; with the TTL disabled they never leave, and such a table needs
`createdAt` removed from its published items once. A message that can never be published has no terminal
state in this store and stays at the head of its partition.

**A Firestore claim reaches an unleased message behind leased ones.** The lease is not part of the Firestore
query (an inequality on the lease field would drop every message that was never claimed), so a page of
candidates can be entirely leased by another claimant. `FirestoreOutboxStore.ClaimPendingAsync` pages past
them until its batch is full or a short page ends the partition's unpublished messages. A candidate whose
lease is live in the read is skipped without a transaction; one that looks claimable is still re-read and
re-tested inside the transaction, so the skip cannot hand out a leased message. Evidence, against the
emulator: `FirestoreOutboxStoreClaimAtomicityShould.ClaimAnUnleasedMessage_BehindAFullBatchLeasedByAnotherClaimant`,
mutant-proven. Cost: one extra query per batch of leased messages ahead. Not run against the service.

### The claim capability — `ICloudNativeOutboxStoreClaim`

`ClaimPendingAsync(partitionKey, batchSize, claimantId, ct)` returns a set disjoint from every concurrent
call on the same partition. Each returned message carries a lease naming its claimant and the instant it
was stamped, and is not claimable again until that instant plus the configured lease timeout `L` has
elapsed. This is S1 and a lease; it is not fencing.

| provider | the atomic step | the loser observes |
|---|---|---|
| Cosmos DB | `ReplaceItem` under `IfMatchEtag` | `412 PreconditionFailed` |
| DynamoDB | `UpdateItem` under a `ConditionExpression` naming the lease | `ConditionalCheckFailedException` |
| Firestore | read and write inside one `RunTransaction` | the transaction aborts and re-runs |

The Cosmos predicate reads `c.leasedAt`; every persisted property on the Cosmos document is mapped
explicitly for both System.Text.Json and Newtonsoft so a consumer-supplied client cannot rename it and make
every row read as unleased.

**Clock skew is part of this duplicate window.** Lease eligibility is decided on the claimant's clock,
because none of the three primitives exposes a server clock to a conditional write. With `d` the largest
clock difference between two claimants, the lease excludes a second claimant if and only if `d < L`. When
`d ≥ L`, a claimant whose clock runs ahead re-claims a message another claimant is still publishing, with
no fault involved, and both publish it. **UNVERIFIED by test**: there is no server-clock primitive to
assert against.

**The trigger and the claim-based poller are mutually exclusive.** The trigger does not observe the
claim's lease, so combining them publishes the same message twice. A host that registers both an
`IChangeFeedSubscription<CloudOutboxMessage>` and the claim-based drain is refused at start
(`OutboxDeliveryExclusivity`, checked from `OutboxPrerequisiteValidator.Validate`). A subscription the
consumer constructs and starts without registering it is not seen by this check.

### Shard succession (DynamoDB Streams subscription)

While `DynamoDbOutboxStreamsSubscription` is active its feed does not end because the stream's shards
changed. The shard set is read again before every poll (`DiscoverShardsAsync`): a shard that reports
itself closed is remembered and not reopened; a shard that appears later is a successor and is read from
its start, whatever start position was configured; an iterator that expired is replaced at the last
record read from its shard; a stream that reports DISABLED throws instead of completing. A failed refresh
keeps the shards already open, logs a warning and is retried on the next poll.

Evidence: `DynamoDbOutboxStreamsSubscriptionShardRotationShould`, six arms against a faked Streams client.
The successor-position, resume-position and closed-shard arms are each mutant-proven. **Not verified
against DynamoDB or DynamoDB Local**: neither can be made to roll a shard on demand, so the client's real
responses at rollover are taken from the AWS API reference, not observed.

Limits: an iterator that expires on a shard opened at `LATEST` before any record was read from it is
reopened at `LATEST`, and an insert made in between is not pushed. Starting from a continuation token is
not supported: the request names no sequence number and the first read fails.

### Push subscriptions: what is delivered, and what is not

**Guarantee: none of delivery. A push subscription is a notification feed, and a publisher built on it
alone is at-most-once.** `SubscribeToNewMessagesAsync` returns a reader. The send, the
`MarkAsPublishedAsync` call and any retry are the caller's loop. No type in this framework reads an outbox
subscription, sends from it, or calls `ClaimPendingAsync`; `OutboxBackgroundService` drives `IOutboxStore`
only. There is no sweep. The claim described above is a primitive for a poller the caller writes.

| | Cosmos DB change feed | DynamoDB Streams | Firestore listener |
|---|---|---|---|
| Position after a restart | the checkpoint, if an `IChangeFeedCheckpointStore` was given to the store; otherwise `StartPosition`, default now | `StartPosition`, default `LATEST`; nothing is persisted | none needed: the first snapshot carries every unpublished message |
| Stored while no subscriber ran, default options | **not delivered** (0 of 5) | **not delivered** (0 of 5) | delivered (5 of 5) |
| Same, `StartPosition.Beginning` | delivered (5 of 5) | delivered while the stream retains it (5 of 5); a message published since is delivered again, because its insert record is replayed (`KnownGap_RedeliverAPublishedRow_WhenStartedFromTheBeginning`) | n/a |
| Failed send, recorded with `IncrementRetryCountAsync` | delivered again (2 deliveries) | delivered again (2 deliveries) | delivered again (2 deliveries) |
| Failed send, not recorded | **not delivered again** (1 delivery) | **not delivered again** (1 delivery) | **not delivered again while the listener runs** (1 delivery) |
| Marked published | not delivered again | not delivered again | not delivered again |
| Two subscribers, one outbox | both deliver every message (5 and 5) | both deliver every message (5 and 5) | both deliver every message (5 and 5) |
| Feed retention (vendor documentation) | no fixed period; latest version of each document only; a deleted or expired document leaves the feed | 24 hours | none: a listener is a live query |

How the redelivery of a recorded failure is achieved: the Cosmos DB reader yields every unpublished
document the feed surfaces, created or updated (`CosmosDbOutboxChangeFeedSubscription.ReadChangesAsync`);
the DynamoDB reader admits `INSERT` and `MODIFY` records whose new image is unpublished
(`DynamoDbOutboxStreamsSubscription.IsUnpublishedWrite`); the Firestore reader admits added and modified
documents of a query that holds unpublished messages only
(`FirestoreOutboxListenerSubscription.ProcessSnapshot`). Any write to an unpublished message redelivers
it, including the lease stamp of a claim. The redelivery is immediate and has no backoff or ceiling.

**A Firestore subscription that can no longer deliver says so.** The subscription is active before its
listener is opened, so the first snapshot is not discarded when it arrives during start-up. If the
listener stops after an error, or a document in a snapshot cannot be read, `ReadChangesAsync` throws that
exception after returning what was already received; `StopAsync` and `DisposeAsync` do not throw. The
DynamoDB reader throws on a record it cannot identify and on a disabled stream.

Evidence, against the Cosmos DB emulator, LocalStack and the Firestore emulator
(`tests/integration/Excalibur.Integration.Tests/Data/Outbox/`): `CosmosDbOutboxChangeFeedSubscriptionDeliveryShould`,
`DynamoDbOutboxStreamsSubscriptionDeliveryShould`, `FirestoreOutboxListenerSubscriptionDeliveryShould`.
In each: `RedeliverARow_WhenItsFailedSendIsRecorded_AndNotOtherwise`, `NotDeliverARowAgain_WhenItIsMarkedPublished`,
`KnownGap_DeliverEveryRowToBothOfTwoSubscribers`; for Cosmos DB and DynamoDB
`KnownGap_NotDeliverRowsStoredBeforeASubscriptionOnDefaultOptions`,
`DeliverRowsStoredBeforeASubscription_WhenStartedFromTheBeginning` and the arm that runs the query below;
for Firestore `DeliverRowsStoredBeforeASubscription`,
`DeliverTheFirstSnapshot_WhenItArrivesBeforeTheListenerCallReturns`,
`FaultTheEnumeration_WhenTheListenerStopsAfterAnError` and
`FaultTheEnumeration_WhenADocumentInTheSnapshotCannotBeRead`. The `KnownGap_` arms assert the loss; they
change when the loss is closed. The redelivery arms on DynamoDB and Firestore, and the three Firestore
start-up and fault arms, are each mutant-proven. Not run against the Azure, AWS or Google services.

Finding stored-but-unpublished messages: `GetPendingAsync` per partition, or, across partitions, with the
default names: Cosmos DB `SELECT c.id, c.partitionKey FROM c WHERE c.isPublished = false`; DynamoDB a scan
of the `ix_pk_createdAt` index with `isPublished = :false` (the index holds unpublished messages, plus
messages published by an earlier version until their TTL); Firestore
`WhereEqualTo("isPublished", false).OrderBy("createdAt")` on the collection.

### Checkpoint durability (Cosmos DB change-feed subscription)

Checkpoint persistence is best-effort and fails open. `CosmosDbOutboxChangeFeedSubscription.ReadChangesAsync`
yields a page's events before saving that page's checkpoint and catches a save failure, so delivery
continues; on restart the redelivery window reaches back to the last saved checkpoint. After a configurable
number of consecutive save failures (default 10) the subscription reports `IsCheckpointDegraded` and
`CheckpointLag` while continuing to deliver. The default checkpoint store is in-memory and does not survive
a restart; this guarantee applies only with a durable store.

**A checkpoint is never moved by a writer whose view of it is stale.** `IChangeFeedCheckpointStore.AdvanceAsync`
is a compare-and-set: it persists a token only while the store still holds the token the caller last
loaded or last advanced to (or holds none, for a first write), and otherwise reports `Superseded` having
written nothing. Continuation tokens are opaque and unordered, so this — not a comparison of positions —
is what stops a second reader of one subscription, or one that paused and resumed, from replacing a
newer token with an older one and causing every change between the two to be redelivered after the next
restart. The Cosmos DB store decides it in the service: a first checkpoint is a create, refused when a
document exists; a later one replaces the document conditional on the ETag of the copy whose token was
verified (`Excalibur.Data.CosmosDb/ChangeFeed/CosmosDbChangeFeedCheckpointStore.cs`, `AdvanceAsync`). No
ETag is kept in process memory, so a cold instance is refused the same way. "No checkpoint" is the
absent record and nothing else: a load returns exactly what was last accepted, and an empty expected
token is rejected.

**Which subscriptions share a checkpoint.** The checkpoint key names the logical reader: the database
id and the container id, and for the generic data subscription also the document type. Subscriptions
that differ in any part keep separate checkpoints. Two that agree in every part are the same reader;
the second to advance is superseded, on the default in-memory store as well as a durable one. There is
no option to override the key.

**A superseded subscription stops.** It logs an error, deactivates, and `ReadChangesAsync` throws
`ChangeFeedCheckpointSupersededException` (an `InvalidOperationException`) carrying the checkpoint key; it
does not retry the write and does not continue reading as though it held the position. The page it had
just yielded has already been delivered — this bounds the checkpoint, not delivery, and two live readers
of one subscription each deliver what they read until one is superseded. Handlers MUST be idempotent.

**An advance that throws is not taken for another reader.** Its outcome is unknown, so its token is
remembered. If a later advance is refused and the store holds one of those remembered tokens, that write
did apply: it becomes the expected token and the advance is tried once more. Any other stored token is
another reader's, and the subscription stops. The three subscriptions share one implementation of this
(`Excalibur.Data.CosmosDb/ChangeFeed/ChangeFeedCheckpointCursor.cs`).

Evidence, stores: `ChangeFeedCheckpointStoreConformanceTestKit` (in
`tests/unit/Excalibur.Data.CosmosDb.Tests/ChangeFeed/`). A store that writes blindly fails
`Advance_WithStaleExpectedToken_ShouldBeSupersededAndChangeNothing`,
`Advance_ExpectingNoCheckpoint_WhenOneExists_ShouldBeSuperseded`,
`ConcurrentAdvances_FromTheSameToken_ShouldAcceptExactlyOne` and
`ConcurrentAdvances_FromNoCheckpoint_ShouldAcceptExactlyOne`; one that reads, compares and then writes
fails `ConcurrentAdvances_FromTheSameToken_ShouldAcceptExactlyOne`. The kit is derived for the in-memory
store by `InMemoryChangeFeedCheckpointStoreConformanceShould` and for the Cosmos DB store, against the
emulator, by `CosmosDbChangeFeedCheckpointStoreConformanceShould` in
`tests/integration/Excalibur.Integration.Tests/Data/ChangeFeed/`.

Evidence, callers: `ChangeFeedCheckpointCursorShould` (same unit directory) covers the shared bookkeeping,
including `ReportSupersededAndWriteNothing_WhenAnotherReaderMovedTheCheckpoint` and
`Continue_AfterAnAdvanceThatThrewButWasApplied`. `CosmosDbChangeFeedSubscriptionSupersededShould` covers
the stop, the key (`KeepSeparateCheckpoints_ForTwoDocumentTypesOverOneContainer`,
`StopTheSecond_WhenTwoSubscriptionsHaveTheSameIdentity`) and the exception, for the generic data
subscription.

**Upgrading.** The checkpoint key changed shape. A checkpoint stored by an earlier prerelease is not
read, so after upgrading each Cosmos DB change-feed subscription starts once more from its configured
start position and redelivers from there. The earlier checkpoint documents are left in place and unused.

Known gaps:

- The stop on a superseded checkpoint is tested for the generic data subscription only. This package's
  outbox subscription and the event-store subscription call the same shared implementation, but their
  own stop sequence is UNVERIFIED by a test.
- Two readers of one subscription that receive identical continuation tokens are still told apart: the
  second is superseded even though it wrote the same token. Whether the Cosmos DB service returns
  identical tokens to two readers at the same position is UNVERIFIED.
- A write the Cosmos DB client retries internally after the service already applied it would be
  reported as superseded by this instance's own write, and the subscription would stop. UNVERIFIED
  whether the client does this for a create or a conditional replace.
- The Cosmos DB store reports `Superseded` when an expected checkpoint document is not found. If the
  CONTAINER itself is gone, that is the wrong diagnosis: the subscription stops as though another reader
  had moved the checkpoint. Whether the service distinguishes the two cases in its response is
  UNVERIFIED.
- The Cosmos DB store uses the checkpoint key as the document id. A key longer than the service's id
  limit — reachable with a long database, container and document-type name — makes every advance fail;
  the subscription then reports checkpoint-degraded and keeps delivering. UNVERIFIED against the service.
- The kit is not part of the shipped conformance package, so a consumer-written
  `IChangeFeedCheckpointStore` has no kit to derive; the interface documentation states the cases instead.
- Deleting or externally rewriting the checkpoint document is outside the guarantee.

## Tenant scoping

**The drain is cross-tenant by design.** One dispatcher serves every tenant; each row carries its tenant,
and the drain re-establishes it before handling the message.

**Statements addressed by a row's primary key carry no tenant term.** Mark sent, failed or dead-lettered,
and the aggregate-status update, address the outbox `Id`, which is that table's primary key; the
transport-delivery marks and roll-up address `MessageId`, a foreign key to it. A tenant term on these can
only turn the one correct row into zero rows — leaving a delivered message unmarked and redelivered — and
cannot redirect the statement to another tenant's row. Statistics, retention purges and the fence are
estate-wide operator operations; the statistics result has no tenant field to describe a partition with.
Each relational request declares its tenancy decision at its declaration; that declaration is advisory
(it is not readable by an executor) and is not evidence that a statement carries a term.

**One statement is confined:** the consumer-facing read of a message's transport deliveries on SQL Server
binds a caller-supplied tenant as a server-evaluated predicate
(`Requests/GetTenantScopedTransportDeliveriesRequest.cs:65-67`), so another tenant's message id matches
zero rows. The store trusts the supplied tenant; deciding which tenant a caller may name is the caller's
responsibility. The drain's estate-wide read of the same data is a separate operation not reachable from
the tenant-facing interface.

**Untenanted is a real partition with a reserved key.** On the relational stores the tenant column is
`NOT NULL DEFAULT '__untenanted__'`, and staging binds the value through `KeyedTenantPartition`, which has
no empty inhabitant. The key is non-empty because Oracle folds `''` to `NULL`. A message staged with no
tenant is drained carrying the reserved key — never null, empty or whitespace — on every store, so compare
against the reserved key or use `KeyedTenantPartition.FromStoredValue`, never `TenantId is null`.

**Upgrading an older database.** Run the provider's packaged scripts in order and in full. A tenant column
that is present but nullable is converged by the tenant-totality script; a database provisioned before the
column existed needs the create-schema script first, which adds missing columns idempotently on PostgreSQL
(`ADD COLUMN IF NOT EXISTS`), SQL Server (`COL_LENGTH` guards) and Oracle (data-dictionary-guarded
`ALTER TABLE … ADD`). On PostgreSQL the totality script run first emits a notice and exits successfully; on
Oracle it raises and names the script to run first. Run the upgrade with the processor stopped, after
deploying the package.

On PostgreSQL the create-schema script is also embedded in the assembly, and `AddPostgresMigrator`
configured with only a connection string applies it once and records its checksum. A database it
provisioned refuses to migrate if that script's body later changes, so a schema revision for such
databases ships as a new numbered script rather than an edit to this one.

## What a staged message carries

A staged message's headers contain exactly the values marked on the message context with
`SetPropagatedItem`, plus the store's own envelope keys. No other context state reaches them — in
particular not `IMessageContext.Items`. `OutboundMessage.FromContext` performs the merge and every in-box
store builds its message through it; the postcondition is stated on `IOutboxStore.EnqueueAsync`, and a
custom store that builds an `OutboundMessage` by hand is responsible for it.

**Elasticsearch, in a trimmed or Native AOT executable.** `ElasticsearchOutboxStore` serializes its document
with generated metadata and sends and reads it through the client's transport, so it stores and reads every
field of a message with any `ElasticsearchClient`: one the package builds for a node address, or one the
application built with default settings and handed over. A header value of an application type is stored
there only when `ElasticsearchOutboxOptions.HeaderTypeInfoResolver` covers the type; otherwise
`StageMessageAsync` throws `NotSupportedException` naming the type and nothing is stored. A published Native
AOT executable (`tests/harnesses/ConsumerTypeJsonAotProbe`, modes `outbox` and `outboxshared`, the second also
in an executable that never references the package's registration) drives stage, claim, the completions with
and without a claim, the scheduled and failed reads, statistics, cleanup and the refusal against a real
Elasticsearch. It has been published for win-x64 only. `OutboxStoredDocumentShould` pins the stored bytes of
each document shape through both kinds of client on a host with reflection.

## Retention

Outbox payloads can carry data-subject content and this surface has no per-subject encryption key, so its
erasure guarantee is bounded retention. With `AddOutboxRetention()` and `AddRetentionEnforcement()`
registered and `RetentionDays = N`, after an enforcement pass evaluated at `T` every message whose `SentAt`
is at or before `T − N days` is absent, and every later message is present. `OutboxRetentionContributor`
(`Excalibur.Compliance`) calls `IOutboxStoreAdmin.CleanupAllTenantsSentMessagesAsync` in batches until a
batch removes fewer rows than its size. A dry run, or `RetentionDays <= 0`, deletes nothing and reports
zero. Without `AddOutboxRetention()`, enforcement logs a warning and reports zero for the outbox. Deletion
is by age only, not by subject.

## Consumer obligations

- **Handlers MUST be idempotent.**
- **Register an `IDeadLetterQueue`**, or `NullDeadLetterQueue.Instance` to choose discard. The default
  `IOutboxProcessor` and `IInboxProcessor` throw on resolution without one.
- **On a trimmed or Native AOT host, give `SqlServerDeadLetterQueue` the JSON metadata for your message
  types** through `SqlServerDeadLetterQueueOptions.PayloadTypeInfoResolver`. Where reflection-based
  serialization is unavailable, a message whose type the resolver does not cover is refused with a
  `NotSupportedException` naming the type and is not stored; it is never written through reflection.
  Where reflection is available the stored JSON is unchanged. `SqlServerDeadLetterPayloadJsonShould` holds
  the generated branch to the reflection serializer's bytes. A published Native AOT executable
  (`tests/harnesses/ConsumerTypeJsonAotProbe`) drives enqueue, read-back, replay and the refusal against a
  real SQL Server; it refuses to run where reflection-based serialization is available.
- **Set F above the maximum delivery duration**, and the store's claim lease above the longest time a
  batch can take to publish. A publish still in flight when its lease expires can be re-claimed and
  published again by another dispatcher.
- **Size `MaxDeliveryCount` to the polling cadence**: claims released without an attempt also count, so a
  long transport outage can dead-letter an untried message after that many claims.
- **Seat the staging stage** (`UseOutbox()`, or `OutboxStagingMiddleware` in the pipeline) when a handler
  writes through `IOutboxWriter`; the host refuses to start otherwise.
- **More than one dispatcher process:** register a leader election (which requires a fenced store), or keep
  every dispatch on the shipped claimed drains.
- **The fencing token source must be monotonic for the lifetime of the outbox's fence record**, not only of
  a leadership session. Re-creating the election's backing store can restart its sequence below the
  recorded high-water, after which every claim returns empty and the outbox stops draining without an
  error. Diagnose with `GetFencingHighWaterAsync()`; correct with `ResetFencingHighWaterAsync(…, force: true)`
  only against a fence you have confirmed is poisoned.
- **Test `OutboxCompletionOutcome.Applied` by name** in custom drains, and treat `FenceRefused` as "stop
  writing this cycle" and the row-scoped outcomes as "skip this row".
- **On the change-feed providers,** use the trigger or the claim-based poller, never both; set `L` above
  the maximum delivery duration plus the maximum clock skew between claimants, and run NTP on claimant
  hosts. Only the registered combination (a subscription in the container beside the background drain)
  is refused at start-up; calling `ClaimPendingAsync` yourself while also reading a subscription is not
  detected. On all three engines the write that stamps a claim's lease is itself delivered on the feed,
  so a row one reader has claimed also reaches the subscriber: a duplicate, never a loss. A sweep that
  runs beside a subscription should therefore use `GetPendingAsync`, which stamps nothing, and the
  publisher must be idempotent.
- **On the change-feed providers, delivery is your code.** A publisher that must deliver every staged
  message MUST run `GetPendingAsync` (or its own `ClaimPendingAsync` poller) on a schedule; the push
  subscription alone loses messages stored while it was not running (Cosmos DB and DynamoDB on default
  options) and messages whose failed send was not recorded. Record every failed send with
  `IncrementRetryCountAsync` and stop at your own `RetryCount` limit. Run one subscriber per outbox or make
  receivers idempotent on the message id.
- **The outbox table's primary key MUST be the message-id column alone.** A composite key lets one id
  address several rows: a mark can then mark another partition's message sent (silent loss) or, with a
  tenant predicate, match nothing (endless redelivery). The shipped scripts satisfy this; the shipped
  dead-letter table's composite key is not a pattern for the outbox table.
- **For related-message ordering,** set `PartitionKey` and `SequenceNumber`.
- **MongoDB TTL index:** it expires only sent messages whose `sentAt` is a BSON date. Messages staged by an
  earlier version store instants as a `{ DateTime, Ticks, Offset }` sub-document; the claim and admin paths
  read both shapes, but only the retention sweep removes those rows. During a rolling upgrade an older
  dispatcher does not reclaim a lease stamped as a date by an upgraded one until it is retired. To retire
  the old shape after the rollout, set each instant field to its sub-document's `DateTime` member.
- **Retention is opt-in;** set `RetentionDays` short enough for any per-request erasure obligation, or keep
  subject-identifying data out of outbox payloads.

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

  **An opt-in reconciler now does that reconciling, and what it guarantees is narrower than closing the
  gap outright.** `AddOutboxReconciliation()` registers a background reader that walks the global event
  stream from a durable checkpoint and stages the integration message for any event it finds that has
  none. The guarantee, in falsifiable terms: *for a provider offering a global stream query, every
  appended integration event below the reconciler's checkpoint has had a staging submission accepted by
  the outbox — and the checkpoint never passes an event whose submission was refused.* The event store is
  the obligation record; nothing additional is persisted to mark a message owed.

  Three properties hold it up, each bound by an arm that fails when the property is removed
  (`OutboxReconciliationServiceShould`, mutations named in each arm):

  - a `Conflict` answer counts as ACCEPTED, because the receipt and the message row are written in one
    conditional write, so a receipt existing means the message is there;
  - the admission deadline comes from the reconciler's own clock, never from the event — a deadline
    derived from an old event can arrive already expired and is then refused on every retry;
  - the checkpoint advances only to the last accepted event and stops at the first refusal. Advancing
    past a refusal drops the obligation silently; having no checkpoint at all lets receipt cleanup
    delete the receipt and the reconciler then restages, producing two message rows for one event.

  **What it does NOT establish.** It is opt-in and off by default, so a host that does not register it
  is exactly as described above. It needs a provider offering `IGlobalStreamQuery` (in-memory, SQL
  Server, PostgreSQL, Oracle, SQLite) and an outbox store offering `IOutboxPreparer`; a host asking for
  it without both is refused at start-up rather than polling and recovering nothing. Its arms drive one
  page through fakes and establish what it does with each store answer — not that a real store returns
  those answers for those inputs, which is the store's own conformance. No arm kills a process, and its
  subscription binding and lease renewal are not covered by an arm. Ordering is unchanged: a recovered
  message is staged whenever the reconciler reaches it, which may be long after messages staged live.
- **On default configuration no outbox store stages an event-sourced aggregate's integration events. A host
  that can save one is refused at start-up, and the save itself never stages nowhere.** The event-sourced
  repository stages through `IOutboxPreparer`. Measured per store, through each store's public registration,
  with one integration event type registered:

  | Store | What it offers the repository | Default configuration | To stage |
  |---|---|---|---|
  | SQL Server, in-memory | `IOutboxPreparer`, only when generated `OutboxMetadataSerialization` is registered | refused at start-up, naming the line to add | register `OutboxMetadataSerialization` and an `IPayloadSerializer` (in-memory: read back from the store; SQL Server: not run here) |
  | PostgreSQL, Oracle, MongoDB, Redis, Elasticsearch, Marten | no `IOutboxPreparer` | refused at start-up | not possible; use the transactional strategy where the event store supports it, or deferred publication |
  | Cosmos DB, DynamoDB, Firestore | no `IOutboxStore` at all, so the default strategy resolves to deferred publication beside them | refused at start-up | not possible; deferred publication |

  The start-up refusal needs all three of: a repository whose strategy (chosen, or resolved from the default)
  stages through the store; a store that cannot; and at least one integration event type in the event type
  registry. It names the aggregate, the store, the event type and the setting
  (`EventSourcedRepositoryOptions.OutboxStagingStrategy`). A host with no integration event type registered
  starts unchanged. A registry that cannot list its types gets one warning and no refusal.

  The save is guarded separately, because start-up validation can be removed and a type can be registered
  late: saving an aggregate that raised an integration event throws before the append over a store that cannot
  prepare, and, on the default strategy, beside a change-feed outbox. A repository that states deferred
  publication is not refused: it has said it publishes integration events itself.

  Arms, all in `IntegrationEventStagingPerOutboxStoreShould` unless named otherwise, one case per store, the
  PostgreSQL cases against a real server: `StageTheEventOrRefuseTheHostAtStartUp`,
  `StartAndSaveWhenNoIntegrationEventTypeIsRegistered`,
  `ThrowAtTheSaveInsteadOfStagingNowhereWhenStartUpValidationDidNotRun`,
  `StartWhenTheRepositoryChoseDeferredPublication`, `StageTheEventOnTheDefaultStrategyOverAStoreThatCanPrepare`
  (the event is read back from the in-memory store), and `EventuallyConsistentStagingCapabilityShould`.

  Limits: the start-up check covers repositories registered through `AddRepository`; a repository constructed
  by hand is covered by the save-time refusal only. Eventually-consistent staging is not atomic with the event
  append, so a store that refuses the stage after the append leaves the event appended and unstaged, with the
  save throwing. Only the transactional strategy stages in the same transaction as the append.
- **Exactly-once is not provided.** A publish whose transport accepted it, followed by a crash or a failed
  mark-sent, is redelivered.
- **No outbox store routes by tenant shard.** Every store drains the one database its options name. Under
  tenant sharding, transactional staging writes each row on the shard event store's transaction, so the row
  lands in the tenant's shard database, which the processor never reads. `AddMultiTenancy` with the sharding
  strategy therefore refuses to start while an outbox store is registered
  (`TenantOwnedCapabilityStartupValidator`, arm `ShardingRefusesSharedStoresShould.RefuseASharedOutboxStore`).
  A host that enables sharding without `AddMultiTenancy` is not checked.
- **A single publish is not bounded by the claim lease.** R2″ stops a batch from starting publishes late,
  but one publish longer than a fifth of the lease can still finish after another dispatcher re-claimed it.
- **The delivery count is not kept by Elasticsearch, Marten, MongoDB, Redis or the change-feed stores**; they
  report 0 and R3′ does not apply there.
- **Inbox and outbox commit separately on PostgreSQL and Oracle** (see the drains section).
- **Marten is not fenced.** Under a leader election it requires `AsSingleWriter()`; it does not implement
  `IDeadLetterableOutboxStore`, so the Dispatch-level `AddOutbox<TStore>()` route refuses it, while
  `OutboxProcessor` drains it through `IClaimScopedDeadLetterableOutboxStore`
  (`MartenOutboxClaimScopedDeadLetterShould`).
- **The multi-transport completion members are unfenced** (SQL Server).
- **D1, S-c, L1 and L2 are UNVERIFIED**, and S-c has no repair.
- **The change-feed claim's lease depends on claimant clocks**, and its ordering is untested.
- **Nothing in the framework delivers a Cosmos DB, DynamoDB or Firestore outbox.** There is no drain and no
  sweep for these stores; the push subscription is at-most-once for a message stored while it was not
  running (Cosmos DB and DynamoDB on default options) and for a message whose failed send was not recorded,
  and two subscribers both deliver every message. A recorded failure is redelivered with no backoff or
  ceiling, so a message that can never be sent has no terminal state. Resuming a DynamoDB subscription from
  a continuation token fails, and the Firestore subscription ignores the options it is given.
- **The SQL Server outbox tenant column's totality is UNVERIFIED**: the schema declares it, and no test
  runs the shipped script against a database.
- **Full-field durability is UNVERIFIED on Oracle**: that conformance arm is skipped there, although the
  Oracle statements carry every routing column.
- **New messages from another process wait for a poll** on every store except PostgreSQL with a
  notification channel configured; the channel needs one extra connection per host and does not work
  behind a transaction-pooling proxy.
- **On MongoDB and Kubernetes elections a fenced-out leader's new token comes from the election's own
  counter**, so a counter far below the recorded high-water recovers one tenure per poll.

## Provider maturity

| store | fencing | conformance |
|---|---|---|
| InMemory | in-process high-water | full kit, unit suite |
| SQL Server | durable, `OutboxFence` table | full kit against a container |
| PostgreSQL | durable, co-atomic with the claim | full kit against a container |
| Oracle | durable, co-atomic with the claim | full kit against a container, except full-field durability (skipped) |
| MongoDB | none; `AsSingleWriter()` under an election | kit against a container; retry-floor and ownership arms not confirmed green — **UNVERIFIED** |
| Redis | none; `AsSingleWriter()` under an election | full kit against a container |
| Marten | none; `AsSingleWriter()` under an election | kit against a container, not confirmed green — **UNVERIFIED** |
| Elasticsearch | none; `AsSingleWriter()` under an election | dedicated claim lock against a container; full kit not confirmed green — **UNVERIFIED** |

## Evidence

The shared conformance suite is `OutboxStoreConformanceTestKit`
(`src/Excalibur/Excalibur.Testing.Conformance/Conformance/OutboxStoreConformanceTestKit.cs`), a shipped type
in the consumer testing package; a custom store derives from it to check itself against this contract. It
is derived for SQL Server, PostgreSQL, Oracle, MongoDB, Marten, Redis, Elasticsearch and InMemory. Every
container-backed deriver asserts Docker is available, so a missing container fails rather than passing.
Arms that need a store to stage foreign or unadvanced state return early where the store exposes no way to
stage it; `ReclaimFloorSuite_ShouldExerciseThisStoreOrNotDeclareIt` and
`OwnershipSuite_ShouldExerciseThisStoreOrNotDeclareIt` fail a suite that declares such a seam and then
stages nothing.

| guarantee | arm |
|---|---|
| Families exclusive | `OutboxCapabilityMatrixShould` |
| Bounded store refuses | `OutboxCapacityEvictionShould`: `RefuseToStage_RatherThanDiscardAnUnsentLeasedMessage` (safety), `EvictTheDeliveredMessage_WhenOneIsAvailable` and `EvictTheDeadLetteredMessage_RatherThanRefusing` (liveness) |
| D1 | none — **UNVERIFIED** |
| S1 | `GetUnsentMessagesAsync_ConcurrentClaimers_ShouldReceiveDisjointSets` |
| R1 | `MarkFailed_WithinTheFloor_ShouldNotBeReclaimable_ReservedPath`, `MarkFailed_WithinTheFloor_ShouldNotBeReclaimable_UnclaimedPath` (safety), `MarkFailed_AfterTheFloorElapses_ShouldBecomeReclaimable` (liveness), `MarkFailed_ByTheClaimOwner_ShouldRecordAndRelease`; Oracle skew: `OracleOutboxBackoffFloorClampShould` |
| R2 | `MarkFailed_ByANonOwner_ShouldNotReleaseTheClaim`; no arm binds two claim cycles of one process — **UNVERIFIED** for that case |
| R2′ | `OutboxMarkSentIgnoresTheClaimShould` (processor), `RecordTheSendThroughTheFence_WhenTheClaimScopedMarkReportsClaimLost` (publisher, fenced fallback); the processor's fenced fallback has no arm |
| R3 | `MarkFailedAsync_ShouldSetRetryCount`, `MarkFailed_StaleLateReport_ShouldNotLowerTheAttemptCount` |
| R2″ | `OutboxProcessorClaimLeaseBudgetShould` (both processor paths, safety and liveness), `MessageBusOutboxTenureShould.StopPublishingTheBatch_WhenTheClaimLeaseIsNearlySpent` |
| R3′ | `OutboxProcessorDeliveryCeilingShould`; real databases: `SqlServerOutboxSchemaScriptShould.AddTheDeliveryCountToAnEarlierTable_AndCountEveryClaim`, `PostgresOutboxClaimCountsDeliveriesShould`, `OracleOutboxClaimCountsDeliveriesShould` |
| Per-key ordering | `SqlServerOutboxSchemaScriptShould.HoldSequenceTwoBehindSequenceOne_OnlyWhenPartitionOrderIsEnforced`, `PostgresOutboxPartitionOrderShould`, `OracleOutboxPartitionOrderShould` (real databases; liveness: another key and the option off still claim) |
| Inbox and outbox commit together (SQL Server) | `InboxAndOutboxCommitTogetherShould` (real SQL Server) |
| A failed Elasticsearch read is an error | `ElasticsearchOutboxIndexAndFailedReadShould.ThrowFromTheClaim_WhenElasticsearchRefusesTheSearch_AndClaimOnceItAnswers`, `.ThrowFromEveryOtherRead_WhenElasticsearchRefusesIt_AndAnswerOnceItCan` (real Elasticsearch under an index read block; each pairs the refusal with the same read answering once the block is lifted, so a store that throws on everything cannot pass). The drain continuing after a throwing claim: `OutboxProcessorShould.ReuseAfterProducerFailure`, `global::Excalibur.Outbox.Tests.OutboxBackgroundServiceShould.ExecuteAsync_ContinuesProcessing_AfterException` |
| Elasticsearch header shapes do not conflict | `ElasticsearchOutboxIndexAndFailedReadShould.StageMessagesWhoseHeaderShapesConflict_AndReadEachBackWhole`, `.CreateItsIndex_WithHeadersUnindexed_AndOnlyTheFieldsItQueriesMapped`, `.RefuseAnIndexItDidNotCreate_NamingTheIndexAndTheRemedy_AndUseItOnceRecreated` (real Elasticsearch); natively, the conflicting-shapes step of `tests/harnesses/ConsumerTypeJsonAotProbe` modes `outbox` and `outboxshared` |
| T1 | `SqlServerOutboxMarkBatchFailedGuardsShould`, `SqlServerOutboxSingleMarkFailedTerminalGuardShould`, `SqlServerOutboxMarkFailedLeaseClearShould`, `ElasticsearchOutboxStoreClaimAtomicityShould`; other status-column stores have no dedicated arm |
| F1 | `Fencing_StaleToken_ShouldBeRefusedWithoutApplyingTheMutation`, `Fencing_Refusal_ShouldReportTheHighWaterMark`, `Fencing_CurrentLeaderToken_ShouldClaimAndComplete`, `Fencing_HighWaterMark_ShouldSurviveCleanup`, `Fencing_SupersededLeader_ShouldNeitherMutateNorLoseTheMessage`, `Fencing_ReclaimedMessage_ShouldRefuseTheSupersededMarkSent`, `Fencing_SupersededAfterItsOwnClaim_ShouldRefuseTheMarkSent`; SQL Server under snapshot isolation: `SqlServerOutboxFenceClaimsUnderSnapshotShould`, `NotMisreportAFencedRefusalAsAMissingRow`; InMemory lock shape: `FenceCheckAndGuardedMutationShareOneLockTests` |
| Fencing diagnostics | `FencingDiagnostics_GetHighWater_ShouldReportTheRecordedValue`, `FencingDiagnostics_Reset_ShouldRefuseLoweringWithoutForceAndSucceedWithForce` (skip where the capability is absent) |
| Startup refusal under an election | `OutboxRefusesUnfencedLeaderElectionShould` (refusal, and an election-free host still starts and drains) |
| Staging stage presence | `OutboxStagingPresenceShould` (refusal, plus three starting configurations) |
| Refusal handling in the drains | `DispatchPendingMessagesAsync_AbortsWithNoFurtherWrite_WhenFencedMarkSentReportsRefusal`, `DispatchPendingMessagesAsync_KeepsDraining_WhenFencedMarkSentReportsARowScopedRefusal` |
| Captured authority and relinquish | `OutboxProcessorTenureShould`, `RelinquishTheTenure_WhenTheFenceRefusesATokenTheGateStillReportsAsCurrent`, `NotRelinquish_OnARowScopedRefusal_OrOnceTheGateHasMovedOn`, `MessageBusOutboxTenureShould`, `BatchingOwnershipShould` |
| D2 | `MongoDbOutboxClaimClockSkewShould`, `MartenOutboxClaimClockSkewShould`, `ElasticsearchOutboxClaimClockSkewShould`, `ElasticsearchOutboxRetryFloorClockSkewShould`, `RedisOutboxClaimClockSkewShould` — each with a liveness arm that an expired lease is reclaimed |
| Ordering | `OutboxOrderingPersistenceIntegrationShould` (`ClaimSamePartitionMessagesInAscendingSequenceOrder`, `RestorePartitionOrderingOnReclaimAfterFailure`), `PostgresOutboxKeystoneRoundTripShould`, `OracleOutboxKeystoneRoundTripShould` (`ClaimSamePartitionMessages_InAscendingSequenceNumberOrder_AcrossSuccessiveSingleClaims`), each paired with a round-trip arm (`PersistAndRoundTripTheOrderingColumns`, `PreserveTheCallersCreatedAt_AndCanonicalFields_OnStageThenReload`) |
| Full-field durability | `StageMessageAsync_ShouldRoundTripEveryCallerSuppliedField` (skipped on Oracle) |
| Undecodable row | `OutboxStagedPayloadDrainShould` (dead-lettered without the breaker; a healthy message behind it is delivered) |
| Wake | `OutboxBackgroundServiceWakeShould`, `OutboxStagingWakesTheDrainShould` |
| Persisted retry ownership | `OutboxPersistedRetryOwnershipShould`, `MessageBusOutboxPublisherShould`, `RetryOwnershipClassificationShould` |
| S-c | unit arms only — `WithdrawTheDeadLetterEntry_WhenTheFencedMarkIsRefused`, `WithdrawTheDeadLetterEntry_WhenTheTenureHasNoTokenAtAll` (safety), `NotWithdrawTheDeadLetterEntry_WhenTheMarkIsApplied` (liveness); no arm against a real queue — **UNVERIFIED** |
| L1, L2 | none — **UNVERIFIED** |
| Change-feed claim | `CosmosDbOutboxStoreClaimAtomicityShould`, `DynamoDbOutboxStoreClaimAtomicityShould`, `FirestoreOutboxStoreClaimAtomicityShould` — only the concurrent arm exercises the conditional write; the sequential live-lease arm passes without it |
| Change-feed exclusivity | `OutboxRefusesTwoDeliveryMechanismsShould` (refusal, and each mechanism alone starts) |
| Change-feed push delivery and its losses | `CosmosDbOutboxChangeFeedSubscriptionDeliveryShould`, `DynamoDbOutboxStreamsSubscriptionDeliveryShould`, `FirestoreOutboxListenerSubscriptionDeliveryShould` (real engines; the `KnownGap_` arms assert a loss) |
| Checkpoint fail-open | `CosmosDbChangeFeedCheckpointFailOpenShould`: `KeepDeliveringEvents_LogTheFailure_AndDegradeAtTheBound_WhenCheckpointSavesAreForcedToFail`, `PersistTheCheckpointAndResumeFromIt_OnTheHealthyPath` |
| Untenanted partition | `UntenantedPartition_MustRoundTripItsOwnMessage`; shipped scripts: `PostgresOutboxTenantTotalityShould`, `OracleOutboxTenantTotalityShould` |
| Retention | `OutboxRetentionContributorShould` (safety and liveness) |
| End-to-end through real DI | `SqlServerOutboxDeliveryEndToEndShould` |
