# Changelog

All notable changes to Excalibur and Excalibur.Dispatch are documented in this file.

Performance numbers and interpretations in release sections belong to their recorded workloads and epochs. Allocation floors, timing differences and zero-overhead language record historical observations or interpretations, not current guarantees or newly verified causal findings.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

> **How to read this file.** `10.0.0` has not been released. Each `[10.0.0-alpha.*]` section records what
> shipped in that pre-release, except sections explicitly marked **Draft**, which are not publication evidence.
> `[Unreleased]` collects additional source changes and is
> empty immediately after one is cut. Releases earlier than `10.0.0-alpha.8` are not documented
> individually — if you are on one of those, move to the newest and read every section from yours
> forward; that is the upgrade path we support.
>
> `[3.0.0-alpha]` is the previous line, summarised cumulatively for the same reason: nothing in it
> shipped as a separately-documented release. Moving from `3.0.0-alpha` to `10.0.0` is one step,
> not a sequence.

## [Unreleased]

### Breaking: aggregate stream names and received message identities are explicit

Event-sourced aggregates now declare `[StreamName("existing-category")]` instead of using
`[MessageName]` or overriding `AggregateType`. `AggregateRoot<TKey>.AggregateType` is no longer virtual.
**Preserve the exact category already stored in your database:** changing it addresses a different
stream. The attribute is not inherited; declare a concrete aggregate for each category rather than
placing it on a constructed generic aggregate. Registration validates the declaration, and repositories
refuse a factory result or subtype whose category differs from their registered aggregate. Snapshot
writes also check that the category can be addressed. Diagnostic `DISP010` and its code fix identify
missing declarations.

`TransportReceivedMessage.Id` is renamed to `DeliveryId`. It identifies a delivery; `MessageId` is the
stable identity to use for deduplication. `ITransportDeliveryFeature`, available through
`GetTransportDeliveryFeature()`, exposes these identifiers and broker metadata to handlers. Custom
`IMessageContext` implementations must report `MessageIdWasAssigned` when they carry an externally
assigned identity; the default is false, so a framework-generated context identifier cannot silently
stand in for a producer's message identity.

Broker-derived identities are stable within their cluster/topic incarnation. Use a producer-supplied
identity when deduplication must survive cluster migration or topic recreation.

Inbox keys now include tenant, message identity and message type. Durable middleware uses the declared
`[MessageName]`, or `FullName, AssemblyName` when no name is declared, instead of the previous CLR
`FullName`. **Existing rows under the old handler name are not automatically migrated or matched.**
Plan the persisted-name migration or drain the old deduplication state before relying on continuity
across the upgrade, and keep declared message names stable. String, GUID and integral identities are
supported; arbitrary object `ToString()` values and identities longer than 255 characters do not
produce a key. Unkeyable messages remain at-least-once and are reported as such.

### Breaking: handlers require compiled invocation registration; CloudEvents has its own package

The framework's managed and Native AOT invokers now require an invocation plan. Register handlers through
generated discovery, typed `AddActionHandler`, `AddEventHandler` or `AddDocumentHandler` helpers,
`HandlerInvokerRegistry.RegisterInvoker`, or the supported `IInvocableHandler` capability. Registering
only a service in DI no longer supplies a reflection-based invocation fallback. The framework checks
invocation and response contracts before activating a handler, rejects ambiguous matches, and keeps
the selected invocation and result construction together throughout an asynchronous dispatch.

CloudEvents converters, middleware, options, schema services and JSON metadata move from core Dispatch
to `Excalibur.Dispatch.CloudEvents`. Add that package and rebuild applications directly using those
APIs; their namespaces remain unchanged. The 163 shipped API entries moved into the new assembly retain
their signatures. Core Dispatch no longer brings in the CloudEvents SDK or its serialization metadata.

Generator fixes cover record handlers, inaccessible nested types, nullable responses and multiple
response contracts. `HND002` reports ambiguous invocation contracts, `HND003` reports a response-less
handler for an action requiring a response, and `HND004` reports mutable handler instance state.

### Breaking: inbox recovery persists ownership and dead-letter acknowledgement

Retry admission now checks eligibility atomically and returns a GUID ownership token together with the
recorded failure count. Failure writes must match both, preventing a stale worker from overwriting a
new owner. Custom `ILeasedInboxStore` and `IInboxStoreAdmin` implementations must implement the new
retry and recovery operations, including tenant-qualified administrative writes.
Direct `InboxMiddleware` construction now also requires `ITenantContext` and
`IOptions<TenantContextOptions>`.

**SQL Server, PostgreSQL and Oracle inbox users must apply `002_AddLeaseToken.sql` and
`003_AddRecoveryDisposition.sql` from their provider package.** Stop inbox writers and atomic
outbox/inbox writers while migrating; mixed old and new writers are unsupported.

Recovery still finds due failures and expired processing leases after the retry ceiling is reached.
Exhausted entries go to dead-letter recovery without invoking the handler again or inventing another
failure. Entries leave recovery inventory only after `DeadLetterAcknowledged` or `Discarded` is
persisted. An unknown enqueue acknowledgement remains recoverable and may result in a repeated enqueue;
this does not make dead-letter delivery exactly-once.

The retry drain's optional deduplication store uses the complete tenant/message/handler key; custom
stores must preserve it without truncation. After a handler succeeds, the drain's deduplication and
completion writes use a separate cancellation window bounded by `BatchProcessingTimeout`.
`WithLightMode()` now actually installs inbox deduplication, and
`WithPerformanceOptimizations(enableInbox: false)` no longer disables an existing inbox guarantee.

### Breaking: encrypted data and audit envelopes have distinct upgrade requirements

General `EncryptedData` binary writes now carry the `EXCR` prefix, a zero sentinel and frame version 1.
New readers accept valid legacy unversioned JSON frames, but old readers cannot consume the new writes.
Quiesce affected activity and upgrade its readers and writers together. Valid legacy EXCR frames do not
need rewriting solely for the new reader.

**Audit encryption is a separate format.** `AuditLogEncryptionService` now writes envelope v3, retaining
the key generation and wrapped data key needed to decrypt with wrapping-only key services. Its reader
rejects audit envelopes v1 and v2. Decrypt those with the version that wrote them, or re-encrypt them
before switching their reads to this version; the general EXCR compatibility above does not apply.

Elasticsearch encrypted fields retain their wrapped key. SQL Server key escrow retains wrapped-key
metadata for both encryption layers; apply `013_AddKeyEscrowWrappedDataKey.sql`. Previously written
wrapping-only escrow rows discarded the wrapped data key and cannot be repaired from that row alone:
re-escrow from the source key if it is still available. Exported-material rows can retain null values
in the new columns. In-memory master-key backups now require available exportable key material and
verify integrity by decrypting and comparing its hash.

### Changed: saga completion cannot discard unfinished compensation

When a declared step throws and its effect is unknown, its compensating action is now owed if one is
declared. Manual `SagaStepDeclarations.Add` calls now require a `failureEffect` argument; use
`SagaStepFailureEffect.Unknown` unless failure establishes that no external effect occurred. Declare
`SagaStepFailureEffect.None` only for that latter case. Compensation must remain
idempotent and tolerate work that never happened. Failed compensation obligations persist, and later
passes discharge only the actions that succeed.

`MarkCompleted` and `MarkCompletedAsync` refuse completion while a compensation pass is running or work
remains owed; use `CanMarkCompleted` when deciding how to handle the result. An interrupted step that
cannot be resumed or compensated returns `SagaStepsOutcome.Unresumable`, and later deliveries are
declined until its effect is established. `RecordStepEffectEstablished(stepName, establishedBy)` records
that finding and permits completion; it does not resume the remaining steps.

### Fixed: Kafka consumers and dead-letter replay preserve outstanding records

The receiver and subscriber share a synchronized consumer session and partition progress. Stopping the
subscriber no longer closes a consumer still used by the receiver. They compete for records rather
than each receiving a copy. Configure `MapTopic<T>()` or the matching named `KafkaOptions.Topic`;
receiving no longer treats a consumer group as a fallback topic.

Dead-letter reads retain isolated records and assignment-scoped receipts. Removal commits only a
confirmed contiguous prefix in each partition: filtered, malformed, unselected or unsuccessfully
published records prevent a commit from skipping them. Reading records or statistics does not remove
them. `RemoveFromDlq = false` republishes while retaining the source. If publication succeeds but source
removal cannot be confirmed, replay reports failure and warns that retrying can duplicate the copy.
Imported or stale result objects cannot prove removal. `MaxTrackedRecords`, `MaxRetainedBytes` and
`MaxRetainedRecordBytes` bound retention; oversized records remain outstanding unless explicitly purged.
Purging advances the administrative consumer group's offsets, not physical topic deletion.

Use `AddKafkaDeadLetterQueue("exact-transport-name", ...)`, configure that same name and resolve its
keyed manager. Each named dead-letter manager now has its own reader, writer and matching options. The unnamed overload
retains unnamed administrative options; an inbound endpoint named `"default"` needs the explicit named
overload. The dead-letter writer uses matching broker/security options rather than a global business
producer. It is nontransactional, requests all-replica acknowledgements, and requires confirmed persistence before acknowledging
the source. Unknown acknowledgements can still leave a copy at the destination.

### Changed: transport admission can reject an envelope before restoring its payload

The standard protected receiver defers payload restoration so malformed CloudEvents, unknown message
types and tenant refusals can be classified first. A supported standard local composition can also
prove that a sealed or value message type has no handler before deserialization; custom or uncertain
compositions continue through normal processing. This is not a general promise that every refusal
avoids reading the body.

With `MaxConcurrentMessages = 1`, admitted deliveries enter processing and settlement in receive order
even when preparation finishes out of order. This does not order retries or redeliveries. gRPC receive
context construction now uses the shared transport context factory, and gRPC and IBM MQ preserve a
stable wire message identity when one is available.

### Added: coordinated SQL Server CDC and historical backfill

`BackfillWindow` fixes an operation identifier, cutoff and optional lower bound.
`SqlServerCdcCutoverCoordinator.GetOrCreateAsync` persists that window with an inclusive initial CDC
position, rejects incompatible reuse and checks retained history for every capture. Configure the
source commit-clock timezone explicitly; ambiguous local cutoffs are refused. Operation-specific
checkpoints prevent adopting unrelated progress, and a saved operation checkpoint takes precedence
over its initial position.

Window-aware processors and handlers apply historical records only when the target is missing,
returning `Applied` or `AlreadyCovered`. `SqlServerBackfillStore<TRecord>` supplies schema validation,
coverage checks, atomic missing-only writes and retained deletion markers, so historical replay cannot
resurrect a row whose deletion is recorded. It refuses ambient transactions. Apply data-processing
migration `002_AddBackfillWindow.sql` and CDC migration `003_CreateCdcBackfillCutoverSchema.sql` when
using these features. The cutoff uses CDC commit time; a historical business-date filter remains the
application's choice and does not create a point-in-time snapshot.

### Breaking: change-feed positions and checkpoint writes report their meaning explicitly

Replace `ChangeFeedOptions.StartPosition`, `StartTimestamp` and `ContinuationToken` with `Position`:
`ChangeFeedPosition.Beginning`, `.Now`, `.FromTimestamp(instant)` or `.FromContinuation(token)`.
The default is retained history from `Beginning`. Empty continuation tokens are refused, as are
nonpositive batch sizes, polling intervals and checkpoint-failure limits. DynamoDB Streams refuses
timestamp starts instead of silently substituting replay from retained history.

Cosmos DB, DynamoDB, Firestore and MongoDB CDC state-store `SavePositionAsync` now returns
`CdcPositionSaveOutcome`; custom stores must distinguish an advanced checkpoint from a refused one.
Cosmos DB, DynamoDB and MongoDB publish confirmed progress only after `Advanced`. PostgreSQL releases
WAL for `Advanced` or `RefusedAsStale`; contention or an unknown outcome retains it and reports the
refusal. `IPersistenceProvider.InitializeAsync(options, token)` becomes `InitializeAsync(token)`;
configure provider options at construction or registration.

### Changed: projection visibility, schema checks and outbox preparation

- `RequireProjectionVisibilityBarrier()` checks for a barrier at startup and before acknowledging
  each page. An explicitly registered projection processor without
  `EnableProjectionProcessing` no longer also runs the inline background cursor. Projection contention
  has its own exception, warning and metric rather than marking projection health as failed; rebuild
  and recovery refuse unnumbered folds on positioned stores.
  Direct `ProjectionGenerationReader` construction now takes `IProjectionGenerationStore` instead of
  `ISubscriptionCheckpointStore`.
- `AddEventStoreSchemaValidation`, `AddSnapshotStoreSchemaValidation` and `AddOutboxSchemaValidation`
  optionally check SQL Server/PostgreSQL columns at startup. Known missing columns stop startup with
  migration guidance. A missing table or failed catalog query logs an error and permits startup, so
  these probes do not certify that the database is usable. Templates opt into the relevant checks.
- Encryption decorators retain ordinary outbox preparation capability. In-memory preparation reports
  `Conflict` for a retained same-tenant row after its receipt expires and `IdentityNotAvailable` for
  another tenant's row, instead of leaving the caller with an indefinitely unknown outcome.
- DynamoDB outbox pending-read failures now throw rather than resemble an empty queue; initialization
  checks table/index readiness, batch publication refuses missing rows, and timestamps use UTC.
  Marten examines additional candidates when the oldest rows are already owned by another worker.
- `RequireOutboxDelivery` and SQL Server metapackage `UseOutboxDelivery` expose explicit delivery
  requirements and validate their registrations.

### Breaking: configuration contracts no longer accept settings they cannot honor

| Surface | Migration and behavior |
|---|---|
| Transactions | Implement `ITransactionService.BeginTransactionAsync(TransactionConfiguration, token)` instead of the `object` overload. Replace per-instance transaction properties on command/query/notification bases with `[Transaction(...)]` or host options. `TransactionAttribute.ScopeOption` supports `Required` (the default), `RequiresNew` and `Suppress`. |
| Leader health | `UpdateHealthAsync` takes read-only metadata and returns `HealthUpdateOutcome`. Check explicitly for `Applied`; `Unknown`, `NotParticipating` and `NotLeader` do not mean publication. Custom implementations must adopt the new signature. |
| Cache resilience | Removed unread cache-specific failure/window/break/half-open tuning properties. Configure the core `CircuitBreakerOptions` used by the injected policy. Enabled distributed or hybrid caching now refuses startup without `IDistributedCache`; register a provider or choose `CacheMode.Memory`. |
| Elasticsearch index management | Call parameterless `AddElasticsearchIndexManagement()`. The unused configuration tree is removed; supply index settings, lifecycle, rollover and optimization parameters to the operations that use them. |
| Elasticsearch metrics | Pass `MetricsOptions` instead of a loose duration-bucket array; use `DurationHistogramBuckets`. Flags now control instrument creation. Document counts are no longer emitted with the default `IncludeDocumentCounts = false`. |
| Elasticsearch schema evolution | `AutoBackup` now performs a full reindex backup before migration and defaults to true; disable it explicitly to avoid that cost. Disabled tracking refuses history/registration calls but permits comparison and migration. Unsupported `Transform`, `Validate` and `DeleteIndex` operations are removed and unsupported values throw. |
| Erasure | Rename `EnableAutoDiscovery` to `EnableDataInventoryLookup`; the framework-bound old key is refused at startup. This controls the filing-time summary, not execution-time inventory use. Unsupported `VerificationMethod.HsmAttestation` is removed and its numeric bit is refused rather than reassigned. |
| Hosting | Replace an explicit `AddDispatch(null)` with `AddDispatch()`. Parameterless and non-null configuration overloads remain available. |

`ErasureStatus.TenantId` is now required and non-null. Custom erasure stores and status construction
must establish the owning tenant; unresolved ownership reads throw `ErasureStoreNotProvisionedException`.
The writer-pool `PoolHealth` and `PoolStatistics` types are now internal, with no replacement public
pool surface. Conformance overrides named `UpdateStatusAsync_NonExistent_ShouldReturnFalse` must be
renamed to `UpdateStatusAsync_NonExistent_ShouldReportNotFound`.

### Fixed: tenant isolation, health eligibility and prerequisite checks

- In-memory SOC 2 reports are scoped by the ambient tenant for writes, reads, deletion, counts and
  clearing; an explicit filter only narrows that scope. Erasure retention checks use the request's
  partition, and a disabled scheduler no longer satisfies shared-retention advancement requirements.
- Kubernetes retains local unhealthy status even when a follower cannot publish a health annotation.
  With unhealthy step-down enabled, an unhealthy candidate cannot acquire or publish leadership.
  In-memory fencing treats a nonpositive counter as no issued token, and a nonpositive advance floor
  no longer creates one.
- Tenant middleware ordering checks each middleware's actual message-kind applicability, refusing a
  reader whose registered tenant establisher is filtered out. Narrow the reader's kinds or widen the
  establisher's where appropriate.
- Startup recognizes the declared change-feed outbox capability for Cosmos DB, DynamoDB and Firestore.
  Dispatch instrumentation also registers previously omitted provider meters and audit tracing.

### Tooling, templates and documentation

- Pin `System.Formats.Cbor`, `System.Text.Json` and `Microsoft.Bcl.Cryptography` to `10.0.16` and refresh
  dependency lockfiles and third-party notices. The .NET SDK selection permits the latest installed
  patch in the configured feature band.
- Kafka worker templates register serialization, inbox handling, named topic/dead-letter options and
  explicit TLS/development settings. Template CI supplies a Kafka broker, and template validation
  updates its supported variant matrix.
- DDL migration validation reports a broken compiler pipe as an inability to evaluate and drops a
  historical finding only when its subject is provably absent from the current schema.
- Samples and migration guides cover explicit stream names, SQL Server backfill, provider setup,
  projection visibility and encryption upgrades. Admission benchmarks and correctness probes state
  their measured scope without promising a universal throughput improvement.

### Changed: audit-store schema and table names are now checked at startup, and some previously-accepted values are refused

**A schema or table name containing anything other than ASCII letters, digits or an underscore is now rejected
when the host starts.** The SQL Server and PostgreSQL audit stores compose their statements by placing
`SchemaName` and `TableName` into a quoted identifier position, and those values were reaching the
statement unchecked — on SQL Server the schema and table names were not validated at all, and on
PostgreSQL and the annotation store they were only checked for being non-empty. The new restriction
rejects quoting delimiters and other punctuation before a statement is composed.

If you have configured an audit schema or table name containing a dot, a space, a hyphen or a quote,
your host will now fail to start with a message naming the option and the restriction. Remove the
offending character; an underscore is accepted, so `audit_log` and `audit_events_2026` are valid, and the
shipped defaults `audit` and `AuditEvents` are unchanged. Supply schema and table as separate option
values rather than combining them into a dotted name.

The check runs once, while options are validated at startup. Nothing is added to any per-message path.

### Known limitation — integration events from an event-sourced aggregate need a SQL Server or in-memory outbox store

Saving an aggregate that raised an integration event stages it through a capability (`IOutboxPreparer`) that
only the SQL Server and in-memory outbox stores offer. Over a store that does not offer it the save throws
`InvalidOperationException` before anything is appended, including under the default staging strategy; beside a
Cosmos DB, DynamoDB or Firestore outbox, which gives the repository no store at all, the save throws for the
same reason unless the repository states `OutboxStagingStrategy.Deferred`. Nothing is saved and nothing is lost.
Earlier 10.x prereleases staged through every store.

Changed in this release: a host whose repository would stage through a store that cannot do this, under an
explicit strategy or the default one, is refused at start-up instead of at the first save when at least one
integration event type is registered. Both refusals name the store, the missing capability and the alternatives
(`Transactional`, or `Deferred`).

### The SQL Server and in-memory outboxes no longer need a header-metadata registration

Both stores offer `IOutboxPreparer` only when they can write a header value by its runtime type, and that
needed an `OutboxMetadataSerialization` the consumer had to supply — so a host that configured nothing got no
preparation capability at all. The framework now supplies default header metadata covering the scalar types,
a nested object and `JsonElement`, so neither store needs a serialization registration. Register
`OutboxMetadataSerialization` to replace that default when your headers carry your own object types; a header
value whose type is in neither throws `NotSupportedException` naming the type instead of selecting a
reflection fallback.

Staging still needs a registered `IPayloadSerializer`, and that one stays yours: the payload is your own
integration event type, so the framework cannot carry metadata for it, and inferring one at run time is the
reflection this framework exists to avoid. A host that would stage without one is still refused at start-up.
That refusal, and the save-time throw behind it, now both name the aggregate and the event type, state that
nothing was saved, and give the registration line — previously the save-time throw said only that a payload
serializer was required.

The SQL Server registrations that name no metadata (`AddSqlServerOutboxStore`, `UseSqlServerOutboxStore` and
the typed-marker overloads) previously resolved to a reflection constructor and so carried
`[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. They now take the generated route and those
annotations are gone: the SQL Server outbox registration surface is publishable with Native AOT.

## [10.0.0-alpha.23] - 2026-12-07

### Fixed: the inbox no longer runs a handler twice when the caller cancels as the handler returns

**A handler that completed could run again on the next delivery.** The inbox recorded a message's outcome
with the caller's cancellation token, so a cancellation arriving after the handler's effect and before the
record (a client disconnect, a transport's handler timeout, a host stopping) stopped the record from being
written. On SQL Server and PostgreSQL, and on any store using the lease, the next delivery then ran the
handler again with nothing reporting it. On a store using the claim, the claim was never released and every
later delivery was refused as in flight. A handler's own exception or failed result was also replaced by
`OperationCanceledException`.

Once the handler has returned, the outcome is now recorded under a token bounded by
`InboxConfigurationOptions.ProcessingTimeout` instead of the caller's. A caller that cancels before the
handler starts still stops it. If the record cannot be written within that bound, the failure is logged
with the message id and the handler's own result or exception is returned; on the lease the entry is left
for its lease to settle, so a redelivery after the lease expires can still run the handler again. Handlers
must stay idempotent.

### Breaking: a tenant identifier with leading or trailing whitespace is refused wherever a tenant is established

`new TenantId("acme ")` already threw. Every other place a tenant identifier enters the framework
accepted the padded form, so a host could establish, scope to, or stage a message under a tenant that
.NET treats as distinct from `"acme"` and a relational store treats as the same one. All of them now
refuse it, and none trims it, because trimming would silently merge two callers' tenants.

- `TenantScope.Scoped`, `KeyedTenantPartition.Scoped`, both `FromContext` conversions,
  `TenantContextHolder.BeginScope` and `TenantScopedKey.Compose` throw `ArgumentException`.
- `TenantIdentityMiddleware` refuses a padded header, message or claim tenant with the
  `UnauthorizedAccessException` it gives an identifier that fails `TenantIdPattern`, and never falls back
  to the default tenant. `HttpContext.TenantId()` (in `Excalibur.Dispatch.Hosting.AspNetCore`) throws the same
  exception.
- Staging an `OutboundMessage` with a padded `TenantId` throws `ArgumentException` on the SQL Server,
  PostgreSQL, Oracle and in-memory outbox stores.
- A padded `TenantContextOptions.DefaultTenantId`, `TenantIdentityOptions.DefaultTenantId`,
  `GrantAuthorizationHttpOptions.DefaultTenantId` or `TransportConsumerOptions.TenantId` fails options
  validation at start-up.
- New: `TenantId.HasSurroundingWhitespace` and `TenantId.ThrowIfSurroundingWhitespace`, the one
  definition of the rule, for your own code that accepts a tenant identifier.

**This breaks a host that used padded tenant identifiers.** Rows already written under one remain
readable — the drains and `KeyedTenantPartition.FromStoredValue` do not re-validate a stored value — but
they can no longer be addressed through these entry points. Rewrite the tenant column to the unpadded
identifier to keep working with that data. Whitespace inside an identifier is unaffected.

**Not yet a door:** an audit event written with no tenant scope in force records the tenant the event carries as given, so an audit event whose own tenant value is padded is still stored. Scope the write, or do not put a padded value on the event.

### Added: dispatch commands and queries as AI agent tools (`Excalibur.Dispatch.AgentTools`)

A message marked `[AgentTool("name")]` is handed to an AI agent as a `Microsoft.Extensions.AI` function. Every
tool call is an ordinary dispatch through your pipeline, so authorization, tenancy, validation and audit apply to
it as they do to a direct dispatch. Three packages: `Excalibur.Dispatch.AgentTools`, its registration generator
(shipped inside it), and `Excalibur.Dispatch.AgentTools.AspNetCore` for `UseHttpContextCaller()`.

- **Strict arguments from one contract.** The schema a model is shown and the reader that accepts its arguments
  come from one contract the package builds over your source-generated JSON context. A missing argument, an
  unknown argument, `null` in a member that is not nullable and an enum in another spelling are refused with
  `invalid_arguments`, and nothing is dispatched. Your JSON context needs no options and is not changed.
- **Identity per call.** There is no default caller. `UseCallerResolver` is asked for every invocation, in a
  service scope created for that invocation; a resolver that returns nothing, throws or times out ends the call
  as `unauthenticated`. Inside a handler, `context.GetCaller()` returns the caller, and a message the handler
  dispatches in turn carries the same caller.
- **One result envelope** with a stable code, a message written for a model, a `retry` hint and a `reference`.
  Once a handler has succeeded the tool only ever reports `completed`. An unexpected exception reaches the model
  with none of its text.
- **Decided before the arguments are read:** the caller, the tenant, and whether the message is one tools
  cannot serve.
- **Native AOT:** no run-time reflection; the schema is built once per tool, on first read.

Not in this build, stated so nobody assumes it: a tool call is **not deduplicated** (a handler whose effect must
not repeat needs its own operation id); `RequiresApproval` is a **marker** a cooperating host honours, not
enforcement; a message **authorized by grants** is refused as a tool (authorize tool messages with roles or
policies through the core authorization middleware).

The core authorization and tenant middleware now read the caller an entry point states for an invocation:
authorization is evaluated against it, a principal from an authentication stage that names a different subject
is refused, and a tenant asserted another way that disagrees with the caller's tenant is refused. Messages that
do not arrive through such an entry point behave as before.

New public API in `Excalibur.Dispatch.Abstractions`: `MessageContextCallerExtensions.GetCaller` and
`IGrantRequirementInspector`.

### Breaking: result types can only be produced through their factories

**A transport message can no longer be given a missing identifier.** Assigning `null` or an empty string to `TransportMessage.Id` throws `ArgumentException`. A transport reports a successful send by that identifier, and a success with no identifier can no longer be constructed, so a message with no identifier is refused before it can be sent rather than reaching the broker and being reported as failed. The default is still a generated identifier.

**Code that constructed one of these types directly no longer compiles.** Each of them could be built in
a combination its own meaning forbids: a middleware result that continued after failing, a send result
that succeeded while carrying an error, a routing decision with both a transport and a failure reason,
an integrity result marked valid beside a corrupted-event count. Code reading such a value could trust
neither field. Construction is now closed, so the factories are the only source and those combinations
cannot be built. Code that only reads these types is unaffected.

| Type | Was | Now |
|---|---|---|
| `MiddlewareResult` | `new MiddlewareResult(continueExecution, success, error)` | `MiddlewareResult.Continue()`, `MiddlewareResult.StopWithSuccess()`, `MiddlewareResult.StopWithError(error)` |
| `SendResult` (success) | `new SendResult { IsSuccess = true, MessageId = id, SequenceNumber = n, Partition = p, AcceptedAt = t }` | `SendResult.Success(id)`, or `SendResult.Success(id, n, p, t)` |
| `SendResult` (failure) | `new SendResult { IsSuccess = false, MessageId = id, Error = error }` | `SendResult.Failure(error)`, or `SendResult.Failure(id, error)` to name the input message |
| `RoutingDecision` | `new RoutingDecision { Transport = t, Endpoints = e }` | `RoutingDecision.Success(t, e)`, `RoutingDecision.Failure(reason)`, `RoutingDecision.Local` |
| `ContextValidationResult` | `new ContextValidationResult { IsValid = false, FailureReason = r, Details = d }` | `ContextValidationResult.Failure(r)`, `FailureWithFields(r, missing, corrupted)`, `FailureWithDetails(r, missing, corrupted, d, severity)`, `Success()` |
| Elasticsearch `AuditIntegrityResult` | `new AuditIntegrityResult(id, isValid, total, corrupted)` | `new AuditIntegrityResult(id, total, corrupted)` |
| Elasticsearch `AuditLogIntegrityResult` | `new AuditLogIntegrityResult(isValid, total, corrupted, message)` | `new AuditLogIntegrityResult(total, corrupted, message)` |
| Elasticsearch `AuthenticationRotationResult` | `new AuthenticationRotationResult(success, message, ...)` | `AuthenticationRotationResult.CreateSuccess(message, nextRotationDue)`, `AuthenticationRotationResult.Failure(message)` |
| Elasticsearch `EncryptionKeyRotationResult` | `new EncryptionKeyRotationResult(success, classification, ...)` | `EncryptionKeyRotationResult.CreateSuccess(classification, newVersion, previousVersion, count)`, `EncryptionKeyRotationResult.CreateFailure(classification, error)` |

What else changes with it:

- **The members that were assignable are now read-only.** `SendResult`, `RoutingDecision` and
  `ContextValidationResult` have no `init` or `set` accessor left. A `with` expression on a
  `RoutingDecision` can still copy it but can no longer assign a member.
- **A failure has to say what failed.** `MiddlewareResult.StopWithError`, `ContextValidationResult.Failure`,
  `FailureWithFields`, `AuthenticationRotationResult.Failure` and `EncryptionKeyRotationResult.CreateFailure`
  throw `ArgumentException` for a null, empty or whitespace reason. `SendResult.Failure` throws
  `ArgumentNullException` for a null error.
- **A successful send names its message.** `SendResult.Success` throws `ArgumentException` for a null or
  empty message id. The four-argument overload records the acceptance time it is given, including `null`;
  only the one-argument overload stamps the current time.
- **`default(MiddlewareResult)` is a failure that says so.** It reads as a stop with `Success` false and
  an `Error` stating the result was never assigned. It used to read as a failure with a null error.
- **Integrity validity is derived.** `AuditLogIntegrityResult.IsValid` is true when no corrupted event was
  counted. `AuditIntegrityResult.IsValid` additionally requires `CorruptedEventIds` and `Errors` to be
  empty. Both constructors throw `ArgumentOutOfRangeException` for a negative count or for more corrupted
  events than were examined.
- **A valid `ContextValidationResult` cannot be given a problem afterwards.** Its field lists and details
  are empty and read-only. `ValidationTimestamp` and `Severity` are set when the result is produced.
- **A test double that fabricated one of these values now returns `null`.** A mocking library that builds
  a return value for a call you did not configure (an unconfigured fake of `ITransportSender`,
  `IDispatchRouter` or `IContextValidator`, for example) used the public constructor to do it. Configure
  the call to return a factory result, such as `SendResult.Success("id")`.

### Disclosed: the Cosmos DB, DynamoDB and Firestore outbox is at-most-once on its push subscription; three subscription defects fixed

**Every earlier build could store an outbox message and never publish it on these three providers, with no
error.** The packages ship a store and a subscription (`SubscribeToNewMessagesAsync`); the send, the
`MarkAsPublishedAsync` call and any retry are the consumer's loop, as the package READMEs showed it. The
framework has no background worker for these stores and no sweep. This is not fixed in this build; it is
now stated. The SQL Server, PostgreSQL, Oracle, MongoDB, Redis, Elasticsearch, Marten and in-memory outbox
stores are not affected.

- **Stored while no subscription was running:** never delivered by a Cosmos DB or DynamoDB subscription
  started afterwards on the default options (the READMEs recommended `ChangeFeedStartPosition.Now`).
  Firestore delivers them when a subscription starts.
- **Send failed:** delivered again only if the failure is recorded with `IncrementRetryCountAsync`.
  Before this build that redelivery happened on Cosmos DB only; it now happens on DynamoDB and Firestore
  too, immediately and with no backoff, so read `RetryCount` and stop at your own limit. A failure that is
  not recorded is not delivered again by a running subscription on any of the three.
- **Two subscriptions on one outbox** each deliver every message. There is no lease.
- **Firestore, fixed:** a subscription could discard its first snapshot, and with it every message stored
  before it started, when that snapshot arrived while the subscription was starting. A listener that
  stopped after an error went quiet; `ReadChangesAsync` now throws the listener's exception. A document
  that could not be read silently dropped the rest of its snapshot; `ReadChangesAsync` now throws.
- **Changed:** on DynamoDB and Firestore a redelivered message arrives with
  `ChangeFeedEventType.Updated`; a first delivery is still `Created`.

**To find messages already stranded in your store**, run `GetPendingAsync(partitionKey, batchSize, ct)` per
partition, or query the store directly (default names shown):

- Cosmos DB: `SELECT c.id, c.partitionKey, c.createdAt, c.retryCount FROM c WHERE c.isPublished = false`
- DynamoDB: `aws dynamodb scan --table-name outbox --index-name ix_pk_createdAt --filter-expression "isPublished = :f" --expression-attribute-values '{":f":{"BOOL":false}}'`
- Firestore: `db.Collection("outbox").WhereEqualTo("isPublished", false).OrderBy("createdAt")`

Send each one and mark it published. Until the framework drains these stores, run that read on a schedule
beside the subscription, run one subscriber per outbox or make receivers idempotent on `MessageId`, and
use the SQL Server or PostgreSQL outbox where every staged message must be delivered without code of your
own.

### Changed: compliance options that nothing read now take effect or are removed

Every option below could be set and changed nothing, with no error. Each one now either does what its
documentation says or is gone. If you set one of the removed options, delete the assignment; what to do
instead is named beside it.

**Now takes effect**

- `KeyEscrowBackupOptions.SplitThreshold` and `TotalShares`: the quorum recovery tokens are split with
  when the caller names none. **Breaking for `IKeyEscrowService` implementers:**
  `GenerateRecoveryTokensAsync` now takes `int? custodianCount, int? threshold`, and `null` means the
  implementation's configured default. Existing calls that pass numbers compile and behave as before. The
  configured values are a default, not a minimum: an explicit argument is used as given. An explicit
  count that cannot hold the configured threshold is refused with `ArgumentOutOfRangeException`; the
  threshold is never lowered to fit. Start-up now refuses a configured threshold below 2 or above the
  share count, and a share count above 255. These two options apply to the in-memory
  `KeyEscrowBackupService` only.
- `SqlServerKeyEscrowOptions.DefaultThreshold` and `DefaultCustodianCount`: the same, for the SQL Server
  escrow, and now validated at start-up on the same bounds.
- `KeyRotationRetryOptions.MaxRetryAttempts` and `RetryFailedRotations`: automatic rotation retries a key
  whose rotation failed this many times after the first attempt, or not at all when retries are disabled.
  A key whose retries are used up stays overdue: every later check reports it in the batch result and
  logs an error, and it is attempted again only after a restart or a `ForceRotateAsync`. A negative
  `MaxRetryAttempts` is refused at start-up.
- `KeyRotationOptions.EnableMetrics`: automatic rotation records each success and failure through
  `IComplianceMetrics` when one is registered, and records nothing when this is `false`.

**Removed**

- `ConsentOptions.RequireExplicitConsent`. Nothing consulted it. Consent is recorded and read only where
  your code calls `IConsentService`; require it there.
- `DataPortabilityOptions` (`ExportDirectory`, `MaxExportSize`, `RetentionPeriod`), with
  `AddDataPortability(Action<DataPortabilityOptions>)` and `AddDataPortability(IConfiguration)`. The
  built-in service writes no export and refuses every request, so there was no directory, size or
  retention to apply. Call `AddDataPortability()` and register your own `IDataPortabilityService` before
  it; put the export location, the size limit and the clean-up of old exports in that implementation.
  `DataPortabilityService` no longer takes options in its constructor.
- `ErasureOptions.NotifyOnCompletion`. **Nothing ever notified a data subject, whatever this was set to.**
  If you relied on it, no notification was sent. Send it from your own code when a request's status
  reports completion.
- `ErasureOptions.OperatesNoLegalHolds`. Setting it never let a host start: start-up asks only whether a
  legal-hold service is registered, and the flag chose which refusal message was shown. Call
  `AddNoLegalHolds()`, which registers the service that reports no holds and is the declaration by itself.
  A host with no legal-hold service is now refused with one message naming both ways out,
  `AddLegalHoldService()` and `AddNoLegalHolds()`.
- `ErasureRetentionOptions.SigningKeyId`. Certificates are signed with the bytes in `SigningKey` and
  nothing else; keep the identifier of the key those bytes came from in your own configuration.
- `KeyEscrowBackupOptions.EscrowProvider`. It selected nothing. The escrow in use is the one you register:
  `AddKeyEscrow` for the in-memory one, `AddSqlServerKeyEscrow` for SQL Server.
- `KeyRotationLockOptions.LockDuration` and `SkipLockedKeys`. Automatic key rotation takes no lock that
  another instance can see, so there was nothing to hold or skip. **Two instances that both run the
  rotation service can each rotate the same due key.** Run it on one instance, for example behind leader
  election or by setting `KeyRotationOptions.Enabled` on one instance only.
- `MigrationOptions.BatchSize` (in `Excalibur.Compliance.Migration`). `MigrateBatchAsync` migrates the
  items it is handed; bound how many run at once with `MaxConcurrentMigrations`, and hand it smaller
  collections if you want smaller batches.
- `RetentionEnforcementOptions.BatchSize`. Each retention contributor deletes in its own batches. For the
  outbox use `OutboxRetentionOptions.BatchSize`; a contributor you write chooses its own.
- `Soc2Options.CustomControls` and the `ControlDefinition` type. A control listed there was never
  evaluated and never appeared in a report. Register a control with `AddControlValidator<T>()`.
- `Soc2Options.EvidenceRetentionPeriod`. Nothing kept or deleted evidence or stored reports on that
  schedule. Retention of stored reports belongs to your `ISoc2ReportStore`.
- `Soc2Options.IncludeSubServiceOrganizations`. Reports carry no sub-service organisation content with it
  on or off. List the organisations you rely on in `Soc2Options.SystemDescription.ThirdParties`, which is
  part of the system description every generated report carries.

**Never inert:** `PostgresErasureStoreOptions.DestructionIntentsTableName` and
`MongoDbComplianceOptions.CollectionPrefix` were listed with these and have always been honoured; both are
now covered on a real server.

**At the defaults:** a key whose automatic rotation keeps failing is attempted four times and then
reported on every check without a further attempt, where it used to be attempted on every check for ever.
With `IComplianceMetrics` registered, automatic rotations are now counted on the compliance meter.

### Fixed: registrations that built a host which could not start

Several registrations built a host that could not start, or that started only because container
validation is off outside the Development environment and then failed on the first message. Each now
starts, or is refused at start-up by a message that names what to register.

- **`UseTransaction()` is complete on its own.** It used to add a middleware that required an
  `ITransactionService` nothing registered. It now registers one: each transaction is a
  `System.Transactions.TransactionScope` that flows across `await`, committed when the handler succeeds
  and rolled back when it throws or returns a failed result. A connection the handler opens takes part
  when its ADO.NET provider enlists in ambient transactions; `Microsoft.Data.SqlClient` and `Npgsql` both
  do by default. Your own `ITransactionService`, registered before or after `AddDispatch`, replaces it.
- **`UseCompliance` is now off by default in `AddExcaliburSqlServer` and `AddExcaliburPostgres`.** It
  was on, and it needs secrets a metapackage cannot supply (an encryption provider for SQL Server key
  escrow, and a hashing pepper for both), so a host that set only the connection string could not start.
  **If you relied on the default, set `UseCompliance = true`**; without it the erasure, legal-hold,
  data-inventory and key-escrow stores are no longer registered. Turning it on without the prerequisites
  is refused at start-up, naming each missing one.
- **`AddExcaliburA3()` starts in a host where nothing identifies the caller.** It registered two services
  that required an `IAuthenticationToken` and registered none. A host that manages grants and never
  evaluates one now starts; asking it for an authorization policy fails with a message naming
  `AddHttpGrantAuthorization()` and the alternative. `IAccessToken` resolves to `null` in such a host.
- **A registered saga no longer stops a validating container.** `AddSaga<TSaga, TState>()` registered the
  saga type as a service, although a saga is constructed over the state loaded for one event and was
  never resolvable. That descriptor is gone. `AddExcaliburOrchestration()` without a saga store, and
  `AddSagaTimeoutDeliveryService()` without a timeout store, are now refused at start-up by a message
  naming the call that supplies one, in every environment.
- **`AddPoisonMessageHandling()`, `AddTransportValidation()` and `AddDispatchWithDurability()` can be
  called on their own.** The first two registered a component without a dependency of it;
  `AddTransportValidation()` could not be constructed by any container. The third now reaches its own
  check, which asks for an inbox store by name.
- **A tenancy refusal names the registration that caused it.** A host that has a tenant-scoped store and
  a resolving tenant context while `RequireTenant` is `false` is refused at start-up, as before. The
  message used to tell the host to remove a custom context, even when a package's registration method
  had installed it. It now names that registration, for example
  `was installed by AddTenantContext, called from AddExcaliburA3`. `AddExcaliburA3()` and
  `AddHttpGrantAuthorization()` both install a resolving context, so beside the outbox, inbox, event
  store, sagas or audit they need `AddMultiTenancy(...)`.
  `AddTenantContext` and `AddTenantContextMode<TMode>` each gained a trailing parameter the compiler
  fills in; recompile code that calls them.

### Fixed: audit integrity verification could report tampering on a log that was only being written

Earlier builds could report `ViolationsDetected` — "a record has been removed, inserted, or reordered", or
"records have been removed from the end of the range" — on an audit log that nobody had altered. It
happened on the SQL Server and PostgreSQL audit stores, through `IAuditLogger.VerifyIntegrityAsync` and
`IAuditStore.VerifyChainIntegrityAsync`, and therefore in the SOC 2 audit-log control, which verifies a
window ending at the present instant on every run. There were three causes:

- **Two application instances appending to one chain.** Each instance serialised its own appends and
  nothing serialised them against each other, so two instances could read the same head of a chain and
  both append a record naming it. That fork stays in the stored trail and is reported by every later
  verification whose range contains it.
- **A verification running while a record was being committed** (PostgreSQL, and SQL Server with
  `READ_COMMITTED_SNAPSHOT` on). Its reads saw the table at different instants; a record that committed
  between two of them was reported as missing from the end of the range. This one did not persist.
- **On SQL Server, application names differing only by letter case or a trailing space** were appended to
  one chain and verified as two.

**What changed.** An append is now committed only while it names the record committed immediately before
it in its chain, enforced in the database in the same command that inserts it, so it holds across every
instance writing to the table. It costs no additional round trip; the insert reads its chain's head once
more. A single writer measured no slower on either engine. Several instances appending to the *same*
chain now take turns where they used to run side by side, so that case is slower than it was, and is
the case that used to fork. Verification reads the record following
its range before the range, which makes its result independent of appends that complete while it runs,
without requiring snapshot isolation of your database. Application names are compared exactly. Tampering is reported exactly as before.

**New: the result says what it examined.** `AuditIntegrityResult` gains `FirstSequenceNumber`,
`LastSequenceNumber` and `CoveredAsOf`, and `WithCoverage(...)` for a custom store to supply them. A
window ending "now" is examined up to the records committed when the verification began; report those
three values, not `EndDate`, as the extent of a verification. The SOC 2 evidence line now includes them.

**If you received a tampering report you could not explain**, upgrade every application that writes to
the audit table and verify the same window again. If the same record is still named, the documentation
gives a query that recognises a fork written by two instances; such a pair stays in the trail, must not
be edited, and is explained rather than cleared. If a report of this kind went to an auditor, send the
re-run and the explanation.

**Not changed, and still to be read with care:** after retention has removed a chain's oldest records, a
verification reaching back to the oldest surviving record of a tenant and application still reports a
violation there; and removal of the newest records of a chain, with nothing written after them, is still
not detectable from the store alone.

**Breaking, for implementers only.** `AuditStoreConformanceTestKit` has a new required member,
`CreateAdditionalInstance`, and three new arms to surface. `AuditChainVerificationResult.FirstBrokenIndex`
is now `long`: it was narrower than the count it is compared with, and past two thousand million links
would have named the wrong record.

### Changed: an erasure seals its data subject while it destroys the subject's keys, and a write for that subject is refused meanwhile

**Breaking for `IKeyMintLedger` implementers, and a new exception for every caller that encrypts personal
fields.** With the SQL Server, PostgreSQL and in-memory erasure stores:

- **A write for a data subject can now throw `SubjectSealedForErasureException`.** An erasure seals its
  subject twice, briefly: while it destroys the subject's keys before its contributors run, and again
  while it re-enumerates, destroys anything written in between, and records its completion. During those
  two windows `IFieldEncryptor.EncryptAsync` is refused for that subject and nothing is encrypted. Catch
  the exception and retry. The subject is not sealed while contributors run.
- **An erasure of a subject that is being written to now reaches `Completed`.** A key provisioned while the
  erasure ran is destroyed by the final sealed pass. Before, the erasure ended as
  `CompletedExceptConcurrentWrites` every time a write landed, so a busy subject never completed.
- **A writer that stopped mid-provision no longer blocks its subject for ever.** Its mint intent is
  abandoned by the next erasure.
- **A key is returned to a writer only after the store validates it.** `SubjectKeyManager` used to log and
  continue when the mint confirmation failed. A failed or refused validation now returns no key.
- **Two erasures of one subject no longer overlap their key destruction**, and an erasure that was taken
  over cannot enumerate, destroy or complete.
- **`IKeyMintLedger`:** `RecordMintIntentAsync` returns `Task<long>` (the subject's epoch) and throws the
  new exception for a sealed subject; `MarkMintedAsync` takes that epoch and returns `Task<bool>`. A ledger
  that keeps no seal returns `0` and `true`.
- **New:** `IErasureSubjectSealStore`, `ErasureSealGrant`, `ErasureSealResult`, `ErasureSealOutcome`,
  `MintLedgerSnapshot.Abandoned`, `ErasureWriteOutcome.SealLost`, `ErasureWriteOutcome.MintInFlight`,
  `ErasureJournalWriteOutcome.SealLost`, and seven `SubjectSeal_*` arms in `ErasureStoreConformanceTestKit`.
- **Schema:** run `012_AddErasureSubjectSeal.sql` (SQL Server) or `011_AddErasureSubjectSeal.sql`
  (PostgreSQL). It adds the `ErasureSubjectSeals` / `erasure_subject_seals` table and the `AbandonedAt` /
  `abandoned_at` column on the mint ledger. The store refuses to start without them.
- **A custom `IErasureStore`** that does not present `IErasureSubjectSealStore` behaves as before: no write
  is refused, and a write during an erasure ends it as `CompletedExceptConcurrentWrites`. The same holds
  when the registered `IKeyMintLedger` is not the erasure store itself, or the erasure store sits behind a
  decorator that does not hand the seal through `GetService`; start-up logs a warning naming the store.
- **A request left awaiting its provider's key destruction** is completed only after each of the subject's
  key handles has been asked of the key provider. A handle found live ends it as
  `CompletedExceptConcurrentWrites`; a provider that cannot report whether a key is destroyed ends it as
  `PartiallyCompleted`. Before, that pass completed without asking.

### Security: personal data that could not be encrypted was stored in the clear with encryption requested

With `AddEventSourcingCryptoShredding()` registered, three things were stored in plaintext with no error:

- **An event of a type that carries `[PersonalData]` and no `[DataSubjectId]` member.** There is no subject
  key, so nothing was encrypted.
- **A `[PersonalData]` member that is not a writable `string` or `byte[]`** (a number, a date, a nested
  object, a collection, a property with no setter), on any event type.
- **Every snapshot.** Snapshots were not encrypted in any shipped configuration.

Now: such an event type is **refused at start-up** when it is registered, and the write is refused as well,
each naming the type and the member. `services.StorePersonalDataUnencrypted<TEvent>()` accepts it for one
type. Snapshots are encrypted whole under the configured key (not per data subject), and a snapshot store
registered after `AddEventSourcingCryptoShredding()` refuses the host at start-up. An event type with no
`[PersonalData]` member is stored byte for byte as before.

**Nothing re-encrypts what was already stored.** Events and snapshots written before this change are still
in the clear, and destroying a subject's key does not remove them.

**Still not encrypted on `[PersonalData]`, and not refused:** a projection member that carries
`[PersonalData]` without `[EncryptedField]` (with or without `AddProjectionEncryption<T>()`), saga state,
dead-letter stores, scheduled messages, cached results, claim-check payloads, materialized views, outbox
headers, inbox metadata, event metadata, and messages sent to a broker. The attribute's documentation said
the projection store encrypted it; it did not and does not.

### Changed: public options that nothing read now take effect or are removed

Every option below could be set and changed nothing, with no error. Each one now either does what its
documentation says or is gone. If you set one of the removed options, delete the assignment; the
replacement, where there is one, is named beside it.

**Now takes effect**

- `AwsSchedulerOptions.ScheduleGroup`: schedules are created in, and deleted from, this EventBridge
  Scheduler group. Default `default`, which is where they were created before.
- `AwsSchedulerOptions.MaximumEventAgeInSeconds` and `AwsSchedulerOptions.RetryPolicyMaximumRetryAttempts`:
  sent as the retry policy of every schedule. **Behaviour change at the defaults:** a schedule used to be
  created with no retry policy, leaving the service's own default in force; it is now created with the
  documented defaults of 86400 seconds and 3 attempts. Startup validation now enforces the service's own
  ranges (60 to 86400, and 0 to 185).
- `AzureLogicAppsOptions.Tags`: applied as Azure resource tags to every Logic App workflow the provider creates.
- `SqlServerJobCoordinatorOptions.CompletionRetention`: each reported completion first deletes the
  completion records older than this period. Default one hour. The completions table was never trimmed before.
- `MultiTransportHealthCheckOptions.TransportCheckTimeout`: a transport whose own health check has not
  completed in this time is reported unhealthy with status `Timeout`. Default five seconds. A check that
  never completed used to hold the whole health report open.
- `MultiTransportHealthCheckOptions.ParallelChecks`: when true, the default, the transports are checked
  together; when false, one at a time. They were always checked one at a time before.
- `ContextValidationOptions.EnableDetailedDiagnostics`: when false, the per-detail log entries of a failed
  context validation, which can contain field values, are not written. Default true.
- `DispatchTelemetryOptions.GlobalTags`: attached to every `ActivitySource` and `Meter` that
  `IDispatchTelemetryProvider` creates, so a telemetry SDK reports them as instrumentation scope attributes.

**Added**

- `PostgresOutboxBuilder.FenceTableName(string)`, beside `TableName` and `DeadLetterTableName`.
  `PostgresOutboxStoreOptions.FenceTableName` already took effect when set through options configuration.

**Removed (breaking)**

- `DispatchTelemetryOptions.ServiceName`, `SlowOperationThreshold` and `Export`, the `TelemetryExportOptions`
  type, `DispatchTelemetryOptions.CreateProductionProfile()` and `CreateDevelopmentProfile()`, and
  `AddDispatchTelemetryForProduction()` and `AddDispatchTelemetryForDevelopment()`. Service name, sampling,
  batching and export timeouts are set on the OpenTelemetry SDK (`ConfigureResource`, `SetSampler`, the
  exporter's options). Call `AddDispatchTelemetry()` in place of the two profile registrations.
- `AwsObservabilityOptions.Region`. Nothing replaces it: this package creates no AWS client.
- `InboxOptions.DuplicateBehavior` and the `SkipBehavior` enum. A duplicate is always suppressed without
  running the handler, logged at Information and counted on `dispatch.inbox.deduplicated`.
- `InboxOptions.Deduplication`. Configure `DeduplicationOptions` itself.
- `RoutingOptions` (`DefaultRemoteBusName`, `RoutingPolicyPath`), and the `Action<RoutingOptions>` and
  `IConfiguration` parameters of `AddDispatchRouting`, which is now parameterless. Set the default transport
  with `UseRouting(routing => routing.Transport.Default("name"))`.
- `ThreadingOptions` (`DefaultMaxDegreeOfParallelism`, `PrefetchBufferSize`), both `WithThreadingOptions`
  overloads, and the `Action<ThreadingOptions>` and `IConfiguration` parameters of `AddDispatchThreading`,
  which is now parameterless. Nothing replaces them.
- `TimeAwareSchedulerOptions.PollInterval` and `PastScheduleBehavior`. Set `SchedulerOptions.PollInterval`
  and `SchedulerOptions.PastScheduleBehavior`, which the scheduler has always read.
- `TimeAwareSchedulerOptions.HeavyOperationMultiplier`, `ComplexOperationMultiplier` and
  `ApplyComplexityMultiplier`. Set `TimePolicyOptions.ComplexityMultiplier` and `HeavyOperationMultiplier`.
- `SchedulerTimeoutOptions.EnableCronTimeouts`, `EnableTimezoneTimeouts` and `LogSchedulingTimeouts`,
  `SchedulerAdaptiveOptions.EnableAdaptiveTimeouts`, and `EnableSchedulingTimeoutTelemetry()`. Nothing
  replaces the first three or the registration; for adaptive timeouts call `AddAdaptiveTimeAwareScheduling()`
  or set `TimePolicyOptions.Adaptive.UseAdaptiveTimeouts`.
- `SqlServerJobCoordinatorOptions.LockTimeout`. Nothing replaces it: the lock duration is the argument to
  `TryAcquireLockAsync`.

### Fixed: `AddElasticSearchProjectionManagement` registered two services that could not be constructed unless `AddElasticsearchIndexManagement` was also called

The projection rebuild manager and the schema evolution handler both need the index alias manager, and only
`AddElasticsearchIndexManagement` registered it. A host that called `AddElasticSearchProjectionManagement`
alone failed in one of two ways: with start-up validation on (the default in the Development environment)
the host was refused with "Unable to resolve service for type 'IIndexAliasManager'"; with it off the host
started and a missing-service error naming `IIndexAliasManager` surfaced the first time either service was
resolved.

`AddElasticSearchProjectionManagement` now registers the alias manager when none is registered. A host that
registered its own `IIndexAliasManager` first keeps it. No change is needed if you already call
`AddElasticsearchIndexManagement`.

### Added: saga steps and their compensation can be declared by attribute, and run without reflection

`[SagaCompensation("StepName")]` is new in `Excalibur.Saga`. Put `[SagaStep]` on the methods of a
`partial` saga class deriving from `SagaBase<TSagaState>`, put `[SagaCompensation]` on the method that
undoes each step, and call the new `RunStepsAsync` from the saga's handler. The steps run in order; when
one fails, the steps that completed are compensated in reverse order and the call returns `Compensated`.
The source generator binds each method as a delegate at compile time, so nothing is looked up by name at
run time and the saga works trimmed and under Native AOT.

Until now `[SagaStep]` was read only to produce metadata: no code ran a method that carried it, and there
was no attribute for compensation at all. A project that used `[SagaStep]` also failed to compile, because
the generated registration code passed a type name where an expression was required (`CS0119`). That is
fixed.

What to know before using it:

- **Each step is recorded in the store before it runs.** `RunStepsAsync` saves the saga state, with the
  step named in the new `SagaState.DeclaredStepStarted`, before the step executes. A step that did its
  work in a process that then stopped is found by the next run, which compensates it with the steps
  before it and does not run it again. **A compensation therefore also runs for a step whose work
  never happened, and must tolerate that**, as well as being idempotent. The steps that completed are
  recorded in the new `SagaState.DeclaredStepsCompleted`.
- **Cost: one store round trip per step.** A handler whose three steps succeed makes four saves where a
  handler that runs no steps makes one. Measured through the saga coordinator against the test
  containers, forty sagas each: SQL Server 31.3 ms per saga with three steps against 8.7 ms with none, about 7.5 ms per step; PostgreSQL 6.4 ms against 2.5 ms, about 1.3 ms per step. One run on one machine, sequential, not a benchmark.
- **Once compensation has started, no later run executes a forward step.** The new
  `SagaState.CompensationStarted` is stored, with every compensation still owed, before the first
  compensation runs; a later run only continues the compensations still owed.
- **Behaviour change for existing sagas that call `CompensateAsync`.** On the state-only profile the
  first compensation pass now makes that save before its first compensation: one more save and one more
  version increment for such a delivery, and any timers and messages the handler buffered before the
  pass are applied and dispatched at that save instead of after the handler. Before this, a handler
  that failed after compensating reloaded a state that recorded none of it.
- **Not under the atomic SQL profile.** There `RunStepsAsync` throws `NotSupportedException`, because
  that profile stores the saga once per delivery and cannot record a step before it runs. `CompensateAsync`
  under that profile is unchanged.
- **A compensation pass that ends by cancellation now stores the compensations that succeeded.** The
  save that precedes the failure was issued under the handler's cancelled token and was refused, so
  every compensation stayed owed and the refusal replaced the failure being reported.
- **A step or compensation method is `Task Method(CancellationToken)`** on a `partial` class. Anything else
  is refused at compile time by the new diagnostics `SAGA002` to `SAGA005`.
- **Declare each step's compensation one way.** A step compensated by `[SagaCompensation]` and also by
  `RegisterCompensation` is refused: at compile time for a constant step name (`SAGA006`), otherwise with
  an `InvalidOperationException` the first time the saga's steps are used. `RegisterCompensation` and
  `CompensateAsync` are unchanged and run on the same engine.
- **`SagaStepAttribute.TimeoutSeconds` now does something.** The step's cancellation token is cancelled
  when the limit passes and the step is treated as failed. It was documented and ignored before.
- **A saga state class that declares its own `CompensationStarted` or `DeclaredStepsCompleted` member now
  hides the base member** (`CS0108`). Rename yours.

Verified: unit arms for the runner and the generator; arms against real SQL Server and PostgreSQL saga
stores for a run that stops inside a step and is restarted, and for a second host resuming a
compensation; and a published Native AOT executable (win-x64) that dispatches the starting message
through the dispatcher and the saga coordinator, in which a failed third step undoes step two then step
one. Publishing it reports no trim or AOT diagnostic against a framework type, and still warns at the
application's own call to `AddSaga<TSaga, TSagaState>` and on its `ISagaStore.SaveAsync` implementation,
both of which are annotated as requiring dynamic code. Not verified: the other five saga store
providers, the refusal under a registered atomic SQL store, and a linux-x64 publish.

### Fixed: erasure could leave a subject's snapshot at rest, and requested event store encryption could store plaintext, depending on how the stores were registered

Three defects with one cause: the event sourcing core reads and writes the keyed `default` event store and
snapshot store, and three registration paths left that store out. Each was silent.

**1. The Cosmos DB, DynamoDB, Firestore and MongoDB snapshot stores were never written by the built-in
snapshot manager and never deleted by an erasure.** `AddCosmosDbSnapshotStore`, `AddDynamoDbSnapshotStore`,
`AddFirestoreSnapshotStore` and `AddMongoDbSnapshotStore` registered the plain `ISnapshotStore` contract
only. A snapshot trigger such as `UseIntervalSnapshots` then wrote nothing (each save failed and was
logged, and aggregates were rebuilt from their full stream), and an erasure deleted nothing. They now also
register the keyed `default` store, as the other six snapshot stores already did.

**2. A snapshot store of your own, registered as plain `ISnapshotStore`, was invisible in the same way.**
The built-in snapshot manager and erasure now both use it when no provider store is registered. If you
write snapshots through an `ISnapshotManager` of your own and register no `ISnapshotStore` at all, an
erasure now fails each mapped aggregate by name and tombstones nothing, where it used to complete:
register the store your manager writes to.

**3. A decorator asked for after registering the store *before* event sourcing wrapped nothing.** In the
order `AddSqlServerEventStore(...)` (or any other store registration on the service collection), then
`AddExcaliburEventSourcing(...)`, then the decorator (measured with the in-memory stores; the SQL Server
and PostgreSQL service-collection registrations have the same shape):

- `AddEventSourcingCryptoShredding` left the event store unencrypted. **Personal fields were stored in
  plaintext**, the start-up check that exists to catch this passed, and destroying a subject's key erased
  nothing in those events.
- `AddEventStoreThroughputMetrics` recorded nothing.
- `AddSnapshotCompression` and `AddSnapshotEncryption` stored snapshots uncompressed and unencrypted.

Registering the store inside the builder (`AddExcaliburEventSourcing(es => es.UseSqlServer(...))`) was not
affected. All four now wrap the store that is written through, in either order, and asking for encryption
before any event store is registered is refused at start-up.

**What no upgrade removes, and what to do about it.**

- *Snapshots of subjects erased before this version*, if you used one of the four document stores, or a
  store of your own registered as plain `ISnapshotStore`, and wrote snapshots through your own snapshot
  manager. They are still in the store and are not encrypted. For each aggregate of each erased subject
  (your `IAggregateDataSubjectMapping` lists them) call `ISnapshotStore.DeleteSnapshotsAsync` under that
  subject's tenant, or delete the row directly. Every row carries an `aggregateId` field, and is keyed:
  MongoDB `_id` = `t:<tenant>:<aggregateId>:<aggregateType>`; DynamoDB `PK` =
  `SNAPSHOT#t:<tenant>:<aggregateId>` with `SK` = the aggregate type; Cosmos DB `id` = Base64 of
  `t:<tenant>:<aggregateId>`, partitioned by aggregate type; Firestore document id =
  `t_<tenant>_<aggregateType>_<aggregateId>`, with an underscore inside a segment written `%5F`. A host
  with no tenancy configured uses the tenant `__default__`.
- *Events appended while defect 3 applied to your host.* Their personal fields are plaintext at rest and
  stay so; nothing re-encrypts them. Key destruction does not erase them. Event-store erasure
  (`UseEventStoreErasure`), which removes the payload itself, does.
- *Snapshots written while defect 3 applied* are stored as they were written.

Measured: the snapshot erasure on real engines for all ten snapshot stores and a host's own store,
single-tenant and with a tenant required, read with the provider's own client; the event store decorators
by reading the bytes the store beneath holds and by the measurement an append records.

### Fixed: an event-sourced repository beside an outbox that cannot stage its integration events is refused at start-up, not at the first save

A host that registers an event-sourced repository beside an outbox is now told at start-up when it is known to
be broken: when the first save of an aggregate that raised an integration event could not do what the staging
strategy asks. Before, that save threw `InvalidOperationException` on the polling stores, and beside a Cosmos DB,
DynamoDB or Firestore outbox it succeeded while the integration event was staged nowhere.

The host is refused only when all three hold: a repository's strategy (chosen, or resolved from `Auto`) stages
through the outbox store; the registered store cannot do it; and at least one integration event type is
registered with the event type registry. The message names the aggregate, the store, the event type and the
setting. A host whose registered events include no integration event starts exactly as before, with no warning.
When the registry cannot list its types, the host starts and one warning says what the first such save would do.

Measured through each store's public registration, on default configuration, with an integration event type
registered:

| Outbox store | Before | Now |
|---|---|---|
| SQL Server, in-memory | threw at the first such save unless generated `OutboxMetadataSerialization` was registered | refused at start-up, naming the line to add; stages once that and an `IPayloadSerializer` are registered |
| PostgreSQL, Oracle, MongoDB, Redis, Elasticsearch, Marten | threw at the first such save | refused at start-up |
| Cosmos DB, DynamoDB, Firestore | saved, and the integration event was never staged | refused at start-up |

Independently of start-up validation, the save itself no longer stages nowhere: beside a Cosmos DB, DynamoDB or
Firestore outbox, on the default strategy, saving an aggregate that raised an integration event now throws
`InvalidOperationException` before anything is appended. A repository that states
`OutboxStagingStrategy.Deferred` has said it publishes integration events itself and is not refused.

A per-aggregate strategy passed to `AddRepository` is now checked at start-up; before, only the host-wide
`EventSourcedRepositoryOptions` was. `IEventTypeRegistry` gains `RegisteredEventTypes`, with a default that
returns `null`, so an existing implementation compiles unchanged and is treated as unable to answer.

The PostgreSQL outbox store no longer opens a connection when it is constructed. It did so as a probe, which
made start-up validation fail or wait on the database even for a host that had not used the outbox yet. An
unreachable database now fails the first outbox operation that needs it.

**What you may need to change.** If your aggregates raise integration events and your outbox store cannot stage
them, choose `OutboxStagingStrategy.Transactional` where your event store supports it, or
`OutboxStagingStrategy.Deferred` and publish them yourself. On SQL Server and in-memory, add
`services.AddOutboxMetadataSerialization(new OutboxMetadataSerialization(options => new YourJsonContext(options)))`
and register an `IPayloadSerializer`, for example with `AddPluggableSerializer(...)`.

### Changed: Elasticsearch outbox and inbox: the store creates its index and refuses any other mapping; a failed read is an error; a processed inbox entry stays processed

**Breaking for existing Elasticsearch outbox and inbox indices.** Both stores now create their index
themselves, with message headers (outbox) and entry metadata (inbox) stored and not indexed and only the
fields the store queries mapped. Before, the index was mapped dynamically, so the first message to carry a
header or metadata name fixed its type for the whole index and a later message carrying another type under
that name could not be staged or recorded (`document_parsing_exception`). An index that already exists with
any other mapping, including every index created by an earlier version, is refused: the host fails to start,
and every store operation throws `InvalidOperationException` naming the index, what differs and what to do.
Nothing is read from or written to it, and nothing is migrated. To keep what the index holds, create a new
index with the mapping in the package README, reindex into it, and set `IndexName` to it. Otherwise delete
the index and let the store recreate it at start-up. Deleting an outbox index deletes every message in it,
including staged messages that have not been sent, which are then never sent. Deleting an inbox index
deletes the record of which messages were processed, so a message processed before the deletion and
delivered again after it is processed again. The start-up check needs permission to read the index mapping
and to create the index; if Elasticsearch is unreachable at start-up a warning is logged and the check is
repeated before first use.

Behaviour changes in the same two packages, and one in `Excalibur.Data.OpenSearch`:

- **A read Elasticsearch refused throws.** The outbox claim (`GetUnsentMessagesAsync`), the failed and
  scheduled reads, the statistics counts and the cleanup threw nothing and returned an empty batch or zero
  when the request failed; the unscoped `MarkFailedAsync` and `MarkDeadLetteredAsync` reported a message
  whose read failed as not found. The inbox `IsProcessedAsync` returned `false` and `GetEntryAsync` returned
  `null` for a read that failed, and its estate-wide reads, counts and cleanup returned empty or zero. Each
  now throws `InvalidOperationException` carrying Elasticsearch's response. The outbox background service
  logs a throwing claim, waits one polling interval and polls again. Outbox searches are sent with
  `allow_partial_search_results=false`, and an outbox count or cleanup that reports failed shards is
  refused, so an answer that left out a shard is an error as well.
- **The inbox `ReleaseAsync` throws when the claim was not released**: when Elasticsearch refuses the
  delete, and when every attempt loses to another writer that left the entry unfinished. It returned
  normally in both cases, leaving a claim that refuses every redelivery. A claim taken with `TryClaimAsync`
  has no lease and does not expire; repeat `ReleaseAsync` to clear it. The inbox middleware uses the lease
  protocol with this store, where an abandoned lease is offered for retry once it expires.
- **The inbox `MarkProcessingAsync` and `MarkProcessedAsync` are conditional writes.** A processing mark
  that read an entry before another writer marked it processed used to write the entry back as processing,
  so the message was admitted and handled again; of two interleaved processed marks both succeeded. The
  processing mark now leaves the processed entry alone and the second processed mark throws "already
  processed". Both throw if `MaxConcurrencyRetries` attempts are all refused; nothing is written then.
- **The inbox lease operations throw when contention was never decided.** `TryAcquireLeaseAsync` returned
  `null`, and `CompleteAsync` and `FailAsync` returned `false`, when every attempt was refused because the
  entry changed first, which a caller could not tell from "a live lease is held elsewhere" or "the lease
  lapsed". They now throw `InvalidOperationException` in that case; `null` and `false` keep their meanings.
- **The inbox background service no longer stops the host when a drain fails.** `InboxService` rethrew any
  exception from its drain, and an exception escaping a background service stops the host by default, so
  one failed store read (with any provider whose read throws) stopped the application. A failed drain is
  now logged with its exception, counted in the existing processing-error metric, and tried again after
  five seconds, until a drain completes or the host stops. A failed drain is not recorded as activity, so
  the inbox health check degrades while every drain fails.
- **`AddElasticsearchInboxStore` and `UseElasticsearchInboxStore` register `IInboxStore` unkeyed** as well
  as keyed. A host that also called `AddInboxHostedService` could not construct the retry drain
  (`No service for type 'Excalibur.Dispatch.IInboxStore'`).
- **`UseElasticSearch` no longer overwrites earlier configuration.** The outbox and inbox builders reset
  `IndexName` and `RefreshPolicy` to their defaults, so `services.Configure<...Options>(...)` registered
  before the builder was lost. The builders now apply only what was set through them.
- **`ElasticsearchOutboxOptions.DefaultBatchSize` is removed.** Nothing read it: every claim and read takes
  its batch size as an argument, so setting it changed nothing. Delete the assignment.
- **`VerifyOpenSearchConnectivityAsync` works for a host that registered only projection stores**, or only
  `IOpenSearchClient`. It threw `No service for type 'OpenSearch.Client.OpenSearchClient'`. It now pings the
  client the stores use and reports an unreachable cluster as unreachable; a host with no OpenSearch client
  gets an `InvalidOperationException` saying none is registered.

### Fixed: an erasure could lose the record of a key it destroyed, and claim an ordering of legal holds it did not have

Follow-up to the erasure entry below, in `Excalibur.Compliance` and its SQL Server and PostgreSQL stores.

- **A destruction answered just before the claim was lost was never recorded.** An executor staged a key,
  the key provider reported it destroyed, another instance took the request, and the executor's record was
  refused. With a key provider that cannot report destruction status afterwards nobody else could learn
  that answer, and the request could never complete. The record is now written whenever the request itself
  staged that key generation, whoever holds the claim; the superseded executor is still told
  `ClaimLost` and stops.
- **Hold ordering was claimed for connection strings that name no database.** Two stores given the same
  string with no `Database` (PostgreSQL) or `Initial Catalog` (SQL Server) can land in different databases,
  and the framework treated them as one. A store now orders holds only when its connection string names
  its database. **If yours does not, add it**, or the ordering is off.
- **Whether the ordering is in force is now logged.** One Warning at start-up names the reason when it is
  not: the two stores name different databases, one names none, or the legal-hold service is decorated or
  replaced. The server is compared as written, so spell it the same way in both connection strings.
- **Updating a legal hold was not ordered.** An update can reactivate a released hold or extend a lapsed
  one. It now waits for a key decision in flight exactly as a placement does.
- **A hold write that had to wait says so**, in a Warning naming the hold: a key destruction decision or
  another hold write was open in that database when it was written.
- **A scheduled destruction cancelled at the key provider left the request waiting forever.** The handle is
  now recorded with the new `ErasureHandleDisposition.DestructionCancelled` and the request ends
  `PartiallyCompleted`. The framework does not destroy the key again; file a new erasure request.
- **A staged key the provider no longer holds, on a provider that cannot report destruction status, had no
  recorded outcome.** It is now recorded `CannotBeConfirmed`.

**Breaking, for a custom `IErasureStore`:** `StageKeyDestructionAsync`, `RecordKeyDestroyedAsync` and
`RecordHandleOutcomeAsync` return the new two-valued `ErasureJournalWriteOutcome` (`Applied`, `ClaimLost`)
and throw `KeyNotFoundException` for a request that does not exist. `RecordKeyDestroyedAsync` must write
the record when the request's own staged intent for that handle and generation exists, even when it answers
`ClaimLost`. The conformance kit has four new arms and one renamed arm.

**Removed:** the public `IErasureHoldOrdering`, `IHoldOrderedKeyDestructionStore` and
`HoldOrderedStageOutcome`, added in the entry below. They could not be implemented outside the framework's
own stores and are internal now.

### Fixed: Elasticsearch security alerts were never processed, the monitor's indices depended on the client, and other defects in `Excalibur.Data.ElasticSearch`

Several defects in one package, fixed together. Each was measured against a real Elasticsearch.

**Security alerts were never processed.** `ProcessSecurityAlertsAsync`, which the hosted monitoring loop
calls, selected alerts by a `status` field that no stored alert had, so it processed nothing the package
generated. A generated alert that Elasticsearch did not store was only logged, a failed read of pending
alerts returned zero, and alert generation read at most 100 threats.

**The monitor's indices depended on your client.** Each of its documents went to whatever index your
`ElasticsearchClient` resolved for its type, and the package stored no sign-ins, so failed-sign-in detection
worked only on documents you stored yourself in a particular shape.

Behaviour changes:

- **The monitor's index names come from its options, not from the client.**
  `SecurityMonitoringOptions.Indices` names an index for alerts, threats, sign-ins, security events,
  monitoring events and threat indicators. Unset names are `{Prefix}-alerts`, `-threats`, `-signins`,
  `-events`, `-monitoring` and `-indicators`, with `Prefix` defaulting to `excalibur-security`. The client's
  default index and `DefaultMappingFor<T>` mappings are no longer consulted, and a client with neither works.
  **Documents the monitor wrote to client-resolved indices before this change are not read any more**; set
  the names to those indices if you need them. Names Elasticsearch would reject, and two kinds of document on
  one index, stop the host at start-up.
- **Failed sign-ins are stored by the monitor, and deleted after a retention period.**
  `AnalyzeAuthenticationEventAsync` stores each failed sign-in it is handed, under its event identifier, and
  counts those. With the default threshold of five, the fifth failed sign-in of a user within 30 days is the
  threat; before, it took five already stored by you plus one more. Sign-ins you stored yourself are no
  longer counted unless they are in the sign-in index. A failed sign-in's analysis now waits until the
  sign-in is searchable, up to the index refresh interval (one second by default). **A stored sign-in is
  personal data**: it carries the user identifier and whatever else you put in the event (IP address, user
  agent, session identifier, location). The hosted loop deletes stored sign-ins older than
  `SecurityMonitoringOptions.SignInRetentionPeriod` (default 30 days) on every pass, up to 10,000 per pass,
  and logs a failed deletion as an error (event id 106704). With monitoring disabled the loop does not run
  and nothing is deleted.
- **A stored alert has a status, a claimant and a claim instant.** `SecurityAlert.Status` is `Pending` when
  generated, `Claimed` while a host processes it, `Processed` once its processing finished (new
  `SecurityAlertStatus` enumeration, and new `ClaimedBy` and `ClaimedAt`). Alerts stored before this change
  have no status and are not processed.
- **An alert is processed at least once and is never lost; responders must be idempotent.** A pass claims a
  pending alert, runs the response, then records the completion; both writes are conditional on the alert
  not having changed, so one host holds a claim at a time. A host that stops after claiming, or a response
  that throws, leaves the alert `Claimed`, and once `SecurityMonitoringOptions.AlertClaimLeaseDuration`
  (default five minutes) has passed, the next pass on any host processes it. A response can therefore run
  more than once: after such a stop or failure, or when it outlasts the lease. A repeat starts no earlier
  than the lease after the claim. Set the lease longer than your slowest response. The lease is measured by
  Elasticsearch's clock, not the hosts'.
- **One alert per threat.** An alert's identifier is derived from the threat it reports, and alerts are
  stored under it, create-only. Generating alerts again over the same window stores nothing new and raises
  `SecurityAlertGenerated` for nothing; the call returns the alerts that already exist, as stored, with their
  current status. A threat with no identifier (`Guid.Empty`) still gets a new alert each time.
- **`SecurityAlertGenerated` is raised after the alerts are stored**, not before, and only for alerts this
  call created.
- **Failures now throw.** Both `GenerateSecurityAlertsAsync` overloads throw `InvalidOperationException` when
  an alert is not stored; the overload taking threats used to return an empty list on any error.
  `ProcessSecurityAlertsAsync` throws when the read of claimable alerts fails or a claim or completion is
  refused for a reason other than the alert having changed. The hosted loop logs a failed pass as an error
  (event id 106703) and continues after `MonitoringInterval`; it no longer ends on the first exception.
- **Alert generation reads every threat in the window**, in pages of 100, instead of the first 100 in no
  defined order. There is no upper bound: a wider window reads more.
- **The risk calculation says when its read was cut.** `CalculateSecurityRiskAsync(RiskCalculationRequest, ...)`
  still reads at most 1000 security events of the last 24 hours; when more match it now logs a warning.

Also fixed:

- **An index move behind an alias failed the first time.** `ProjectionRebuildRequest.ForIndexMove` uses
  aliasing by default, and the rebuild failed with "The authoritative alias state could not be read" whenever
  the alias did not exist yet. It now creates the alias on the first move and moves it on later ones.
  `IIndexAliasManager.GetAliasesAsync` returns an empty list for a name nothing carries, where it threw. A
  rebuild whose alias cannot be created now finishes as failed; it used to report success without the alias.
- **Monitored operations carried no index or document label.** `IResilientElasticsearchClient` registered by
  `AddMonitoredResilientElasticsearchServices` read both by reflection from a member the client library no
  longer has, so traces, metrics and request logs had neither, on every host. They are now read from the
  request's own properties. A request that names no index (for example a bulk request naming its index per
  operation) still carries no label. The package no longer raises any trim or Native AOT diagnostic when
  published whole; it raised twenty.
- **The monitored client can be registered under Native AOT.** New overload
  `AddMonitoredResilientElasticsearchServices(client, options)` takes a built client and an options object
  and binds nothing. The overloads taking `IConfiguration` bind by reflection and are annotated so; on a
  trimmed or Native AOT host, where binding leaves the settings unset, start-up now fails with a message
  naming the registrations to use instead, where it said only that a connection target was required.
- **Configured resilience settings were ignored.** The retry and circuit-breaker pipeline was built from
  default settings whatever `ElasticSearch:Resilience` said, and `AddResilientElasticsearchServices(client,
  options)` discarded the options it was handed. Both now build the pipeline from what was configured.
  **If you had configured values, they take effect now**: check your retry counts, delays and breaker
  thresholds.
- **Logged and traced bodies changed.** A request body is now the request as the client serializes it. A
  response body is the bytes Elasticsearch sent, and is recorded only when the client captured them
  (`DisableDirectStreaming`); without that, no response body is recorded. The request log no longer has a
  `RouteValues` entry; it was always empty.
- **An Elastic Cloud identifier was used as a URL.** With `ElasticSearch:CloudId` set,
  `AddElasticsearchServices` now connects to the deployment the identifier names, and refuses to build the
  client without credentials (`Connection:ApiKey`, `Base64ApiKey`, or `Username` and `Password`). The
  builder has a new overload, `es.CloudId(cloudId, credentials)`; `es.CloudId(cloudId)` without credentials
  now throws `InvalidOperationException` from `AddExcaliburElasticSearch`, where it registered a client that
  could not connect.
- **The package README's examples did not compile.** Every C# example in it is now compiled against the
  source and every configuration example is bound to the options with unknown keys refused, on every test
  run.

What was verified natively (win-x64): a published Native AOT executable hands the monitor five failed
sign-ins, gets the threat on the fifth, generates one alert, reads it stored as `Pending`, processes it once
with one automated response, reads it stored as `Processed`, and processes nothing on a second pass;
processes an alert left `Claimed` with an expired lease; stores no second alert when alerts are generated
again; registers the monitored client through the new overload and reads the index and document labels of a
monitored delete; is refused by the configuration-bound registration with the new message; and completes an
index move into an alias that did not exist. What was not: the two-host and takeover cases, the failure
paths, sign-in retention; a linux-x64 publish.

### Changed: ASP.NET Core endpoint helpers gain a path that needs no reflection; the GCS cold event store says it cannot run under Native AOT

**`Excalibur.Dispatch.Hosting.AspNetCore`: two families of endpoint helpers are now safe to call from a
trimmed or Native AOT application.**

- `DispatchPostBodyAction<TRequest, TAction, TResponse>` and `DispatchPostBodyAction<TAction, TResponse>` no
  longer carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. Where reflection-based serialization
  is available they bind as before. On a trimmed or Native AOT host they read the body and write the
  response through the JSON metadata registered with `ConfigureHttpJsonOptions`; a request with no body, a
  malformed body or a JSON `null` is answered 400, a body with a non-JSON content type 415, and nothing is
  dispatched. OpenAPI metadata inferred from a handler signature is not produced on that host.
- Eight new overloads take a binder, `Func<HttpContext, CancellationToken, ValueTask<TMessage>>`, in place of
  a reflectively bound request type: `DispatchPostAction<TAction>`, `DispatchPostAction<TAction, TResponse>`,
  `DispatchGetAction<TAction, TResponse>`, `DispatchPutAction<TAction>`, `DispatchPutAction<TAction, TResponse>`,
  `DispatchDeleteAction<TAction>`, `DispatchDeleteAction<TAction, TResponse>` and `DispatchPostEvent<TEvent>`.
  They bind nothing by reflection and behave the same on every host.
- **A type with no JSON metadata now stops the application while endpoints are mapped.** The body helpers
  need metadata for the request type, and every one of these helpers that writes the response for you needs
  it for `TResponse`. Mapping throws `InvalidOperationException` naming the type and the route. Supply a
  `responseHandler` to write a response type yourself.
- The overloads that bind a request type with `[AsParameters]` are unchanged and still declare both
  requirements. Use the binder overload of the same name in an application you trim or publish as Native AOT.

**`Excalibur.EventSourcing.Gcs`: not supported under Native AOT, and now says so.** A Native AOT publish and
run showed the Google Cloud Storage client library building each request by reflection: the first storage
call failed with a request parameter reported as missing. The package now declares itself not AOT
compatible, `UseGcsColdEventStore` carries `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, and on a
host without dynamic code it throws `PlatformNotSupportedException` naming the package during registration.
A project that calls it with trim or AOT analysis on now gets a build warning at that call. Use
`Excalibur.EventSourcing.AwsS3` or `Excalibur.EventSourcing.AzureBlob` in a Native AOT application.

**Requirements that were suppressed inside the framework are now declared or removed.**

- `Excalibur.Data.CosmosDb`: the projection store no longer disables the trim and AOT analyzers for its
  whole file. Three private members that serialize the projection now declare the requirement their callers
  already declared; no public member changed.
- `Excalibur.A3`: `ActivityAudit<TRequest, TResponse>` builds its audit serializer options on first use,
  inside the member that declares the reflection requirement, instead of in a static initializer that ran
  for every closed type.
- `Excalibur.Jobs`: the Quartz adapter's lookup of a job type by name is removed from a Native AOT
  application even when the assembly is kept whole. It already returned nothing there.
- `Excalibur.EventSourcing`: the materialized-view registration record declares the members it needs from a
  builder type on its constructor parameter as well as on its property.
- **Configuration binding is generated code in 55 more packages.** They now use the configuration binding
  source generator, so the `BindConfiguration` path of their registration builders no longer reflects over
  the options type, and the 229 suppressions that marked those calls as reflective are gone. Each package
  builds with the trim and AOT analyzers as errors and none of those suppressions. Nine packages keep the
  reflective binder and their suppressions, because the generator cannot bind a member of their options type
  or the same member reaches other reflection: `Excalibur.Cdc.CosmosDb`, `Excalibur.Cdc.DynamoDb`,
  `Excalibur.Cdc.Firestore`, `Excalibur.Compliance.Aws`, `Excalibur.Compliance.Azure`,
  `Excalibur.Data.DynamoDb`, `Excalibur.EventSourcing.SqlServer`, `Excalibur.Saga` and
  `Excalibur.Dispatch.Hosting.Serverless.Abstractions`. `Excalibur.Domain` keeps it too: generated binding
  code would make the domain package reference the configuration packages directly.
- **Three option members changed from `init` to `set` so that configuration still reaches them.** Generated binding code assigns nothing to an `init`-only property when it binds an existing options instance, which is what `BindConfiguration` does, and reports nothing when it skips one; the reflection binder set them. The members are `OpenSearchConfigurationOptions.Url` and `OpenSearchConfigurationOptions.Urls` in `Excalibur.Data.OpenSearch`, and `EncryptionOptions.ExcludedMessageTypes` in `Excalibur.Security`. With the binder switched and these members still `init`-only, a value configured for them was ignored: the OpenSearch registration then failed validation for a missing connection target, and the encryption exclusion list was left unset with no error. Code that sets these members in an object initializer is unaffected. An architecture test now binds every options type that generated code binds, once through each binder with every member configured, and fails on any member whose configured value is lost.

**Handler promotion in a trimmed application.** `AutoPromoteStatelessHandlersToSingleton` was measured in an
application published trimmed and not ahead-of-time compiled: handlers holding per-message state kept one
instance per dispatch and a stateless handler was shared. No code changed; the documentation now states
which publish modes the proof is valid in.

Not changed, and worth knowing: the `[AsParameters]` endpoint helpers have no reflection-free equivalent of
their request binding, by design; `Excalibur.Data.Firestore` and `Excalibur.Caching`, which declare
themselves not AOT compatible, still contain suppressed reflection that a publish reports against those
assemblies; and the GCS provider has not been run in a trimmed, non-AOT application.

### Fixed: erasure could certify over a legal hold, destroy a key after losing its claim, wait forever on a re-provisioned key, and complete with nothing recorded for a key

Four defects in erasure execution, in `Excalibur.Compliance` and its SQL Server and PostgreSQL stores.

- **A legal hold placed against the last key was never read.** The hold was read before each key and not
  after the last one, so a hold committed between that read and the key's destruction was seen by nothing
  and the erasure completed with a certificate. A single-key data subject is always the last key. The hold
  is now read again after the last key, before any outcome is recorded, and before a request that was
  awaiting its provider's destruction is completed. A hold found then ends the run `PartiallyCompleted`,
  naming the hold and the key handles already destroyed, and erasure contributors are not run. **This does
  not undo a destruction already sent to the key provider.** It stops the framework certifying a clean
  erasure over the hold.
- **Where legal holds and erasure requests are in one database that both connection strings name, a hold
  that commits before a key's destruction decision now blocks that key.** In separate databases this
  ordering does not exist; see the package's `ARCHITECTURE.md`.
- **An executor that lost its claim kept destroying keys.** It is now refused before its next key is sent
  for destruction and returns the new `ErasureExecutionOutcome.Superseded`. One key provider call can still
  follow a lost claim, for a key staged just before the claim was lost; the outcome names it.
- **A key handle re-provisioned after its destruction was scheduled left the request
  `AwaitingKeyDestruction` forever.** Confirmation now asks about the generation that was staged. A key
  provider that implements the new `IKeyGenerationDestructionStatusProvider` completes the request; with
  one that does not, the handle is recorded `CannotBeConfirmed` and the request ends `PartiallyCompleted`.
  Of the shipped providers only the in-memory one implements it.
- **A key that was already deleted-but-recoverable when an erasure reached it left no record, and the
  request could still complete.** Every enumerated handle now ends with an outcome on
  `ErasureStatus.HandleOutcomes`, and a request completes only when each is `Destroyed` or `Absent`.

**Breaking, for a custom `IErasureStore`:** `StageKeyDestructionAsync` and `RecordKeyDestroyedAsync` take a
`claimIdentity` and return `ErasureJournalWriteOutcome`; `RecordHandleOutcomeAsync` is new;
`GetStagedKeyGenerationsAsync` returns the intents of every request of the same data subject.

**Schema:** apply `011_AddErasureHandleOutcomes.sql` (SQL Server) or `010_AddErasureHandleOutcomes.sql`
(PostgreSQL). The erasure store refuses to start without the new column.

### Fixed: under Native AOT the Elasticsearch outbox store could not read its own messages through a client it did not build; `ElasticsearchOutboxSerializer` is removed

On a Native AOT host `ElasticsearchOutboxStore` worked only with the client `UseElasticSearch` builds for a
node address. With any other client (one passed to `Client` or `ClientFactory`, one already registered, or a
store constructed directly or registered with `AddElasticsearchOutboxStore`) it stored a staged message and
could then do nothing with it. Measured with a published native executable that never calls
`UseElasticSearch`, against a real Elasticsearch 9.0.0, through public API only: the claim read threw, and so
did the sent, failed and dead-letter marks with and without a claim, the scheduled-message read and the
statistics read. The failed-message read returned nothing and cleanup deleted nothing. Twenty of twenty-three
checks failed. Nothing was delivered. A header value of an application type was stored as an empty object
(`"headers":{"order":{}}`) and the write reported success, in that executable and in one that does call
`UseElasticSearch`. Hosts where reflection-based serialization is available were not affected.

The store now serializes its own document with source-generated metadata and sends and reads the JSON through
the client's transport, as the Elasticsearch inbox store does. The client supplies the connection,
authentication and node pool and nothing else, so the store behaves the same with every client. Field names
and value formats in the index are unchanged; an existing index needs no migration.

**Removed: `ElasticsearchOutboxSerializer` and `ElasticsearchOutboxSerializer.Create`.** They built a source
serializer for the client, and the store no longer uses the client's source serializer. Delete the
`sourceSerializer:` argument that called `ElasticsearchOutboxSerializer.Create` from your
`ElasticsearchClientSettings`; a client needs no outbox-specific configuration. If you passed it generated
metadata for your own header types, pass the same metadata to `SourceSerializer(...)` on the builder, or set
the new `ElasticsearchOutboxOptions.HeaderTypeInfoResolver`.

**Added: `ElasticsearchOutboxOptions.HeaderTypeInfoResolver`.** JSON metadata for your own types used as
message header values, for a trimmed or Native AOT host. `IElasticSearchOutboxBuilder.SourceSerializer(...)`
sets it, and now applies to a client you supply as well as to one the package builds. Use the property when
you construct the store yourself or register it with `AddElasticsearchOutboxStore`.

**What you must know on a trimmed or Native AOT host: a header value of your own type is refused unless you
supply its metadata.** Strings, numbers, booleans, dates, GUIDs, JSON values and nested dictionaries and lists
of those are stored. A header value of any other type makes `StageMessageAsync` throw `NotSupportedException`
naming the type, and nothing is stored, unless `HeaderTypeInfoResolver` covers the type. Through the client the
package builds this was already a refusal, raised as the client's `UnexpectedTransportException` wrapping that
exception; it is now the `NotSupportedException` itself. Through any other client it was the empty object
described above.

**Behaviour changes on every host.**

- The client `UseElasticSearch` builds for `NodeUri`, `NodeUris` or `CloudId` now has default settings. If you
  resolve that `ElasticsearchClient` from the container to store documents of your own in a Native AOT
  executable, and relied on the metadata given to `SourceSerializer(...)` reaching its source serializer, build
  the client yourself with your source serializer and pass it to `Client(...)`.
- Where reflection-based serialization is available, a header value of your own type staged through the client
  the package builds is serialized by reflection. It used to be refused unless you supplied metadata. A client
  you supplied always behaved this way.
- Failure messages from the store carry the transport's debug text instead of the server's one-line reason.
- `GetAllTenantsFailedMessagesAsync` compares its `olderThan` cutoff, and `GetAllTenantsScheduledMessagesAsync`
  its `scheduledBefore` bound, as the instant each denotes. They used to send the local clock reading without
  its offset, which is the same instant only for a value expressed in UTC.

What was verified: natively (win-x64, real Elasticsearch 9.0.0), with the client the package builds and with a
default client in a second executable that never references the package's registration, the store stages,
claims, marks sent, failed and dead-lettered with and without a claim, reads scheduled and failed messages,
reports statistics and cleans up, each stored document was read back over HTTP with its fields, and a header
value of an uncovered type is refused by name with nothing stored. A header value of an application type with
supplied metadata is stored and read back natively through the builder. The publish raises no trim or AOT
diagnostic on a framework type. On a managed host the stored bytes of a staged, scheduled, claimed, sent,
failed and dead-lettered message and of the four completions that name a claim are pinned against a real
Elasticsearch through both kinds of client, and were captured before the change. What was not: a linux-x64
publish; `HeaderTypeInfoResolver` set directly on the options in a native executable (the builder path, which
sets the same property, was); the reflection-based `EnqueueAsync`, which serializes the message payload by
reflection and keeps its trimming annotations.

### Fixed: Elasticsearch security alert generation from stored threats did not work on any host

`IElasticsearchSecurityAlerting.GenerateSecurityAlertsAsync(SecurityAlertRequest, ...)` never returned an
alert, on a managed host or under Native AOT. It sent a search with an empty query, which Elasticsearch
refuses, and reported the refusal as "no threats". Had the query been sent it would still have found
nothing: no part of the package stored a detected threat, the time filter named a field a threat does not
have, and it used only the length of the requested window, not its start and end.

What works now, measured against a real Elasticsearch on a managed host: when
`AnalyzeAuthenticationEventAsync` detects a threat it stores it, and an alert request returns alerts for the
stored threats detected between its `StartTime` and `EndTime` that match its event types and target systems.

Behaviour changes:

- **A detected threat is stored**, in the index your `ElasticsearchClient` resolves for `DetectedThreat`
  (`DefaultMappingFor<DetectedThreat>`, otherwise the client's default index). The monitor creates that
  index if needed and declares `threatId`, `threatType` and `source` as `keyword` and `detectedAt` as `date`.
  If Elasticsearch does not store the threat, `AnalyzeAuthenticationEventAsync` throws
  `InvalidOperationException` after raising `ThreatDetected`.
- **A failed search throws instead of looking like an empty result.** `GenerateSecurityAlertsAsync` throws
  `InvalidOperationException` when the threat search fails, and
  `CalculateSecurityRiskAsync(RiskCalculationRequest, ...)` throws it when the security-event search fails,
  where it used to report low risk. A failed sign-in read sets `HasError` on the analysis result, where it
  used to count as zero failed sign-ins. An index that does not exist yet is still read as empty.
- **`StartTime` and `EndTime` of an alert request are now the window searched.** Before, only their
  difference was used, measured back from the present.
- **Every read of the monitor is confined to one index**: the index your client resolves for
  `DetectedThreat`, `AuthenticationEvent`, `ElasticsearchSecurityEvent` or `SecurityAlert`. They used to
  search every index in the cluster, so an unrelated document could be counted as a failed sign-in or make
  the risk calculation throw. **If you store sign-ins or security events for the monitor to read, they must
  now be in the index the client resolves for `AuthenticationEvent` or `ElasticsearchSecurityEvent`.** Map
  each of these types to its own index; without a mapping they all use the client's default index.

Not changed by that fix, and changed since: at that point the package stored no sign-ins, so detection
needed yours; `ProcessSecurityAlertsAsync` found no alert the package stored, because it looked for a
`status` field a stored alert did not have; and none of it had been run on a published Native AOT
executable. All three have since been addressed, and the index a monitor document lives in is now named by
the monitor's options rather than resolved by the client: see "Fixed: Elasticsearch security alerts were never processed, the monitor's indices depended on the client, and other defects in `Excalibur.Data.ElasticSearch`".

### Fixed: under Native AOT, the Elasticsearch inbox stored entries without their fields and could not read them; the Elasticsearch outbox no longer stores a staged message empty

**Inbox.** On a Native AOT host `ElasticsearchInboxStore` reported success while storing each entry with
only its `status` field. Measured with a published native executable against a real Elasticsearch 9.0.0,
through public API only: an entry created with a payload and metadata was stored as `{"status":0}`, so the
message id, the handler, the message type, the payload and the metadata were not stored at all. A first-writer
processed mark, a claim and a lease kept only the fields that are numbers or are written by the lease script.
Every read of an entry threw (`GetEntryAsync`, `IsProcessedAsync`, `MarkProcessedAsync`, `MarkFailedAsync`,
`ReleaseAsync`, the all-entries read), and the failed-entry read threw before it reached Elasticsearch.
Completing or failing a lease threw with a client whose source serializer covers only your own types. The
first-writer checks themselves (`TryMarkAsProcessedAsync`, `TryClaimAsync`, `TryAcquireLeaseAsync`) still
refused a second writer, because they depend on the document identifier and not on its content. Hosts where
reflection-based serialization is available were not affected.

The store now serializes its entry with source-generated metadata and sends and reads the JSON itself, so
what is stored no longer depends on how the `ElasticsearchClient` was configured. Field names and value
formats in the index are unchanged; an existing index needs no migration.

**What you must know on a trimmed or Native AOT host: inbox metadata values of your own types are refused.**
Strings, numbers, booleans, dates, GUIDs, JSON elements and nested dictionaries and lists of those are
stored. A metadata value of any other type makes `CreateEntryAsync` throw `NotSupportedException` naming the
type, and nothing is stored. Where reflection is available nothing changes.

**Outbox.** `ElasticsearchOutboxStore` leaves its document to the client's source serializer. A client the
package builds for you (`NodeUri`, `NodeUris`, `CloudId`) carries the package's generated metadata, and was
measured natively to store and read every field. A client you build without
`ElasticsearchOutboxSerializer.Create` does not, and in a native executable that never called
`UseElasticSearch` (a store constructed directly, or registered with `AddElasticsearchOutboxStore`),
`StageMessageAsync` reported success and stored `"_source": {}`; the claim read then returned nothing and no
error was raised anywhere. The store now keeps its document's members itself, so the same executable stores
the staged message with its fields. At that point such a client still could not read on a Native AOT host:
the claim read, the sent and failed marks and the statistics read threw there. That is fixed by the entry
titled "under Native AOT the Elasticsearch outbox store could not read its own messages through a client it
did not build": the store now serializes its own documents, any client works, and
`ElasticsearchOutboxSerializer` is removed. Header values of your own types are covered by
`ElasticsearchOutboxOptions.HeaderTypeInfoResolver` or the builder's `SourceSerializer(resolver)`.

On every outbox client, `GetAllTenantsFailedMessagesAsync` with a retry limit threw on a Native AOT host
before it reached Elasticsearch. It now sends the same bound in a form the client can serialize there; which
messages it returns is unchanged.

**Behaviour changes on every host.** Failure messages from the inbox store carry the transport's debug text
instead of the server's one-line reason. The inbox failed-entry read compares its `olderThan` cutoff as the
instant it denotes; it used to send the cutoff's local clock reading without its offset, which is the same
instant only for a cutoff expressed in UTC.

What was verified: natively (win-x64, real Elasticsearch 9.0.0), every inbox write path stores its fields
and every inbox read returns them, with a default client and with a client whose source serializer knows
only the application's types; an uncovered metadata value is refused and nothing is stored; the outbox
stores and reads a message whole with a package-built client; and, in an executable that never references
the registration, a default client stores the staged message whole and its reads throw. The publish raises
no trim or AOT diagnostic on a framework type. On a managed host, the stored bytes of the inbox entry on
each write path and of a staged outbox message are pinned against a real Elasticsearch, captured before the
change. What was not: a linux-x64 publish; the outbox's scheduled-message read, dead-letter transition and
claim-scoped completions natively. `Excalibur.Data.OpenSearch` remains not compatible with Native AOT:
measured the same way against a real OpenSearch 2.16.0, every write and read through its dead-letter
handler, materialized-view store, persistence provider and projection store throws, and nothing is stored.

### Fixed: under Native AOT, the other documents the ElasticSearch package stores for itself were stored empty or could not be read

On a Native AOT host the dead-letter handler, the security monitor, the materialized-view store, the
projection error handler and the projection rebuild manager reported success while storing their own
documents as `"_source": {}`. Measured with a published native executable against a real Elasticsearch
9.0.0, document by document: the dead letter, the security monitoring event, the materialized view, the
projection error record (single and bulk) and the rebuild operation were each stored empty. The reads failed
too. Reading a security audit event threw, so audit search, integrity validation and archival all failed;
reading a materialized view or its position threw; the rebuild status read threw; the projection error read
returned nothing; the monitor's risk calculation threw and its count of failed sign-ins silently read as
zero. The security audit event itself and the materialized-view position were stored whole and are
unchanged. Hosts where reflection-based serialization is available were not affected.

These components now serialize their own documents with source-generated metadata and send and read the JSON
themselves, so what is stored no longer depends on how the `ElasticsearchClient` was configured. Field names
and value formats in the index are unchanged; an existing index needs no migration.

**What you must do on a trimmed or Native AOT host: give the dead-letter handler metadata for your document
types.** A dead letter carries your document. Set `ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver`
(new) to a source-generated `JsonSerializerContext` covering every type you pass to
`HandleDeadLetterAsync`. Without it, or for a type it does not cover, the handler throws
`NotSupportedException` naming the type and stores nothing; it no longer stores an empty document. Where
reflection is available the property is not consulted and nothing changes. Likewise, a metadata or context
value of one of your own types in a projection error or a rebuild request is refused by name on such a host;
strings, numbers, booleans, dates, GUIDs, JSON elements and nested dictionaries and lists of those are
stored.

**Behaviour change on every host: a monitoring event Elasticsearch does not accept now throws.**
`MonitorSecurityEventAsync` used to log success whatever Elasticsearch answered. It now throws
`InvalidOperationException` when the write is not accepted.

What was verified: natively (win-x64, default client settings, real Elasticsearch 9.0.0), each document above
is stored with its fields and the component's own read returns it, through public API only; an uncovered
dead-letter type is refused and nothing is stored; the publish raises no trim or AOT diagnostic on a
framework type. On a managed host, the stored bytes of every document are pinned against a real
Elasticsearch, captured before the change. What was not: a linux-x64 publish; the repositories and the
persistence provider, which store your own document type through your client; and alert generation from
stored threats, which reads nothing on any host because the search it sends is malformed, so the alert it
would store is pinned on a managed host only. Also found and not changed: a projection rebuild that switches
an alias fails when the alias does not exist yet, on every host.

### Fixed — contract versioning honours `BypassVersionCheckForTypes`, and a logger that returns no scope no longer fails every event

`ContractVersionCheckOptions.BypassVersionCheckForTypes` was read by nothing, so a type listed there was
checked like any other. It is now honoured: an entry matches a message whose runtime type has that simple
name or that full name, compared ordinally, and such a message is passed on without a version check. A
derived type is not matched by its base type's name.

Separately, the middleware threw on every event when the logging provider returned no scope from
`BeginScope`, which the logging contract allows. It now carries on without one.

### Fixed — `UseContractVersioning()` works with no other registration

`dispatch.UseContractVersioning()` on its own failed when the pipeline was built: nothing registered the
version service the middleware needs. The only registration was inside `AddDefaultDispatchPipelines`,
which is marked as unsafe for trimming and Native AOT. The call now registers the middleware and the
built-in version service itself. Both are replaceable: register your own `IContractVersionService` to
apply a richer compatibility rule. The built-in one allows every version until `SupportedVersions` is set,
then allows exactly the listed versions.

### Fixed — selecting a pipeline profile no longer discards middleware you added yourself

Selecting a profile cleared every middleware already added to that pipeline. `AddDefaultDispatchPipelines`
selects the built-in default profile, which seats nothing, so a control added with a `Use…` call on the
dispatch builder (for example `UseContractVersioning()`) was removed with no error and no log, whichever
of the two was registered first. A host configured that way ran none of the middleware it had asked for:
with contract versioning, an event whose `[ContractVersion]` was outside `SupportedVersions` was handled.

A profile is now a baseline. Selecting one replaces what an earlier profile selection seated and keeps every
middleware added explicitly. `Clear()` still removes everything. If you relied on a profile selection to
remove middleware you had added, call `Clear()` before selecting it.

The default profile is still empty by design: `AddDefaultDispatchPipelines` on its own runs no contract
versioning, validation or authorization. Add the control, or select a profile that names it.

### Fixed — contract versioning on Native AOT did not see a version stated in a property

`ContractVersionCheckMiddleware` found the version of a message that neither implements `IVersionedMessage`
nor carries `[ContractVersion]` by looking for a public property named `Version` or `ContractVersion` through
reflection. A Native AOT or trimmed publish does not keep that property metadata for a message type, so the
lookup found nothing and the message was treated as unversioned: with `RequireExplicitVersions` at its default
of `false`, an event carrying a version your `IContractVersionService` would have refused reached its handler.
The same event was refused on a host with reflection.

- **Added.** `ContractVersionCheckOptions.ReadVersionFrom<TMessage>(Func<TMessage, string?>)` declares how a
  message type's version is read, without reflection. It is consulted after the version header,
  `IVersionedMessage` and `[ContractVersion]`, and before the property lookup.
- **Changed.** On a host without dynamic code, the first event that yields no version and has no such property
  visible logs one warning per process (event id 31304) naming the trim-safe sources.
- **Unchanged.** The property lookup still runs, and still works wherever the property metadata is present.
- **What to do.** If you publish trimmed or as Native AOT and a message type states its version only in a
  `Version` or `ContractVersion` property, declare a reader for it, implement `IVersionedMessage`, or apply
  `[ContractVersion]`. Set `RequireExplicitVersions = true` if an event with no discoverable version must be
  refused rather than passed on.

### Changed (BREAKING) — a legal-hold check takes the instant that lapse is judged against

`ILegalHoldService.CheckHoldsByHashAsync` and `ILegalHoldService.CheckHoldsAsync` take a required
`DateTimeOffset lapseEvaluatedAt` immediately before the cancellation token. `LegalHoldService` carries the
same change.

- **What to pass.** One instant per logical operation. A single check passes the current time from your
  `TimeProvider`, which reproduces the previous behaviour. An operation that checks more than once passes the
  instant it took before its first check to every later check.
- **What it pins.** Only whether an observed hold had already lapsed: a hold whose `ExpiresAt` is at or before
  the instant is not reported.
- **What it does not pin.** Which holds are read. The store is queried fresh on every call, so a hold created
  after the instant is still reported.
- **If you implement `ILegalHoldService`.** Add the parameter and judge expiry against it instead of your own
  clock. Do not use it to exclude holds created after it.

An erasure now takes one instant before its first hold check and passes it to every check in that execution,
including the check before each key it destroys. Previously each check read the clock again, so a hold could be
in force before one key and lapsed before the next. A hold placed while an erasure is running still stops it at
the next key, exactly as before.

### Fixed: under Native AOT, ElasticSearch projection management stored its own documents empty

On a Native AOT host `SchemaEvolutionHandler` and `EventualConsistencyTracker` reported success while storing
their own documents as `"_source": {}`. Measured with a published native executable against a real
Elasticsearch 9.0.0: the schema-history document, the migration-history document and the consistency-tracking
write-event document were each stored empty, and `GetSchemaHistoryAsync` returned no versions. The read-event
and checkpoint documents are written by the same code and were not measured separately before the fix. Hosts
where reflection-based serialization is available were not affected.

These components now serialize their own documents with source-generated metadata and send the JSON
themselves, so what is stored no longer depends on how the `ElasticsearchClient` was configured. A client you
construct yourself needs no source serializer and no type metadata for them. Field names and value formats in
the index are unchanged; an existing index needs no migration.

What was verified: natively (win-x64, default client settings, real Elasticsearch 9.0.0), each of the five
documents is stored with its fields and the framework's own reads return what was written, through the public
API of both components; the publish raises no trim or AOT diagnostic on a framework type. On a managed host,
the stored bytes of every document are pinned against a real Elasticsearch. What was not: a linux-x64 publish,
and the other components of this package that hand a document to the client's source serializer
(repositories, the dead-letter handler, security auditing and monitoring, materialized views, the rebuild
manager, the projection error handler), which have not been measured under Native AOT.

**Behaviour change on every host: a history write that fails now throws.** `RegisterSchemaVersionAsync` used
to log a warning and return when Elasticsearch did not accept the write, so the caller was never told the
version was not recorded. It now throws `InvalidOperationException` naming the projection, the version and the
index. `ExecuteMigrationAsync` does the same when the migration result cannot be recorded; the plan's steps
have already run at that point and are not undone, and the message says so. Code that relied on either call
returning after a failed write needs to handle the exception.

Also in this path: `SchemaVersionRegistration.Schema` is an `object`. A `JsonElement`, a `JsonDocument` or a
`string` is now converted to JSON without reflection on every host. Any other object is still serialized by
reflection where that is available; on a host where it is not, registering one is refused with a
`NotSupportedException` naming the type. The native publish raises no trim or AOT diagnostic on this path.

### The SQL Server dead-letter queue can serialize your message types without reflection

`SqlServerDeadLetterQueueOptions.PayloadTypeInfoResolver` is new. The queue stores each dead-lettered
message as JSON, and the message types are yours, so the framework cannot generate their JSON metadata.
On a trimmed or Native AOT host, set the property to a resolver that covers every message type you
dead-letter, typically your own source-generated `JsonSerializerContext`:

```csharp
services.Configure<SqlServerDeadLetterQueueOptions>(o => o.PayloadTypeInfoResolver = MyMessagesJsonContext.Default);
```

Where reflection-based serialization is available nothing changes: it is still used, the property is not
consulted, and the stored JSON is the same. Where it is not available, a message whose type the resolver
does not cover is refused with a `NotSupportedException` naming the type. Dead-letter metadata and replay
no longer use reflection on any host; a replay handler still receives the stored payload as a `JsonElement`.

Verified by a published Native AOT executable against a real SQL Server (`tests/harnesses/ConsumerTypeJsonAotProbe`):
a covered type is stored in camel case with its metadata, replay hands the handler the stored JSON, a message
declared as `object` is stored by its runtime type, and an uncovered type is refused by name with nothing stored.
The publish raises no trim or AOT diagnostic on a framework type; the SQL Server driver raises its own.

### Fixed — work a handler started and did not await could dispatch under another message's tenant

On a host that registered `IMessageContextAccessor`, work a handler started and did not await could, in one
ordering, dispatch as a child of a different message and carry that message's tenant, user and correlation,
with no error. The ordering: the leftover work dispatches a message while its handler is still running; that
dispatch is still in progress when the handler returns and the pooled context is handed to the next
message; the dispatch then finishes, and the next context-free dispatch from the same work is a child of the
next message. The dispatcher now puts back exactly the ambient value the work held before each dispatch, so
once the handler's message has finished, a context-free dispatch from leftover work starts a new root with
no tenant. Awaited work is unaffected.

Two limits are now stated in the dispatch guarantee document rather than implied. A read of the ambient
context already in progress when the context is recycled can observe the next message's values. A reference
to the context object itself (the handler's `IMessageContext` parameter, or one read from the accessor and
kept) is the pooled instance: once it has been handed to another message it reads and writes that message's
context and nothing detects it. Work that outlives its handler takes a child created with
`context.CreateChildContext()` **before the handler returns**, or copies the values it needs.

### Fixed — a context's own service provider is no longer bypassed on what it says about itself

Handler activation sent a dispatch to the host's root provider whenever the context's provider implemented
`IServiceProviderIsService` and answered `false` for `IServiceProvider`. A container that answers that way
while holding the handler had the handler activated from the root instead, with no error. Only the
framework's own placeholder (the provider a `MessageContext` built without one carries) is now sent to the
root, recognised by reference; every other provider is attempted first and the root is the fallback, as
before. The `GetService` and `IsService` calls this made on every activation are gone.

**What changes for you.** A hand-written provider on the context that implements `IServiceProviderIsService`,
answers `false`, and holds no handlers was previously skipped at no cost. It is now attempted and the root
is the fallback, which costs a thrown and caught exception on every dispatch. If your provider holds no
handlers, leave it off the context.

### Changed — `WithMetadataSerialization` is found without an extra `using` (breaking for code naming its class)

`OutboxMetadataSerializationBuilderExtensions` moved from `Excalibur.Outbox` to
`Microsoft.Extensions.DependencyInjection`, where every other outbox and event-sourcing builder extension
already lives. `outbox.WithMetadataSerialization(...)` now resolves wherever the builder is in scope. Code
that calls the extension method is unaffected; code that names the static class must change its namespace.

### Changed — metadata and header dictionaries are written without reflection on trimmed and Native AOT hosts

A snapshot's metadata, an inbox entry's metadata and an outbound message's headers are dictionaries whose
values are typed `object`. Several stores wrote them with the reflection-based JSON serializer and silenced
the trimming and ahead-of-time warnings in our own build, so a trimmed or Native AOT host published without
a warning and then met a reflective serializer at its first write. That is fixed for:

- snapshot metadata in the SQL Server, PostgreSQL, Oracle, Redis and MongoDB snapshot stores, and in the
  public `SaveSnapshotRequest` constructors of the three relational packages;
- inbox entry metadata in the SQL Server and Oracle inbox stores;
- outbox headers converted by `OutboxMessage.FromOutboundMessage`, which the Oracle and PostgreSQL outbox
  stores use. (The SQL Server outbox store registered without `OutboxMetadataSerialization` is unchanged: it
  already refuses to start on a host without reflection and names the overload to use.)

**A host with reflection available is unchanged**: the same serializer runs and the stored JSON is
byte-identical. Where dynamic code or reflection-based serialization is unavailable (Native AOT, or
`JsonSerializerIsReflectionEnabledByDefault` set to `false`), those writes now go through generated metadata
that covers `string`, `bool`, `byte`, `short`, `int`, `long`, `float`, `double`, `decimal`, `Guid`,
`DateTime`, `DateTimeOffset`, `JsonElement` and `null`, and stores the same JSON for them.

**Any other value type fails loudly on such a host.** The write throws the serializer's
`NotSupportedException`, whose message names the type (`JsonTypeInfo metadata for type '<your type>' was not
provided by TypeInfoResolver of type ...`). The value is not converted to a string and not dropped. That
includes arrays, nested dictionaries, enums and your own classes: convert them to one of the listed types
(a `JsonElement` carries any JSON shape) or supply metadata where the store accepts it:

- the SQL Server snapshot store consults the resolver configured through `EventTypeInfoResolver` on the SQL
  Server event sourcing registration before its own;
- the SQL Server outbox store takes an `OutboxMetadataSerialization` at registration.

The PostgreSQL, Oracle, Redis and MongoDB snapshot stores, both inbox stores, and the Oracle and PostgreSQL
outbox stores do not accept a resolver; on a host without reflection they are limited to the listed types.

**Redis and MongoDB snapshot metadata now reads back as primitives, on every host.** Those two stores
returned every value as a `JsonElement`. They now return what the relational stores return: a `string`, an
`int`, `long` or `double` for a number, a `bool`, and a `JsonElement` only for an object or array. Code that
cast a value read from either store to `JsonElement` must read the primitive instead. A `Guid`, `DateTime`,
`DateTimeOffset` or `decimal` you stored comes back as the `string` or `double` its JSON denotes, as before
on the relational stores. The stored bytes did not change, so existing snapshots read normally.

### Fixed — AWS KMS answered a request for key version 1 with a later version

`AwsKmsProvider.GetKeyVersionAsync(keyId, 1)` fell back to the key's current version whenever version 1 had
no alias of its own, which is the case for a key provisioned before per-version aliases existed. After that
key had been rotated, the caller received well-formed metadata for version 2 or later. The fallback now
answers only when the current key is itself version 1; otherwise the lookup returns `null`.

### Fixed — the Cosmos DB event-store change feed could skip events after a stop mid-page

`CosmosDbEventStoreChangeFeedSubscription` checkpointed a feed page's continuation token after handing over
only part of that page. A process that stopped before the rest was read resumed after the whole page, and
the events not yet handed over were never delivered, with nothing reporting it. The checkpoint now advances
only once the last event of a page has been handed over. Delivery is at-least-once with a duplicate window
of one page.

### Fixed — Azure Key Vault listed every key version on each encrypt

Every encrypted value wraps a data key, and the Azure Key Vault provider resolved the wrapping version by
listing all of the key's versions each time: one extra network listing per value, growing with the number
of rotations. A resolved version is now remembered for `MetadataCacheDuration`. A number that resolves to
nothing, or to more than one version, is never remembered.

### Changed — a relational projection table without its position column stops the host at start-up

The SQL Server, PostgreSQL, SQLite and Oracle projection stores bind `LastAppliedPosition` /
`last_applied_position` in every statement. A table created before that column existed made every
projection read and write fail with the provider's own error (`Invalid column name 'LastAppliedPosition'`,
PostgreSQL `42703`), which names the column and not the remedy. The host now checks each registered
projection table once at start-up and throws `InvalidOperationException` when the table exists without the
column. The message names the table, the column, its declaration and the create script to take it from —
the provider's `…ProjectionSchema` type and, for SQL Server and PostgreSQL, the packaged
`scripts/005_CreateProjectionSchema.sql`. Only that definite answer stops the host. A table that does not
exist yet, or a check that could not be made (the database was unreachable, the login may not read the
catalog), lets the host start and is logged as one error per table naming the table, the cause and the
same script. A host that used to start against such a table and fail later
now fails immediately: add the column as the script declares it and backfill, or rebuild the projection.

### Fixed — three projection-store registrations hid a trimming requirement from Native AOT consumers

`AddCosmosDbProjectionStore<TProjection>`, `CosmosDbProjectionRegistrar.Add<TProjection>`,
`AddDynamoDbProjectionStore<TProjection>` and `UseElasticSearchTenantProjectionStore<TProjection>` register a
store that needs the projection type's public properties (and constructors or interfaces) preserved, but
did not declare that on their own type parameter and silenced the warning internally. A trimmed or Native
AOT publish was therefore clean while the store could find the members it reads removed. The type parameter
now carries the requirement. Calling these with a concrete type needs no change; a generic wrapper of your
own that forwards its type parameter will now get the trim analyzer warning it should always have had, and
should carry the same `[DynamicallyAccessedMembers]` annotation.

### Fixed — Firestore change capture over a collection group could permanently skip a document

With `UseCollectionGroup`, two documents that share an id under different parents and were written in one
commit tied in the checkpoint order, and once the first was confirmed the second was never delivered. The
order now uses the full document path for a collection group, and a collection-group change reports that
path in `DocumentId`. A plain collection is unchanged. A collection-group position stored by an earlier
prerelease is not migrated: delete that processor's stored position so it starts again.

### Fixed — a security event query returned other audit records as security events

The security event store registered by `AddSqlSecurityEventStore` reads from the shared audit store. A query
with no event type asked that store for every record in range, and a record written by any other audit
writer came back as a fabricated security event: low severity, `AuthenticationSuccess`, an empty identifier.
The query now returns only records the security event store wrote.

### Changed — a Cosmos DB change-feed checkpoint is advanced by compare-and-set (breaking)

`IChangeFeedCheckpointStore.SaveAsync` wrote the continuation token unconditionally. Two instances of one
change-feed subscription, or one that paused and resumed, could replace a newer token with an older one;
after the next restart every change between the two was delivered again. `SaveAsync` is removed and
replaced by `AdvanceAsync(subscriptionId, expectedContinuationToken, newContinuationToken,
cancellationToken)`, which persists the token only while the store still holds the expected one (`null`
meaning no checkpoint yet) and returns `CheckpointAdvanceOutcome.Advanced` or `Superseded`. A superseded
advance writes nothing. The Cosmos DB store enforces this with a create for the first checkpoint and an
ETag-conditional replace afterwards; the stored document's shape is unchanged.

The Cosmos DB data, outbox and event-store change-feed subscriptions pass the token they last loaded or
advanced to. When an advance is superseded they log an error, stop, and `ReadChangesAsync` throws the new
`ChangeFeedCheckpointSupersededException` (an `InvalidOperationException`, in `Excalibur.Data.CloudNative`)
instead of continuing to read as though they held the position.

**After upgrading, each Cosmos DB change-feed subscription starts once more from its configured start
position.** The checkpoint key now identifies the reader by database id and container id, and for the
generic data subscription also by document type, so a checkpoint stored by an earlier prerelease is not
found and is not migrated. Changes from the start position onward are delivered again; handlers must be
idempotent. Two subscriptions with the same database, container and document type are one reader, and
the second to checkpoint stops with the exception above, including on the default in-memory store.

If you implement `IChangeFeedCheckpointStore`, replace `SaveAsync` with `AdvanceAsync`, make the
comparison and the write one atomic step in your backing store, return from `LoadAsync` exactly the token
that was last accepted, and reject an empty expected token. No conformance kit ships for this contract,
so test the concurrent case yourself.

### Fixed — a SQL Server change-capture poll cancelled mid-query reported a database fault

Cancelling a poll while one of its queries was running on the server surfaced SqlClient's provider fault
("Operation cancelled by user") instead of an `OperationCanceledException`, so a graceful shutdown was
retried as a database failure and counted toward the circuit breaker. An earlier fix translated the row
fetch only; the position and existence queries that run before it on every poll were not covered. Every
query the SQL Server change-capture repository runs under the caller's token now reports its own
cancellation as a cancellation.

### Changed — a key version number is an identity, not a count; Azure Key Vault keys name their operations (breaking)

`KeyMetadata.Version` is an identity and is now documented and tested as one. Within one key generation no
two versions of a key report the same number, a version's number never changes, and
`GetKeyVersionAsync(keyId, n)` returns the version that reports `n` and no other. Numbering is **not**
promised to start at 1, to advance by 1, or to be ordered: a backend that names versions opaquely cannot
honour that. Compare versions for equality only. The documentation on `KeyMetadata.Version`,
`EncryptedData.KeyVersion` and `IKeyManagementProvider` previously disagreed with each other on this and now
says the same thing.

`CreateKeyIfAbsentAsync` is now documented in two tiers. Every provider: calls that do not overlap never
produce a second version; calls that overlap while the key is absent may each create one, every returned
version keeps resolving, exactly one ends up `Active` and the others `DecryptOnly`. Providers with an atomic
create additionally hand every overlapping caller the same version and generation. The earlier text promised
the stronger tier of every provider.

**If you derive `KeyManagementProviderConformanceTestKit`, this is breaking.** The concurrent-provisioning arm
`CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther` now asserts the tier your suite
declares through the new `ProvisionsAtomically`, which defaults to `true`: one version and one generation
across all racing callers. It previously passed a provider that handed out two different usable versions. A
suite over a backend with no conditional create overrides it to `false` and is held to the other tier, and is
failed if its provider never actually produces two versions. Override the new `OpenSecondInstance` so status
is read through an instance that has cached nothing. The arms no longer ask for
versions 1, 2 and 999; they use the numbers your provider reported. The only arm that still asserts literal
numbers is `RotateKeyAsync_NewKey_ShouldCreateVersion1`, which counts the versions each operation produced.
It runs when the new `NumbersVersionsDenselyFromOne` is `true`, the default. A provider over a backend with
opaque version identifiers overrides it to `false`; that arm is then recorded as skipped, and your suite
should say what else shows that a rotation produces one version. Two arms are new and your suite must wire
them, or the wiring check fails: `RotateKeyAsync_NewKey_ShouldCreateAnActiveVersionThatResolves` and
`CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldAllResolve`. `EncryptionProviderConformanceTestKit` uses
reported numbers in the same way.

`DeleteKeyAsync_ExistingKey_ShouldScheduleForDestruction` now accepts both conformant shapes of a scheduled
destruction: the key is still returned with status `PendingDestruction`, or the key is no longer returned by
`GetKeyAsync` **and** `IKeyDestructionStatusProvider` reports it not destroyed. A provider that returns
nothing and cannot report "not destroyed" still fails.

In `Excalibur.Compliance.Azure`:

- **Client options.** `AzureKeyVaultOptions.KeyClientOptions` and
  `AzureKeyVaultOptions.CryptographyClientOptions` are passed to the Azure SDK clients the provider builds.
  The provider always builds its cryptography clients itself, so until now there was no way to give them a
  transport, proxy, retry policy or challenge-verification setting. Both default to `null`, which keeps the
  SDK defaults.
- **Version numbers come from the vault's version identifier (breaking for stored numbers).** The number
  the provider reports for a key version is now the low 31 bits of the SHA-256 of the version identifier Key
  Vault assigned. Nothing is recorded on the version to number it, so the number is the same from every
  process and two callers creating a key at once can no longer be given the same number for different
  versions. Two versions can still map to one number, rarely; a lookup by that number is then refused
  rather than answered about either, and the provider does not report a version it created into such a
  collision. **Numbers written by an earlier prerelease are not carried over.** An envelope that records the
  wrapping key version it was sealed under still decrypts, because that record is used first; a stored
  number on its own, including one passed as `EncryptionContext.KeyVersion`, no longer resolves.
- **Rotation is one request, and honours the expiry you pass.** `RotateKeyAsync` on an existing key now
  creates the new version with a single create request that carries its tags and permitted operations, in
  place of a rotate followed by an update. The key type and key size are carried from the current version.
  The `expiresAt` argument, previously ignored when rotating an existing key, is applied to the new version.
  A key that is not an RSA key is refused. A rotation policy set on the key in the vault is not read or
  changed by this provider.
- **Explicit key operations.** Every key version the provider creates or rotates is now given `wrapKey`,
  `unwrapKey`, `encrypt` and `decrypt`. Previously the request named none and the result was left to the
  vault. The provider itself only wraps and unwraps; the other two are included because a vault may require
  them before it will wrap or unwrap. Keys created by an earlier version keep whatever operations they have;
  nothing rewrites them.
- **A superseded version is reported decrypt-only.** After a rotation, `GetKeyVersionAsync` reported every
  earlier version as `Active`, the same as the current one. Only the current version is now `Active`; earlier
  versions report `DecryptOnly`, and `KeyRotationResult.PreviousKey` does too. This changes what is reported,
  not what the vault permits: the vault does not stop an earlier version encrypting.
- **Provisioning the same new key from several callers at once.** Key Vault has no conditional create, so
  callers that overlap while the key is absent each create a version. Every version stays readable; the
  vault's current one reports `Active` and the others `DecryptOnly`, and a data key wrapped under any of them
  still unwraps. Encrypt under what `GetKeyAsync` returns at the time, not under the metadata the provisioning
  call returned. Each of those versions carries its own key generation and an erasure records only the
  current one, so data sealed under another fails to decrypt with an error afterwards rather than reading as
  erased. **Provision each key once, at deployment or before the first write, rather than from several
  instances at start-up.**
- **Suspending a key suspends every version.** `SuspendKeyAsync` disabled only the current version, so a
  suspended key could still decrypt everything written before its last rotation. It now disables every
  enabled version. `ReactivateKeyAsync` re-enables exactly the versions suspension disabled; a version that
  was already disabled stays disabled. If disabling fails part-way the call throws rather than reporting
  success, and calling it again finishes the job. **A key suspended by an earlier version of this package has
  only its current version disabled: suspend it again to cover the rest.**
- **A suspended key can be read again.** `SuspendKeyAsync` disables the key in the vault, and a vault may then
  refuse to return it. `GetKeyAsync` and `GetKeyVersionAsync` treated that refusal as "no such key", so a
  suspended key read as absent and `ReactivateKeyAsync` reported it not found; `ListKeysAsync` left it out of
  the list; and decrypting under it reported the wrapping key version as no longer existing. Each of those
  now reports the key as `Suspended`. The extra request is made only after a read is refused, so a read of a
  key that does not exist makes one additional request.
- **Rotating a suspended key is refused.** `RotateKeyAsync` treated a suspended key it could not read as
  absent and created a new, enabled version over it. It now throws `InvalidOperationException`; reactivate
  the key first.

In `Excalibur.Compliance.Vault`: when several callers provisioned the same new key at once, a caller that
found the key between its creation and the recording of its generation was handed the key with no generation,
while the creator was handed one. `CreateKeyIfAbsentAsync` now re-reads such a key for up to a second until the
generation is recorded, so every caller is handed the same one.

Affected: every 10.x prerelease of `Excalibur.Compliance.Azure`, `Excalibur.Compliance.Vault` and
`Excalibur.Testing.Conformance`, stated inclusively.

### Fixed — a Firestore CDC checkpoint could be rewound to the beginning

`FirestoreCdcStateStore.SavePositionAsync` refused a backwards save only when both the stored and the incoming
position carried an update time. A position with none (the beginning of the collection) was written over a
real one. With two instances of one processor, one starting cold while the other had already confirmed a
position, the cold one could save the beginning and every document was delivered again. Nothing was lost;
handlers saw repeats. The beginning position is now refused once a real position is stored, and still
admitted when nothing is stored.

Affected: every 10.x prerelease of `Excalibur.Cdc.Firestore`, stated inclusively.

### Changed — a manual CDC batch on Firestore is refused instead of appearing to work (breaking)

`FirestoreCdcProcessor.ProcessBatchAsync` now throws `NotSupportedException` naming `StartAsync`. The call it
replaces reported a positive count on every invocation, never advanced the stored position, so the same
changes were handed to your handler again each time, and within one call passed over documents whose update
order and id order disagreed, all without an error. Firestore has no change log; a sound manual batch needs
every page read at one instant and a full collection scan per call, and this provider does not ship one.
Use the continuous path (`StartAsync`), which follows the collection through a real-time listener and
confirms each change after its handler returns.

Affected: every 10.x prerelease of `Excalibur.Cdc.Firestore`, stated inclusively. If you drove Firestore CDC
with `ProcessBatchAsync`, your handler received repeats and may have missed changes; nothing was confirmed.

### Changed — a master-key backup records the wrapping-key version it was sealed under (breaking)

`MasterKeyBackup` did not record which version of the wrapping key encrypted it, and
`InMemoryMasterKeyBackupService` restored every backup as if that version were 1. A backup taken after the
wrapping key had rotated failed to restore with "Failed to decrypt backup". `MasterKeyBackup` now has a
required `WrappingKeyVersion`, plus `WrappingKeyGeneration` and `WrappedDataKey` for providers that report a
generation or wrap a data key, and restore uses them. Code that constructs a `MasterKeyBackup` must set
`WrappingKeyVersion`; a backup serialized before this change does not carry it and must be taken again.

The in-memory escrow service's receipt (`EscrowReceipt.MasterKeyVersion`) also reported 1 regardless of the
version used; it now reports the version the escrow was sealed under, as the SQL Server service already did.

### Fixed — a security event query read the whole matching set to return a limited result

`ISecurityEventStore.QueryEventsAsync` on the audit-store bridge (`AddSqlSecurityEventStore`) read every page
of the audit store into memory and only then applied `MaxResults`. Asking for fifty events over a wide date
range materialised every matching event, and on a large store could end the process with an out-of-memory.
It now filters each page as it arrives and stops once it holds `MaxResults`. The events returned are the
same ones as before; only the reading stops earlier. A non-positive `MaxResults` returns nothing without
reading.

### Changed — event-stream migration now does what it reports, and its API changed (breaking)

`IMigrationRunner` and `IEventBatchMigrator` in `Excalibur.EventSourcing` copy one event stream into another.
Before this change they did not do so reliably, and reported success when they had not:

- The runner never had a plan to run, so `RunAsync` always returned an empty result, and `ValidateAsync`
  always returned `true`.
- The migrator used the stream name as both the aggregate identifier and the aggregate type, so the stream
  of an ordinary aggregate could not be addressed.
- Every batch was appended as if the target did not exist yet. The first batch was written, each later one
  was refused, and the result still counted all of them.
- A refused or unconfirmed append did not stop the copy and was still counted.
- The source event identifier was reused. Stores that keep event identifiers unique across streams refuse
  such an append, so copying within one store wrote nothing.
- An event whose payload had been erased or archived was written to the target as an empty live event.
- `MaxEvents` cut the copy short and the result looked complete.

Affected: every prerelease of `Excalibur.EventSourcing` that contains the `Excalibur.EventSourcing.Migration`
namespace, stated inclusively. **If you ran a migration with one of them, do not trust its result: compare
the target stream with the source.** A target written that way holds the source's event identifiers, or only
the first batch, and the new migrator will refuse to continue into it; migrate into a new target instead.

What it does now:

- You supply the plans: `MigrationRunnerOptions.Plans`. A plan is
  `MigrationPlan(AggregateType, SourceAggregateId, TargetAggregateId, TargetAggregateType, EventFilter, TransformFunc)`.
- The target stream is the only checkpoint. Each run checks that every event already in the target is the
  one the plan produces at that position (identifier, type, payload bytes, metadata bytes), then appends the
  rest in batches, each conditional on the version the previous one produced. A target holding anything else
  fails the plan before any write. Running the same plan again completes an interrupted copy.
- The first append that is not confirmed stops the plan. Each plan reports `Completed`, `Truncated`,
  `Failed`, `Unknown` or `NotRun`, and a count that never exceeds what the store confirmed. `Unknown` means
  the last batch may or may not be in the target; the count is then a lower bound and the next run finds out.
- A source event with no payload fails the plan before anything is written. Exclude it with `EventFilter`
  if leaving it out is what you intend.
- Each copied event gets a new identifier, derived from the source event and the two streams, so it is the
  same on every run.
- Each plan result carries `EventsRemaining`: what a real run would append for a dry run, what is left for a
  truncated one, zero when complete. A plan that only reached `MaxEvents` does not stop the plans after it;
  only `Failed` and `Unknown` do, unless `ContinueOnError` is set.
- The runner refuses a run with no plan, two plans with the same target stream, and a target stream that is
  the source of a plan in the same run.

What you have to change:

| Before | Now |
|---|---|
| `new MigrationPlan(SourceStream, TargetStream, ...)` | `new MigrationPlan(AggregateType, SourceAggregateId, TargetAggregateId, ...)` |
| `IEventBatchMigrator.MigrateAsync(plan, cancellationToken)` returning `EventMigrationResult` | `MigrateAsync(plan, options, cancellationToken)` returning `MigrationPlanResult` |
| `IEventBatchMigrator.CreatePlanAsync`, `MigrationOptions.SourceStreamPattern`, `MigrationOptions.TargetStreamPrefix` | Removed. Add plans to `MigrationRunnerOptions.Plans`. |
| `IMigrationRunner.ValidateAsync` | Removed. Run with `DryRun` set. |
| `MigrationRunnerOptions.MigrationAssembly` | Removed. It was never read. |
| `MigrationOptions.ContinueOnError` | Removed. A plan always stops at its first unconfirmed append; `MigrationRunnerOptions.ContinueOnError` decides whether the remaining plans start. |
| `EventMigrationResult.EventsMigrated`, `StreamsMigrated`, `Errors` | `EventMigrationResult.Plans` (one `MigrationPlanResult` each), with `EventsAppended`, `EventsAlreadyInTarget` and `EventsSkipped` as sums. |
| `new EventBatchMigrator(store, options, logger)` | `new EventBatchMigrator(store, logger)` |
| `IOptions<MigrationOptions>` from the container | No longer registered. Pass a `MigrationOptions` to `MigrateAsync`. |

`MigrationRunnerOptions.MaxEvents` is new and binds from configuration with the other scalar settings.

What you must do when you migrate a stream: stop writers to the source for the duration (later events are
copied by a later run of the same plan); expect global-stream projections and subscribers to see the copied
events as new; keep `BatchSize` within your provider's atomic append limit; treat the copy as a separate
stream for erasure; and allow for both streams being read whole into memory. This behaviour is verified
against the in-memory event store, and by one copy-crash-resume run against SQL Server; no other provider. See
[Migrating an event stream](docs-site/docs/event-sourcing/event-store.md#migrating-an-event-stream).

### Fixed — the DynamoDB outbox push subscription stopped after the stream's first shard rollover

`DynamoDbOutboxStreamsSubscription` read the stream's shards once and ended its feed when they had all
closed or their iterators expired. DynamoDB closes a shard and opens successors as a matter of course
(at least every few hours), so the consumer's `await foreach` completed normally, with no exception and
no log, and new outbox messages were no longer pushed. The subscription now re-reads the shard set on
every poll, reads successor shards from their start, replaces an expired iterator at the last record
read, and throws if the stream has been disabled.

Affected: every 10.x prerelease of `Excalibur.Outbox.DynamoDb`, stated inclusively. Messages were not
lost: they stayed in the table. If you rely on the push subscription alone, without the polling claim,
messages staged after the first rollover were not sent until something else read them.

### Changed — an erasure that relies on a single-process retention view now says so

Retention declarations are compared against a deployment-wide record so that one instance cannot destroy data
another instance declares retained. With no record registered the comparison is skipped, which is correct only
while a single process performs erasures. Nothing reported it when that stopped being true. Now, when a
retention is declared, no `IErasureRetentionDeclarationLedger` is registered, and the erasure store is not the
in-memory one, each erasure that proceeds logs a warning. The SQL Server and PostgreSQL erasure stores register
the record and are unaffected; this concerns an erasure store you implemented yourself, or an `ErasureService`
you construct by hand. Behaviour is otherwise unchanged: the erasure still proceeds.

### Fixed — the workflow conformance kit refuses a store that cannot be replayed, by name

`WorkflowConformanceTestKit` certifies an event store as a workflow journal. A store that does not offer
`IEventStoreStreamReader` cannot run a workflow at all, and the kit let each scenario start anyway: the engine
then threw `NotSupportedException` from inside it, so an arm named for exactly-once read as a failed exactly-once
assertion that had never run. The kit now refuses such a store before any scenario runs, with a message naming
the store and the capability.

### Fixed — a second Firestore outbox claimant got nothing while another held the oldest batch

`ClaimPendingAsync` on the Firestore outbox store read one batch of candidates, oldest first. The lease is not
part of that query, so while another claimant held leases on the oldest batch of a partition, a second
claimant's claim returned nothing although unleased messages sat behind them. Delivery was not lost, only
limited to one draining claimant per batch. The claim now pages past leased messages.

### Fixed — the DynamoDB outbox stopped sending once a batch of published messages was the oldest in a partition

`GetPendingAsync` and `ClaimPendingAsync` on the DynamoDB outbox store queried their index with a limit equal to
the batch size. DynamoDB applies that limit to the entries it reads, before the published filter, and the
claim discarded the continuation. Published messages are retained (seven days by default), so as soon as one
batch worth of them was the oldest in a partition, every read examined only those and returned nothing. New
messages in that partition were never sent, with no error.

Both reads now page, and publishing a message removes it from the index, so a read costs in proportion to what
is pending. The cleanup query pages too; it could previously delete nothing while expired messages existed.

Upgrading: no schema change. Messages published before the upgrade stay in the index until their TTL removes
them, and reads page past them at a higher read cost until then. With the TTL disabled, remove `createdAt`
from the published items once. A published item now carries `createdOn` in place of `createdAt`.

Affected: every 10.x prerelease of `Excalibur.Outbox.DynamoDb`; stated inclusively, not narrowed per version.
If your DynamoDB outbox partitions have ever held a full batch of published messages, messages staged after
that point may be unsent; they are still in the table and are sent after upgrading.

### Changed (breaking) — loading an erased aggregate throws `ErasedStreamException`

`IEventSourcedRepository.GetByIdAsync` used to return a fresh, empty aggregate (version 0, no history) for a
stream that exists and has been erased. A caller that only null-checked read that as a live aggregate: a query
returned fabricated empty state, and a command handler ran its decision against it before the save was refused
with a concurrency error that named the wrong cause. The load now throws the new `ErasedStreamException`.

- `null` now means exactly one thing: no stream exists for the identifier.
- The exception carries no identifier. Do not retry, and do not log your identifier beside it.
- `ExistsAsync` can still be `true` for an erased aggregate.
- `IAggregateBulkOperations.LoadManyAsync` omits an erased identifier, as it omits a missing one.
- `SnapshotCreationJob` skips an erased aggregate and logs nothing about it. It used to write a snapshot of the
  empty aggregate on every run.
- After `ErasedStreamRepublicationException`, discard the in-memory aggregate; a reload is refused too. The
  erasure page's example and that exception's message said to reload, and are corrected.

If your code relied on receiving the empty aggregate for an erased stream, catch `ErasedStreamException`.

### Fixed — two arms of the fencing-token conformance kit could not report that they did not run

`FencingTokenProviderConformanceTestKit` has two arms that run only when the deriving suite declares a capability:
the unadvanced-mark arm (`StoreCanHoldAnUnadvancedMark`) and the concurrent-establish arm
(`ProviderMintsItsOwnTokens`). When the capability was not declared, each returned after asserting its own
branch condition, which cannot fail, so a suite that never declared the capability reported the arm as passed.
Both now report through the kit's skip channel like every other gated arm.

If you derive this kit: a run that was green may now record two skips, and if you override `OnArmSkipped` to
throw or to call your runner's skip, those two arms now surface. Coverage is unchanged. If your store can hold a
mark-bearing artifact that was never advanced, declare `StoreCanHoldAnUnadvancedMark` and override
`CreateUnadvancedMarkAsync`; that arm is the one that catches an unadvanced mark being read as a real mark of zero.

### Security — a message marked sensitive could be sent in plaintext by an exclusion or a context flag

A message that implements `ISensitiveMessage` is documented as always encrypted in flight. In the pipeline
middleware two opt-outs were consulted before that marker, so either one sent such a message with its body in
plaintext, with nothing logged and nothing a receiver could tell apart from a deliberate exclusion:

- an entry in `EncryptionOptions.ExcludedMessageTypes`. Entries matched on the type's simple name, so excluding an
  ordinary type also excluded every other type of the same name in any namespace, a sensitive one included;
- the per-message context item `DisableEncryption`.

Both now switch off default encryption only; the marker is tested first and cannot be overridden. A direct send
through a transport sender already behaved this way, and the two paths now share one decision. Exclusions also
accept a type's full name, which matches exactly one type; prefer it.

Are you affected? Only if a type listed in `ExcludedMessageTypes` shares its simple name with a type that
implements `ISensitiveMessage`, or your code sets the `DisableEncryption` context item for a sensitive message.
If so, those messages were sent unencrypted by every 10.x prerelease of `Excalibur.Security`; stated inclusively,
not narrowed per version. After upgrading they are encrypted, so a receiver must be able to decrypt them.

### Changed (breaking) — on Cosmos DB and MongoDB, `ProcessBatchAsync` no longer saves the CDC position itself

`ICdcStreamProcessor` says a batch advances no durable position and the host confirms after making its own work
durable. The Cosmos DB and MongoDB processors saved the position inside `ProcessBatchAsync` anyway, so a host that
followed the documented sequence and died between the batch returning and its own commit resumed past changes it
never committed, with nothing reported. Both now save nothing on that path:

- **You must confirm.** After `ProcessBatchAsync`, commit your own work, then call `GetCurrentPositionAsync` and
  `ConfirmPositionAsync`. A host that relied on the old behaviour and never confirms now reads the same changes
  on every call. The continuous path (`StartAsync`) is unchanged and still confirms for you.
- **Cosmos DB:** `GetCurrentPositionAsync` now returns the position the last batch reached. It used to return the
  stored position, which made the documented confirm a no-op.
- **Both:** each batch starts from the stored position, so a batch you did not confirm is delivered again.
- **MongoDB, one exception:** an invalidation met before any change was handed to your handler is still saved by
  the batch, because nothing of yours is skipped and the stream could not be reopened past it otherwise.

The CDC page previously said MongoDB needs no confirm; that was wrong and is corrected.

On Firestore a manual batch is refused in this release (see the entry on `FirestoreCdcProcessor.ProcessBatchAsync`);
use `StartAsync` there. Known and not fixed: on DynamoDB, within one process, an unconfirmed batch is not re-read
by the next call.

Affected by the silent loss: every 10.x prerelease of `Excalibur.Cdc.CosmosDb` and `Excalibur.Cdc.MongoDB`;
stated inclusively, not narrowed per version.

### Fixed — a cache policy of "do not cache null" turned caching off for the whole message

The caching middleware asked the result cache policy about a `null` result before the handler ran, and read a
refusal as "never use the cache for this message". A policy such as `(message, result) => result is not null`
therefore disabled caching silently: every request reached the handler and the hit rate was 0%. This affected a
global policy on `ICacheable<T>` messages, and a per-message `IResultCachePolicy<TMessage>` on both `ICacheable<T>`
and `[CacheResult]` messages. The policy is now asked only with the result the handler produced.

Behaviour to be aware of: the cache is now always consulted for a cacheable message, including one whose policy
refuses every result. A policy was never a way to skip the lookup; a refused result is simply not stored.

Also fixed: a per-message policy class that also implemented `IResultCachePolicy` failed every dispatch of its
message with `AmbiguousMatchException` (outside trimmed and Native AOT builds, which were unaffected).

### Fixed — a leader-election candidate dropped out for good after one failed release

On the Redis, PostgreSQL, SQL Server, Consul and Kubernetes electors, a release or cleanup call that failed
while the election was running (a timeout is enough) ended that candidate's participation for the life of the
process: `IsLeader` stayed false and a later `StartAsync` threw. The release runs on every attempt that loses
the race, so every follower was exposed on every retry interval, and one shared blip could remove all of them.
A failed release while running is now logged and the candidate attempts again at its next retry interval. A
release that fails during a stop is still reported by `StopAsync` and `DisposeAsync`. MongoDB already behaved
this way.

Affected: every 10.x prerelease of those five packages; stated inclusively, not narrowed per version.

### Fixed — a health-based leader that reported unhealthy once never competed again

On the SQL Server and PostgreSQL health-based electors, a leader that called `UpdateHealthAsync(false)` stepped
down (with `StepDownWhenUnhealthy`, the default) and was then out for the life of the process: reporting healthy
did nothing, and `StartAsync` returned successfully without starting anything. If one dependency made every
candidate report unhealthy once, the resource had no leader until the processes were restarted, with no error
anywhere. The step-down now suspends the candidate, and its next healthy report makes it compete again. A
candidate the host stopped is not restarted by a health report.

Affected: every 10.x prerelease of `Excalibur.LeaderElection.SqlServer` and `Excalibur.LeaderElection.Postgres`
that includes the health-based elector; this is stated inclusively and was not narrowed per version.

### Known limitation — integration events from an event-sourced aggregate need a SQL Server or in-memory outbox store

Saving an aggregate that raised an integration event stages it through a capability (`IOutboxPreparer`) that
only the SQL Server and in-memory outbox stores offer, and only when generated `OutboxMetadataSerialization` is
registered. Over a store that does not offer it the save throws `InvalidOperationException` before anything is
appended, including under the default staging strategy; beside a Cosmos DB, DynamoDB or Firestore outbox, which
gives the repository no store at all, the save throws for the same reason unless the repository states
`OutboxStagingStrategy.Deferred`. Nothing is saved and nothing is lost. Earlier 10.x prereleases staged through
every store.

Changed in this release: a host whose repository would stage through a store that cannot do this, under an
explicit strategy or the default one, is refused at start-up instead of at the first save when at least one
integration event type is registered. Both refusals name the store, the missing capability and the alternatives
(`Transactional`, or `Deferred`).

### Fixed — a received CloudEvent's correlation and cause did not reach the handler

A message received as a CloudEvent, through the inbound pump or a serverless trigger, was handed to its
handler with freshly generated correlation and causation identifiers; the `correlationid` and `causationid`
attributes the event carried were decoded and then not used. A correlation chain therefore ended at every
transport hop, with nothing in the handler to show it. Both are now taken from the event.

### Fixed — a CloudEvent arriving through a serverless trigger was dead-lettered

The Azure Functions adapter for Service Bus and the AWS Lambda adapter for SQS
(`ServiceBusInboundDispatcherExtensions.DispatchAsync`, `SqsInboundDispatcherExtensions.DispatchAsync`) handed
the trigger's message to the inbound dispatcher without decoding a CloudEvent, so a structured or binary
CloudEvent resolved no message type and was dead-lettered. Both adapters now decode it first, as the pull and
push receive paths do. `DecodeCloudEventsAsync` is public for a host that writes its own trigger adapter.

### Fixed — registering CloudEvents for Azure Service Bus or Google Pub/Sub had no effect on the message bus

`AddCloudEventsForServiceBus()` and `AddCloudEventsForPubSub()` registered an encoder that the message bus built
by `AddAzureServiceBusTransport` and `AddGooglePubSubTransport` never received. The keyed transport sender
already published the registered encoding; the message bus, which remote dispatch and the outbox publisher
use, kept publishing its default binary-mode envelope. Both paths now publish the encoder's CloudEvent, with
the configured source and the message's correlation and cause, in the configured content mode.

**This changes the wire format for a host that registers CloudEvents for either transport and publishes
through the message bus:** events that were binary-mode become structured-mode
(`application/cloudevents+json`, the whole event in the body) unless you set
`CloudEventOptions.DefaultMode = CloudEventMode.Binary`, and in binary mode they gain the correlation and
cause attributes. A host with no CloudEvents registration is unaffected.

### Changed (breaking) — a received message that nothing handles is dead-lettered at once

An event received through `AddTransportInboundPump` or the serverless inbound dispatcher that has no handler
registered in the receiving process used to be acknowledged: it was removed from the broker with no handler
run and no error, and with the inbox in the pipeline it was also recorded as processed. A received command
with no handler was retried up to `MaxDeliveryAttempts` first. Both are now dead-lettered on their first
delivery with the reason "no handler is registered", and neither is recorded as processed.

- `MessageDisposition` gains `Unhandled`, reported with a failed result for such an event.
- An endpoint that legitimately receives types it does not handle (a subscription to a shared topic) sets
  `TransportConsumerOptions.AcknowledgeUnhandledMessages`; such messages are acknowledged and logged as a
  warning.
- An event published in-process with no subscriber still succeeds.

### Changed — a message dispatched or received at an older version reaches the current version's handler

With `AddMessageUpcasting` registered, a versioned event or command is upcast to its latest registered version
at the point its handler is chosen, on every dispatch path. Before, only events read from the event store and
events published through the opt-in bus decorator were upcast, and a message received from a transport was
not upcast at all.

- In a host that registers upcasting, a version-1 message dispatched in-process is now handled by the latest
  version's handler even when a version-1 handler is also registered.
- The upcast happens after the inbox has identified the message, so deploying a new version does not change
  how a message already in flight is deduplicated. An upcaster that throws fails the delivery like a handler
  that throws.
- `AddUpcastingMessageBusDecorator` is no longer needed; leaving it registered changes nothing.

### Changed (breaking) — `RequireTransactionalExactlyOnce` is refused where it would not be delivered

A host that sets `RequireTransactionalExactlyOnce` now fails at start-up in three cases where it used to start
and run a weaker guarantee than it asked for:

- the inbox is not in the dispatch pipeline (add `AddDispatch(dispatch => dispatch.UseInbox())`);
- the inbox store offers `ITransactionalInboxStore` but not `IScopedTransactionalInboxStore`, the seam the
  inbox middleware commits through (every store shipped here offers both);
- a different inbox store is registered without a key than under the `"default"` key.

### Fixed — the inbox middleware could deduplicate in memory behind a host that registered a durable store

`AddInbox<TStore>()`, `AddExactlyOnceMessaging<TOutboxStore, TInboxStore>()` and the store registrations of some
providers registered the inbox store under the `"default"` key only, while the inbox middleware takes it
without a key. The middleware was then built without a store and deduplicated in process memory: after a
restart, a redelivered message ran its handler again, with every start-up check passing. Inbox delivery now
makes the two resolve to one store on every registration path.

### Removed (breaking) — inbox options that configured nothing

Nine options suggested they set how long the inbox remembers a processed message, and nothing read them.
Setting them had no effect, so removing them changes no behaviour:

- `ExactlyOnceOptions.DeduplicationTimeToLive` and the static `ExactlyOnceOptions.Validate`;
- `InboxOptions.DefaultMessageTimeToLive` in `Excalibur.Dispatch.Options.Delivery`;
- `InboxConfigurationOptions.MaxRetention`, `CleanupInterval`, `CleanupIntervalSeconds` and `RetentionDays`;
- the `InboxRetentionOptions` class in `Excalibur.Dispatch.Options.Configuration` (the class of that name in
  `Excalibur.Compliance.Retention` is unaffected);
- `FirestoreInboxOptions.DefaultTtlSeconds`;
- `ElasticsearchInboxOptions.RetentionDays`.

How long a processed message is remembered is a setting of each inbox store. **On SQL Server, PostgreSQL,
Oracle, Firestore and Elasticsearch nothing removes processed entries by default:** enable inbox retention or
the table grows without bound, and the retention you set is also your deduplication window.

### Fixed — delivery defaults overwrote configuration made before the registration call

On `AddOutbox<TStore>()`, `AddInbox<TStore>()` and the generic `AddExactlyOnceMessaging<,>()`, a
`Configure<OutboxDeliveryOptions>` or `Configure<InboxOptions>` placed before the call was overwritten by the
registration's defaults. Defaults are now applied first on every registration path.

### Fixed — a repository factory that ignores its key failed with an unrelated error

The event-sourced repository loads the stream named by the aggregate its factory builds. A factory that
ignores its argument (`AddRepository<Order>(_ => new Order())`) builds an aggregate with no identifier, and
`GetByIdAsync` and `ExistsAsync` then failed inside the event store with an `ArgumentException` naming a
parameter the caller never passed empty. The repository now refuses it with an `InvalidOperationException`
naming the aggregate type and the fix: `AddRepository<Order>(id => new Order(id))`. Three samples and four
documentation pages that showed the failing registration are corrected.

### Fixed — the Elasticsearch and OpenSearch projection stores applied a rebuild write into an unfenced destination

A rebuild write into a destination with no fence record is refused on every projection store. These two
stores applied it instead, so a resumed rebuild could write into a destination it never cleared.

### Fixed — SQL Server audit export and saga timeout delivery stopped after a serializable transaction used the connection

SQL Server keeps a connection's isolation level after a transaction ends and through the connection pool, and
refuses a `READPAST` hint under `SERIALIZABLE` or `SNAPSHOT`. The audit-export claim and both saga timeout
claims ran on a pooled connection without stating a level, so a host that ran such a transaction anywhere on
the same connection string made them throw until the connection was recycled. Each statement now states
`READ COMMITTED`.

### Fixed — a delete from the Cosmos DB all-versions change feed could arrive without its partition key

The all-versions-and-deletes processor read a change's partition key from its image and consulted the feed
metadata only when there was no image at all. A delete can carry an image that is present and has no key; it
now falls back to the metadata. **This processor delivers nothing unless the monitored container retains that
feed** (`ContainerProperties.ChangeFeedPolicy.FullFidelityRetention`, and continuous backup on the Azure
account): without them it starts and receives no changes, with no error.

### Fixed — registering CloudEvents for Azure Event Hubs had no effect on what was published

`AddCloudEventsForEventHubs()` (and the shared Azure CloudEvents registration) registered an encoder for
Event Hubs that the message bus built by `AddAzureEventHubsTransport` never received, so the bus kept
publishing its default binary-mode envelope whatever was registered. The registered bus now publishes the
encoder's CloudEvent, with the message's type, correlation and cause, in the configured content mode
(structured by default).

**This changes the wire format for a host that registers Azure CloudEvents and publishes to Event Hubs:**
events that were binary-mode (`cloudEvents_` properties, payload as the body) become structured-mode
(`application/cloudevents+json`, the whole event in the body) unless you set
`CloudEventOptions.DefaultMode = CloudEventMode.Binary`. A host with no CloudEvents registration is
unaffected.

### Documentation — Azure Event Hubs is publish-only

Azure Event Hubs is publish-only in this framework today: it produces conformant CloudEvents and has no
receive path. `AddAzureEventHubsTransport` registers no receiver and no subscriber, and an inbound pump
registered over an Event Hubs transport refuses to start. The transports guide listed Event Hubs among the
transports with a push subscriber, the package README listed a receiver role, consumer scaling guidance
and inbound decoding without excepting it, and two code examples on `AddAzureEventHubsTransport` called
`ConsumerGroup` and `MaxBatchSize` methods that do not exist. All now say the same thing.

### Changed (breaking) — every handler receives the message context as a parameter

`HandleAsync` on every dispatch handler interface gains an `IMessageContext context` parameter, immediately before
the cancellation token:

```csharp
// before
public ValueTask HandleAsync(CreateOrder action, CancellationToken cancellationToken)

// after
public ValueTask HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken)
```

This applies to `IActionHandler<TAction>`, `IActionHandler<TAction, TResult>`, `IEventHandler<TEvent>`,
`IDocumentHandler<TDocument>`, `IProgressDocumentHandler<TDocument>`, `IStreamingDocumentHandler<TDocument, TOutput>`,
`IStreamConsumerHandler<TDocument>`, `IStreamTransformHandler<TInput, TOutput>`, and to the interfaces and base classes built
on them (`ICommandHandler<TCommand>`, `ICommandHandler<TCommand, TResult>`, `IQueryHandler<TQuery, TResult>`,
`JobHandlerBase<TRequest>`). Add the parameter to each handler; a handler that does not need the context can
ignore it.

The context is the one the message is being dispatched with. It belongs to that dispatch: do not keep it beyond
the handler's awaited work. Sagas, projection handlers, change-data-capture handlers and pipeline behaviors are
not affected.

### Fixed — returning a message context twice handed one instance to two messages

A second `IMessageContextFactory.Return` of the same instance, before it had been handed out again, put it in
the pool twice with the default registration and with `MessageContextPoolAdapter`; the next two renters then
shared one context. A repeated return is now ignored. Returning a context while a dispatch is still running
on it remains the caller's responsibility and is documented on the member.

### Changed (breaking) — a message context that has been returned refuses access

Reading `Items` or `Features` on a message context after its dispatch finished, and before the instance is
reused, now throws `ObjectDisposedException`. It previously returned cleared collections. Code that kept a
context past the handler's awaited work was already reading another message once the instance was reused;
that case cannot be detected and is a documented obligation: do not keep a message context.

### Changed (breaking) — a second dispatch on a context that is in use is refused

`DispatchAsync(message, context, cancellationToken)` called from inside a handler with the context that
handler is being run with now throws `InvalidOperationException`. It previously ran, and silently left the
handler's context holding the inner message. Pass `context.CreateChildContext()` to dispatch a child of the
current message. Reusing a context you own for a new dispatch after the previous one has finished is
unchanged. The refusal is in force only on a host that registered `IMessageContextAccessor` (see the next
entry); on a default host one dispatch per context is the caller's obligation.

### Changed (breaking) — `IMessageContextAccessor` is opt-in

`AddDispatch()` no longer registers `IMessageContextAccessor`. Call `services.AddMessageContextAccessor()`
to register it, as `AddHttpContextAccessor()` does for `IHttpContextAccessor`. The dispatcher publishes the
ambient context only on a host that registered the accessor; `UseContextEnrichment()` and `UseAllFeatures()`
do not register it. Resolving the accessor on a host that has not registered it fails. A handler does not
need it: use the `context` parameter of `HandleAsync`.

On a host without the accessor a dispatch allocates 0 B. Measured in a Release build under the unit-test
host, with singleton handlers that complete synchronously, for a command and for a typed query, on a
caller's context and with no context passed; the same dispatches allocate 160 B (on a caller's context) or 184 B (no context passed) with the accessor
registered. Tenant and authorization middleware and scoped handlers add their own allocations and were not
measured.

### Changed (breaking) — a dispatch that names no context, made inside a handler, starts a new root on a default host

`DispatchAsync(message, cancellationToken)` called inside a handler was a child of the message being
handled. It is now a child only on a host that registered `IMessageContextAccessor`. On a default host it
starts a new root: no correlation, causation, tenant or user is carried over, and nothing fails. Dispatch a
follow-up message with `dispatcher.DispatchAsync(message, context.CreateChildContext(), cancellationToken)`
(`CreateChildContext` is in namespace `Excalibur.Dispatch.Features`), which is a child on every host.

Known gap: a service called by a handler that dispatches without a context on a default host starts a root
and nothing reports it. Pass the context down to that service.

### Changed (breaking) — `IOutboxWriter.WriteAsync` takes the message context

`IOutboxWriter.WriteAsync(message, destination, context, cancellationToken)` and
`WriteScheduledAsync(message, destination, scheduledAt, context, cancellationToken)` (on
`IScheduledOutboxWriter` and the `OutboxWriterExtensions` extension) take the `IMessageContext` of the
dispatch the write belongs to, immediately before the cancellation token. Inside a handler, pass the
`context` parameter of `HandleAsync`. The writer no longer reads an ambient context, so the outbox works on
a host that has not registered `IMessageContextAccessor`. A null context throws `ArgumentNullException`.

### Fixed — a streamed handler's follow-up message lost its parent after the first item

- On a host that registered `IMessageContextAccessor`, a `DispatchAsync(message, cancellationToken)` made by an `IStreamingDocumentHandler` or `IStreamTransformHandler` after it had yielded its first item started a new root: no correlation, causation, tenant or user from the message being handled, and no error. It is now a child, as it is before the first item. A handler that dispatches through its context (`context.CreateChildContext()`) was never affected, and neither was a default host.

### Changed (breaking) — outbox and inbox registrations that could not work now fail at start-up

- `AddOutbox<TStore>()` and `AddInbox<TStore>()` throw `ArgumentException` at registration when the store type has no public constructor. Before, the call succeeded and the container threw at first resolve ("A suitable constructor ... could not be located"). Four shipped outbox stores (in-memory, Oracle, Postgres, SQL Server) have no public constructor by design: register them with their provider's own method, for example `AddInMemoryOutboxStore()` or `AddExcalibur(x => x.AddOutbox(o => o.UseSqlServer(...)))`.
- `AddOutboxHostedService()` refuses host start when nothing it can drive is registered (no `IOutboxProcessor` and no `IOutboxPublisher`; or partitioned with no processor). Before, the host started and logged "No service for type IOutboxProcessor has been registered" on every poll while publishing nothing.
- The framework's default outbox processor refuses host start when no `IDeadLetterQueue` is registered. Before, the host started and the processor threw each time it was resolved. A processor you supply yourself is not affected.
- Added: a non-generic `AddExactlyOnceMessaging(Action<ExactlyOnceOptions>?)` that composes with outbox and inbox stores registered by their providers, and refuses at start when either is missing. The generic `AddExactlyOnceMessaging<TOutboxStore, TInboxStore>()` is unchanged and remains usable only with store types the container can construct.
- `UseObservability()` documentation no longer says it provides context tracking. Span enrichment from the message context is `UseContextObservability()`, which costs about 19 KB per dispatch on a host that opts in (Release, unit-test host, singleton synchronous handler; not yet profiled).

### Fixed — templates generated broker configuration that could not start

- Every template's RabbitMQ branch fell back to the broker's default `guest` credentials, which the transport refuses at start-up. The connection string is now a required setting (`RabbitMQ:ConnectionString`, or the environment variable the serverless template names), as the Azure Service Bus branch already was. The `excalibur-cqrs` template permits an unencrypted connection in the Development environment only, as `excalibur-outbox` does.
- Every template's Azure Service Bus branch (except `excalibur-outbox`, which already did) now sets the sender's default entity from `AzureServiceBus:EntityName`, defaulting to `orders`. Without it the transport refused to start even with a valid connection string.
- The `excalibur-cqrs` template's endpoint test supplies broker settings, so it passes as generated for Kafka, Azure Service Bus and Google Pub/Sub. With RabbitMQ selected the test needs a reachable broker, because the RabbitMQ transport opens its connection while the host starts (as `Aspire.RabbitMQ.Client` does); without one the test reports itself skipped and says why.
- Documentation and XML doc examples no longer show `guest:guest` in a RabbitMQ connection string, which the transport refuses.

### Added — the RabbitMQ transport retries its first broker connection

- The RabbitMQ transport opens its connection while the host starts and used to make one attempt, so an application started together with its broker failed and had to be restarted. The first connection is now retried when the broker cannot be reached: 5 retries by default, waiting 1 second and doubling (capped at 30 seconds), as `Aspire.RabbitMQ.Client` does. Configure it with `ConnectRetry(maxRetryCount, initialDelay)` on the transport builder, or the new named options `RabbitMQConnectRetryOptions` (`MaxRetryCount`, `Delay`); `0` restores the single attempt. **A host whose broker is down now takes about 31 seconds to fail start-up instead of failing at once.** A rejected login, a failed TLS handshake, the refused `guest` account and invalid configuration are not retried. `IRabbitMQConnectionBuilder` gains the `ConnectRetry` member.

### Fixed — a replacement Kafka, RabbitMQ or Event Hubs CloudEvent adapter was not used

- Registering your own `IKafkaCloudEventAdapter` or `IRabbitMqCloudEventAdapter` threw `InvalidCastException` the first time a message was encoded, and your own `IAzureEventHubsCloudEventAdapter` was ignored without an error. The transport now encodes through the implementation you registered.

### Fixed — a dispatch behaviour did not run when the host had middleware

- A behaviour registered with `AddDispatchBehavior<TMessage, TResponse, TBehavior>()` was skipped, with no error and no log entry, on every dispatch that travelled a middleware pipeline, for every handler lifetime, and for a scoped handler without a pipeline when no generated invoker existed. The handler ran and its response was returned as if the behaviour had passed. A behaviour now runs exactly once on every dispatch path. **If you registered a behaviour on a host that also registers middleware, it runs for the first time after this change**: a validation or authorization behaviour that was silently not applied will start refusing what it was written to refuse. Dispatch behaviours have not appeared in a published package, so no released version is affected.
- `ContextEnrichingExporter` (internal) is removed from `AddDispatchObservability()`. It enriched exported spans from whatever message context was ambient on the exporting thread, which is not the span's own dispatch and is none at all under a batching processor. Span enrichment from the message context comes from `UseContextObservability()`, which receives the context of the dispatch it runs in.

### Added — DISP009: a dispatch inside a handler should go through the handler's context

- New analyzer diagnostic `DISP009` (warning, enabled by default, shipped in the `Excalibur.Dispatch` package) reports a `DispatchAsync` call that names no context, written inside a `HandleAsync` method that has an `IMessageContext` parameter, including inside a lambda or local function and inside `IDispatchBehavior<TMessage, TResponse>.HandleAsync`. Its code fix inserts `context.CreateChildContext()` using the parameter's own name and adds `using Excalibur.Dispatch.Features;`. The check is lexical: it does not see a call made by a method the handler calls.

### Removed (breaking) — the decode members of the Kafka and RabbitMQ CloudEvent adapters, and an unread Pub/Sub option

The CloudEvent adapters now encode only. A received CloudEvent is decoded by the transport receiver each
transport registers, which is the one decoder for the wire format; the adapter members below were a second
one that the receive path never called and that disagreed with it about what counts as a CloudEvent.

- Removed `IKafkaCloudEventAdapter.FromKafkaAsync` and `IKafkaCloudEventAdapter.DetectModeAsync`.
  `FromKafkaAsync` never worked with the default extension prefix: it wrote attribute names containing a
  dash onto the decoded event, which the CloudEvents SDK rejects, so it threw `ArgumentException` for every
  consumed message.
- Removed `IRabbitMqCloudEventAdapter.IsValidCloudEventMessage` and `IRabbitMqCloudEventAdapter.TryDetectMode`.
- Removed `CloudEventTransportOptions.MaxDecompressedBytes` (Google Pub/Sub). The receive path never read it.
  Decompressed bodies are bounded by `GooglePubSubOptions.Subscriber.MaxPayloadBytes`, which applies to the
  message as received and again to its decompressed body. Remove assignments to the old property and set
  `Subscriber.MaxPayloadBytes` if the 10 MiB default does not suit you.

Both interfaces remain, as the encoder for their transport. To read CloudEvents, consume through the
transport's registered receiver or subscriber rather than decoding a raw client message yourself.

### Changed (breaking, wire) — a CloudEvent built from a message envelope carries the cause and the standard trace attribute

`CloudEventEnvelopeConverter` now writes the message's causation id (as `<prefix>causationid`, alongside
the existing correlation, tenant and user attributes) and reads it back, so a message that crosses a
transport as a CloudEvent arrives as a child of its cause instead of as a root. The trace context is now
written and read as `traceparent`, the unprefixed name the CloudEvents distributed-tracing extension
defines; it was previously written as `<prefix>traceid`, which no conformant consumer reads. Events
produced by an earlier version carry the old attribute and their trace context is not restored.

### Added — DISP008: a stored domain event must declare its message name

- New analyzer diagnostic `DISP008` (warning) reports a concrete `IDomainEvent` with no `[MessageName]` in a project that references event sourcing. The same condition already throws when the event is appended, and is checked at start-up by enumerating assembly types; a trimmed or Native AOT application cannot enumerate those completely, so the build-time diagnostic is the check that does not depend on what survives trimming. Projects that only dispatch events in process are not analyzed.

### Changed (breaking) — channel full-mode configuration

- Removed the ineffective `ChannelMessagePumpOptions.FullMode` property (getter and setter). Remove assignments to that property; where you create a bounded channel, select its actual `BoundedChannelOptions.FullMode` instead. The supplied-channel pump continues to use that channel directly. The separate public generic `MessagePump<T>` remains unbounded; this change does not add a bounded-buffer policy to it.

### Breaking: recurring scheduling uses the active scheduler contracts

- Removed the unwired `RecurringCronJob` model and its 50 public API entries. Its retry/statistics/window setters never controlled a shipped scheduler. Use `IDispatchScheduler.ScheduleRecurringAsync` with actual message metadata and the supported timezone/cron profile; existing recurring scheduling is retained.
- Durable occurrence admissions, failure/quarantine inspection and token-conditional recovery remain on the selected schedule store. `SchedulerOptions.MaxAdmissionAttemptsPerOccurrence` defaults to 5 and counts admissions, not three failed-handler retries or per-job statistics. There is no automatic alias from the removed model's `MaxRetryAttempts`. Keep application catalog labels and display statistics in application data. See [scheduler migration and recovery](docs-site/docs/core-concepts/configuration-advanced.md#recurring-job-model-migration).


### Changed (breaking) — one generated application JSON codec

- Added `SystemTextJsonSerializer.CreateWithMetadata(JsonSerializerOptions)` for a frozen owned JSON policy with an explicit consumer resolver and generated framework metadata fallbacks. `Create(JsonSerializerContext)` remains the advanced context-owned route; neither installs a reflection fallback, and custom resolver/converter compatibility remains the application's responsibility.
- Removed the parallel `AotJsonSerializer` and `CompositeAotJsonSerializer` engines and `AddAotJsonSerialization`, `AddCloudEventsAotSerialization`, `AddCompositeAotSerialization`, and `AddCoreAotSerialization` helpers (30 public API entries). Use the existing codec's buffer/span/runtime operations and `SerializeToBytes` convenience. This is an intentional pre-RC API migration, not a compatibility alias layer.
- Configure the actual registry/current serializer through `WithSerialization(...Register(...).UseCurrent(...))` or `AddPluggableSerializer(..., setAsCurrent: true)`. These feed `IPayloadSerializer` with its existing ID-byte framing; they do not imply a direct `ISerializer` DI registration. Duplicate serializer IDs remain an actionable refusal, not last-wins policy replacement.
- Error handling now follows the existing codec's `SerializationException` contract, including original inner failures where present. Standard CloudEvents envelope/payload encoding remains `AddCloudEvents(resolver)` and its formatter; generic CLR SDK-object JSON and root metadata availability are not a standard-wire or full-graph guarantee. See the [generated JSON migration and NativeAOT guide](docs-site/docs/advanced/native-aot.md#one-explicit-application-json-policy).

### Changed (breaking) — RabbitMQ connection options

- Removed `RabbitMqOptions.Connection` and the unused `RabbitMqConnectionOptions` type, including its constructor and `ConnectionString` accessors. Configure the actual connection through the RabbitMQ transport builder with `ConnectionString(...)`, or its host/port/credentials methods. `RabbitMqOptions` remains available for exchange, queue, dead-letter and consumption settings.
- Structural URI and host/port validation now checks the connection input used by the factory at registration and again at internal factory creation. Invalid structure and explicit default URI credentials can fail earlier. Existing TLS and host-parts credential checks remain on the used internal factory path; caller-supplied channel/factory paths do not eagerly validate or dial unused internal defaults.
- See the [RabbitMQ package connection guide](src/Dispatch/Excalibur.Dispatch.Transport.RabbitMQ/README.md#connection-options) and [transport configuration guide](docs-site/docs/transports/rabbitmq.md#broker-options) for migration.

### Changed (breaking) — unambiguous saga correlation identities

- Saga correlation hashes versioned UTF-8 byte-length frames, so literal separators cannot move the type/key boundary. Valid literal Unicode, case and embedded whitespace retain their meaning; malformed UTF-16 now throws `ArgumentException` instead of aliasing encoder replacement characters.
- Declarative `CorrelateBy` scopes keys by namespace/nested/generic type structure and assembly simple name, excluding assembly versions. Publishers can derive the same identity with `SagaCorrelation.ToSagaId<TSaga>(key)`. The explicit string-scope overload remains distinct. **Derived IDs change:** upgrade publishers/coordinators together; drain or explicitly re-key retained in-flight state rather than relying on an ambiguous legacy fallback.
- A conflicting authoritative unkeyed custom correlation-registry instance/type/factory now fails at registration instead of storing orphan declarations. Keyed registries and custom registries used without declarative `CorrelateBy` remain supported.


### Changed (breaking) — leader-election lifetime and ownership

- **Required interface member:** custom `ILeaderElection` implementations must provide the stable `Task NotificationsCompleted` getter. `StopAsync` leaves this terminal task pending; restarting requires successful resource cleanup and the required prior ownership-notification drain. Failed cleanup refuses restart. Permanent `DisposeAsync` seals admission and joins actual owned SDK/resource work; subscriber delivery has a separate completion task and fault channel. Await both outcomes outside the election's own callbacks before tearing down borrowed logging or instrumentation. Successful terminal completion means admitted synchronous handlers have settled; a fatal dispatch failure can prevent queued delivery. Handler failures are observable through the terminal fault channel. The task does not join `async void` continuations or consumer-started tasks. SQL Server/PostgreSQL health wrappers pass through the inner terminal task; the telemetry decorator exposes its own terminal task covering its forwarding/instrumentation lifetime.
- In-memory leadership uses a private acquisition reference; health cleanup compares the last owned publication reference. A stopped or failed attempt cannot release a newer same-display candidate's ownership or remove its health publication; failed reservations that were never published are cleaned up.
- Kubernetes ownership proofs capture the Lease UID, private acquisition nonce and resource-version CAS identity. Local authority expires independently at the monotonic `RenewInterval + GracePeriod` proof deadline, even while an SDK operation is still pending; a late response cannot revive a retired acquisition. Resource cleanup continues to join actual SDK completion and can remain pending beyond local demotion. Native takeover timestamps and Lease transition counters retain their own limitations; this does not establish arbitrary clock-skew safety or a global fence across Lease deletion/recreation. The Kubernetes package remains `IsAotCompatible=false` because of its vendor client.
- SQL Server and PostgreSQL health wrappers snapshot configuration and serialize first-use health-table initialization. That DDL and successful cache publication run outside the caller's ambient transaction, so rolling back business work does not leave a cached table that vanished. Ordinary health DML retains caller transaction participation; its commit is not guaranteed after an outer rollback. Disposal joins admitted health work and retains genuine cleanup failures.

### Fixed — configuration binding, CloudEvents and startup safety

- Jobs configuration uses generated binding at both public scheduling/health paths and CDC options registration. Nested database identifiers and tracked tables are validated with configuration paths; options reload preserves prior instances. The native sample includes `--jobs-binding-smoke` for these configuration paths.
- SQL Server CDC queries, checkpoint storage and built-in data-task requests use static ADO.NET execution while retaining request command metadata, parameterization, cancellation and ownership rules. `GetNextValidLsnAsync` now honors the configured repository timeout. The native sample's `--native-sql-paths-smoke` verifies real CDC capture/resume, checkpoint fencing and data-task failure/recovery against a guarded disposable SQL database. The sample publish has no unbaselined trim/AOT diagnostics; existing third-party baselines remain and this is not a blanket framework NativeAOT certification.
- SQL Server CDC database options support parameterless configuration binding, public setters and a three-identifier convenience constructor. Processors capture execution settings once, so later configuration changes apply to new processors. **API change:** the previous `init` accessors become setters; rebuild consumers against the new package. Capture mappings retain configured lookup behavior without rebuilding dictionaries per row.
- MQTT's named sender now uses the CloudEvents encoder for binary and structured messages. Routing, QoS, correlation and retained-message settings survive; Boolean/integer extension values use canonical formatting, trace context is emitted once, and case-distinct application properties remain distinct.
- PostgreSQL and SQL Server erasure startup verify the fingerprint table's enabled UPDATE/DELETE guard. SQL Server guard replacement is transactional. Initialization and fingerprint claims survive caller transaction rollback while ordinary business writes retain their transaction participation. The separate legal-hold/data-inventory fingerprint coverage gap remains open.
- Unkeyed Saga correlation registrations remain separate from a preceding keyed registry, preserving subsequent declarations.
- Leader-election telemetry detaches event handlers even when inner disposal fails. Generated candidate identities retain the complete GUID instead of losing randomness when the machine-name prefix is long; configured and environment identities retain precedence.
- Leader-election validation rejects zero or negative lease, renewal, retry and grace durations, and reports extreme timing sums as validation failures instead of overflowing. Configuration headroom remains distinct from provider-specific runtime ownership proofs, native lease expiry and fencing guarantees; the Kubernetes runtime now has an independent monotonic local proof deadline.
- The local release-gate runner inventories complete workflow steps by default. Explicit reviewed execution preserves prerequisites, source/artifact hashes, receipts, shell semantics and owned-child cleanup. An inventory or partial selection does not certify hosted CI.
- Native publish validation uses a separate project-local restore lock context, preserving the normal RID-neutral dependency locks and subsequent locked CI restores without changing package versions.

### Fixed — a dead-letter replay now claims the entry before running the handler, so two redrives cannot both deliver

The SQL Server dead-letter provider marked an entry replayed **after** invoking the replay handler, with a
statement that matched the entry id alone and whose row count was discarded, and the read that fetched the
entry applied no replayed-or-not predicate. So the flag recorded that a replay had happened rather than
reserving the right to perform one, and three consequences followed, none of which required a fault:

- Two concurrent replays of the same entry both read it, both ran the handler, and **both delivered** — the
  message was executed twice and the second write simply rewrote a flag that was already set, so nothing
  recorded that it had happened.
- Because the read carried no predicate, an entry that had already been replayed could be replayed again.
  The batch surface takes its filter from the caller, so a batch replay whose filter did not exclude
  already-replayed entries **re-delivered every entry that had ever been replayed**.
- A crash between the handler and the write left the entry replayable for ever.

The entry is now claimed first, by a conditional update whose row count is the decision, and winning that
claim is what authorises the handler to run. Of several concurrent callers exactly one replays.

A handler that throws still propagates, and **the claim is released**, so a replay that fails because
something downstream was briefly unavailable does not consume the entry — it stays selectable as pending
and can be replayed again.

**Known gap, stated plainly rather than described as a safe trade.** If the process stops between claiming
an entry and delivering it, or if releasing the claim after a failed handler does not itself succeed, the
entry is left marked replayed without having been delivered — and **that state cannot be told apart from a
replay that succeeded**, because the entry carries the same flag and the same timestamp either way. What
makes this the better behaviour is not that it is visible, because it is not; it is that it is **bounded**.
Previously a crash left the entry permanently actionable, so every subsequent batch replay re-delivered it
— one duplicate per sweep, indefinitely. Now at most one replay is lost and the state settles. A replay
that reports an error should be confirmed against your own handler's effects rather than against the
entry's state. Making the state itself self-describing needs a third value the column cannot currently
hold, and that is a separate change.

**What changes for you.** `ReplayAsync` and the estate-wide replay keep their signatures, so nothing stops
compiling. What widened is the meaning of `false`: it previously documented "no such entry", and it now
also covers "already replayed" and "another caller claimed it first" — read it as **not replayed by this
call** rather than as not found. If you drive batch replays, a filter that excludes already-replayed
entries is no longer the only thing standing between you and re-delivery, but it is still the right filter
to pass. Handlers must remain idempotent: that obligation is unchanged.

### Fixed — a dead-letter entry reports the attempt count it was given instead of always reporting one

The SQL Server dead-letter provider wrote an original-attempt count of `1` into every entry it stored,
while the outbox and inbox processors were passing the real count to it. The column was willing to hold the
truth and the insert overrode it with a constant.

The count is part of the public entry, is shown by the operations dashboard, and is a filter axis. So the
effect was not one misreported field: a query for entries with **at least two** attempts matched nothing on
any deployment, and a query for at least one matched everything. Both answers were well formed and read as
measurements, with no error and nothing to distinguish an empty result from "there are none" — so an
operator triaging which messages had failed repeatedly was given a confident wrong answer produced by our
own bookkeeping.

An entry now records the count its caller observed. When no usable count is supplied the entry records
zero, which is the column's own default and reads as *not stated*, rather than one, which asserts that an
attempt happened. One ambiguity remains and is worth knowing: because the column cannot hold "unknown",
zero does not distinguish a count that was never supplied from a message dead-lettered before its first
charged attempt, which the first-encounter decode path legitimately produces.

**What changes for you.** Attempt-count filters start selecting. If you built a view, alert or report on
the previous behaviour — most likely by filtering for at least one attempt and getting everything, or by
treating the displayed count as uninformative — it now reflects reality, and entries written before this
change keep the value they were stored with.

### Security (breaking) — an erasure's key owner comes from the host, and a request naming a different tenant is refused

The three erasure stores persisted an owner term taken from the incoming request, and nothing compared it
to the tenant the write path had encrypted under. A request naming any other tenant was accepted and became
the owner the destruction derived its key handle from, so the erasure destroyed a handle that was never
minted: the key provider reported nothing to delete, that was treated as an idempotent no-op, no error was
recorded, and the request reached `Completed` with a signed certificate over personal data that still
decrypts. Nothing threw and nothing was logged. On a single-tenant host the request's tenant did not even
have to be hostile — it only had to differ from the identity the deployment resolves.

The owner is now resolved from the host. Under multi-tenancy that is the resolved ambient scope; otherwise
it is the ambient tenant context's own resolved identity, which is the term the field encryptor uses. A
request that leaves its tenant unset accepts the resolved owner, and **a request naming a different tenant
is rejected with a validation error** rather than silently corrected — substituting the right term without
a word would discard what the caller asked for and tell them nothing. Resolution lives in one place shared
by all three stores instead of being computed inline in each.

**What changes for you.** Filing an erasure request whose `TenantId` differs from the tenant your host
resolves now throws instead of completing. If you file requests with an explicit tenant on a single-tenant
host, leave it unset or set it to the resolved identity. Multi-tenant hosts that establish tenant scope and
file each erasure for the tenant whose data it erases are unaffected, and any request that previously
carried a tenant matching the ambient one keeps working unchanged.

### Changed (breaking) — the erasure conformance kit required the defect above, so a correct store failed it

`ErasureStoreConformanceTestKit.ListRequestsAsync_WithTenantFilter_ShouldFilterByTenant` seeded its two
tenants by setting `TenantId` on the requests and then asserted the listing discriminated between them. It
passed only if the store took the key owner from the request — the behaviour that lets an erasure certify
completion having destroyed nothing. **So a store implementing `IErasureStore` correctly failed our own
published kit, and a store that passed it had the silent no-op.** Nobody was misled about an API; the
requirement itself was wrong, which is worse, because it was copied into every implementation certified
against it.

That arm now reads back the owner the store itself recorded and asserts the two halves that make the
argument load-bearing: naming the recorded owner still returns the row, and naming any other tenant returns
nothing. Two further arms cover what one row cannot:

- `ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest` files two requests under two
  resolved owners, the first a strict prefix of the second, and is the only arm that fails against a filter
  applied as a prefix or "starts with" match rather than as equality.
- `ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding` is the only arm that fails against a
  comparison that folds case or trims padding — including one folded by a **database collation** rather
  than by code, which is the form that appears only on the deployment configured that way. If your store
  delegates the comparison to a database, pin a binary or otherwise deterministic collation on the column
  holding the owner.

Both need the suite to resolve a named tenant, which it declares by overriding the new
`BeginOwnerScope(string tenantId)`. The default returns `null`, and the arms then report an unverified arm
through the kit's skip ledger rather than passing silently — an arm that did not run and an arm that ran
clean must not be the same result. If your store resolves its tenant from ambient context, the override is
one line.

**What changes for you.** If you derive the kit and wired `ConformanceSuite_ShouldWireEveryArm`, your suite
now fails naming two unwired arms; add a member per arm and, where you can, the scope override:

```csharp
protected override IDisposable? BeginOwnerScope(string tenantId) =>
    TenantContextHolder.BeginScope(tenantId);

[Fact]
public Task ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest_Test() =>
    ListRequestsAsync_AcrossOwners_ShouldNotReturnAnotherOwnersRequest();

[Fact]
public Task ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding_Test() =>
    ListRequestsAsync_TenantFilterIsOrdinal_ShouldNotFoldCaseOrPadding();
```

If you did not wire that guard, nothing fails and the new arms simply never run — which is the case to
worry about rather than the lucky one. Wire it.

### Changed — `IErasureQueryStore.ListRequestsAsync` states its contract instead of naming its parameters

The `tenantId` parameter was documented as "Optional tenant filter", which is a noun rather than a
contract: it did not say which of the two tenant facts on `ErasureStatus` it matches, whether the
comparison folds case, what an empty or whitespace argument means, or whether the page window is taken over
the filtered set. Each of those is something a consumer implementation could get wrong while contradicting
nothing we had written. The member now states requires, effects, the narrowing invariant, and the
exceptions — in particular that the argument matches the recorded **owner** (`TenantId`) and never
`TenantPartition`, and that the comparison is ordinal with no folding, trimming or prefix matching.

## [10.0.0-alpha.22] - Draft (2026-11-05)

> This section is a draft release record, not proof of publication. The NuGet.org indexes observed on 2026-11-17 UTC for
> `Excalibur.Dispatch` and `Excalibur.Compliance` list versions through `10.0.0-alpha.21`; `alpha.22`
> was not listed. Confirm the actual cut version and admitted package bytes before presenting this
> section as a published release. The date above preserves the original draft record.

### Fixed — concurrency in cache tag tracking and JSON writer pooling

- `DistributedCacheTagTracker` publishes one in-flight fetch per tag, so concurrent callers for the same
  tag share a single backend read instead of each starting their own. A faulted or cancelled fetch is
  evicted rather than memoized, so a transient backend failure no longer pins a failed task for the
  refresh interval. Memoization is bounded by `TagTrackerCapacity`: at capacity a new tag resolves
  against the backend on each call rather than growing the map. A `TimeProvider` reporting a
  non-positive `TimestampFrequency` is rejected at construction instead of producing meaningless
  elapsed times.
- `InMemoryCacheTagTracker` performs its capacity check and its stamp creation as one atomic step, so
  concurrent first use of the same tag can no longer produce two different stamps, and the tracked set
  can no longer exceed `TagTrackerCapacity`.
- `Utf8JsonWriterPool` serializes rent, return and disposal, so disposal can no longer race a rent and
  leave a writer owned by a disposed pool. Renting after disposal throws `ObjectDisposedException`, and
  a writer is disposed rather than leaked if rental bookkeeping throws.

### Changed — the upcasting pipeline observes "latest" once per call

- `IUpcastingPipeline.Upcast` reads the registered upcasters a single time and resolves both the target
  version and the chain against that one observation. A registration completing on another thread during
  the call does not retroactively raise that call's target, so the returned message can be at a version
  that is no longer the latest by the time you inspect it. Call again for the newest version, or use
  `UpcastTo` when you need a specific target.
- Type and version metadata is captured once, when an upcaster is registered; a later getter change does
  not remap that registration. Resolution caches belong to immutable registration snapshots, so an
  in-flight search cannot publish a result for a newer graph, and each memo is bounded by graph size
  rather than by a byte limit.
- Disposal rejects new operations that need registry access while already-admitted traversals finish.
  Cached `CanUpcast` queries now reject access after disposal exactly as uncached queries do; the
  previous cache-dependent behavior is not preserved. Consumer-owned upcasters are not disposed.

### Added — deferred inline-projection wait for bulk processing

- `BulkDataProcessor<TRecord>` is public, and `DataProcessor<TRecord>.DeferInlineProjectionWait` lets a
  processor defer the inline-projection wait across a batch instead of waiting per record.

### Changed — operations dashboard assets

- The shipped operations dashboard SPA assets are rebuilt on Svelte 5.57.3.

### Fixed — documentation and samples that claimed more than was established

- `CacheOptions` now documents what its bounds actually bound: `TagTrackerCapacity` limits tracked entry
  count, not tag-string bytes or backend operations already in flight, and the stamp refresh interval is
  an on-demand refresh rather than a cross-instance visibility deadline.
- `ICacheInvalidationService` states that completion does not guarantee immediate visibility on other
  instances and that invalidation of multiple tags is not atomic.
- Performance figures across the documentation that had no recorded workload, runtime or raw evidence are
  no longer presented as current numbers. The affected pages state what is established and how, and mark
  the rest as unverified historical claims.
- The NativeAOT probes and the AOT bulk-processing sample no longer report a native result they cannot
  establish. `RuntimeFeature.IsDynamicCodeSupported` is a feature switch that `PublishAot` writes into
  `runtimeconfig.json`, so it reads identically under a managed `dotnet run`; the guards now assert only
  that dynamic code is disabled, and native behavior is established by running the published native
  executable. Documented publish commands use `-p:` rather than `/p:`, which a POSIX shell rewrites into
  a second project argument.

### Fixed — locked-mode restore

- The dependency lock files no longer carry `win-x64` runtime sections that a whole-solution locked-mode
  restore rejected.

## [10.0.0-alpha.21] - 2026-10-31

### Fixed — asynchronous validation and service scopes

- FluentValidation now awaits asynchronous rules and resolves validators from the explicit request
  scope, ambient scope, or an owned asynchronous scope. Owned scopes are disposed after validation,
  including cancellation and exceptions; borrowed request scopes remain caller-owned.
- Generated validators resolve registrations once per invocation. An empty service provider no longer
  suppresses validation in other providers.
- Custom `IValidatorResolver` implementations must replace `TryValidate` with
  `ValueTask<IValidationResult?> TryValidateAsync(IDispatchMessage, IServiceProvider?, CancellationToken)`.
  Custom `IAotValidationDispatcher` implementations must likewise implement `TryValidateAsync` with
  the supplied provider and cancellation token. `IValidationResult` no longer requires static factory
  members; use `SerializableValidationResult.Success()` and `.Failed(...)` when constructing results.

### Added — relational TransactionalInline

- Explicit `TransactionalInline(aggregateType)` projections fold aggregate-local history and commit
  their SQL Server, PostgreSQL, SQLite, or Oracle read models in the same transaction as event appends. They require dedicated tables in
  the same database and deterministic synchronous handlers. Existing Inline and Async remain separate
  host-processing modes. See the [sample](samples/02-event-sourcing/TransactionalInline/README.md).
- DI projection handlers receive each event's own type, version and timestamp during batched replay.
- SQL Server event-store registration methods now supply the contiguous global reader and validated
  options through the same provider registration as `UseSqlServer`. Repeated SQL provider registration
  is rejected to prevent writes and reads from selecting different sources. Legacy shared factories
  remain unowned; connection-string registrations expose owned-primary capabilities.
- Projection recovery now resolves its store and handlers in an owned asynchronous service scope.
- PostgreSQL projection registrations keep per-model options separate, so configuring a second model
  cannot redirect the first model to its table.
- Staged SQL Server and Oracle appends preserve commit uncertainty if acknowledgement is lost after
  dispatch. Callers must reconcile the original operation rather than treating uncertainty as rollback.
- The consumer walkthrough and runnable four-provider sample cover scoped application services,
  ETag preconditions, audit metadata, concurrency conflicts and transactional rollback. The CQRS
  template keeps its Async defaults and documents the changes required for transactional models.

### Upgrade — alpha.19 SQL Server checkpoints

Use the [incremental migration and replay guide](eng/migrations/alpha19-to-alpha20/README.md), not the
fresh-install schema scripts. It retains legacy checkpoint data and checks the actual event source for
position gaps and allocator inconsistencies before creating the new binding tables. Rebuild fresh
projection destinations and validate them before cutover; a reset cursor cannot repair old mappings or
incorrect projection contents. Events, snapshots and CDC data are not rewritten.

## [10.0.0-alpha.20] - 2026-10-29

Published from the [release repository](https://github.com/TrigintaFaces/Excalibur/releases/tag/v10.0.0-alpha.20).
TransactionalInline and the fixes listed under Unreleased above are follow-up work, not part of these packages.

### Fixed — generated relational projection reads

SQL Server and PostgreSQL generation readers now deserialize using the same naming policy and converters
as their write path. Before this fix, development builds containing the new generation readers could
return default or incorrect property values without throwing when the caller's generated JSON metadata
differed from the store options. The affected implementation was introduced after the alpha.19 tag and
was fixed before the published alpha.20 release. Consumers of those intermediate development builds should verify
their read results, including any downstream work performed from those results. This fix corrects
reading; it does not establish that downstream actions based on earlier incorrect reads were harmless.

### Changed — projection evolution and consistency

- Keep subscription names stable when adding projections. Each projection member has its own checkpoint
  lifetime, definition and destination; changed projection meaning requires an intentional generation.
- Populate a separate physical generation from events and switch readers through a checked cutover.
  Generation readers and session receipts validate the destination and actual tenant boundary.
- Snapshots remain optional aggregate-loading optimizations. Projection population and rebuilding use
  the event stream, not aggregate snapshots.
- In-place repairs require stopped and drained writers/readers. `ProjectionRebuildOptions.MaxParallelism`
  now enforces a cancellation-safe limit per service instance, including destination writes.
- Projection processing and replay share bounded storage admission across scopes, with separate read, write
  and rebuild limits, an application-wide backstop, FIFO queues and admission metrics.
- Rebuild history identifies projection types by fully qualified name. Its optional type filter now expects
  that exact name, so namespace-distinct projections remain distinguishable.
- Oracle persistence requires Oracle Database 19c or later; checkpoint comparisons remain binary under
  case-insensitive session settings, without requiring a change to `MAX_STRING_SIZE`.

See [projection evolution](docs-site/docs/event-sourcing/projection-evolution.md) for setup and limits.

### Changed (breaking) — terminal projection deletion and page totals

- `IProjectionStore<T>.DeleteAsync` retires the key within its tenant and physical generation, including
  an absent key. It removes the payload and retains a minimal durable marker. Subsequent conditional
  writes report `Vanished`; blind writes fail. Populate a new generation to reuse the logical key.
  Queries, counts and pages exclude retirement metadata. This does not erase source events or cancel
  in-flight handlers and external effects.
- `PagedResult<T>.TotalPages` and `CursorPagedResult<T>.TotalPages` now return `long`, calculated with
  integer arithmetic. Offset APIs still reject offsets outside their supported integer range.
- SQL Server projection counts use `COUNT_BIG`. Generic paging obtains the full count separately from
  its bounded page query. Distinct-value fallback refuses truncated results. OpenSearch query/count
  errors propagate instead of becoming empty results.

### Native AOT boundary

Generated serialization and exact-generation reader paths are exercised by the native probe. The
reviewed SqlClient dependency limitation remains accepted for this alpha; the complete SQL Server to
Elasticsearch native path is **not AOT certified**. See the
[native probe](tests/harnesses/SqlElasticInlineAotProbe/README.md) for the strict publication policy.

**Rebuilding a projection now reports its trimming and AOT constraint at build time.**
`IProjectionRebuildService.RebuildAsync<TProjection>` and
`ProjectionRebuildRequest.ForEventRefold<TProjection>` carry `RequiresUnreferencedCode` and
`RequiresDynamicCode`. Previously the constraint was suppressed internally, so a trimmed or Native AOT
publish of a host that rebuilds succeeded with no diagnostic and could then fail while rebuilding.

- **If you have trim or AOT analysis enabled, you will see a new warning** where these members are
  called. That is the constraint being reported, not a new limitation: rebuilding persists the rebuilt
  read model through `IProjectionStore`, which serializes the projection type reflectively.
- **No projection provider currently makes a rebuild AOT-safe.** Run rebuilds from a host that permits
  reflection while the trimmed host serves reads. On the search providers,
  `ProjectionRebuildRequest.ForIndexMove` copies documents instead of re-folding and does not take this
  path. Registering a store that advertises the source-generated projection-store capability does **not**
  make a rebuild AOT-safe — the replay fold does not consult it.
- **This bounds projection erasure for a Native AOT host.** Erasure reaches a projection by rebuild, so
  such a host cannot discharge projection erasure itself and must run the rebuild elsewhere.


## [10.0.0-alpha.19] - 2026-10-26

### Changed (breaking) — `BackoffStrategy` names three growth laws; jitter is a separate switch

Seven members become three, matching Polly's `DelayBackoffType` one-to-one:

| before | after |
|---|---|
| `Fixed` | **`Constant`** — renamed to match Polly's vocabulary |
| `Linear` | `Linear` |
| `Exponential` | `Exponential` |
| `ExponentialWithJitter` | `Exponential` + `UseJitter = true` |
| `FullJitter` | any strategy + `UseJitter = true` |
| `DecorrelatedJitter` | any strategy + `UseJitter = true` |
| `Fibonacci` | **removed** — implement `IBackoffCalculator` and register it |

**Why the members are deleted rather than remapped.** A removed member is a compile error you fix once;
a remapped one is a silent behaviour change you may never notice. Three of these were already being
silently reinterpreted as plain `Exponential` by the Polly adapter, so deleting them converts an
undetectable runtime substitution into a build failure that names the line.

If you need a curve outside the three — Fibonacci growth, a ladder read from configuration — implement
`IBackoffCalculator` and register it. That is the same escape hatch as Polly's own `DelayGenerator`.

### Removed (breaking) — `JitterFactor`, which no longer configures anything

`RetryOptions.JitterFactor` and `RetryAttribute.JitterFactor` are **removed**. A jitter *factor* is only
meaningful for a band around the nominal delay; full jitter samples the whole interval `[0, nominal]` and
has nothing to scale. Delete the property from any options object or `[Retry]` attribute — it was the knob
by which the old implementation could be configured into not decorrelating at all.

`BackoffParameters.JitterFactor` is unchanged. It is still read by `ExponentialBackoff.Calculate`, the
shared pure function the transports call directly, which retains its own band-jitter branch.

### Changed (breaking) — `UseJitter` now works, and defaults to `false`

`RetryOptions.UseJitter` and `RetryAttribute.UseJitter` **default to `false`**, matching Polly's
`RetryStrategyOptions.UseJitter`. They previously defaulted to `true` **and were ignored**: the
`Exponential` arm of the backoff factory hardcoded jitter off, so the out-of-box configuration requested
jitter and received none, while the same configuration through the Polly package did apply it. Two public
options described one concept and the default silently discarded one of them.

`UseJitter` is now the single jitter switch and applies to every strategy. **Default retry timing is
unchanged** — it was effectively un-jittered before and is explicitly un-jittered now. If you were
relying on the documented default to supply jitter, you were not getting it; set `UseJitter = true`.

**Jitter is now full jitter**: uniform over `[0, nominal]`, where nominal is the delay the strategy
prescribes. It was a symmetric band around the nominal, which added noise without decorrelating — two
clients that failed together still retried together — and could exceed the configured maximum. Sampling
down to zero is the property that spreads a thundering herd.

### Fixed — a configured strategy is no longer silently replaced

`BackoffStrategy.Fibonacci` (and, less visibly, `ExponentialWithJitter` and `DecorrelatedJitter`) fell
through a `_ =>` arm in both Polly adapters and became plain exponential — no error, no warning, no log,
on the failure path. Both mappings are now exhaustive with no default arm, so an unmapped value is
refused and a future member is a compile error until somebody maps it deliberately.

### Fixed — `IBackoffCalculator` states its contract, and both implementations obey it

The interface previously specified nothing, so the two implementations disagreed:

- a non-positive `attempt` **throws** `ArgumentOutOfRangeException` everywhere. The Polly adapter
  returned `TimeSpan.Zero`, turning a caller's off-by-one into an immediate retry with no backoff.
- a **zero** `baseDelay` is accepted everywhere. The Polly adapter rejected it, and rejected
  `maxDelay < baseDelay`, so a configuration that started without the package threw at startup with it.
- the delay is non-negative and never exceeds the configured maximum; overflow clamps rather than wraps.
- jitter, when enabled, lies within `[0, nominal]`. The distribution is implementation-defined, because
  a Polly-free package cannot reimplement Polly's algorithm — the bound is what callers may rely on.

A test named `PollyAdapterBehavioralEquivalenceShould` had recorded the first of these as a "known
behavioral difference". It now asserts that both implementations agree.

### Fixed — retry jitter no longer consumes cryptographic entropy

The Polly adapter drew jitter from `RandomNumberGenerator.Fill` — eight bytes of CSPRNG per retry,
commented "for better distribution". It is not better distributed, only slower, and a retry delay is not
secret. It now uses `Random.Shared`, as the in-box calculators always did.

Also fixed in that adapter: a helper documented as "full jitter (0.5 to 1.0 of delay) - AWS recommended"
sampled `[0.5 x delay, delay]`, which is half jitter. Reachable by default for `Constant` and `Linear`,
it made a configured constant interval systematically *faster* than configured.


### Changed (breaking) — `PolicyResult` is a value type, and an authorization check no longer allocates

`AuthorizationPolicy.Evaluate` returns `PolicyResult`, which was a `sealed record` and is now a
`readonly struct`. An authorization check runs on the dispatch path for every authorized message, and the
result exists only long enough for the caller to read one field, so a per-check heap allocation bought
nothing. **If you hold a `PolicyResult` in a field, pass it to something expecting `object`, or compare it
to `null`, that code changes**: it is no longer a reference type. Construction, property access,
`==`/`!=`, `Equals` and `with` are unchanged.

`PolicyResult.IsAuthorized` is no longer settable; it is **derived** from `HasActivityGrant` and
`HasResourceGrant`. Previously all three were independent, so `IsAuthorized = false` alongside
`HasActivityGrant = true` was expressible — a result asserting both that a grant exists and that the
caller is unauthorized. Nothing could reject it, because the inconsistency was in the data rather than in
any code path. Remove `IsAuthorized` from any object initializer; the value you were setting is now
computed from the grants you set beside it.

### Added — segmented-key composition into a caller-supplied buffer

- `SegmentedKey.TryCompose(Span<char>, out int, string, string, string)` composes a segmented key into a
  caller-supplied buffer, producing the same characters as `Compose` without allocating a string. It
  returns `false` rather than throwing when the buffer is too small, so a stack buffer sized for the
  common case has an ordinary fallback. Intended for composing a key only to probe a dictionary — pair it
  with `Dictionary<string, T>.GetAlternateLookup<ReadOnlySpan<char>>()`.

### Performance — scoped authorization allocation observations

The release recorded the following allocation changes for the selected authorization paths. These are scoped diagnostic observations, not allocation guarantees for every authorization path. Measured with
`GC.GetAllocatedBytesForCurrentThread` over 1,000 calls, per call:

| path | before | after |
|---|---|---|
| exact or wildcard grant check | 96 B | **0 B** |
| denied check, policy holding 50 exact grants | 10,400 B | **0 B** |

The first was a key string composed for every dictionary probe and discarded immediately; it is now
composed into a stack buffer and looked up by span. The second, and much the larger, was the
activity-group check — reached by every **denied** check, after exact and wildcard both miss — which
walked every exact grant and parsed each key into a scope on every call, so its cost grew with the number
of grants a user held. Those scopes are now partitioned once when the policy is built, from the same parse
that already decides which index each grant belongs in.

The 24 bytes of the old `PolicyResult` were sometimes removed by the runtime and sometimes not: the result
does not escape, so escape analysis can stack-allocate it, but only after the method reaches tier-1. As a
struct the result itself does not require that heap allocation. This does not establish a zero-allocation guarantee for the complete authorization operation.

### Changed (breaking) — a data task's timeout now bounds SILENCE, not duration

`DataProcessingOptions.DispatcherTimeoutMilliseconds` is **removed**. It was a total wall-clock deadline
armed once when a claimed task began, so a task was cancelled for taking too long even while it was
steadily completing records. That makes the failure a function of how much work the task has rather than
whether it is healthy: under a total deadline there is always a record count above which the task fails
regardless of per-record speed, and making each record faster only moves the count.

Two options replace it, and they describe different faults:

| option | type | default | bounds |
| --- | --- | --- | --- |
| `ProcessingStallTimeout` | `TimeSpan` | `00:01:00` | how long the task may make **no progress**; restarted on every checkpointed record |
| `ProcessingTotalTimeout` | `TimeSpan?` | `null` | an absolute cap regardless of progress — opt-in, because it re-introduces the behaviour above |

A task that keeps completing records is never cancelled by the stall clock; a task that goes quiet is
cancelled sooner than the old deadline would have managed. Work already checkpointed is kept and the task
resumes from it. The two clocks are reported separately, so a failure message names which one fired and
what to change.

`DataProcessorDefaults.DataProcessorDefaultDispatcherTimeout` is removed in favour of
`DataProcessorDefaults.ProcessingStallTimeout`.

**Configuration carrying the removed key is refused at start-up** with the replacement named. A renamed
configuration key is the one breaking change a binder cannot report — an unknown key is ignored — so a
host that set a large deadline would otherwise inherit the new default silently and discover it in
production. See the migration note: *A data task's timeout bounds silence, not duration*.

### Changed (breaking) — `IdentityBindResult.WasCreated` is renamed `MappingWasCreated`

The value and its meaning are unchanged. The name read as "the aggregate was created" and reports only
that a **mapping** was created, which is a different store answering a different question — and code that
used it as an insert-versus-update discriminator failed permanently once anything interrupted between the
bind and the append. See the migration note: *An identity binding is a reservation*. The flag remains
correct for telling a first sighting from a repeat, and for metrics and logging.

### Added — an escape hatch for bulk writers feeding inline projections

`InlineProjectionWait.Suppress()` suspends the read-your-write wait an inline projection performs on every
save, for a writer that will drive the projection cursor itself once at the end of its batch — a
change-data-capture backfill, an import, a replay. Inside the scope a save still commits durably; only the
foreground wait is skipped, and the save reports the new `ProjectionFreshness.Deferred` so a deferred wait
cannot be mistaken for a confirmed one. The caller then drives `IProjectionProcessor.ProcessPendingAsync`
once for the batch.

Waiting for search visibility during projection processing can add per-save work and limit batch
throughput; the effect depends on paging, refresh configuration and the complete workload. The
post-commit warning names that work and this escape hatch.

Do not wrap a request handler in the scope: code inside it that reads a projection will not observe its
own write.

### Added — resolve an externally-identified aggregate without a torn-write window

`IIdentityMapStore.CreateOrUpdateAsync` resolves an external identifier to its aggregate, creates the
aggregate when no event stream exists for it yet, applies the caller's change and saves — in one call.

An identity binding and an event stream are two writes to two stores with nothing atomic between them, so
`IdentityBindResult.WasCreated` answers *"did I win the race to reserve this id"* and never *"does a stream
exist"*. Code branching on it as an insert-versus-update discriminator is wrong in one direction and
permanently: if anything interrupts between the bind and the append, the mapping is committed, the stream
never arrives, and every later call takes the already-exists branch and either throws or silently does
nothing for that identifier forever. The new operation decides by asking the store that owns the answer, so
a torn reservation heals on the next call. `WasCreated` remains correct for what it reports — telling a
first sighting from a repeat.

### Fixed — Dapper `DateOnly`/`TimeOnly` values no longer depend on the host's culture

The SQL Server type handlers defaulted to the ambient culture when a provider handed a date or time over as
text, so the same stored value could parse differently on two hosts. They now default to
`CultureInfo.InvariantCulture`, and a value in no accepted form is refused by the handler's own exception
rather than escaping as a `FormatException` from inside Dapper. Registration also removes the built-in type
maps that were shadowing the handlers, which is why a registered handler could appear to be ignored.

### Fixed — the subscription checkpoint definition-hash constraint rejected valid hashes

The `CHECK` constraint validated byte length, which counts two bytes per character for an `NVARCHAR`
column and therefore rejected every correctly-formed 64-character hash. It now validates character length
and hexadecimal content.

### Fixed — two projections resolving to one Elasticsearch index are refused at start-up

The default index name uses a projection's simple type name, so two read models with the same simple name
in different namespaces resolved to one index and overwrote each other wherever their document ids
coincided. That composition now fails at start-up, naming both types and the property to set.


## [10.0.0-alpha.18] - 2026-10-25

### Restored — durable Inline projections in API, Jobs, or both

`.Inline()` again configures foreground projection completion and automatic recovery in a single host.
API-only, Jobs-only, and cooperating hosts use the same registration. The durable processor folds ordered
pages and uses positioned conditional writes; it does not restore the former unconditional inline writer.
Explicitly managed `.Async()` processing remains available.

- Each projection retains its own checkpoint. A repeatedly failing projection keeps retrying its missing
  prefix while healthy projections advance independently; session reads use the requested projection's progress.
- An operational projection failure after commit preserves the successful save and returns
  `ProjectionFreshness.BoundExpired` with its session token. Retry the read, not the already committed command.
- SQL Server's guarded JIT serialization fallback preserves the canonical event and metadata bytes without
  redundant local AOT suppressions. Reflection-disabled applications require generated metadata at startup.

**Native AOT release limitation:** the complete SQL Server-to-Elasticsearch path is not yet certified for
warning-free native publishing. The official SqlClient dependency still emits trimming and dynamic-code
diagnostics. This upstream limitation is an accepted exception for this alpha; it is not a claim of
Native AOT support for the complete path. Strict publishing retains the diagnostics as errors, and the
upstream fix remains tracked. Generated projection APIs and successful diagnostic runtime probes do not
establish warning-free native compatibility. Use a JIT deployment for this SQL Server-to-Elasticsearch
path until an official SqlClient release passes strict native publishing and the recovery matrix.

### Changed (breaking) — a filtered projection count no longer rehydrates, and a filter on a non-column property now matches nothing

`InMemoryProjectionStore` captures each row's filterable property values when the row is written, and
`CountAsync` and `QueryAsync` filter on those captured values. Counting never needed the projection
object — it needed property values — and deserializing to obtain them is what put a Native-AOT
precondition on this one store's `CountAsync`: a requirement `IProjectionStore<T>.CountAsync` does not
declare, and that every persistent store shipped here satisfies without it. The requirement had been
suppressed rather than removed, which hid the report and left the requirement in place. `CountAsync`
now carries none, and the interface is unchanged. `QueryAsync` still deserializes, because it has to
return the projections, but now only for the rows that matched.

Two consequences for filters against this store:

- **A filter naming a property whose type a database could not hold in a column now matches nothing**,
  the way it already behaved for a property that does not exist, and the way it behaves against SQL
  Server, Postgres, Cosmos DB, MongoDB, DynamoDB, Elasticsearch, OpenSearch and Firestore. It
  previously compared the property's `ToString()` output, which no other store does. The filterable
  shapes are the column-shaped ones: primitives, enums, `string`, `decimal`, `DateTime`,
  `DateTimeOffset`, `TimeSpan`, `DateOnly`, `TimeOnly`, `Guid`, and their nullable forms.
- A filterable property whose value is `null` is still captured, so `null` filters keep matching it.

## [10.0.0-alpha.17] - 2026-10-23

### Removed (breaking) — inline projections, replaced by session-consistent reads

`.Inline()`, `ProjectionMode.Inline` and the inline dispatch path are **deleted**. There is no obsolete
overload: a projection registered the old way no longer compiles, which is deliberate — the alternative
was a silent downgrade to the behaviour described next.

**What was wrong with it.** An inline projection folded inside `SaveAsync`, after the events were
committed, as a second writer that held no position. Two concurrent saves could read the same projection
row, both fold it, and the later write won — **both reporting success**, with the losing save's events
durable in the event store and permanently absent from the read model. Nothing downstream ever learned.
Because such a row carried no position, repair was also unavailable: only a full rebuild could fix it.
Carrying positions would not have helped, since a single scalar position cannot be held by several
out-of-order writers.

**What replaces it, and it is the model Cosmos DB uses.** The writer no longer updates the read model.
A save returns a token and the *read* honours it:

```csharp
var save = await repository.SaveAsync(order, ct);        // SaveResult: version + session token
// a long-running host needs nothing here; a serverless host drives the processor itself:
//   await processor.ProcessPendingAsync(ct);
var read = await sessionReader.ReadAsync<OrderSummary>(order.Id, save, ct);
if (read.Freshness == ProjectionFreshness.BoundExpired) { /* the projection had not caught up */ }
```

The projection host is the only writer and applies in global-stream order, so the lost fold is no longer
expressible rather than merely unlikely. A caller that passes no token waits for nothing and gets
`ProjectionFreshness.NotRequested`.

**Migration.** Replace `.Inline()` with `.Async()` **and call `EnableProjectionProcessing()`** — `.Async()`
alone registers a projection that nothing applies, which would leave the read model silently empty. Where
the old code relied on reading immediately after writing, pass the `SaveResult` to
`IProjectionSessionReader.ReadAsync`. Hosts that cannot run a `BackgroundService` (Azure Functions, AWS
Lambda) call `IProjectionProcessor.ProcessPendingAsync` instead, the same way `IOutboxProcessor` works.

### Changed (breaking) — `SaveAsync` returns the session token

`IEventSourcedRepository.SaveAsync` now returns `Task<SaveResult>` carrying the committed version and the
global position of the **last** event appended. `await repository.SaveAsync(x, ct)` is unchanged;
implementations of the interface must be updated. `AppendResult` gained `LastEventPosition` alongside
`FirstEventPosition` — each provider reports its own, because contiguity of an allocated block is a
provider invariant rather than something shared code may assume.

### Changed (breaking) — a rebuild refuses a store that records no positions

Rebuilding or recovering a projection whose store does not implement `IPositionedProjectionStore<T>` now
throws at construction instead of writing blindly. Without a position there is no coordinate to make the
write conditional on, so a rebuild racing the host overwrote newer state with older and both reported
success. Every persistent store shipped here records positions, so this affects only a custom store; if
you have stopped every other writer for the duration, `services.AllowUnpositionedProjectionRebuild()`
records that — it attests exclusivity, not safety.

### Changed (breaking) — the slow-apply warning option was renamed

`EventNotificationOptions.InlineProjectionWarningThreshold` is now
`EventNotificationOptions.ProjectionApplyWarningThreshold`. It was named for a processing mode that no
longer exists (see the inline-projection removal above). A slow apply is also the earliest signal that
session-consistent reads are about to report an expired bound, which is what the warning is for.

### Changed — the SQL Server projection schema pins a binary collation on its tenant column

`005_CreateProjectionSchema.sql` and the per-projection table DDL now declare the tenant key column
`COLLATE Latin1_General_BIN2`. SQL Server's default server collation is case-insensitive, so `Acme` and
`acme` resolved to one tenant's rows in the database while the application treated them as two tenants.
The event-store and outbox schemas already pinned this; the projection schema did not. **A projection
table you have already created keeps its current collation** — this DDL ships as content you apply, and
nothing alters an existing column, so pinning it on a live database is an `ALTER TABLE ... ALTER COLUMN`
you run yourself.

## [10.0.0-alpha.16] - 2026-10-21


### Security (breaking) — field decryption now establishes who is asking

`IFieldEncryptor.DecryptAsync` and `SubjectFieldCryptor.DecryptFieldsAsync` each gained an
`expectedTenantId`, which the caller takes from the authorized request or trusted stored-record metadata
and **never from the envelope being decrypted**. The read path previously treated the envelope as
self-describing, but an envelope is input — a document fetched by id, a row joined in, a projection
replayed — so a component that reads ownership out of the thing being read authorises anything shaped
correctly. A blank or mismatched tenant raises `CryptographicException`, compared ordinally with no
trimming or case folding, **before any provider lookup and before the destruction ledger is consulted**:
raised later, another tenant's erased envelope would have come back as a lawful `null` tombstone and the
caller would have recorded someone else's erasure as its own. `SubjectKeyHandle` is tenant-qualified, and
the in-memory, Postgres and SQL Server erasure stores plus the Cosmos DB, DynamoDB, Firestore and MongoDB
event stores carry the tenant through.

This is a compile error on upgrade by design; an overload preserving the old shape would have let every
existing call site keep compiling and keep reading across tenants. A host that registers through
`AddCryptoShredding()` and never calls the cryptor directly has nothing to change.

**The part a recompile does not surface:** envelopes carry a tenant only because the write path began
stamping one, and a blank envelope tenant is refused — so crypto-shredded data written by
`10.0.0-alpha.14` or earlier stops decrypting until its envelopes are re-stamped with their owning tenant.
That is a loud refusal, not data loss: the ciphertext and the key are untouched. See
[Decryption requires the caller's tenant](https://docs.excalibur-dispatch.dev/docs/migration/decryption-requires-the-callers-tenant).

### Fixed — a single-tenant erasure derived the wrong owner, so it destroyed nothing and completed

The erasure stores recorded a request's owning tenant by collapsing an unset request tenant onto the
reserved untenanted value, while the write path derived its key handle from the resolved ambient identity.
On a single-tenant host those are two different owners, so the erasure derived a handle nothing had ever
been written under, destroyed nothing, and reached `Completed` with a signed certificate. The reserved
value is a legal owner identity, so no argument check rejected it and nothing was logged. All three
erasure stores in the box — in-memory, PostgreSQL and SQL Server — recorded the owner the same way, so it
was not provider-specific.

The stores now fall back to the ambient tenant for an unset request tenant, which is the identity the
write path used, so both paths derive one handle. **Affected `10.0.0-alpha.14` and `10.0.0-alpha.15`.**
Nothing was destroyed on those versions, so this is recoverable: re-file any erasure that completed on a
single-tenant host and treat the certificate it issued as void. See
[Resolved issues](https://docs.excalibur-dispatch.dev/docs/resolved-issues).

*This repair shipped in this release and was not recorded here at the time — it rode in on the
decryption change above, whose title describes only the read path.*

### Changed (breaking) — the inbox/outbox dead-letter decision is now explicit, with no default

The default inbox and outbox processors require an explicitly registered `IDeadLetterQueue`. Resolving
either one without a queue throws `InvalidOperationException` instead of constructing a processor that
drops exhausted messages. There is deliberately no default: a message marked delivered that was never
delivered is indistinguishable from a success from outside the host, so the decision is one a deployment
has to state rather than inherit.

Register a durable queue so exhausted messages are kept for inspection and replay:

```csharp
services.AddSqlServerDeadLetterQueue(options => options.ConnectionString = connectionString);

// or, on the outbox builder:
//   outbox.WithSqlServerDeadLetterQueue(dlq => dlq.ConnectionString = connectionString)
```

Apply the provider's packaged dead-letter schema before use. To discard terminal failures deliberately,
register that choice rather than inheriting it:

```csharp
services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
```

Both types are in `Excalibur.Dispatch.ErrorHandling`. Store-only staging and a consumer-supplied
`IOutboxProcessor` are unaffected — the requirement belongs to the default processors, not to the stores.

### Changed (breaking) — a refused dead-letter mark is reported, and the store owns schedule due-ness

`IDeadLetterableOutboxStore.MarkDeadLetteredAsync` returned a bare `ValueTask`, so the Redis, MongoDB and
Elasticsearch stores could refuse the transition — row gone, row already terminal, lease held elsewhere
— with no way to say so, and `OutboxProcessor` reported `Applied` regardless. Because the dead-letter
entry is written **before** the row is marked, an unseen refusal left a message both delivered by the live
claimant and sitting unreplayed in the queue, so an operator draining the redrive re-executed a message
that had already succeeded. The member now returns `ValueTask<OutboxCompletionOutcome>` and every store
returns the verdict it was already computing and discarding.

Schedule due-ness moved to the store rather than the caller's clock, so two hosts with skewed clocks no
longer disagree about whether a scheduled message is ready.

### Changed (breaking) — two SQL Server provisioning scripts refuse an existing table of the wrong shape

`Excalibur.Data.IdentityMap.SqlServer` and `Excalibur.Cdc.SqlServer` each corrected the shape of a table
they provision, and **neither correction can be applied to an existing table.** The scripts are guarded on
the object being absent, so until now re-running one against a database provisioned by an earlier
prerelease succeeded, changed nothing, and reported a healthy schema while leaving the old shape in place.
Each script now probes the existing object and fails with the shape it found, the shape it requires, and
the remedy — **drop the object and re-run the script.** There is no `ALTER TABLE` upgrade path for either,
and that is deliberate rather than pending:

- **`[dbo].[IdentityMap]`** — `PK_IdentityMap` is `NONCLUSTERED` with a separate clustered index over
  `(ExternalSystem, ExternalId)`. A clustered key over the full triple is 1280 bytes, past SQL Server's
  900-byte clustered limit, so a table created by an earlier prerelease accepts the `CREATE` and then
  refuses any mapping whose three identifiers exceed roughly 450 characters, with Msg 1946. Changing the
  key in place means dropping the only uniqueness guarantee the table has. Mappings are a cache of
  external identity and are rebuildable from the source system; copy the rows out first if yours are not.
- **`[Cdc].[CdcProcessedEvents]`** — the dedupe key gained `DatabaseName`, because the checkpoint store
  matches on it. Without that column the dedupe namespace is *coarser* than the position it guards, and a
  coarser namespace suppresses rather than duplicates: two configured sources sharing a connection
  identifier keep separate checkpoints while sharing one dedupe key, so the first to reach a position
  marks it done for the other and a change is skipped that was never processed. Existing rows carry no
  value for the new axis and inventing one causes exactly that suppression, so the table is dropped rather
  than migrated. The cost is a bounded replay of already-processed changes, which the package already
  requires handlers to tolerate.

A database provisioned by the current scripts is unaffected: the probes are a no-op and the scripts stay
safe to re-run.

### Fixed — a data-processing enqueue reported success without checking a row landed

`AddDataTaskForRecordTypeAsync` discarded the affected-row count and returned the identifier regardless, so
a task that was never queued was indistinguishable from one that was. Zero affected rows now raises and
names the table. A suppressed count reports `-1` rather than `0` and is **not** treated as a refusal, so a
correct insert under `SET NOCOUNT ON` is not rejected. The method also emitted no diagnostics at all —
the half that actually costs time, since a task that cannot be found afterwards is usually in another
database, another schema, or an ambient transaction that never committed.

### Security — patched two cryptography packages carrying five advisories

`System.Security.Cryptography.Xml` moves from 10.0.10 to **10.0.13**, clearing three high-severity
advisories (GHSA-r955-8q5j-3h83, GHSA-7hqp-7c5m-4vq6, GHSA-c399-9853-6jmj).
`System.Security.Cryptography.Pkcs` is now pinned centrally at **10.0.13**, clearing one high
(GHSA-846f-f764-76mx) and one moderate (GHSA-2fmv-rv2c-59x7). Nothing referenced Pkcs directly: it
arrived transitively at 8.0.1, 9.0.13 and 10.0.10 through several chains, all inside the affected ranges.

The two SQL Server metapackages additionally reference Pkcs **directly**. `Microsoft.Data.SqlClient`
depends on 9.0.13, and its newest release (7.1.1) still asks for 9.0.18 — also affected — so bumping
SqlClient does not clear it. Central transitive pinning lifts that chain everywhere else but not in a
metapackage, which restores its published dependency closure. The direct reference both lifts the
resolved version and declares the security floor to anyone installing those metapackages.

208 lock files were re-resolved so locked-mode restores stay consistent.


### Fixed — a mistyped filter suffix became an equality filter instead of an error

`FilterParser.Parse` mapped any unrecognised operator suffix to `FilterOperator.Equals`. So
`["Amount:gtt"] = 100` — a typo for `:gt` — silently became *equality on `Amount`*: the query ran against
all eight projection stores that share this parser, returned the wrong set, and reported nothing. The
suffix is the one part of a filter key a reader cannot check by eye, because a typo in it still reads as a
sensible key. Three tests asserted the fallback as the requirement, which is what made the defect
findable.

An unrecognised suffix now throws `ArgumentException` naming the suffix, listing the valid ones, and
pointing at `ProjectionFilterBuilder`, which composes keys from typed methods and cannot produce an
invalid one. A key that names no property before its separator — `":gt"`, `""`, whitespace — is refused
for the same reason.

`:eq` is now accepted as an explicit spelling of equality, symmetric with `:neq`. It previously "worked"
only by falling through the same silent default that hid the typos.

**Migration:** a filter key with an invalid suffix now throws where it previously returned wrong results.
Every suffix in use across this repository and in the consumer application measured against it was
already valid.


### Fixed — two projections with the same simple name silently shared one index

A projection's store options, and therefore its index, are keyed on its **unqualified** type name. Two
read models called `Summary` in different namespaces got one options instance and one index: each read
the other's documents and overwrote them on the same id. Nothing reported it — the registrations look
correct, the types are plainly distinct, and the collision lives in a string neither of them mentions. A
consumer with two `EmployeeProjection` types had to write the hazard into their own source as a comment.

Registering a second projection type that claims an options name already owned by a different type is now
refused, at registration, naming **both types in full** — the unqualified name is the same for both and
so identifies neither. Re-registering the same projection is unaffected: the last call wins, as
elsewhere.

`ElasticSearchProjectionIndexConvention.GetOptionsName<TProjection>()` is the one function that produces
that key. It was derived independently in four places — the store, both registration overloads, and
every consumer repository that reads the same bucket by writing `nameof(MyProjection)` at the call site.

**Still true, and not fixed by this:** with no `Index.IndexName`, an index is named after its C# class,
so renaming the class renames the index and the read model comes back empty with nothing logged. Set
`Index.IndexName` per projection to decouple the two; the one-call registration's documentation shows it.


### Added — one call that registers a projection and the Elasticsearch store it lives in

```csharp
es.AddElasticSearchProjection<OrderSummary>(
    p => p.Inline().When<OrderPlaced>((proj, e) => proj.Total = e.Amount),
    o => { o.NodeUris = [...]; o.Index.IndexName = "ordersummary"; });
```

A stored projection needs two things said about it — what it folds, and where it goes — and said
separately they could be forgotten separately. This says both, and cannot be half made. It lands on the
existing `IEventSourcingBuilder` bridge in the provider package, so the core event-sourcing assembly
still knows nothing about Elasticsearch.

The store configuration is **required**, not optional: the options default their node to
`http://localhost:9200`, so a one-call API that let it be omitted would start anywhere and reach a
cluster only on a developer's own machine — a worse trap than the two calls it replaces.

### Fixed — the new projection-store startup check could crash the host it protects

The check resolved `IProjectionStore<T>` inside a scope it then disposed synchronously. The Elasticsearch
projection store implements only `IAsyncDisposable`, so that disposal threw — meaning the check added in
this same release would have refused to start **every** Elasticsearch consumer, including ones correctly
configured. It now asks `IServiceProviderIsService` whether a store is registered, which constructs
nothing, needs no scope, and is the first-party API for that question. A container that does not provide
`IServiceProviderIsService` is not interrogated further rather than refused.


### Changed — two registration methods that differed only by the case of one letter

`AddElasticsearchProjections` (lowercase *s*) and `AddElasticSearchProjections` (capital *S*) were both
public extension methods on `IServiceCollection`, both in `Microsoft.Extensions.DependencyInjection`, and
both about projections — so IntelliSense offered them adjacent with nothing in the name to choose by.
They registered different subsystems, and typing the wrong casing compiled and silently gave you the
other one.

The lowercase-*s* one is now **`AddElasticSearchProjectionManagement`**, which is what it does: the
projection error handler, the rebuild manager, the consistency tracker and the schema-evolution handler,
configured from the `ElasticSearch:ProjectionManagement` section (was `ElasticSearch:Projections`).
`AddElasticSearchProjections`, which registers projection *stores*, is unchanged.

Its options type is renamed with it: `Excalibur.Data.ElasticSearch.ProjectionOptions` →
**`ElasticSearchProjectionManagementOptions`** (and its validator likewise). Two public types named
`ProjectionOptions` could not both be imported — a consumer using `Excalibur.EventSourcing.Projections`
and `Excalibur.Data.ElasticSearch` together got `CS0104` — and the one named plainly `ProjectionOptions`
was the one that does **not** name projection indexes; it prefixes this subsystem's own sidecar indexes.

**Migration:** rename the call, the section and the type. The core
`Excalibur.EventSourcing.Projections.ProjectionOptions` is untouched.


### Fixed — rebuild validation reported an existing projection index as missing

`ProjectionRebuildManager.ValidateRebuildAsync` composed the projection's index name from
`ProjectionOptions.IndexPrefix` plus the lowercased type name. The store composes it from a *different*
settings object — `ElasticSearchProjectionStoreOptions.Index`, through
`ElasticSearchProjectionIndexConvention` — including `IndexName` when one is set, which validation
ignored entirely.

Both prefixes default to `projections`, so the two agreed out of the box and diverged the moment either
was set, including by the framework's own documented example. The result was a confident, reassuring,
wrong answer about a consumer's read model — *"Index 'projections-ordersummary' does not exist. A rebuild
will create a new index."* — with no exception and no error log.

Validation now calls the same naming function the store calls, against the same named options instance,
so the two cannot disagree. Six sibling sites that compose this subsystem's own sidecar index names from
`ProjectionOptions.IndexPrefix` are unchanged; that was always a legitimate use of a subsystem prefix,
and the projection's own index was the only name taken from the wrong source.

### Changed — `ProjectionRebuildManager` is internal

Consumers reach rebuilds through the public `IProjectionRebuildManager`, which is unchanged; nothing
outside the package named the implementation. Per the internal-first standard it is now `internal
sealed`, which removes seven entries from the public API surface.

**Migration:** if you constructed `ProjectionRebuildManager` directly, resolve `IProjectionRebuildManager`
from the container instead.


### Fixed — the slow-inline-projection warning is now emitted, with a per-projection threshold

Two public settings promised a warning when an inline projection ran long, and **neither was read by any
production code**: the global `EventNotificationOptions.InlineProjectionWarningThreshold` and the
per-projection `ProjectionOptions.WarningThreshold` reached through `WithOptions`. The global one was
even validated at startup, so a host was told its value was in range and then nothing used it. An event
ID for the warning was reserved and never emitted.

`InlineProjectionProcessor` now times each projection's apply and warns when it exceeds its threshold,
preferring the per-projection value and falling back to the global one — so one slow projection no longer
forces every other projection's threshold up. The message names the projection, both durations, and the
two ways to act on it. Timing goes through `TimeProvider`, so it is deterministic under test.

### Removed — `IProjectionBuilder<T>.WithStore<TStore>()`

It recorded a `Type` that **nothing ever read**. Every store resolution in the subsystem was, and
remains, the plain `IProjectionStore<TProjection>` the container resolves — so a consumer who called it
to escape a wrong default silently kept the default. Its documentation promised the opposite.

Nothing replaces it, because nothing needs to: `IProjectionStore<T>` is registered per projection type
already, which is how every provider binds a store. Choosing between two registrations for the *same*
projection type is what keyed services are for.


### Added — an in-memory projection store, so a first projection runs without a cluster

`services.AddInMemoryProjectionStore<TProjection>()` registers an `IProjectionStore<TProjection>` backed
by a dictionary. It answers the same filter grammar the remote stores answer — equality, `neq`, `gt`,
`gte`, `lt`, `lte`, `in`, `contains` — through the same `FilterParser`, and honours `QueryOptions`
skip, take, ordering and direction, so a test written against it says something about the store that
replaces it.

It exists because the documented projections Quick Start could not run: nothing in it registered a
projection store, no in-memory store shipped, and four separate trees in this repository had each
hand-written one. The Quick Start now shows both registrations and says why there are two.

Registered as a **singleton** deliberately: a scoped in-memory store discards its contents at the end of
each request, which is indistinguishable from a projection that never advanced.

**It is not for production and not tenant-confined**, and it presents no tenant-scoping capability, which
is how the `IProjectionStore<T>` contract says an unconfined store declares itself — a multi-tenant
host's capability requirement will refuse it, which is the intended outcome.

### Fixed — a sample registered two projections and no store

`samples/09-advanced/cdc/CdcJobQuartz` folded two projections into nothing: it had no projection store
of any kind, so its first save threw after the events were already durable. Found by the new startup
check on its first run.


### Added — a projection registered with nowhere to store it now stops the host at startup

A stored projection takes two registrations: `AddProjection<T>()` says what it folds, and a provider's
`Add<T>()` says where it is stored. Nothing connected them, so omitting the second produced a projection
that folds into nothing — surfacing for an inline projection as a resolution failure on the first save,
*after* the events were durable, wrapped in advice to rebuild from the event stream, which is the wrong
remedy when the fix is one registration line; and for an async projection inside a background host, where
nobody was looking.

Every `AddProjection<T>()` now also registers a probe, closed over the projection type so the check needs
no reflection and stays AOT-safe, and a startup validator that names every projection missing a store and
tells the reader which registration to add. A projection declared `.Ephemeral()` is skipped, because it is
rebuilt on demand and never stored. The probe resolves the store **in a scope**, since projection stores
are registered scoped and resolving one from the root provider throws wherever scope validation is on.

This is not opt-in: a projection with no store is wrong on every host.


### Changed — index provisioning raises when it fails, instead of serving an index that is not there

`ElasticSearchProjectionStore` logged a warning and carried on when it could not create its index; the
repository base discarded the create response entirely. In both cases the first write then auto-created the
index with a dynamically inferred mapping, silently discarding the declared mapping, the projection position
field, and the configured shard, replica and refresh settings — while the system reported healthy. Both now
throw `InvalidOperationException`, matching what first-party provisioning APIs do. A create refused because
the index already exists is not treated as a failure, so two instances racing at startup both proceed.

The repository base also tested the wrong property of the index-exists response, which could skip
provisioning rather than perform it.

`OpenSearchProjectionStore` discarded its create response the same way. That was only observable when the
consumer supplied their own `IOpenSearchClient`, because the client the store builds for itself is
configured to throw; the supplied-client path is now explicit rather than dependent on client settings.

**Migration:** a startup that was silently running against an auto-created index will now fail at the first
operation. The exception message carries the server's own reason — a rejected setting, a missing permission,
or an unreachable cluster. Set `Index.CreateIndexOnInitialize = false` if the index is provisioned outside
the application.

### Changed — a repository no longer has to write two overrides to provision its index

`ElasticRepositoryBase<TDocument>.InitializeIndexAsync` was `abstract` and the framework never called it:
`InitializeAsync`, the member the registered initializer set awaits, was a no-op. Every repository therefore
had to implement the abstract member *and* override `InitializeAsync` to forward to it, and omitting the
forward silently skipped index creation. `InitializeAsync` now calls `InitializeIndexAsync`, and
`InitializeIndexAsync` is `virtual` and does nothing by default — which is correct for a repository reading
an index a projection store owns.

**Migration:** existing overrides keep compiling and keep working. A forwarding `InitializeAsync` override
is now redundant and can be deleted. A repository that overrode only `InitializeIndexAsync` will now have it
invoked at startup, which is what it was written to do.

### Fixed — a configured index-mapping convention made exact match and sort return nothing

`ElasticSearchProjectionStore` built its query-side field table from a `static` member, so the table could
not read the instance options that carry `IndexMappingConvention` — while the index itself was created from
the same mapping *after* the convention had transformed it. A consumer who set the convention to the
text-plus-keyword form its own documentation advertises therefore got an index whose string fields are
`text`, and a query layer that classified them from the pre-convention `keyword` and omitted the `.keyword`
sub-field. Exact match and sort then addressed a field that does not exist and **matched nothing** rather
than failing.

The mapping is now composed once per store instance and the field table is derived from that same object,
so a transform applied to one reaches the other by construction. No API changed.


### Added — one call registers an Elasticsearch repository and every interface it implements

`services.AddElasticRepository<TDocument, TRepository>()` registers the concrete repository plus
`IElasticRepositoryBase<TDocument>`, `IElasticRepositoryBaseQuery<TDocument>` and `IInitializeElasticIndex`
against one shared singleton, replacing the four hand-written registrations that were previously required
when consumers injected the framework interfaces directly. `AddRepository<TInterface, TImplementation>()`
is unchanged and remains the right call when consumers inject a repository interface you declare yourself.

Pass a `ServiceLifetime` to register a scoped or transient repository. The repository and both framework
interfaces take that lifetime; index initialization still runs, but through a separate singleton instance,
because the initializer set is enumerated once from the root. A repository that injects a scoped
dependency therefore cannot be registered this way — the container rejects the singleton initializer at
start-up and names the scoped dependency, rather than leaving the index uninitialized.

### Fixed — only the first Elasticsearch repository's index was ever created

`AddRepository<TInterface, TImplementation>()` registered the index initializer with `TryAddSingleton`,
which matches on the service type alone. `IInitializeElasticIndex` is consumed as a set, so the second and
every later repository registered this way was discarded: `InitializeElasticsearchIndexesAsync` created the
first repository's index and silently skipped the rest. A host with one repository was unaffected, which
is why this held — the first index existed, and the missing ones surfaced later as writes against an index
Elasticsearch had auto-created with dynamic mappings instead of the configured ones.

The registration now uses `TryAddEnumerable`, which de-duplicates on the implementation type, so every
repository contributes its initializer and registering one twice still yields one.

### Fixed — the outbox reported its background drain as enabled in hosts that had none

`AddOutbox(...)` produced options whose `EnableBackgroundProcessing` read `true` by default, while that
registration route registers no `OutboxBackgroundService` and nothing on it read the flag. A consumer
staging messages and then checking whether something was draining them was told yes by the only property
that answers the question. Rows accumulated, nothing published them, and the configuration surface
asserted the opposite — a message accepted for delivery and never delivered, with nothing downstream
learning otherwise.

The option now defaults to **off**. The background drain was always opt-in and remains so: a host starts
it with `EnableBackgroundProcessing()` on the outbox builder, or with `AddOutboxHostedService()`. Because
the builder call sets the flag and registers the hosted service in the same act, the reported value and
the registration can no longer disagree.

**To upgrade:** no host changes behaviour — the drain was already absent on that route, so the only
difference is that a property which lied now tells the truth. A consumer that *relied on reading* `true`
to infer a drain was running was being misled and should call one of the two opt-ins explicitly. Note that
either opt-in additionally requires you to supply an `IOutboxPublisher`, for which this framework provides
no registration.

### Changed (breaking) â a CDC checkpoint save now reports whether it actually saved

`ICdcStateStore.SavePositionAsync` returned `Task`. Two of the shipped providers can decline to write:
PostgreSQL refuses to move a checkpoint backwards and did so **silently**, and Firestore refuses by
throwing a provider-specific exception. A caller awaiting a bare `Task` could not tell a refusal from a
write â the method returned normally in both cases â so a consumer could believe its progress was durable
when the store had deliberately kept an older position. Three providers meanwhile wrote unconditionally.
One signature, three different postconditions, and nothing in the contract said which one you had.

It now returns `Task<CdcPositionSaveOutcome>`:

- `Advanced` â the checkpoint holds the position you passed. **Test for this by name.**
- `RefusedAsStale` â the store compared both positions and kept its own, which is later than yours.
  Another writer is ahead of you on this consumer id.
- `Contended` â the store could not complete the write because of concurrent activity and decided
  nothing. Treat it as not applied; the next checkpoint supersedes it.
- `Unknown` â the zero value, so an unassigned or defaulted result can never read as success.

**To upgrade:** a caller that ignored the result still compiles. A caller that needs to know its progress
is durable should branch on `Advanced` rather than on the absence of an exception. Decide success by
testing for `Advanced` explicitly, never by excluding the refusals â that way any outcome added later
starts out as a failure rather than silently as a success.

Firestore's transport exception no longer crosses the abstraction either: transaction contention surfaced
as a raw gRPC `RpcException` out of `SavePositionAsync`, so handling a contended checkpoint meant catching
a Grpc.Core type. It is now reported as `Contended`.

`IPostgresCdcStateStore.SavePositionAsync` returns the same outcome, for the same reason.


### Fixed — a saga save that lost the write race threw a gRPC exception instead of a concurrency conflict

`FirestoreSagaStore.SaveAsync` runs its version check and its write inside one Firestore transaction, and
the client retries that transaction on contention. When those retries were spent the failure arrived at
the caller as a raw `Grpc.Core.RpcException` carrying status `ABORTED`, while the same store rejects a
losing writer on the version-gated path with `ConcurrencyException`. One lost race, two unrelated
exception types, and the transport one obliged a consumer to reference Grpc.Core to tell "somebody else
got there first" apart from "the store is broken".

Contention is now reported as `ConcurrencyException`, carrying the expected and the current version, as
every other saga provider already did. Only `ABORTED` is translated: the remaining statuses the provider
treats as transient — `UNAVAILABLE`, `DEADLINE_EXCEEDED`, `RESOURCE_EXHAUSTED`, `INTERNAL` — mean no
version race took place, so they continue to surface rather than inviting a reload that cannot help.

**To upgrade:** a caller that already handles `ConcurrencyException` from a saga save needs no change and
now gets that handling on the contention path too. A caller that was catching `RpcException` around
`SaveAsync` to detect contention should catch `ConcurrencyException` instead and may drop its Grpc.Core
reference.

## [10.0.0-alpha.15] - 2026-10-10

### Fixed — a projection rebuild silently failed to reset view positions, on every provider

`MaterializedViewProcessor.RebuildAsync` cleared each view's checkpoint by **advancing** it to zero.
Every store enforces the advance monotonically and server-side — SQL Server and PostgreSQL by a
greater-than predicate, MongoDB by `$max`, Elasticsearch and OpenSearch by document versioning — so a
write of zero against an existing checkpoint was refused by design. `SavePositionAsync` returned
`ValueTask`, so the refusal was unobservable, every store then logged a successful save, and the rebuild
reported completion. Measured against real Elasticsearch, the write answers HTTP 409 and the stored
position is unchanged.

The monotonic guard is correct and is unchanged: a delayed or retried write must not rewind a checkpoint,
or the projection replays events it has already applied.

**Breaking, `IMaterializedViewStore`.** Lowering a checkpoint is a different operation from advancing one,
so it is now a different member rather than a flag on the advance:

- `SavePositionAsync` returns `ViewPositionSaveOutcome` (`Advanced` / `RefusedAsStale`) instead of
  `ValueTask`. An operation that can decline to act now says so in its signature. A refusal is a normal
  outcome — for a writer that lost a race it is the guard working — and callers may discard it.
- `ResetPositionAsync` is new, unconditional, and **clears** the checkpoint rather than storing zero.
  `GetPositionAsync` already reports `null` for a view with no checkpoint, and a stored zero would be
  indistinguishable from a view legitimately checkpointed at position zero. Resetting an absent checkpoint
  is success, so it is safe to repeat.

If you implement `IMaterializedViewStore` yourself, both members must be supplied. If you only call it,
the advance now returns a value you may ignore.

### Fixed — on Elasticsearch and OpenSearch the position was its own document version, so a reset blocked the next advance

The first repair above used the view position as the document's **external version**, which refuses a
lower value. That cannot express a reset, and it does not survive one either: a delete does not forget a
version, it increments it and retains a tombstone, so a low advance stayed refused even after the document
was removed — `"current version [4000002] is higher than the one provided [1]"`, measured on both engines,
and unaffected by `index.gc_deletes`.

External versioning exists to mirror a monotonic version owned by an external system, and a projection
checkpoint must be resettable, so it was the wrong mechanism and both defects were symptoms of that one
mismatch. The monotonic comparison now runs in a server-side script under normal internal versioning. The
behaviour is unchanged for the three non-search providers, and no consumer API changes beyond the entry
above.

### Fixed — projection lag reported "nothing is behind" when it could not measure lag at all

`IProjectionLagReadModel.GetLagAsync` returned an empty list when no event-store head source was
registered, which was indistinguishable from "no subscription is behind". The dashboard's
`GET {prefix}/api/projections/lag` then served `configured: true` with an empty `streams` array — which a
monitoring UI renders as every projection caught up. The `configured` field was documented as "true when
an event-store head source is available" but was set true whenever the read model merely resolved.

**Breaking, `IProjectionLagReadModel`.** `GetLagAsync` returns `ProjectionLagReport` instead of
`IReadOnlyList<ProjectionLag>`. Its `Availability` distinguishes `Measured` from `NoHeadSource`, so an
empty result now means one or the other and never both. It still does not throw — a missing head source is
a host configuration gap, not a runtime fault — it simply no longer degrades silently. The dashboard
derives `configured` from the availability, so that field now means what its documentation always claimed.

The lag type also now names the guarantee it depends on: subtracting a checkpoint from a head is an event
*count* only because committed global positions are dense, which is guaranteed elsewhere and was
referenced from neither the interface nor the record.


### Fixed — the shipped `IdentityMap` table could not store the identifiers its own columns allow

`Excalibur.Data.IdentityMap.SqlServer` declared `PK_IdentityMap` as a **clustered** primary key over
`(ExternalSystem, ExternalId, AggregateType)`. Those columns total 1280 bytes and SQL Server caps a
clustered index key at 900, so `CREATE TABLE` succeeded with only a warning and the table then rejected
any row whose three key values exceeded roughly 450 characters combined — failing on first write rather
than at deployment. The key is now `NONCLUSTERED`, where the limit is 1700 bytes, and the table is
clustered on `(ExternalSystem, ExternalId)` (768 bytes), which is also the order the resolver looks rows
up in. Uniqueness is unchanged.

This affects every published version up to and including `10.0.0-alpha.14`, and because it is a schema
change an **existing table needs a migration** — it is in the known-issues page, with the exact statements,
verified against a populated table. The same correction is applied to the package README, the
documentation site and the sample setup scripts, since those are DDL a consumer runs against their own
database.

### Changed — read this before upgrading if you map an event-sourcing health check to a readiness probe

**The health checks named for the event store and the snapshot store now actually read those stores.**
Previously, registering SQL Server or PostgreSQL event sourcing with health checks enabled produced two
checks named `sqlserver-event-store` / `sqlserver-snapshot-store` (and the PostgreSQL equivalents) that
were the stock database connectivity probe: they opened a connection and asked nothing about the store.
A deployment whose event-store table was missing a column the read path binds therefore reported
**Healthy** while every aggregate load failed. Both names now resolve to probes that issue a real read,
so a table that is absent — or present but missing a column the provider's read statement binds — is
reported as **Unhealthy**.

**Why this can change your deployment's behaviour even though the new answer is the more correct one.**
If your schema is already current, nothing changes. If your schema is stale, a check that previously
reported Healthy will now report Unhealthy, and an orchestrator configured to withhold traffic or
restart on readiness failure will act on it. That is the signal working as intended, but it is a change
in observable behaviour on a published surface, so: **apply any outstanding schema migrations before
upgrading**, or confirm the new checks report Healthy in a non-production environment first. The
configured check names (`EventStoreHealthCheckName`, `SnapshotStoreHealthCheckName`) are unchanged and
still mean what they say, so no probe configuration needs editing.

Two further corrections to the same checks:

- **Cancellation is no longer reported as a fault.** A probe cancelled because the host is shutting down
  previously surfaced as Unhealthy, which raised an alarm for a clean shutdown during a rolling deploy.
  Cancellation now propagates instead.
- **An unprobeable store reports `Degraded`, not `Unhealthy`.** Under tenant sharding a health check runs
  with no ambient tenant, so no shard is resolvable unless a default is configured. That is a
  configuration state rather than a store fault; reporting it as Unhealthy marked a working store broken,
  and reporting it as Healthy would have claimed a verification that never happened. The description says
  explicitly that nothing about the schema was verified.

### Fixed — a materialized-view refresh that failed forever reported healthy

The materialized-view refresh service logged a give-up after exhausting its retries and recorded nothing,
while the materialized-view health check derives its whole verdict from those recorded outcomes. With
nothing writing to them, the staleness and failure-rate signals were both zero by construction, so the
check could only ever report Healthy: a projection that had been failing for hours was indistinguishable
from one that had just succeeded. Each catch-up now records its outcome, so a stalled projection becomes
visible through the health check and the published metrics. A host shutdown is deliberately not counted
as a refresh failure, so the failure rate is not inflated by every deploy.

**Known gap, stated rather than implied:** a stale view still reports `Degraded` rather than `Unhealthy`,
and most readiness mappings treat Degraded as serving. The threshold at which a lagging view should take
an instance out of rotation depends on your configured refresh cadence — a cron-scheduled refresh makes
high staleness normal — so the framework does not guess it. Monitor the published staleness metric and
set your own alerting until a configurable escalation threshold ships.

## [10.0.0-alpha.14] - 2026-10-02

### Removed from the public API (breaking)

Twenty-five public members were withdrawn. They are listed because the baseline records a withdrawal
only until the next release promotes it — after that the row is gone and the removal is no longer
reconstructable from the repository, so this list is the durable record.

**The destruction predicate no longer asks a key backend.** Every overload of
`IKeyDestructionStatusProvider.IsKeyDestroyedAsync` that took a key *version* or *generation* is gone,
from the interface and from all five providers — `InMemoryKeyManagementProvider`,
`MultiRegionKeyProvider`, `AzureKeyVaultProvider`, `AwsKmsProvider`, `VaultKeyProvider`. Only the
handle-scoped overload survives, and only for attestation.

They were deleted rather than corrected because **no key backend can answer the question they asked.**
A backend tells you whether it can serve or restore material *now*; that negative covers three states —
destroyed, recoverable, and never held here — and nothing narrows it, because a backend retains nothing
about material it never held. Asking it to separate them is asking it to remember something it never had.

**Migration.** A read that needs to know whether a generation was destroyed now asks
`IKeyDestructionLedger.IsGenerationDestroyedAsync(keyGeneration, ct)`, answered from a durable record
this framework writes when it performs the destruction. The erasure stores implement it, so registering
one (`AddInMemoryErasureStore()`, `AddPostgresErasureStore()`, `AddSqlServerErasureStore()`) supplies it.
If you destroy keys through your own process, record it with
`IKeyDestructionLedger.RecordDestroyedGenerationAsync(keyGeneration, ct)` — that row is an assertion you
own, and the framework reports fields under that generation as erased on the strength of it.

**`IErasureStore.RecordKeyDestroyedAsync` gained a key-generation parameter** (3 arguments to 4), in the
interface and in both SQL stores. A destruction is recorded against the generation whose material was
destroyed, because a key handle is re-provisioned after an erasure and so cannot identify it.

**`KeyMetadata.Generation` and `SubjectKey.Generation` changed type** from `string?` to `KeyGeneration?`,
and `SubjectKey`'s constructor changed with them. `KeyGeneration` is a readonly struct whose only
entrances are a CSPRNG mint and a 32-hex parse, so a weak generation — a `"1"`, a version ordinal, a
value derived from the subject — no longer compiles at a producer. Call `.ToString()` where you need the
wire value; it is unchanged, and the envelope, the AES-GCM associated data and the database columns all
still carry the same characters.

**Seven conformance arms were removed** from `KeyManagementProviderConformanceTestKit` — the version- and
generation-scoped destruction arms. One of them *required* the defect: it asserted that a generation the
backend had never held must answer "destroyed". If you derive from that kit, those overrides should be
deleted rather than updated.

### Added

- **A deployment can declare that an aggregate type must survive an erasure.** Article 17(3) withholds the
  right to erasure to the extent processing is necessary to comply with a legal obligation, and for many
  businesses that obligation covers the customer's identity rather than only the transaction — a vehicle
  title transfer, a lien entry or a warranty is worthless without the buyer. Erasure previously tombstoned
  whole aggregates unconditionally, with no mechanism to say otherwise, so a legally-required record was
  destroyed and there was no way to stop it. `AddErasureRetention(...)` now names the aggregate types the
  law requires kept, with the Article 17(3) ground, a written justification and the retention period. An
  erasure skips those types: the record survives whole and readable, and the erasure record carries the
  retention's basis, justification and period — for every data subject appearing in that record, not only
  the one the obligation was written about.

  **Nothing changes unless you declare a retention.** A deployment that declares none erases exactly as
  before. **Declare it before the data is written**, because naming a type moves which key its personal
  fields are encrypted under, and events written earlier were encrypted under the key the erasure
  destroys. The retention unit is the aggregate type, whole — there is no field-level erasure inside a
  retained record. See
  [GDPR Erasure](https://docs.excalibur-dispatch.dev/docs/compliance/gdpr-erasure) and
  [Resolved issues](https://docs.excalibur-dispatch.dev/docs/resolved-issues).

- **`RebuildAtPositionAsync` — the write a whole-stream rebuild is entitled to make.** A rebuild that has
  replayed an entire stream knows the position it reached; it previously had no way to record that, so the
  only available write was one that adopted whatever the row already claimed. The new method states the
  position explicitly, which is what lets a rebuild refuse a row it cannot place rather than guess.

- **The legal-hold expiration sweep reports what it did, by outcome.** Counts are emitted per outcome
  rather than as a single total, so a sweep that released nothing is distinguishable from one that was
  never scheduled.

### Changed

- **BREAKING — the crypto-shredding key lookup takes a retention scope.** Keeping a retained record
  readable after its data subject is erased means its personal fields cannot share the key the erasure
  destroys, so the key is now selected by subject *and* scope. `ISubjectKeyManager.GetOrCreateKeyAsync` and
  `IFieldEncryptor.EncryptAsync` each gained a `RetentionScope` parameter,
  `SubjectFieldCryptor.EncryptFieldsAsync` gained a nullable aggregate-type parameter, and
  `EventStoreErasureContributor`'s two constructors were replaced by one ending in a required
  `IErasureRetentionRegistry?` — the defaulted overloads let a call site acquire retention-blind
  tombstoning by saying nothing, which fails toward destruction.

  **Every one is a compile error, and only for code written against those types.** A host that registers
  through `AddCryptoShredding()` and `AddGdprErasure(...)` is unaffected; the read path
  (`DecryptAsync`, `DecryptFieldsAsync`) is unchanged, because an envelope records which key protects it.
  See [Crypto-shredding takes a retention scope](https://docs.excalibur-dispatch.dev/docs/migration/crypto-shredding-retention-scope).

- **BREAKING — a subject-specific legal hold was invisible to every check made while an erasure ran.**
  `ILegalHoldService.CheckHoldsAsync` hashes the identifier it is given. The erasure path retains only the
  hashed subject id — the raw value is deliberately not kept, because keeping it would defeat the erasure —
  so every execute-time check handed an already-hashed value to a method that hashed it again, and queried
  for a double hash against holds stored under a single one. The hash is not idempotent, so the two could
  never match: a hold placed at any point after the erasure request was recorded was never observed, and
  the keys were destroyed. A hold placed *before* the request was always caught, which is why this
  survived. `ILegalHoldService` now also exposes `CheckHoldsByHashAsync`, which does not re-hash, and both
  members share one query path so they cannot disagree.
  - **Migration:** if you implement `ILegalHoldService`, implement the new member — it takes the stored
    hash and a tenant, and must not hash its input. If you *call* the service and hold only a hash, call
    `CheckHoldsByHashAsync`; `CheckHoldsAsync` is correct only for a raw identifier. The hash depth is now
    in the method name, so the mistake is visible at the call site.

- **BREAKING — a saga's replay identity is the delivery's message id, not a value derived from the
  payload.** Deriving it from the payload made two distinct deliveries of the same content
  indistinguishable, so a legitimate retry and a genuine second message collapsed into one.
  - **Migration:** deduplication state written by an earlier version is keyed on the old derived value and
    will not match. Drain in-flight sagas before upgrading, or accept that the first delivery after the
    upgrade is treated as new.

### Fixed

- **BREAKING — a category-scoped erasure erased everything, and reported success.** An erasure submitted
  with `Scope = ErasureScope.Selective` was executed as a full erasure: the data subject's key destroyed
  and every event of every mapped aggregate tombstoned. The `DataCategories` you were **required** to
  supply were validated, persisted and placed on the certificate, and no erasure step ever read them. The
  result reported success and the certificate read `Completed`. A `Selective` request now refuses and
  reports the erasure as not completed, so the obligation stays open rather than being falsely discharged.

  **This is breaking and it is deliberate**: a request that previously "succeeded" by destroying more than
  it was asked to now fails loudly. If you used `Selective`, see
  [Known issues](https://docs.excalibur-dispatch.dev/docs/known-issues) — the destruction is irreversible
  and the actionable step is auditing which aggregate types your mapping returned.

- **A legal hold that retained only some data categories was treated as no hold at all.** The framework
  decided whether to proceed by reading one derived condition meaning *"holds exist and none exempts a
  category"*, so a hold that **did** name exempt categories was indistinguishable from no hold. The
  erasure ran, destroying the categories a legal basis had been asserted to retain, and reported success.
  A partially-blocking hold now stops the erasure **before** the subject's key is destroyed — which is the
  only point at which it can be stopped, because that key is scoped to the subject rather than to a
  category — and names the retained categories in the refusal.

  **Reachable only if you implement `ILegalHoldService` yourself.** Neither shipped hold service can
  produce a partial result, so a deployment on ours was never exposed. It is listed because the mode was
  **advertised**: the interface and the partial-result factory are both public and documented as working.

- **A legal hold arriving while an erasure was destroying keys could not stop it.** The hold was checked
  once, immediately after the erasure claimed the request, and the first irreversible key destruction
  happens after the whole key-discovery pass — minutes later. Nothing in between re-read the hold store.
  The hold is now re-checked before **every** key destruction, so a hold that arrives mid-pass stops the
  destruction at the next key, the request cannot be reported `Completed`, and the number of keys already
  destroyed is recorded for an auditor. The window is one key wide rather than the whole pass; it is not
  zero and cannot be, because the hold lives in this framework's store while the destruction happens at
  an external key manager that cannot roll back. The compliance architecture notes record the consumer
  obligation that follows.

- **A request holding two erasure certificates broke its own certificate lookup, permanently.** Both SQL
  providers read the per-request certificate with a single-row query, while the schema keys uniqueness on
  the certificate id and indexes the request id non-uniquely. A second certificate — which the
  partial-completion and completion paths can both legitimately issue — made every later lookup throw, so
  two signed documents were stored and neither was retrievable. The lookup is now total and ordered and
  resolves to the current certificate; both documents remain retrievable by their own id.

- **Projections: twelve corrections to recovery, rebuild, and the diagnostics around them.** A row
  carrying no usable position is refused rather than adopted, and an unreadable position no longer reads
  as a completed fold. Recovering an aggregate with no events writes nothing instead of the initial state.
  An erased aggregate's recovery is numbered from its tombstones rather than from nothing. A rebuild no
  longer recreates a row an erasure deleted, and no longer retries five times to reach a refusal it cannot
  pass. Several failure messages named remedies that could not work; those now name the path that applies.

- **Event sourcing: a concurrency conflict reports a version only when the store measured one**, Redis
  retry recognition covers a bounded set of markers rather than a single one, and a retried save no longer
  republishes the payloads of a stream that was erased.

- **Two shipped schemas were missing columns the code writes.** A consumer who had already provisioned
  could never get them: provisioning is guarded by an existence check, so on an existing database it sees
  the table, skips, and the column is never added — failing on the consumer's database and never on ours.
  Migrations now ship for the legal-hold release-reason and version columns on both PostgreSQL and SQL
  Server. Both are idempotent and safe to re-run.


## [10.0.0-alpha.13] - 2026-09-28

What shipped in this pre-release, relative to `10.0.0-alpha.12`. **BREAKING** marks a change that will
not compile, or that changes behaviour silently; this line is pre-RC, so they are frequent and are the
first thing to read. Everything needing action from you is in **Before you upgrade** below, with the
migration page for each, and is also collected on the
[What's New](https://docs.excalibur-dispatch.dev/docs/whats-new) page.

This release is mostly one theme: **where the framework used to report success without having done the
thing, it now either does it or tells you it could not.** That is why so much of it reads as Fixed
rather than Added.

### Known Issues

Defects classified as affecting this pre-release, and the action each one requires of you, are on the
[Known issues](https://docs.excalibur-dispatch.dev/docs/known-issues) page. They are kept there and
**not repeated here**, so the two cannot drift apart. That list reflects what we have classified, not
everything that exists — the page states the limits of that claim.

### Before you upgrade

Three changes need a decision from you, and one is a mechanical rename. Each has a migration page.

| change | who is affected | page |
|---|---|---|
| The `default` pipeline profile no longer seats any middleware | hosts that register an `IOutboxStore` but never call `UseOutbox()`; hosts relying on the default timeout or on tenant identity being resolved for every message | [The default pipeline no longer seats middleware](https://docs.excalibur-dispatch.dev/docs/migration/default-pipeline-is-empty) |
| Global-stream reads stop at the first gap | anyone consuming the global event stream — a permanently absent position now **stalls** a subscriber instead of being skipped past | [Global-stream reads stop at gaps](https://docs.excalibur-dispatch.dev/docs/migration/global-stream-reads-stop-at-gaps) |
| Ten new schema scripts across the event-sourcing and compliance packages | anyone on SQL Server, PostgreSQL, Oracle or SQLite | [Migrations](https://docs.excalibur-dispatch.dev/docs/event-sourcing/migrations) |
| **BREAKING** `IEventStoreArchive.DeleteEventsUpToVersionAsync` renamed to `TombstoneArchivedEventsUpToVersionAsync`, and the SQL Server and PostgreSQL `DeleteEventsUpToVersionRequest` types renamed to `TombstoneArchivedEventsRequest` | anyone who implemented `IEventStoreArchive` or called the archive members. Signatures are identical, so it is a find-and-replace. The operation clears an event payload and keeps its row, which the old name misdescribed | [Archive tombstoning renamed](https://docs.excalibur-dispatch.dev/docs/migration/archive-tombstoning-renamed) |

### Changed

**Projections**

- **BREAKING: a projection's position now has three states, not two.** A row carrying no position was
  one value meaning two incompatible things, and a positioned writer has to do the **opposite** thing
  with each. A complete fold over a prefix that has no global number is safe to adopt. A position
  **destroyed** by an unconditional write is not — adopting it makes the row assert a prefix it does
  not hold, and every event below that position is then silently absent from your read model while the
  row claims otherwise.

  | Old | Replaced by |
  |---|---|
  | a nullable position, where null meant both "never numbered" and "overwritten" | `ProjectionPosition`: `Positioned(P)` / `Unnumbered` / `Unplaceable`, one canonical encoding so eight providers cannot quietly disagree |
  | `UpsertAsync`, documented in full as "Creates or updates a projection" | unchanged in signature, but it now **states** that it leaves the row unplaceable and that a positioned client must not use it |
  | *(no way to say "complete fold, no number")* | `IPositionedProjectionStore.UpsertUnnumberedAsync` |
  | `ProjectionAdvanceOutcome` with a catch-all arm in `IsSettled` | adds `Unplaceable`; the catch-all is **deleted**, so a future outcome is a compile error rather than a silent fall-through into retry-forever |

  `ProjectionPosition.Value` **throws** rather than hand back a coordinate for a state that has none.
  **No migration is needed on the relational stores** — the column is already `BIGINT`.

**Pipeline**

- **BREAKING: `AddDispatch()` no longer seats middleware on the `default` profile.** It used to seat
  `TenantIdentityMiddleware`, `TimeoutMiddleware`, `MetricsLoggingMiddleware` and
  `OutboxStagingMiddleware`. The `default` profile is now empty; a host that configures nothing
  dispatches and does nothing else. All four are still **registered**, so naming any of them on a
  pipeline resolves without extra work — what changed is what runs by default, not what is available.
  The affected population is narrow and the migration page opens with a table you can check yourself
  against.

**Event sourcing**

- **BREAKING: a read of the global event stream returns only the contiguous run from your position**,
  and stops at the first missing position. Previously it returned whatever the query found. The trade
  is stated rather than discovered: a permanently absent position now **stalls** a subscriber instead
  of skipping past it. That is the correct direction — a stall is loud, a skipped event is silent and
  unrecoverable — but it is a behaviour change you must be able to recognise, which is what the
  migration page is for. `ReadByEventTypeAsync` passes through unfiltered and says why: a type-filtered
  stream is sparse by construction, so a gap there carries no information.
- **Global positions are allocated inside the appending transaction**, from a singleton counter row,
  rather than from `IDENTITY`/`SERIAL` — which hands out the number *before* commit. Committed
  positions are now always a contiguous prefix `1..k`. Schema, stores and conformance arms across SQL
  Server, PostgreSQL, Oracle, SQLite and in-memory.

### Added

- **`RefoldAtPositionAsync`** — rewriting a projection when the events beneath it changed, with the
  advance-vs-refold rule pinned rather than left to each caller.
- **An erasure certificate can now report a partial erasure as partial**, rather than reporting
  `Completed` or nothing. Writing the certificate cannot fail the erasure it is evidence of.
- **Ten schema scripts**: subscription-checkpoint schema for SQL Server, PostgreSQL, Oracle and SQLite;
  projection last-applied-position for SQL Server and PostgreSQL; the erasure-execution claim lease and
  the certificate's unreached-data column for the compliance stores; and
  `012_BackfillGapsLeftByLegacyArchival.sql` for SQL Server. **Step 2 of 012 ships commented out
  deliberately** — it is content you apply by hand to your own system of record.

### Fixed

Each of these was a disclosed defect on the [Known issues](https://docs.excalibur-dispatch.dev/docs/known-issues)
page. That page now names this release against each one, and says where we have **not** got a test that
would catch a regression — two of the entries below are in that position and say so.

**Event sourcing**

- **A subscriber reading the global event stream could permanently skip a committed event.** See the
  breaking entries above — this is what the allocation and contiguous-read changes are for. **Needs a
  migration.**
- **An append that was committed could be reported as a conflict, and the documented reload-and-retry
  then wrote the event twice.** The store re-reads the events table by the batch's client-generated
  event ids before classifying a failure, and reports success when the rows are durably there. **SQL
  Server only** — PostgreSQL and Oracle have no equivalent reconciliation — and **no test exercises it**,
  so treat it as present but unverified.
- **A gap-truncated read was treated as end-of-stream by two callers.**

**Projections**

- **A rebuild or recovery folded nothing at all for any projection using `WhenHandledBy`.**
- **A rebuild wrote one document under the projection type name**, a key no reader queries.
- **An event routed to a lagging override id was never delivered to it, permanently.**
- **The conditional write enforced the position and had no opinion on double-folding**, so a projection
  could hold a truthful position over wrong state. The override path now carries its own already-folded
  gate.
- **Every projection write failed on MongoDB.** The store handed the driver a `DateTimeOffset`, which
  BSON cannot represent and the driver refuses to guess at, so every upsert threw. It now converts
  first. **No test exercises this write path** — an arm needs a live MongoDB — so this one is present
  but unverified by us. The original failure was loud, so you will know either way.
- **A negative position is refused once** rather than defended in four places out of eight.

**Compliance**

- **An erasure reported `Completed` while every read model still held the subject's data.** It now
  reports **partial**, and the certificate carries a list of what the erasure did not reach, separate
  from data lawfully retained and never mixed with it. **The underlying gap is unchanged and is still
  disclosed:** erasure does not reach read models, and clearing them remains your step.
- **`ReapplyAsync` could not produce a row for an aggregate whose every event was a tombstone**, which
  is exactly the fully-erased case it existed to serve. It now skips tombstones structurally and writes
  the empty state.
- **GDPR data-portability and subject-access requests reported success having done nothing.** The fix is
  a deliberate breaking change rather than a silent repair: the built-in exporter now **refuses** with an
  error naming the remedy, and `AutoFulfill` is **removed** so a request can only become `Fulfilled`
  through an explicit call recording an act you actually performed.

**Pipeline**

- **The startup check meant to refuse a mis-ordered tenant pipeline could never fire.** It read the
  capability from the pipeline entry rather than from the type the entry represents, so three layers of
  wrapping hid it. The rule now has its own seam and is exercised through a real container.


## [10.0.0-alpha.12] - 2026-09-24

What shipped in this pre-release, relative to `10.0.0-alpha.11`. **BREAKING** marks a change that will not compile, or that
changes behaviour silently; this line is pre-RC, so they are frequent and are the first thing to read.
Anything needing action from you is also collected under **Before you upgrade** on the
[What's New](https://docs.excalibur-dispatch.dev/docs/whats-new) page.

### Licensing

**Licensing.** As of 10.0.0-alpha.12 the licence set is Excalibur License 1.1 OR AGPL-3.0-or-later OR SSPL-1.0. Apache-2.0 was part of the set up to and including 10.0.0-alpha.11 and is not offered in alpha.12 or any later version. Each package declares its licence as a bundled file, so the `LICENSE` inside the version you installed is the authoritative statement of terms for that version. Packages built from the current source additionally bundle `licenses/LICENSE-APACHE-2.0.txt` as a third-party attribution, for code adapted from the Apache-2.0 licensed CloudEvents C# SDK; it is an attribution and not an addition to the licence set, and the bundled `LICENSE` remains the statement of the terms you may choose from.

### Known Issues

Defects classified as affecting this pre-release, and the action each one requires of you, are on the
[Known issues](https://docs.excalibur-dispatch.dev/docs/known-issues) page. They are kept there and
**not repeated here**, so the two cannot drift apart. That list reflects what we have classified, not
everything that exists — the page states the limits of that claim.

### Security

- **`Excalibur.Outbox.Marten` declared Marten 9.12.0, which carries a CVSS 9.1 SQL-injection advisory.**
  Every published version of that package declares it. Upgrade the Marten reference, or pin it yourself.
- **BREAKING: a 401 or 403 body no longer names the policy, role or permission that refused you.**
  `AspNetCoreAuthorizationMiddleware`, the A3 path, and `DispatchProblemDetails.ForForbidden/ForUnauthorized`
  now return a constant `Detail`; the specific reason is logged at `Warning` with the correlation id.
  Disclosing your authorization vocabulary to an unauthenticated caller is reconnaissance value (CWE-200).
  **What to do:** if anything branches on the text of `ProblemDetails.Detail`, move it to the log, or to
  the status code and `Title`, which are unchanged. `ForForbidden`/`ForUnauthorized` keep their `reason`
  parameter and expose it on a non-serialized `DiagnosticReason` for you to log.
- **Trace baggage is copied default-deny.** W3C baggage is no longer propagated wholesale; an allowlist
  is validated at startup.

### Added

- **`ITenantContext` is a first-class read.** The ambient tenant is resolvable directly rather than
  through a shadow contract, and resolution follows a stated precedence instead of whichever package
  registered last.
- **Opt-in bound on consecutive transient CDC failures.** `MaxConsecutiveTransientFailures` stops a
  streaming processor after N failures without progress; exhaustion stops **without** writing a position.
- **Background execution gains an exception-behaviour policy** — see the breaking entry under Changed.
- **IBM MQ gains a real connection provider and queue abstractions**, and MQTT sessions are durable.

### Changed

**Authorization (A3)**

- **BREAKING: `IActivityGroupStore` requires a tenant on every member, and the estate-wide delete is gone.**

  | Old | Replaced by |
  |---|---|
  | `ActivityGroupExistsAsync(name, ct)` | `ActivityGroupExistsAsync(tenantId, name, ct)` |
  | `FindActivityGroupsAsync(ct)` → `IReadOnlyDictionary<string, object>` | `FindActivityGroupsAsync(tenantId, ct)` → `IReadOnlyDictionary<string, IReadOnlyCollection<string>>` |
  | `DeleteAllActivityGroupsAsync(ct)` → `int` | **removed** — use `ReplaceAllActivityGroupsAsync(catalogue, ct)` for a full refresh, or `DeleteActivityGroupsForTenantAsync(tenantId, ct)` for one tenant |
  | `CreateActivityGroupAsync(name, activity, ct)` | `CreateActivityGroupAsync(tenantId, name, activity, ct)` |

  The reads answered across the whole estate, so one tenant's groups could satisfy another tenant's
  check. The delete emptied every tenant's groups before repopulating, leaving the catalogue truncated
  if it failed part-way. `ReplaceAllActivityGroupsAsync` swaps the whole catalogue in one step, returns
  the tenants that previously held groups, and refuses to run inside an ambient transaction.
  The SQL Server and PostgreSQL stores change with the contract.
- **BREAKING: activity-group existence checks and their cache key require a tenant.**
  `IActivityGroupService.ExistsAsync` and `AuthorizationCacheKey.ForActivityGroups()` both gain a
  leading `tenantId`.
- **BREAKING: `AuthorizationPolicy`'s `activityGroups` parameter is typed** —
  `IReadOnlyDictionary<string, IReadOnlyCollection<string>>` instead of `IDictionary<string, object>`.
- **BREAKING: `GrantKeyFormat` is removed; compose and parse grant keys through `GrantScope`.**
  `ComposeScope`, `Escape` and `Unescape` are gone. Use `new GrantScope(tenant, type, qualifier).ToString()`
  and `GrantScope.FromString(...)`; `Escape`/`Unescape` become `SegmentedKey.Escape`/`.Unescape`.
  **`SegmentedKey` lives in `Excalibur.Dispatch.Abstractions`** — add that reference if you lack it
  transitively. Key composition had more than one owner, so a hand-rolled `Split` could disagree with
  the format that wrote the key. **The stored key shape also changed**; what that means for existing
  grants is under **Before you upgrade** on the What's New page.
- **BREAKING: `Excalibur.A3.ActivityContextExtensions` is removed** (`AccessToken`, `ApplicationName`,
  `ClientAddress`, `CorrelationId`, `TenantId`, `UserId`, `Get<T>`). Use the `Excalibur.Data` accessors —
  and note their nullability changed, below.

**Results and dispositions**

- **BREAKING: `CacheHit` is removed from the result surface; read `Disposition`.** Gone are
  `IMessageResult.CacheHit`, `AuthenticationFailedResult.CacheHit`, `RateLimitExceededResult.CacheHit`
  and the `bool cacheHit` parameter on both `MessageResult.Success(...)` overloads. `IMessageResult.Disposition`
  returns `MessageDisposition` — `Handled`, `ServedFromCache` or `SuppressedAsDuplicate` — and `Success(...)`
  takes `MessageDisposition disposition = MessageDisposition.Handled`. A bool had two states where the
  pipeline produces three: a duplicate suppressed by the inbox reported `CacheHit == false`, indistinguishable
  from ordinary work. **Map `CacheHit == true` to `Disposition == ServedFromCache`**; `MessageResult.SuccessFromCache()`
  covers the common case.

**Inbox and outbox**

- **BREAKING: `IInboxStoreAdmin.MarkFailedAsync` takes the tenant explicitly and reports what it did.**
  It now takes a leading `KeyedTenantPartition` and returns `ValueTask<InboxMarkFailedOutcome>`
  (`Applied`, `EntryNotFound`, `AlreadyProcessed`, `Unknown`). The tenant came from ambient context, so
  an operator listing failures across the estate could mark an entry in a partition they did not choose;
  and zero rows affected meant either "absent" or "already processed", which no caller could tell apart.
  Existence semantics were split five/five across the ten stores — all ten now report.
  **What to do:** pass the partition you mean and switch on the outcome.
- **BREAKING: the MongoDB and Redis outbox stores no longer accept a fencing token.** The fenced
  `GetUnsentMessagesAsync`/`MarkSentAsync` overloads are removed from both; call the unfenced ones they
  keep. The stores implemented `IFencedOutboxStore` but could not honour it — the fence check and the
  mutation it guards are separate round trips — so accepting the token advertised protection that did
  not exist. A host registering leader election alongside a store lacking completion-path capabilities
  now **refuses to start** rather than running partly fenced.
- **BREAKING: `DynamoDbOutboxStreamsSubscription` takes `DynamoDbOutboxOptions` in place of a table name**,
  and **`DynamoDbStreamsSubscription<TDocument>` now requires the partition-key and sort-key attribute
  names**. A table name does not determine them, and the subscription reads change records positionally.

**Sagas**

- **BREAKING: claiming and completing a saga timeout exchanges a claim object, not a bare id.**
  `MarkDeliveredAsync(string timeoutId, ct)` is removed; pass the `ClaimedSagaTimeout` returned by
  `ClaimDueTimeoutsAsync`, which changes shape to return claims. Completing by id could not prove the
  caller still held the claim, so one worker could mark another's timeout delivered.

**Compliance and data classification**

- **BREAKING: `ControlValidationResult.IsEffective` is removed — reading it breaks, not only setting it.**
  Read `Outcome` (`ControlOutcome`: `Deficient`, `NotVerified`, `Effective`). A bool had to report a control
  nobody assessed as either effective or deficient, and both are assessments no one made.
- **BREAKING: `ControlValidationResult.EffectivenessScore` is a `ControlEffectiveness` enum**, carrying the
  old numbers as underlying values (`MechanismAbsent = 0`, `ViolationDetected = 20`, `Unverified = 40`,
  `Effective = 100`). `ControlValidationResult` also gains `IsConfigured`.
- **BREAKING: `BaseControlValidator.CreateFailureResult` requires the enum and gains `isConfigured`.** The
  old `int effectivenessScore = 0` was optional; the replacement is **required**, so a call that omitted it
  no longer compiles.
- **BREAKING: the SOC 2 report counts CRITERIA, not CONTROLS.** `CategoryStatus.ActiveControls` and
  `ControlsWithIssues` become `CriteriaEnabled`, `CriteriaAssessed` and `CriteriaWithIssues`. **The unit
  changed — this is not a mechanical rename.** An unassessed criterion used to score as not-met, lowering
  a compliance percentage on evidence nobody gathered.
- **BREAKING: `CriterionStatus` is no longer object-initializable** (the `init` accessors are gone; the
  properties remain readable) and gains `Outcome`. **`ControlSection.IsMet`, `ControlTestResult.ExceptionsFound`
  and `TestResult.ExceptionsFound` are removed** — read the criterion's outcome.
- **BREAKING: three inert properties are removed from `[Sensitive]` and `[PersonalData]`** —
  `SensitiveAttribute.EncryptionKeyPurpose`, and `ExcludeFromErrors` on both. **They never did anything:**
  no code read them, so a consumer who set one believed they had chosen a key purpose or withheld a value
  from exception details, and neither happened. Delete the assignment; there is nothing to adopt.
  **`MaskInLogs` is the property the framework does read**, on both attributes.

**Persistence and data access**

- **BREAKING: three cloud-native providers no longer expose raw text query.** `QueryAsync<TDocument>(string queryText, ...)`
  is removed from `ICloudNativePersistenceQueryOperations` and from the Cosmos DB, DynamoDB and Firestore
  providers. A provider-neutral interface cannot accept provider-specific query text safely — use the
  provider's own client, or the typed projection APIs.
- **BREAKING: four `Excalibur.Data` activity-context accessors are now nullable.** `ApplicationName` and
  `TenantId` return `string?`, `CorrelationId` returns `Guid?`, `Get<T>` returns `T?`. The old signatures
  could not express absence, so they returned `string.Empty`/`Guid.Empty`/`default(T)!` and "nothing is set"
  read identically to "set, and empty". **With nullable reference types enabled this is a compile break —
  the good case. With nullable disabled it is a silent behaviour change**: callers that received a sentinel
  now receive `null`. **Audit the call sites rather than adding `!`.**
- **`DynamoDbRepositoryBase.ScanAsync` returns `CloudQueryResult<TDocument>`** instead of
  `IReadOnlyList<TDocument>`, carrying the continuation token a scan needs to page.
- **BREAKING: `CosmosDbCdcOptions.PartitionKeyValues` is removed.** Use `PartitionKeyPath`, which sat
  beside it and is how the partition key is configured. Delete the assignment; there is no value to carry.
- **BREAKING: Azure Key Vault support for Elasticsearch moves to `Excalibur.Data.ElasticSearch.Azure`.**
  `AzureKeyVaultOptions`, `AzureKeyVaultProvider` and the secret operations leave the base package; the
  registration moves with them (`AddAzureKeyVaultCredentialStorage(configuration)`). **The namespace is
  unchanged** (`Excalibur.Data.ElasticSearch.Security`) — add the package reference and it resolves. The
  base package forced the Azure SDK on every consumer. **Not to be confused with `Excalibur.Compliance.Azure`**,
  which has a same-named options type for field encryption. Also: `ClientId`, `MaxConcurrentOperations`
  and `PurgeOnDelete` are no longer `init`-settable — bind them from configuration.
- **BREAKING: `ElasticsearchInboxOptions.RefreshPolicy` and `ElasticsearchOutboxOptions.RefreshPolicy` are
  an enum.** `string` (default `"wait_for"`) becomes `ElasticsearchRefreshPolicy` (default `WaitFor`), with
  `None`, `WaitFor`, `Immediate`. The string was compared against a literal and **fell back silently** when
  it did not match, so a typo produced the default and nothing said so. `"wait_for"` → `WaitFor`,
  `"false"` → `None`, `"true"` → `Immediate`.

**Hosting, registration and resilience**

- **BREAKING: `IExecuteInBackground.PropagateExceptions` is removed; failure behaviour is host-level.**
  The interface is a pure marker again. Set `BackgroundExecutionOptions.ExceptionBehavior` —
  `LogOnly` (the default, matching the old `false`) or `StopHost`. The property let one message type's
  author stop a process shared with everyone else's. `BackgroundExecutionMiddleware`'s constructor takes
  the options and an optional `IHostApplicationLifetime`; registration through the framework is unaffected.
- **BREAKING: `AspNetCoreAuthorizationOptions.DefaultPolicy` is removed with no replacement.** Configure
  the fallback through ASP.NET Core's own `AuthorizationOptions`. `AspNetCoreAuthorizationMiddleware`'s
  constructor also takes `IAuthorizationPolicyProvider` and `IHandlerRegistry`; only direct construction
  is affected.
- **BREAKING: circuit-breaker reset is asynchronous.** `ICircuitBreakerPolicy.Reset()` becomes
  `ResetAsync(CancellationToken)` and `ITransportCircuitBreakerDiagnostics.ResetAll()` becomes
  `ResetAllAsync(CancellationToken)`; the Polly adapters follow. A distributed breaker's reset has to
  reach the shared store holding its state.
- **BREAKING: the `Excalibur.Dispatch.Transport.RetryStrategy` enum is removed.** Nothing read it — no
  transport consulted it, no option bound to it. Retry is configured through the resilience pipeline.
- **BREAKING: `IIbmMqConnectionProvider` is no longer public and has no public replacement.** The transport
  now owns connection creation. `IbmMqOptions.QueueManager` is a name string, not a substitute. If you
  supplied your own connection management, say so on the issue tracker before upgrading — the seam can be
  reopened with a contract rather than restored by accident.
- **Three leader-election constructors gain a trailing optional parameter** (`DateTimeOffset? timestamp`,
  `TimeProvider? timeProvider`); existing calls still compile.
- **`CosmosDbDataChangeEvent.CreateInsert/CreateUpdate/CreateDelete` gain a trailing optional
  `CosmosDbPartitionKeyKind`**; existing calls still compile.

**Conformance kits**

- **BREAKING: `ControlValidatorConformanceTestKit.RunTestAsync_UnsupportedControl_ShouldReturnExceptions`
  is renamed to `...ShouldNotFabricateAPass`, and its assertion is inverted.** The old arm expected an
  unsupported control to *produce a finding*; the new one requires it *not to claim a pass*. The rename
  surfaces at compile time; **the meaning change does not** — re-read what your validator does with a
  control it does not support.

### Fixed

**Service lifetimes**

- **A handler or middleware reached through an interface was resolved from the root container, capturing
  any scoped service in its dependency graph.** This is the ordinary way dependency injection is written,
  so it was the common case rather than an edge one: `AddScoped` for a unit of work, `AddTransient` for an
  interface and its implementation, `AddTransient` for the handler. Dispatch inspects the constructor graph
  to decide whether a dispatch needs a scope, and it recurses on the *parameter* type — which in that shape
  is the interface. An interface declares no constructors, so the inspection came back empty and the graph
  was treated as proven free of scoped services instead of as un-inspectable.

  The effect depended on a container setting. With `ServiceProviderOptions.ValidateScopes` enabled the
  dispatch threw. With it left at its default of `false` the handler resolved and ran, and the scoped
  service inside it — a unit of work, a database session — silently became process-lifetime, shared across
  every dispatch for the life of the process. Nothing reported it.

  A dependency graph that cannot be inspected is now treated as requiring a scope, which is what the
  documented guarantee always said. **What to do:** nothing, if you were relying on the documented
  behaviour — this makes it true. Expect a scope per dispatch for handlers registered through a factory
  delegate, and for any handler whose constructors trimming has removed; both were previously, and
  incorrectly, resolved from the root. A transient `IDisposable` in such a graph is now disposed with that
  scope rather than living to process shutdown, and under a request-scoped host the instance joins the
  active request scope.

**Message loss and duplication**

- Kafka: a routine rebalance committed past messages still in handlers, losing them. A revoke now commits
  the tracked position, and a commit past unsettled work is structurally inexpressible.
- Kafka: a poison record stalled the partition indefinitely; it is now dead-lettered or tombstoned.
- Kafka: requeue was ignored, and a commit failure was reported as a handler failure.
- Transports: a transport could report settlement success for a settlement the broker **refused**
  (IBM MQ confirmed); both IBM MQ and gRPC ignored requeue.
- gRPC sent an empty body under a correct type label; IBM MQ bound a CloudEvents spelling it cannot express.
- Outbox: registering a change-feed subscription **and** the claim drain published every message twice,
  silently.
- Outbox: the Cosmos atomic claim was inert on a consumer-supplied `CosmosClient` — the framework does not
  own that client's serializer.
- Outbox: MongoDB and Redis advertised a fence they cannot honour (see Changed); the inert diagnostics and
  dead fence branches are removed.
- Outbox: a failure report for a terminal message reports `AlreadyTerminal`, not `ClaimLost`.
- Inbox: the lease term **was** the expiry instant, so two acquisitions in the same millisecond collided.
- Saga: the dedup guard was inert in **every** durable store; dedup keys also collided on simple type name,
  silently discarding distinct events.
- Saga: a timeout whose dispatch failed was marked delivered and deleted, so the retry it was owed never
  happened; a timeout could also be retired by a tenure that no longer owned it. The Oracle lease was
  stamped on the server clock and judged against the caller's.
- CDC (SQL Server): up to `QueueSize` captured changes were dropped on a second poll; the producer could
  write the durable checkpoint on a zero-row fetch; a failed change stopped barring its table as soon as
  the next batch was dequeued; an off-by-one starved the last transaction on a quiet table.
- CDC (Postgres): a `using` block leaked a replication slot silently; overlapping invocations are refused;
  checkpoint refusal is numeric rather than lexical.
- CDC (DynamoDB): a closed shard was skipped whenever it had an ending sequence number, read or not.
- Projections (DynamoDB): a query returned a silently wrong page.

**Authorization and tenancy**

- A wildcard activity-group grant authorized you for **every tenant's** groups.
- Activity-group permissions were silently denied on every cache hit.
- Activity-group lookup keys omitted the tenant, so one tenant's group name resolved another's activities.
- Grant queries filtered by empty string rather than by value, so access reviews and entitlement reports
  found no grants.
- Authorization cache entries gain an absolute expiry bound, so a revoked grant cannot authorize indefinitely.
- Grant sync replaces a user's grants atomically per grant type instead of deleting the estate and repopulating.
- The SQL Server authorization store shipped **PostgreSQL syntax**, so every call against it failed to parse.
- `AddExcaliburA3` was not idempotent.
- ASP.NET Core: handler-declared `[Authorize]` was bypassed, and an undeterminable handler passed;
  publishing an event with zero subscribers was refused with 403; content negotiation built a second container.
- `HasTenant` vouched for a tenant the conversion then rejected.

**Compliance**

- The erasure "atomic claim" was an unconditional `UPDATE` in both durable stores.
- `[Sensitive]` said it required encryption and no encryption path had ever heard of it.
- A legacy crypto-shredded field was handed back as **plaintext**, because nothing marked our writes.
- A retried append re-encrypted an already-encrypted field, double-wrapping it.
- Multi-region key deletion destroyed only the active region.
- SQL erasure stores round-trip every signed certificate claim; a certificate stored on Postgres verifies
  instead of reporting TAMPERED.
- A SOC 2 control nobody assessed was reported to the auditor as a finding.
- `[EncryptedField]` is honoured on `string` properties, and a corrupt envelope is no longer returned as plaintext.

**Everything else**

- **The templates package had never been packed, so no consumer could install it.**
- `Excalibur.Data` forced `Azure.Core` and an OpenTelemetry exporter onto every consumer, for a package it
  never used.
- A **named** retry policy silently used the default options, because nothing read the name.
- Claim check: a wire-supplied id could shape the storage key on three live providers; the in-memory store
  handed the producer's own array back to the consumer; the media type used a tree RFC 6648 deprecated.
- MySQL batch execution could not run any request that issues SQL.
- Cloud providers had no paging intake, so a second page could not be requested.
- AOT: reflective JSON is replaced by source-generated contexts in three outbox providers, and DynamoDB
  snapshots use a resolver seam.
- Audit: a detected chain break was reported as "nothing to look at", because an absence was tested first.
- Performance: the message type name resolves once per type instead of on every dispatch; the weighted
  balancer no longer materialises one entry per unit of weight.

## [10.0.0-alpha.11] - 2026-09-14

Shipped. Cut from what had accumulated under `[Unreleased]` at the `v10.0.0-alpha.11` tag; the entries are
unchanged, only relocated to the release that actually carried them. Breaking changes are marked
**BREAKING** and are grouped at the top of each heading.

### Changed

#### Configuration binding

- **BREAKING: `BindConfiguration(...)` is removed from the provider builders, and those registrations are now trim- and Native-AOT-safe.** Seven packages exposed a `BindConfiguration` convenience on their fluent builder -- Consul, PostgreSQL and SQL Server leader election, Oracle and SQL Server inbox, and the SQL Server identity map. Because the attributes that mark reflective code are call-site warnings, that one convenience marked the *entire* `Use...`/`Add...` entry point as unsafe: a consumer who configured everything in code still took `IL2026` and `IL3050`, paying for a feature they never used. **What to do:** replace `builder.BindConfiguration("Section:Path")` with `services.AddOptions<TOptions>().BindConfiguration("Section:Path")` after the registration. That is the standard options idiom, it does exactly the same thing, and the trim warning now appears at your call site where the trimmer can actually see it -- so these seven registrations publish clean under Native AOT.

- **`SqlServerIdentityMapOptions` is now public.** It has to be nameable for the line above to compile, since `AddOptions<TOptions>()` requires the type at your call site. No members changed; the type was previously internal, which left that package with no configuration-binding route at all.

#### Registration

- **The Oracle outbox now fences the completion path, and no longer discards the claim identity it stamps.** Two fixes to the same store. Oracle now implements the fenced failure and dead-letter transitions, so `AddExcaliburOracle`-style hosts paired with a leader election start and are safe: a superseded leader can no longer record a failure or bury a message, and a live one still can. Separately, and affecting every Oracle host whether or not it runs a leader election: the reservation stamped a claim identity on each message and the store then dropped it while building the message handed to the drain. Any completion scoped to that claim was therefore reaching for a value that had already been discarded, so claim-scoped completion on Oracle never took effect. PostgreSQL and SQL Server were unaffected. **No action is required and no configuration changed**; if you run the Oracle outbox, upgrading restores behaviour the contract always described.

- **The SQL Server outbox now fences the completion path, so a leader election works with it again.** The previous entry required a store under a leader election to fence the failure and dead-letter transitions, and only PostgreSQL did -- which meant SQL Server hosts had to opt out with `AsSingleWriter()`. SQL Server now implements both, so `AddDispatchWithSqlServer(...)` paired with a leader election starts and is safe: a superseded leader can no longer record a failure or bury a message, and a live one still can. No action is required and no configuration changed.

- **BREAKING: an outbox under a leader election must now fence the COMPLETION path, not just the mark-sent transition.** Fencing previously required only `IFencedOutboxStore`, which guards the mark-sent write. The transitions a FAILED delivery takes -- reporting the failure, applying a backoff, and dead-lettering -- fence by store capability rather than by token, and silently fell through to an unfenced write when the capability was absent. No race was required: a store without it wrote unfenced every time. **A superseded leader could therefore dead-letter a message that the live leader then delivered successfully, leaving that message both delivered and sitting unreplayed in the dead-letter queue -- so an operator draining the queue re-executes work that already succeeded.** Startup now refuses when a leader election is configured and the store cannot fence the completion path (`IFencedClaimScopedOutboxStore` and `IFencedDeadLetterableOutboxStore`). **PostgreSQL fences it today; the other stores do not yet.** If you run a leader election on another store, either move the outbox to a store that fences the completion path, or call `AsSingleWriter()` to state that exactly one process drains this outbox and take the single-active-writer guarantee yourself -- the same explicit opt-out that stores unable to express atomic fencing have always required. Hosts with no leader election, and hosts that already call `AsSingleWriter()`, are unaffected.

- **Outbox staging now runs on the default pipeline.** A handler that writes through `IOutboxWriter` stages correctly on the default dispatch pipeline with no additional pipeline configuration. Previously the writer was registered for every host while the staging step was not, so the first write threw at runtime naming a middleware you never chose. Registering an outbox store is now sufficient; `UseOutbox()` is no longer required to get staging. **When no store is registered, staging stays inert and dispatch is unaffected** -- a zero-configuration host is not penalised for an outbox it does not use. Two cases still fail, both deliberately and both naming `IOutboxStore` rather than a middleware: a handler that writes with no store registered fails at that write, and a host that calls `UseOutbox()` explicitly -- thereby stating that it uses the outbox -- fails at **startup** if no store is present, rather than at the first write. Hosts that already configure the outbox, and the `strict` and `internal-event` profiles which already declared this middleware, are unaffected.

- **BREAKING: a MongoDB inbox with transactions enabled no longer refuses to start when the server cannot be reached.** Verifying that the deployment is a replica set or sharded cluster requires a real round trip, and that check used to run inside options validation -- which turned *the database is not accepting connections yet* into *your configuration is invalid* and failed host startup outright. Under any orchestrator that does not strictly start MongoDB before the application, that is the ordinary case. The verification is now a health check named `mongodb-inbox-topology`, tagged `ready`, so the host starts and reports not-ready until the topology can be confirmed. A deployment confirmed to be standalone still reports unhealthy and will not become healthy without redeploying as a replica set or setting `EnableTransactions` to `false`; the two cases are distinguished in the check's result data under `topology.verdict`, as `unreachable` and `misconfigured` respectively. **If you relied on startup failing to catch an unreachable database, add the `ready` health check to your readiness probe** -- the condition is still reported, at a different point in the lifecycle.

- **BREAKING: six event-sourcing serializer types move from the `Excalibur.Dispatch.Abstractions` assembly into `Excalibur.Dispatch`.** The namespace is unchanged -- all of them were, and remain, `Excalibur.Dispatch` -- so this is source-compatible and your `using` directives and type names do not change. Moved: `JsonEventSerializer`, `AotJsonEventSerializer`, `AotEventSerializerServiceCollectionExtensions` and `EventTypeRegistrationServiceCollectionExtensions`, plus two internal supporting types. They are implementations, not contracts: the abstractions package exists so a consumer can depend on the event-sourcing *interfaces* without taking an implementation of them, and shipping a concrete `System.Text.Json` serializer, a type registry and two DI registration extensions inside it defeated that. `IEventSerializer` and the rest of the contracts stay where they are. If you reference `Excalibur.Dispatch` -- directly, or through any transport, store or metapackage that does -- the types are in a package you already have and a recompile is all that is required. If you reference `Excalibur.Dispatch.Abstractions` alone and name one of these types, add a `PackageReference` to `Excalibur.Dispatch` and recompile. An assembly compiled against `10.0.0-alpha.10` or earlier will fail to load these types at runtime until it is recompiled, surfacing as a `TypeLoadException` or a missing-assembly error at first use. There is no `[TypeForwardedTo]` shim and there cannot be one: forwarding would require the abstractions assembly to reference the implementation assembly it sits underneath, which is the dependency this layering exists to prevent -- a type can be forwarded down the stack, never up. Full detail: `docs/migration/eventsourcing-serializer-package-move.md`.

- **BREAKING: `TimeoutMiddleware.DisposeAsync()` is removed, and the type no longer implements `IAsyncDisposable`.** It released nothing -- the body returned a completed task, because the only thing the middleware held was a process-lifetime `ActivitySource` -- so the interface was a contract claiming resources the type did not have. That empty claim was not free: a container holding a service which implements *only* `IAsyncDisposable` refuses synchronous disposal, so `using var provider = services.BuildServiceProvider();` threw `InvalidOperationException` ("type only implements IAsyncDisposable. Use DisposeAsync to dispose the container.") for any host that had this middleware registered. That is the ordinary line in a test, a sample, or a minimal host. If you called `DisposeAsync()` on this type directly, delete the call; it did nothing. If you switched a host to `await using` to work around the throw, you may switch back, though `await using` remains correct and is unaffected. Middleware that holds genuinely disposable state is untouched and still disposes as before -- this change is specific to the type that had nothing to release.

- **A zero-configuration `AddDispatch()` now registers the `default` profile's middleware, so the pipeline runs.** Previously the `default` profile declared seven middleware entries and `AddDispatch()` registered none of them: every entry is `Optional`, so each was skipped at materialization and a host that called `AddDispatch()` and dispatched a message ran an empty pipeline, warning once per skipped entry. `AddDispatch()` now seats the entries the `default` profile declares, and it calls `AddLogging()` itself -- as `AddHttpClient()` does -- so the middleware it registers can take an `ILogger` without you remembering the call. A no-op `IMessageMetrics` is registered for the same reason. Every one of these uses try-add semantics, so any registration of your own still wins and configured hosts are unaffected. The `default` profile now contains exactly the middleware that can be constructed from `AddDispatch()` alone; entries needing infrastructure only you can supply -- contract versioning, validation, transactions and outbox staging -- are reached by calling the builder extension that seats each one -- `UseContractVersioning()`, `UseValidationStack()`, `UseTransaction()` and `UseOutbox()` respectively -- which registers the middleware and adds it to your pipeline, or by selecting a profile that declares it. Note the names do not mirror the middleware they seat. Those middleware also need the service they depend on, which is yours to register: `UseTransaction()` seats `TransactionMiddleware`, and you supply the `ITransactionService` it uses. This changes behaviour only on the path where nothing ran before.

- **BREAKING: the Elasticsearch circuit-breaker options type is renamed from `CircuitBreakerOptions` to `ElasticsearchCircuitBreakerOptions`.** The framework shipped two public types with the bare name `CircuitBreakerOptions` -- one for the dispatch pipeline's resilience and one for the Elasticsearch client -- so a consumer configuring both held two types of one name in scope and had to add a `using` alias to disambiguate a collision the framework created. Only the name changes: the properties, their defaults and their behaviour are untouched, and `ElasticsearchResilienceOptions.CircuitBreaker` now returns the renamed type. If you referenced `Excalibur.Data.ElasticSearch.CircuitBreakerOptions` by name, or aliased it to work around the collision, use `ElasticsearchCircuitBreakerOptions` and drop the alias. Every other options type in that package already carried the provider prefix; this one did not.

- **BREAKING: the validation-middleware error type is renamed from `ValidationError` to `MessageValidationError`.** Two public types carried the bare name `ValidationError` in one namespace chain -- `Excalibur.Dispatch.Validation.ValidationError` in the foundational abstractions and `Excalibur.Dispatch.Middleware.Validation.ValidationError` in the messaging middleware -- so a consumer using both, which is the ordinary case because the middleware surfaces the abstraction's results, had to alias one at every using site. The foundational type keeps the plain name; the middleware type that introduced the collision takes the qualified one. Only the name changes: the constructor `(string propertyName, string errorMessage)` and the `PropertyName` and `ErrorMessage` properties are untouched. `MessageValidationResult.Failure(...)` and `MessageValidationResult.Errors` now take and return `MessageValidationError`. If you referenced `Excalibur.Dispatch.Middleware.Validation.ValidationError` by name, or aliased it to work around the collision, use `MessageValidationError` and drop the alias.

- **BREAKING: the named-configuration overloads `AddDynamoDbSnapshotStore(string name, ...)` and `AddFirestoreSnapshotStore(string name, ...)` are removed.** They accepted a name, applied your configuration to the *named* options instance, and then registered a store that reads the *unnamed* one -- so your configuration never reached the store. Used on their own, they did not merely misconfigure it: because nothing configured the default instance, resolving the store threw `OptionsValidationException` for a missing region or project at first resolve. The name could not have worked as advertised either, since both packages register a single `ISnapshotStore` with `TryAdd` semantics, so a second named registration was silently discarded and the first won.

  Use the single-argument overload, which configures the instance the store actually reads:

  ```csharp
  // before -- configuration silently discarded; threw on resolve
  services.AddDynamoDbSnapshotStore("primary", options =>
  {
      options.Connection.Region = "us-east-1";
      options.TableName = "snapshots";
  });

  // after
  services.AddDynamoDbSnapshotStore(options =>
  {
      options.Connection.Region = "us-east-1";
      options.TableName = "snapshots";
  });
  ```

  Registering more than one snapshot store per provider was never supported by these overloads and is not supported now.

- **BREAKING: `SagaInstrumentationOptions` and the `AddSagaInstrumentation(Action<SagaInstrumentationOptions>)` overload are removed.** Its two properties, `EnableMetrics` and `EnableTracing`, were read nowhere: setting either changed nothing, so a host that believed it had disabled saga telemetry was still emitting it. Rather than wire a second switch, we removed the one that did not work, because the OpenTelemetry SDK already owns this decision properly.

  Control collection where you already control it for every other source — register the meter and the source, or leave them out:

  ```csharp
  // before -- had no effect
  services.AddSagaInstrumentation(o => o.EnableMetrics = false);

  // after -- omit AddMeter and no saga metrics are collected
  services.AddSagaInstrumentation();
  services.AddOpenTelemetry()
      .WithTracing(tracing => tracing.AddSource(SagaActivitySource.SourceName));
  ```

  The parameterless `AddSagaInstrumentation()` is unchanged. If you called the overload only to turn a signal off, you were already getting that signal; dropping the corresponding `AddMeter`/`AddSource` is what actually turns it off.

- **BREAKING: `AddDispatch(...)` now returns `IDispatchBuilder` instead of `IServiceCollection`.** Configure Dispatch by chaining off it — `services.AddDispatch().UseRabbitMQ(...).UseCaching()` — rather than reaching for a separate top-level `AddDispatchXxx(...)` extension for each component. The builder already carried a richer set of `Use*` methods than the top-level extensions did; they were simply unreachable except from inside the configure lambda.

  Nothing changes for the common call, `services.AddDispatch(...);` on its own line. You only need to act if you **used the return value as an `IServiceCollection`** — chaining another `services.Add*(...)` onto it, or returning it from a method typed `IServiceCollection`. Continue from `.Services` in that case:

  ```csharp
  // before
  return services.AddDispatch().AddSingleton<IThing, Thing>();
  // after
  return services.AddDispatch().Services.AddSingleton<IThing, Thing>();
  ```

- **Configuration applied after `AddDispatch` returns is no longer discarded.** Composition state now lives with the service collection rather than with a builder instance, so a second builder over the same collection continues the same composition. Previously it accumulated into objects nothing resolved: the middleware never ran, and nothing threw or logged. This is what makes chaining off the returned builder work.

- **The transport binding registry the container serves is now the one the builder configures.** A framework type-registration meant the container activated a second, empty registry, so bindings registered through the builder were invisible to anything resolving it — and an unmatched binding silently selects the default pipeline profile rather than failing. A registry you supply yourself is still left untouched.

- **BREAKING: Elasticsearch field encryption now registers through the compliance package's key-management surface; its own parallel cloud-vault registrations are removed.** The Elasticsearch package carried a second key-custody stack alongside the compliance one -- two encryptors with the same name, and separately two cloud-vault providers against the same vendor, built twice without coordination. The weaker one (the Elasticsearch encryptor, which fetched raw key material and did the crypto itself) is removed; raw key bytes no longer cross into the data package at all. `AddAzureKeyVault`/`AddAwsKms`/`AddGoogleCloudKms`/`AddHashiCorpVault` against `IElasticsearchKeyProvider` are gone -- register field-encryption key management through the compliance package's `AddAzureKeyVaultKeyManagement`/`AddAwsKmsKeyManagement`/`AddVaultKeyManagement` instead. **`AddLocalKeyProvider` goes with them, and it is the one most likely to be in a working configuration** -- it was the no-dependency option, so it is what a developer reaches for first and what local setups used. There is no local or development-mode replacement, deliberately: the surviving `AddKeyManagement(IConfiguration)` on the same class routes key custody to a configured provider, and a key provider that holds raw material in-process is the arrangement this change exists to remove rather than relocate.

  Connection-credential storage stays separate: the compliance key-management contract returns metadata and never raw material, by design, so it structurally cannot serve a store whose whole job is handing back a password. The old `AddAzureKeyVault` conflated both capabilities under one method, so removing it would have left vault-backed credential storage with no registration at all. A narrower `AddAzureKeyVaultCredentialStorage` replaces it for that use.

  Separately, the authentication provider was minting its own API keys and OAuth secrets through the encryption-key generation and rotation calls -- the same conflation one layer in, subjecting credentials to rotation, escrow and shredding semantics that do not apply to them, while credential rotation churned key material that was not theirs. Those values were always generated through a cryptographically secure random source; only the custody path changes. They are now generated directly, off the encryption-key lifecycle entirely.

#### Event sourcing

- **The Oracle event store no longer opens `SERIALIZABLE` transactions for an append, and no longer retries on `ORA-08177`.** Appends now run under `ReadCommitted`, the same isolation level the Postgres and SQL Server event stores already use, with the shipped `UNIQUE(AggregateId, AggregateType, Version, TenantId)` constraint (already in your schema; no migration needed) providing the concurrency backstop. A concurrent append that loses the race now surfaces as an ordinary `AppendResult.CreateConcurrencyConflict` the same way it already did on Postgres and SQL Server, rather than as an `ORA-08177` serialization failure retried internally. No application change is required: the store's public contract (`AppendResult.Success` / `IsConcurrencyConflict` / `NextExpectedVersion`) is unchanged, and a caller that already reloads and retries on a concurrency conflict continues to work unmodified. You should also see fewer transient conflicts between appends to *unrelated* aggregates, which `SERIALIZABLE` could previously report as false-positive contention.

#### Resilience

- **BREAKING: `Excalibur.Dispatch.Resilience.Polly.RetryPolicy` is removed, along with `AddPollyRetryPolicy()` and `AddRetryPolicyWithJitter()`.** It duplicated `PollyRetryPolicyAdapter`, which is what the container has always handed you — so the deleted type was unreachable through DI, and the duplicate was hiding a live defect in the surviving one: the adapter you actually resolve never set the retry-strategy option. Resolve `IRetryPolicy` and register it with `AddPollyResilience()`. If you constructed `RetryPolicy` directly, construct `PollyRetryPolicyAdapter`.

- **The AWS SQS pollers' error backoff now grows with consecutive failures rather than the lifetime error count.** Both SQS channel pollers computed their delay from a running total of errors modulo ten, so the ladder climbed from one second to thirty-two and then **reset to one second on every tenth failure while the fault was still present** — a downstream that stayed down was polled hard again every ten errors. The retry now runs on the same resilience pipeline the rest of the framework uses, whose attempt counter resets on a successful poll, so the delay reflects the current run of failures. The 1s–32s ladder and its cap are unchanged, as are the error counters and logs. You may see fewer requests against a persistently failing queue; nothing else changes.

- **BREAKING: `RetryOptions.MaxRetryAttempts` is now the number of retries AFTER the first attempt, so the same value produces one more try than before.** The retry middleware counted it as the total number of tries while every Polly-based policy fed the same options counted it Polly's way — retries after the first — so one configured value produced N tries through the middleware and N+1 through the adapter, and `RetryOptions`' own documentation described the Polly meaning the middleware did not implement. The middleware now performs `1 + MaxRetryAttempts` tries, which is the documented meaning and matches the adapters. **To keep your current number of tries, lower the value by one**: a setting of `3` used to mean three tries and now means four. `0` is now valid and means a single try with no retry; it previously threw, and the exception message asking for a value of at least 1 now asks for a non-negative one. Delay, backoff and jitter behaviour are unchanged.

- **BREAKING: a saga event handler that times out on every retry attempt now throws `Polly.Timeout.TimeoutRejectedException`, not `OperationCanceledException`.** The saga dispatch pipeline's per-attempt timeout and bounded retry moved onto a Polly `ResiliencePipeline`. Two events that the previous hand-rolled loop conflated into one exception type are now distinguishable: caller-driven (ambient) cancellation — a host shutting down — still throws `OperationCanceledException`, unretried, exactly as before; a handler that outlives `SagaOptions.DefaultTimeout` on every attempt now throws `Polly.Timeout.TimeoutRejectedException` once the retry budget is exhausted. If you catch `OperationCanceledException` around saga dispatch specifically to detect a timed-out handler, catch `Polly.Timeout.TimeoutRejectedException` instead; a catch aimed at genuine shutdown is unaffected.

- **BREAKING: `RetryPolicyOptions` is removed. It duplicated `RetryOptions` and bolted circuit-breaker settings onto the copy, so the framework shipped two public ways to express one retry policy and binding configuration to the wrong one produced no error and no effect.** `RetryOptions` was already the canonical type — the only one an active framework component (`RetryMiddleware`) actually consumed, with `CircuitBreakerOptions` already canonical and registered for circuit-breaker settings the same way. If you constructed `RetryPolicyOptions` directly or bound `IOptions<RetryPolicyOptions>`, switch to `RetryOptions` for retry/backoff (`MaxRetryAttempts`, `BaseDelay`, `MaxDelay`, `BackoffMultiplier`, `UseJitter`, `JitterFactor`, `RetryableExceptions`, `NonRetryableExceptions` — flat properties, not nested under a `Backoff` object) and to `CircuitBreakerOptions` for circuit-breaker settings (`FailureThreshold`, `OpenDuration`, `OperationTimeout` instead of `CircuitBreaker.CircuitBreakerThreshold`, `CircuitBreaker.CircuitBreakerDuration`, `Timeout`). `PollyRetryPolicyFactory`'s constructor now takes both option types — `IOptions<RetryOptions>` and `IOptions<CircuitBreakerOptions>` — instead of one `IOptions<RetryPolicyOptions>`.

  ```csharp
  // before
  services.Configure<RetryPolicyOptions>(o =>
  {
      o.MaxRetryAttempts = 5;
      o.Backoff.BaseDelay = TimeSpan.FromMilliseconds(100);
      o.CircuitBreaker.CircuitBreakerThreshold = 3;
  });

  // after
  services.Configure<RetryOptions>(o =>
  {
      o.MaxRetryAttempts = 5;
      o.BaseDelay = TimeSpan.FromMilliseconds(100);
  });
  services.Configure<CircuitBreakerOptions>(o => o.FailureThreshold = 3);
  ```

  The same window also aligns two siblings that were never part of `RetryPolicyOptions` onto the same `MaxRetryAttempts` spelling, for the same reason: `RetryAttribute.MaxAttempts` and `PollyRetryOptions.MaxAttempts` each named a *total*-attempts count but behaved as retries-*after*-the-first (`MaxAttempts = 3` performed 4 tries) — the exact ambiguity `docs/architecture/retry-naming-convention.md` requires `MaxRetryAttempts` to avoid. Both are renamed to `MaxRetryAttempts` to match:

  ```csharp
  // before
  [Retry(MaxAttempts = 5, BaseDelayMs = 500)]
  var pollyOptions = new PollyRetryOptions { MaxAttempts = 3 };

  // after
  [Retry(MaxRetryAttempts = 5, BaseDelayMs = 500)]
  var pollyOptions = new PollyRetryOptions { MaxRetryAttempts = 3 };
  ```

#### Leader election

- **BREAKING: fencing tokens are now on by default for every built-in leader-election provider.**
  `UseConsul()` / `AddConsulLeaderElection()`, `UseKubernetes()` / `AddExcaliburKubernetesLeaderElection()`,
  `UseMongoDB()`, `UsePostgres()` / `AddPostgresLeaderElection()` / `AddPostgresHealthBasedLeaderElection()`,
  `UseRedis()`, `UseSqlServer()` / `UseSqlServerFactory()` / `AddSqlServerHealthBasedLeaderElection()`, and
  `UseInMemory()` / `AddInMemoryLeaderElection()` now each auto-register that store's arbitrated
  `IFencingTokenProvider`, without needing a separate `Add*FencingTokenProvider()` + `WithFencingTokens()`
  call. Previously an election registered this way ran with **no fencing and no warning**: a stalled
  ex-leader's writes could land after a new leader was elected, and nothing about the running host would
  tell you. **What you need to do:** nothing, if you want fencing (the common case) — it is already active.
  If you were relying on the previous no-fencing default, or your process cannot construct that store's
  client eagerly at host startup, call `.WithoutFencingTokens()` on the leader election builder (or
  `services.WithoutFencingTokens()` on the standalone entry points) to opt back out. One consequence of the
  new default worth knowing: because fencing is now checked at host startup (via the same prerequisite
  validator `WithFencingTokens()` always used), a host that registers a provider now constructs that
  store's client eagerly at startup rather than lazily on first use — a Kubernetes/Consul/Mongo/Redis/SQL
  Server/Postgres client that could not previously be built now fails host startup instead of failing later,
  possibly silently, when leadership is actually contested. The in-memory provider newly ships its own
  fencing-token provider too (an in-process monotonic counter), closing the one built-in provider that
  previously had no fencing story at all.

#### Compliance reporting

- **BREAKING — four SOC 2 report members are removed or retyped, because a value nobody measured could not say so and was reported to your auditor as though it had been.** A report is evidence a third party reads, so a field that cannot express "not determined" forces every producer to publish a definite value for work that never happened. Concretely: `ControlSection.IsMet` (`bool`, `required`) becomes `ControlSection.Outcome` (`CriterionOutcome`, also `required`); `ControlTestResult.ExceptionsFound` and `TestResult.ExceptionsFound` become `int?` and are `null` where no search ran rather than `0`; `DataMapEntry.RecordCount` becomes `long?`; and `KeyReference.RecordCount` becomes `EncryptedFieldValueCount`, which is what it always counted — one key covering three columns of one row reported `3`. `ISoc2ComplianceService.ValidateControlAsync(criterion, ct)` becomes `ValidateCriterionAsync(criterion, ct)` and returns `IReadOnlyList<ControlValidationResult>`, because one criterion can yield more than one result. If you construct a `ControlSection`, set `Outcome`; if you read `IsMet`, compare `Outcome` instead — there is no boolean replacement and deliberately so, since two states were the defect. Both members are `required`, so every affected initializer fails to compile rather than degrading silently.

- **BREAKING: `ReportException.ControlId` is no longer `required` and is now `string?`, because a finding about a criterion as a whole names no single control and the producers were inventing one.** Three producers wrote the literal string `"N/A"` into it. A reader -- a person, an assessor's working paper, or a tool that groups findings by control -- takes that as a control whose identifier is the letters N/A, not as the absence of a control, and those are different statements about your control environment. `null` now means the finding is criterion-level; a finding about a specific control still names it, so the absence is selective and therefore meaningful. Exported reports omit the field entirely rather than emitting it empty: an empty `<controlId></controlId>` asserts a control whose identifier is the empty string, and a text export reading `Control: ` followed by nothing reads as a control whose name went missing. **If you read `ControlId` you must now handle `null`**; the compiler will point at every site under a nullable context. If you construct a `ReportException` for a control, nothing changes -- keep setting it.

#### Multi-tenancy and isolation

- **BREAKING — `IAuditQuery.GetLastEventAsync` no longer takes a `tenantId` parameter; it resolves the ambient tenant like every other member on the interface.** Every implementation (SQL Server, Postgres, and the in-memory store) already ignored the argument's *value* on the read path and scoped from ambient context instead — a caller could pass any string and it made no difference to the SQL Server or Postgres query. The in-memory store was the exception: it looked the caller-supplied id up directly, so a caller who knew or guessed another tenant's identifier could read that tenant's most recent audit event regardless of its own ambient scope. Removing the parameter closes that store's leak by construction and stops every implementation from teaching a caller a scoping belief the call never honoured.

#### Trimming and ahead-of-time compilation

- **BREAKING — ahead-of-time compatibility is claimed only where it is earned, and the claim is enforced.** `IsAotCompatible` and `IsTrimmable` were set for every project by convention, so a package that is not trim-safe shipped an assembly attribute telling your trimmer it was safe to trim code it needs, and the failure landed at your publish rather than our build. Compatibility is now declared per package, trimmability is derived from it by the SDK rather than asserted, and every row of the published compatibility matrix is checked against the project it names on each build — eight rows said "AOT-safe" for packages that declare otherwise, and 39 shipped packages had no row at all. Twenty-three packages that carry annotated reflection paths now read **Annotated**, still usable ahead-of-time with the paths to avoid named, rather than **AOT-safe**. `Excalibur.Jobs.Cdc`, `Excalibur.Jobs.DataProcessing`, `Excalibur.Jobs.SqlServer` and `Excalibur.Hosting.Jobs` withdraw their claim outright, because each ships `Excalibur.Jobs`, which is not compatible. Trim and ahead-of-time analysis remain switched on for every shipping runtime package, so nothing a consumer runs became less analysed — only the claims moved. They are off only in build-time tooling projects — analyzers, source generators, code fixes and migration utilities — which run inside the compiler and never reach a consumer runtime.

#### Caching

- **BREAKING — tag-based cache invalidation is now exact on every distributed cache backend, and `ICacheTagTracker` changes shape to make that possible.** The previous design tracked, for each tag, the *set of cache keys* written under it, maintained with a non-atomic read-modify-write over `IDistributedCache` — two instances registering different keys under one tag concurrently could lose one of them, and a dropped key was never invalidated when its tag was, so that entry served stale data until its own expiry. `IDistributedCache` has no atomic set-add or compare-and-swap to build an exact version of that on, so this could only be exact on a backend with one, such as Redis's `SADD` — which is why `RedisCacheTagTracker` existed as a separate, Redis-specific implementation.

  The new design tracks, for each tag, a single opaque *version stamp* instead of a key set. A cache entry written under a tag records that tag's stamp at write time; a read compares the entry's own recorded stamp against the tag's current one, and invalidating a tag simply replaces its stamp. Resolving or invalidating a tag is therefore a single-key `Get`/`Set`, which is atomic on **every** `IDistributedCache` backend — there is no longer a multi-writer race to lose, and `RedisCacheTagTracker` is removed as redundant (single-key overwrites need no atomic set primitive to be correct).

  `ICacheTagTracker` changes from three members to two:

  ```csharp
  // before
  public interface ICacheTagTracker
  {
      Task RegisterKeyAsync(string key, string[] tags, CancellationToken cancellationToken);
      Task<HashSet<string>> GetKeysByTagsAsync(string[] tags, CancellationToken cancellationToken);
      Task UnregisterKeyAsync(string key, CancellationToken cancellationToken);
  }

  // after
  public interface ICacheTagTracker
  {
      Task<string> GetOrCreateStampAsync(string tag, CancellationToken cancellationToken);
      Task BumpStampAsync(string tag, CancellationToken cancellationToken);
  }
  ```

  **No action is required for data already in your cache.** `CachedValue` gained an additive property carrying each entry's write-time tag stamps; an entry serialized before this change simply has none, which is read as "cannot be proven valid" and is treated as invalidated on its first read after you upgrade — one cache miss per such entry, after which it is written again with the new format and behaves normally. Nothing throws in either direction during a rolling upgrade. If you called `ICacheTagTracker` directly (rather than through the caching middleware), update your call sites to the two methods above; if you only used tag-based invalidation through the framework's own attributes/`ICacheable`/`ICacheInvalidator`, there is nothing to change. Two new options, `TagStampRefreshInterval` (default 5 seconds) and `TagStampLifetime` (default 1000 days), control how quickly an invalidation propagates across instances and how long a tag's stamp record is retained; the latter must exceed `Behavior.DefaultExpiration`, enforced at startup.

- **The distributed-cache deadline now runs on a registered `TimeProvider`.** `CacheTimeout` was measured against the system clock directly, so a host that registers its own `TimeProvider` — for virtual time, a simulation harness, or deterministic tests of its own — had this one component silently ignoring it while the rest of the application honoured it, and the timeout could only be exercised by waiting it out in real time. The decorator now takes a `TimeProvider`, and registration resolves a consumer-supplied one from the container, falling back to `TimeProvider.System` when none is registered. Existing registrations and runtime behavior are unchanged.

#### Conformance kits

- **The outbox kit's stale-token dead-letter arm asked whether a message could be re-claimed and treated "no" as proof it had been buried.** Those are different questions, and an unexpired lease answers "no" to both: a live message held under a reservation is un-re-claimable exactly as a buried one is, and the kit's own fixtures set a reservation of several minutes, so the lease had not lapsed by the time the arm looked. The arm was therefore wrong in both directions -- used as a safety check it could not see a burial it should have caught, and used as a liveness one it reported a burial that never happened, which is the more expensive direction because it files a defect against a correct store. It now asserts the property the guarantee is actually about: whether the row still exists in a non-terminal state, counted in a way that is deliberately indifferent to whether any row is currently leased. **If you derive this kit, an arm that previously failed against a correct store now passes with no change to your provider** -- and one that previously passed without exercising anything can now fail, which is the point.

#### Transports

- **BREAKING: `ICloudEventMapper<T>` is split into `ICloudEventEncoder<TOutbound>` for the send direction, and `ICloudEventMapperAdapter` becomes `ICloudEventEncoderAdapter`.** One interface previously carried both directions on a single transport type, which forced every transport to declare a decode path whether or not its send type is one a broker ever hands back -- `SendMessageRequest` and `ServiceBusMessage` are produced for sending and never received, so their decode implementations could not be honest. Encoding is now its own contract. **If you registered your own mapper, implement `ICloudEventEncoder<TOutbound>` and rename the type argument accordingly; the encode method keeps its name and signature, so the change is the interface you implement, not the code inside it.** `AddCloudEventMapper` becomes `AddCloudEventEncoder`, and the class declaring it is renamed with it -- `CloudEventMapperServiceCollectionExtensions` is now `CloudEventEncoderServiceCollectionExtensions`, in the same package. Calling code is unaffected because the method is an extension; only a `using static` of the old class name, or a direct reference to it, needs updating. Decoding is not available on any transport in this release: the receive-side contract is deliberately not public yet, because nothing implements it, and it becomes public in the same release that ships the first transport able to decode.

- **BREAKING (wire format): the MQTT transport writes CloudEvents attribute names to user properties without the `ce-` prefix.** The CloudEvents specification assigns the binary-mode prefix per protocol binding rather than globally, and the MQTT binding is the one that assigns none: attributes travel as MQTT v5 user properties under their names unchanged. This transport prefixed all eight of them, and prefixed extension attributes too, so an event it published was not recognised as a CloudEvent by a conformant consumer and an event a conformant producer sent was not recognised as one here -- the two ends could only interoperate with themselves. On the wire, `ce-specversion`, `ce-type`, `ce-source`, `ce-id`, `ce-time`, `ce-datacontenttype`, `ce-subject` and `ce-dataschema` become `specversion`, `type`, `source`, `id`, `time`, `datacontenttype`, `subject` and `dataschema`, and an extension named `tenantid` is written as `tenantid` rather than `ce-tenantid`. **Upgrade publishers and subscribers together.** An upgraded subscriber does not recognise the prefixed names an older publisher sends, and an older subscriber does not recognise the unprefixed names an upgraded publisher sends; if you cannot deploy both at once, drain the topic between the two deployments. Receiving widens to match: a user property that is neither one of the required attributes nor `traceparent` is now surfaced as a CloudEvent extension attribute, where previously only a `ce-`-prefixed property was. Kafka is unchanged at `ce_` and RabbitMQ unchanged at `ce-` -- the prefix is the binding's to assign, not ours, and the value the MQTT binding assigns is none.

#### Documentation and schema corrections

- **The erasure service's constructor documentation told you to pass `null` for a parameter it rejects.** `ErasureService`'s legal-hold service became required, and its constructor throws `ArgumentNullException` when it is absent, but the parameter documentation still read "Optional ... Pass `null` if not available" -- and that text ships in the package, so it is what appears at the call site. It now states the requirement and names the remedy: a deployment that operates no legal holds registers the explicit no-op with `AddNoLegalHolds()`, so "we hold nothing" is a stated position rather than an omission indistinguishable from a forgotten registration, which is why the parameter stopped being nullable. No behaviour change -- the constructor already behaved this way; only the description of it was wrong.

- **Two doc comments in shipped packages documented the wrong member.** In the IBM MQ transport a full summary-and-remarks block describing the MIME content type a producer declared had become detached from the member it describes and sat directly above the format-tag constant, so the generator dropped one of the two and **documented the format tag as the content type** -- exactly the confusion the remarks exist to warn against. The block now documents the content-type resolution it describes, and the format-tag constant keeps its own. In the dispatch resilience options, `CircuitBreakerOptions.SamplingDuration` carried two `<remarks>` split by a `<value>`, so half its guidance never reached IntelliSense; they are merged into one. Neither is a behaviour change -- both are text a consumer reads while calling the API, and in the first case the text was actively misleading.

### Added

- **CloudEvents on the receive path.** Inbound messages are decoded automatically on every transport — `WithCloudEventDecoding()` wraps each `ITransportReceiver`. A decoded event is **attached** to the message rather than replacing it, so code reading the raw body and the acknowledgement path are unaffected; a message carrying no CloudEvents markers passes through untouched, and a malformed one is still delivered, carrying a decode error instead of a decoded event, never dropped. Decoding is trim-safe and ahead-of-time-safe.

- **The Redis outbox store now supports leadership fencing (`IFencedOutboxStore`).** Previously, a leader election registered alongside `UseRedis()` left the Redis outbox unfenced -- a superseded leader could still claim and mark messages sent after a fresher leader took over, and the framework's own startup guard would refuse to start rather than run unfenced. `RedisOutboxStore.GetUnsentMessagesAsync(batchSize, fencingToken, ct)` and `MarkSentAsync(messageId, fencingToken, ct)` now enforce a scope-wide fencing high-water mark (a single Redis key, checked and advanced atomically via one Lua script) and, per message, the claiming tenure's token is stamped onto that message's own hash in the same atomic claim script -- so a mark-sent whose own scope-wide check already passed on stale information is still caught if a fresher tenure reclaimed that specific message in the interim. No configuration change is required: registering a leader election alongside the Redis outbox now fences it automatically, the same as MongoDB, Oracle, Postgres, SQL Server and the in-memory store.

- **`Excalibur.A3.AspNetCore` makes grant authorization usable on ordinary ASP.NET Core endpoints.** Grant authorization could be attached to a controller action or a minimal API endpoint and could not work there, because nothing supplied the two things it needs from a request. Nothing populated the caller's identity or tenant from `HttpContext.User` — `Excalibur.A3` referenced `IHttpContextAccessor` nowhere — so grant evaluation had no user to evaluate; and the shipped `AddGrantAuthorization(policyName, activityName, resourceTypes, resourceId)` fixes the resource at registration, so `GET /orders/{id}` was inexpressible and *may approve **this** order* could not be stated at all through a named policy. The new package supplies both. `AddHttpGrantAuthorization()` derives the user and tenant from the `ClaimsPrincipal` your existing authentication scheme already established — it performs no authentication of its own — and registers a policy provider that understands convention-based names, so `grant:Read:Order:{id}` reads the resource identifier from the matched endpoint's route at request time and one policy covers every order. Apply it with `[RequireGrant("Read", "Order", "id")]`, which is strongly typed and works on both hosting styles — a controller action carries it as an attribute and a minimal API endpoint passes an instance to `RequireAuthorization`, so the third argument names the route parameter rather than a resource identifier. Where a seam accepts only a string, `GrantPolicyName.For`, `ForRouteValue` and `ForResource` build the equivalent name. `GrantAuthorizationHttpOptions` maps the user and tenant claims, which identity providers disagree about, and `DefaultTenantId` covers a single-tenant host whose provider issues no tenant claim. Any policy name that does not begin with `grant:` resolves exactly as before, so existing named policies keep working and `AddGrantAuthorization` is unchanged. The package is separate rather than folded into `Excalibur.A3` so that workers, serverless functions and console hosts are not forced onto the ASP.NET Core shared framework.

  Failures are now distinguishable rather than a uniform `403`. An unauthenticated caller receives a `401` challenge. A caller whose user or tenant cannot be resolved is denied with a warning naming the cause. A resource-scoped policy on an endpoint whose route declares no such parameter is denied with a warning naming the parameter, and is never downgraded to the broader unscoped check, which would grant more than the policy asked for. And a missing registration fails at host start with the call that fixes it, instead of turning every request into a denial that looks exactly like a real one.

  ```csharp
  builder.Services
      .AddExcaliburA3()
      .Services
      .AddHttpGrantAuthorization();

  app.UseAuthentication();   // before UseAuthorization
  app.UseAuthorization();

  app.MapGet("/orders/{id}", (string id) => Results.Ok(id))
     .RequireAuthorization(new RequireGrantAttribute("Read", "Order", "id"));
  ```

- **CloudEvents now travels on the ordinary send path for the AWS SQS, Azure Service Bus and Google Pub/Sub transports**, matching Kafka and RabbitMQ. Each already shipped a `CloudNative.CloudEvents`-conformant mapper (structured and binary mode) that `AddCloudEventsFor*(...)` registered — but nothing on the send path resolved it, so configuring CloudEvents changed nothing: the transport kept emitting its own native envelope. `AwsSqsMessageBus`, `AzureServiceBusMessageBus` and `GooglePubSubMessageBus` now accept the mapper and bridge the same way RabbitMQ/Kafka already did, so once you call `.AddCloudEventsForSqs(...)` / `.AddCloudEventsForServiceBus(...)` / `.AddCloudEventsForPubSub(...)`, every `PublishAsync` on that bus emits a CloudEvent — no separate opt-in at the call site.

- **A fenced outbox store's leadership high-water mark is now readable and, deliberately unsafely, resettable.** Presenting a fencing token below the store's recorded high-water is refused, correctly — but an empty claim is specified never to throw, so it looks identical whether there is simply no work due or your leadership token has gone stale, and nothing surfaced the recorded value to tell the two apart. This matters most when the token generator's own backing store is re-created (a namespace teardown, a deleted coordination lease): token issuance can restart below the outbox's already-recorded high-water, and the outbox then silently stops draining, forever, with no error anywhere. `IFencedOutboxStoreDiagnostics` — discovered the same way every other optional outbox capability is, `store.GetService(typeof(IFencedOutboxStoreDiagnostics))` — adds `GetFencingHighWaterAsync()` to read the recorded value directly, and `ResetFencingHighWaterAsync(newHighWater, force, ct)` to correct it. **`force` defaults to required for a reason: lowering the high-water re-admits a leader whose token now falls below the (lowered) value, which is the exact split-brain the fence exists to prevent.** Without `force: true`, a call that would lower the mark is refused and changes nothing; reach for it only to recover a fence you have independently confirmed is poisoned, never as a routine unstick button. Implemented on every store that implements `IFencedOutboxStore` — in-memory, MongoDB, Oracle, PostgreSQL and SQL Server.

### Fixed

- **A conformance kit no longer records a skipped arm as missing a contract the implementation
  satisfies.** `CacheTagTrackerConformanceTestKit` declines its two cross-instance arms when a tracker
  does not claim cross-instance stamp sharing -- an opt-in property of the backing store, not an
  interface. Both skips named `ICacheTagTracker` as the absent capability, which every tracker
  implements, so the record asserted something false about your implementation and could be read by
  tooling as an arm that reached a capability it never reached. The capability is now recorded as
  unnamed, which is what it is. If you derive from this kit, skip records for those two arms change
  accordingly; no arm's pass/fail behaviour changes.

- **The Operations Dashboard shows saga and dead-letter times correctly again.** Saga `dueAt` and
  dead-letter `enqueuedAt` values were rendered through a bare date parse, so a value carrying no UTC
  offset was read as the viewer's LOCAL time -- an operator in UTC+10 saw an overdue saga ten hours away
  from where it actually was, with nothing on screen indicating a conversion had happened. The parsing was
  corrected in source some time ago; the shipped browser bundle was never rebuilt from it, so the fix
  reached nobody until now. The dashboard's static assets are rebuilt here, and the drift gate that
  compares them against their source is green.

- **SOC 2 compliance registration no longer fails at startup on its defaults.** `AddSoc2Compliance(configuration)` enabled the Security category by default while registering no control validator for it, so resolving the options threw and the host never started. Coverage is now reported as a startup **warning** naming the uncovered categories and the registration that would cover them, which matches the documented contract: validators are opt-in, and a report generated with none registered states honestly that the criterion was not assessed. If you want the built-in validators, call `AddSoc2ComplianceWithBuiltInValidators(configuration)` as before.

- **The ahead-of-time compatibility table now states each package's status truthfully.** Twenty packages were listed as AOT-safe while containing members annotated as requiring reflection, in several cases while the same row's note described those diagnostics. Status is now stated per API, the way the .NET documentation states it: a package whose reflective path is annotated is listed as annotated, and the note names the clean alternative where one exists.

- **The Kafka and RabbitMQ package summaries said "CloudEvents support" when only publishing was implemented.** Both now say "CloudEvents publishing". The feature bullet was always accurate — it names `ICloudEventEncoder<TOutbound>` and describes outgoing formatting — but the opening sentence, which is the text nuget.org shows as the package description, was unqualified, and "CloudEvents support" reads as both directions. At that point, receiving a CloudEvent from a non-Excalibur producer was not implemented on any transport. Inbound decoding has since been added on every transport — see **CloudEvents on the receive path** under Added — so a package selected for inbound decoding now does it.

- **Oracle setup and migration scripts now stop the client when a statement fails.** Every shipped Oracle `.sql` script gained `WHENEVER SQLERROR EXIT FAILURE ROLLBACK`. Without it SQL*Plus exits `0` even when a `CREATE TABLE` hits `ORA-00955`, a privilege check fails, or a migration explicitly refuses — so an unattended pipeline recorded the step as applied and ran the next script against a database that was never changed. The schema-creation scripts are the ones a consumer runs first, so nothing downstream was safe when one of them failed quietly. If you `@` these from an interactive session, the non-zero exit now ends that session; issue `WHENEVER SQLERROR CONTINUE` beforehand to keep it.

- **SOC 2 availability controls no longer report as satisfied when they were never assessed.** `AVL-002` (performance monitoring) and `AVL-003` (backup verification) returned a successful result when the provider they depend on was absent or unconfigured — the code path that would have checked the control never ran, and the result did not say so. They now return a not-effective result carrying the specific gap and a partial effectiveness score, matching how the confidentiality validator already reports an absent declared mechanism. A generated report that previously showed these controls as satisfied on an unconfigured system will now show them as unmet, with the reason.

- **Twenty-two types that moved between assemblies resolve from where they used to live again.** Seven changes in this release moved public types across package boundaries — the namespace and the type name stayed the same, only the assembly changed — and **that is invisible to a source build but breaks a compiled one**: an assembly you built against an earlier version records the type as living in the package it left, and raises a `TypeLoadException` against the new layout. `[assembly: TypeForwardedTo]` now restores that resolution in the five origin packages: `Excalibur.Dispatch`, `Excalibur.Dispatch.Transport.Abstractions`, `Excalibur.A3`, `Excalibur.Data.CosmosDb` and `Excalibur.EventSourcing`. **Nothing to do**, whether you recompile or not.

  The forwarded types are `MessageContext`, `WellKnownHeaderNames`, `CircuitState`, `TagCardinalityGuard`, `IEventTypeRegistry`, `DeadLetterFilter`, `DeadLetterMessage`, `IDeadLetterStore`, `IDeadLetterStoreAdmin`, the four `CloudBatch*Operation` types, and the A3 authentication and authorization set (`AuthenticationState`, `IAuthenticationToken`, `AuthorizationPolicy`, `AuthorizationPolicyExtensions`, `IAuthorizationPolicy`, `IAuthorizationPolicyProvider`, `IPolicy`, `IPolicyProvider<T>`, `PolicyResult`).

  **If you are auditing our published API baselines, the removal rows for these types are a record of the move and not of a deletion** — the type is still there, reachable under its original assembly. The four compliance-store types listed above under *Removed* are the deliberate exception, and the entry there says why they could not be forwarded.

- **`CircuitBreakerOptions.OperationTimeout` is now applied.** It was documented, validated at startup, and read only by an adapter that nothing resolved -- so the timeout has never taken effect for any consumer. It now sits inside the breaker, where an operation that overruns surfaces as a failure the circuit counts rather than a hang the circuit cannot see. **If you set it and observed no timeout, that was this defect;** the value you configured now applies, so check it is the value you actually want before upgrading.

- **Legal holds were not enforced by the full-stack metapackages.** `AddExcaliburPostgres` and `AddExcaliburSqlServer` with `UseCompliance = true` registered an erasure store but no legal-hold service. Erasure consults legal holds through an optional dependency and skips the check when that service is absent, so erasure requests completed without consulting holds — irreversibly, and without any error. Registering the provider's legal-hold store by hand did not help: the store holds the rows, the service is what erasure asks for. Both metapackages now register the full compliance set, and erasure refuses to start when no legal-hold service is present. A deployment that genuinely operates no legal holds declares this with `ErasureOptions.OperatesNoLegalHolds = true`; this is a deliberate breaking change to startup, because the alternative is a silent one to your data.

- **Deleting an Azure Logic Apps scheduled job that no longer exists now reports not-found instead of throwing or silently succeeding.** The delete path resolves the workflow with a non-throwing lookup, so a missing workflow is a clean `false` while a missing resource group still surfaces as the configuration error it is.

- **The AWS scheduler job provider no longer disposes the `IAmazonScheduler` client it was given.** The client is the container's shared singleton; disposing it from the provider left every other consumer with a disposed client at shutdown, depending on disposal order. Disposing the provider now disposes nothing it did not create, matching the Google provider.

- **`MongoDbInboxOptions.EnableTransactions` against a standalone server now fails at startup, not on the first message.** MongoDB multi-document transactions require a replica set or sharded cluster; a standalone `mongod` rejects `StartTransaction()`. Previously nothing caught the mismatch until the first transactional handler ran, in production, under load. Registering the MongoDB inbox now makes a `hello` round trip against the configured server and fails options resolution up front when transactions are enabled but the deployment cannot honour them, naming the option and the reason. A builder-supplied `IMongoClient` or client factory is unprobed -- that consumer owns the client's connection and topology directly.

- **Registering the RabbitMQ transport twice no longer replaces the confirm-mode channel it already registered.** The keyed confirm-channel registration is now additive, matching its documented contract, so a second `AddRabbitMQTransport()` call cannot silently swap the channel a consumer already configured.

- **A second change-feed subscription that checkpoints the same Cosmos DB container now fails fast at registration instead of silently sharing one checkpoint.** Two subscriptions writing one continuation token would each resume from the other's position; the collision is now detected and refused with a message naming both subscriptions.

- **Re-running the Oracle event-store tenant-totality migration no longer fails with ORA-01442 on an already-NOT-NULL column.** The script's comment claimed the step was idempotent; against real Oracle it was not. The step now guards the constraint the way the SQL Server sibling does.

- **The outbox fencing startup guard's error message no longer tells you SQL Server's leadership fence is best-effort.** It isn't: SQL Server records its fencing high-water in the same kind of dedicated, durable control table Postgres and Oracle use, monotonically advanced and never overwritten, and it survives cleanup of the sent, token-bearing rows exactly as theirs does. The message you would only see if this guard actually fired named a real weakness that does not exist on this store and could have led you to treat its leadership fence as weaker than it is.

- **`OracleEventStore.AppendWithOutboxStagingAsync` now reports a lost concurrency race the same way `AppendAsync` does, instead of surfacing a raw database exception.** Two callers racing to append past a stale version could both pass the in-transaction pre-check; the loser previously always saw a raw `OracleException`/`OperationFailedException` from the underlying unique-constraint violation, rather than `AppendResult.CreateConcurrencyConflict` -- an inconsistency with the plain, non-transactional append path, which already classified this correctly. A genuinely different failure (not a lost race) still propagates as a thrown exception, unchanged. `SqlServerEventStore` already had this classification; the two providers' transactional append now agree, and `ITransactionalEventStore.AppendWithOutboxStagingAsync`'s XML docs state the contract explicitly.

- **`UseMongoDB()`, `UseRedis()` and `UseSqlServer()` leader election now wire the outbox's leader-fencing gate, matching Consul/Kubernetes/InMemory/Postgres/the SQL Server health-based path.** Previously, registering leader election through one of these three entry points alongside an outbox left the outbox's leader gate unregistered; the outbox's own startup guard already refuses to start in that state rather than draining unfenced, so this was never silent data corruption -- but it meant a consumer on these three providers hit a startup failure the other providers' consumers never saw, for no reason tied to their choice of provider. `UseSqlServerFactory()` (the multi-election factory pattern) is unaffected and remains unfenced by default: it has no single canonical election to gate the outbox on, and a consumer using it for outbox leadership must still call `WithLeaderElection()` explicitly against a specific named election.

- **Optional: a load can now verify that the event stream still reaches its snapshot.** With a snapshot at version 50 over a stream whose events stop at version 40, the events after the snapshot load as zero rows -- the same result as the ordinary case where the snapshot is simply current. The existing version-hole check needs a first event to compare against and has none here, so such a load rehydrates from the snapshot alone and returns an aggregate at a version its own stream never reached. Set `EventSourcedRepositoryOptions.VerifyStreamReachesSnapshot` to `true` and that load throws an `InvalidOperationException` naming the aggregate, the snapshot version, and the highest version actually stored.

  **Off by default, and the default costs nothing.** This framework never removes events below a snapshot, so it cannot produce the damage this detects -- a stream that stops short of its snapshot comes from outside: a manual deletion, a partial restore, or an external retention job trimming the event table. **Turn it on if anything other than this framework deletes from your event store.** The cost when enabled is one indexed maximum-version query per load whose snapshot is already current, which is the ordinary state of a snapshotted aggregate; loads that return events cost nothing extra.

  Detection uses a new optional capability, `IEventStoreVersionProbe`, resolved the way the other event-store capabilities are. Nothing is required of a provider: a store that does not implement it is never queried and is never verified, whatever the setting. SQL Server, PostgreSQL and the in-memory store implement it; the remaining providers can adopt it where the answer is a cheap indexed maximum. A decorator that cannot answer for the whole stream does not forward it, so a tiered store whose hot tier has been trimmed is not mistaken for a truncated one.

- **BREAKING: `DomainEvent.CorrelationId` and `.CausationId` are no longer settable, and they read a key the framework's own enrichment never wrote.** Taking the breaking half first, because it is the half that stops your build: the `init` accessors are removed and both properties are now computed from `Metadata`, so `new MyEvent { CorrelationId = "x" }` and `evt with { CausationId = "y" }` no longer compile, and an assembly compiled against an earlier pre-release throws at first use. They were independent backing fields that nothing downstream read — every event store and the repository read the metadata bag instead — so a producer setting the property wrote a value nowhere. Use `WithCorrelationId(...)` and `WithCausationId(...)`, which write the key that is actually stored and read. Appending events to an event store stamps a correlation id from the current `Activity` under one spelling of the metadata key; the public `CorrelationId`/`CausationId` properties looked for a different one. The practical effect: an event enriched automatically by the framework read back with `CorrelationId` and `CausationId` both null through the public property, even though a value had in fact been recorded, under a key the reader never checked. Setting either value yourself, by hand, on `Metadata`, already worked -- only the framework's own automatic path was affected. The six event stores that export CloudEvents (Cosmos DB, DynamoDB, Firestore, MongoDB, PostgreSQL, SQL Server) had the same mismatch on their own read side, so the exported CloudEvents correlation attribute was also empty for framework-enriched events on every one of them.

  The properties, the fluent `WithCorrelationId`/`WithCausationId` helpers, and all six stores now agree on one key. Events already written under the old, unread spelling remain readable: the properties still check it as a fallback, so nothing already in your event store needs migrating, and nothing you set by hand stops working. There is no data loss and no security exposure here -- this is a read-side defect in a property, not a write-side one in your data -- so this is not accompanied by a security advisory.

- **`AddGrantAuthorization` registered the grant authorization handler as a singleton over per-request state.** The handler resolves the A3 authorization policy provider, which is registered scoped because it reads the current caller's identity and ambient tenant. A singleton cannot hold a scoped dependency: with scope validation on — the default in the Development environment — the container refused to build at all, and with it off the handler captured the first request's provider for the lifetime of the process, so every later request was authorized as that first caller, in that first caller's tenant. The other registration path, `AddExcaliburAuthorization`, already registered the same handler as scoped, and `TryAddEnumerable` de-duplicates by implementation type — so which lifetime a host ended up with was decided by the order the two calls happened to run in. Both now register it scoped. No signature changed and no call site needs editing.

#### Dispatch, resilience and observability

- **A reconnecting transport subscriber now enforces a lower bound on its backoff, so a schedule returning zero or a negative value can no longer stop it consuming.** The reconnect loop is uncapped deliberately -- a subscriber that gave up would stop consuming with no error and never resume -- which leaves the caller-supplied schedule as the only thing governing its pace, and nothing constrained what that schedule could return. Three values broke it in three different ways against an inner subscription that keeps faulting: zero re-subscribed as fast as the machine allowed and pinned a core; a negative value was rejected by the timer, and that rejection was raised outside the handler that catches receive faults, so the whole subscription ended; and `Timeout.InfiniteTimeSpan` was accepted and waited forever, leaving a subscriber that had stopped after a single fault and looked idle rather than broken. A delay below one millisecond is now raised to it and logged once, naming the schedule and the floor. One millisecond is the largest bound that cannot override a real choice -- the platform timer is coarser than that, so no schedule can express a wait it shortens -- and the upper bound remains yours: nothing here caps how long your schedule grows. The documentation on the builder extension previously described the schedule as clamped without saying by whom, and now states which bound is enforced where.

#### Delivery correctness — outbox, inbox and deduplication

- **The MongoDB outbox stores every instant as a BSON date, and the TTL index does not expire messages
  sent by an earlier version.** The claim query compares against the server's clock, and that comparison
  is only expressible against a date; against the driver's default sub-document for a `DateTimeOffset` it
  was unconditionally true, so every message looked due whatever its lease said. The store reads both
  shapes wherever it compares an instant, so delivery on an upgraded collection is unaffected. What does
  not carry over is TTL expiry: MongoDB's expiry monitor acts only on a date and skips the older shape
  silently, so a deployment that relies on the TTL index alone and never runs the retention sweep retains
  its already-sent messages indefinitely. The retention sweep removes them either way. Rewrite the legacy
  instants in place once your rollout has completed — the count query and the update are on the
  [MongoDB outbox timestamps](https://docs.excalibur-dispatch.dev/docs/migration/mongodb-outbox-instant-format)
  migration page.

- **A superseded outbox leader, correctly refused by the fence, could still terminally dead-letter or fail a message it no longer owned.** When leader election fences the outbox drain, a stale leader is meant to be refused on its mark-sent attempt and go no further. Instead the refusal fell into the same general error handling as an ordinary delivery failure, which retried or dead-lettered the message on the stale leader's behalf — an unfenced write the fence exists to prevent. Two consequences were both reachable: a message could be moved to the dead-letter queue labelled as exhausted retries when it had, in fact, already been delivered by the current leader; or a message could be dead-lettered by the stale leader before the current leader ever got to it, so it was never delivered at all. A stale-leader refusal is now recognized specifically and aborts that message's drain cycle immediately, with no further write — the message is left exactly as claimed, for the current leader to resolve. This applies to every store that implements leadership fencing (in-memory, MongoDB, Oracle, PostgreSQL, SQL Server) and to both drain paths (`IOutboxProcessor` and `IOutboxPublisher`). **If you run leader election with a fenced outbox store, you were exposed to this on every leadership handover and no longer are.** Handlers must still be idempotent; the outbox is at-least-once by design.

- **The MongoDB outbox's leadership fence could be won by a superseded leader for a message it had already lost.** Fencing on this store checks a leader's token and then applies the guarded claim or mark-sent as a separate round trip — sound on its own, but a message a dispatcher had already claimed could be reclaimed by a fresher leader in the round trip between that dispatcher's own fence check and its later mark-sent, and the mark-sent mutation carried no term that could see this: it matched on the message id and its status alone. A dispatcher whose token had genuinely been superseded could therefore still mark a message sent after a newer leader had already reclaimed and was delivering it — with its own fence check having passed, correctly, at an earlier moment. The claim now stamps the presented token onto the message document in the same atomic write that performs the claim, and mark-sent's mutation requires that stamped token to be absent or no greater than the token it presents, evaluated in the same atomic write as the mutation itself — so a reclaim landing in that window is now visible to it. **If you run leader election against the MongoDB outbox store, a leadership handover could previously let two leaders act on the same already-claimed message; it no longer can.** A message marked sent without ever being claimed through the fenced claim is unaffected by this fix and remains subject to the store's scope-wide fence check alone, as documented in this store's guarantee contract. Handlers must still be idempotent; the outbox is at-least-once by design.

#### Change data capture

- **A Cosmos DB change-feed subscription tore down entirely the first time it failed to save its checkpoint.** The checkpoint save ran unguarded after the page's events had already been handed to the consumer, so a transient fault there (a throttled or momentarily unavailable checkpoint store) propagated out of the subscription and stopped it, even though nothing was actually lost -- the events were already delivered. Checkpoint saves now fail open: event delivery continues, the failure is logged, and a run of consecutive failures no longer silently widens the redelivery window forever -- after a configurable bound (`MaxConsecutiveCheckpointFailures` on `IChangeFeedOptions`/`CosmosDbEventStoreOptions`, default 10) the subscription reports itself degraded through a new `IsCheckpointDegraded`/`CheckpointLag` read surface on `IChangeFeedSubscription<TDocument>` (both default to a healthy/untracked state, so no other provider's subscription is affected), while continuing to deliver events. Durable checkpointing is opt-in and was previously silent on this failure mode entirely; if you have not registered a durable checkpoint store this does not affect you.

#### Configuration that never took effect

- **The Google Pub/Sub transport ignored a Pub/Sub client you registered, so it could not be pointed at the emulator or at non-default credentials.** The subscriber and publisher were built by calling the SDK's parameterless `Create()` every time, which resolves the ambient default credentials and the real service endpoint. A client you had constructed yourself and registered -- against the emulator, with a specific service account, or with tuned settings -- was never consulted, and nothing at the call site said so: the registration succeeded and the transport quietly talked to production Pub/Sub. Each is now resolved from the container first, keyed by the transport name you registered under, then unkeyed, and only then created from defaults. **If you have registered a `SubscriberServiceApiClient` or a `PublisherServiceApiClient` for your own use, the transport will now pick it up** -- that is the point of the change, but it does mean a client you registered for something else is no longer ignored. Register it keyed to a different name, or pass the settings you want through the transport's own options, if the two are meant to stay separate.

- **The default Azure Service Bus receive path had no substitution point, so it could only be exercised against a real namespace.** The session-enabled branch accepted a receiver seam and the ordinary branch did not, which meant the path almost every consumer uses was the one path nothing could stand in for -- a test, a local harness or a fake had to reach a live Service Bus or skip the path entirely. The ordinary branch now takes the same seam the session branch already did, and the underlying client is constructed only when no seam is supplied, so supplying one no longer requires a `ServiceBusClient` to be registered at all. Runtime behaviour with no seam registered is unchanged.

- **Setting a message priority on Azure Service Bus now says it is ignored, instead of dropping it in silence.** Priority is a first-class concept in the framework and RabbitMQ maps it to the broker's own priority field. Azure Service Bus has no equivalent, and its sender discards every framework-internal property, so the same message was prioritised on one transport and not the other with nothing to tell the two apart. It now logs a warning once per process naming the limitation and the remedy -- a queue per priority level, drained highest-first, which is the standard pattern where the broker has no priority field. Delivery is unchanged; only the silence is.

- **BREAKING -- scheduling a message through an outbox writer that cannot schedule now throws instead of sending it immediately.** `WriteScheduledAsync` fell back to a plain immediate write when the registered writer did not support scheduling, with no error and nothing logged. The message still arrived, so nothing downstream looked wrong -- a scheduled reminder, a delayed retry or a deferred compensation simply fired at once. It now throws `NotSupportedException` naming the writer and the remedy. If you see this on upgrade, your scheduled writes were never being scheduled: register a writer implementing `IScheduledOutboxWriter`, or call `WriteAsync` if immediate delivery was what you wanted.

- **On PostgreSQL and SQL Server, an exhausted fencing-token domain was retried and then reported as the wrong exception.** Each leader-election provider carried its own copy of the mint-with-retry loop, and the copies had drifted: only the Redis one stopped immediately when the token domain had no values left. The other two retried a permanently failing mint three times -- spending grace period during which the node still believed it might lead -- and then wrapped the result in a generic failure, so a caller catching the exception the fencing contract documents never saw it. There is now one implementation, in the abstractions package all three already reference, with the stop-immediately behaviour.

- **Ten more shipped migration scripts could leave a table with no key if their rebuild failed.** The same shape as the snapshot script above, swept across the inbox, outbox, saga and workflow schemas on SQL Server, PostgreSQL and Oracle: a constraint dropped before the conditions its recreate needs were established. The sharpest is the outbox dead-letter table, where an install whose tenant column was still nullable would lose its primary key when the column alter failed on the first null row -- one dead letter could then be stored twice under a single message id, and a redrive would replay it once per copy. On SQL Server and PostgreSQL each rebuild now runs in one transaction, so a failure leaves the table exactly as it was. Oracle commits schema changes implicitly and cannot be made atomic that way, so those scripts instead measure what the recreate requires before the drop and refuse having changed nothing.

- **An Oracle snapshot migration now refuses instead of half-applying, and two more scripts became re-runnable.** The script that moves snapshots onto a keyed sentinel warned about a table holding both a literal untenanted row and a null row for one aggregate, but the warning was advisory -- an unattended runner carried that collision into the rebuild, dropped the unique index and failed, leaving the snapshot store with no uniqueness at all. That is silent, because a snapshot is a cache the store is entitled to find, so a load simply returns whichever duplicate it reaches first. The check is now enforcing and is re-measured immediately before the drop. **A database already in that state is broken today and the script cannot repair it: resolve the duplicate snapshots and recreate the unique index by hand, then re-run.** Its not-null step is also guarded now, so a re-run no longer fails on an already-converted column. Separately, the Oracle inbox multi-tenant migration is re-runnable and refuses on named preconditions rather than failing partway, and the PostgreSQL inbox migration's key rebuild is now a single statement so a runner that splits files on semicolons still applies it atomically. Databases that migrated cleanly under the earlier scripts need no action.

- **Registering `AddOrderingValidation()` rejected every message in the application, and the documentation said it worked.** The middleware registers globally and declares no narrowing, so it saw every dispatch -- outbound sends and plain in-process commands included -- and required each to carry an ordering sequence. Nothing ever stamped one: the function that lifts a transport's native sequence onto the context was never called from anywhere. Seven places in the shipped documentation said the stamp happened automatically at a first-party receive boundary, and two of them contradicted each other about Pub/Sub. It now enforces only on messages that entered a receive path where ordering applies, and everything else passes through. Stamping is yours to do, in the bridge that turns a received message into a dispatch -- call `TransportOrderingMetadata.TryStampOrdering` for a transport with a native sequence, or `SetOrderingSequence` with `MarkOrderingEnforced` for one without. If you tried this feature and reverted it, that is why.

- **Materialized view catch-up recorded the wrong number as its checkpoint, so views could stall or double-count.** The global stream is ordered and read by the event store's global position, but catch-up and rebuild saved the last event's per-aggregate VERSION instead -- a small number that restarts at 1 for every aggregate. Resuming from it re-reads an unrelated stretch of the stream: either the same batch forever, with no progress and one log line per event per pass, or events that were already applied, counted a second time into an accumulating view. It now checkpoints the global position, and refuses with an actionable message if the store leaves that unset rather than silently restarting from the beginning on every run. If a view looks stalled or its totals look too high, rebuild it.

- **A snapshot migration could leave the table with no primary key and no index at all.** The SQL Server script that rebuilds `PK_EventStoreSnapshots` as nonclustered dropped the constraint before checking that the key columns were non-nullable. Where the tenant column was nullable the drop succeeded and the recreate failed, leaving the table a heap -- less protected than before the script ran, with the uniqueness that stops a cross-tenant snapshot overwrite gone. It now refuses before touching anything if any key column is nullable, naming the columns and the repair, and the rebuild runs in one transaction so the table keeps its existing key if the recreate fails for any other reason. If you already ran the earlier version and your snapshot table has no primary key, backfill the tenant column, `ALTER COLUMN` it to `NOT NULL` in its own batch, then re-run this script.

- **`SecureElasticRepositoryBase.IsIpInRange` is no longer abstract and ships a correct default.** Every consumer inheriting this base had to write their own CIDR matcher, and this predicate decides whether a caller is blocked -- so a subtly wrong one silently widens a blacklist or a whitelist. The built-in implementation handles CIDR ranges and literal addresses for IPv4 and IPv6, compares addresses parsed rather than as text so equivalent spellings match, and logs a warning for an entry it cannot parse instead of failing to block without a trace. Existing overrides are unaffected and still take precedence.

- **Pub/Sub flow-control limits were validated nowhere, and a negative silently meant "use the default".** A validator existed for them but was never registered, and could not have been -- the limits are nested inside `GooglePubSubOptions`, so nothing resolves an `IValidateOptions<T>` for them. The registered parent validator now checks them. It had also required both limits to be greater than zero, which contradicted the subscriber registration's documented treatment of zero as "leave the limit to the client library"; zero is accepted and only a negative is rejected, which previously failed the registration's own test and became the library default without saying so.

- **Everything you passed to `AddJsonSerialization` was discarded.** The registration built the JSON serializer with its own defaults and never consulted the options object it had just configured, so a naming policy, a converter, a source-generated context or any other setting you supplied had no effect whatsoever -- the serializer behaved exactly as if you had called `AddJsonSerialization()` with no arguments. The options now reach the serializer. Payloads written by a host that configured a naming policy or a converter will change shape to match what you asked for, which is the shape the setting always described; if anything reads those payloads without going through this serializer, check it agrees.

- **`WriteIndented`, a custom encoder and a lowered `MaxDepth` were ignored on every string and pooled path.** These three are carried by the writer rather than by the serializer options, and the pooled writer was created with its own defaults, so they applied only on the paths that did not use one. They are mirrored onto the writer now. A host that set `WriteIndented` will start seeing indented output where it previously got compact output, and a lowered `MaxDepth` will now actually reject payloads deeper than the limit.

- **A SQL Server audit retention window set on the provider options was read by nothing, so audit events were kept for seven years regardless.** `SqlServerAuditOptions.Retention` sits beside the connection string and the schema name, which is where a retention window looks like it belongs, and it carries `RetentionPeriod` and `CleanupInterval` with the same names and the same defaults as the options the sweep actually reads. Only `EnableRetentionEnforcement` was projected onto those; the other two were connected to nothing, so a host that set a ninety-day window there got no error and kept every audit event for the built-in seven-year default -- an over-retention that is visible only years later, and only to whoever asks why the data is still there. All three now project onto the core retention options at registration, so setting either surface works. A value is carried across only when it differs from the SQL Server block's own default, so registering the store never replaces a window you had already set on the core options, and the outcome does not depend on which registration you called first. `CleanupBatchSize` is the store's own delete batch size and is unchanged. **On upgrade, a host that set a shorter window on the provider block will begin deleting audit events it had been retaining** -- that is what the setting always said it would do, so check the value is the one you intend before you upgrade.

- **Configuring `DispatchOptions.Features` or `DispatchOptions.CrossCutting` before `AddDispatch` was silently discarded.** `DispatchBuilder`'s own options-registration step assigned `opt.Features = _options.Features` and `opt.CrossCutting = _options.CrossCutting` -- replacing the whole object your earlier `Configure<DispatchOptions>(...)` had already set properties on, rather than reading it. Two documented patterns hit this directly: the auto-freeze guidance on `CrossCutting.Performance.AutoFreezeOnStart` and the correlation guidance on `Features.EnableCorrelation`, both of which say to configure before `AddDispatch`. It also silently disabled the framework's own default -- `AddDispatch(params Assembly[])` turns on `CrossCutting.Performance.AutoPromoteStatelessHandlersToSingleton` by default, and that default was being turned back off the moment options registration ran, so handlers that should have been promoted to a shared instance were freshly activated on every dispatch instead. Both properties are now mutated in place, and only where the builder was actually asked to change something -- a value differing from its type default -- so a property you set before `AddDispatch` survives regardless of which registration ran first, the same rule the SQL Server audit-retention fix above already established for its own options. This was reachable only after a separate fix made `AddDispatch(params Assembly[])` register options validation at all; that fix was correct and stays -- it made a pre-existing defect reachable, it did not create one.

#### Auditing and compliance

- **BREAKING — `ErasureStatus.DaysUntilDeadline` is a method now, not a property.** It read ambient `DateTimeOffset.UtcNow` inside a DTO getter, which cannot take an injected clock, so the value was untestable at a boundary and changed on every read. It is now `DaysUntilDeadline(DateTimeOffset asOf)`; pass `TimeProvider.GetUtcNow()`.

### Removed

- **BREAKING -- a repo-wide audit removed subsystems that shipped, registered, and resolved to nothing.** Everything in the six entries below was exported or registered, was reached by no code in any tree, and in most cases re-implemented something the .NET platform or the vendor SDK already does. **If your build breaks on one of these, the capability you were calling was never running** -- the replacement named in each entry is what was doing the work, or what should be.

- **BREAKING -- the Google Pub/Sub batching, poison-detection and work-distribution subsystems are removed** (about fifty public types, including `IBatchReceiver`, `IBatchProcessor`, `IBatchingStrategy`, `AdaptiveBatchingStrategy`, `SizeBoundBatchingStrategy`, `TimeBoundBatchingStrategy`, `BatchReceivingBuilder`, `IPoisonMessageDetector`, `IPoisonDetectionRule`, `PoisonDetectionOptions`, `IRetryPolicyManager`, `RetryPolicyManager`, `PubSubRetryPolicyOptions`, `IDeadLetterAnalyticsService`, `DeadLetterAnalytics`, `DeadLetterQueueBuilder`, `IWorkDistributionStrategy` and its three strategies, `OrderingKeyManager`, `ThreadUtilizationMonitor`, and the `PubSubBatchReceivingServiceCollectionExtensions` registration). **Each re-implemented something already present:** batch receiving sat beside `SubscriberClient`'s own flow-controlled pull, work-stealing distribution sat beside a thread pool that work-steals, and the poison-detection and retry engine re-declared interfaces the core package ships. **Use `SubscriberClient`'s flow control for receive concurrency, the core poison-message handling (`UsePoisonMessageHandling`) for poison policy, and the transport's dead-letter configuration for DLQ routing.**

- **BREAKING -- the AWS long-polling optimiser and high-throughput SQS processor are removed** (nineteen public types, including `ILongPollingReceiver` and its three segregated interfaces, the eight `LongPolling*Options` types, `HighThroughputSqsChannelProcessor`, `HighThroughputSqsOptions`, `HighThroughputSqsPollingOptions`, `ReceiveOptions`, `ReceiverStatistics`, `OptimizationStatistics`, `SqsPollingStatus`, `HealthStatus`, and the `LongPollingServiceCollectionExtensions` registration). **It adapted a value the AWS SDK takes directly:** `ReceiveMessageRequest.WaitTimeSeconds`, which the three surviving receive paths in that same package already set inline. **Set `WaitTimeSeconds` on the receive request** -- that is what the optimiser was computing, when anything resolved it.

- **BREAKING -- `AzureLogicAppsSchedulerOptions` is removed.** It configured a scheduler that sat beside `ServiceBusSender.ScheduleMessageAsync`, which is what the Azure transport already uses to schedule a message. **Schedule through the transport**; there is nothing else to configure.

- **BREAKING -- the context-flow diagnostics subsystem is removed: `IContextFlowDiagnostics`, `ContextFlowDiagnostics` and `ContextFlowDiagnosticsExtensions`.** Nothing injected the interface and nothing resolved the implementation, so no context flow was ever recorded through it. **Message context propagation is observable through the standard `Activity` and `ActivitySource` instrumentation** the framework already emits.

- **BREAKING -- three buffer-pooling forwarding layers are removed: `IPooledObject`, `BclBufferPoolAdapter`, `BufferSegment`, `BufferStatistics` and `PooledDispatchMiddleware`.** They forwarded to `System.Buffers.ArrayPool<byte>.Shared` and added no behaviour of their own. **Use `ArrayPool<byte>.Shared` directly** if you were renting through them.

- **BREAKING -- the route health monitor and the zero-allocation router are removed: `IRouteHealthMonitor`, `RouteHealthMonitor`, `RouteHealthMonitorOptions`, `RouteHealthStatus`, `ZeroAllocationMessageRouter<TMessage>` and `ZeroAllocationMessageFilter<TMessage>`.** Nothing routed through the health monitor and the zero-allocation router had no callers in any tree, so neither influenced a routing decision. **Routing runs through the transport binding registry**, and route health is the transport's own circuit breaker, which the pipeline does consult.

- **BREAKING -- the Polly package's `RetryOptions` is renamed to `PollyRetryOptions`.** Two live public types were called `RetryOptions` -- one in the dispatch core, one in `Excalibur.Dispatch.Resilience.Polly` -- so a consumer using both held two types of one name in scope, and our own code carried `using` aliases at two call sites to tell them apart. **They are not duplicates and were not merged:** the Polly type carries knobs the core type has no business holding, and it could not be made internal because it is shipped surface on an adapter's options and a constructor parameter. Only the name changes; the properties, defaults and behaviour are untouched. **If you referenced `Excalibur.Dispatch.Resilience.Polly.RetryOptions`, or aliased it to work around the collision, use `PollyRetryOptions` and drop the alias.**

- **BREAKING -- the zero-allocation opt-in is removed: `ZeroAllocConfigurationExtensions` and `ZeroAllocPipelineExtensions`.** Every registration it performed was **already the unconditional default, or was overwritten immediately afterwards**: the pooled context factory and the handler-invoker choice are what standard composition already does, the pipeline mapping was replaced by the builder a moment later, and the serializer registration fed a factory with no production consumer. Its only real caller was a benchmark. **Remove the call; you already have the behaviour it advertised** -- opting in changed nothing a consumer could observe, which is why it goes rather than being kept as a no-op.

- **BREAKING -- the MongoDB and PostgreSQL compliance stores now ship in their own packages.** `MongoDbComplianceStore`, `MongoDbComplianceOptions`, `PostgresComplianceStore` and `PostgresComplianceOptions` have left `Excalibur.Compliance` for `Excalibur.Compliance.MongoDb` and `Excalibur.Compliance.Postgres`. **Their names and namespaces are unchanged** (`Excalibur.Compliance.Stores.MongoDb` / `.Postgres`), so this is a package reference to add and not a source edit: **add the provider package and call `AddMongoDbComplianceStore(...)` or `AddPostgresComplianceStore(...)`.**

  **Why this one is not smoothed over with a type forwarder, when other moves in this release are:** a forwarder lives in the package you left, so `Excalibur.Compliance` would have to reference the MongoDB and Npgsql drivers to name the types it forwards -- and it carries **no database driver at all** today. Every consumer of the compliance package, on any storage, would acquire both. **The break is the smaller cost, and it is the same principle that made the move right: a package should not force a driver on a consumer who does not use it.**

- **BREAKING -- `DataAccessOperation.Import` and `DataAccessOperation.Query` are removed.** Nothing in the framework ever produced either value, so no audit record was written with them and no reader had a branch that could fire. **If you switch on this enum, delete those two arms**; the remaining members (`Read`, `Write`, and the others) are unchanged and keep their numeric values, so a persisted record written by an earlier version still deserializes.

- **BREAKING -- the dispatch cache freeze surface is narrowed: `CacheFreezeStatus`'s public constructor, its `ProfileSelectionFrozen` member, and `DispatchCacheManager`'s public constructor.** The cache behind them was measurably slower than not having it, so it is gone and the status type no longer reports a freeze that cannot happen. **Nothing to migrate:** the manager is resolved from the container, and the freeze status is reported by the framework rather than constructed by a consumer.

- **BREAKING -- `CloudAppendResult.CreateFailure(string, double)` now requires a `MessageFailureKind`:** `CreateFailure(string errorMessage, double requestCharge, MessageFailureKind failureKind)`. The old overload carried only a message, so **every caller had to decide from prose whether a failure was transient** -- and get it right to avoid either retrying a malformed request forever or giving up on a throttle. **If you implement a cloud event store, classify from your own SDK's signal**, which is strictly better than a shared mapper: DynamoDB returns HTTP 400 for throttling exactly as it does for a malformed request, so the status code cannot discriminate there and the exception type is the only sound source.

- **Two service constructors changed and are noted only for completeness:** `Excalibur.Compliance.Erasure.ErasureService` takes an additional dependency so erasure can revoke an escrowed key before destroying it, and `InMemoryLeaderElection` / `InMemoryLeaderElectionFactory` changed with the fencing default. **All three are resolved from the container** by `AddGdprErasure` and `AddInMemoryLeaderElection`, so this reaches you only if you construct one directly in a test or a composition root of your own.

- **BREAKING -- the Elasticsearch security `OperationType` enum is removed**, with its `Read`, `Create`, `Update`, `Delete` and `BulkOperation` members. It was a second vocabulary for the same idea in the same namespace: `Excalibur.Data.ElasticSearch.Security.DataAccessOperation` is the enum the security monitoring path actually records against. **Use `DataAccessOperation`** -- its `Read` and `Write` members cover the create/update distinction the removed enum drew, and it is the one the shipped auditing surface takes.

- **BREAKING -- the `ICronJobStore` seam is removed, with its conformance kit.** `ICronJobStore`, `ICronJobStoreCrud`, `ICronJobStoreOperations`, `ICronJobStoreQuery` and `Excalibur.Testing.Conformance.CronJobStoreConformanceTestKit` are gone. The interface had one implementation -- an internal in-memory one -- no DI registration and no consumer, while a **shipped public conformance kit invited you to implement a contract with nothing to plug into**: an interface, one internal implementation, a kit to certify implementations that did not exist, and tests of the implementation. **Nothing is lost, because the capability lives elsewhere and always did.** The scheduler the framework registers, `RecurringDispatchScheduler`, resolves as `IDispatchScheduler` and takes `IScheduleStore`, which has a real registered implementation. **If you implemented `ICronJobStore` or certified against the kit, implement `IScheduleStore`** -- that is the seam the running scheduler actually reads.

- **BREAKING -- the Elasticsearch package's parallel key-management stack is removed: `IElasticsearchKeyManagement`, `IVersionedSecretStorage`, `EncryptionKeyType`, `KeyManagementProviderType`, `KeyGenerationResult`, `KeyRotationResult` and `KeyRotatedEventArgs`.** The data package carried its own key-management stack beside the compliance one; they were not two designs for one problem but two different problems sharing a noun. **The security consequence is the reason this is not a tidy-up:** the Elasticsearch field encryptor fetched raw key material and performed the crypto itself, while the compliance encryptor of the same name never touches key material at all -- it delegates to a provider registry and consults key management only to detect a shredded key. **Raw key bytes no longer cross into the data package.** **Use the compliance key-management contract** (`IKeyManagementProvider` / `IKeyManagementAdmin`) for field encryption and key custody. **Connection-credential storage is deliberately NOT converged into it** -- the compliance contract returns metadata and never raw material by design, so it structurally cannot serve a store whose job is handing back a password; that remains its own seam.

- **BREAKING -- the hand-rolled Elasticsearch resilience types are removed: `ElasticsearchCircuitBreaker`, `ElasticsearchRetryPolicy` and `IElasticsearchRetryPolicy`.** They re-solved retry and circuit-breaking in the package -- an attempt loop, a delay calculation, a half-open probe and a failure counter -- beside a library five sibling packages already depend on. Every Elasticsearch call now runs through one Polly `ResiliencePipeline`, ordered retry-outside/breaker-inside so each attempt counts as its own outcome against the breaker and an open circuit stops the calls instead of being retried against. **If you implemented `IElasticsearchRetryPolicy` or constructed either type, configure the pipeline through `ElasticsearchResilienceOptions`** -- the behaviour you were hand-supplying is now the package default.

- **BREAKING -- four fluent builder methods are removed from the Azure Storage Queue and Event Hubs transports.** `AzureStorageQueueTransportBuilderExtensions` and `AzureEventHubsTransportBuilderExtensions` are gone, taking `VisibilityTimeout(...)`, `MaxConcurrentMessages(...)`, `PollingInterval(...)` and `EnableDeadLetterQueue(...)` with them. **The builders themselves are unchanged** -- `IAzureStorageQueueTransportBuilder` and `IAzureEventHubsTransportBuilder` still carry `ConnectionString`, `StorageAccountUri`, `UseManagedIdentity`, `QueueName` and `ConfigureOptions`. **Set those four values through `ConfigureOptions(o => ...)`** on the transport's own options type, which is where every other setting for these transports already lived.

- **BREAKING -- the struct message-envelope pool is removed: `IMessagePool`, `IMessageEnvelopePool`, `MessageHandle<TMessage>`, `MessageEnvelopeHandle<TMessage>`, `MessageEnvelopePoolStats`, `ThreadLocalPoolStats`, `MessageEnvelopeOptions` and `MessageEnvelopePoolOptions`.** `AddStructBasedMessageEnvelopes` registered an envelope pool whose factory resolved a message pool that **nothing implements and nothing registers**. Because the factory was lazy it threw on first resolve rather than at startup, so a consumer who called that registration got the failure in whatever traffic first touched the pool rather than at composition. The capability was never finished and nothing depended on it. **`MessageEnvelope` and its extension methods are unaffected** -- it is a plain struct that works standalone and never involved a pool. **If you called `AddStructBasedMessageEnvelopes`, remove the call**; there is nothing to replace it with, and any code path that actually reached the pool was throwing.

- **BREAKING -- four empty registration types are removed: `DurableGrantStoreRegistration`, `DurableAuditStoreRegistration`, `DurableKeyProviderRegistration` and `DurableScheduleStoreRegistration`, along with `AddScheduleDurabilityGate`.** Narrowing the durability gate installers to `internal` moved the *methods* and left their containing `public static class` types behind with nothing callable on them -- still in IntelliSense, still in the shipped baseline, and useless to anyone who found one. **Nothing to migrate:** these types never had a member you could call after the installers moved. If your code names one, delete the reference; the durability gates are wired by the package's own registration and were never yours to install. *(Worth knowing if you maintain an API baseline of your own: the analyzer did not catch this, because a removal record was written for each method and none for the types, and `RS0017` fires for a symbol that has gone, not for one that has been emptied.)*

- **BREAKING -- `FirestoreEmulatorHelper` is removed.** It was shipped public API with no remaining callers, and it encoded a footgun: it set the process-wide Firestore emulator host, so two test classes that each brought up their own container overwrote each other and adding a class broke the one already passing. **If you used it, point your tests at one emulator container per collection and set the emulator host once for the process** rather than per fixture -- which is what the framework's own Firestore tests now do.

- **BREAKING -- the core package's duplicate `InMemoryInboxOptions` is removed.** `Excalibur.Dispatch.Options.Delivery.InMemoryInboxOptions` was a shadow of `Excalibur.Inbox.InMemory.InMemoryInboxOptions`, sharing its bare name across two namespaces with no consumers of its own. It was deleted rather than reconciled because the surviving type is the one the in-memory inbox actually reads: the core copy was a second way to configure something that ignored it, so a consumer who set it saw no effect and no error. **Configure the in-memory inbox through `Excalibur.Inbox.InMemory.InMemoryInboxOptions`**, and drop any `using` alias you added to tell the two apart.

- **BREAKING -- the saga outbox is removed: `WithOutbox(...)` and `SagaOutboxOptions`.** `ISagaBuilder.WithOutbox(...)`, `Excalibur.Saga.Outbox.SagaOutboxOptions` and its `PublishDelegate` are gone. **Read this even if your build still passes: the delegate was never called.** It was public, documented and inert -- the only code that would have invoked it was a mediator nothing resolved -- so a saga configured this way buffered its integration events and published none of them. The seam was deleted rather than wired because wiring it could not have kept the promise: the coordinator saves saga state and then flushes the buffer as two operations with no shared transaction, and the dedup mark rides in the saved state, so a failure between the save and the flush commits *already processed* and loses the messages permanently -- redelivery is skipped and never re-buffers. **Publish integration events from a saga through the transactional outbox** (`Excalibur.Dispatch.Options.Delivery` and the outbox store for your database), which stages the message in the same transaction as the state change.

- **BREAKING -- `SagaVersionAttribute` is removed, with the saga state-versioning seam.** The attribute was public, but `ISagaStateMigrator` -- the interface a consumer had to implement for the attribute to mean anything -- was `internal` and had no implementations, and nothing in the package referenced the versioning namespace. The shipped example showed a consumer writing a migrator against a type they could not name from outside the assembly, so the documented workflow could not compile for the audience it was written for. **Nothing to migrate to yet:** version your saga state in your own payload -- a version field on the state type, branched on when you load it -- until a migration seam ships that a consumer can actually implement.

- **BREAKING -- `ICircuitBreakerPolicyFactory` is removed, and `CircuitBreakerMiddleware`'s public constructor changed.** The middleware kept a private dictionary of a private state machine while the same assembly already shipped a policy, a registry and a Polly implementation -- two breakers over one options type, neither aware of the other, and the middleware driving half-open by hand. It now resolves one shared circuit per key from the registry, so the outbox, the inbox and the pipeline observe the **same** circuit for the same dependency instead of three private ones. **If you constructed the middleware directly or implemented the factory, resolve `ITransportCircuitBreakerRegistry` and let it own the circuit**; the per-call options argument the factory took has no equivalent, because a circuit shared across callers cannot take its configuration from one of them.

- **BREAKING -- `IUtf8JsonWriterPool` is now internal, and `DispatchJsonSerializer`'s constructor no longer takes one.** The interface described the shape of an internal pooling detail and was about to be frozen at the API freeze; nothing outside the assembly has ever supplied one -- no sample, no benchmark, no consumer. The `writerPool` parameter is gone from the public constructor and lives on an internal one. **If you passed `writerPool:`, drop the argument**; the other parameters and the pooling behaviour are unchanged.

- **BREAKING -- the abstractions package no longer exports a second `MessageValidationContext`.** `Excalibur.Dispatch.Validation.MessageValidationContext`, with its `MessageId`, `MessageType` and `Properties` members, is removed. It was a duplicate name: the validation pipeline has always used `Excalibur.Dispatch.Middleware.Validation.MessageValidationContext`, which carries the message and its `IMessageContext` rather than a message id and a `Type`, and that is the one `IMessageValidationService.ValidateAsync` takes -- so the abstractions copy was never on the path a validator is called through, and a consumer holding both namespaces had two types of one name in scope. **If you referenced the abstractions type, use the middleware one**, constructed from the message and the message context you already have in a validator; there was no code path that handed you the removed one to migrate from.

- **BREAKING -- the Outbox package no longer exports an inbox configuration type.** `Excalibur.Outbox.InboxOptions`, `InboxBatchOptions` and `InboxPreset` are removed. They were unreachable: the constructor, the builder interface and the four preset factory methods were all internal, so nothing outside the assembly could construct or configure them -- and nothing inside read them either. Both the inbox processor and the message inbox bind `Excalibur.Dispatch.Options.Delivery.InboxOptions`, which is the surface a consumer can actually set, and the shipped API baseline records that in their published constructor signatures. The only effect the second copy had on a consumer was to make naming the live type from a file that imported both namespaces a compile error, which four of our own test files carry a disambiguating alias for. **Set inbox options on `Excalibur.Dispatch.Options.Delivery.InboxOptions`**, through `services.Configure<InboxOptions>(...)` like any other options type; the preset factories had no reachable equivalent to migrate from.

- **BREAKING -- `ITenantPlacementStrategy` is removed, with both of its implementations.** It described automatic placement of a tenant the shard map does not name, and the documentation said that placement happened. It did not: nothing in the framework resolved the interface or constructed either implementation, no registration existed for it, and no type took one as a dependency -- so a consumer who implemented the interface had nowhere to hand it. The shipped registration example could not even compile, because both built-in strategies were internal. The capability cannot be honest at this seam: the shard map is a fixed mapping built once when you register it, with no assignment path and no durable store behind it, so a strategy consulted per process would choose a different shard for the same new tenant in each process and after each restart -- splitting one tenant's data across shards with nothing to report it. Placing a tenant is a decision that must be made once and recorded, which is a job for the system of record that owns your tenant roster, not for a routing lookup on the data path. **Nothing to change in your code unless you implemented the interface**, in which case the type it was handed to never existed. Add a new tenant to the mapping the shard map is built from before that tenant's first request; unknown tenants continue to route to `ShardMapOptions.DefaultShardId` when you set one, and to raise `TenantShardNotFoundException` when you do not.

- **BREAKING -- `IMiddlewareExecutor` is removed, with its only implementation.** The interface and `DefaultMiddlewareExecutor` referenced nothing but each other and a unit test of the implementation itself: no production code constructed the executor or resolved the interface, and it was never registered in DI. The middleware pipeline runs through `DispatchPipeline`, `DispatchMiddlewareInvoker` and `MiddlewareChainBuilder`, which sit in the same folder and are what `AddDispatch` actually wires -- so this was a second, unreachable executor beside the live one. If you were implementing it, implement `IZeroAllocationMiddleware` and let the pipeline compose your middleware, or call `IDispatcher` directly.

- **BREAKING -- `IJobOptionsHostedWatcherService` is removed.** It declared no members of its own -- it was `IHostedService, IDisposable` under a different name -- and nothing ever resolved it: the Quartz registration adds `JobOptionsHostedWatcherService<TJob, TOptions>` as an `IHostedService`, which is how the host starts it. Depend on `Microsoft.Extensions.Hosting.IHostedService` (and `IDisposable`), which the class still implements and which the host already understands.

- **BREAKING -- the entire `Excalibur.Dispatch.CloudNative` namespace is removed: `ICloudNativePattern`, `IPatternObserver`, `IPatternObservable`, `PatternMetrics`, `PatternStateChange`, `PatternHealthStatus` and `CircuitBreakerMetrics`.** Nothing in the framework ever implemented `ICloudNativePattern` -- its one derived interface was deleted with the duplicate circuit-breaker seam -- so the observer contract described a pattern that did not exist, and the two metrics classes were mutable bags nothing wrote to. For circuit-breaker measurements ask the policy: test your `ICircuitBreakerPolicy` for `ICircuitBreakerDiagnostics` (`ConsecutiveFailures`, `LastOpenedAt`) and for `ICircuitBreakerEvents` (`StateChanged`), and read `ICircuitBreakerPolicy.State`, which is the `CircuitState` the breaker actually runs on. For everything else the framework publishes its measurements through `System.Diagnostics.Metrics`, so collect them with your OpenTelemetry configuration; to observe a stream of changes use `IObservable<T>`/`IObserver<T>` rather than a bespoke subscribe/unsubscribe pair.

- **BREAKING -- the cache members move from `ICacheable<T>` to a new non-generic `ICacheable` that it derives from.** If you implement `ICacheable<T>` normally, nothing changes: your members satisfy the base through the hierarchy. Only an EXPLICIT implementation needs editing -- `string ICacheable<MyResult>.GetCacheKey()` becomes `string ICacheable.GetCacheKey()`. The reason is that none of those members ever used the type parameter, and while they sat on the generic interface the caching middleware could not name a closed type to match against: it walked each message's runtime interfaces and invoked every member through reflection, on the cache hot path, unanalysable by the trimmer. Cacheability is now a type test and the members are called directly.

- **BREAKING -- `IPostgresAuditLoggingBuilder` is removed.** No consumer could reach it: unlike its seven sibling audit packages, the Postgres one never shipped a registration overload accepting the builder, so nothing outside its own tests ever constructed one. Configure the Postgres audit store with `AddPostgresAuditStore(o => ...)` or the `IConfiguration` overload, which is what every working caller already did. Note that three of the builder's methods were never supported by the store regardless -- it reads a connection string and has no way to accept a pre-configured `NpgsqlDataSource` -- so this removes a surface that could not have worked, not one that did.

- **BREAKING -- four telemetry and feature switches that controlled nothing are removed: `DispatchTelemetryOptions.EnableEnhancedStoreObservability`, `EnablePipelineObservability`, `EnableHotPathMetrics`, and `DispatchFeatureOptions.EnableStructuredLogging`.** No code read any of them, and no feature existed behind the three telemetry ones. They were set by all three built-in telemetry presets, whose comments read "Reduced overhead" and "Disabled for performance" -- so a host choosing the production profile to lower observability cost lowered nothing. Delete any assignment. Choose which meters and activity sources you collect through your OpenTelemetry configuration, which is where that decision belongs, and control log verbosity through the logging configuration rather than a framework flag. The remaining switches on both types are read and continue to work.

- **BREAKING -- the Pub/Sub adaptive flow-control types are removed: `AdaptiveFlowControlStrategy`, `PubSubFlowController`, `FlowControlMetrics`, `FlowControlMetricsSnapshot`, `AckError`, and the eight adaptive settings on `PubSubFlowControlOptions`.** Nothing resolved the strategy, so none of it ever ran, and `EnableAdaptiveFlowControl` defaulted to `true` -- the documentation said adaptive flow control was on while nothing adjusted anything. It could not have worked where it sat: the client library takes flow-control settings when the subscriber is built and offers no way to change them afterwards, so limits recomputed at runtime had nowhere to go. `MaxOutstandingElementCount` and `MaxOutstandingByteCount` are unchanged and still applied. `AckError` had no producer; acknowledgement failures are reported through the transport's logging.

- **BREAKING -- `ResilienceOptions` is removed, along with the `UseResilience` overload that took it.** Its four settings were never read by anything: retry counts, timeouts and the circuit-breaker switch are owned by `RetryOptions` and `CircuitBreakerOptions`, which the middleware and the Polly adapters actually consult. So the type was a second, silent place to set knobs that already had a home -- our own documented example, `UseResilience(res => res.DefaultRetryCount = 3)`, changed nothing. Call `UseResilience()` and configure the real options: `services.Configure<RetryOptions>(o => o.MaxRetryAttempts = 3)` and `services.Configure<CircuitBreakerOptions>(...)`.

- **BREAKING -- `DispatchPatternsJsonOptions.SerializerOptions` is replaced by `ConfigureSerializer`.** It was a finished `JsonSerializerOptions` instance, and the serializer layers your settings over its own transport defaults rather than accepting a prepared instance -- so the object you mutated could never be handed to it. Configuration is now a delegate that runs last and can override any default. Replace `options.SerializerOptions.X = v` with `options.ConfigureSerializer = json => json.X = v`.

- **BREAKING -- the `AddJsonSerialization(IConfiguration)` overload is removed.** Neither member of the options type can be expressed in configuration -- one is a delegate and the other a source-generated context -- so binding a section to it could never set anything. Use the delegate overload.

- **BREAKING -- `CacheOptions.Memory` and `DispatchMemoryCacheOptions` are removed.** The type restated three properties of the runtime's own `MemoryCacheOptions` -- `SizeLimit`, `CompactionPercentage` and `ExpirationScanFrequency` -- under the same names, and nothing read any of them. Configure the real thing: `services.Configure<MemoryCacheOptions>(...)`.

- **BREAKING -- `TimePolicyOptions.Observability` and `TimePolicyObservabilityOptions` are removed.** Delete any assignment. Its only setting, `LogTimeoutEvents`, was never read by anything: setting it `false` suppressed nothing, so removing it takes away a control you did not actually have. It was additionally assigned `true` in two places inside the framework -- its own default -- which made it look wired.

- **BREAKING -- `ZeroCopyScopeStatistics` and `TransportPollingStatistics` are removed.** Neither was ever populated. They were public shapes for statistics that no code produced, so any consumer holding one only ever saw the values they set themselves. Delete the reference; there is nothing to migrate to because there was never a source of these numbers.

- **BREAKING -- `PipelineProfileSynthesizer` is now internal.** It computes middleware ordering for pipeline profiles and was never something to construct or call yourself: the only production caller is the dispatch builder, which resolves it from the container. Nothing you write should reference it, and if you did, the ordering it produces is already what your configured profile gives you. This is the internal-first default applied to a type that was public by accident rather than by decision.

- **BREAKING -- `IMessageResult.IsSuccess` is removed; use `Succeeded`.** The interface declared `Succeeded` and then `IsSuccess => Succeeded` as an alias "to maintain compatibility with different naming conventions". There was no released convention to be compatible with, so it was one truth with two public spellings and every consumer had to guess which we preferred. `Succeeded` is the survivor because it is what .NET itself uses for a completed operation -- `IdentityResult.Succeeded`, `AuthenticateResult.Succeeded`, `SignInResult.Succeeded` -- and because it was already the majority spelling here. A find-and-replace of `.IsSuccess` to `.Succeeded` on Dispatch results is the whole migration. Note that `HttpResponseMessage.IsSuccessStatusCode` is unrelated and unaffected.

- **BREAKING -- the `AddSagas(Action<SagaOptions>)` overload is removed.** Configure options through the builder instead: `AddSagas(saga => saga.WithOptions(o => o.MaxConcurrency = 5))`. The overload was not merely redundant, it was **actively harmful**: `AddSagas` had two overloads that each accepted a one-parameter lambda, and C# does not use a statement lambda's body for overload resolution. So the natural call -- `AddSagas(saga => { saga.UseSqlServer(...); saga.WithCoordination(); })` -- bound to the options overload and failed to compile with an error naming `SagaOptions`, a type you never wrote. Our own saga template could not be scaffolded and built until the lambda parameter was explicitly typed. `ISagaBuilder.WithOptions(...)` is new and covers everything the removed overload did, named to match `IDispatchBuilder.WithOptions` and `ILeaderElectionBuilder.WithOptions` rather than inventing a third spelling. Parameterless `AddSagas()` is unchanged, and the `IConfiguration` overload is unaffected -- it was never ambiguous.

- **BREAKING -- `AddPipelineIntegrityHealthCheck()` is removed.** Delete the call; there is no replacement and you are not losing a check. It reported **Unhealthy** whenever `GetServices<IDispatchMiddleware>()` was empty -- but that is the legacy registration list, and the builder path does not populate it, so a correctly-configured application composed with `AddDispatch(builder => ...)` reported permanently unhealthy. Readiness probes would have failed a healthy service. With that false arm gone the check could only ever return Healthy, and a health check that cannot report a fault manufactures confidence rather than measuring it. The wiring faults it meant to catch are configuration, fixed at startup and unable to change between probes, so they belong in startup validation -- where the authorization guard now lives -- rather than in a runtime probe. `AddDispatchCoreHealthChecks()` no longer includes it and needs no change from you.

- **Several types are now internal or lose their public constructors, with no behavioural change.** `SecurityAuditor`'s public constructor now takes a `TimeProvider`, so a host that constructed it directly passes one; resolving it from the container is unaffected. `PostgresOutboxStoreOptionsValidator` and `OracleOutboxStoreOptionsValidator` are internal, matching the SQL Server and in-memory validators; both are registered when you register the store and still run at startup, so a misconfigured failure floor still fails loudly rather than becoming a retry hot-loop. `ElasticsearchRequestLogger` and `ElasticsearchMonitoringService` are internal, having been registered for you by `AddElasticsearchMonitoring()` and resolved through the already-internal client — the monitoring you receive is unchanged, as are the metrics, activities and request logs it emits, and `AddElasticsearchMonitoring()` with its `ElasticsearchMonitoringOptions` is unaffected. `OracleOutboxStore` and `InMemoryOutboxStore` can no longer be constructed directly, matching the SQL Server and Postgres stores; both types stay public, and you register them as you already do. `RedisOutboxStore`'s connection constructor now takes `IConnectionMultiplexer` instead of the concrete `ConnectionMultiplexer` — the builder already accepted the interface, but registration cast it to the concrete type, so supplying a wrapper, proxy or any other implementation failed with an `InvalidCastException` on first resolve.

- **BREAKING — the adaptive-TTL weighting model is removed:** `AdaptiveTtlWeightOptions` and its six factor weights, `AdaptiveTtlOptions.Weights`, `.LearningRate`, `.DiscountFactor`, `.TargetHitRate` and `.TargetResponseTime`, and three `AdaptiveTtlThresholdOptions` properties. **Nothing read any of them.** The one strategy that ships applies its rules as sequential multipliers, each overwriting the running TTL, so a weighted combination could not have been expressed against it — a consumer configuring six weights was tuning a model that did not exist. The three removed thresholds duplicated values the rule engine does read; **set those on the rule engine's own thresholds.** Adaptive TTL itself is unchanged and still applies its rules.

- **BREAKING — the outbox un-reserve path is removed from the Oracle and Postgres stores:** `OracleOutboxStore.UnReserveOutboxMessagesAsync`, `PostgresOutboxStore.UnReserveOutboxMessagesAsync`, the `ResetOutboxMessageReservation` request type in both packages, and `RecordUnreserveMessages` on both stores' metrics. It matched on dispatcher id alone with no fencing token, so a process that had lost its lease could clear a reservation a live dispatcher was still holding, and the message became claimable while the first sender was mid-send. **A reservation's lifetime is owned by its own expiry** — nothing needs to release one early, and nothing in the framework called this.

- **BREAKING — `AuditRetentionOptions.BatchSize` and `AuditRetentionPolicy.BatchSize` are removed.** The value was logged and returned to callers, so a host could read it back and believe it was in force, but it reached nothing that deletes. **Both audit stores already carry their own batch-size setting; use that one** -- but note the Postgres path MOVED in this same release, so this sentence alone will not compile for it: it is now `PostgresAuditOptions.Retention.CleanupBatchSize`, not `PostgresAuditOptions.RetentionCleanupBatchSize`. SQL Server already carried the nested shape and is unchanged at `SqlServerAuditOptions.Retention.CleanupBatchSize`.

- **BREAKING — the exception error-code accessors are now string-typed, and `MessagingException.HandlerNotFound(Type)` is removed.** `ExceptionExtensions.GetErrorCode` returns `string?` rather than `int?`, and `GetErrorCodeOrDefault(int)` becomes `GetErrorCodeOrDefault(string)`. The old accessors filtered on the property's CLR type, which made the framework's own accessor blind to `DispatchException`; an `int`-typed code on a consumer exception now renders as text instead of being skipped. `HandlerNotFound` was a strictly weaker duplicate of the dispatcher's own resource-formatted throw for the same condition — **the dispatcher still throws it.**

- **BREAKING — `AddTenantScopedProjectionStore` takes the store type as a type argument:** `AddTenantScopedProjectionStore<TService, TStore, TCapabilityFamily>(services, Func<IServiceProvider, TStore>)` replaces `AddTenantScopedProjectionStore<TService, TCapabilityFamily>(services, Func<IServiceProvider, ITenantContext, TService>)`. The old shape took the tenancy mechanism as a parameter, so a store that ignores tenancy could be registered while emitting a truthful-looking marker. **Name the store type; the registration checks it rather than taking the caller's word for it.**

- **BREAKING -- the Postgres audit retention settings move onto a nested options object:** `PostgresAuditOptions.RetentionPeriod` and `PostgresAuditOptions.RetentionCleanupBatchSize` are removed. Set `PostgresAuditOptions.Retention.RetentionPeriod` and `PostgresAuditOptions.Retention.CleanupBatchSize` instead. This gives Postgres the shape SQL Server already had, so the two providers are configured the same way rather than one flat and one nested. Both values keep their meaning; only where you assign them changes.

- **BREAKING -- the Firestore CDC state store's own delete is removed:** `FirestoreCdcStateStore.DeletePositionAsync` and `IFirestoreCdcStateStore.DeletePositionAsync`. Call `ICdcStateStore.DeletePositionAsync` instead, which **returns `bool` where the removed pair returned `Task`** -- and that difference is the whole reason they went. A delete that returns nothing cannot tell "one position removed" from "no such position, nothing happened", so a caller clearing a processor's position was told it had succeeded whether or not anything was there. Read the returned value: `false` means there was nothing to delete, which is the case the old signature could not report.

- **BREAKING -- `IHandlerRegistry.Register(Type, Type, bool)` is replaced by `Register(Type, Type, bool expectsResponse, Type? responseType = null)`.** The response type was previously recovered from the handler by reflection at registration time; it is now passed in. The new parameter is optional, so an existing call site still compiles -- but supply it. Reflection over handler types is what stops trimming and Native AOT publication from resolving the response type, and passing it is what keeps the registration analysable. Implementors of the interface must add the parameter.


### Security

- **Grant authorization could authorize every request as the first caller, in that caller's tenant.** `GrantsAuthorizationHandler` was registered `Singleton` by one composition method and `Scoped` by another. Because the registration de-duplicates by implementation type, whichever ran first decided the lifetime — so a singleton handler could capture the per-request policy provider that resolves the caller's identity and tenant. In Development the host refuses to start, because scope validation catches it. In Production, where scope validation is off by default, the host starts and holds the **first request's identity and tenant for the process lifetime**, authorizing every later request as that caller and inside that caller's tenant. **Who was affected:** only a composition that supplied its own identity abstraction, since the framework shipped no registration for it — so the path required hand-wiring and could not be reached by following the documentation. **What you must do:** take this version. The handler is now `Scoped` everywhere, matching the provider it consumes, and the ASP.NET Core integration registers the identity bridge for you.

## [10.0.0-alpha.10] - 2026-09-05

Shipped. Cut from what had accumulated under `[Unreleased]` at the `v10.0.0-alpha.10` tag; the entries are
unchanged, only relocated to the release that actually carried them.

### Changed

#### Resilience

- **The bulkhead's `AllowQueueing` was advertised and inert; setting it `false` now actually refuses to queue.** Nothing read the option — the bulkhead queued regardless of what you set — so a consumer who turned queueing off to get fail-fast behaviour under saturation got waiting instead. It is honoured now, which means a container that set `AllowQueueing = false` and relied on the old behaviour will start rejecting where it previously queued. That is the behaviour the option always described.

- **Bulkhead queueing is now FIFO, and a waiting caller is never displaced.** Admission moved onto `System.Threading.RateLimiting.ConcurrencyLimiter`, which admits oldest-first; the previous semaphore left ordering unspecified. A caller arriving when the queue is full is rejected, rather than a caller already waiting being evicted to make room for it.

- **Scoped dispatch allocates less.** Resolving a handler in its own scope no longer allocates a closure and delegate per dispatch — measured at 448 B to 320 B on the scoped-resolution benchmark, with transient and singleton resolution unchanged. Behaviour is identical; scope creation, teardown and `RequestServices` restoration are untouched.

#### Leader election

- **Kubernetes leader election could elect more than one leader.** A candidate whose lease write was
  rejected with `409 Conflict` -- meaning another candidate won the race -- re-derived its leadership
  from its own in-memory copy of the lease, and that copy already carried its own holder identity,
  written there moments before the attempt. So the loser read its own identity back and concluded it
  had won, and the guard that should have reported a lost race could never fire. The conformance kit
  observed **three leaders among four candidates against a real API server**. A candidate that loses
  the race now re-reads the lease and believes the server; if that read fails it reports itself a
  follower rather than claiming leadership it cannot confirm. Anything fencing work on leadership --
  a scheduler, a drain, a singleton processor -- could previously have run in several places at once.

#### Dispatch performance and the message context

- **BREAKING — the dispatcher no longer publishes a message context to handlers that never asked for one, and `MessageContextHolder` is now `internal`.** Publishing it cost an `ExecutionContext` copy-on-write on every dispatch — measured at 18.6 ns and 72 bytes, 44% of the standard path and all of its allocation — and it was paid unconditionally, in case some handler was reading the ambient static. Making that static internal is what removes the doubt: a handler now says it wants a context, by exposing a settable `IMessageContext` property or by injecting `IMessageContextAccessor`, and the dispatcher skips the publication for the handlers that said nothing. The ambient publication itself was subsequently reinstated on the fast-path arms, deliberately: without it a nested `DispatchAsync(message, ct)` started a fresh root and lost causation, correlation, tenant and user, and that invariant outranks the saving. Single-command dispatch measures 45.58 ns and a 96-byte floor against MediatR's 41.32 ns / 152 B — MediatR about 1.10x faster on that row, Dispatch allocating about 1.58x less. The 96 bytes is a floor rather than a fixed cost: 72 of them are one `ExecutionContext` copy-on-write of the whole async-local value map, so the figure grows with how many `AsyncLocal` values your own application keeps live. **Migration:** if you read `MessageContextHolder.Current` anywhere, inject `IMessageContextAccessor` and read `.MessageContext` instead — it is public, registered by default, and unchanged in behaviour.

- **BREAKING — a handler that reads the context indirectly must now declare it, or it throws on first use.** The clearest case is `IOutboxWriter`: staging a message reads the accessor, so a handler that injects `IOutboxWriter` without also declaring a context gets an `InvalidOperationException` naming the missing context, at the first call rather than silently writing something wrong. Injecting `IMessageContextAccessor` on the handler resolves it. A service resolved *below* a handler is deliberately not detected — that case fails loudly at its own call site, which is the honest place for it, rather than being guessed at from an unbounded dependency graph.

- **This narrows the automatic causal chain described under `10.0.0-alpha.8`.** That entry says a context-free `DispatchAsync(message, ct)` called from within a handler dispatches a **child**. It still does — for a handler that declared it takes a context. A handler that declared none has no parent to child from, so a nested dispatch starts a **new root** and the chain stops there. Nothing throws; you get a root where you expected a child. Declare the context on any handler whose follow-up messages must stay causally linked, or pass the parent explicitly with `DispatchAsync(message, context, ct)`.

- **Serialization stopped rebuilding a pooled writer on every rent.** The writer pool stamped its returned writers with options it computed from scratch rather than from the writer being returned, so a returned writer never matched anything a later rent asked for and both pool tiers were unreachable — 3,000 rents produced 3,000 new writers. Serialization allocation on the eight-thread benchmark drops from 1,071.93 KB to 9.43 KB, with Gen0 collections going from 58.59 to 0.49 and Gen1 from 1.71 to 0. No API changed; the pool simply started working.

#### Message identity

- **BREAKING — an event type must now declare the name it is stored under, with `[MessageName("...")]`, and registering one that does not throws at startup.** Identity used to be the type's assembly-qualified name, which embeds the namespace, the assembly **and the assembly version** — so moving a type between namespaces or assemblies, or simply shipping a new version of your own assembly, changed the identity of data already written and made it unreadable. Nothing warned you: the events were written correctly, and only a replay or a projection rebuild revealed it. This was found in a real application where 187 of 190 stored events stopped deserializing after its domain types moved assembly. The declared name owes nothing to the code layout, so the type is free to move. **Every event type you register needs the attribute; there is no derived fallback, by design — a fallback is how a message silently acquires an identity its author never chose.** Recommended shape is `<Publisher>.<BoundedContext>.<EventName>` — `Contoso.Sales.CustomerCreated` — matching Azure Event Grid's system events and satisfying the CloudEvents guidance that `type` identify the organization defining the event's semantics. Do not put a version in the name: schema changes are an upcaster's job, and a version in the identity orphans stored data every time it changes.

- **BREAKING — the name is the CloudEvents `type`, so the value external subscribers filter on changes.** `type` was previously the CLR `FullName`, which means a purely internal namespace refactor silently broke other organizations' subscription rules — an interop defect rather than a missing feature. It is now the declared name. Two related corrections: the `"unknown"` and `"UnknownEvent"` fallbacks are gone, because publishing a fabricated identity that a subscriber filter can actually match is worse than failing; and on a receive-then-re-emit round trip the **inbound** event's type is preserved, since it belongs to the originating publisher and is not ours to rewrite.

- **BREAKING — the outbox `MessageType` a consumer routes on is now the declared name.** It previously came from a per-instance property each event set for itself, so what a subscriber matched on depended on what that event happened to put there.

- **BREAKING — `IDomainEvent.EventType` and `DomainEvent.EventType` are removed.** The property was documented as the event type name "for serialization and routing" and every store ignored it, writing a CLR-derived name instead — so a consumer who set it got no say in their own event's stored identity. Its one real consumer was the outbox, covered above. Remove the property from your event types; the payload loses an `eventType` field that nothing read.

- **BREAKING — every authorization and governance event now has a declared name, so A3's own stored events change identity.** The 21 event types in `Excalibur.A3.Core` and `Excalibur.A3.Governance` — grants, roles, access-review campaigns and provisioning steps — now declare names of the form `Excalibur.A3.GrantAdded`. If you persist A3's events, everything already stored carries the previous assembly-qualified name and will not resolve against the new one. Register the old names as aliases for the affected types before upgrading, or those events become unreadable. A3 is the most affected package in this release by event count.

- **A3's audit label prefers a declared name, and falls back to the request type's simple name.** `ActivityAudit.ActivityName` used the simple type name unconditionally; it now uses the request's declared `[MessageName]` when it has one. No A3 request declares a name today, so nothing changes for an existing deployment — but adding `[MessageName]` to an audited request type changes the `ActivityName` recorded for it from that point on, and an audit trail that spans the change carries both values. The fallback is deliberate: an audited request passes through no registration step at which a missing name could be refused, and a split audit trail is recoverable where an unreadable event is not. Declare names on request types whose audit history must stay queryable across a rename, and do it before you start relying on the trail.

- **BREAKING — a custom event store that resolves stored events with `Type.GetType(storedEventType)` now returns `null`, silently.** The stored value is a declared message name, not an assembly-qualified type name, so the BCL cannot resolve it and nothing throws at the point of failure — the read simply yields nothing. There is no compile error to catch this: the signature is unchanged and only the value's meaning moved. Resolve through the event-type registry instead, which is what maps a declared name back to its type. If you implement `IEventStore` yourself, check every read path for `Type.GetType`, `Assembly.GetType` or any other by-name type lookup against the stored event-type column before upgrading.

- **BREAKING — `EventTypeNameHelper` is removed**, folded into `MessageNameHelper`. `GetEventTypeName(type)` becomes `MessageNameHelper.GetName(type)`, which returns the declared name and throws when there is none. `MessageNameHelper.GetDeclaredName(type)` returns it or `null` for a caller that must degrade rather than fail.

- **BREAKING — `EventBuilder.WithEventType(string)` is removed** from the testing package. Identity belongs to the type, not to an instance a test builds.

- **Renaming a message is now possible without orphaning what you have stored.** Declare the new name and keep the old one with `[MessageNameAlias("...")]`, which is repeatable. An alias affects reading only — events are always written under the current name, so a retired name stops spreading and the store converges as new events arrive. Keep aliases forever: deleting one makes every event still stored under it unreadable.

- **Two types can no longer claim one name.** Registration refuses it, naming both types. Previously the second registration silently took ownership and the first type's events would deserialize into the second — readable, plausible, and wrong.

- **A declared name's shape is validated where it is declared**, rather than described and hoped for: it must start and end with a letter or digit, may otherwise contain `.`, `-`, `_` and `:`, and is capped at 256 characters. That is the set needing no escaping in a database column, a URL, a file name or a broker topic, and it is a strict subset of what CloudEvents permits in `type`.

- **A3's audit label uses the declared name when a request declares one**, and still falls back to the type's simple name otherwise. Audited requests pass through no registration seam at which a missing name could be refused, and a split audit trail is recoverable where an unreadable event is not. Declare a name on request types whose audit history must survive a rename.

#### Resilience

- **The transport circuit breaker registry now holds at most 1024 distinct circuits.** Once that many exist, a key that is not already present shares one overflow circuit rather than allocating another, so the registry cannot grow without bound. This matters because `CircuitBreakerOptions.CircuitKeySelector` derives the circuit key from the message, which is consumer-supplied and unbounded: with more than 1024 distinct tenants, routes or whatever else the selector returns, the circuits past the cap are shared, and one failing key can open the circuit for every other key that landed in the overflow. Protection is preserved but coarser. If your selector can produce more than 1024 distinct values, group them — bucket by route or by tenant tier — rather than returning an identifier with unbounded cardinality. Diagnostics reflect the sharing: `GetAllStates()` reports the shared circuit under the reserved key `__overflow__`, and `TryGet(...)` returns `null` for a key that ended up in it.

- **Retry jitter comes from the backoff calculators and uses `Random.Shared`.** The retry middleware no longer holds a separate cryptographic random source for jitter. Jitter spreads retries in time; it is not key, token, salt or nonce material, and this matches how Polly and `Microsoft.Extensions.Resilience` generate it. Backoff sequences are unchanged in shape and range.

### Fixed

- **Correlation and causation were silently dropped on the default dispatch path.** Because the direct-local context profile defaulted to `Lean`, a dispatch that took the local fast path produced a context whose `CorrelationId` and `CausationId` were both null, on stock configuration, with no warning. Anything you correlate by -- logs, traces, an outbox record, a downstream message -- lost the link for those dispatches. If you had explicitly selected the `Full` profile, or turned correlation off yourself, you were never affected. Everyone else was, by default. Both values are now initialized on that path like any other. Note that our own documentation stated the opposite: the profile comparison table said `CorrelationId` was generated under both profiles, which is why this went unnoticed for as long as it did.

#### Dispatch, resilience and observability

- **An opt-in that stops work after cancellation did not apply on the path almost every dispatch takes.** With `Dispatch:ReturnCancelledResult` set and an already-cancelled token, a bypass-eligible local action still ran its handler whenever the caller passed the concrete message context — which the dispatcher's own comment puts at over 99% of dispatches — while the same call with any other context type correctly returned a cancelled result. One public API, two behaviours, chosen by an implementation detail of the caller. The cause was duplication: the fast-path selection block was written out three times and the copies drifted on where the cancellation check sat. It exists once now, and cancellation is honoured before the fast path on every entry point.

- **Two middlewares ended the caller's trace span instead of tagging it.** The throttling and input-sanitization steps took ownership of `Activity.Current` in a `using`, and disposing an `Activity` stops it — so every span opened upstream was truncated at that middleware and everything downstream was reparented. Both only ever read the activity and set two tags. Traces through those middlewares are now continuous.

- **One message's first retry was computed from an unrelated message's last one.** The Polly backoff adapter holds decorrelated-jitter state in a field and is registered as a singleton, but never reset that state at the start of a sequence — so a first attempt began from wherever an earlier, unrelated retry had left it rather than from the base delay. It now resets per sequence, matching the in-box calculator that already documented that behaviour.

- **The throttling middleware stranded a permit whenever the second limiter threw.** It took a permit from the per-key limiter, then reached for one from the global limiter with nothing guarding that call: a cancelled request, or a limiter disposed during shutdown, left the first permit held forever. Under load with client cancellations the per-key limiter lost capacity permanently, one failed request at a time, until it could never admit anything. The permit is now released on the way out.

#### Event sourcing, sagas and projections

- **The materialized-view refresh service caught up nothing unless a view was named after its own class.** The background refresh service asked the processor to catch up each registered view by the view type's class name, while the processor routes on the name the builder declares through `ViewName`. Those agree only when a builder happens to return its own class name, and a builder conventionally returns a slug -- so on an ordinary registration the lookup missed and no events were applied. Nothing surfaced: the processor logged the unknown view at warning level and returned normally, so the service counted the view as processed and reported a completed refresh cycle on every interval. A view populated once at startup therefore stayed frozen at those values while the service reported success indefinitely. Catch-up now uses the declared `ViewName`. **If you registered a materialized view and its data never advanced past its initial state, this was why, and it needs no change on your side beyond upgrading.** A view whose stored data has fallen behind will catch up from its last recorded position on the next cycle; one that never recorded a position replays from the start of the stream. Separately, a registration that cannot be read is now reported against the view it belongs to and no longer abandons the views queued behind it in the same cycle.

#### Data providers

- **A rate-limited Elasticsearch cluster is now retried instead of failing on the first attempt.** When the cluster answered but did not mark the response successful, the resilient client raised a failure the retry predicate did not match, so the operation got no backoff at all — while the circuit breaker, which counts every failure, still counted it. A response carrying 429, 502, 503 or 504 is now judged by the same status-code rule as a thrown transport failure reporting that status, so it is retried with the configured backoff. A cluster shedding load therefore recovers rather than failing fast. "Circuit breaker is open" is deliberately still not retriable.

- **A timed-out Elasticsearch operation now reports the timeout as its direct `InnerException`.** The pre-flight cancellation check built its own wrapped exception and threw it inside the resilience pipeline, where the outer handler wrapped it a second time — so `InnerException` was another `ElasticsearchSearchException` and `catch (ElasticsearchSearchException ex) when (ex.InnerException is TimeoutException)` never matched. It matches now, so you can tell a timeout apart from a query or mapping failure without reading message text.

### Removed

- **BREAKING -- `IDirectLocalDispatcher` and both `DispatchLocalAsync` overloads are removed.** Call `IDispatcher.DispatchAsync` instead: there is no cast and nothing to opt into, and the local fast path still exists -- it is internal and the framework selects it for you when no middleware is registered. The API was removed because it bypassed middleware **unconditionally**. Its eligibility check asked whether the handler was concrete and whether retries were off, and never whether middleware was registered, so validation, authorization and telemetry were skipped for consumers who had registered them, with no diagnostic. It was also slower than the path it was meant to accelerate, so nothing is given up by moving.

- **BREAKING -- `DirectLocalContextInitializationProfile` and `DispatchOptions.CrossCutting.Performance.DirectLocalContextInitialization` are removed.** Delete any assignment to that property; there is no replacement because there is no longer a choice to make. The profile defaulted to `Lean`, which skipped context initialization on the fast path -- see **Fixed** for what that cost you. Correlation remains governed by `Features.EnableCorrelation`, so a consumer who deliberately turned correlation off is unaffected. **Dispatching a single command is now about 10-11 ns slower** as a direct result; the published performance pages carry the new figures rather than the old ones.

- **BREAKING — `Excalibur.Hosting`'s configuration-validation subsystem is removed.** `IConfigurationValidator`, `ConfigurationValidatorBase`, `ConfigurationValidationService`, `ConfigurationValidationOptions`, `ExcaliburValidationOptions`, `ConfigurationValidationResult`, `ConfigurationValidationError`, `ConfigurationValidationException`, the nine built-in validators (AWS, Azure, Google Cloud, RabbitMQ, Kafka, connection strings, cloud providers, message brokers, database providers) and every `Add*ConfigurationValidation` / `UseConfigurationValidation` extension are gone. It duplicated `IValidateOptions<T>` with `ValidateOnStart()` — the first-party pattern every other package here already uses — and nothing that shipped could reach it: no registration outside its own `AddConfigurationValidation()`, and nothing called that. **If you wrote your own `IConfigurationValidator`, move it to `IValidateOptions<T>`:**

    ```csharp
    internal sealed class MyOptionsValidator : IValidateOptions<MyOptions>
    {
        public ValidateOptionsResult Validate(string? name, MyOptions options) =>
            string.IsNullOrWhiteSpace(options.Endpoint)
                ? ValidateOptionsResult.Fail("Endpoint is required.")
                : ValidateOptionsResult.Success;
    }

    services.AddOptions<MyOptions>()
            .Bind(configuration.GetSection("My"))
            .ValidateOnStart();
    services.AddSingleton<IValidateOptions<MyOptions>, MyOptionsValidator>();
    ```

    `ValidateOnStart()` fails the host at startup, which is what `FailFast` did. One capability does not carry over: the removed validators opened network connections to test a configured endpoint. Options validation is local and synchronous by design — put a reachability check in an `IHealthCheck`, where a failure is reported rather than fatal.

- **BREAKING — `EventSourcedRepository<TAggregate>` and `EventSourcedRepository<TAggregate, TKey>` each lose their long-parameter-list constructor.** The removed overload took `IOptions<UpcastingOptions>`, `IOptions<SnapshotUpgradingOptions>` and an `OutboxStagingStrategy` as separate parameters alongside the stores. The remaining constructor takes those settings as one `IOptions<EventSourcedRepositoryOptions>`. **You are only affected if you constructed the repository by hand** — the registration extensions have used the options-based constructor for some time, so a host that resolves `IEventSourcedRepository<...>` from dependency injection needs no change. If you did construct it yourself, move the three values onto `EventSourcedRepositoryOptions` and pass it wrapped in `Options.Create(...)`.

## [10.0.0-alpha.9] - 2026-08-31

Shipped. Cut from what had accumulated under `[Unreleased]` at the `v10.0.0-alpha.9` tag; the entries are
unchanged, only relocated to the release that actually carried them.

### Changed

#### Error handling and the dispatch contract

- **BREAKING — an exception thrown by a message handler now reaches you instead of being converted to a generic failed result, and a permanently-failing handler is no longer retried.** The final dispatch stage used to catch every handler fault and return a `500` problem typed `urn:dispatch:error:handler-error`, so a registered `IExceptionMapper`, an `ITypedExceptionHandler`, and your own `catch` never saw it — and the behaviour depended on whether any middleware was registered. The exception now propagates on every path, exactly as `IActionHandler<TAction>` has always documented. Because the old generic `500` classified as a transient server error, retry re-ran handlers for faults that could never succeed (an `ArgumentException` ran three times under the default attempt count, taking a non-idempotent handler's side effects once per attempt); retry now classifies the handler's own exception and abandons permanent faults after one attempt. **If you branch on `IsSuccess` after dispatching an action whose handler throws, you must now catch the exception**, map it with `UseExceptionMapping()`, or handle it with `UseTypedExceptionHandling()`. A failure a handler *returns* as a result is unaffected, as is a transport-bus delivery failure. One asymmetry: a fan-out publish to several buses still yields a failed result naming the failed legs rather than an exception, so no mapper runs for it — read the problem details instead.

- **BREAKING — the retry middleware and the circuit breaker no longer convert a fault into a failed result.** Both used to return a problem of their own (`RetryError`, `RetryExhausted`, `CircuitBreakerFailure`), destroying whatever your handler threw before anything above them ran. Retry decides how many attempts a fault gets and the breaker decides whether to keep letting faults through; neither decides what the fault is. The original exception, with its type and message intact, is now raised after one attempt for a permanent fault and after the configured attempts for a transient one, and the breaker records the failure and lets the exception through. **If you branch on `IsSuccess` after `UseRetry()` or `UseCircuitBreaker()`, you must now catch the exception** or map it.

- **BREAKING — dispatching an action with no registered handler now throws instead of returning a failed result.** A missing registration is a configuration fault, not a request outcome. It previously arrived as `IsSuccess == false` with the message *"No handler registered for action OrphanAction"*, so following our own documented `return BadRequest(result.ErrorMessage)` pattern turned a forgotten registration into an **HTTP 400 blaming the end user's request**, and it was found in production rather than development.

- **BREAKING — inline projection failures throw `AggregateException`; `InlineProjectionException` is removed.** With the `Propagate` policy a failed projection has always raised an `AggregateException` carrying one inner exception per failure. `InlineProjectionException` was declared and documented but never thrown, so a `catch` naming it never ran. Catch `AggregateException` and read `InnerExceptions`; recovery through `IProjectionRecovery.ReapplyAsync<T>()` is unchanged.

- **BREAKING — a failed `AppendResult` or `CloudAppendResult` no longer reports a version.** `NextExpectedVersion` is now `long?` and is `null` on failure on both types. It used to be `-1`, which is not a spare sentinel — `-1` is the ordinary value meaning *this stream does not exist* — so a caller reading it off a failure got a number asserting the opposite of the truth and could pass it back as an `expectedVersion` to create a stream that already held events. A concurrency conflict still reports a version, because the store measured the stream to detect the conflict.

- **BREAKING — every event store throws `EventTypeNotDeclaredException` for an undeclared event type, and a cancelled append raises `OperationCanceledException`.** If you configure a source-generated JSON type-info resolver you are stating the closed set of event types your process will write; appending outside it is a defect no retry or reload reaches. The new exception derives from `NotSupportedException` and carries the `EventType`, `AggregateId` and `AggregateType`, with the serializer's exception as its inner exception. Separately, five stores caught every exception and turned a cancellation into a failed `AppendResult` — so callers retried inside an already-cancelled scope — while also swallowing programming errors such as `NullReferenceException`. Those catches now name the faults a store can actually raise.

#### Multi-tenancy and isolation

- **BREAKING — a tenant shard that does not declare an isolation coordinate is rejected at resolve time instead of silently falling back to a shared default.** Eight tenant store resolvers filled a missing coordinate from the deployment-wide default: the index prefix and node URI on ElasticSearch and OpenSearch, the container name on Cosmos DB, the database on Firestore and MongoDB, and the schema on Postgres and SQL Server. Two shards each omitting the same coordinate resolved to the same location — on Postgres and SQL Server, to `public` and `dbo` on one server — so tenants a shard map was written to separate shared storage, with no error and nothing in the logs.

- **BREAKING — event store and saga store document keys on Cosmos DB, DynamoDB, Firestore and MongoDB now carry the owning tenant, which changes the stored key shape.** Aggregate identifiers and saga correlation keys come from your domain — an order number, a customer reference — so two tenants arrive at the same identifier as a matter of course. With no tenant term in the key they shared one document and one version counter, and the check that correctly refuses a cross-tenant overwrite was the same check that denied the second tenant a record of its own. The in-memory event store and the in-memory workflow signal inbox are likewise now keyed by tenant, having previously shared one keyspace; entries written before this change are addressed differently now.

- **BREAKING — authorization grants require a tenant, and the four NoSQL grant stores no longer encode an absent tenant as `__null__`.** `Grant.TenantId`, `IActivityGroupGrantStore.InsertActivityGroupGrantAsync` and `IActivityGroupStore.CreateActivityGroupAsync` take a non-nullable `string`, so constructing a grant without a tenant is now a compile error. The Cosmos DB, DynamoDB, Firestore and MongoDB stores translated a null tenant into `__null__` as a partition key, a document id or a key-string fragment — none of which is the framework's reserved untenanted value — so those rows sat in a partition nothing else addressed, and a real tenant named `__null__` shared it. Firestore disagreed with itself: the document id treated an empty string as absent while the stored field treated only null that way, so an empty-tenant grant round-tripped to a different tenant than it was written under. **If you have written grants with no tenant on any of those four providers, they must be backfilled before you upgrade** — a delete-and-reinsert on all four, across two containers each, because the value is part of the partition key or document id rather than an ordinary field. See [Authorization grants require a tenant](https://docs.excalibur-dispatch.dev/docs/migration/authorization-tenant-required).

- **BREAKING — the built-in stores require an `ITenantContext` in their constructors, and on several of them the parameter moved.** Every store that partitions rows by tenant — event, snapshot, inbox, saga, projection, dead-letter and audit stores, including the erasure and legal-hold stores that previously took it as an optional parameter defaulting to `null` — now takes it as a required, non-nullable parameter, so passing `null` no longer compiles. On stores that also accept optional configuration (`schema`, `table`, serializers) the tenant context sits immediately after the required parameters and before the optional ones, because a required parameter cannot follow an optional one. `KeyedTenantPartition.FromContext` and `TenantScope.FromContext` likewise drop their null-accepting overload. A host using the DI extensions needs no change, because `AddMultiTenancy(...)` already registers a context. A store that takes `ITenantContext` in more than one public constructor and is registered through the constructing `AddTenantAwareStore` overload must now mark the intended constructor with `[ActivatorUtilitiesConstructor]`; registration refuses the ambiguity with a message naming the store and the fix, at startup rather than on first resolution.

- **BREAKING — the tenant identifier length accepted at the boundary now matches the width every provider can store, and over-wide tenant columns are narrowed to match.** `TenantIdentityOptions.MaxTenantIdLength` defaulted to 100 while the narrowest tenant column the framework ships is 64 characters, so an identifier of 65 to 100 characters passed inbound validation and then failed at the store — or, on a provider that truncates rather than rejects, silently collided with another tenant — far from the call that supplied it. The default is now 64 and the property is bounded so it cannot be configured above it: raising the bound never made a longer identifier storable, it only moved the failure somewhere harder to diagnose. Auto-provisioning DDL in the compliance erasure, legal-hold and data-inventory stores, the SQL Server materialized-view store, and the published cursor-map and materialized-view schema blocks declared 255 or 256 characters where the migration scripts had already converged on 64. Only newly created tables are affected; an existing column stays as wide as it is, and a wider column stores every identifier the framework now accepts. Documentation and samples were corrected to match.

- **BREAKING — six inbox and outbox administrative operations, and the dead-letter purge, are renamed to state that they reach every tenant. If you call any of them, your build breaks until you rename the call.** Each was already estate-wide in every provider; what changed is the name, not the scope. `IDeadLetterQueueManager.PurgeDeadLetterQueueAsync` becomes **`PurgeAllTenantsDeadLetterQueueAsync`** — it was always unbounded and always crossed every tenant sharing the broker entity, while the same repository already spelt out `AllTenants` on weaker operations, including a read that only *counts*. The statistics operation becomes `GetAllTenantsStatisticsAsync`: outbox and inbox statistics are estate-wide deliberately, because the operation takes no tenant argument, the type it returns carries no tenant field, and the store reads no ambient context, so a confined result would have no way to say which partition it described.

- **BREAKING — a custom `IDeadLetterStore` must now prove it honours the ambient tenant, or multi-tenancy refuses to start.** The contract has always documented itself as tenant-scoped, and it matters more here than almost anywhere else: a dead-letter entry carries the failed message body, so an estate-wide read hands one tenant another tenant's message content. What was missing was any mechanism holding an implementation to it — the requirement was prose, so a store that ignored the ambient tenant was accepted in silence.

- **BREAKING — a relational data request that carries no tenant term must now state which argument makes that correct, and the compiler checks it.** `TenantScope` described *which* partition to address, but nothing recorded whether a request had considered the question, so a request that never mentioned tenancy was indistinguishable from one that had thought about it and correctly concluded it did not apply.

- **`TenantScope.IsSingleTenantPartition` is removed.** It answered "does this scope name the host's one partition rather than one tenant among many", and nothing in the framework asked. Its only known use was a saga purge that refused a real, named tenant on the strength of it — the refusal was the defect, and the fix was to stop consulting it, which left the property shipped and available to the next caller who reasoned that a single-tenant deployment is a special case. Whether a deployment applies tenant confinement at all is a property of the deployment, read from the store's own configuration, not something to infer from the tenant term in hand.

- **Tenant confinement is now documented per provider, because it is not uniform.** The event-sourcing guarantee previously stated that *every* event-store read, write and erase is confined to a single tenant partition. That was false of four shipped stores: **the MongoDB, Cosmos DB, DynamoDB and Firestore event stores did not separate tenants** — their document keys carried no tenant term, so a read under one tenant could return another's events.

- **The compliance data-inventory and Postgres compliance stores read deployment mode the way every other tenant-aware store does, and the in-memory compliance stores write the same tenant term as their SQL siblings.** `PostgresComplianceStore` and the SQL Server, Postgres and in-memory data-inventory stores resolved their partition from whether an `ITenantContext` happened to be *registered* rather than from the deployment-mode flag — and their own registration helpers always register one, so they always bound the single-tenant identity `__default__` and never the reserved untenanted sentinel `__untenanted__`, even on a deployment that never called `AddMultiTenancy(...)`, where every other tenant-aware store binds the sentinel. Separately, the in-memory compliance stores assigned a raw null where the SQL stores fold an absent tenant to the sentinel, so the same input produced two different stored terms depending on the provider; **if you relied on the in-memory store returning a null tenant, it returns the sentinel.** The tenant canonicalisation used when signing an audit chain also has one definition now — the dead-letter replay path re-implemented it by hand in another assembly, with nothing keeping the two in step. No behaviour changes there today; only one implementation is now capable of drifting.

#### Trimming and ahead-of-time compilation

- **The outbox, materialized-view, projection and SQL Server entry-point surfaces now warn at your call site when you publish for trimming or Native AOT.** Every shipped outbox store serializes your payload reflectively and every shipped view or projection store serializes your type reflectively, so `IOutboxStore.EnqueueAsync` and `GetUnsentMessagesAsync`, the fenced-store overload, `IOutboxWriter.WriteAsync`, `IOutboxPublisher`, `IOutboxProcessor`, `IOutboxDispatcher`, `IMaterializedViewStore.GetAsync`/`SaveAsync`, `IAtomicMaterializedViewStore.SaveViewAndPositionAsync`, the four `IMaterializedViewProcessor` methods, `IProjectionStore`, `IPageableProjectionStore`, `ICursorProjectionStore`, `IDistinctValuesProjectionStore`, `IExistsProjectionStore` and the `ProjectionStoreExtensions` helpers are annotated as requiring unreferenced and dynamic code. `AddDispatchWithSqlServer` and both `AddExcaliburSqlServer` overloads carry it too, replacing two blanket suppressions that hid the same requirement inside the package. Behaviour is unchanged and no package withdrew its compatibility claim — the requirement now surfaces where you can act on it instead of being suppressed where no consumer could see it, and a trimmed or AOT publish no longer silently produces a build that fails to round-trip a view. Supply `JsonSerializerOptions` with a source-generated `TypeInfoResolver` for your types to satisfy it. `StageMessageAsync` is deliberately not annotated: it takes an already-serialized message and reflects over nothing.

- **Trim annotations no longer sit on interfaces, and five more APIs declare the requirement they always had.** An annotation on an interface cannot be dropped by an implementation, so a single annotated member forced it onto every implementer and from there onto every caller; twelve interfaces are now clean, the annotation sits on the implementations that genuinely reflect, and your call sites through those interfaces are no longer warned about reflection your code does not reach. `UseZeroAllocation` (which registers a handler invoker that compiles expressions at run time), `DispatchJsonSerializerOptions.Web` (which adds a string-enum converter built at run time) and the health-check response options derived from them now carry `[RequiresDynamicCode]`, and `RegisterMapper<TMapper>`, `AddTenantOptions<TOptions>` and `MediatRCompatOptions.AddBehavior` state the members they need preserved under trimming. Nothing behaves differently at run time — the diagnostics moved to your build.

- **Trim suppressions that were never suppressing anything are gone.** A `#pragma warning disable` silences the compiler's analyzer, not the ahead-of-time compiler, so several call sites still raised the diagnostic at publish while the source read as though it had been handled. Where the call really was reflective the requirement is now declared; where it was not — a trace exporter annotated for a JSON call it no longer makes, and a cached-value converter reaching for `JsonSerializer.Deserialize<JsonElement>` where `JsonElement.ParseValue` reads the same value without reflection — the reflection itself is gone.

- **`OutboxStoreConformanceTestKit` declares that it is not trim-safe, and the conformance kits declare the reflection they perform over your test class.** The outbox kit reads staged messages back through the store under test, which deserializes reflectively, so a suite deriving from it must carry the same annotation when built with the trim analyzer enabled; it no longer claims its methods are reflection-preserved, a claim that could not coexist with the requirement. A trimmed test host was never a supported configuration for this kit. Every kit checks that your derived class exposes each arm by reflecting over its own runtime type, and now states that requirement so a trimmed build preserves those members instead of dropping them and leaving the kit to report your suite as unwired.

#### Registration, hosting and defaults

- **BREAKING — handlers discovered by assembly scanning are registered `Transient` instead of `Scoped`, and this does not reduce what you can rely on.** You never needed a `Scoped` registration in order to depend on a scoped service: Dispatch decides whether to open a dependency-injection scope by inspecting the handler's constructor dependency graph, not by reading the lifetime you registered it with. A transient handler that depends on `IUnitOfWork` still gets a scope in every host — ASP.NET Core, worker, console and serverless alike — and one that reaches no scoped dependency now stops paying for a scope it cannot use, removing 472 bytes of allocation per dispatch on a dependency-free handler. The `lifetime:` parameter is unchanged, so `ServiceLifetime.Scoped` remains available where you want the handler instance itself tied to the scope. The default moved on `AddHandlersFromAssembly`, `AddHandler<TMessage, THandler>` and the generated `AddDiscoveredHandlers` together, so reflection-based and source-generated consumers do not diverge.

- **Handler registration no longer discards handlers.** Three defects fixed together: `AddDispatch(assembly)` registered handler interfaces first-wins, so when two handlers subscribed to the same event only one was ever wired — on a documented fan-out contract, with no error; registering your own handler *before* `AddDispatch(...)` let assembly scanning overwrite it, though documentation stated both orderings were safe; and `registerWithContainer: false` suppressed only the concrete registration, leaving interface registrations behind, which combined with the ordering defect to run a handler you did not choose. Event handlers now register additively while single-handler message types keep last-wins, using the same rule the handler registry itself applies, so the container and the registry can no longer disagree about whether a message type fans out; either ordering runs your handler; and opting out now registers nothing from that assembly, which is what its name says.

- **Scoped dependencies are no longer shared across dispatches.** Four related defects. A handler registered `Scoped` or `Singleton` was resolved as a single shared instance anyway, by a stateless-handler optimisation applied without checking the lifetime you registered — and the option documented as controlling it gated a separate startup-time path, so disabling it changed nothing; the optimisation now applies only to `Transient`, `AutoPromoteStatelessHandlersToSingleton` disables it everywhere, and Dispatch logs one advisory per handler type (`Information`, event ID `40908`) where `Transient` would be cheaper. A caller-supplied root provider from `BuildServiceProvider()` — the natural shape in a worker or console app — was accepted as if it were a scope, and is now rejected in favour of a real one. `PublishAsync` and `SendDocumentAsync` bypassed the scope decision entirely, so in a worker, console or serverless host their handlers received a shared instance regardless of registered lifetime; all dispatch paths now go through the same decision, and all handlers for a single published event share one scope, so an event is handled as one unit of work — note that this shares state between sibling handlers even though faults remain isolated. And a keyed descriptor recorded under its bare service type could mask a non-keyed scoped registration, because a keyed descriptor is reachable only through its key: `AddKeyedSingleton<IFoo, Foo>("x")` after `AddScoped<IFoo, Foo>()` made Dispatch conclude the handler was root-safe, so every dispatch shared one instance of a service you had registered as scoped — order-dependent and silent, just a `DbContext` shared across messages. Keyed descriptors are now excluded from that lookup.

- **BREAKING — registering only an outbox or a saga no longer turns on stateless-handler singleton promotion for you.** Those registrations bootstrapped the dispatch core through the zero-argument `AddDispatch()`, which set `AutoPromoteStatelessHandlersToSingleton` to `true` as a side effect. They now bootstrap through `AddDispatchPipeline()`, which registers the same primitives and leaves the option at its documented default of `false`. If you registered persistence but never called `AddDispatch` yourself, your stateless handlers were being promoted to singletons implicitly and will now be constructed per dispatch. A composition that calls `AddDispatch` is unaffected.

- **BREAKING — a host that is misconfigured at startup now fails to start, where it previously started and ran broken.** Three conditions that were logged and stepped over are now startup failures: no `IDispatcher` registered, the outbox enabled with no store registered, and a keyed default that cannot be resolved. **The outbox case is the one to read twice** — a host in that state previously started, reported healthy, and dropped every message it staged, which its own operators would usually discover from their customers rather than from a log. Each failure names the missing registration and the method that supplies it. Startup prerequisite checks now also run without a generic host: `ValidateStartupGates()` was documented as running them and ran only the options gates, so a container built by hand — a custom serverless runtime, a manual `BuildServiceProvider()` — returned cleanly and failed later at first use. Two checks that require I/O remain host-only and are named in the documentation along with their fallbacks.

- **BREAKING — a host that starts scheduled delivery on the volatile in-memory schedule store is refused at startup, and a durable store now replaces the in-memory one regardless of composition order.** `AddTimeAwareScheduling`, `AddAdaptiveTimeAwareScheduling`, `AddLightweightTimeAwareScheduling` and `AddThroughputTimeAwareScheduling` install a boot-time durability gate; unless a durable schedule store has been registered, startup fails with an `OptionsValidationException` explaining what would be lost and naming both ways forward. `AddDurableScheduleStore` previously registered with `TryAdd`, so if scheduling had already been composed the durable registration was a silent no-op while the durability attestation was still emitted — a host that asked for a durable store therefore passed the gate and ran on the volatile one. The store and its attestation are now inseparable in either order. **If you register both, verify which store you are actually on**: before this release, `AddDispatchScheduling()` followed by `AddDurableScheduleStore<T>()` left you on the in-memory store with no indication.

- **BREAKING — a host that registers a leader election but leaves the outbox drain ungated now refuses to start.** Previously it started silently and every instance drained the outbox concurrently. The startup check keyed on the presence of the *gate* — the very component it exists to require — so a host that registered an election through a path that never wired the gate resolved no gate, read as single-instance, and passed. It now keys on the presence of the *election*, and refuses when nothing fences the drain. If this stops your host, you have been running unfenced: wire the gate with the outbox builder's `WithLeaderElection()`, or, if exactly one process drains that outbox, declare it with `AsSingleWriter()` and take on the single-active-writer guarantee yourself. A host with no leader election registered is unaffected.

- **BREAKING — the Google Pub/Sub transport options no longer carry a CloudEvents property.** Configuring CloudEvents through `ConfigureCloudEvents` now hands your delegate to the CloudEvents options registration directly, as the Azure Service Bus transport already did, so the value reaches the adapter that reads it. The property on the transport options was written and never read, so a host setting it saw CloudEvents configuration that had no effect. **If you assigned it directly, that assignment no longer compiles; move the configuration into `ConfigureCloudEvents`,** which now works.

- **BREAKING — the cloud batch-operation types have moved out of the Cosmos DB package.** `CloudBatchCreateOperation`, `CloudBatchReplaceOperation`, `CloudBatchUpsertOperation` and `CloudBatchDeleteOperation` now live in **Excalibur.Data.Abstractions** under `Excalibur.Data.CloudNative`. They were provider-neutral all along, and their old home meant the Firestore and DynamoDB providers could not see them — see *Fixed* for what that cost. Most code needs no change, because the namespace they moved into was already imported for `ICloudBatchOperation`.

- **BREAKING — `IJobOptions` and `JobOptions` properties are settable rather than init-only.** The configuration binding source generator cannot bind init-only properties and emits no diagnostic when it skips them, so options bound that way would silently become their defaults. If you implement `IJobOptions`, change your `init` accessors to `set`. `CdcJobOptions.DatabaseConfigs` is likewise no longer `required`; validation still rejects an empty collection.

- **BREAKING — the in-memory provider no longer writes to disk when you dispose it.** With `PersistToDisk` configured, `Dispose()` and `DisposeAsync()` previously tried to flush before tearing down; they now tear down only, and log a warning telling you the flush was skipped. Persisting is an explicit call: **`InMemoryPersistenceProvider.PersistToDiskAsync`**, which is now public. Loading on initialization is unchanged. If you relied on disposal to save, call `PersistToDiskAsync` before disposing. The old behaviour was never dependable in the synchronous path anyway — it started the write on a background task nobody waited for, so a process exiting promptly after `Dispose()` could lose it silently — and disposal that requires reflection cannot be used from a trimmed or Native AOT application at all.

- **BREAKING — `IPersistenceProvider.ExecuteAsync<TConnection, TResult>` is removed; executing an `IDataRequest` is an optional capability rather than a member every provider must have.** It required a connection type the caller named while the provider supplied the connection, which no provider could honour: five threw `NotSupportedException`, three threw `InvalidCastException` from an unchecked cast, and the rest accepted exactly one connection type and rejected the rest at runtime. Separately, `IPersistenceProvider.Name` now reports the instance you configured rather than the engine it runs on — SQL Server, PostgreSQL, Elasticsearch and OpenSearch returned a fixed label regardless of configuration, and SQL Server returned its own class name — so all eleven providers return the `Name` you set on their options, falling back to the provider's registration key (`"sqlserver"`, `"postgres"`, `"elasticsearch"`, `"opensearch"`, `"mysql"`, `"mongodb"`, `"redis"`, `"inmemory"`, `"cosmosdb"`, `"dynamodb"`, `"firestore"`). Two instances of the same engine are now distinguishable. `IPersistenceProviderHealth.IsAvailable` is documented in terms you can act on — it was described circularly as *"true if the provider is available and healthy"* — and now states the contract implementations keep: `true` while the provider is ready to serve and has not been disposed, and a cheap non-blocking flag that performs no I/O.

- **`InputValidationMiddleware` composes without security auditing.** `ISecurityEventLogger` is a telemetry sink for the control rather than the control itself — validation runs, and rejects, whether or not an audit trail is configured — but it was required, so `AddInputValidation` on its own produced a container that **could not enumerate its own dispatch pipeline**. The dependency is now optional; every event the middleware would have audited is still written to `ILogger`, so nothing is dropped silently.

- **Postgres persistence options report nested validation failures through the parent message.** A range violation on `Connection`, `Statements`, `Pooling` or `Resilience` now surfaces under `"Postgres persistence options validation failed: ..."`; the per-section wrapper text no longer appears. The exception type is unchanged and more rules are enforced than before, because the nested annotations are now checked by construction rather than by each section remembering to validate itself. Only assertions on the exact message string are affected.

- **`Excalibur.Compliance` moves to QuestPDF 2026.7.3** from 2026.2.4. Two notes the package's own comments previously got wrong: QuestPDF is **not** MIT-licensed — its Community edition is free only for licensees below a total annual gross revenue threshold, and above that threshold a paid licence is required — and the PDF export path is **not** covered by any ahead-of-time compilation validation we run, so treat it as unvalidated under Native AOT even though the package declares AOT compatibility for its other paths.

#### Caching

- **BREAKING — `CacheTimeout` now bounds the distributed cache backend, not your handler.** It was applied around the whole cache operation, and the cache runs your handler inside that operation to populate a miss, so the deadline bounded handler execution too. Because every concurrent caller armed the same deadline, a handler slower than `CacheTimeout` caused all of them to abandon the shared work at the same instant and each run the handler itself: five concurrent callers of one cacheable query invoked the handler **six** times with the 200 ms default and a 400 ms handler. That is worse than no caching, and it fell on exactly the slow operations caching exists to protect, silently, because skipping the cache on failure is by design.

- **Caching no longer runs a handler twice when the handler itself throws, no longer deadlocks when registered twice, and reports cache-key re-entry instead of hanging.** The fail-open path exists so a cache-backend failure cannot become an application failure, but it wrapped the value factory that *invokes your handler*, so a fault your handler raised and a dead cache backend arrived at the same place — and a non-idempotent handler performed its side effect **twice for one dispatch** purely because caching was enabled. A backend that fails fast still falls open and still runs the handler exactly once. `WithCachingOptions` routes through `UseCaching`, so the documented `UseCaching().WithCachingOptions(...)` pairing registered the middleware twice, and two caching stages deadlock: the outer stage's cache population runs the rest of the pipeline into the inner stage, which asks for the entry the outer stage is still creating. Registration is now idempotent, as both methods already documented. And a cached handler that re-enters its own cache key now throws an `InvalidOperationException` naming the key rather than waiting for good — the per-request deadline used to mask this by turning it into a timeout and a duplicate execution.

#### Observability

- **BREAKING — metric instruments declare UCUM units, which changes the Prometheus series names they export, and six instruments carrying their unit in their name were renamed.** 244 instruments declared a free-text unit such as `count`, `messages`, `milliseconds` or `deadlocks`; the Prometheus exporter appends an unrecognised unit to the series name verbatim, so `postgres.deadlocks.total` was exported as `postgres_deadlocks_total_deadlocks_total` and `dispatch.messages.processed` as `dispatch_messages_processed_count_total`. Dashboards and alerts written against the documented names matched nothing and showed an empty panel with no error. The six renames change the **OpenTelemetry instrument name**, so they affect any backend that keys on it, not only Prometheus — a name ending in `_ms` collected the expanded unit as a second suffix, exporting `dispatch_saga_duration_ms_milliseconds`. Transport send and receive duration are also reported by one instrument instead of two: the duplicate pair measured the same quantity and could both be active in one process, so a dashboard aggregating either one double-counted or picked between them arbitrarily depending on which telemetry seam you had enabled. The surviving names no longer carry a unit suffix.

- **BREAKING — metric instruments that nothing recorded to have been removed, including the Postgres connection-pool metrics.** Three collectors registered instruments no code path ever wrote to, so a consumer who subscribed to their meter received no data points and had no way to tell that from an idle system: `IPersistenceMetrics`, `IPersistenceMetricsAdmin`, `PersistenceMetricsExtensions` and `PersistenceMetricsSnapshot` are removed from `Excalibur.Data.Abstractions` along with the `Excalibur.Data.Persistence` meter and activity source, and `IQueueMetricsCollector`, `IQueueMetricsCollectorAdmin` and `QueueMetricsCollector` from `Excalibur.Dispatch.Transport.AzureServiceBus`. None of them was registered by any `Add…` extension. Separately, `postgres.connections.active`, `postgres.connections.idle`, `postgres.pool.size` and `postgres.pool.utilization`, together with the matching keys of `PostgresPersistenceMetrics.GetCurrentMetrics()`, reported a constant zero: the method that supplied their values had no caller, and it was fed by a path that read `pg_stat_activity`, which describes every client of the server rather than this process's pool. A dashboard reading any of the four was being told there were no connections, not that the figure was unavailable. For real pool figures use the metrics Npgsql itself emits; `postgres.prepared.statements` and every other instrument on that type are unaffected.

- **Provider metrics can be attributed to a provider.** `GetMetricsAsync` is required to report which implementation answered, but the dictionary is compared ordinally and Elasticsearch, OpenSearch and Postgres spelled the key `provider` or omitted it, so a consumer reading the documented `Provider` key found nothing. All three now report it and their remaining keys use the PascalCase the other providers already used, and the requirement is stated on the interface rather than only enforced by the conformance suite. **If you read these dictionaries by key, the changed names are** `provider`, `providerType`, `indexPrefix`, `isAvailable`, `clusterStatus`, `numberOfNodes`, `activeShards`, `healthCheckError`, `type`, `database_type`, `database_version`, `available` and `initialized`.

#### Conformance kits

- **BREAKING — eleven conformance kits now fail a deriving suite that does not expose every arm to its test runner, and several gained arms.** This is breaking if you derive `KeyEscrowServiceConformanceTestKit`, `MasterKeyBackupServiceConformanceTestKit`, `EncryptionProviderConformanceTestKit`, `EncryptionMigrationServiceConformanceTestKit`, `LegalHoldStoreConformanceTestKit`, `DataInventoryStoreConformanceTestKit`, `ScheduleStoreConformanceTestKit`, `StreamingHandlerConformanceTestKit`, `DeduplicatorConformanceTestKit` or `InboxStoreConformanceTestKit`: a suite that omits an arm now fails with the arm named, where before it passed silently while never running that check. New arms: three lease-reclaim arms and `ConcurrentClaimAndMark_MustElectExactlyOneWinner_AndKeepTheProcessedMarker` on the inbox kit, taking it from 22 arms to 23; a concurrent claim-and-sweep arm on the deduplicator kit; and `OutboxStoreConformanceTestKit.OwnershipSuite_ShouldExerciseThisStoreOrNotDeclareIt`, which fails a suite that declares a store it never exercises, so a conformance run cannot report a pass for a backend it did not touch. Declare a member per arm — a wrapper that calls it, or an override — and attribute it for your runner.

- **Kits record an arm they skip instead of passing silently, and three no longer demand a test wrapper around a lifecycle hook.** An arm that could not find the capability it needed returned early, and a skipped arm was indistinguishable from a passing one; `ConformanceArmLedger` now records every arm that executes and every arm that skips, with the capability and the reason. The outbox kit also discovers capabilities through `GetService`, which the contract requires, rather than by casting the store — a cast sees only the outermost type, so a decorated store failed the check and its fencing arms reported as passes. `CleanupAsync` is a lifecycle hook with a working default, called after every arm and documented as an override point, but the wiring guard counted it as a conformance arm, so derivers of `KeyManagementProviderConformanceTestKit`, `ClaimCheckProviderConformanceTestKit` and `CacheTagTrackerConformanceTestKit` no longer need a wrapper around it.

- **The event-store and saga kits declare multi-tenant mode alongside the tenant context they register, the saga kit registers logging, and the persistence kit accepts a declined optional capability.** The event-store and saga kits supply a tenant-bearing context and change the partition between operations — which is a multi-tenant deployment — while leaving the deployment mode at its single-tenant default, and that pairing is the one the framework refuses at startup: a store whose startup schema handshake reads the mode converges the untenanted partition onto the single-tenant identity, moving the arms' own rows out from under them. `SagaStoreConformanceTestKit` built a bare `ServiceCollection` while every shipped saga store resolves `ILogger<TStore>` with `GetRequiredService`, so a deriver failed on a missing logger before reaching any conformance arm. And `PersistenceProviderConformanceTestKit` threw on the `null` that `IPersistenceProvider.GetService` is specified to return for an unsupported optional capability, so a provider giving the documented answer was reported non-conforming; arms that previously failed now pass with no change to your provider, while one that advertises a capability and then throws still fails.

#### Transports

- **BREAKING — the Kafka and RabbitMQ transports refuse to build a connection that would run in the clear.** If you register Kafka today and connect to a broker over `PLAINTEXT` or `SASL_PLAINTEXT` — including a local broker, a Docker Compose broker, or a test container — your application will now fail where the transport is wired rather than connecting. RabbitMQ likewise refuses a registration that carried no TLS and used to succeed. Both transports have always applied the TLS settings you gave them; what they could not do was refuse when you gave them none, because the only code that checked whether a connection was actually encrypted lived in a connection class nothing on the registration path constructs — so the check was correct, tested, and unreachable, and a consumer who required TLS had no way to make the transport insist on it.

- **The RabbitMQ transport honours `AcceptUntrustedCertificates` and applies one certificate posture to both ways of enabling TLS.** The setting was read by nothing, so a broker with a self-signed certificate failed the handshake with no way to proceed. It now waives exactly two validation errors — a certificate that does not chain to a trusted root, and one whose subject does not match the host being dialled. A broker that presents no certificate at all is still refused.

- **Four transports apply your configuration delegate directly to the options they resolve, instead of copying it field by field.** The Azure Service Bus, Pulsar, Google Pub/Sub and AWS SNS registrations each built a private options instance from your builder calls and then assigned its properties one at a time onto the options the container actually serves, so a property the builder could set but the assignment list omitted was collected and silently discarded, with nothing about the call site revealing which properties were in that state. The builder is now a view over the instance the options system owns, so there is no second instance and no list to fall out of step. **No action is required, and nothing you have already configured changes meaning**; the behaviour that changes is that a value you set is now guaranteed to arrive.

- **The Consul leader-election provider enforces the configured grace period.** It previously read the setting from nowhere and diverged from the bound in both directions: a single failed read of the leader key dropped leadership immediately, with no grace at all, while a renewal that threw left the candidate reporting leadership indefinitely — past the point where Consul's own session TTL had lapsed and another candidate could hold the lock. Both paths are now measured against the grace period, from the last exchange with Consul that confirmed this candidate holds the lock; a response in which Consul states the session is gone is definitive and still relinquishes at once. Grace defaults to 5 seconds; set `GracePeriod` to the window your protected resource can tolerate.

#### Documentation and schema corrections

- **BREAKING — the shipped SQL Server and PostgreSQL migrations no longer require a specific client to run.** Every SQL Server migration opened with `:on error exit`, the outbox schema declared its names with `:setvar` and referenced them as `$(OutboxTable)`, and six PostgreSQL migrations carried `\set ON_ERROR_STOP on`. These are `sqlcmd` and `psql` *client* commands, not SQL, so SSMS outside SQLCMD mode, Azure Data Studio, DbUp, Flyway, Liquibase, EF migrations, Npgsql, JDBC and any connection loop of your own sent them to the server and got `Msg 102, Incorrect syntax near ':'` or `42601: syntax error at or near "\"` on the script's first line, having applied nothing. Because the outbox store creates no tables at runtime, there was no other way to provision the outbox on those hosts — and with no tables, nothing is delivered. The SQL Server directive is replaced by plain T-SQL that does the same job in every client: each batch now opens with `IF @@TRANCOUNT = 0 SET NOEXEC ON;`, so once a refusal has rolled the transaction back, every later batch is sent but never executed and the database is not left half-migrated. **All of these now apply on any driver, unchanged and without preprocessing.** The check meant to keep client meta-commands out of shipped scripts could not fail — it asserted on text returned by the test helper that *strips* those commands, so it proved the helper copes with a directive rather than that the shipped file runs — and it now asserts against the bytes each script actually ships, so a re-added `\set`, `:setvar` or `:on error exit` fails immediately without needing a database.

- **Three shipped migrations that had no tests now have them, and three tenant-column changes now reach existing databases.** `AuditLogging.Postgres/Scripts/002_NarrowTenantIdToPortableMaximum.sql`, `EventSourcing.Postgres/Scripts/007_NarrowSnapshotTenantIdToPortableMaximum.sql` and `Saga.Oracle/Scripts/01-SagaSchema.Upgrade.sql` are covered against real PostgreSQL and Oracle: each converges a database at the prior version, is safe to run a second time, leaves a table it does not recognise alone, and — the property these exist for — **refuses rather than truncating** when a stored tenant identifier is longer than the column it is being narrowed to. No behaviour changed; these were already correct, and are now proven so. Truncating would merge two tenants that agree in their first 64 characters, and for the snapshot and saga tables that column is part of the primary key, so the merge would be a key collision rather than a mislabelling. Separately, `Excalibur.AuditLogging.Postgres`, `Excalibur.EventSourcing.Postgres` and `Excalibur.Saga.Oracle` changed the shape of their tenant column in the create script, which guards the table with an existence check — so a database provisioned by an earlier version kept the old shape and nothing reported it. Each package now ships the migration alongside its create script; running it against a database that already has the target shape does nothing, so it is safe to run twice or on a fresh install. If you overrode the default schema or table name, edit the literals named in each script's header.

- **The documented snapshot and event-store schemas no longer contradict the scripts we ship.** The snapshots page inlined a copy of the SQL Server `EventStoreSnapshots` table declaring `CreatedAt` as `DATETIME2` — with a comment arguing that `DATETIMEOFFSET` would not round-trip — while the shipped `002_CreateSnapshotSchema.sql` declares `DATETIMEOFFSET`, which is what the store reads; a consumer who provisioned from the page got a table whose `CreatedAt` matches no constructor, so every snapshot read failed outright rather than degrading. The same copy had drifted on column widths, `SnapshotId` nullability, the primary key's name and a missing index. The page no longer reproduces the schema at all: it points at the script shipped in each provider package, and now lists Oracle and PostgreSQL alongside SQL Server — both have shipped for some time and the page named only SQL Server, so there was no published Oracle snapshot schema to follow. The event-store setup guide had the same defect on the snapshot table, plus key columns a character wider than the shipped script's and a snapshot primary key exceeding SQL Server's clustered index key limit. And `002_CreateSnapshotSchema.sql` explained its own `NOT NULL` tenant column by contrasting it with an events table "which stays nullable to keep pre-tenancy rows reachable" — not the shape the package ships, and read as current guidance it would lead you to leave the events tenant column nullable and skip `004_MakeEventTenantTotal.sql`. No table shape changed; only the explanation did.

- **The outbox, metrics, source-generator and inbox documentation no longer teach code that does not work.** Five places across four pages showed `excalibur.AddOutbox(OutboxOptions.Balanced().Build())` and its `HighThroughput` / `HighReliability` / `Custom` siblings, but `AddOutbox` has exactly one public overload and it takes a configuration callback — a reader following the preset examples did not get a misconfigured outbox, they got code that would not build. Sixteen rows of the metrics reference named Postgres persistence and outbox instruments that no instrument emits: five near-misses in the persistence table, an entire `postgres.outbox.*` table that has never been emitted (those instruments are `excalibur.outbox.*` on the `Excalibur.Outbox.Postgres` meter, which the `Excalibur.Data.*` wildcard in the documented quick start does **not** match), and a documented `postgres_pool_utilization` query referring to no instrument at all — the framework registers no connection-pool gauge. The source-generator reference listed output files no generator emits, misattributed `PrecompiledHandlerMetadata.g.cs` and its runtime-query API to the wrong generator, and listed only some of the files two generators produce, so anyone who went looking for a generated file by the documented name did not find it. Documentation showing `options.ConfigureInbox(...)` is corrected — that call would not have compiled.

- **The getting-started query example compiles.** `Excalibur.Dispatch` now bundles its source generator, so `var result = await dispatcher.DispatchAsync(action, ct); result.ReturnValue` works as documented. The generator emits the typed `DispatchAsync` overload that carries the response type; without it the call bound to the non-generic `IMessageResult` and failed with `CS1061` on `.ReturnValue`. The generator was referenced but never packed, while the sibling analyzer was — so the inference worked on our build and not on yours. Installing it separately is no longer necessary, and every consumer is now on the zero-reflection handler-resolution path by default.

- **The saga architecture document no longer requires globally unique saga identifiers.** It stated that identifiers must be unique across tenants because the idempotency record carried no tenant term. That record was never live code, so the obligation was never enforced and is now obsolete on its own terms: the saga row binds its tenant at creation and the load filters on it, so two tenants may safely present the same saga identifier. No replacement guarantee is asserted in its place — the durability contract for saga event de-duplication is a bounded, best-effort window, and stating it precisely is open work. A written gap is better than an invented guarantee.

### Added

- **Oracle, Postgres and compliance packages now ship the schema their stores need.** `Excalibur.Outbox.Oracle` carried no DDL in any form and `Excalibur.Saga.Oracle` shipped only its timeout tables, not the sagas table itself. `Excalibur.EventSourcing.Oracle` shipped a script for the snapshot table — an optimisation — and none for `EVENTSTOREEVENTS`, the table the event store exists to write to, so every append failed with `ORA-00942` until the table was reconstructed by reading our source. `Excalibur.Outbox.Postgres` staged messages to `outbox`, `outbox_dead_letters` and `outbox_fence` and gave you no way to create any of them. Six GDPR erasure, data-inventory and legal-hold stores across `Excalibur.Compliance.SqlServer` and `Excalibur.Compliance.Postgres` verify their schema on startup and throw telling you to *"create the schema out of band"*, with no script in either package to follow. In each case the only complete definition lived in a test fixture, which is ours and not yours — so following our own instructions produced `ORA-00904`, `42703 column does not exist`, or an instruction that could not be carried out. All of these now ship a packed script under `scripts/`, and each README points at it rather than inlining a copy that would drift from it. Four further packages — the Postgres change data capture state store, the SQLite event store, and the Postgres and SQL Server leader-election health stores — carried their `CREATE TABLE` scripts in the source tree but not in the published package, and now include them too. The rule that packages them is declared once for every provider, so a provider added later cannot ship without its scripts.

- **`AddOpenSearchIndexManagement()` registers the OpenSearch index management services.** `IIndexLifecycleManager`, `IIndexTemplateManager`, `IIndexOperationsManager` and `IIndexAliasManager` were public and documented as resolvable from the container, and no entry point registered any of them — `GetRequiredService<IIndexLifecycleManager>()` threw. Call it after registering a client; it accepts either client registration shape, the `IOpenSearchClient` interface or the concrete `OpenSearchClient` this package's own entry points produce, and resolving a manager with no client in the container throws naming the registration you are missing rather than quietly building a client aimed at a default local address.

- **`ILeasedInboxStore` separates the self-expiring lease protocol from the caller-governed claim.** `IClaimableInboxStore` carried both — a claim whose TTL you govern, and a lease that expires on its own — the latter as a default implementation that threw, and the standard inbox path selected the lease purely by a type check, so **the DynamoDB, Firestore and Elasticsearch inbox stores threw `NotSupportedException` on the standard deduplication path.** They declare the claim capability and do not implement the lease, and the startup guard could not tell the difference because it probed one boolean across both protocols. Lease support is now its own interface and its own capability flag, so a store that cannot lease is never routed onto the lease path and a caller can ask before it calls; the dispatch path gates on the capability rather than the declared interface, because a decorator declares the interfaces it forwards and a type check therefore passes for a decorator whose inner store cannot serve the protocol.

- **Every event store accepts your own `IJsonTypeInfoResolver`, and `AddAotEventSerializer` is public.** The in-memory store plus the Cosmos DB, DynamoDB, Firestore, MongoDB, Oracle, PostgreSQL, Redis, SQLite and SQL Server providers each built their own serializer options, so a source-generated context registered in your container was never consulted and an ahead-of-time publish failed at runtime; `InMemoryEventStoreOptions.EventTypeInfoResolver` is the in-memory store's knob. Reflection remains the default and output is byte-identical when you supply nothing. `AddAotEventSerializer` registers the ahead-of-time event serializer with your source-generated `JsonSerializerContext` — the serializer existed but was internal and unregistered, while shipped surfaces including a runtime exception message told you to use it. Note that event metadata is a dictionary of `object`, so declare the closed types your metadata values use; declaring the dictionary type itself compiles and then fails at runtime.

- **The OpenSearch projection store validates its options.** `OpenSearchProjectionStoreOptions` had a validator that nothing registered, so an unparseable `NodeUri`, a non-positive `RequestTimeoutSeconds`, or a shard count below one reached the client instead of failing where you configured it. `AddOpenSearchProjectionStore<T>(...)` now registers it.

- **`FirestoreSnapshotStoreOptions` exposes the contended-write retry budget.** `MaxContendedWriteAttempts` (16) and `ContendedWriteBackoffMilliseconds` (25) were hardcoded constants. The number means what it says — the store's own loop is the only retry on the path, so setting it to four attempts a contended write four times.

- **The Cosmos DB event store lets you name the database.** `CosmosDbEventStoreOptions.DatabaseName` is now settable rather than fixed, so the store can live in a database you choose.

- **The DynamoDB event store no longer requires a change-feed client, and you can supply your own.** The store had come to demand an `IAmazonDynamoDBStreams` that no registration path provided, so the container could not construct it at all — an event store used without a change feed failed on resolution. A streams client is a change-feed concern, not an event-store one, so it is now optional; `StreamsClient(...)` and `StreamsClientFactory(...)` on the DynamoDB event-sourcing builder let you supply your own so it runs under the credentials, endpoint and telemetry you configured rather than an ambient default. A DynamoDB provider built from your own `IAmazonDynamoDB` also gains a constructor overload taking an `IAmazonDynamoDBStreams` alongside your document client — the client-only constructor marked the provider initialized without ever creating the streams client, and the change-feed path then dereferenced that field regardless. Both clients stay yours to dispose, and creating a change-feed subscription on the client-only constructor now fails immediately naming the overload to use instead.

- **The Consul leader-election builder gains `ResourceName(...)`**, without which that path could not name the resource it elects on.

### Fixed

#### Code generation and packaging

- **Handler registration no longer generates code that cannot compile when a project contains an abstract open-generic handler base.** A base declared as `abstract class JobHandlerBase<TRequest> : IActionHandler<TRequest, JobResult>` was collected as though it were a concrete handler, and the generated dispatch named `typeof(TRequest)` — a type parameter that does not exist at the point the generated code sits — so the consuming project failed with `CS0246`. The collector now skips abstract and static types and any handler, message or response type that still carries a type parameter, which covers all four generated files. Two further generators had the same gap and are corrected with it. This was reachable only when building against the packages, not against the repository, which is why it survived the test suites.

#### Delivery correctness — outbox, inbox and deduplication

- **The in-memory outbox store no longer faults while claiming messages as a producer writes.** Three scans counted matching messages in one pass and filled a fixed-size array in a second. The claim lock serialises claimers but not producers, so a message added between the two passes made the second pass find more than the first had sized for, and the claim threw `IndexOutOfRangeException`. Each scan is now a single pass. This affects `Excalibur.Outbox.InMemory` only; the database-backed stores claim in one statement and were never exposed to it.

- **BREAKING — the Firestore and Elasticsearch inbox stores produced colliding document ids, and correcting it changes the stored id.** Both joined the tenant, message id and handler type with `_` without separating a term that contains `_` from the separator between terms, so tenant `acme` with message `corp_42` and tenant `acme_corp` with message `42` addressed one document — and the second message was read as an already-seen duplicate and dropped, silently, on the success path. The ambiguity also defeated the reserved untenanted term, whose entire purpose is to be unmistakable: `__untenanted__` with message `a` and the real tenant `__untenanted` with message `_a` addressed the same document, so an untenanted entry and a tenanted one could deduplicate against each other. Each term is now percent-encoded and joined with `:`, which distinct messages cannot collide under. **This requires action if you run the inbox on either store:** entries written by an earlier version are addressed by the old id and are not found by this version, and the store deliberately does not fall back — a fallback would keep the ambiguous form alive indefinitely — so drain the inbox before upgrading, or re-key the existing entries. On Firestore the new id additionally carries a constant `inbox:` prefix, because Firestore rejects document ids matching `__.*__`; the same encoding escapes `/`, which Firestore reads as a path separator and which previously sent an entry to a path the matching read never looked in. Two writes that previously succeeded can now be refused, loudly and at composition time rather than silently: an id exceeding the store's document-id limit (512 bytes on Elasticsearch — percent-encoding expands, and a nested closed generic handler type name grows by roughly a quarter, so long handler type names that fitted before may not now), and a term containing an unpaired surrogate, which the encoder would otherwise fold onto a shared replacement character and merge with another message. Neither is ever resolved by truncating the key. Both procedures, and what to check before upgrading, are in [Firestore and Elasticsearch inbox keys change shape](https://docs.excalibur-dispatch.dev/docs/migration/inbox-document-id-rekey). No other inbox provider changed.

- **Four outbox stores decided whether a lease had expired by comparing two machines' clocks.** MongoDB, Redis, Elasticsearch and Marten compared a lease timestamp written by one dispatcher against a cutoff computed from another dispatcher's clock. Where two dispatcher hosts disagreed about the time by more than the lease timeout, the one running ahead read a live lease as expired and claimed a message the other was still delivering — with no crash, no pause and no elapsed time. The atomic claim underneath did not prevent this and could not: it decides which of two *simultaneous* claimants wins, and under clock skew the two are not simultaneous, so the second dispatcher's write was the only one at that instant and succeeded on a condition that was already false. Each store now evaluates both sides of that comparison on one clock every dispatcher shares — `clock_timestamp()` on Marten, `$$NOW` on MongoDB, `redis.call('TIME')` on Redis, and a node-side conditional update on Elasticsearch. **If you run more than one dispatcher against any of those four stores you were exposed to duplicate concurrent delivery proportional to your clock skew, and no longer are.** The **Oracle** and **Elasticsearch** failure-anchored retry floor had the same fault in the other direction — the floor is what keeps a failing destination from being hot-looped at poll cadence, and one side of the comparison was produced somewhere other than where it was read, so the retry was delayed or advanced by exactly however far the two machines disagreed, quietly, and a store that never hands a due message back satisfies every safety property while delivering nothing. Handlers must still be idempotent: the outbox is at-least-once by design.

- **The MongoDB outbox reads both durable shapes of a stored instant, so a message staged by an earlier version is judged correctly.** This package now writes instants as BSON dates; a message staged by a previously published version is on disk in the driver's default `{ DateTime, Ticks, Offset }` sub-document shape, and nothing rewrites it. The two are not interchangeable to the server: BSON's canonical type ordering places every sub-document **below** every date, so an aggregation comparison answered such a field the same way at every instant — **a lease written by an older dispatcher read as expired always**, and during a rolling upgrade a newer dispatcher would claim a message an older one was still delivering, then re-claim it on every subsequent poll, a duplicate window bounded by nothing. Query operators are type-bracketed and fail the opposite way, hiding such a message from a comparison rather than always matching it, which is how a scheduled or sent message could be passed over indefinitely. Every site that compares an instant now reads both shapes. **No action is required and no migration is needed** — mixed collections are handled, and messages keep their existing shape until they are next written.

- **Two SQL Server outbox clock defects: a message whose backoff had elapsed could fail to come back, and one could stay invisible for as long as the dispatcher's clock trailed the database's.** Three adjacent predicates in the claim used two different clock functions — `SYSUTCDATETIME()` (accurate to about 100 nanoseconds) for scheduled-due and next-attempt, `GETUTCDATE()` (about 3.33 milliseconds) for the lease — and the lease comparison is strict, so a claim and a reclaim landing inside the same tick compared equal and the lease read as not yet expired, so **a message that should have been retried was not returned** until some later poll fell in a different tick. Separately, due-ness was decided against an instant supplied by the dispatcher while the failure backoff writes `NextAttemptAt` from the database's own clock — deliberately, so a dispatcher with a fast clock cannot shorten the backoff floor — so skew in the other direction left a message due on the server while the dispatcher still believed it was in the future, unclaimable until the dispatcher caught up. Every predicate now reads the database clock at one resolution. **No action is required**; the delivery guarantee is unchanged, and nothing is delivered earlier than its backoff allows.

- **The Elasticsearch outbox no longer hands the same messages to every poller, and a late failure report can no longer resurrect a delivered message.** Three defects in the same store, all reachable from the last published release.

- **The documented Postgres and Oracle outbox connection-string paths could not start.** Both registered their database dependency with a no-argument factory lambda, which cannot bind the factory overload and bound the instance overload instead — registering a `Func<NpgsqlConnection>` (and `Func<OracleConnection>`) under its own type. `IDb`, which the store actually resolves, was registered nowhere in the framework, so `AddOutbox(o => o.UsePostgres(connectionString))` produced a store that threw `No service for type Excalibur.Data.IDb has been registered` the first time anything resolved it. Both now register `IDb` explicitly; the builder paths that supply a data source were unaffected.

- **Leader election gates the outbox drain on every registration path, not most of them.** The generic path and three store-specific verbs wired the gate; the builder and factory-only paths did not — Consul, Kubernetes and in-memory among them — so a host that reached leader election through one of those verbs got an outbox draining **on every instance at once**, which is the failure leader election is registered to prevent. `AddPostgresLeaderElection`, `AddPostgresHealthBasedLeaderElection`, `AddSqlServerHealthBasedLeaderElection` and the two Consul per-resource registrations made an election resolvable but never registered the outbox leader gate, so nothing carried the fencing token to the drain and a superseded leader could claim and complete messages it no longer owned. All paths now register the gate. **If you register leader election through a builder rather than the generic `AddLeaderElection(...)` entry point, you were exposed to concurrent drain across your instances and no longer are.** Handlers must still be idempotent.

- **In-memory leader election could leave a stopped process holding leadership forever, and a leader relinquishing could delete its successor's record.** Acquiring leadership checked that the candidate was running and then took the resource — two steps, with a shutdown able to land between them — and a lease-renewal callback already dispatched to the thread pool keeps running after its timer is disarmed, so both paths could take the resource *after* the shutdown had run its release and found nothing to release, locking every other instance out. The shutdown, dispose and unhealthy step-down paths could likewise delete a record a successor had just written, leaving that successor believing it still led while the resource stood free.

- **A handler could run one more time than it should, and the inbox would then report that message as never processed at all.** This affects the in-memory, MongoDB, SQL Server, PostgreSQL, Oracle, Cosmos DB, DynamoDB and Elasticsearch inbox stores. Two related races underlie it: the in-memory store told two callers at once that each of them held the same message, and the second one's write erased the first one's record; and on MongoDB, a plain claim stores no lease expiry, and the lease path's "has this lease expired?" test read that stored-but-empty value as a date infinitely far in the past — because an empty value sorts below every real date — so a message that had just been claimed by one caller read to the other as a long-abandoned claim and was handed straight to it. Both callers were told `true`, both ran the handler, the message produced two sets of side effects, and nothing reported an error. The in-memory store backs `AddInMemoryInboxStore()` and is what the local-development and testing paths run on.

- **A MongoDB inbox entry whose processing host died was never retried, and the message was lost silently.** The atomic lease claim inserted the entry without a retry-count field, and the drain that re-admits abandoned and failed entries selects on `retryCount < maxRetries` -- a range comparison, which in MongoDB does not match a document where the field is absent. A lease-created entry was therefore invisible to that read permanently: once the host holding the lease died, no processor held the message and nothing would ever select it again. There was no error and no dead-letter entry; the message simply stopped existing as far as the inbox was concerned. The relational providers never showed this, because their column carries a `NOT NULL DEFAULT 0` and the field is always present. The claim now writes the retry count explicitly on insert.
  **This defect is present in `10.0.0-alpha.8` and affects only `Excalibur.Inbox.MongoDB`.** Moving to a later pre-release stops new entries being stranded, but it does **not** repair entries already written by the affected version -- those documents still lack the field and stay invisible to the retry drain. If you have run the MongoDB inbox on that version, treat any message whose consumer crashed mid-handling as unprocessed: audit the collection for entries left in `Processing` with no retry count, set that field to `0` so the drain can see them, or re-drive the affected messages from their source.

- **Composite deduplication keys were not injective across six inbox and change-data-capture stores**, so two different message identities could produce the same key and a message could be treated as an already-seen duplicate and silently dropped. The in-memory deduplicator used by light-mode inbox processing and by idempotent handlers could also hand the same message id to two callers at once, because a caller that removed an expired entry removed whatever occupied that id rather than the entry it had read.

- **`Excalibur.Inbox.Oracle`: `OracleInboxStore` now implements `IScopedTransactionalInboxStore`.** It reported `SupportsTransactional = true` while lacking the seam the inbox middleware type-tests to select the exactly-once path, so an undecorated Oracle inbox silently processed at-least-once instead. Handlers must still be idempotent across a process crash; what changes is that the handler's writes and the processed-mark now commit in one Oracle transaction on the success path.

- **The inbox carries the logical handler type in its own field** rather than parsing it back out of the deduplication id, so the identifier's format is no longer load-bearing for handler resolution.

- **A dead-lettered message drained in a batch was filed under no tenant.** The dead-letter queue stores an entry under the ambient tenant, so whoever files it has to establish that tenant. The single-message path did, by wrapping its whole body in a tenant scope; the batch path opened its scope inside the parallel worker, deferred failures to a list, and drained that list afterwards — by which time the scope was gone — so a dead letter belonging to one tenant was recorded under the untenanted sentinel. It failed silently, because the destination column is not nullable and the sentinel satisfies it, so the entry simply became invisible to the tenant it came from. The tenant is now established where the entry is filed, from the message itself. Single-message routing is unchanged.

- **The Postgres dead-letter store can list messages.** `GetMessagesAsync` built its filter clauses by appending space-prefixed fragments, then appended the trailing `ORDER BY`/`LIMIT`/`OFFSET` from a raw string literal that began at column zero — so the statement ran as `... = @TenantIdORDER BY ...` and the store **threw on every call**, including against an empty store, with or without filters. Listing dead-lettered messages on Postgres was unavailable rather than degraded. **SQL Server was never affected.**

#### Event sourcing, sagas and projections

- **Optimistic-concurrency losers were misreported by four event stores.** SQL Server reported some losers of a concurrent append as an ordinary failure rather than a concurrency conflict, because its unique-constraint handler matched on the driver's exception type while the insert runs through the data-request seam, which wraps that exception — so a reload-and-retry policy keyed on `IsConcurrencyConflict` never fired and `IEventSourcedRepository` raised a resource error where it should have raised a concurrency error. The handler now unwraps before classifying, on both the plain and outbox-staging append paths. The PostgreSQL, Cosmos DB and SQLite stores misreported the same thing, one of them in the opposite direction: a version reported in conflict with itself. In every case no events were lost or written twice and exactly one writer won every race — what was wrong is what the loser was told.

- **BREAKING — SQLite snapshots survive the upgrade instead of breaking every read and write.** An existing SQLite snapshot database was created before the snapshot table had a tenant column, and the store creates its table with `CREATE TABLE IF NOT EXISTS`, which does not alter a table that already exists — so the table kept its old shape while the store issued SQL naming a column that was not there, and **every** snapshot read and **every** snapshot write failed with `SQLite Error 1: 'no such column: TenantId'`. Not a degradation, a hard failure on the first snapshot operation after upgrading, and reachable from the last published release: no released version has ever had that column, so any SQLite database in the field is in exactly this state.

- **Right-to-erasure never worked on SQL Server, and erasing a data subject stopped your live subscriptions and projections permanently.** `EraseEventsAsync` tombstones an event by setting its payload to NULL while keeping the row, so the stream's versions stay contiguous and replay does not see a hole — but `001_CreateEventStoreSchema.sql` declared `EventData` as `VARBINARY(MAX) NOT NULL`, so the engine rejected that UPDATE outright: the erase call failed and **no payload was destroyed** — not a partial erase, no erase at all, on the path used to satisfy a data subject's erasure request. Only SQL Server was affected; the Postgres, Oracle, MongoDB and in-memory stores already tombstone this way, and the documented schema on the docs site has always shown the column nullable. Separately, tombstoning replaces an event's type with a reserved marker while preserving its position in the stream; aggregate rehydration and projection rebuilds recognised that marker, but seven other readers did not and instead tried to resolve it as though it were one of your event types.

- **Enabling a decorator silently downgraded the event store's capabilities, and enabling tenancy or projection encryption made pagination disappear.** With the transactional outbox strategy the repository checked `_eventStore is ITransactionalEventStore` to decide whether events and outbox rows could be written in one transaction — but every event store decorator (telemetry, throughput metrics, tenant scoping, encryption, tiered storage) declared only `IEventStore`, so enabling any one of them made the check fail and quietly downgraded the write to non-transactional staging on providers that support the atomic path, with nothing logged. `IEventStoreArchive` was dropped the same way. `TenantScopedProjectionStore` and `EncryptingProjectionStoreDecorator` implemented only `IProjectionStore<T>`, so the `store is IPageableProjectionStore<T>` check the documentation told you to write returned `false` once either decorator was in place, against providers that implement pagination perfectly well — offset pagination is implemented by three stores and cursor pagination by two, and all of it became undetectable the moment tenancy was enabled, silently demoting callers to whole-set queries.

- **`SagaTimeoutDeliveryService` requires the saga type registry it was already depending on.** The parameter was optional and defaulted to null, but it is the only type-resolution path in the service — so a host that composed the service without one resolved nothing and **retired every due timeout undelivered**, silently. It is now a required constructor parameter that throws if absent; the framework's own registration already supplies it.

- **Four Firestore snapshot and write defects.** Two tenants could share one snapshot document, because snapshot ids join tenant, type and aggregate id with `_` and escaped each part but not the separator — so tenant `a` with type `b_c` and tenant `a_b` with type `c` produced the same id, and one tenant could read and overwrite the other's snapshot. The separator is now escaped along with `%` and `/`, making the id injective. **Snapshots stored under an aggregate type or id containing `_` are written at a new id and the old document is not read again**; no data is lost, because a snapshot is an optimisation over the event stream, but the first load of an affected aggregate replays instead of restoring. A snapshot prune could also delete a newer snapshot than the one it checked, the version test and the delete being separate operations; both now run in one transaction. And Firestore re-runs a transaction callback when the transaction conflicts, so three call sites that recorded their verdict in a variable set inside that callback without clearing it per attempt let a conflict, missing document or etag mismatch outlive the attempt that observed it — the retry committed and the caller was told the write had failed, which for the event store meant a successful append raising a concurrency error and prompting callers to append again.

- **Concurrent snapshot saves to Firestore no longer stall on a document lock, and a concurrency guarantee that was never being checked now is.** `SaveSnapshotAsync` arbitrated concurrent savers with a Firestore transaction, which takes a lock on the document; ten savers contending for one aggregate's snapshot could leave *every* one of them waiting and none of them landing, for minutes at a time, and no attempt budget small enough to be sane in production was large enough to outlast it. The save now uses a conditional write — read the document, then create it if it was absent or update it under the update time the read observed, and re-read if the server rejects the write — so nothing is locked and a losing writer is told immediately rather than queued. The stored document is unchanged and needs no migration; `MaxContendedWriteAttempts` now defaults to **16** rather than 40, because without a lock to outlast a writer needs at most one extra attempt per concurrent writer holding a lower version, and across 20 runs of ten concurrent savers the deepest any writer reached was attempt 5. If you had raised this option to compensate for the old behaviour, you can lower it again. The conformance arm covering concurrent rising versions had been shadowed by a weaker local test, so the suite read as complete while the shipped contract went unexercised; the arm is now wired, and it passes.

- **The SQLite event store resolves again through the keyed registration.** Removing the persistence provider factory also removed a keyed `IEventStore` registration that resolution by provider name depends on; it is now registered by the provider's own path rather than by a factory.

#### Change data capture

- **A resumed DynamoDB consumer skipped records whenever a shard split.** The iterator for a shard with no saved position was chosen by asking whether the current position was "the beginning" — but that stops being true after the first record any consumer handles, so on every consumer that had ever made progress the safe branch was unreachable and each newly discovered shard opened at `LATEST`. An unknown shard is almost always a split child, and DynamoDB gives a split child every write since the split, so those writes were skipped silently: no exception, no gap counter, no log line, while the processor appeared to make healthy progress. A shard with a saved sequence number still resumes immediately after it; every other shard now reads from the trim horizon, and starting from "now" is honoured only where it is unambiguous. **Expect redelivery after a split rather than a gap; handlers must be idempotent, which at-least-once delivery already required.**

- **SQL Server change-data-capture recovery from a stale position gave up on the first transient database fault**, stopping the capture producer for the rest of the run, whenever a recovery strategy other than `Throw` is configured. Recovery settings were also silently discarded: the registration installed a pre-built options instance rather than routing the type through the options pipeline, so a consumer's `Configure<CdcRecoveryOptions>(...)` and anything bound from `appsettings` were never applied and the recovery strategy, retry attempt count and retry delay always took their built-in defaults, with no error and no warning. **If you configured these settings and observed the default behavior anyway, this is why**; on upgrade your configured values take effect for the first time, which may change recovery timing in a system tuned around the defaults.

- **A change-data-capture position token changed every time it was rebuilt.** The DynamoDB and Firestore position tokens included the wall-clock instant at which the object was constructed, so two tokens for the same place in the stream never matched — tokens could not be compared, deduplicated or diffed, and a reloaded position never equalled the position it was saved from. This also disagreed with the types' own equality, which had always ignored that instant. Tokens are now a function of the position alone.

- **A change-data-capture processor disposed a Cosmos DB client it did not own**, leaving an already-constructed client disposed underneath the code that supplied it.

#### Data providers

- **An Oracle migration script that refused to run still reported success, so an unattended pipeline recorded a declined migration as applied.** The shipped Oracle upgrade and migration scripts signal a refusal -- a tenant identifier too long to narrow, a table that is not the shape the script expects -- by raising an error from a PL/SQL block. SQL*Plus returns exit code 0 for that unless the script asks it not to, so a runner that checks the exit code saw success, moved on, and applied the next step to a database that had not been changed. Every Oracle script that can refuse now carries `WHENEVER SQLERROR EXIT FAILURE ROLLBACK`, so a refusal is a non-zero exit; a successful run is unaffected and still exits 0. The PostgreSQL scripts already behaved this way. If you run these interactively, note that a failure now ends the SQL*Plus session -- issue `WHENEVER SQLERROR CONTINUE` beforehand if you would rather keep it.

- **A batch write to Firestore reported success for a write it never performed, and writing any document failed once the write could be attempted.** `ExecuteBatchAsync` decided what to do with a create or a replace by testing the operation against an interface that no type in the framework implemented and that no consumer could implement, because it was not public — so the test could never succeed, an unmatched operation was skipped, the batch committed without it, and every operation in the batch was still reported back as succeeded with status 200. Nothing was logged and nothing threw, so a caller learned about the missing document whenever they next went looking for it. Only deletes ever reached Firestore. Underneath that, the provider converted a document to the map Firestore stores by round-tripping it through JSON into a dictionary, which leaves every value as a `JsonElement` — a type the Firestore SDK has no converter for — so any document with a field raised *"Unable to create converter for type System.Text.Json.JsonElement"*, affecting `CreateAsync` and `UpdateAsync` as well as the batch. This had gone unseen because the provider's conformance suite covers metadata, capabilities and health but never wrote a document; the single-document round trip is now covered against a real Firestore emulator alongside the batch.

- **Configuring a Firestore emulator host threw at startup in four packages, and two stores configured for different emulators could talk to the same one.** `Excalibur.Data.Firestore`, `Excalibur.EventSourcing.Firestore`, `Excalibur.Inbox.Firestore` and `Excalibur.Saga.Firestore` built their client with both an explicit endpoint and `EmulatorDetection.EmulatorOnly`, which the client library rejects, so any registration supplying an emulator host failed to resolve a client at all; they now pass the endpoint with insecure credentials, which is the combination that reaches an emulator. The stores also routed their emulator host through the process-wide `FIRESTORE_EMULATOR_HOST` variable, which is first-write-wins, and the helper reports a conflicting value by returning `false` while every caller discarded it — so the second store silently used the first store's endpoint and kept using it after that endpoint was gone. Every Firestore store now takes its endpoint per instance and no longer writes that variable.

- **The Elasticsearch and OpenSearch providers reported themselves available without ever contacting the cluster.** `InitializeAsync` on both performed no I/O at all — it set a flag and returned — so `IsAvailable` was `true` against a cluster that was unreachable, misconfigured or not running, and health reporting built on it was answering from a value it had not verified. Both now verify reachability, the same ping behind `TestConnectionAsync`, before reporting available, and throw `InvalidOperationException` when the cluster does not answer, matching the MySQL provider's long-standing behavior. **If initialization now throws where it previously succeeded, the cluster was already unreachable and calls against it were already failing; the failure has moved to startup, where it is diagnosable.**

- **A disposed SQL Server persistence provider reported itself available.** `IsAvailable` on that provider is latched by its health probe rather than derived from disposal, and `DisposeCoreAsync` never cleared it, so after disposal it kept reporting the last successful probe and a health check or failover routine would keep selecting a provider whose connection semaphore had already been released. Every other provider folds disposal into that expression.

- **The Redis persistence provider reported that it supported transactions, then threw on every use.** `GetService(typeof(IPersistenceProviderTransaction))` returned the provider, and every method on that capability throws — Redis has no client-side transaction, and the atomicity it offers is server-side Lua — so asking whether the capability was available answered yes and the refusal arrived later as a `NotSupportedException` from something you had been told you had. It now returns `null`, the documented way to decline, so you can branch on the answer at discovery. The health capability is genuinely implemented and is still offered.

- **The OpenSearch projection store ignored a client you registered and talked to the default local node instead.** `AddOpenSearchProjectionStore` built a client from `OpenSearchProjectionStoreOptions.NodeUri` unconditionally, so a consumer who deliberately registered their own `IOpenSearchClient` — configured for their cluster, their credentials, their transport settings — got a store that quietly read and wrote somewhere else. The registration now prefers a registered `IOpenSearchClient` and falls back to `NodeUri` only when none is present.

- **A host that configured Elasticsearch security through the documented entry point could not start.** `AddElasticsearchSecurity(configuration, configureOptions)` registers the security monitoring background service, and the monitor it resolves asked for its settings as a bare `SecurityMonitoringOptions`, which nothing registered, so startup failed with *Unable to resolve service for type 'SecurityMonitoringOptions'*. The registration that would have supplied it had been removed on the grounds that init-only properties cannot be set — true of a `Configure` delegate, but not of the configuration binder, which assigns by reflection and is what every neighbouring settings type in the package already uses. `AddElasticsearchSecurity` also now registers an `IHttpClientFactory`: the Elasticsearch authentication provider takes one for OAuth2 token operations and nothing in the package supplied it, so resolving `IElasticsearchAuthenticationProvider` failed unless the host had called `AddHttpClient()` itself. `Microsoft.Extensions.Http` is now a direct dependency of the package.

- **Three relational retry policies grew their backoff without a ceiling**, so a configuration the validator accepted could sleep for hours inside a single data request. This affects the Postgres, MySQL and SQL Server data providers.

- **The SQL Server migrator could never acquire its own lock, so no migration ever ran, and both migrators recorded a checksum they never compared.** `SqlServerMigrator` took its serialization lock with `sp_getapplock` and did not name a lock owner, so the procedure defaulted to transaction ownership while the migrator calls it on a bare connection with no transaction open — SQL Server rejects that outright, returning `-999` rather than blocking, and the migrator read any negative value as contention. Every call to `MigrateAsync` and `RollbackAsync` therefore returned *"Failed to acquire migration lock. Another migration may be in progress"* on every database, with no second instance anywhere, and `SqlServerMigrationHostedService` turned that into a failure to start. The lock is now taken and released with session ownership: held for the whole run while each migration commits in its own transaction, and released when the connection closes even if the process dies mid-run. A rejected acquisition reports the code the server returned, so a genuine wait-timeout (`-1`) reads differently from a rejected call. `PostgresMigrator` was never affected, because Postgres advisory locks are session-scoped already. Both migrators also hashed each migration script into the history table's `Checksum` column and read it back with no code path comparing it — whether a migration was pending was decided by its id alone, so a database that had run an earlier body of a numbered migration carried a row asserting the migration was applied, a stored hash proving it was a different script, and a migrator that never looked; later migrations were applied on top of a schema nobody had verified.

- **`SqlServerPersistenceProvider`'s constructor no longer takes a `SqlDataAccessPolicyFactory`.** The dependency was required by DI and never read. Nothing to do if you register through `AddSqlServerPersistence`; if you construct the provider yourself, drop the last argument.

#### Configuration that never took effect

- **Options types across fifteen packages advertised startup validation that never ran.** Each declared an `IValidateOptions<T>` stating the rules its options must satisfy, and each registration path called `ValidateOnStart()`, but the validator was never added to the container — so `ValidateOnStart()` resolved the options and validated nothing, and a host configured with a missing connection string, a non-positive timeout or a batch size outside its permitted range started cleanly and failed later, at the first operation that depended on the value, with an error describing the symptom rather than the configuration that caused it. The validators are now registered by the `Add*` method of the package that owns them. This affects Change Data Capture for Cosmos DB, DynamoDB, SQL Server and in-memory; the Cosmos DB and Postgres projection stores; the Firestore snapshot store; materialized views; snapshot upgrading; and the dispatch timeout middleware. **Behavior change on upgrade:** a host whose configuration was already invalid now fails at startup instead of at first use. That is the intended outcome, but it surfaces at a different moment than before; no shipped default violates any of these rules, so a host that starts today on default configuration continues to. Two further options types were validated by rules bound to a base class nothing resolves — `ProviderOptions` (shared transport settings) and the adaptive-TTL cache options — so their rules were unreachable regardless of registration; the provider timeout and retry-policy delay rules now run for the AWS and Azure transports, and the adaptive TTL bounds for the rule-based cache. One error message is corrected with them: an invalid provider timeout used to advise configuring `ProviderOptions` directly, which has no effect, and now points at the transport's own provider options.

- **Named transports overwrote each other's options.** A named registration configured the same *unnamed* options instance as every other registration of that transport, so whichever ran last silently supplied the settings for **both** — two SQS transports named for different queues ran against one queue, a per-transport KMS key could not reach its own queue, and a second `AddAzureServiceBusTransport(...)`, `AddKafkaTransport("...", ...)` or `AddRabbitMQTransport("...", ...)` in one container replaced the first one's entity, brokers, consumer group, queue and prefetch settings. It failed silently rather than throwing, and the shipped XML examples demonstrated exactly the broken configuration — our own published example for `AddAzureServiceBusTransport` shows the two-transport scenario. Ten transports were affected: AWS SQS, AWS SNS, AWS EventBridge, Azure Service Bus, Azure Event Hubs, Azure Storage Queue, Google Pub/Sub, Kafka, RabbitMQ and gRPC. Each named registration now configures and resolves its own options instance; the unnamed instance is still configured, so types taking `IOptions<KafkaOptions>` or `IOptions<RabbitMqOptions>` directly are unaffected, and **a host with a single transport of any of these types sees no change at all.** If you worked around this by splitting hosts, or by keeping two configurations deliberately identical, you can stop.

- **Six audit exporters and one audit sink ignored the HTTP client they were configured with.** The Elasticsearch, OpenSearch, AWS CloudWatch, Datadog, Google Cloud Logging, Microsoft Sentinel and Splunk audit packages each registered a typed `HttpClient` with `AddHttpClient` — applying the timeout, the resilience pipeline, the node-failover handler and, for Splunk, the primary handler that honours `ValidateCertificate` — and then registered the exporter a second time by its implementation type. That second registration is what a consumer resolves, and the container builds it from its own plain `HttpClient` rather than the configured one. Everything applied to the typed client was therefore inert on the only path anything uses: `MaxRetryAttempts`, `RetryBaseDelay` and `Timeout` had no effect, every node past the first in `NodeUrls` was never contacted, requests used the 100-second default timeout, and Splunk's certificate-validation setting was not applied. The exporters and the sink now resolve through the typed client. This was measured against a real container before and after — the resolved `HttpClient` was a different instance carrying the default timeout — rather than inferred from the registration code.

- **`ClaimCheckOptions.EnableMetrics` now controls whether claim check metrics are emitted.** The property defaulted to `true` and no provider read it, so it neither switched anything on nor off: no claim check counters, duration histograms or payload-size histograms were produced regardless of what you set. `AddClaimCheck<TProvider>(...)` now wraps your provider in the instrumentation decorator when the option is set, and registers the provider undecorated when it is not. Meter and activity-source name: `Excalibur.Dispatch.Patterns.ClaimCheck`. Metrics are on by default and will begin appearing where they previously did not; if you resolve `IClaimCheckProvider` and cast it to your own provider type, that cast now fails while metrics are enabled — depend on the interface, or set `EnableMetrics = false`.

- **A Pub/Sub batch aimed every message it held at your handler at once, ignoring the concurrency you configured, and the pull receiver ignored its request timeout.** `BatchOptions.ConcurrentBatchProcessors` bounded how many batches were received concurrently but never reached the fan-out *inside* a batch, which started one task per message and awaited them together. A batch holds up to `MaxMessagesPerBatch`, which defaults to 1000, so a consumer who set that option to protect a downstream service still saw up to a thousand concurrent handler invocations against it — on their infrastructure, not ours. The processor now fans out under `Parallel.ForEachAsync` with `MaxDegreeOfParallelism` set from the option, so the peak number of in-flight handler invocations is the number you asked for, and a cancelled batch surfaces `OperationCanceledException` as the ordering-aware processor already did. `PubSubTransportReceiver` also accepted a request timeout and never applied it.

- **A sharded host with no ambient tenant was routed to the default shard instead of being refused.** `ITenantShardMap.CurrentShard(ITenantContext)` and `IAmbientTenantStoreResolver<TStore>.ResolveCurrent()` substituted an empty tenant identifier when the tenant context had resolved no tenant, and a shard map answers an unrecognised identifier with the shard named by `ShardMapOptions.DefaultShardId` — so with a default shard configured the call succeeded and handed back that shard's store, and the caller read and wrote whichever tenant that shard holds, with no exception, no log, and no other signal. With no default shard configured the empty identifier reached `TenantShardNotFoundException`, a confusing report of the same fault. The ambient tenant scope is also now established where the tenant is actually read, rather than at a point some read paths did not pass through.

#### Auditing and compliance

- **The audit trail never named who acted — every record reported the actor as "System" — and `AddAuditContext()` documented a middleware it never registered.** `IActivityContext.AccessToken()` read a context entry that nothing in the framework ever wrote, so `ActivityAudit` fell back to its no-caller value on every record: `Login`, `UserId` and `UserName` all read "System", and the `X-Raised-By` header on a record that took the outbox fallback read "Unknown" — including for an action dispatched in a request scope carrying a live `IAccessToken`. An audit trail that cannot name the actor does not satisfy the obligations it is kept for. The audit middleware now takes the caller's access token from the same scope it takes the activity context from. Separately, `AddAuditContext()` promised the scoped `IAuditContext` was filled with the message's correlation id, tenant and actor before a handler runs and registered nothing to fill it, so every entry a handler recorded through an injected `IAuditContext` carried no correlation id, no tenant and an actor of "unknown" while the API documenting it said the opposite; it now registers that middleware and resolves the audit context and the `IAuditActorProvider` from the scope each message is processed in. An action dispatched without a request scope has no caller and is still recorded as "System", as is an anonymous caller.

- **Every audit record after the first carried the first caller's tenant.** `AuditMiddleware` took the scoped `IActivityContext` as a constructor dependency, but a dispatch middleware instance is built once from the root provider and lives for the process — so the tenant, correlation id, client address and ETag captured for the first auditable action were written into every audit record the process produced afterwards, across tenants. On a multi-tenant host the audit trail attributed one tenant's activity to another. The middleware now resolves the audit context from the scope each action is dispatched in.

- **RBAC audit stores answered with one caller's identity and role for the life of the process, and could not start at all under scope validation.** `AddRbacAuditStore` and `AddAuditAnnotations` register their decorators with a singleton lifetime and took the role provider, the actor provider and the meta-audit logger as constructor arguments — all per-caller services — so the container resolved them once, from the root, and the same values answered every later call. Every meta-audit entry, the record of who read or annotated the audit trail, named whichever caller happened to be first; the role check, which is an access-control decision, was decided on that caller's role; and the annotation stores stamped that caller's identity onto each annotation as its author, which also decides which annotations a later read returns. With scope validation enabled — the default in an ASP.NET Core development environment — the wiring the documentation describes did not start, failing with "cannot consume scoped service from singleton". The stores now open a scope per operation, so none of these can be held across callers.

- **Audit integrity verification was wrong in four ways, in both directions.** An intact multi-tenant trail was reported as tampered, because the SQL Server and Postgres stores write one hash chain per tenant and application while verification compared each record against whichever record happened to sit next to it in the global write order — so every estate with more than one tenant or application saw `ViolationsDetected` on a trail nothing had touched, and a verifier that reports tampering on healthy data is one that gets switched off, taking the real detections with it. Untenanted records failed their own verification, because the integrity tag is computed over the record as supplied, where an untenanted event carries no tenant, while the database column holds a reserved term instead — so verification re-computed the tag over a different record than the one signed; the stored term is now folded back to the value that was signed, with **no migration and no re-tagging**, because the tags were always correct. In the other direction, a record deleted from the *middle* of a trail reported as intact, because each record was checked against its own stored claim about its predecessor, which lives in the same row and survives the removal of the record it names; and a date-ranged verification could not detect records deleted from the *front* of a range, because the first record in range was treated as though it began the chain. Each record is now checked against the record that actually precedes it, the walk is seeded with the tag of the record immediately preceding the range, and a verified range examines the contiguous run of the chain spanning it — so a record written between two others but stamped outside the range no longer leaves a hole indistinguishable from a deletion, and `EventsVerified` counts what was examined, which can exceed the number of records whose timestamps fall inside the window. Asserting that a range starts at the beginning of the chain is now something a caller states explicitly rather than something verification assumes.

- **BREAKING — audit integrity verification reports three outcomes, and `AuditIntegrityResult.IsValid` is removed.** Verification could not distinguish *"I examined 4,000 events and every hash held"* from *"I examined nothing"* — both were `IsValid == true`. Every audit store returned that same passing result for a window containing no events, and the SOC2 audit-logging control turned it into an evidence record reading **"Audit log integrity verification: Passed"** for a period in which no record was read at all. That is an assurance nobody earned, in a document handed to an external auditor.

- **BREAKING — an encrypted audit query is refused instead of answered with an empty result set.** Audit field encryption is randomized, so two records holding the same value hold different ciphertext and no comparison against the plaintext you supply can match either. A query filtering on such a field previously returned zero rows, which reads as *"no such events"* while the events are present — the worst answer available from a compliance trail. It now throws `NotSupportedException` naming the field and the option that governs it.

- **BREAKING — an erasure store's failures can be told apart by the caller, and a duplicate legal hold no longer looks like an unresolved tenant.** `IErasureStore` specified `InvalidOperationException` as meaning exactly *"a request with this RequestId already exists"* and invited you to branch on it, but **four** conditions raised that type: the duplicate, an absent or stale schema, a missing-tenant failure, and a disposed store. Only the first means the request is safely stored; on the other three nothing was written, so a caller reading *"already on file"* stopped retrying and an erasure request was dropped with nothing anywhere reporting it. `DuplicateErasureRequestException` and `DuplicateErasureCertificateException` now signal the genuine duplicate, and schema and disposal failures surface as themselves. `ILegalHoldStore.SaveHoldAsync` likewise raises the new **`DuplicateLegalHoldException`** on the in-memory, PostgreSQL and SQL Server stores instead of a bare `InvalidOperationException` — `TenantRequiredException` also derives from `InvalidOperationException`, so the natural `catch (InvalidOperationException) { /* already filed */ }` treated a hold that was **never written** as one already on file, and a legal hold blocks erasure, so losing one does not fail safe: the next erasure runs and reports success over data you were required to keep. All the new types derive from `InvalidOperationException`, so existing broad catches still compile; narrow them.

- **An expiring access review campaign logged that reviewers had been notified when nobody had, and never extended the deadline it said it extended.** The `NotifyAndExtend` expiry policy resolved a notifier that fell back to a no-op default when you had registered none, called it, and then wrote `Campaign '...' extended and reviewers notified.` to the log — an access-review audit trail asserting a notification that was never sent. The same branch then marked the campaign **Expired** rather than extending it, so `ExtensionDays` had no effect anywhere despite being documented as the number of days the deadline is extended. Both halves of that log line were false. `NotifyAndExtend` now notifies, then moves `ExpiresAt` forward by `ExtensionDays` from the moment of extension and leaves the campaign **InProgress**, and the log records the new deadline. If no `IAccessReviewNotifier` is registered, or if delivery throws, the campaign is left exactly as it was and the failure is logged as an error on every sweep until you fix it. **Action:** if you use `NotifyAndExtend`, register an `IAccessReviewNotifier`; if you relied on that policy expiring campaigns, use `DoNothing`, which does exactly that and always has.

- **Key escrow shipped with no way to create its tables. If you enabled key escrow before this version, the tables were never created — check whether any escrow actually persisted before relying on it for recovery.** The SQL Server escrow service writes to `KeyEscrow`, `RecoveryTokens` and `KeyEscrowWrap`, and nothing in any published package could create them: no script, no schema authored in code, no auto-create path, and nothing in the README to copy. The feature was registered and wired, so registration succeeded and the failure arrived later, at the first escrow write, as `Invalid object name`.

- **A FIPS-enabled Windows host was reported as not FIPS compliant, always. If you recorded that result in a compliance artefact, it was a false negative.** The detector read `CryptoConfig.AllowOnlyFipsAlgorithms` to decide whether a Windows host was in FIPS mode, but on .NET Core and later that property is hardcoded to `false` and is never populated from the host policy — so the answer was `false` on every Windows host, including one genuinely running under FIPS policy. Detection now reads the `FipsAlgorithmPolicy` value under `HKLM\SYSTEM\CurrentControlSet\Control\Lsa`.

#### Claim check, buffers and dispatch internals

- **The Azure Blob claim-check provider returned a reference with an empty `BlobName`, and threw the wrong exception for a missing payload.** The blob name was computed, used, and then dropped, so a reference you persisted could not be used to locate the payload out of band. A missing claim surfaced as `InvalidOperationException` while the in-memory, S3 and Google Cloud Storage providers all throw `KeyNotFoundException` — which is also what our own documentation hands you as the `catch`. **If you followed that example, your handler never fired and you got an unhandled exception on exactly the recovery path you wrote it for.**

- **`DeleteAsync` on the S3 claim-check store and the DynamoDB change-data-capture checkpoint delete both reported success whether or not anything was there.** Each contract defines the return value as an observation — "true if it was deleted, false if it did not exist" — and each implementation returned a constant, so the value carried no information. Both services make their delete deliberately idempotent and silent about what they removed, which is exactly why the answer has to be requested: the checkpoint delete now asks DynamoDB for the prior item, and the claim-check delete checks for the object first. **If you built cleanup reconciliation or a "did I actually free that?" audit on either return value, it was previously always affirmative.** The Firestore checkpoint delete stopped claiming success for the same reason.

- **Pooled buffers could be returned to the wrong pool, or returned twice.** Three distinct defects in buffer ownership: a buffer constructed with a caller-supplied pool rented from that pool but returned to a different one, and two types guarded disposal with a check-then-act flag that could not prevent a double return under concurrent disposal. Ownership is now single and disposal is atomic. A double return corrupts a pool for every later renter, so the symptom appears far from the cause.

- **Building a service provider on one thread while another froze the handler cache could throw `NullReferenceException`.** `HandlerInvokerRegistry` tested a `_isFrozen` flag and then dereferenced `_warmupCache`, which `FreezeCache` sets to `null` immediately after raising that flag, so a reader that observed the flag as `false` and lost the race dereferenced a field that had just been cleared — and the null-forgiving operators on those four sites suppressed the warning that would have shown it. The registry now reads each field once and tests the frozen cache directly: it is published before the flag is raised and before the warmup cache is cleared, so a reader that sees it has a complete cache and one that does not still has the warmup cache. Surfaced during handler pre-warm inside `AddDispatchHandlers`, so it was reachable from ordinary registration.

- **Dispatch under Native AOT could build a result reflectively, which succeeded or failed depending on the result type.** The plain dispatch path — no routing, validation or authorization result, which is the common case — resolved its result factory through `MakeGenericType` and a compiled expression tree *before* the AOT-safe registry was consulted, so the registry was unreachable on the hot path. A reference-type result often survived through shared generics while a value-type result that had not been statically instantiated did not, which made it a per-type coin flip, harder to diagnose than an outright failure.

- **Health-check serialization no longer mutates the shared serializer options.** It added converters to the process-wide instance, which leaked them into every other consumer of those options and threw once that instance had been used, since `JsonSerializerOptions` becomes read-only on first use.

- **`TransportSecurityException` reported `Unspecified` as the reason for every failure and never said which transport raised it.** Both `FailureReason` and `TransportName` existed on the exception and were set at no throw site in the framework, so a consumer branching on the reason took the fallback branch every time, and a host wiring more than one transport could not tell which one had refused. Every throw site now populates both: the TLS refusals raised by the transport connection base, by Kafka and by RabbitMQ report `TlsNotEnabled` and name their transport.

### Removed

- **BREAKING — the generated handler-registration and typed-dispatch extension classes are now `internal`.** `GeneratedHandlerRegistrationExtensions` and `TypedDispatchExtensions_<YourAssembly>` are generated into YOUR assembly, for your own call sites. As `public` they placed members in your assembly's public API surface that you did not author and could not remove, and which showed up in your own API baselines. Every documented use, and our AOT sample, calls them from the same assembly, so this is invisible unless you were calling a generated class from a DIFFERENT assembly -- **if you were, that call no longer compiles**; call it from the assembly the generator ran in. This also stops our own trimming annotations reaching your build: the middleware fast-path registry no longer emits a direct call to middleware whose `InvokeAsync` declares `[RequiresUnreferencedCode]` or `[RequiresDynamicCode]`, so `IL2026`/`IL3050` are no longer reported at a generated call site inside your project, where nothing you could change would resolve them. Those types fall back to interface dispatch, which is what happened before the registry existed. The annotation still surfaces where it is actionable, at your own registration.

- **BREAKING — `Excalibur.Dispatch.SourceGenerators` is no longer published; reference `Excalibur.Dispatch`, which carries the generator.** The package had no configuration in which it worked. Referenced on its own it failed to compile, because the code it generates names `Excalibur.Dispatch` types while the package declared no dependency on them. Referenced *alongside* `Excalibur.Dispatch` — which bundles the same analyzer, as it always has — the generator ran twice in one compilation and produced duplicate definitions of six generated types, so the build failed with `CS0101`. It also packed a Roslyn-referencing assembly into `lib/`, putting it on your compile references, and shipped build targets that re-added its analyzer on top of the one NuGet wires automatically. **If you reference it, remove the reference; if you reference both, removing this one is the whole fix.** The interceptor-namespace opt-in it carried moves into `Excalibur.Dispatch`'s own build props, so nothing it offered is lost.

- **BREAKING — the persistence provider factory and its configuration surface are removed; resolve a provider from keyed dependency injection instead.** `IPersistenceProviderFactory`, `PersistenceProviderFactory`, `IConfigurableProvider`, `PersistenceProviderType`, `PersistenceProviderOptions`, `IPersistenceConfiguration`, `PersistenceConfiguration`, the `AddPersistence(...)` overloads taking a configuration callback or an `IConfiguration`, `IPersistenceHealthCheck`, `PersistenceHealthStatus` and `DetailedHealthCheckResult` are gone. `IConfigurableProvider.Configure(PersistenceProviderOptions)` stood beside the live entry point all eleven providers implement, `IPersistenceProvider.InitializeAsync`, and **no provider ever implemented it** — so every one of the sixteen required, range-validated settings on `PersistenceProviderOptions` was bound from configuration, validated, logged, and then read by nothing that configures a provider. The factory mapped a configured provider name onto the keyed-DI key its package registers under, and that mapping was wrong for five of the eleven providers: MySQL and OpenSearch resolved only if you named them exactly `"mysql"` and `"opensearch"`, and Cosmos DB, DynamoDB and Firestore registered no keyed entry at all. **Replace `IPersistenceProviderFactory.GetProvider(name)` with `GetRequiredKeyedService<IPersistenceProvider>(key)`, or `[FromKeyedServices(key)]` on a constructor parameter.** The non-keyed `IPersistenceProvider` still resolves and still forwards to `"default"`, so a single-provider host needs no change at all; this was already the only path that worked for every provider, and the one our own samples used. `IPersistenceProviderHealth.GetConnectionPoolStatsAsync` goes with it, because it could not report what its name promised: six of the eleven providers have no connection pool to describe and returned `null` or provider identity, MongoDB returned literal zeros with a comment saying the driver does not expose the figure, Redis multiplexes rather than pools and returned socket timeouts and endpoint names, and the three SQL providers queried `pg_stat_activity`, `sys.dm_exec_connections` and `performance_schema.global_status` — which count **every client of that server, from every process**, not the pool belonging to your application. Three different names for one concept had appeared across the family, and no conformance arm covered the member at all.

- **BREAKING — `ITenantResolver` is removed, and it never resolved a tenant.** `DefaultTenantResolver` and the `TenantContextHolder.TenantIdItemKey` constant go with it. The default implementation read the tenant from a message-context item (`"excalibur.dispatch.tenant-id"`) that nothing in the framework ever wrote, so it returned `TenantContextOptions.DefaultTenantId` for every message — including messages belonging to someone else — and a resolver you registered yourself was never called at all, because no framework code path resolved the interface. **If you registered one, any tenant scoping you believed it was doing was not happening — check the code that depended on it.** Use the ambient scope instead, which is the path the framework itself uses: open a `TenantContextHolder.BeginScope(tenantId)` for the duration of the operation and everything inside it — handlers, stores, decorators — reads the tenant through `ITenantContext`. ASP.NET Core hosts get this from `UseTenantIdMiddleware()`; for a dispatched message the tenant is on the message's identity feature, so `TenantContextHolder.BeginScope(context.GetTenantId())` around your pipeline is the direct replacement. One caution when you wire that up: the tenant is derived from a transport header (`X-Tenant-ID` by default), and the ambient scope selects the partition every tenant-aware store reads, so authorise the tenant before scoping to it rather than trusting an inbound header. See [Multi-Tenancy](https://docs.excalibur-dispatch.dev/docs/multi-tenancy).

- **BREAKING — `IVersionedProjectionStore<T>` and `VersionedProjection<T>` are removed.** The interface offered optimistic concurrency on the projection read path — `GetVersionedAsync` returning a projection with its version, and `UpsertVersionedAsync` rejecting a stale one — and told you to detect support with `if (store is IVersionedProjectionStore<T> versioned)`. **No projection store implemented it**, so that test never matched on any store this framework can hand you, and neither method was reachable.

- **BREAKING — `Excalibur.Dispatch.Transport.GooglePubSub`: the streaming-pull subsystem is removed.** `AddGooglePubSubStreamingPull`, `AddStreamingPullHealthCheck`, `StreamingPullOptions` and the related public option and event-argument types are gone.

- **BREAKING — `Excalibur.Hosting.Serverless` is no longer published.** The package declared no public types at all — its shipped API surface was empty — while its README described it as *"core abstractions and interfaces for serverless hosting integration."* Nothing could be written against it, because there was nothing in it to write against.

- **BREAKING — `Excalibur.Data.Postgres`'s audit store and `AddPostgresDataAuditStore` are removed.** Use `Excalibur.AuditLogging.Postgres` and `AddPostgresAuditStore` instead.

- **BREAKING — `ISubjectKeyManager.DestroyKeyAsync` is removed.** Erasure is owned by the erasure service. The member was a second, unguarded route to key destruction: it destroyed a subject's key directly, without the legal-hold check that `IErasureService`/`IErasureExecutor` perform before any key is destroyed, so a caller could erase a data subject whose records were under an active legal hold. It could not be reached from the erasure path either, because an erasure request retains only the pseudonymized subject identifier, never the raw one this member required.

- **BREAKING — the selective inbox configuration API is removed:** `IInboxConfigurationBuilder`, `IInboxConfigurationProvider`, `IInboxHandlerConfiguration` and `InboxHandlerSettings`. The types were public but unreachable — nothing ever accepted an `IInboxConfigurationBuilder`, there was no `ConfigureInbox()` entry point and no DI registration for the provider, so the idempotency middleware never received one and the documented "fluent configuration takes precedence over `[Idempotent]`" rule could not take effect. **What you must do: nothing.** No consumer could construct or supply these types, so no working code referenced them. Configure per-handler idempotency with `[Idempotent]`, which supports the same retention, in-memory/persistent, message-ID strategy and header-name settings and is read by the middleware on the live path.

- **BREAKING — `AddOpenSearchAuditSink` and `AddElasticsearchAuditSink` are removed, together with `OpenSearchAuditSinkOptions` and `ElasticsearchAuditSinkOptions`.** Both entry points registered an internal writer that implemented no framework contract; nothing in the framework resolved it, and because the type was internal you could not resolve it either — so calling them configured a destination that no audit event could ever reach. **Use `AddOpenSearchAuditExporter` / `AddElasticsearchAuditExporter` instead.** They register `IAuditLogExporter`, which the audit pipeline consumes, and cover the same single-event indexing over the same bulk endpoint with the same node-failover and resilience configuration. The builder options you passed to the sink carry over unchanged.

- **BREAKING — `AwsSnsTransportOptions` and `IAwsSnsTransportBuilder.MapTopic<T>(...)` are gone.** `MapTopic<T>` recorded a message-type-to-topic mapping that no part of the SNS transport ever read — SNS publishing resolves a single configured topic ARN, and per-message-type topic routing was never implemented — and the call appeared in our own published example. If you were relying on it you were already getting a single-topic transport; registering one named SNS transport per topic gives you routing that genuinely works. `AwsSnsTransportOptions` was the parallel options model the registration translated into `AwsSnsOptions`, and the builder now configures `AwsSnsOptions` directly, so `ConfigureOptions(...)` hands you an `AwsSnsOptions`, which exposes everything the removed type did apart from `MapTopic` plus the connection and delivery settings it did not. Change field names to their `AwsSnsOptions` equivalents — `Region` is now `Connection.RegionEndpoint`, `MaxErrorRetry` and `Timeout` are `Connection.MaxErrorRetry` and `Connection.Timeout` — or use the unchanged fluent methods, which handle the reshaping for you.

- **BREAKING — the Azure Service Bus batching and entity-prefix options are gone, along with the parallel `AzureServiceBusTransportOptions` model.** `ConfigureSender(...)` accepted `EnableBatching(...)`, `MaxBatchSizeBytes(...)`, `MaxBatchCount(...)`, `BatchWindow(...)` and `WithConfig(key, value)`, and the transport builder accepted `WithEntityPrefix(...)`. All six were stored and never read: the sender has no accumulate-and-flush path to configure, and no prefix was ever applied to an entity name. `EnableBatching` appeared in our own published example, so following it produced a call that did nothing. **If you were setting them you were already getting unbatched sends and unprefixed names**, so the behaviour you get today is unchanged; only the compile-time promise is. Batch by sending your own `ServiceBusMessageBatch`, and map full entity names with `MapEntity<T>(...)`, which does work.

- **BREAKING — `ElasticsearchOutboxOptions.SentMessageRetentionDays` is removed.** Setting it did nothing: the value was range-checked by the options validator and copied through registration, and no code path ever read it, so a consumer who set it got a validated, silently ignored number and an index that grew without bound — while its XML documentation described it as a working TTL, which made the promise convincing from every angle except the one that matters. **If you set this property, delete the assignment** — your build will otherwise fail, and it is the only change you need, because nothing you had configured was in effect. To actually expire sent entries on Elasticsearch, call the store's cleanup operation from your own host with the cutoff you want; the framework schedules nothing for you. This is a binary-breaking removal, taken deliberately while the API is unfrozen.

- **BREAKING — `ClaimCheckStorageOptions.EnableEncryption` is removed.** The flag was never read by any claim check store, so setting it encrypted nothing while reading as a control over payloads at rest. It also could not be made to work where it lived: encryption needs key material, and the claim check package depends on nothing that supplies any. **Delete the assignment** — it is a compile error now rather than a silent no-op — and encrypt where the key lives. Server-side encryption on the bucket or container is on by default for Azure Blob Storage, Amazon S3 and Google Cloud Storage; for client-side encryption, hand the provider a storage client you configured with a key-encryption key.

- **BREAKING — `AuthorizationEffect.Indeterminate` is removed; the effect is now `Permit` or `Deny`.** Nothing in the framework ever produced it, so no evaluator returned it and no `switch` arm on it ever ran. Its contract was already fail-closed — callers were required to treat it as a denial — but its name invites the opposite reading, which is the wrong way to be wrong about an authorization result. The evaluator contract is unchanged in substance: on an error, a timeout or an ambiguous result an implementation returns `Deny`, never a silent permit. If you wrote an evaluator that returned `Indeterminate`, return `Deny`; if you `switch` on the effect, delete the arm — it was unreachable. `Deny` remains the zero value, so a default-initialized effect still fails closed.

- **BREAKING — `IAccessReviewNotifier` loses two members that nothing ever called, and no longer has a default implementation.** `NotifyCampaignCreatedAsync` and `NotifyDecisionRequiredAsync` were part of the interface you implement, and no code path in the framework invoked either one — implementing them was writing a handler for a notification that would never arrive. `NotifyCampaignExtendedAsync`, the one the expiry service actually calls, is unchanged. The no-op default registration is also gone, because a notifier that silently succeeds cannot be told apart from one that delivered, which is what allowed the audit-trail defect above. **Action:** delete the two members from your implementation. If you resolve `IAccessReviewNotifier` from the container without registering one, you now get `null` rather than a no-op instance — register your own, which is the only configuration that ever actually notified anyone.

- **BREAKING — `LazyReEncryptionMiddleware` and `LazyReEncryptionOptions` are removed.** Neither type was registered by any composition method, so there was no supported way to activate the middleware and no configuration that turned it on. **What you must do: nothing**, unless you constructed and registered the middleware yourself. If you did, keep a copy of the type in your own code — its dependencies, `IEncryptionMigrationService` and `IEncryptionProvider`, remain public. Encryption-version migration itself is unaffected and continues to be available through the compliance migration service.

- **BREAKING — `Excalibur.Outbox`: the `OutboxOptions` and `InboxOptions` preset factories and their fluent builder interfaces are no longer public.** `OutboxOptions.Balanced()`, `.HighThroughput()`, `.HighReliability()`, `.Custom()`, the matching four on `InboxOptions`, and the interfaces they returned (`IOutboxOptionsBuilder`, `IOutboxOptionsCoreBuilder`, `IOutboxOptionsReliabilityBuilder`, `IInboxOptionsBuilder`, `IInboxOptionsCoreBuilder`, `IInboxOptionsAdvancedBuilder`) are now internal.

- **BREAKING — the SQL Server and Oracle saga idempotency requests and `SagaIdempotency.sql` are removed.** They were unreachable: `internal sealed`, no references, no registration entry point, and their provider was deleted in an earlier release. The shipped script created a table nothing wrote to, described in its own header as configurable through an options type that no longer exists — so a consumer who ran it got a permanently empty table and a reasonable belief that saga idempotency was durably backed. It was not. Message de-duplication is unchanged and continues to run through saga state, which is tenant-filtered on load. If you provisioned that table, you can drop it.

- **BREAKING — forty public interfaces that no consumer could reach have been deleted.** Eighteen were public and documented and could neither be handed to the framework nor obtained from it: nothing accepted one as a parameter, returned one, constrained a generic on one, or resolved one at runtime, so implementing any of them changed nothing. A further twenty-two had exactly one occurrence in the entire source tree — their own declaration. Three of those were worse than unused: the documentation instructed you to implement `IAuditSink` to persist audit events and `ITokenValidator` to validate tokens, but nothing in the framework ever resolved either, so an implementation was never called; and the documented `IMessageMiddleware<TMessage>` did not exist in any form. That guidance has been corrected rather than deleted. Three persistence options interfaces go with them — `IPersistenceResilienceOptions`, `IPersistencePoolingOptions` and `IPersistenceObservabilityOptions` existed only to be implemented, and `InMemoryProviderOptions`, `PostgresPersistenceOptions` and `SqlServerPersistenceOptions` no longer declare them. If you configure a provider through its `Add…` method and never cast the options object to one of these three, nothing changes for you: every value they exposed is still settable on the options object or its sub-options group.

- **BREAKING — more than forty public options types the framework never read have been removed.** Every public property on each was settable and unreadable — no shipped code path read a value from any of them, so configuring one changed nothing. They comprise `LoggingOptions`, `MessageRoutingOptions`, `TunedArrayPoolOptions`, `CryptoShreddingOptions` and `EventSourcedSagaOptions`; twelve more of the same shape; and twenty-three further types together with two properties on `CredentialRotationOptions`. Also removed: the five in-memory provider settings `MaxRetryAttempts`, `RetryDelayMilliseconds`, `EnableConnectionPooling`, `MaxPoolSize` and `MinPoolSize`, since the in-memory provider neither pools connections nor retries — it holds objects in a dictionary and uses a no-op retry policy; `DispatchOptions.CrossCutting.Observability`, `.Resilience` and `.Caching` with the `ObservabilityOptions`, `ResilienceOptions` and `CachingOptions` types under `Excalibur.Dispatch.Options.Configuration`, two of which were name-twins of live types in other packages, so binding `Dispatch:Observability:EnableTracing` looked correct and did nothing while an identically-named working option existed elsewhere (configure tracing and metrics through `Excalibur.Dispatch.Observability`, and retries, circuit breakers and timeouts through `Excalibur.Dispatch.Resilience.Polly`; `CrossCutting.Performance` is unaffected); `SecurityOptions.EnableSecurityHeaders` and `CustomHeaders`, which described adding headers to HTTP responses that this package has no response pipeline to add them to, so no header was ever emitted; `ClaimCheckStorageOptions.UseHierarchicalStorage`, `.ColdStorageThreshold` and `.ChunkSize`, since no claim check provider implemented hot/cold tiering or chunked transfer; and `CredentialRotationOptions.MaintenanceWindowOnly` and `.MaxRetries` — `MaintenanceWindowOnly` defaulted to `true`, which made it the more misleading of the two, because leaving it alone looked like choosing the cautious setting while credential rotation actually fired whenever the rotation interval elapsed, at any hour, and there is no maintenance-window concept in the package for it to have honoured. `Enabled`, `RotationInterval` and `WarningThreshold` are unchanged and are read as documented. **If one of these appears in your configuration today, delete it** — removing it changes no behaviour, because nothing observed it in the first place.

- **BREAKING — four transport configuration surfaces with no behaviour behind them are removed.** Each shipped an options type, a validator, a registration method and a worked example telling you how to enable something that did not exist; nothing outside each validator ever read the options. Two duplicated machinery that already works — SQS retry is genuinely wired through the AWS SDK's own retry count, and circuit breaking lives in the resilience package and the dispatch middleware — so they were not missing features but second, inert controls sitting beside working ones, which is worse than a plain duplicate because you cannot tell which is which. The Pub/Sub filter described applying a filter when creating subscriptions, and that package has a deliberate policy of never creating subscriptions. **Delete these calls; the working equivalents are named above.** What made this class dangerous is that the plumbing was correct: registration bound, validation ran, and a bad threshold was rejected — everything except the effect.

- **BREAKING — consistency alerting on the Elasticsearch projection tracker is removed.** `IEventualConsistencyTrackerAdmin.ConfigureConsistencyAlertsAsync` accepted an alert configuration, stored it in a field, and never looked at it again — no threshold was ever compared, no alert was ever raised. `ConsistencyAlertOptions`, `AlertSeverityThreshold` and `ProjectionAlertSeverity` are removed with it. If you called it, delete the call: it configured nothing. Lag data is still available through `GetConsistencyMetricsAsync`, so alerting on it remains something you drive from your own monitoring.

- **BREAKING — four exception types nothing raised are removed.** `CosmosDbStalePositionException`, `DynamoDbStalePositionException`, `PostgresStalePositionException` and `TenantScopeNotSupportedException` were public but never thrown, so no `catch` naming one could ever match. SQL Server (`SqlServerCdcStalePositionException`) and Firestore (`FirestoreStalePositionException`) do raise a stale change-data-capture exception and both derive from `CdcStalePositionException`, so catching that base type covers them; the Cosmos DB, DynamoDB and Postgres change-data-capture paths do not report a stale checkpoint as an exception at all, which is why their subclasses had no throw site. The tenancy exception described a refusal that no longer happens.

- **BREAKING — `TransportSecurityFailureReason.CertificateValidationFailed` and `.ConnectionDowngraded` are removed.** No transport could produce either one. The framework performs no certificate validation of its own — that is the platform's TLS stack, which reports its failures through its own exception types — and it does not detect a mid-connection downgrade, because TLS is verified once when the connection is established. A `catch` filter written against either value therefore never matched, and never could. The remaining values keep their numbers: `Unspecified` is `0` and `TlsNotEnabled` is `1`, with `2` through `5` left permanently unused, so a reason already written to a log or a database still means what it meant.

- **BREAKING — `Excalibur.Data.OpenSearch`'s client-side resilience and monitoring subsystems are removed**, and index management is now registered rather than merely present. Neither subsystem was ever wired.

- **`Excalibur.Hosting.HealthChecks` no longer bundles the health-check dashboard, and with it no longer drags a database layer behind a health endpoint.** The package referenced `AspNetCore.HealthChecks.UI`, which is a dashboard *with persistence*: it depends on `Microsoft.EntityFrameworkCore.Design`, so five Entity Framework Core packages entered the published dependency closure — across two major versions, 8.0.11 and 10.0.7, in the same graph. Entity Framework Core appeared in the package's own published manifest as a **direct** dependency, and it was the single largest third-party source of trim and ahead-of-time warnings in a package that declares itself ahead-of-time compatible. That contradicted this framework's standing rule that it uses Dapper and raw ADO.NET and takes no ORM dependency anywhere.

- **`Excalibur.Dispatch.Patterns` no longer drags a benchmarking harness into your application.** The package carried a plain `BenchmarkDotNet` reference with no `PrivateAssets`, so a development-time benchmarking tool was a runtime dependency of a shipped package and every consumer of it — directly or transitively — resolved and restored BenchmarkDotNet and its own dependency tree along with it. Nothing in the package's public surface changes; if you were relying on BenchmarkDotNet arriving this way, reference it directly in the project that benchmarks.

- **`Excalibur.Compliance` no longer forces both database drivers onto every consumer.** It declared `MongoDB.Driver` and `Npgsql` as runtime dependencies because it carried the two provider store implementations, so anyone referencing it resolved both drivers — a consumer keeping compliance records in SQL Server still shipped the MongoDB driver, and did so transitively through `Excalibur.Compliance.Postgres` and `Excalibur.Compliance.SqlServer` as well. The MongoDB and Postgres compliance stores moved into their own packages.

- **Event-id constant classes are now internal.** Fifty-two classes — including `ObservabilityEventId`, `AwsObservabilityEventId`, `DatadogAuditLoggingEventId`, `SentinelAuditLoggingEventId`, `SplunkAuditLoggingEventId`, `DataProcessingEventId` and `DataMySqlEventId` — have been narrowed from public, retiring 189 public constants in that group alone and roughly a tenth of the public surface overall. These are the numeric ids this framework stamps on its own log entries; they were never part of a supported contract, they are not a stable surface, and nothing a consumer writes should depend on them. Because they are `const int`, the compiler inlines them at your compile time, so an application already built against one keeps a working binary and only recompilation is affected. **Filter logs by the numeric event ID, which is unchanged** — that is what the values were always for, and no emitted number moved.

### Security

- **An ECDSA key on a curve below the documented minimum is now refused the same way on every platform.** The provider requires P-256 or stronger and reports a weaker curve as a signing or verification failure. On macOS the key import throws `PlatformNotSupportedException`, which does not derive from `CryptographicException` and so passed through the provider's handling unwrapped: the caller received a raw platform exception instead of the documented one, and code catching the documented type did not catch it. Linux and Windows were unaffected. The key is rejected either way — this changes which exception you see, not whether the weak curve is accepted.

- **BREAKING — outbox message-type resolution is bounded by a declared allowlist, and the assembly scan is deleted.** `MessageType` is data read back out of the outbox table, so whatever resolution consults is the set an attacker who can write that table gets to choose from — and the deserializer runs a type's constructors and property setters as it materialises it, so a stored string reached executable code by naming it. Searching loaded assemblies made that set *every type in the process*, and filtering by `IDispatchMessage` narrowed it without bounding it. Resolution now consults only `OutboxDeliveryOptions.MessageTypes`, fixed by the host at composition.

- **BREAKING — Elasticsearch field-encryption integrity validation now actually verifies the authentication tag, and `ValidateIntegrityAsync` takes the field name.** The method answered the question *"has this encrypted field been tampered with?"* by decoding the stored authentication tag and checking it was well-formed Base64. It never used the tag to authenticate anything, so it returned **`true` for any syntactically valid tag — including one an attacker had substituted for the real one.**

- **BREAKING — Elasticsearch field-level encryption refuses to register without a named key provider.** The provider setting silently defaulted to the in-memory development provider, because the enum's zero value is `Local` and an absent configuration key is indistinguishable from a deliberate choice — so a host with field-level encryption enabled encrypted under keys held in a dictionary, and after the next restart that data was unreadable, with no error at the point of loss. A third path was worse: `Hsm` was a defined member with no handling, so explicitly asking for hardware-backed keys was silently downgraded to the same dictionary. **Name the provider explicitly**; registration now throws and names both the configuration key and the deliberate development-mode escape hatch.

- **BREAKING — the security stack composes only the components you name, and message signing is opt-in.** Every `Enable` flag on `SecurityOptions` — `Encryption.EnableEncryption`, `RateLimiting.EnableRateLimiting`, `Authentication.EnableAuthentication` and `Signing.EnableSigning` — now defaults to `false`, and `AddDispatchSecurityMiddleware(IConfiguration)` composes each component only when its `Security:*:Enabled` key is `true`, as it already did for signing, rate limiting and authentication. Signing previously defaulted on, so a host that configured only encryption or rate limiting was given signing as well — and with it a required `IKeyProvider` it had never registered. The framework registers no key provider and never mints signing keys on your behalf: a key nobody chose produces signatures no other instance can verify, and an unverifiable signature is rejected as an authorization failure. So the consequence was not that signing quietly did nothing — resolving `IDispatcher` threw, and **the entire middleware pipeline was lost at host startup**, encryption and rate limiting included.

- **BREAKING — four security switches that enforced nothing are removed.** `SecurityOptions.EnableEncryption`, `EnableSigning`, `EnableRateLimiting` and `EnableValidation` were read by nothing. You could set a security switch, get no error, and get no enforcement — the worst shape a security surface can have, because it reads as protection. They were cut rather than wired, for different reasons per switch: `EnableValidation` and `EnableRateLimiting` each duplicate a live switch that is genuinely read, and `EnableRateLimiting` *contradicts* its live twin by defaulting to `false` where the live one defaults to `true`, so wiring the two together would have silently disabled throttling for every existing consumer; `EnableEncryption` and `EnableSigning` have no mechanism behind them anywhere in the dispatcher, and the only encryption in reach is transport-level and carries its own options. **If you set any of these, you were not getting the behaviour they name — configure the live equivalents instead.**

- **BREAKING — five members of `TransportSecurityOptions` are removed, and none of them influenced your transport's security.** `ValidateServerCertificate`, `MinimumTlsVersion`, `ClientCertificatePath`, `ClientCertificateKeyPath` and `ClientCertificatePassword` are gone, together with the `TlsVersion` enum that existed only to type `MinimumTlsVersion`. No code in the framework read any of them: no certificate was ever loaded from those paths, no password was ever used to open one, and no connection was ever refused for negotiating a TLS version below the configured floor. **`ValidateServerCertificate` defaulted to `true` and `MinimumTlsVersion` to `Tls12`, so both read as protection already in force — which is why they are called out here rather than deleted quietly.** TLS to your broker is unaffected and continues to work exactly as it did: it is established by your endpoint scheme and the platform's own defaults, which these settings never fed into, and `RequireTls` is unchanged and still enforced at connection time. **The consequence worth checking is mutual TLS — if you set `ClientCertificatePath`, you were not presenting a client certificate.** A broker that requires one was either refusing the connection or you were authenticating by another means. Configure client certificates on the transport's own client instead: the Kafka producer configuration's `SslCertificateLocation`, `SslKeyLocation` and `SslKeyPassword`, or the RabbitMQ connection factory's `SslOption`. `TransportSecurityFailureReason.TlsVersionTooLow` and `.ClientCertificateFailed` go with them, having named failures only the deleted TLS-version floor and client-certificate paths could ever have reported; the remaining members keep their existing numeric values, so nothing you have stored or logged changes meaning.

- **BREAKING — the stubbed Elasticsearch threat detectors, the security monitor's start/stop lifecycle, and eight security configuration types are removed.** `IElasticsearchSecurityAnalysis.AnalyzeDataAccessEventAsync` and `PerformThreatDetectionAsync`, with `ThreatDetectionRequest` and `ThreatDetectionResult`, **answered "no threat" to every call**: the unauthorized-access and data-exfiltration checks returned `false` unconditionally, and the brute-force, anomaly and data-threat detectors did nothing at all, so it returned an empty result for every time range. The unconditional-false location-anomaly check inside `AnalyzeAuthenticationEventAsync` is gone for the same reason. If you called either removed method and acted on its result, you were acting on a constant. `IElasticsearchSecurityMonitoring`, `StartMonitoringAsync`, `StopMonitoringAsync`, `IsMonitoring`, `GetMonitoringStatusAsync`, `SecurityMonitoringStatus` and `SecurityMonitoringStatistics` go with them: `StartMonitoringAsync` set a flag and started a timer whose only work was that threat detection — so it started nothing, while `IsMonitoring` reported `true` and `GetMonitoringStatusAsync` returned event, alert and threat counts that were hard-coded zeros rather than measurements. Eight configuration types were bound from `Elasticsearch:Security`, passed validation, and were then read by no code path in the package — `AuthenticationProtectionOptions`, `CertificateAuthenticationOptions`, `SecurityAlertingOptions`, `ThreatIntelligenceOptions`, `FirewallOptions`/`FirewallProvider`/`FirewallAction` and the Elasticsearch `TransportSecurityOptions`, with their parent properties — along with `NetworkSecurityOptions.RequirePrivateNetwork` and `.AllowedNetworkInterfaces`, `SecurityMonitoringOptions.DetectAnomalies`, `.MonitorAuthenticationAttacks` and `.DetectDataExfiltration`, `AuthenticationResult.AccountLocked`/`.CredentialsExpired`/`.MfaRequired`, `SecurityAlertRequest.AutoDistribute` and `SecurityAlertResult.DistributionStatus`. **Several defaulted to `true` — `AuthenticationProtectionOptions.Enabled`, `ValidateCertificateChain`, `CheckCertificateRevocation`, `EnforceEncryption`, `RequirePerfectForwardSecrecy`, `ValidateHostnames`, `DetectAnomalies`, `MonitorAuthenticationAttacks` and `DetectDataExfiltration` — so they read as protection already in force, which is why they are named here rather than deleted quietly.** `SecurityIncidentSeverity` and `SecurityIncidentStatus` were vocabulary for a feature the package does not have — no method took one, no property held one, no incident type existed for them to describe — and are removed too, as are a security policy engine and a security event aggregator that were declared with no members at all and registered as singletons by the security registration, so a container composing a security posture held two objects that enforced and aggregated nothing. **What survives is real and unchanged: `AnalyzeAuthenticationEventAsync` still counts a user's recent failed logins, compares them against `SecurityMonitoringOptions.FailedLoginThreshold`, and raises `ThreatDetected`**; alert generation, severity ranking and storage in Elasticsearch (gated on `StoreAlertsInElasticsearch`) all still work, the registered background service continues to drain and process pending security alerts, and `IElasticsearchSecurityMonitor.Configuration` survives on the composite interface. `ElasticsearchAuthenticationType.Saml` is removed as well: the provider had no arm for it in any of its authentication, validation, refresh or rotation paths and could not select it from configuration, so choosing it produced no credential and then failed as a missing credential rather than as an unsupported method — Elasticsearch SAML sign-on requires an assertion obtained from an identity provider through a browser, which a data-access provider cannot obtain on its own. Authenticate with an API key, a service account or OAuth 2.0, or exchange the SAML assertion yourself and supply the resulting token.

- **The security guide's SOC 2 monitoring and incident-response sections are removed, because the framework does not implement those controls.** `docs/advanced/security.md` documented `AddSecurityMonitoring` taking a configuration lambda with `EnableAnomalyDetection`, `RateLimitThreshold`, `UnusualAccessPatternDetection` and `AddAlertSink<T>()`, and an `AddIncidentResponse` lambda with `AutoEscalationThreshold`, `ResponseTimeTarget`, `AddNotificationChannel<T>()` and an `IIncidentService` resolved from the container. **None of those members exist** — `AddSecurityMonitoring` has no lambda overload at all — so neither example could ever have compiled. Accompanying tables promised that failed logins would "lock account", that data exfiltration would be "blocked", and that unusual access would raise an "MFA challenge"; **the framework performs none of those actions.** What is real is narrower, and worth stating exactly rather than not at all: given authentication and data-access events your own application supplies, the monitor compares a failed-login count against a configured threshold and raises a threat-detected event. **Detecting a threshold breach is not enforcing anything** — responding to the event is your SIEM's or your application's job, and always was. A summary row claiming SOC 2 CC7.2–7.5 coverage has been removed for the same reason.

- **Elasticsearch and OpenSearch request logging redacts body values against an allow list, and can no longer be switched off.** Previously, when body logging was enabled, values were masked by matching four field names — `password`, `apiKey`, `token` and `authorization` — and everything else was written to your log in the clear, so a body carrying `ssn`, `clientSecret`, `privateKey`, `sessionId`, a card number, or any other field nobody had thought to add to that list was recorded verbatim. A `SanitizeSensitiveData` setting also disabled masking altogether.

- **Rotating an AWS KMS key made everything encrypted under the previous key undecryptable.** Rotation disabled the superseded key, under a comment saying it was kept "for decryption", but AWS documents a disabled key as unusable for **every** cryptographic operation, decryption included — so each rotation silently cut off access to all existing ciphertext until an operator manually re-enabled that key. **If you rotate on a schedule, as key-management guidance recommends, you lost the ability to read anything encrypted before the rotation.** The superseded key now stays enabled and is marked instead, so it still decrypts and no longer receives new encryptions, which is what decrypt-only means.

- **Four further AWS KMS defects, and one on HashiCorp Vault.** KMS keys reported version 1 forever and prior versions were unreachable, so rotation was invisible to any audit, `GetKeyVersionAsync` could not return an earlier version, and a version-pinned decrypt had nothing to pin to; each version now carries its own durable alias and records its version on the key itself, so version history survives a restart and is visible to every instance rather than living in one process's memory. `GetActiveKeyAsync` used the purpose as a key identifier, looking for a key literally *named* `encryption` and returning null for any real deployment — silently, because null also means "no active key exists" — and worse, a query with no purpose **provisioned a new customer master key**, a durable, billable, security-relevant side effect from a getter; it now queries by the recorded purpose and returns null when there is nothing to return, so if you relied on it creating a key, call `RotateKeyAsync` explicitly. Key listing filtered purpose by substring of the key *id*, so `payments-encryption` matched a query for `encryption` whatever its purpose was, and a key whose purpose was `encryption` did not match unless its id contained the word; filtering now uses the recorded purpose, so key inventory and compliance reporting are correct in both directions. A routinely rotated key was indistinguishable from a quarantined one, because rotation disabled the key and "disabled" was reported as suspended, so an operator auditing for compromised keys saw every rotation; suspension now means only what an operator did deliberately, and it covers every version of the key rather than just the newest. A key scheduled for destruction disappeared from view, so destruction could not be attested during the window in which it remains recoverable; it now stays observable until the window elapses. On **HashiCorp Vault**, version status was computed from the key and ignored the version being asked about, so decrypt-only was unreachable — and rotation never set the encryption floor, meaning the old version genuinely *was* still able to encrypt. Rotation now installs that floor natively and status is read back per version, so what is reported and what is enforced agree.

- **An explicit key-provider registration always wins.** `AddAzureKeyVaultKeyProvider()` and `AddAwsSecretsManagerKeyProvider()` register their `IKeyProvider` with `AddSingleton` rather than `TryAddSingleton`. Naming a provider is a deployment decision, and `TryAdd` made it conditional on composition order — a provider registered earlier by other means silently kept the seat, and which key material signed your messages depended on the order your registration calls happened to run in. A named selection now takes precedence regardless of order; to supply a different provider instead, register it after the call.

- **Distributed job payloads failed for every type except the one they were typed for.** The SQL Server job coordinator serialized a payload through an overload that validates the runtime type against the type information it was given, and that information described `JsonElement`, so any payload that was not already a `JsonElement` threw on distribution.

## [10.0.0-alpha.8] - 2026-08-13

The pre-release currently on nuget.org. This section was a run of repeated per-kind blocks appended
over time; it is now one block per kind. No entry describing observable behaviour was dropped —
what went is build and tooling churn a consumer never sees.

### Added

- **The Marten outbox now claims messages before dispatching them.** `GetUnsentMessagesAsync` was a
  plain query with no claim, so two dispatchers polling together both sent every message: duplicate
  delivery for as long as more than one instance ran, with nothing reporting it. Claims are taken
  atomically and held for `MartenOutboxStoreOptions.ClaimTimeout` (default 5 minutes), after which a
  crashed dispatcher's messages become available again; they are released as soon as a message is sent
  or returned for retry. Claims live in a table this store creates (`ClaimsSchemaName` /
  `ClaimsTableName`, default `public.excalibur_outbox_claims`) rather than in your Marten documents, so
  your serializer configuration cannot affect them. **Set `ClaimTimeout` above your longest expected
  send:** a shorter value lets a second dispatcher take a message the first is still working on.

- **`Excalibur.EventSourcing.SqlServer` now ships its schema.** The package persisted to an event
  store and a snapshot table it gave you no way to create — its Oracle and PostgreSQL siblings ship
  schema scripts and this one did not, so adopting it meant reconstructing the schema by reading the
  store's queries. Both scripts are now in the package under `scripts/`.

- **The audit conformance kit now has an arm for unscoped queries.** A query that omits a tenant
  returned every tenant's audit events, and nothing in the kit tested for it. The new arm fails on
  that behaviour and runs against real Postgres and SQL Server containers, not only the in-memory
  store — implementers who passed the previous kit should re-run it.

- **Tenant-scoped store registration (`AddTenantScopedStore`).** `services.AddTenantScopedStore<TContract, TStore>(Func<IServiceProvider, ITenantContext, TStore>)` registers a persistence store together with the tenant-scoping capability it advertises. The factory is handed the resolved `ITenantContext` and emits the capability marker in the same act — the marker is now **structurally inseparable** from the tenant-context dependency: a store built without the tenant context cannot be constructed and cannot advertise the capability, so a multi-tenant store can never advertise tenant isolation it did not actually receive. Applied across all relational Outbox / Inbox / Saga / event-store providers.
- **Single-active CDC with leadership fencing (`Excalibur.Cdc`).** When an `ILeaderElection` provider is registered, the change-data-capture pipeline runs **single-active** across instances — only the elected leader advances the change feed, and every checkpoint write is guarded by a **monotonic fencing token**. A demoted instance whose token has been superseded has its checkpoint write rejected with `CdcLeadershipSupersededException` (a terminal, non-retryable stand-down signal) instead of advancing the feed and double-processing changes. Without a leader-election provider CDC runs single-instance exactly as before — opt-in, no default behavior change. See [Change Data Capture](docs-site/docs/patterns/cdc.md).
- **Durable workflow signal inbox on SQL Server (`Excalibur.Workflows.SqlServer`).** `services.AddSqlServerWorkflowSignalInbox(o => ...)` provides a **restart-durable** backing store for workflow external signals — each `(instanceId, signalId)` is persisted with an idempotent conditional insert so a producer's post-restart redelivery is admitted exactly once, and signals drain in durable append order. `services.RequireDurableSignalInbox()` is an opt-in startup guard that **fails host start** when only the in-memory signal inbox is wired, turning silently-lost-on-restart signals into a fail-fast error rather than a runtime surprise. See [Durable Execution](docs-site/docs/event-sourcing/durable-execution.md).
- **Materialized-view delivery semantics — idempotent views can run on non-atomic stores.** A projection declares the guarantee it needs from its view store via `IMaterializedViewBuilder<TView>.DeliverySemantics` (a new `ViewDeliverySemantics` enum, defaulting to `ExactlyOnce`). `ExactlyOnce` (accumulating / non-idempotent projections, e.g. a running total) requires an `IAtomicMaterializedViewStore` that persists the view and its checkpoint atomically, and wiring one to a non-atomic store is **refused at startup**. `AtLeastOnceIdempotent` (upsert-by-view-id projections whose `Apply` is idempotent) tolerates the at-least-once replay a non-atomic store allows after a crash, so it may run on **any** view store — including Elasticsearch and OpenSearch, which have no cross-index transaction. The guarantee is an intrinsic property of the `Apply` logic, so the projection author declares it, not the deployment. See [Materialized Views → Delivery semantics](docs-site/docs/event-sourcing/materialized-views.md#delivery-semantics).
- **Durable execution / workflows (`Excalibur.Workflows`, `Excalibur.Workflows.Abstractions`).** A replayable workflow foundation whose progress survives process restarts. Register the engine with `services.AddWorkflows()`, an activity with `services.AddActivity<TActivity, TInput, TOutput>(name)`, and a workflow body with `services.AddWorkflow(name, body)`. A workflow body advances by invoking journaled activities via `IWorkflowContext.CallActivityAsync<TResult>(name, input, ct)`; on a crash the workflow resumes from its journal without re-running completed steps. Replay is exactly-once per step (deduplicated by instance id + step ordinal, short-circuiting already-completed activities), single-writer via optimistic concurrency (`WorkflowConcurrencyException`), with idempotent completion and a `WorkflowOptions.MaxReplayEvents` bound (default 10,000, validated at startup). The `IWorkflowContext` determinism surface covers journaled time (`UtcNowAsync`), identifiers (`NewGuidAsync`), durable timers (`CreateTimerAsync`), and external signals (`WaitForSignalAsync`); external signals are delivered exactly-once through `IWorkflowExecutor.SignalAsync` (deduplicated by a stable, producer-supplied `signalId`). The opt-in `Excalibur.Workflows.Analyzers` / `Excalibur.Workflows.CodeFixes` packages flag non-deterministic calls (`DateTimeOffset.UtcNow`, `Guid.NewGuid()`, `Task.Delay`, …) inside a workflow body at build time and rewrite them to the matching context member. See [Durable Execution](docs-site/docs/event-sourcing/durable-execution.md).
- **Per-subject crypto-shredding (`Excalibur.Compliance`).** `services.AddCryptoShredding()` registers per-subject field-level crypto-shredding — personal-data fields marked `[PersonalData]` on a type carrying a `[DataSubjectId]` are encrypted with a per-subject AES-256-GCM key generated from the key provider's CSPRNG, and destroying that subject's key (`ISubjectKeyManager.DestroyKeyAsync`) destroys **all** its key versions, rendering the data unrecoverable. The field cryptor is **fail-closed**: a `[DataSubjectId]` type that resolves zero `[PersonalData]` fields throws `EncryptionException` rather than silently persisting plaintext, an unsupported algorithm with a live key throws, and the reflection path is AOT/trim-safe via `[DynamicallyAccessedMembers]` rooting. Scoped to per-subject field-level crypto-shredding (store-wide erasure application is a separate capability). See [Crypto-Shredding](docs-site/docs/compliance/crypto-shredding.md).
- **First-class multi-tenancy (`Excalibur.Dispatch`).** `services.AddTenantContext(o => ...)` adds an ambient `ITenantContext` over the tenant scope the host establishes with `TenantContextHolder.BeginScope` — per request via `UseTenantIdMiddleware()`, or per message from `context.GetTenantId()`. Setting `RequireTenant = true` makes a missing tenant **fail fast** with `TenantRequiredException` on any tenant-required path — a tenant-isolation guarantee rather than a silent default. Options are validated at startup; `ITenantContext` is registered with `Replace` so the ambient context wins over the fail-closed single-tenant default regardless of composition order. On the persistence side, a single `services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.RowDiscriminator | Sharding)` call wires **first-class storage isolation** — `RowDiscriminator` wraps registered tenant-aware stores with tenant-scoped decorators, `Sharding` routes each tenant to its own shard (delegating to `EnableTenantSharding`). It is **fail-closed by construction**: an unset/invalid strategy, `RowDiscriminator` with no tenant-aware store registered, or `Sharding` without tenant routing enabled throws at composition time (and again at startup via `ValidateOnStart`) rather than leaving stores silently unscoped; the call is idempotent. Leader-election leases can be tenant-scoped and fail-closed via `ILeaderElectionFactory.CreateTenantScopedElection(...)` / `CreateTenantScopedHealthBasedElection(...)`, which throw `TenantRequiredException` when no ambient tenant is resolved. See [Multi-Tenancy](https://docs.excalibur-dispatch.dev/docs/multi-tenancy).
- **MQTT transport primitives (`Excalibur.Dispatch.Transport.Mqtt`).** `services.AddMqttTransport(name, mqtt => ...)` registers a keyed `ITransportSender`/`ITransportReceiver` over an MQTT broker with configurable QoS (`AtMostOnce`/`AtLeastOnce`/`ExactlyOnce`), optional TLS, MQTT-5 shared subscriptions (`UseSharedSubscription` → `$share/{group}/{topic}` competing consumers), and a payload-size guard (`MaxPayloadBytes`, `null` opts out). Options are validated at startup; the receiver uses manual acknowledgement with withhold-ack redelivery. Transport primitives only (not yet pipeline-integrated). See [MQTT](docs-site/docs/transports/mqtt.md).
- **IBM MQ transport primitives (`Excalibur.Dispatch.Transport.IbmMq`).** `services.AddIbmMqTransport(name, ibmmq => ...)` registers a keyed `ITransportSender`/`ITransportReceiver` over an IBM MQ queue manager with a **unit-of-work per message** (ack commits, reject rolls back for redelivery), receive-batch tuning (`Receive.MaxBatchSize` 1–256, `WaitIntervalMilliseconds`), and a payload-size guard (`MaxPayloadBytes`). Options are validated at startup. Transport primitives only. See [IBM MQ](docs-site/docs/transports/ibm-mq.md).
- **Google Cloud Spanner connection foundation (`Excalibur.Data.Spanner`).** `services.AddSpannerDataProvider(o => ...)` registers `ISpannerConnectionProvider` (`CreateConnection`, `ExecuteInRetryableTransactionAsync`) with automatic abort-retry (`MaxAbortRetries`, default 5) against Google Cloud Spanner or its emulator (`EmulatorHost`). This ships the **connection foundation only** — the event store, outbox, inbox, and saga stores are not yet available on Spanner. See [Spanner](docs-site/docs/data-providers/spanner.md).
- **Oracle Database provider (`Excalibur.EventSourcing.Oracle`, `Excalibur.Outbox.Oracle`, `Excalibur.Inbox.Oracle`, `Excalibur.Saga.Oracle`).** Excalibur's reliable-persistence subsystems now run on Oracle Database via opt-in, Dapper-based packages over `Oracle.ManagedDataAccess.Core`, behind the same store abstractions as every other provider. Register the event store and snapshots with `services.AddOracleEventStore(...)` / `AddOracleSnapshotStore(...)`, the outbox through the outbox builder with `outbox.UseOracle(...)`, the inbox with `services.AddOracleInboxStore(...)`, and saga state with `services.AddOracleSagaStore(...)` (plus `AddOracleSagaTimeoutStore(...)` for durable timeouts). Each supports a connection factory or startup-validated options; event-store batch appends are atomic (no torn stream prefix on a mid-batch failure), and schema/table names supplied via configuration are validated and quoted against SQL injection. See [Oracle Provider](docs-site/docs/data-providers/oracle.md).
- **Apache Pulsar transport primitives (`Excalibur.Dispatch.Transport.Pulsar`).** Registers the low-level Pulsar transport primitives — a keyed `ITransportSender` and `ITransportReceiver` over the DotPulsar client that send, receive, and acknowledge messages against a Pulsar broker — with `services.AddPulsarTransport(name, pulsar => pulsar.ServiceUrl(...).Topic(...).SubscriptionName(...).SubscriptionType(...))`. Subscription modes map to Pulsar's native `Shared`/`Exclusive`/`Failover`/`KeyShared`, options are validated at startup, and the receiver enforces a payload-size guard (`Receive.MaxPayloadBytes`). This package intentionally ships the **transport primitives only**; high-level integration into the dispatch pipeline (an adapter that publishes and consumes typed dispatch messages end-to-end) is provided separately, and request/reply is not natively supported. See [Apache Pulsar Transport](docs-site/docs/transports/pulsar.md).
- **Aggregate handlers (Decider) and cascading (`Excalibur.EventSourcing.Handlers`).** `services.AddAggregateHandler<TAggregate, TKey, TMessage>(resolveId, decide)` registers a handler that routes a dispatched command to an event-sourced aggregate — resolve identity, load, apply the domain decision, save with optimistic concurrency — with the identity resolver and decision supplied explicitly (no reflection, AOT-safe). A missing aggregate surfaces as `ResourceNotFoundException` and a stale write as `ConcurrencyException`. A handler opts into **cascading** by returning a result that implements `ICascade`; the follow-up messages are staged to the same outbox the handler writes to, inheriting its delivery semantics (atomic with a transactional writer, otherwise at-least-once). See [Aggregate Handlers & Cascading](docs-site/docs/event-sourcing/aggregate-handlers.md).
- **Operational dashboard read-authorization policy and bounded result sizes.** `DashboardOptions.ReadActionsPolicy` gates every read endpoint behind a named authorization policy (symmetric with `MutatingActionsPolicy`; `null` keeps reads open by default). List endpoints (dead-letter entries, stuck sagas) now clamp their page size to `[1, MaxPageSize]`, falling back to `DefaultPageSize` (default `50`; `MaxPageSize` default `500`), validated at startup. See [Operations → Operational Dashboard](docs-site/docs/operations/dashboard.md#security).
- **Free OSS operational dashboard (`Excalibur.Operations.Dashboard`, `Excalibur.Operations.Dashboard.Spa`, `Excalibur.Operations.Dashboard.EventSourcing`).** A free, open-source, **read-only-by-default** operational dashboard surfaces live **outbox, dead-letter, inbox, saga, projection/CDC-lag, and leader-election** state across every configured storage provider — no paid license, no bespoke admin UI. Register with `services.AddDashboard()` and map with `app.MapDashboard()` (read API under `{RoutePrefix}/api`, embedded single-page app at `{RoutePrefix}`; `RoutePrefix` defaults to `/dashboard`). Point-in-time state comes from the existing per-subsystem admin read-models and throughput is derived from OpenTelemetry meters; a capability-discovery root endpoint (`GET {prefix}/api/`) lets the SPA render only the panels backed by a configured subsystem, and absent subsystems **fail open** (report not-configured) instead of returning 500. The SPA is served as embedded static assets (no external CDN) under a strict Content-Security-Policy, and the serving path plus source-generated JSON serialization keep the consumer path trim- and native-AOT-safe. The read API is **unauthenticated by default** — gate it by mapping the dashboard inside a parent `RequireAuthorization` route group when reads are sensitive (DLQ exception messages/correlation ids, saga tenant ids). **Mutating actions** (dead-letter replay) are **opt-in** via `DashboardOptions.EnableMutatingActions` (default `false`, so the mutating endpoint group is not mapped at all — 404, zero attack surface) and, when enabled, require an authenticated, authorized caller (`MutatingActionsPolicy`). The projection/CDC-lag panel ships in the separate `Excalibur.Operations.Dashboard.EventSourcing` add-on (`AddProjectionLagDashboard()`) so the base package has no event-sourcing dependency. See [Operations → Operational Dashboard](docs-site/docs/operations/dashboard.md).
- **Exactly-once transactional inbox on SQL Server, PostgreSQL, MongoDB, and Azure Cosmos DB.** The inbox stores can now run the duplicate check, the handler, and the processed-mark inside a **single provider-native transaction**, closing the crash window inherent in the default two-step claim protocol (which is exactly-once for concurrent redelivery but at-least-once across a process crash). On **SQL Server and PostgreSQL** the transactional path is **always on** — the handler runs inside a local `IDbTransaction` and the store reports `SupportsTransactional = true` unconditionally; a handler enlists its own commands on the same transaction via `context.GetInboxTransactionScope()?.AsSqlTransaction()`. On **MongoDB and Cosmos DB** it is opt-in per provider — `MongoDbInboxOptions.EnableTransactions` (requires a replica set) or `CosmosDbInboxOptions.SharedPartitionKey` (Cosmos `TransactionalBatch` is single-partition) — with the handler enlisting via `?.AsMongoSession()` / `?.AsCosmosBatch()`. The middleware automatically uses the transactional path when the store advertises `SupportsTransactional`, and falls back transparently to the idempotent claim path otherwise — never a false atomic advertisement. See [Inbox Pattern → Provider-Native Transactional Inbox](docs-site/docs/patterns/inbox.md#provider-native-transactional-inbox-sql-server-postgresql-mongodb--cosmos-db).
- **Sent-tracking capability on outbox stores (`IOutboxStoreCapabilities.SupportsSentTracking`).** An outbox store reports whether it retains a successfully-sent message as a countable, cleanup-eligible `OutboxStatus.Sent` row. Tracking stores keep the row (statistics count it, cleanup removes it); the relational **delete-on-sent** stores (PostgreSQL, Oracle) remove the row on mark-sent and report `false`, so statistics and cleanup behave correctly instead of assuming one uniform storage model. A store that does not implement the interface is treated as a tracking store (the default). This is a data-shaped capability in the BCL idiom (`Stream.CanSeek`), sibling to `IInboxStoreCapabilities`.
- **Completed-saga retention purge on every saga store.** `ISagaStore.PurgeCompletedBeforeAsync(threshold, ct)` now works on the document stores **Azure Cosmos DB, AWS DynamoDB, and Google Firestore**, joining the in-memory, SQL Server, PostgreSQL, and MongoDB providers for full parity — completed sagas older than a retention window can be purged on every backend, and in-flight sagas are never removed. Drive it with the automatic cleanup background service (`SagaOptions.EnableAutomaticCleanup` / `SagaRetentionPeriod` / `CleanupInterval`) or by calling `PurgeCompletedBeforeAsync` directly; it returns the exact count removed. A store that cannot purge by age throws `NotSupportedException` rather than silently returning `0`. See [Sagas → Retention & Cleanup](docs-site/docs/sagas/index.md#retention--cleanup).
- **`BackoffStrategy.DecorrelatedJitter` retry backoff.** AWS-style decorrelated jitter for the in-process retry path — each delay is sampled from `[baseDelay, previousDelay * 3]` (capped at `maxDelay`), threading the previous delay forward for smoother, less-correlated growth than full jitter. It is stateful and in-process only; durable retry paths (outbox/inbox schedulable stores) continue to use attempt-derived strategies. See [Resilience with Polly](docs-site/docs/operations/resilience-polly.md).
- **Saga automatic cleanup background service.** When `SagaOptions.EnableAutomaticCleanup` is enabled, a hosted background service periodically deletes completed/expired saga state on `SagaOptions.CleanupInterval` (default 1 hour). Registration wires the service automatically.
- **CloudEvents is now first-class across transports.** Envelope↔CloudEvent mapping runs through a single canonical emit path configured with `AddCloudEvents(...)` on the dispatch builder, with per-transport binding — Kafka uses the standard structured `ce_` header binding and AWS EventBridge maps CloudEvent extensions losslessly. The default ingress path works out of the box — schema validation is **opt-in** (`ValidateSchema` defaults to `false`, matching Microsoft's `OutputCache`/`HybridCache` never-fail-the-core stance); enabling `ValidateSchema` without a configured schema registry **fails fast at startup** (`OptionsValidationException`) rather than throwing on every message at runtime. When validation is enabled, it **fails closed**: a payload that fails to load or validate against its schema is rejected rather than silently passing. The mapper is AOT-safe (no reflection on the emit path). Consumer-supplied per-message validation remains available via `UseCloudEventValidation(...)`. See [Transports → CloudEvents](docs-site/docs/transports/index.md).
- **AOT-safe startup options validation across the framework (~40 packages).** Every options type now validates at startup via a source-generated, trim/AOT-safe `IValidateOptions<T>` wired with `ValidateOnStart()`, so a misconfiguration fails fast with `OptionsValidationException` naming the offending setting instead of surfacing as an obscure runtime error later.
- **Key reactivation across key-management providers.** `IKeyManagementAdmin.ReactivateKeyAsync(...)` restores a previously suspended encryption key to usable state, complementing suspension — implemented for the in-memory, AWS KMS, Azure Key Vault, and HashiCorp Vault providers.
- **Fail-fast event-type registration validation.** When the default (reflection-free) event serializer is used, an `IHostedService` validator now fails fast at startup if the event-type registry is empty or missing a required registration, with an error message that names the fix — instead of a silent runtime deserialization failure. Consumer-supplied serializers are exempt. Populate the allow-list via the event-sourcing builder's `RegisterEventTypes*` methods.
- **Payload-size DoS guard on every transport ingress (both receive and subscribe surfaces) plus the outbox.** The outbox publish path and **all six transports** (AWS SQS, Azure Service Bus, Google Pub/Sub, gRPC, Kafka, RabbitMQ) now reject oversized messages at the boundary — measured before deserialization on both the polling receiver and the push subscriber — so one large payload cannot exhaust memory, poison-loop, or strand a batch. Each surface has a bounded default sized to its broker profile (SQS/Azure Service Bus 256 KiB, Google Pub/Sub 10 MiB, gRPC/Kafka/RabbitMQ/outbox 4 MiB) and is tuned via `MaxPayloadBytes` (`null` opts out; a non-positive value is rejected at startup). Over-limit deliveries are rejected using each transport's native negative-acknowledgement (nacked / dead-lettered / abandoned) and logged. See [Runtime Contract → Payload Size Contract](docs-site/docs/operations/runtime-contract.md#payload-size-contract).
- **Optional keyed telemetry pepper (HMAC-SHA-256 fingerprints).** Telemetry tag fingerprints can be upgraded from an unkeyed SHA-256 digest to keyed HMAC-SHA-256 by supplying a secret pepper — `TelemetrySanitizerOptions.Pepper` (observability sanitizer) and `MaskingTelemetrySanitizerOptions.Pepper` (security-audit masking sanitizer). This protects low-entropy identifiers (short user IDs, source IPs) against brute-force/rainbow-table correlation. The pepper is optional (`null` = unkeyed default) and fingerprinting never throws on the telemetry path regardless of the setting (fail-open). See [PII-Safe Telemetry → Keyed fingerprints](docs-site/docs/observability/pii-safe-telemetry.md#keyed-fingerprints-pepper).
- **`ILeaderElection.AcquisitionFailed` event.** Leader election now raises `AcquisitionFailed` (with `LeaderElectionAcquisitionFailedEventArgs`: `CandidateId`, `ResourceName`, `Reason`, optional `Exception`, `Timestamp`) whenever an instance fails to acquire leadership — losing the race or erroring during the attempt — and the telemetry decorator records these on the acquisitions counter with a `result=failed` tag. The event fires per failed acquisition attempt (per poll), not per leadership transition, surfacing contention and backend errors a `BecameLeader`/`LostLeadership`-only view would miss. See [Leader Election → Observing acquisition failures](docs-site/docs/leader-election/index.md#observing-acquisition-failures).
- **W3C `tracestate` now propagates across the outbox, symmetric with `traceparent`.** Multi-vendor trace state is captured at staging and restored at publish alongside `traceparent`, so a distributed trace keeps its vendor-specific state across the async outbox hop. `tracestate` is propagated only when present — never fabricated. See [Production Observability → Traces Connect Across the Outbox](docs-site/docs/observability/production-observability.md).
- **`BackoffStrategy.FullJitter` retry backoff.** AWS-style full jitter — the delay is sampled uniformly from `[0, min(maxDelay, baseDelay * multiplier^(attempt-1))]`, maximally decorrelating concurrent clients to avoid a thundering herd on retry. See [Resilience with Polly](docs-site/docs/operations/resilience-polly.md).
- **Secrets-backed message-signing key providers for Azure Key Vault and AWS Secrets Manager.** `AddAzureKeyVaultKeyProvider(...)` (`Excalibur.Security.Azure`) and `AddAwsSecretsManagerKeyProvider(...)` (`Excalibur.Security.Aws`) register an `IKeyProvider` that resolves signing keys from the cloud secret store, **fails closed** (a resolution error never yields a null/empty key), and caches key material for a bounded TTL (`CacheTtlSeconds`, default 300s). Both validate options at startup and register via `TryAdd`. See [Message Signing → Key Provider](docs-site/docs/security/message-signing.md#key-provider).
- **Advertised-or-fail-loud configuration + cross-store append atomicity** -- Excalibur now holds a structural guarantee that **any configuration option the API advertises is either backed by a live implementation or fails fast at startup** with `OptionsValidationException` — a configured strategy or capability never silently degrades to a no-op at runtime. Provider registration paths that previously skipped startup validation now wire `ValidateOnStart()` consistently (for example, every `AddServerlessHosting(...)` overload). Event-store batch appends are now atomic across providers: a multi-row append is all-or-nothing, with no torn event-stream prefix on a mid-batch failure. See [Configuration → Advanced](docs-site/docs/core-concepts/configuration-advanced.md#advertised-capabilities-are-wired-or-fail-loud).
- **Provider conformance parity + transport tuning options** -- Snapshot, event, outbox, and inbox stores are now exercised by a single shared **conformance suite** across all providers (SQL Server, PostgreSQL, SQLite, Redis, MongoDB, Cosmos DB, DynamoDB, Firestore) on real infrastructure using each provider's **default** serializer/client, so a provider can no longer pass its own unit tests while diverging from the contract on a real server. New transport tuning surfaces: **gRPC** resilience options on `GrpcTransportOptions` (automatic retries + hedging, keep-alive ping config, HTTP/2 connection pooling, configurable retryable status codes); **AWS SQS** optional queue provisioning (`IAwsSqsTransportBuilder.ConfigureProvisioning` — create queues / dead-letter redrive / SNS subscriptions, fail-open by default) and a visibility-timeout heartbeat (`ConfigureVisibilityHeartbeat`) for long-running handlers, plus `UseRequestTimeout`/`UseMaxRetryAttempts`; **Google Pub/Sub** auto-applied dead-letter policy (`AutoApplyDeadLetterPolicy`, `DeadLetterMaxDeliveryAttempts`); **RabbitMQ** automatic connection recovery via the fluent builder (`.AutomaticRecovery(enabled, networkRecoveryInterval)` + `RabbitMQConnectionOptions`); **Kafka** consumer `PartitionAssignmentStrategy` with commit-on-revoke; and an **AWS Lambda** SnapStart warm-up hook (`AwsLambdaSnapStartHooks.RegisterWarmup`) to reduce cold starts. OpenTelemetry producer spans were added on the transport publish path. See [What's New](docs-site/docs/whats-new.md).
- **First-party SQL persistence for security events (`Excalibur.Security.AuditLogging`)** -- security events can now be persisted to SQL Server through the tamper-evident, hash-chained `IAuditStore` contract via a bridge adapter, reusing the existing audit-logging stack instead of a parallel store.
- **First-party per-module health checks + Dispatch-core startup validation** -- 19 previously-orphaned health checks are now wired as **public `IHealthChecksBuilder` extensions** across 13 modules, so consumers can register exactly the checks they need (all in the `Microsoft.Extensions.DependencyInjection` namespace, each accepting optional `name`/`failureStatus`/`tags`). New registrations: Dispatch core (`AddDispatchCoreHealthChecks` + `AddPipelineIntegrityHealthCheck`/`AddSerializationHealthCheck`/`AddStreamingHandlerHealthCheck`), caching (`AddCacheHealthCheck`), claim-check (`AddClaimCheckHealthCheck`), data providers (`AddDynamoDbHealthCheck`/`AddFirestoreHealthCheck`/`AddInMemoryHealthCheck`/`AddMongoDbHealthCheck`/`AddMySqlHealthCheck`/`AddRedisHealthCheck`), event sourcing (`AddEventSourcingHealthChecks` + `AddEventStoreHealthCheck`/`AddSnapshotStoreHealthCheck`/`AddTenantShardHealthCheck`/`AddProjectionsHealthCheck`), and compliance/audit/security (`AddComplianceHealthChecks` + `AddEncryptionHealthCheck`/`AddErasureHealthCheck`, `AddAuditStoreHealthCheck`, `AddSecurityHealthCheck`). The convention-based `AddExcaliburHealthChecks()` aggregate is unchanged. Separately, Dispatch-core configuration now participates in `ValidateOnStart` (fail-fast on invalid options). See [Health Checks → First-Party Per-Module Health Checks](docs-site/docs/observability/health-checks.md#first-party-per-module-health-checks).
- **MediatR & MassTransit migration tooling (`Excalibur.Dispatch.Compat.MediatR`, `Excalibur.Dispatch.Compat.MassTransit`, `Excalibur.Dispatch.Migration.Analyzers`, `Excalibur.Dispatch.Migration.CodeFixes`)** -- new, isolated compatibility packages let teams move off the now-commercial MediatR (and simple MassTransit consumers) onto Excalibur.Dispatch via a **mechanical namespace swap plus Roslyn code-fixes**, not a hand rewrite. `Excalibur.Dispatch.Compat.MediatR` ships source-compatible shapes (`IMediator`/`ISender`/`IPublisher`, `IRequest`/`IRequestHandler`, `INotification`/`INotificationHandler`, `IPipelineBehavior`/`RequestHandlerDelegate`, `IStreamRequest`/`IStreamRequestHandler`, `Unit`) that forward to the canonical primitives, so `using MediatR;` → `using Excalibur.Dispatch.Compat.MediatR;` plus `AddMediatR(...)` → `AddMediatRCompat(...)` compiles existing code. `AddMediatRCompat` self-bootstraps the Dispatch core, validates options at startup, and accepts the familiar `RegisterServicesFromAssembly*`/`AddBehavior`/`AddOpenBehavior`/`HandlerLifetime` configuration; handler registration is source-generated (AOT-safe, no consumer-path reflection). Requests resolve to exactly one handler (duplicate → fail-fast `DuplicateRequestHandlerException`; missing → `HandlerNotFoundException`), notifications support many handlers, and pipeline behaviors nest in registration order. The migration analyzer surfaces four diagnostics — **EXMIG0001** (`AddMediatR` → `AddMediatRCompat`, code-fix), **EXMIG0002** (constructs outside the compat contract — pre/post processors, exception handlers/actions, stream pipeline behaviors — manual step), **EXMIG0003** (`using MediatR;` swap, code-fix), **EXMIG0004** (handler method-name delta, code-fix) — so nothing is silently skipped. `Excalibur.Dispatch.Compat.MassTransit` adds a source-compatible `IConsumer<TMessage>`/`ConsumeContext<TMessage>` consumer shim with `AddMassTransitConsumer<TConsumer, TMessage>()` (advanced `ConsumeContext` capabilities — `Respond`/`Publish`/`Send`/`Redeliver` — are intentionally not shimmed and require a manual step). The compat packages depend on `Excalibur.Dispatch`; the canonical packages never depend on them. See [Migrating from MediatR](docs-site/docs/migration/from-mediatr.md#drop-in-compatibility-shim), [Migrating from MassTransit](docs-site/docs/migration/from-masstransit.md#consumer-compatibility-shim), and the [EXMIG diagnostics](docs-site/docs/diagnostics/index.md#migration-diagnostics-exmig).
- **First-class `TenantId` propagation + public Cosmos change-feed durability defaults** -- `TenantId` is now a first-class property on the transport message context, **copied by every transport mapper independently of any header convention**, so multi-tenant routing is no longer dropped at the transport-context boundary (previously a tenant could be silently lost crossing the boundary). Separately, `AddCosmosDbChangeFeedDurabilityDefaults()` is now a **public** cross-package registration (previously internal) — it installs the default in-memory checkpoint store + non-durable startup warning for event-store-only or outbox-only Cosmos consumers, and is overridden by `AddCosmosDbChangeFeedCheckpointStore`.
- **Durable Cosmos change-feed continuation (`Excalibur.Data.CosmosDb`)** -- pull-model change-feed subscriptions can now persist their continuation token so they resume from the last processed position after a restart instead of replaying from the start. A new `IChangeFeedCheckpointStore` (`LoadAsync`/`SaveAsync`) abstraction is flowed into every change-feed subscription created by the persistence provider; the default registration is the process-local `InMemoryChangeFeedCheckpointStore` (non-durable, **emits a one-time LOUD startup warning** — event ID `102803` — so the trade-off is never silent). Register the durable Cosmos-backed store with `services.AddCosmosDbChangeFeedCheckpointStore(sp => container)` (partition key path `/subscriptionId`), or implement `IChangeFeedCheckpointStore` for a different backing store. Durable continuation is **fully functional** for the pull-model subscriptions (data provider, outbox, event store) under the default (Newtonsoft) Cosmos client. The push-model `AllVersionsAndDeletes` processor mode is **not yet covered** — it is gated on the Cosmos SDK `ChangeFeedItem<T>` API reaching GA. See [Cosmos DB → Durable Change Feed Continuation](docs-site/docs/data-providers/cosmosdb.md#durable-change-feed-continuation).
- **Fencing-token providers for every leader-election backend, with fail-closed exhaustion.** Consul, Kubernetes, and MongoDB now ship dedicated fencing-token providers (`AddConsulFencingTokenProvider()`, `AddKubernetesFencingTokenProvider()`, `AddMongoDbFencingTokenProvider()`), and every backend's leader election (Consul, Kubernetes, MongoDB, Postgres, Redis, SQL Server) accepts an optional `IFencingTokenProvider` so a monotonic fencing token can guard against a stale leader. Fencing tokens are **strictly monotonic**; when a provider's token domain is exhausted the provider throws the new `FencingTokenExhaustedException` (namespace `Excalibur.Dispatch.LeaderElection.Fencing`, carrying the optional `ResourceId`) and **fails closed** — it refuses to mint, so leadership cannot be granted or renewed on an unsafe token and a leader that hits exhaustion mid-tenure relinquishes rather than continue. Exhaustion is practically unreachable for the 64-bit self-minting domains (Consul/MongoDB) and reachable only for a narrow native counter such as a Kubernetes `Lease.spec.leaseTransitions` (32-bit). See [Leader Election → Fencing tokens](docs-site/docs/leader-election/index.md#fencing-tokens).
- **`IMessageChannelAdapter` split into focused role interfaces (ISP).** The channel-adapter contract is now composed from `IMessageChannelSender<TMessage>` (`SendAsync`/`SendBatchAsync`), `IMessageChannelReceiver<TMessage>` (`ReceiveAsync`/`ReceiveBatchAsync`), `IMessageChannelAcknowledger<TMessage>` (`AcknowledgeAsync`/`RejectAsync`), and `IMessageChannelConnection` (`ConnectAsync`/`DisconnectAsync`, `ChannelName`, `IsConnected`), so a component can depend on only the capability it uses instead of one wide interface.
- **CronTimer catch-up policy for missed occurrences.** `CronTimerTransportAdapterOptions`/`CronTimerOptions` gain `CatchUpPolicy` (`CronTimerCatchUpPolicy`: `Skip` — the default, drop missed occurrences and resume at the next future one; `FireOnce` — fire a single catch-up; `FireAll` — fire every missed occurrence) plus `MaxCatchUpOccurrences` (default 100) which bounds a `FireAll` pass and is validated at startup (must be ≥ 1 when `FireAll`).
- **Per-queue inbound payload cap for RabbitMQ.** The RabbitMQ queue builder adds `MaxPayloadBytes(int? maxBytes)` (`RabbitMQQueueOptions.MaxPayloadBytes`) so an oversized received message is rejected at that queue's ingress before deserialization (`null` opts out).
- **B3 trace-context propagation.** `UseB3TraceContextInjection()` on the Dispatch builder injects/extracts B3 (Zipkin-style) trace headers for interop with B3-instrumented services.
- **Compliance audit-store role interfaces and master-key backup/restore.** The audit store is split into `IAuditQuery` (`QueryAsync`/`CountAsync`/`GetByIdAsync`/`GetLastEventAsync`/`VerifyChainIntegrityAsync`) and `IAuditWriter` (`StoreAsync`) so read and write concerns are separable. New master-key backup/recovery contracts add `IMasterKeyBackupExporter` (`ExportMasterKeyAsync`, plus `GenerateRecoverySplitAsync` for Shamir threshold shares) and `IMasterKeyRestoreService` (`ImportMasterKeyAsync`/`ReconstructFromSharesAsync`/`VerifyBackupAsync`/`GetBackupStatusAsync`).
- **Cursor pagination for the Cosmos DB projection store.** `CosmosDbProjectionStore<TProjection>.QueryCursorAsync(filters, cursor, pageSize, ct)` returns a `CursorPagedResult<TProjection>` for keyset-style paging over projections.
- **Turnkey exactly-once messaging (`AddExactlyOnceMessaging`).** A single registration — `services.AddExactlyOnceMessaging<TOutboxStore, TInboxStore>(configure)` — composes the hardened outbox, the transactional inbox, and a durable deduplication window behind one call with a documented delivery-guarantee boundary (`ExactlyOnceOptions`). The deduplication time-to-live is tied to the inbox message TTL unless overridden. **Guarantee boundary:** exactly-once when the inbox store implements `ITransactionalInboxStore` (the message-consume and the dedup/inbox commit share one transaction); otherwise at-least-once with durable deduplication, so handlers must be idempotent. Set `ExactlyOnceOptions.RequireTransactionalExactlyOnce = true` to **fail fast at startup** when the configured inbox store cannot honour the transactional guarantee, rather than silently degrading to at-least-once. See [Patterns → Inbox](docs-site/docs/patterns/inbox.md).
- **Canonical event serialization shared by every event store and the DI serializer.** `EventSerializationDefaults.CreateCanonicalOptions()` exposes the single canonical `JsonSerializerOptions` (camelCase, `JsonStringEnumConverter`, omit-null) that all event stores and the default `JsonEventSerializer` now converge on, so an event written by a store and read back through the dispatcher round-trip identically. **Enums now serialize as strings (not numbers) and null properties are omitted**, and a prior Cosmos DB PascalCase / type-erasure divergence is resolved.
- **Outbox message routing destination.** `IOutboxMessage.Destination` (a nullable `string`) records the intended transport/topic for a staged message and is now persisted and reloaded by the Postgres, Cosmos DB, DynamoDB, Firestore, Redis, and MongoDB outbox stores. The Redis and MongoDB stores previously fell back to the message type name; they now carry the real destination-from-context end-to-end.
- **Transport locality classification with fail-closed validation.** A new `TransportLocality` (`Local`/`Remote`) is supplied when registering a transport (`ITransportRegistry.RegisterTransport`/`RegisterTransportFactory`), exposed via `HasRemoteTransport`. Setting `TransportValidationOptions.RequireRemoteTransport` makes startup **fail closed** when a host that requires a remote transport has only in-process (`Local`) transports configured, instead of silently degrading.
- **CloudEvents transport options are validated at startup.** Every CloudEvents-enabled transport (AWS SQS, AWS SNS, AWS EventBridge, Azure Service Bus, Azure Event Hubs, Kafka) now registers an `IValidateOptions<T>` wired via `ValidateOnStart()`, so an invalid CloudEvents configuration fails fast at startup with `OptionsValidationException` instead of surfacing as a runtime serialization error on the first message.
- **Default `IContractVersionService` is now shipped.** The `default` pipeline profile's `ContractVersionCheckMiddleware` now resolves a built-in `IContractVersionService` instead of silently no-op'ing when none is registered; supply your own registration to override it (`TryAdd`).
- **CDC background processing fails fast at startup when misconfigured.** Enabling CDC background processing without the required `ICdcProcessor` dependency now fails at application startup via a hosted-service validator with a message that names the fix, rather than at DI-registration time or silently at runtime.
- **Fail-closed message-ordering validation middleware.** `AddOrderingValidation()` registers an `OrderingValidationMiddleware` that enforces per-sequence ordering and **fails closed** — an out-of-order message is rejected with `OutOfOrderMessageException` (marked `IFailClosedException`, so it is never swallowed by fail-open pipeline handling) rather than silently processed out of sequence.
- **Audit signing-key startup probe + never-drop audit flush.** When audit-log integrity is enabled, an `AuditSigningKeyStartupProbe` (`IHostedService`) resolves the signing-key provider and **fails fast at startup** if no signing key can be produced (provider-agnostic — it does not false-fail async/KMS key providers the way a synchronous options validator would). Separately, the security auditor's flush is now bounded and **never-drop**: on a flush failure the un-flushed events are held in a local retry buffer and health degrades, rather than the events being dropped, while producer backpressure bounds total in-flight.
- **`ITransactionalEventStore.AppendWithOutboxStagingAsync` — the transactional event-plus-outbox seam is now public and real (`Excalibur.EventSourcing.Abstractions` + `Excalibur.EventSourcing.SqlServer`)** -- `ITransactionalEventStore` (an optional extension of `IEventStore`, namespace `Excalibur.EventSourcing`) is promoted from internal scaffolding to a **public** marker interface, and `SqlServerEventStore` now implements it. Its single method — `AppendWithOutboxStagingAsync(aggregateId, aggregateType, events, expectedVersion, stageOutbox, ct)` — is a **store-owned atomic unit of work**: the store opens and owns one connection and one `IDbTransaction`, performs the optimistic-concurrency version check, appends the events, invokes the caller's `stageOutbox` callback on that **same** transaction (only when the version check succeeds), then commits — rolling the entire transaction back on a concurrency conflict or any throw from `stageOutbox`, so neither the events nor the outbox rows persist. Because the transaction never escapes the store, appending events and staging outbox rows on two different transactions is structurally impossible. This completes the `OutboxStagingStrategy.Transactional` path that made fail-fast: with a transactional event store (SQL Server) and an `ITransactionalOutboxWriter` registered, `EventSourcedRepository`'s default `Auto` strategy resolves to `Transactional` and integration events can no longer be lost between the event append and the outbox stage. NoSQL event stores that do not implement the interface continue to fall back to eventually-consistent/deferred staging. See [Outbox Pattern → Event Sourcing Outbox Integration](docs-site/docs/patterns/outbox.md).
- **`IAuditSigningKeyProvider`** -- New capability interface (2 methods, ISP-clean, fail-closed `byte[]?` return, required `CancellationToken`, `ValueTask`) in `Excalibur.Data.ElasticSearch` (namespace `Excalibur.Data.ElasticSearch.Security.Auditing`), with a default `OptionsAuditSigningKeyProvider` reading `AuditOptions`. Supplies the HMAC key for keyed audit-log integrity; the key is held outside the index and rotated via `keyId`.
- **`Grant.IsActive(DateTimeOffset asOf)` / `Grant.IsExpired(DateTimeOffset asOf)` + `IGrantStore.GetAllGrantsAsync(userId, includeExpired, ct)`** -- New pure, clock-free grant predicates (`Excalibur.A3.Abstractions`, namespace `Excalibur.A3.Authorization.Grants`) and a new default-secure store overload (namespace `Excalibur.A3.Authorization.Stores`) that filters expired grants by default with an explicit `includeExpired` opt-in (Microsoft soft-delete-filter idiom).
- **`SigningKeyProviderStartupValidator`** -- New `IHostedService` startup guard (`Excalibur.Security`) registered by `AddMessageSigning` that fails loud (`InvalidOperationException` naming the missing `IKeyProvider`) at host start when message signing is enabled but no key provider is registered, instead of a deferred first-dispatch DI failure.
- **Circuit-breaker state-transition + rejection metrics (`Excalibur.Dispatch`)** -- `CircuitBreakerMiddleware` now emits two counters on a new meter `Excalibur.Dispatch.CircuitBreakerMiddleware`, directly from the always-on middleware (no opt-in observability service required), so breaker trips are alertable out of the box: `dispatch.circuit_breaker.transitions` (emitted only on an actual state change, tagged `circuit.key`/`from_state`/`to_state` with values `closed`/`open`/`half_open`) and `dispatch.circuit_breaker.rejections` (tagged `circuit.key`). Additive to the existing logs/Activity tags, and distinct from the opt-in `CircuitBreakerMetrics` instrumentation (meter `Excalibur.Dispatch.CircuitBreaker`). See [Metrics Reference → Circuit Breaker](docs-site/docs/observability/metrics-reference.md).
- **Leader-election split-brain timing validator (`Excalibur.Dispatch.LeaderElection.Abstractions` + `Excalibur.LeaderElection`)** -- `LeaderElectionOptionsValidator` now additionally enforces the cross-property rule `RenewInterval + GracePeriod + 1s clock-skew margin < LeaseDuration` (beyond the prior individual `RenewInterval < LeaseDuration` / `GracePeriod < LeaseDuration` bounds). A configuration whose effective self-demotion deadline could fall at or after lease expiry — a guaranteed split-brain overlap window — now **fails fast** via `ValidateOnStart` instead of passing validation. The validator is wired into both DI cores (generic `AddExcaliburLeaderElection` and the builder core) via `TryAddEnumerable`, so every distributed provider inherits it. The shipped defaults (Lease 15s / Renew 5s / Grace 5s) satisfy the rule. See [Leader Election → Lease Timing Invariant](docs-site/docs/leader-election/index.md).
- **`IInboxStoreAdmin.MarkFailedAsync(messageId, handlerType, errorMessage, retryCount, ct)`** -- New overload on the inbox admin interface (`Excalibur.Dispatch.Abstractions`, namespace `Excalibur.Dispatch`) that sets an entry's retry count **exactly** (no auto-increment), symmetric with `IOutboxStore.MarkFailedAsync(string, string, int, CancellationToken)`. Used by the retry processor for the transient short-circuit case — an open circuit breaker must leave a message re-admittable for retry *without* consuming an attempt — distinct from the core `IInboxStore.MarkFailedAsync(...)` which increments. Implemented across all 9 inbox stores.
- **`AuditPersistenceException`** -- New sealed exception (`: ApiException`) in `Excalibur.Compliance.Abstractions` (namespace `Excalibur.Compliance`), thrown by `IAuditLogger.LogAsync` when the audit store fails to durably persist an event. Carries an optional `EventId` of the unsaved event. Audit logging is now **fail-closed**: a store failure surfaces as this exception rather than being masked behind a success-shaped `AuditEventId`.
- **`IClaimableInboxStore`** -- New optional capability interface (2 methods: `TryClaimAsync(messageId, handlerType, ct)` returning first-writer-wins `bool`, and `ReleaseAsync(messageId, handlerType, ct)`) in `Excalibur.Dispatch.Abstractions`. A segregated capability (composition, not `IInboxStore` inheritance) implementing the atomic claim-before-execute idempotency protocol: claim atomically, finalize via `MarkProcessedAsync` on success, release on failure so a redelivery re-admits. All shipped inbox stores implement it; a `ValidateOnStart` guard fails fast if a registered store omits it.
- **`IClaimableDeduplicator`** -- New optional capability interface (2 methods: `TryClaimAsync(messageId, expiry, ct)`, `ReleaseAsync(messageId, ct)`) in `Excalibur.Dispatch.Abstractions`. The in-memory analogue of `IClaimableInboxStore`; the successful claim doubles as the dedup marker. Implemented by the built-in `InMemoryDeduplicator`.
- **`OutboxStatus.DeadLettered`** -- New terminal enum member (ordinal 5, append-only) in `Excalibur.Dispatch.Abstractions` marking an outbox message that has permanently failed after exhausting its retry policy and been routed to the dead-letter queue. Outbox store claim predicates exclude it structurally, so it is never re-claimed.
- **`IDeadLetterableOutboxStore`** -- New optional capability interface (1 method: `MarkDeadLetteredAsync(messageId, reason, ct)`) in `Excalibur.Dispatch.Abstractions`. A segregated capability (composition, not `IOutboxStore` inheritance — keeps `IOutboxStore` within the ISP threshold) that durably transitions a retry-exhausted message to the terminal `OutboxStatus.DeadLettered`. All shipped Excalibur outbox stores implement it; a `ValidateOnStart` guard fails fast if a custom polling store omits it.
- **`IProcessingTrackingInboxStore`** -- New optional capability interface (1 method: `MarkProcessingAsync(messageId, handlerType, ct)`) in `Excalibur.Dispatch.Abstractions`. A segregated capability (composition, not `IInboxStore` inheritance) that durably persists the in-flight `InboxStatus.Processing` status before a handler runs, making the inbox's at-most-once concurrency guard and stuck-processing timeout functional.
- **ProjectionContext** -- New read-only record (`IsReplay`, `GlobalPosition`) passed to `When<TEvent>(Action<TProjection, TEvent, ProjectionContext>)` overload on `IProjectionBuilder<T>`. Enables projection handlers to distinguish live events from replay and access global stream position for idempotency. Factory methods: `ProjectionContext.Live` (singleton), `ProjectionContext.Replay(globalPosition)`.
- **WithSearchText** -- New `IProjectionBuilder<T>.WithSearchText(Func<TProjection, string>, Action<TProjection, string>)` method for automatic computed search field generation. AOT-safe dual-delegate approach — no reflection. Computed once per projection upsert. Zero overhead when not configured.
- **IVersionedProjectionStore\<T\>** -- ISP sub-interface of `IProjectionStore<T>` for optimistic concurrency via version tracking. Two methods: `GetVersionedAsync` (returns `VersionedProjection<T>?`) and `UpsertVersionedAsync` (throws `ConcurrencyException` on version mismatch). Numeric `long` version starting at 1, `null` expectedVersion for inserts.
- **VersionedProjection\<T\>** -- Sealed wrapper class containing `Projection` and `Version` properties for concurrency-aware projection reads.
- **CdcTableConfig** -- New bindable POCO in `Excalibur.Cdc` (`[Required] TableName`, optional `CaptureInstance`). `CdcTableTrackingOptions` now derives from it (1-level inheritance), keeping behavioral members (`EventMappings`/`Filter`/mapper delegates) on the derived type so `IConfiguration` only binds the slim POCO. A shared `CdcCaptureInstanceDeriver` derives `CaptureInstances[]` + `CaptureInstanceToTableNameMap` from `Tables` for both the builder and config-driven (`CdcJob`) paths.
- **Bidirectional cursor pagination** -- `CursorPagedResult<T>` gains `PreviousCursor` + `HasPrevious`; `ElasticSearchCursorHelper.ApplyCursorPaging<T>` over-fetches one "peek" row (`Size = pageSize + 1`) so `HasMore`/`HasPrevious` are correct even when a boundary page contains exactly `pageSize` items. `ToCursorResult` now emits both forward and backward cursors so consumers can offer First/Previous/Next/Last. See.
- **`IDispatchAmbientScopeAccessor`** -- New abstraction (1 read-only member, `CurrentServiceProvider`) in `Excalibur.Dispatch.Abstractions` that lets a host surface the ambient DI scope so the singleton dispatcher resolves scoped handlers from it. `Excalibur.Dispatch.Hosting.AspNetCore` provides the implementation over `IHttpContextAccessor`, registered automatically by `WebApplicationBuilder.AddDispatch` and exposed for other composition roots via `services.AddDispatchAmbientScope()`. See.
- **`Excalibur.Dispatch.AspNetCore` metapackage** -- New experience metapackage bundling `Excalibur.Dispatch` + `Excalibur.Dispatch.Hosting.AspNetCore` + `Excalibur.Dispatch.Observability`. A single `services.AddDispatchAspNetCore(...)` wires the dispatcher, OpenTelemetry instrumentation, and request-scope-aware handler resolution (`AddDispatchAmbientScope`) for the common web scenario.
- **SagaTimeoutOptionsValidator** -- `IValidateOptions<SagaTimeoutOptions>` enforcing PollInterval ≥ 100ms, BatchSize ≥ 1, ShutdownTimeout > 0. Registered with ValidateOnStart.
- **SagaReminderOptionsValidator** -- `IValidateOptions<SagaReminderOptions>` enforcing delay ranges and cross-property constraints (MinimumDelay < MaximumDelay, DefaultDelay in range). Registered with ValidateOnStart.
- **NServiceBus feature-parity evaluation** -- Comprehensive 10-dimension comparison. Result: parity or superiority across all dimensions. 1 MEDIUM gap (saga timeouts) is tracked for a future release.
- **MinimalWiring bridge conformance tests** -- A2/A3/A4 bridge shapes (ElasticSearchProjections, DataProcessing, CDC) with bucket classification and isolation/idempotence gates.
- **Security namespace-vs-folder policy doc** -- `docs/architecture/security-namespace-policy.md` documenting when Excalibur.Security folders get sub-namespaces.
- **Builder method naming convention doc** -- `docs/architecture/builder-pattern-convention.md` canonical 4-method connection pattern (ConnectionString, ConnectionStringName, ConnectionFactory, BindConfiguration).
- **Public helper audit** -- evaluated the retained-public class helpers against the Required Public API Checklist.
- **SmartEnum\<T\> DDD building block** -- Type-safe enumeration base class in `Excalibur.Domain.Model` with `FromId()`, `FromName()`, `TryFromId()`, `TryFromName()`, `GetAll()`. Supports case-insensitive name lookup, equality by ID, and error messages listing valid values. Replaces raw enums for constrained value sets (OrderStatus, PaymentMethod, etc.).
- **CDC DI forwarding registrations** -- All 7 CDC providers now register forwarding DI entries so consumers can resolve processors via base interfaces (`ICdcProcessor<T>`, `ICdcStreamProcessor<T,TPos>`) in addition to provider-specific marker interfaces.
- **SDK seam interfaces** -- `IStorageClientSeam` (GCP), `IServiceBusSenderSeam`/`IServiceBusReceiverSeam`/`IServiceBusProcessorSeam` (Azure ServiceBus), `IPublisherClientSeam`/`ISubscriberClientSeam` (GCP PubSub), `IArmClientSeam` (Azure ARM). Internal adapter pattern replaces concrete SDK fakes in tests with proper seams. SDK governance fakes reduced from 11 to 4.
- **DataProcessing assembly scanners** -- `AddProcessorsFromAssembly` and `AddRecordHandlersFromAssembly` on `IDataProcessingBuilder`. AOT-annotated; explicit registration alternatives available.
- **`ICdcBuilder.BindProcessingConfiguration(string sectionPath)`** -- allows binding `CdcProcessingOptions` to an `IConfiguration` section (e.g., `appsettings.json`) via the CDC builder fluent API
- **`WithProjectionHealthChecks()`** -- opt-in projection health check registration (previously auto-registered by `UseEventNotification()`)
- **`IProjectionRebuildService.GetStatusAsync<TProjection>()`** -- type-safe per-projection rebuild status query
- **`IProjectionRebuildService.GetAllStatusesAsync()`** -- bulk rebuild status monitoring
- **`PersistencePrerequisiteValidator`** + **`InboxPrerequisiteValidator`** -- fail-loud-at-host-start probes for missing persistence/inbox provider registrations
- **Non-keyed DI forwarding aliases** across 6 subsystems (EventSourcing, LeaderElection, Outbox, Saga, Inbox, Persistence) -- consumers can inject stores directly without `[FromKeyedServices]`

### Changed

#### Delivery — outbox, inbox and deduplication

- **Outbox transport rows now record the tenant of the message they belong to.** The
  `OutboxMessageTransports` table gains a `TenantId` column, and `InsertTransportDeliveryRequest`'s
  constructor takes the tenant term so the insert can write it. The value comes from the parent outbox
  message inside the same transaction, so a transport row's tenant always equals its parent's — it is
  not read from ambient context, because the store deliberately reads none. **If you upgrade the schema
  without upgrading the package, transport rows written in between take the column's `'__untenanted__'`
  default rather than their real tenant**; the two belong together and are released together. This is a
  breaking change for anyone constructing `InsertTransportDeliveryRequest` directly.
  **The scoping of this seam is partial in this release, and the halves are not symmetric.** Reads are
  constrained to the caller's tenant — a caller holding another tenant's message id is no longer handed
  that tenant's transport rows. The three status transitions that mark a delivery sent, failed, or
  skipped are **not** yet constrained: they key on the message id — the same identifier the read path
  takes — so a caller able to reach the read is equally able to transition another tenant's row, marking
  it sent, failed, or skipped. Recording a tenant on a row is not the same as enforcing it on every path that
  touches the row, and a partially-scoped seam reads as a finished one unless it says otherwise — which
  is why this is stated here rather than left to be inferred. If you are running multi-tenant on this
  pre-release, do not treat transport-delivery status transitions as tenant-isolated.

- **`TenantScope.UntenantedSentinel` is now `static readonly` rather than a `const`.** A `const` is
  inlined into consuming assemblies at their compile time, so the literal is copied into every consumer
  binary instead of being resolved from ours. Had it shipped that way the value could never have been
  corrected: an application built against a stable release would keep its inlined copy until it was
  recompiled, and a package upgrade cannot force that. As a `static readonly` field the value resolves
  through the assembly at run time, so any future correction reaches consumers when they upgrade. This
  is binary-breaking for assemblies already compiled against a pre-release build — recompile against
  the current package. The value, the comparisons, and the reserved-sentinel rejection are unchanged.

- **Keyed stores can no longer emit a statement without a tenant term.** Stores whose unique key includes
  the tenant column — inbox, saga, snapshot, dead-letter queue, and tenant-columned event stores — now bind
  their tenant term through a partition type with exactly two inhabitants (a validated real tenant, or the
  reserved `__untenanted__` sentinel) and no empty-term inhabitant, no public constructor, and no default.
  A read, erase, or replay matching every tenant's rows is therefore unconstructable rather than merely
  discouraged. Column-agnostic append-log requests keep the existing scope type, whose `None` case still
  deliberately emits no term.
  **Schema impact:** keyed tables declare their tenant column `NOT NULL` and include it in the unique key;
  a single-tenant host stores the sentinel rather than `NULL`. Backfill legacy `NULL` tenants to
  `__untenanted__` **before** applying the constraints, or those rows stop matching any tenant predicate.
  The dead-letter queue additionally carries the originating tenant as provenance so a replay re-enters the
  same tenant.
  **Known gap:** cold/archive storage carries no tenant term on any method, so the guarantee does **not**
  extend to the cold tier. Isolate archived events per tenant yourself (separate container, bucket, or
  prefix) and treat cold reads as unscoped.

- **`IDeadLetterQueue.ReplayBatchAsync` returns `ReplayBatchResult` instead of a bare count.** The previous
  signature capped the batch and returned only how many messages it replayed, so a caller could not tell a
  fully-drained queue from one that still held messages — an operator reading that number would reasonably
  conclude the work was finished. The result now reports what was enumerated, what was replayed, and whether
  the batch was truncated. **Breaking for anyone calling `ReplayBatchAsync`:** read `Replayed` for the old
  value, and check `Truncated` before treating a replay as complete.

- **`ISnapshot.TenantId` is now a required interface member.** It previously carried a default
  implementation returning `null`, which meant a snapshot type that never implemented tenancy compiled
  cleanly and behaved as single-tenant — indistinguishable from one that had deliberately opted out.
  **If you implement `ISnapshot` directly, you must now declare `TenantId`.** Return `null` for a
  single-tenant host; return the owning tenant otherwise. **If you wrap or decorate a snapshot, forward
  the underlying value rather than returning `null`** — a wrapper that drops it silently reassigns the
  snapshot to no tenant, which the framework's own compression and encryption decorators did until this
  release.
  Types deriving from the supplied `Snapshot` record are unaffected; it already declares the member.

- **Outbox delivery is leader-fenced by default when leader election is registered.** When an `ILeaderElection` provider is present, the outbox drain now runs **single-active** (only the elected leader publishes) by default — guarding against split-brain double-delivery across instances — where this previously required explicit opt-in. An outbox store whose backend cannot provide the atomic fencing guarantee **fails fast at startup** rather than silently double-delivering. If exactly one process drains the outbox even though a leader election is registered for *other* resources (leases, scheduled jobs), assert that topology with `outbox.AsSingleWriter()` (or `OutboxDeliveryOptions.SingleActiveWriter = true`) to opt out of fencing — the processor then logs a warning and drains unfenced, which is also the escape hatch for a store that cannot express an atomic fencing high-water mark. Without a leader-election provider the outbox runs single-instance exactly as before.
- **In-memory inbox eviction now fails closed instead of silently dropping a live deduplication record.** When the in-memory inbox store (`AddInMemoryInboxStore()`) reaches `MaxEntries`, it reclaims a non-live entry (received/failed) first, then an already-processed entry past the retention window; if every entry is a live deduplication marker or in-flight claim still inside the retention window, it now throws `InvalidOperationException` rather than evicting a live marker. Silently dropping a live marker would let a redelivery re-admit and re-process the same message — the exact duplicate the inbox exists to prevent. Raise `MaxEntries` or shorten `RetentionPeriod` if the store legitimately needs to hold more concurrent in-window markers.
- **Outbox fencing moved off the core `IOutboxStore` into a discoverable `IFencedOutboxStore` capability, and `IOutboxStore` now implements `System.IServiceProvider`.** The base `IOutboxStore.GetUnsentMessagesAsync`/`MarkSentAsync` no longer take a `long? fencingToken` parameter — leader-election fencing is an optional capability a store advertises via `IFencedOutboxStore` (with a non-nullable `long fencingToken`), discovered by `store.GetService(typeof(IFencedOutboxStore))` rather than a concrete cast. Because discovery goes through `IServiceProvider`, a decorator honours its own invariant: `OutboxStoreDecorator` forwards capabilities transparently, while `IsolatingOutboxStoreDecorator` (the base for transforming decorators such as `EncryptingOutboxStoreDecorator`) **denies capabilities by default and wraps every payload-bearing one**, so a caller can never obtain a raw, encryption-bypassing view of the inner store. **Breaking** — **Migration:** drop the `fencingToken` argument from `IOutboxStore` calls; for fenced drain/mark, resolve `store.GetService(typeof(IFencedOutboxStore))` and call its overloads.
- **`Leadership.FencingToken` is now `long?` (nullable).** The absence of a fencing token — a lease acquired without a fencing-token provider — is modelled as `null` rather than an in-band sentinel such as `0`, so "no fence" can never be confused with a real token value. **Breaking** for code reading `Leadership.FencingToken` — **Migration:** treat `null` as "unfenced" and only compare non-null token values.
- **Inbox message claiming is atomic across all providers.** The InMemory, MongoDB, PostgreSQL, Redis, and SQL Server inbox stores now perform a lease-aware atomic claim-before-execute, removing a full-inbox check-then-act (TOCTOU) window. The consumer-facing delivery contract is unchanged — exactly-once for concurrent redelivery, at-least-once across a process crash (handlers must remain idempotent) — but concurrent redeliveries are now blocked correctly under contention on every provider.
- **Kubernetes leader-election timing options use `TimeSpan`, not integer shadows.** `KubernetesLeaderElectionOptions` drops the `LeaseDurationSeconds`/`RenewIntervalMilliseconds`/`RetryIntervalMilliseconds`/`GracePeriodSeconds`/`MaxRetryDelayMilliseconds` numeric shadow properties in favour of the inherited base `TimeSpan` properties (`LeaseDuration`, `RenewInterval`, `RetryInterval`, …) plus a new `MaxRetryDelay` (`TimeSpan`). **Breaking** — **Migration:** `options.LeaseDurationSeconds = 15;` → `options.LeaseDuration = TimeSpan.FromSeconds(15);` and `options.RenewIntervalMilliseconds = 10_000;` → `options.RenewInterval = TimeSpan.FromSeconds(10);`.
- **SQL Server health-based leader election takes its connection settings from options.** `SqlServerHealthBasedLeaderElectionOptions` gains required `ConnectionString` and `LockResource` properties (validated at startup); the `connectionString`/`lockResource` constructor parameters are removed. Consumers using the DI/registration path are unaffected. **Breaking** for direct-construction callers — **Migration:** set `ConnectionString`/`LockResource` on the options instead of passing them to the constructor.
- **`OutboxMessage` value constructors are no longer public.** Public construction is via `OutboxMessage.FromOutboundMessage(...)` or required-member object initialization; the positional value constructors are now internal, making it structurally impossible to construct an outbox message that drops `TenantId`. **Breaking** — **Migration:** construct with `FromOutboundMessage` or an object initializer setting the required members.
- **Outbox message payloads are now `byte[]` instead of `string`.** `IOutboxMessage.MessageBody` (and `OutboxMessage.MessageBody`) is a binary `byte[]`, so the outbox carries the serializer's bytes losslessly end-to-end — no lossy `string`↔`byte[]` round-trip for binary or non-UTF-8 serializers (e.g. MessagePack, Protobuf). `OutboxMessage` value-equality is structural over the byte body. The Postgres outbox `message_body` column is now `bytea`. **Breaking** for code that read `MessageBody` as a `string` — decode with your serializer instead. **Upgrade note:** consumers on a pre-existing Postgres outbox schema must migrate the `message_body` column to `bytea`.

- **Several Options types are reorganized into nested sub-option groups (Microsoft-first ≤10-property guideline).** Flat option surfaces that exceeded the guideline are grouped, and inert compat/monitoring shim properties that were never wired have been deleted. The nested groups are set the same way (`Configure<T>` or `appsettings` binding); only a *direct* assignment to a moved property moves onto its group. **Breaking** for code that set the moved properties directly:
  - `ElasticSearchProjectionStoreOptions` — index settings move under `Index` (`o.IndexPrefix` → `o.Index.IndexPrefix`; likewise `IndexName`, `NumberOfShards`, `NumberOfReplicas`, `CreateIndexOnInitialize`, `RefreshInterval`, `IndexMappingConvention`). Connection settings (`NodeUri`/`NodeUris`/`ConnectionPoolType`/`RequestTimeoutSeconds`/`EnableDebugMode`) and `Auth` stay as-is. (The type has no `ConnectionString` — use `NodeUri`.)
  - `SqlServerCdcOptions` — connection settings move under `Connection` (`SqlServerCdcConnectionOptions`).
  - `RabbitMqConsumerOptions` — dead-letter settings move under `DeadLetter` (`RabbitMqConsumerDeadLetterOptions`).
  - `SqlServerOutboxOptions` — table names move under `Tables`, processing tunables under `Processing`.
  - `AzureStorageQueueTransportOptions` — connection settings under `Connection`, dead-letter under `DeadLetter`.
  - `DynamoDbEventStoreOptions` — throughput settings under `Throughput` (inert compat shims removed).
  - `StreamingPullOptions` (Google Pub/Sub) — health/metrics settings under `Monitoring` (inert monitoring shims removed).
  - `ContextValidationOptions` — per-check toggles under `Checks` (`ContextValidationChecksOptions`).
  - `ExcaliburValidationOptions` — grouped under `Databases`, `CloudProviders`, and `MessageBrokers`.
  - `JwtAuthenticationOptions` — reorganized to stay within the property budget.
  - `GooglePubSubOptions` — connection identity moves under `Connection` (`o.ProjectId`/`TopicId`/`SubscriptionId` → `o.Connection.*`) and telemetry/tracing under `Telemetry` (`o.EnableTracePropagation`/`TracingSamplingRatio`/`ExportToCloudMonitoring`/`EnableOpenTelemetry` → `o.Telemetry.*`), alongside the existing `Subscriber` group.

- **RabbitMQ nacks an oversized received message instead of poison-looping.** An over-limit delivery is now nacked in-loop with `requeue: false` (routed to the dead-letter exchange when configured) and the rest of the batch is still returned — previously an oversized message could strand its batch and be redelivered indefinitely.
- **Elasticsearch/OpenSearch materialized views default to read-your-write consistency.** Per-document writes now default to the `wait_for` refresh policy (a write is visible to a subsequent read without an arbitrary delay), and outbox/inbox statistics use a server-side count instead of materializing large result sets. **Migration:** none required; to restore the prior fire-and-forget behavior set the refresh policy to `"false"` on the materialized-view options. (audit-2026-06)
- **In-memory deduplication fails closed at capacity instead of silently admitting duplicates.** Capacity is now configurable via `InMemoryDeduplicatorOptions.MaxEntries` (default 100,000; `0` = unbounded). At capacity, a claim that cannot be tracked is denied and the record-producing operations throw a transient `DeduplicationCapacityExceededException` so the message is redelivered rather than admitted without deduplication. **Behavior change** for light-mode (`UseInMemory = true`) deduplication under sustained load — raise `MaxEntries` or use a persistent `IInboxStore`. See [Idempotent Consumer → Idempotency Under Load](docs-site/docs/patterns/idempotent-consumer.md#idempotency-under-load).
- **Inbox stores that cannot honor an atomic claim now fail loud at `ValidateOnStart`** rather than silently degrading to a non-atomic check-then-act path, so a mis-configured store is caught at startup instead of producing duplicate processing at runtime. The inbox/idempotency delivery contract is now documented precisely: exactly-once for concurrent redelivery (atomic claim), at-least-once across a process crash (handlers must be idempotent). See [Inbox](docs-site/docs/patterns/inbox.md) and the [Idempotent Consumer Guide](docs-site/docs/patterns/idempotent-consumer.md).
- **`MessageMetadata` composed into 7 focused sub-option groups (`Excalibur.Dispatch`)** -- the flat ~53-property `MessageMetadata` record is refactored into seven each-≤10-property value-type groups (`Identity`, `Routing`, `Timing`, `Observability`, `Delivery`, `EventSourcing`, `Security`), following the Microsoft-first sub-option composition pattern. The **core dispatch identity fields** (`MessageId`, `CorrelationId`, `CausationId`, `MessageType`, `ContentType`, `Source`, `CreatedTimestampUtc`) stay on the root to satisfy `IMessageMetadata`. The **wire (JSON) shape is preserved as a flat object** via `MessageMetadataJsonConverter`, and the `MessageMetadataBuilder` public surface is unchanged, so serialization output and builder-based consumer code are unaffected — only a *direct* read of a moved field moves to its group (e.g. `metadata.TenantId` → `metadata.Security.TenantId`, `metadata.Destination` → `metadata.Routing.Destination`).
- **Google Cloud Pub/Sub options collapse into one canonical `GooglePubSubOptions` with focused sub-options.** The previously-flat transport options are consolidated onto `GooglePubSubOptions`, with subscriber-facing settings grouped under `Subscriber` (`PubSubSubscriberOptions`) and dead-letter settings under `Subscriber.DeadLetter` (`PubSubDeadLetterOptions`). Subscriber tunables move onto the sub-option — e.g. `options.EnableMessageOrdering` → `options.Subscriber.EnableMessageOrdering`, `options.EnableExactlyOnceDelivery` → `options.Subscriber.EnableExactlyOnceDelivery`, and the inbound payload cap is `options.Subscriber.MaxPayloadBytes` (default 10 MiB; `null` opts out). **Breaking** — **Migration:** move subscriber/dead-letter assignments onto `options.Subscriber` and `options.Subscriber.DeadLetter`.
- **Saga API surface reduction** -- `ISagaReminder`, `ISagaOutboxMediator`, `ISagaStateMigrator<TFrom,TTo>` internalized (7 PublicAPI.Shipped entries removed). These are framework implementation details; consumers use `ISagaBuilder` extensions.
- **LeaderElectionOptionsValidator sealed** -- Changed from `public class` to `public sealed class`.
- **MongoDB.Driver 2.x → 3.x migration** -- Upgraded `MongoDB.Driver` from 2.30.0 to 3.8.0 across all 8 shipping MongoDB packages (`Excalibur.Data.MongoDB`, `Excalibur.EventSourcing.MongoDB`, `Excalibur.Cdc.MongoDB`, `Excalibur.Saga.MongoDB`, `Excalibur.Inbox.MongoDB`, `Excalibur.Outbox.MongoDB`, `Excalibur.LeaderElection.MongoDB`, `Excalibur.Compliance`). Key migration changes: `_ownsClient` pattern for `MongoClient` `IDisposable` lifecycle tracking; sync `Indexes.CreateOne()` → async `CreateOneAsync()` in leader election; `Cluster.Description.Servers`/`WireVersionRange` health check → `buildInfo`/`serverStatus` commands. `MongoDbComplianceStore` gains `IDisposable`. **Breaking change** for consumers who subclass sealed `MongoClient`/`MongoDatabase`/`MongoCollection<T>` (unlikely — use interfaces for mocking).
- **Versioning: GitVersion → MinVer migration** -- Package versioning now uses [MinVer](https://github.com/adamralph/minver) 6.0.0 (Polly pattern) instead of GitVersion. Versions are computed from git tags (`v3.0.0-alpha.N`); commits after a tag auto-increment the pre-release identifier. Local dev defaults to `3.0.0-alpha.0`. Release workflow updated to pass `MinVerVersionOverride` for `workflow_dispatch` builds. `GitVersion.yml` removed. SourceGenerators project carries an explicit MinVer reference (opts out of CPM).
- **Release workflow hardened** -- `release.yml` build step now passes `MinVerVersionOverride` to ensure correct version in both build and pack phases; removed redundant `AssemblyVersion`/`FileVersion`/`InformationalVersion` overrides from `dotnet pack` (MinVer sets all four version properties during build)
- **PrerequisiteValidators** (4): `EventSourcingPrerequisiteValidator`, `LeaderElectionPrerequisiteValidator`, `OutboxPrerequisiteValidator`, `SagaPrerequisiteValidator` -- `internal sealed IHostedService` probes that fail loud at host start if the subsystem's required abstraction is missing from the container (actionable error message names subsystem, missing type, and provider registration path)
- **Benchmark baseline refreshed to `20260420` epoch** (`benchmarks/baselines/net10.0/dispatch-comparative-20260420/`). BenchmarkDotNet `0.15.8` on.NET SDK `10.0.202` / Runtime `10.0.6`. 16 reports committed across Comparative + WarmPath configurations. Prior `20260302` baseline preserved on disk as superseded (not cited for new claims). Absolute numbers are **not cross-diffable across the BDN 0.15.4 → 0.15.8 epoch boundary**; ratios within each report remain apples-to-apples. See `docs/performance/competitor-benchmarks.md` and `docs/benchmarks/results/current/performance-report.md` for refreshed headline numbers. One row (100-concurrent-commands allocation) is flagged under investigation pending a methodology-matched WarmPath rerun.
- **Target framework: `.NET 10 only`** -- dropped net8.0 / net9.0 multi-target. Templates, Dockerfiles, docs (compatibility-matrix, deployment, aot-compatibility, cicd-testing-package-pipeline), CONTRIBUTING.md, RELEASE.md, and eng scripts updated accordingly
- **Elastic.Clients.Elasticsearch 8.17 → 9.3.4 migration**. Completes the forward-path blocked by the `Elastic.Transport` pin-back. 101 consumer files migrated across 4 packages (`Excalibur.Data.ElasticSearch`, `Excalibur.AuditLogging.Elasticsearch`, `Excalibur.Inbox.ElasticSearch`, `Excalibur.Outbox.ElasticSearch`). `Elastic.Transport` restored to 0.16.0, `Testcontainers.Elasticsearch` restored to 4.11.0 (pin-back comments removed). All 1578 ES-related tests pass (1560 unit + 18 integration).

#### Event sourcing, sagas and projections

- **Cosmos DB integration tests now run, on a nightly schedule.** The build previously filtered them out
  entirely by topic, so a green build said nothing whatever about that provider's integration behaviour.
  That blanket filter is gone. **They do not run on every change, and that is deliberate:** the per-change
  build excludes tests that need the emulator, because provisioning it costs roughly ten minutes on a
  two-core runner, and the nightly build runs them with no such exclusion. The trade is stated plainly in
  the workflow itself — a Cosmos regression is caught within a day rather than on the change that
  introduces it, and a green per-change build is still not evidence about Cosmos. An emulator readiness
  check now probes the data plane — creating a database rather than
  trusting a readiness endpoint — and **refuses** when the emulator is not genuinely usable, instead of
  quietly skipping. Any set of tests still skipped is enumerated in a reviewable allowlist rather than
  disappearing into a filter expression. **This does not yet mean the provider is verified**: it means a
  future green build will be evidence about it, where the previous one could not be. See *Known Issues*.

- **`InsertEventRequest` has been removed** from the SQL Server and PostgreSQL event stores. Event
  insertion goes through the batch path, which is the only shape the stores actually execute.

- **PostgreSQL and Oracle now ship a snapshot schema script.** Both providers carry a
  `001_CreateSnapshotSchema.sql` alongside the existing SQL Server script, so a consumer provisions the
  snapshot table from an artifact that matches the columns the store reads and writes rather than
  reconstructing it from documentation.

- **Aggregate replay APIs now take `IEnumerable<HistoricEvent>`** instead of `IEnumerable<IDomainEvent>`: `AggregateRoot<TKey>.LoadFromHistory`, `IAggregateSnapshotSupport.LoadFromHistory`, and the `IAggregateRoot<TAggregate, TKey>.FromEvents` / `AggregateRoot<TAggregate, TKey>.FromEvents` factory (and any aggregate's own `FromEvents`, e.g. `Grant.FromEvents`). `HistoricEvent` (`readonly record struct HistoricEvent(IDomainEvent Event, long Version)`) pairs a domain event with the authoritative version recorded by the event store, so replay reads each event's stream position from this envelope rather than trusting the event payload to carry its own version — and a replay that has lost its versions cannot be constructed. **Breaking** — **Migration:** when reloading an aggregate from a raw event sequence, wrap each event with its store-assigned version: `events.Select((e, i) => new HistoricEvent(e, i))` (or the real persisted version).
- **DynamoDB event store rejects atomic appends larger than 100 events.** DynamoDB's `TransactWriteItems` hard-caps at 100 items, so an all-or-nothing append beyond that is impossible. With `UseTransactionalWrite = true` (default), an append of **more than 100 events is now rejected at the boundary before any write** — split the batch into appends of at most 100 events. With `UseTransactionalWrite = false`, the non-atomic per-item path still accepts larger batches as documented non-atomic behavior. **Migration:** none for ≤100-event appends; transactional callers appending more must split the batch. See [DynamoDB → Atomic event-store append limit](docs-site/docs/data-providers/dynamodb.md#atomic-event-store-append-limit).
- **Saga in-memory store registration renamed `UseInMemoryStore()` → `WithInMemoryStore()`.** On the saga builder (`ISagaBuilder`), the in-memory store selection now uses the `With*` configuration verb. **Breaking** — **Migration:** rename `saga.UseInMemoryStore()` → `saga.WithInMemoryStore()`.
- **Saga lifecycle/concurrency options are wired to real enforcement.** Previously validated-but-inert `SagaOptions` (concurrency limit, cleanup, optimistic-concurrency toggle) now reach their enforcement sites, and carved toggles fail loud rather than silently no-op.
- **`AppendResult.FirstEventPosition` is now `long?` (nullable).** The global-stream position returned by an append is `null` for event stores that have no global sequence, rather than a sentinel value that could be mistaken for a real position; `AppendResult.CreateSuccess(long nextExpectedVersion, long? firstEventPosition)` reflects this. **Migration:** callers reading `FirstEventPosition` should treat `null` as "no global position for this store."
- **Avro serializer documentation corrected — no schema evolution (`Excalibur.Dispatch.Serialization.Avro`)** -- the package README, the NuGet package description, and the serialization-providers guide advertised "excellent schema evolution support", but the serializer decodes each payload using the reader type's own schema as **both** the reader and writer schema (no Avro writer-schema resolution) — a writer/reader schema skew raises a deserialization error rather than mis-decoding. The docs now state the reader==writer-schema requirement and point to the Kafka transport's Confluent Schema Registry integration (`UseConfluentSchemaRegistry()`) for registry-based workflows. No code behavior change; true writer-schema-resolution (schema evolution) is tracked as a separate enhancement.
- **Saga: Model B (orchestration) deleted** -- Per, all Model B orchestration infrastructure removed. Only Model A (event-driven choreography) remains. `WithOrchestration()` renamed to `WithCoordination()`. **Breaking change** for consumers using `ISagaOrchestrator`, `ISagaStateStore`, `ISagaDefinition`, `ISagaStep`, `AddExcaliburAdvancedSagas()`, or any Model B types.
- **ISagaTimeout\<TMessage\>** -- New declarative timeout interface (1 method: `HandleTimeoutAsync`). Sagas implement `ISagaTimeout<T>` per timeout type. Coordinator dispatches timeouts before `HandleAsync` with bounded reflection cache.
- **Saga static state eliminated** -- Static `ConcurrentBag` pending registrations replaced with instance-scoped `SagaPendingRegistrations` to prevent test contamination.
- **excalibur-saga template rewritten** -- Template now uses Model A types (`SagaBase<T>`, `ISagaTimeout<T>`) instead of deleted Model B types.
- **InMemorySagaStore registered as default** -- `AddExcaliburSaga()` now registers `InMemorySagaStore` via `TryAddSingleton`, providing zero-config prototyping. Persistent stores override via `TryAdd` precedence.
- **DispatchHealthCheckOptions.IncludeSaga removed** -- Dead property referencing deleted `ISagaMonitoringService`. Health check string constant cleaned up.
- **Dependency bumps** -- `codecov/codecov-action` v6 → v7 (transport-conformance CI workflow); `Microsoft.NET.ILLink.Tasks` 10.0.8 → 10.0.9 (benchmarks lockfile).
- **A3 DI three-pillar naming** -- `AddDispatchAuthorization` → `AddExcaliburAuthorization`, `AddDispatchAdvancedSagas` → `AddExcaliburAdvancedSagas`, `AddDispatchOrchestration` → `AddExcaliburOrchestration`, `AddDispatchHealthChecks` → `AddExcaliburHealthChecks`. Direct renames, no `[Obsolete]` shims. **Breaking change** for consumers calling old method names.
- **IRepository\<TEntity, TKey\>** -- Non-event-sourced CRUD repository abstraction in `Excalibur.Domain`: `GetByIdAsync`, `SaveAsync` (upsert), `DeleteAsync`. Distinct from `IEventSourcedRepository<T,TKey>`.
- **Snapshot.Data byte\[\] → ReadOnlyMemory\<byte\>** -- `ISnapshot.Data` and `Snapshot.Data` changed from `byte[]` to `ReadOnlyMemory<byte>` for improved immutability and zero-copy slicing. `Snapshot.Create()` factory still accepts `byte[]` via implicit conversion. All 8 snapshot store implementations updated. **Breaking change** for custom `ISnapshot` implementations.
- **`ProjectionRebuildService`** narrowed from `public sealed` to `internal sealed` — consumers use `IProjectionRebuildService` interface via DI
- **Projection health checks** are now opt-in via `WithProjectionHealthChecks()` instead of auto-registered — reduces overhead for consumers who don't need health monitoring
- **Templates CI workflow** validating all 8 `dotnet new` templates produce buildable projects
- **DocFX API reference workflow** for automated API documentation generation
- **XUnit `CollectionDefinition`** on `Excalibur.Saga.Tests.StateMachine.*` to serialize shared-state tests (fixes under-parallel-load flakiness)
- **`ElasticIndexMappingBuilder`** + **`IElasticIndexConfiguration`** (in `Excalibur.Data.ElasticSearch`): fluent builder for ES index mappings with per-field type/analyzer/subfield configuration; decouples projection definitions from raw Elastic SDK mapping DSL.
- **`AsyncProjectionProcessingHost`** -- background hosted service for continuous projection processing with cursor tracking, batch processing, and graceful shutdown
- **`SqlServerGlobalStreamQuery`** -- SQL Server implementation for global stream projection queries
- **Projection system rework**: `EventNotificationBroker` enhanced with reflection caching and improved observability; `ProjectionRebuildService` batch rebuild support added; `IProjectionBuilder` simplified; `InMemoryProjectionRegistry` and `InMemoryCursorMapStore` hardened
- **Pagination primitives relocated**: `CursorPageRequest`, `CursorPagedResult`, `PageNavigation`, `PagedResult` moved from `Excalibur.Domain` to `Excalibur.EventSourcing.Abstractions` (event-sourcing is the primary consumer). `Excalibur.Domain.PublicAPI.Shipped.txt` drops the four types; `Excalibur.EventSourcing.Abstractions.PublicAPI.Shipped.txt` adds them. Consumer impact: namespace-only `using` change; no type shape edits. Aligns with Dispatch/Excalibur separation — Domain stays focused on aggregate/entity/value-object primitives.

#### Compliance, auditing and access control

- **Erasure requests and legal holds are now tenant-scoped.** All six stores (SQL Server, PostgreSQL and
  in-memory, for both contracts) derive their tenant term from the ambient tenant context through a single
  derivation point. A caller-supplied `tenantId` is now **ANDed onto** that term rather than replacing it,
  so the argument can only narrow a result and never widen one. Both contracts joined the set
  `AddMultiTenancy()` checks, so a multi-tenant host that registers an unscoped implementation **fails at
  startup** instead of leaking at runtime.
  This closes a case where a tenant-wide legal hold was not consulted **at all** when no tenant was
  supplied — the hold could not be returned by the data-subject query either, so an irreversible erasure
  proceeded past a preservation order with nothing reported.
  Reading and mutating a hold are deliberately asymmetric: a tenant **sees** an estate-wide hold, because
  it blocks that tenant's erasures, but cannot **modify** one. Background sweeps that expire holds and
  drain scheduled erasure requests remain estate-wide by design.
  **Upgrade note:** single-tenant deployments are unaffected and need no migration — the tenant term is
  applied only when multi-tenancy is configured, so existing rows are untouched. If you registered a
  custom `IErasureStore` or `ILegalHoldStore` **and** use `AddMultiTenancy()`, startup will now fail
  unless that store is registered through the tenant-scoped registration path; that failure is the
  intended behaviour and means the store was not honouring the ambient tenant.
  **Not yet verified on PostgreSQL:** the structural fix is in place, but no test runs against a real
  PostgreSQL server to detect a regression there.

- **Compliance erasure stores default `AutoCreateSchema = false`.** The SQL Server and PostgreSQL erasure
  stores now verify their schema exists at startup and fail fast if it is missing, rather than provisioning
  it. Set `AutoCreateSchema = true` to restore automatic creation. If you relied on auto-provisioning,
  provision the tables from the store's own definition or opt back in explicitly.

- **Audit, grant, and key stores expose an opt-in durability gate.** When enabled — and, for key
  durability, whenever compliance encryption is configured — the framework validates at startup that the
  registered store is durable and refuses to boot on a volatile one. Each store's `AllowVolatile…` option
  remains the deliberate way to accept a volatile store for development.

- **Datadog and Splunk audit exporters use the standard HTTP resilience handler.** Both exporters now delegate transient-failure handling to `Microsoft.Extensions.Http.Resilience` (`AddStandardResilienceHandler`) instead of a hand-rolled retry loop, which adds a circuit breaker and a total-request timeout the previous code lacked. Retry behavior is still driven by each exporter's existing retry options.
- **Security auditing masks PII by default.** `AddSecurityAuditing()` now installs a masking/hashing telemetry sanitizer as the **default** (via `TryAdd`), so a security-audit sink never emits raw `UserId`/`SourceIp` out of the box — raw passthrough is now **opt-in only**. Tag values become a stable `sha256:`-prefixed fingerprint (correlates across events without exposing the raw value) and secret-shaped payloads are redacted. For cryptographic protection of low-entropy identifiers, register the keyed sanitizer. **Behavior change:** wiring `AddSecurityAuditing()` alone no longer logs raw PII. See [PII-Safe Telemetry → Security Auditing](docs-site/docs/observability/pii-safe-telemetry.md#security-auditing-safe-by-default).
- **GDPR data-subject identifiers are pseudonymized with a keyed HMAC and a required pepper.** Data-subject hashing now uses `IDataSubjectHasher` (default `HmacDataSubjectHasher`, keyed HMAC-SHA-256) — a one-way, non-reversible pseudonym for match-and-erase, replacing the plain static SHA-256 helper. A secret pepper is **required** and validated at startup (`DataSubjectHashingOptions.Pepper`, ≥ 32 characters; the host fails closed without it), and the hasher is now registered on the standalone `AddLegalHoldService`/`AddDataInventoryService` paths, not only the erasure path. **Migration:** configure `DataSubjectHashingOptions.Pepper` from your secret manager. See [GDPR Erasure → Data-subject hashing](docs-site/docs/compliance/gdpr-erasure.md).
- **`AddComplianceEncryption` collapses to a single fluent builder.** The separate `AddComplianceEncryption(...)` / `AddComplianceEncryption<TKeyManagement>(...)` / `AddComplianceEncryptionWithRotation(...)` overloads are replaced by one builder-based call: `services.AddComplianceEncryption(b => b.WithInMemoryKeyManagement().WithEncryption().WithKeyRotation())` (or `.WithKeyManagement<TProvider>()`). **Breaking** — **Migration:** move the previous overload arguments onto the builder — `WithInMemoryKeyManagement`/`WithKeyManagement<T>` for key management, `WithEncryption` for the AES-GCM options, and `WithKeyRotation` to enable rotation.
- **`DefaultAuditContext` fails closed.** A store failure now propagates `AuditPersistenceException` instead of being masked by a `null`/sentinel return, so audit-trail persistence failures are never silently swallowed (audit is compliance-critical). The `MaxAssertionsPerScope` saturation path remains a deliberate log-and-drop.
- **`VaultOptions` split into focused sub-options (`Excalibur.Compliance.Vault`)** -- to stay within the Microsoft-first ≤10-property budget, detailed HashiCorp Vault settings are grouped into `Auth`, `Keys`, `Retry`, and `Suspension` sub-options (e.g. `options.TransitMountPath` → `options.Keys.TransitMountPath`, `options.AuthMethod` → `options.Auth.AuthMethod`), and a durable key-suspension marker (`Suspension`, persisted to Vault KV) replaces the prior in-memory suspension that did not survive a restart. The `AddVaultKeyManagement(IComplianceVaultBuilder)` fluent builder (`VaultUri`/`TransitMountPath`/`KeyNamePrefix`/`Namespace`/`EnableDetailedTelemetry`/`BindConfiguration`) is unchanged; the grouped sub-options are set via `Configure<VaultOptions>` or `appsettings` binding. **Breaking** for code that set the grouped properties directly. See [Cloud KMS Providers — HashiCorp Vault](docs/security/cloud-kms-providers.md).
- **`IGrantStore.GetAllGrantsAsync` is now default-secure (`Excalibur.A3.Abstractions` + all 7 grant stores)** -- the 2-arg overload now returns **active-only** grants (expired grants excluded from the default read/decision path); pass the new 3-arg `includeExpired: true` overload to retrieve expired grants (e.g. for governance/audit reporting). **Behavior change** — callers that relied on the prior overload returning expired grants must switch to the `includeExpired` overload.
- **Audit-log integrity switched from unkeyed SHA-256 to keyed HMAC-SHA256 (`Excalibur.Data.ElasticSearch`)** -- integrity tags are now `v1:{keyId}:{base64(HMAC)}` and require an `IAuditSigningKeyProvider`; records stamped by a prior build (bare SHA-256) will not verify under the keyed scheme. Verification **fails closed** when the key is unavailable. **Behavior change.**
- **`AddMessageSigning` fails fast at host start without a key provider (`Excalibur.Security`)** -- enabling message signing without a registered `IKeyProvider` now throws `InvalidOperationException` at startup (via `SigningKeyProviderStartupValidator`) instead of a deferred DI resolution failure on first dispatch; the dead `SecureKeyProvider` (which would have silently fabricated a key) is removed. **Behavior change.**
- **Abstractions namespace alignment (Microsoft convention)** -- All 6 non-compliant Abstractions packages now drop `.Abstractions` from CLR namespaces: `Excalibur.Security.Abstractions` → `Excalibur.Security`, `Excalibur.Jobs.Abstractions` → `Excalibur.Jobs`, `Excalibur.A3.Abstractions` → `Excalibur.A3`, `Excalibur.EventSourcing.Abstractions` → `Excalibur.EventSourcing`, `Excalibur.Data.Abstractions` → `Excalibur.Data`, `Excalibur.Dispatch.Abstractions` → `Excalibur.Dispatch`. Assembly/package names unchanged. All 11 Abstractions packages now follow the Microsoft convention. **Breaking change** — consumers must update `using` directives.
- **IErasureService ISP split** -- `ExecuteAsync` removed from the public `IErasureService` interface (now 4 methods). Execution is handled internally by `ErasureSchedulerBackgroundService` via new `internal IErasureExecutor`. Consumers submit requests via `RequestErasureAsync` and monitor via `GetStatusAsync`. **Breaking change** if calling `IErasureService.ExecuteAsync` directly (use the background scheduler instead).
- **Dep currency sweep**: `Serilog` 3→4, `Microsoft.ApplicationInsights` 2→3 (removed deprecated `EnableEventCounterCollectionModule` + `EnableAdaptiveSampling`), `Google.Cloud.Firestore` 3→4, `Medo.Uuid7` 1→3 (byte-layout contract migration), plus `System.Security.Cryptography.Xml` 10.0.6 CVE pin-forward, Testcontainers, Polly, OpenTelemetry, NBomber, FluentMigrator, and ~24 more
- **Test project rename**: 11 test projects under `tests/unit/` + `tests/benchmarks/` renamed from `Excalibur.Dispatch.{AuditLogging*,Compliance*}` to `Excalibur.{AuditLogging*,Compliance*}` matching src-side package rename. 172 namespace updates, 12 `InternalsVisibleTo` updates, 4 transitive `PackageReference` updates, cascade across `.sln` / 6 `.slnf` / manifest / governance / AOT baseline
- **System.Threading.Lock**: adopted.NET 9+ `Lock` type in `InMemoryApiKeyManager` and `LeastLoadedPlacementStrategy` (IDE0330 compliance, dropped pragma)

#### Transports and serialization

- **The `Kind` property was removed from the built-in message types** (`CommandBase`, `JobBase`,
  `NotificationBase`, `QueryBase<TResponse>`, `MemoryMessage`, `CloudEventMessage`, `GenericDispatchMessage`,
  `TimerInfo`). A message's kind is derived from the dispatch interface it implements
  (`IDispatchAction<TResponse>`, `IDispatchEvent`, `IDispatchDocument`). Replace `message.Kind ==
  MessageKinds.Event` with a type check such as `message is IDispatchEvent`.

- **CloudEvents is no longer a transport decorator.** `CloudEventsTransportSender` and `CloudEventsTransportReceiver` are removed; envelope↔CloudEvent mapping is handled by the CloudEvents bridge/middleware configured through `AddCloudEvents(...)`, giving one canonical emit path and per-transport adapters instead of a hand-composed decorator. **Breaking** — **Migration:** remove any `.Use(inner => new CloudEventsTransportSender(inner, ...))` / `CloudEventsTransportReceiver` decorator wiring from the transport pipeline and call `dispatch.AddCloudEvents(...)` instead.
- **The advertised-but-unwired `KafkaMessageBusOptions` type is removed.** It exposed configuration that was never connected to the Kafka transport. **Breaking** — **Migration:** configure the Kafka transport through the live `KafkaProducerOptions` / `KafkaOptions` instead.
- **The inert RabbitMQ "streams" surface was removed.** `IRabbitMqStreamConsumer`, `RabbitMqStreamOptions`, `StreamOffset`, and `AddRabbitMqStreamQueues` registered no working consumer and are dropped. **Breaking** — **Migration:** these types were non-functional; use the standard RabbitMQ queue transport instead.
- **`Use*`→`Add*` rename completed on the remaining service-registration extensions.** Continuing the `Add*`-registers-services standard, these registration methods are renamed: the eight `UseCloudEventsFor{Sqs,Sns,EventBridge,ServiceBus,EventHubs,PubSub,Kafka,RabbitMq}` transport CloudEvents registrations → `AddCloudEventsFor*`, `UseConfluentFormat` → `AddConfluentFormat`, `UseDispatchResilience` → `AddDispatchResilience`, and `UseStrictContextValidation`/`UseLenientContextValidation` → `AddStrictContextValidation`/`AddLenientContextValidation`. The base `UseCloudEvents` (no `For` suffix) is unchanged. **Breaking** — **Migration:** rename the call sites `Use*` → `Add*` (behavior identical).
- **Backoff strategy enums unified onto canonical `BackoffStrategy` (`Excalibur.Dispatch`, transports)** -- the per-transport backoff enums `Excalibur.Dispatch.Transport.RetryDelayStrategy` and `Excalibur.Dispatch.Transport.Google.BackoffType` are **removed** in favor of the single canonical `Excalibur.Dispatch.Resilience.BackoffStrategy`, and the delay math is centralized in a new stateless `ExponentialBackoff.Calculate(int attempt, in BackoffParameters parameters)` helper (with a `BackoffParameters` value type: `BaseDelay`/`MaxDelay`/`Multiplier`/`JitterFactor`/`UseJitter`) consumed by the AWS SQS, Azure, Google Pub/Sub, and Kafka transports. **Breaking** for code referencing the removed enums — **Migration:** replace `RetryDelayStrategy`/`BackoffType` with `BackoffStrategy` (`Fixed`/`Linear`/`Exponential`/`ExponentialWithJitter`); `RetryDelayStrategy.{Fixed,Linear,Exponential}` map by name, and `BackoffType.Constant` → `BackoffStrategy.Fixed`, `BackoffType.DecorrelatedJitter` → `BackoffStrategy.ExponentialWithJitter`.
- **AOT trim/`Requires*` attributes removed from `IEventSerializer` and `IEventSourcedRepository<,>` interfaces (`Excalibur.Dispatch.Abstractions` + `Excalibur.EventSourcing.Abstractions`)** -- the consumer-facing serializer/repository interfaces no longer carry `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`; the unavoidable reflection is ctor-gated inside the concrete reflection serializers (AOT-safe impls stay clean), so consumers calling through the interfaces no longer inherit IL2026/IL3050 warnings. AOT-safety improvement, no runtime behavior change.
- **ES/OpenSearch SDK type leakage removed** -- `IndexConfiguration`, `AliasDefinition`, `AliasOperation` (ElasticSearch + OpenSearch), `IndexTemplateConfiguration`, `ComponentTemplateConfiguration` (OpenSearch) no longer expose SDK types (`IndexSettings`, `TypeMapping`, `Alias`, `QueryContainer`, `AliasAddAction`) on public boundaries. All replaced with `JsonElement?` per. Internal managers deserialize at the implementation boundary. **Breaking change** for consumers directly referencing SDK-typed properties on these models.
- **`CursorEncoder`** (in `Excalibur.EventSourcing.Abstractions`): typed cursor serialization primitive for cursor-based pagination — encode/decode strongly-typed position tokens with tamper-evident HMAC option. Base-64Url wire format; stable across processes.
- **DataProcessing quality hardening**: `DataProcessor`/`DataOrchestrationManager` hardened with structured logging, `CancellationToken` propagation, disposal guards. Added `DataProcessingHealthCheck` + `DataProcessingHealthState` health-check infrastructure. Exception types improved with serialization support. Dapper SQL requests updated.

#### Registration, options and hosting

- **`CircuitBreakerPattern` and `CircuitBreakerFactory` have been removed.** Nothing registered them: the
  only dependency-injection registration of `ICircuitBreakerFactory` was Polly's, so no application could
  resolve this breaker even deliberately. Its one remaining effect was harmful — being named as a concrete,
  non-virtual return type is what prevented the Polly breaker from running at all (see *Fixed*). The
  circuit-breaker contract (`ICircuitBreakerFactory`, `IResiliencePattern`) still ships in the core package;
  the implementation ships in `Excalibur.Dispatch.Resilience.Polly`, matching how the platform separates an
  abstractions package from its implementation. If you referenced either type directly, depend on
  `IResiliencePattern` and add the Polly package.

- **`CircuitBreakerMiddleware` now takes a `TimeProvider`.** It timed its open-duration deadline — the one
  that decides when a half-open probe is admitted — from `DateTimeOffset.UtcNow`, so that recovery path
  could only be exercised by sleeping in real time. It now reads an injected `TimeProvider`, and
  `AddDispatchPipeline` registers the system provider with `TryAdd` so your own clock still wins. You only
  need to change something if you construct the middleware yourself; resolving it from the container
  continues to work unchanged.

- **`AddDefaultDispatchPipelines()` no longer forces strict security.** It now registers a non-strict
  working default (default and event pipelines, no `Required` security middleware) that builds out of the
  box. Call the new **`AddStrictDispatchPipelines()`** for the fail-closed posture that refuses to start
  unless authentication, authorization, and validation are registered.

- **Recurring and scheduled message dispatch now read time through `TimeProvider`.** `RecurringDispatchScheduler` and `ScheduledMessageService` accept an optional `TimeProvider` (defaulting to `TimeProvider.System`), so scheduling decisions can be driven by a test clock (`FakeTimeProvider`) for deterministic tests. Existing registrations and runtime behavior are unchanged.
- **`AuthorizationMiddleware` removed from the `default` pipeline profile (kept in `strict`).** Because profile entries fail-open when they cannot be materialized — silently skipped if their services are unregistered — keeping authorization in `default` meant a consumer who selected `default` without wiring an authorization service got a silent authorization bypass. (That is still how `Optional` entries behave, and every entry in `default` is `Optional`. Entries marked `Required` now fail the build instead; see the profile-criticality entry above.) Authorization is now opt-in. **Migration:** for permission checks, select the `strict` profile (`pipeline.UseProfile("strict")`) or register `AuthorizationMiddleware` explicitly (`pipeline.Use<AuthorizationMiddleware>()`). Handlers that never required authorization are unaffected.
- **The middleware custom-validation contract is renamed `IValidationService` → `IMessageValidationService`.** The Dispatch middleware validation service (`Excalibur.Dispatch.Middleware.Validation`) is renamed to resolve a name collision with the unrelated `Excalibur.Dispatch.Abstractions.Validation.IValidationService`, which caused an ambiguous-reference compile error when both namespaces were imported. `NoOpValidationService` and the `ValidationMiddleware` wiring are updated accordingly. **Breaking** — **Migration:** rename your custom `IValidationService` implementation (and any `services.AddScoped<IValidationService, …>()` registration) to `IMessageValidationService`.
- **Registration collapses to one composition root and the `Add*`/`Use*` verb standard.** `AddDispatch` is now the single registration entry point and the `UseDispatch` alias is **removed**; `Add*` verbs register services (matching `AddLogging`/`AddOptions`) while `Use*` is reserved for pipeline/middleware ordering. **Breaking** — **Migration:** rename `UseDispatch(...)` → `AddDispatch(...)` (behavior is identical). See [Handlers → Registration](docs-site/docs/handlers.md).
- **`UseValidation` is the canonical full registration; the middleware-only overload is renamed `UseValidationMiddleware`.** The two previously-divergent `UseValidation` overloads (one registered validators, one did not) caused an ambiguous-call compile error when both namespaces were imported. `UseValidation()` now always registers validation infrastructure + middleware; `UseValidationMiddleware()` adds only the middleware. **Breaking** — **Migration:** if you relied on the middleware-only behavior, call `UseValidationMiddleware()`.
- **Serverless host providers emit an honest telemetry signal.** AWS Lambda, Azure Functions, and Google Cloud Functions now log (at Information level) that in-process telemetry exporters are in use, replacing a silent no-op behind an advertised-but-inert option — and telemetry never breaks the handler.
- **Distributed circuit breaker uses a windowed failure ratio (`Excalibur.Dispatch.Resilience.Polly`)** -- `DistributedCircuitBreaker` now opens on a **rolling-window** failure ratio gated by minimum throughput (mirroring Polly v8), rather than a lifetime-cumulative count. Three options are now honored: `FailureRatio` (default `0.5`), `MinimumThroughput` (default `10` — minimum attempts within the window before the ratio is evaluated), and `SamplingDuration` (default `30s`). The independent `ConsecutiveFailureThreshold` path is unchanged. **Behavior change** for deployments relying on the prior cumulative semantics. See [Resilience with Polly → Distributed Circuit Breaker](docs-site/docs/operations/resilience-polly.md#distributed-circuit-breaker).
- **`AddDispatchCoreHealthChecks` accepts optional `failureStatus` and `tags`.** The Dispatch-core health-check registration now takes `HealthStatus? failureStatus = null` and `IEnumerable<string>? tags = null`, matching the per-module health-check convention so a consumer can classify severity and filter checks by tag.
- **Result caching is enabled by the `configure` call (`Excalibur.Dispatch.Caching`).** Calling the caching `configure` builder now means "enable caching" — the default `IResultCache` wiring activates when you opt in through the builder, rather than requiring a separate enable flag. Two inert `CacheOptions` properties that were never wired (`UseSlidingExpiration`, `EnableCompression`) have been **removed** rather than left as no-ops. **Breaking** — **Migration:** delete any assignment to these properties; sliding expiration/compression were not in effect.
- **`PollyRetryPolicyFactory.Create` builds a Polly v8 `ResiliencePipeline` from `MessageBusOptions`.** The retry factory targets the current Polly v8 resilience-pipeline API. See [Resilience with Polly](docs-site/docs/operations/resilience-polly.md).
- **`ICacheKeyBuilder.CreateKey` now returns `string?` (`Excalibur.Dispatch.Caching`)** -- the return type changed from `string` to nullable `string?`. A `null` result is the documented "do not cache" signal: the caching middleware bypasses the cache and invokes the handler for that request. Implementations **must be infallible** — return `null` rather than throwing when a key cannot be derived. `DefaultCacheKeyBuilder` follows this contract. **Breaking change** for custom `ICacheKeyBuilder` implementations — update the signature to `string? CreateKey(IDispatchAction, IMessageContext)` and return `null` instead of throwing on a "cannot derive a key" condition.
- **CDC table config unified** -- `DatabaseOptions.CaptureInstances` (`string[]`) replaced with `Tables` (`Collection<CdcTableConfig>`). The config-driven Quartz `CdcJob` path (`Jobs:CdcJob:DatabaseConfigs[].Tables`) and the builder/background path now share a single table model, fixing a silent handler mismatch where the config path could not map a capture instance to its logical table name. `CdcJob` logs a fail-fast warning (`JobsEventId.CdcJobNoTablesConfigured = 147204`) when a database has no tables configured. Dead `CdcDefaultCaptureInstances` removed. **Breaking change** — consumers binding `CaptureInstances` must migrate to `Tables` (each entry needs an explicit `TableName`; `CaptureInstance` optional). See `docs/patterns/cdc.md` Option 2b.
- **ServerlessHostOptions ISP split** -- Removed nested `AwsLambda`, `AzureFunctions`, `GoogleCloudFunctions` properties from `ServerlessHostOptions`. Per-platform options now registered independently via `IOptions<AwsLambdaOptions>`, `IOptions<AzureFunctionsOptions>`, `IOptions<GoogleCloudFunctionsOptions>` when calling `AddAwsLambdaHosting()`/`AddAzureFunctionsHosting()`/`AddGoogleCloudFunctionsHosting()`. `ServerlessHostOptions` retains only 6 shared cross-cutting properties. **Breaking change** for consumers accessing nested platform properties.
- **DI naming convention doc fix** -- Removed stale "Known Violations" table and `[Obsolete]` references from `docs/architecture/di-naming-convention.md`.
- **Swashbuckle 6→10 migration** -- `SwaggerGenOptionsExtensions` updated for Microsoft.OpenApi v2 API (`OpenApiSchema` constructor changes). Package reference updated in `Directory.Packages.props`.
- **CdcJobQuartz sample composition** -- Consolidated 3 separate registration calls (1×`AddDispatch` + 2×`AddExcalibur`) into single `AddExcalibur` root with `ScanAssemblies()`, `AddJobs()`, `AddEventSourcing()` chained.
- **DelegatingPersistenceProvider** -- Abstract decorator base class following Microsoft `DelegatingHandler` pattern. All methods virtual, forwarding to `Inner`. Paired with `PersistenceProviderBuilder` (sealed, `ChatClientBuilder` pattern) for fluent `Use()` + `Build()` composition.
- **DataProcessing assembly scanners** -- `AddProcessorsFromAssembly` and `AddRecordHandlersFromAssembly` extension methods on `IDataProcessingBuilder`. AOT-annotated with `[RequiresUnreferencedCode]`; explicit `AddProcessor<T>` / `AddRecordHandler<THandler,TRecord>` available as AOT-safe alternatives.
- **Serverless host provider cleanup** -- AWS Lambda, Azure Functions, and Google Cloud Functions host providers now consistently emit `LogLevel.Warning` stubs for telemetry options without platform SDK integration. Dead stub methods (`ConfigureXRayTracing`, `ConfigureLambdaMetrics`, `ConfigureGoogleCloudTracing`, `ConfigureGoogleCloudMetrics`) removed.
- **AddDispatchInstrumentation()** unified OTel entry point -- registers all 18 meters + 26 ActivitySources in one call, with auto-wire via `AddDispatchPipeline()`
- **Excalibur.Dispatch.Analyzers** package with 6 diagnostic rules (DISP101-DISP106): DI namespace enforcement, extension class naming, CancellationToken interface conventions, namespace segment validation, ConfigureAwait enforcement, blocking call detection
- **`DispatchActionExtensionGenerator`** source generator -- emits per-action strongly-typed extension methods when `EnableTypedDispatchExtensions()` is opted in via `DispatchBuilder`.
- **`HandlerRegistrySourceGenerator`** -- source-generated `AddDiscoveredHandlers()` extension for fully AOT-safe handler registration. Zero reflection, replaces `HandlerRegistryBootstrapper` and `HandlerRegistryExtensions`.
- **CDC SqlServer decomposition**: monolithic `CdcProcessor` decomposed into focused collaborators (`CdcChangeDetector`, `CdcChangeApplier`, `CdcCheckpointManager`, `CdcRepository`). `DataChangeEvent`/`DataChangeExtensions` hardened, `CdcRecoveryOptions` validation added, dead `DatabaseOptions`/`IDatabaseOptions` removed. PublicAPI baselines updated.
- Options validation error messages now include type names and config section guidance
- **Security folder refactor**: 14 root files organized into `/CredentialStores/`, `/EventStores/`, `/Middleware/` with matching sub-namespaces; 3 DI-extension classes consolidated

#### Dispatch pipeline, resilience and telemetry

- **`PipelineProfile.CreateStrictProfile()` and `CreateInternalEventProfile()` have been removed.** Both
  factories returned a profile whose name announced a security posture the returned object did not
  configure — a "strict" profile that enabled nothing strict. A profile that misdescribes its own
  middleware is worse than no profile, because it is selected precisely by hosts trying to be careful.
  Build the profile explicitly, or select one whose declared middleware is enforced (see the pipeline
  profile documentation).

- **ASP.NET Core dispatch helpers now support value-type responses.** The `where TResponse : class` generic constraint has been relaxed on the minimal-API dispatch endpoints (`DispatchPostAction`/`DispatchGetAction`) and the controller dispatch extensions, so a message handler returning a value type (e.g. `Guid`, `int`) can be wired directly to an HTTP endpoint. Previously only reference-type responses compiled.
- **Nested dispatch is now automatic — `DispatchChildAsync` is removed.** The context-free `DispatchAsync(message, ct)` now establishes the causal chain by itself: called from within a handler (an ambient context exists) it dispatches a **child** — a fresh `MessageId` with `CausationId` set to the parent's message id, propagating correlation, identity, and routing — mirroring `Activity`/OpenTelemetry `StartActivity`; called at the top level it creates a fresh root context. **Breaking** — **Migration:** replace `dispatcher.DispatchChildAsync(msg, ct)` with `dispatcher.DispatchAsync(msg, ct)`. To deliberately reuse the parent context instead of childing, pass it explicitly to the `DispatchAsync(message, context, ct)` overload.
- **`DefaultRetryPolicy` retries transient failures only (`Excalibur.Dispatch`)** -- when no explicit `RetriableExceptions`/`NonRetriableExceptions` filter matches, the zero-dependency `DefaultRetryPolicy` now defers the retry-vs-abandon decision to the shared `IMessageFailureClassifier` and **retries only failures it classifies as `Transient`**. Permanent-classified exceptions — the `ArgumentException` family (incl. `ArgumentNullException`/`ArgumentOutOfRangeException`), `ValidationException`, `NotSupportedException`/`NotImplementedException`, `UnauthorizedAccessException`/`AuthenticationException`/`ForbiddenException`, and configuration/contract-version errors — are **no longer retried**; they fail fast instead of being retried to the attempt cap (a permanent failure can never succeed on a later attempt, so retrying it only delayed the inevitable throw). Cancellation is still never retried, and an explicitly configured `RetriableExceptions`/`NonRetriableExceptions` allow/deny list continues to take precedence unchanged. **Behavior change.**
- **CDC performance optimization** -- Batch checkpoint writes per-table instead of per-event, adaptive polling skips delay when work found, `CdcDefaultConsumerBatchSize` increased from 10 to 50, pre-computed column filter and shared `DataTypes` dictionary in `CdcRepository.FetchChangesAsync`, cached Polly policy per batch. `ICdcRepository.FetchChangesAsync` now accepts `fromLsn` + `toLsn` range parameters (callers should pass `fromLsn == toLsn` for point queries). `CdcRow.DataTypes` changed from `Dictionary<string, Type>` to `IReadOnlyDictionary<string, Type>`. **Breaking change** for consumers calling `FetchChangesAsync` directly or accessing `CdcRow.DataTypes` as mutable.
- **Typed dispatch** -- `IDispatcher.DispatchAsync<TResponse>(IDispatchAction<TResponse>)` overloads that infer `TResponse` from the action parameter type, eliminating explicit dual type arguments at the call site. Includes context-free, explicit-context, and `DispatchChildAsync` variants. Backed by `TypedDispatchDelegateCache` for zero-alloc hot-path dispatch.

#### Providers and schemas

- **`ElasticSearchCursorHelper.ToCursorResult` signature** -- third parameter changed from `bool reverseItems` to `Excalibur.EventSourcing.PageNavigation navigation`; the helper derives reverse internally and assigns forward/backward cursors from the displayed boundary items. **Breaking change** — callers pass the navigation direction and must size queries via `ApplyCursorPaging` (or `Size(pageSize + 1)`) instead of `Size(pageSize)`.
- **CDC ISP two-tier hierarchy** -- New `ICdcProcessor<TEvent>` (batch, 1 method) and `ICdcStreamProcessor<TEvent, TPosition>` (streaming, 3 methods) base interfaces in `Excalibur.Cdc`. All 7 CDC providers (CosmosDB, MongoDB, Postgres, DynamoDB, Firestore, SqlServer, InMemory) converted to marker interfaces inheriting the appropriate base. Compile-time safety: injecting a poll-only provider where streaming is required now fails at compile time. **Breaking change** -- provider interfaces no longer declare methods directly; consumers must code against the base interfaces or the provider marker.
- **DataProcessing: cursor-based paging replaces offset-based paging** -- `IRecordFetcher<T>.FetchBatchAsync` now accepts `string? cursor` (opaque token) instead of `long skip`, returning `CursorFetchResult<TRecord>` with the next cursor. `IDataProcessor.RunAsync` accepts a `string? processedCursor` for crash-safe resume. Dual-cursor tracking separates transient fetch position from durable processed checkpoint. SQL schema adds `FetchCursor`/`ProcessedCursor` columns with `COALESCE` preservation. **Breaking change** — all `DataProcessor<T>` implementations must update their `FetchBatchAsync` override signature.
- ** §D7.1**: canonical `Store` / `Provider` / `Manager` / `Operations` domain-role suffix taxonomy formalized with selection rule (naming-test then shape-test) and the- 14-seam precedent table
- **`ElasticSearchCursorHelper`** (in `Excalibur.Data.ElasticSearch`): opinionated cursor helper for ES-backed paginated queries; pairs with `CursorEncoder` for end-to-end cursor pagination.

#### Other contract changes

- **`IColdEventStore.WriteAsync` now returns the durable watermark instead of `Task`.** It returns the
  highest version whose entire prefix is durably committed in cold storage, and the archive service deletes
  hot events only up to that value — so a partial or deferred cold write now bounds hot deletion rather than
  destroying the only remaining copy of not-yet-archived events. An empty batch returns `-1`. This is a
  breaking change for anyone implementing `IColdEventStore`: return the submitted maximum **only after** the
  storage receipt confirms durability, never before.

- **Elastic IndexTemplate SDK-type hide** -- `IndexTemplateConfiguration.Template` (`IndexSettings`) and `Mappings` (`TypeMapping`) replaced with opaque `SettingsJson` and `MappingsJson` (`JsonElement?`). Same for `ComponentTemplateConfiguration`. SDK types confined to `Internal/` adapter layer. **Breaking change** for consumers directly setting `Template`/`Mappings` properties.
- **ExcaliburHeaderNames + Cultures moved** -- Moved from `Excalibur.Domain` to `Excalibur.Application`. These are HTTP infrastructure concerns, not domain model types. Consumer `using` statements must update. A3 consumers use type aliases to avoid namespace collision with `ApplicationContext`.
- **CDC method renames** -- `ProcessCdcChangesAsync` → `ProcessBatchAsync` (SqlServer), `ProcessChangesAsync` → `ProcessBatchAsync` (InMemory) for unified contract consistency.
- **ISystemLoadMonitor CancellationToken** -- `GetCurrentLoadAsync()` now requires a `CancellationToken` parameter per.NET convention. **Breaking change** for `ISystemLoadMonitor` implementors.
- **Coverage threshold enforcement** -- quality gates now fail (not just report) below 65% combined coverage
- **Dependency-update commit hygiene**: a documented policy for how dependency bumps are committed (patch versions grouped, each minor version its own commit, a stated rationale required for a major) -- applies to every dependency update going forward
- **MinimalWiringConformanceTestKit.IgnoredDescriptorPredicates** hook for upstream-SDK non-idempotence scenarios
- **Windows AOT publish prerequisites** section in `docs/architecture/aot-compatibility.md` -- documents MSVC Build Tools + Windows 11 SDK requirement
- **`docs-site/docs/data-access/pagination.md`**: consumer guide for cursor-vs-offset pagination, including ES-specific recipes.
- **`docs-site/docs/data-access/data-request.md`**: consumer guide for IDataRequest usage patterns
- **AOT suppression baseline refreshed** after source-generator, handler, CDC, and data-processing infrastructure changes
- **.NET 10 dependency bump**: `Microsoft.Extensions.*` and `System.*` packages updated from 10.0.6 → 10.0.7
- **Money value object: ISO 4217 currency separation**. `Money` constructor now accepts `string currencyCode` (ISO 4217 — "USD", "EUR", "GBP") as the primary identifier. Previous `cultureName` parameter is removed — culture is a display concern handled by `ToString(CultureInfo)`. Follows the pattern used by `java.util.Currency` + `NumberFormat` and NodaMoney. Multi-currency applications can now correctly represent currency identity independent of user locale. Breaking API change; consumers update from `new Money(100, "en-US")` to `new Money(100, "USD")`. `MoneyTypeHandler` and `NullableMoneyTypeHandler` (SqlServer) updated accordingly.
- **CS1591 XML documentation** now enforced on all shipping packages at build time; suppression moved to non-shipping code only
- **IndexTemplateDescriptor.Metadata**: SDK-type hide -- `IReadOnlyDictionary<string, object?>?` → `IReadOnlyDictionary<string, string>?` (projects via `.ToString()` in internal adapter)
- **`field` keyword (C# 13) suggestion enabled** (`IDE0370` severity: `suggestion`)
- **Security folder/namespace consolidation**. Resolved criterion #4 violation: 6 credential types in `/Configuration/` now match their folder namespace; duplicate credential-store locations consolidated to a single canonical home.
- **NServiceBus added to comparative benchmark suite**. New `NServiceBusComparisonBenchmarks` class mirroring existing MediatR/Wolverine/MassTransit comparison shape. Wired into `eng/run-comparative-benchmarks.ps1`.
- **Comparative benchmark script coverage completed**. `eng/run-comparative-benchmarks.ps1` filter + expected-reports arrays now cover all benchmark classes including `RoutingFirstParityBenchmarks`.
- **Benchmark dependencies refreshed**: MediatR 12.2.0→12.5.0, MassTransit 8.4.1→8.5.9, WolverineFx 5.2.0→5.31.1 (latest pre-commercial versions; benchmark-only, no shipping-package impact). Full 9-class comparative rerun on updated deps. See `docs/performance/competitor-benchmarks.md` for licensing context.

### Removed

- **`ResilientElasticsearchClient` and `MonitoredResilientElasticsearchClient` are no longer public.** Both
  are implementation behind `IResilientElasticsearchClient`, which is unchanged and remains the supported
  way to depend on this behaviour. If you referenced either concrete type, depend on the interface. This is
  a binary-breaking removal, made deliberately while the API is still unfrozen; after the stable release it
  would have been reserved for a new major line.

- **The outbox cleanup builder and its retention settings.** No store read the values. A validator
  range-checked them, the documentation taught them, and a sample configured them, so the surface
  looked complete from every angle except the one that mattered. Configuring retention through this
  builder never changed what was retained, so it has been removed rather than documented: 13 public
  API entries are gone from the baseline. Provider-level retention that is genuinely wired is
  unaffected — five outbox providers expire delivered entries natively, and those paths still work.
  Consumers who set these values were not getting the behaviour they configured; see the per-provider
  retention table for what each provider actually does.

- **`ILeadershipToken`.** The abstraction (and its internal Redis implementation) had no production construction path — nothing ever created one — and has been removed.
- **`AggregateId` and `Version` have been removed from `IDomainEvent` / `DomainEvent`** (no compatibility shim). A domain event now models only its own business data; stream identity and position are persistence facts owned by the event store, not properties of the message contract. The aggregate id is supplied to the store as an explicit parameter (`AppendAsync`/`LoadAsync(aggregateId, aggregateType, …)`), and the stream version is assigned by the store at append time and surfaced on the replay envelope (`HistoricEvent.Version` / `StoredEvent.Version`) — never read from the event payload. `IDomainEvent` now exposes `EventId`, `OccurredAt`, `EventType`, `Metadata`, `CorrelationId`, and `CausationId`. **Migration:** delete any `public override string AggregateId => …;` and `Version` members from your event records — they no longer exist to override; put the aggregate's identity in the event's own business property (e.g. `OrderId`). Replace reads of `evt.AggregateId` / `evt.Version` with the event's own id or the store-supplied version (from `HistoricEvent` during replay). A custom event store must assign each event's version itself rather than reading it from the event. See [Domain Events](docs-site/docs/event-sourcing/domain-events.md).
- **The separate circuit-breaker / dead-letter metrics registration classes have been removed** (no compatibility shim). The advertised-but-unemitting `CircuitBreakerMetrics`/`DeadLetterQueueMetrics` facade (and its `AddCircuitBreakerMetrics()`/`AddDeadLetterQueueMetrics()` registration) is gone; circuit-breaker and dead-letter telemetry are now emitted directly by the core middleware meters (`Excalibur.Dispatch.CircuitBreakerMiddleware` and `Excalibur.Dispatch.PoisonMessage.Middleware`), requiring no opt-in observability service — subscribe via `AddDispatchInstrumentation()`. Unwired AWS SQS dead-letter scaffolding was likewise removed; SQS uses its native redrive policy. See [Metrics Reference](docs-site/docs/observability/metrics-reference.md).
- **Azure Storage Queues receive operations that were advertised but never wired have been removed** (no compatibility shim). Only the non-functional receive trio was cut so the transport surface reflects what actually runs; the send path is unaffected.

- **Hand-rolled primitives that duplicated a .NET / first-party equivalent have been deleted** (no compatibility shim). Switch to the named replacement; each removed type had no working consumer wiring left:
  - `ICacheProvider` — custom cache backends now implement the standard `IDistributedCache` (`Microsoft.Extensions.Caching.Distributed`), and cache invalidation from handlers uses `ICacheInvalidationService` or `HybridCache` directly. See [Caching → Cache Providers](docs-site/docs/performance/caching.md).
  - The bespoke two-phase-commit coordinator (`IDistributedTransactionCoordinator`) — use `System.Transactions`, or the outbox / saga patterns for cross-store consistency. The remaining dead 2PC value types (`DistributedTransactionException`, `DistributedTransactionOptions`) are removed with it.
  - `PersistenceOptionsMonitor` / `IPersistenceOptionsMonitor` — the custom options-monitor abstraction had no live consumer; depend on the standard `Microsoft.Extensions.Options.IOptionsMonitor<T>` instead.
  - The unwired data-provider circuit-breaker family (`IDataProviderCircuitBreaker` and the `CircuitBreakerDataProvider` decorator) — use the standard resilience pipeline (`Microsoft.Extensions.Resilience` / Polly v8).
  - `AsyncFactoryHostedService` — perform async initialization directly in `IHostedService.StartAsync`.

- **Runtime-inapplicable serverless deploy-plane options removed** (no compatibility shim): `AwsLambdaOptions`, `AzureFunctionsOptions`, and `GoogleCloudFunctionsOptions`. These configured deploy-plane concerns — runtime version, provisioned/reserved concurrency, min/max instances, package type, ingress settings, VPC connector — that the messaging runtime never reads. **Migration:** move those settings to your infrastructure-as-code (SAM/CDK/Terraform/gcloud) or the cloud console, where they belong. Runtime host behavior stays on `ServerlessHostOptions` (`EnableColdStartOptimization`, `ExecutionTimeout`, `MemoryLimitMB`, `Telemetry`, `PreferredPlatform`, `EnvironmentVariables`), configured via the `Add{Aws,Azure,GoogleCloud}...Serverless(options => …)` overload as before. The `Add…Serverless` registration methods are unchanged apart from dropping the removed per-platform `configureOptions` block.
- **SqlServer-specific ICdcProcessor deleted** -- Replaced by `ISqlServerCdcProcessor` marker interface extending the new generic `ICdcProcessor<T>`.
- **Duplicate CDC provider method declarations** -- 200+ lines of duplicated interface method declarations across 6 CDC providers eliminated by inheritance from base interfaces.
- **Authorization RequestProvider layer deleted** -- 36 legacy `RequestProvider` files removed from `Excalibur.Data.SqlServer` and `Excalibur.Data.Postgres`. SQL is now inlined directly into Store implementations (`SqlServerGrantStore`, `SqlServerActivityGroupStore`, `PostgresGrantStore`, `PostgresActivityGroupStore`). The Store pattern (`IGrantStore`, `IActivityGroupStore`) was already the public contract; RequestProviders were never DI-registered or consumer-accessible. ~98 `PublicAPI.Shipped.txt` entries removed. No functional changes.
- **Dead projection code removed**: `CursorPageRequest` (relocated to cursor pagination), `DirtyCheckingMode`, `IMultiStreamProjectionBuilder`, `MultiStreamProjectionBuilder` -- superseded by simplified projection builder API
- **5 dead source generators** deleted: `HandlerActivationGenerator`, `HandlerInvocationGenerator`, `MessageFactorySourceGenerator`, `MessageTypeRegistrySourceGenerator`, `ZeroAllocationHandlerInvokerGenerator` — all were unused/superseded by `HandlerRegistrySourceGenerator` and `HandlerInvokerSourceGenerator`
- **Handler infrastructure simplified** (-1,626 lines): extracted `HandlerActivatorRegistry` and `ResultFactoryRegistry` with thread-safe public APIs for AOT source-gen integration; `HandlerInvoker`/`HandlerActivator` internals consolidated

### Fixed

#### Delivery — outbox, inbox and deduplication

- **A Cosmos DB test suite reported fourteen passes while executing nothing, and nothing could detect
  it.** The event-store telemetry suite suppressed itself on Linux CI runners via an environment
  override that was never set anywhere, and both of our CI paths are Linux. It therefore ran on no
  runner at all, in the one job whose own documentation calls it the only place the Cosmos provider is
  exercised. This did not merely go unnoticed — it was undetectable: a dynamically skipped test is
  recorded in the results file as executed and passed with zero not-executed, so every counter-based
  check, including comparing executed against expected, was satisfied by a run that executed nothing.
  The suppression is removed. In CI an unavailable emulator now fails the suite with a named
  diagnostic rather than skipping it, while outside CI it still skips so that a developer without a
  container runtime does not get a spurious failure. That decision is a pure function of the
  environment values passed into it, locked by a test that compiles the same source the suite uses
  rather than a restatement of it. Detection no longer depends on counting: the suites append a record
  only on the path where the emulator was genuinely reached, and a new check refuses the job when a run
  reports success having produced none — a signal a skip cannot fabricate. It is wired in both
  directions, so the per-change path, which deliberately excludes these tests, refuses if one ever
  executes there. **We have not yet published a run in which these fourteen tests executed and passed**;
  the removed suppression claimed they were unstable, and that claim is now testable rather than
  assumed.

- **The compliance evidence collector reported control coverage it had not measured.** If you run
  `eng/compliance/collect-evidence.sh`, its output changes. Every compliance figure in the generated
  `MANIFEST.json` was a constant written into the document template — 14 of 14 FedRAMP controls
  documented, 80 GDPR conformance tests, 17 SOC 2 controls, 12 HIPAA technical controls — so no input
  could make any of them print anything else. Only the file counts were computed, and a run that
  downloaded no artifacts at all still asserted complete control documentation: the same document could
  state `TestResults: 0` and `ControlsDocumented: 14`. The generated `README.md` repeated the claim as
  "14/14 (100% complete)". These packages are assembled to be handed to an auditor, so the figures now
  come from the evidence in the package or are not stated at all.
  What changed for you, concretely. `ControlsDocumented` now counts in-scope controls whose every mapped
  evidence category has at least one collected file, so an empty package reports zero and a full one
  reports a real number that is normally well below the total — controls substantiated by documentation,
  configuration or a business process are mapped so that they can never be counted from a download, and
  the manifest names them. Control identifiers and their evidence categories are read from
  `eng/compliance/control-evidence-map.tsv`; editing that file changes the reported numbers, which is the
  intent. `ConformanceTests`, and the other figures with no derivation behind them, are gone rather than
  recomputed. A missing evidence directory is now reported as `null` with a stated reason and the script
  exits 2, instead of being counted as zero with the error discarded — "we found none" and "we never
  looked" are different facts and only one of them is a measurement. The audit-log sample the script
  writes on every run is now named `sample-audit-logs.template.json` and is excluded from every count, so
  a blank form cannot substantiate a control. The manifest carries `ManifestStatus` and `RefusalReasons`;
  read them before submitting a package. The PowerShell collector, `collect-evidence.ps1`, still contains
  the original hardcoded figures and has not been repaired.

- **Enabling encryption or telemetry on a document-store inbox silently weakened its delivery guarantee.**
  The inbox pipeline reserves its strongest path — the handler and the processed-mark committing together
  inside one provider-native transaction — for stores that advertise it, and it looks for that capability on
  the outermost store it is given. The encrypting and telemetry decorators did not carry the capability
  forward, so a decorated Cosmos DB or MongoDB inbox was no longer recognised and quietly fell back to
  at-least-once redelivery. Nothing failed and nothing was logged; the only symptom was a handler running
  more than once for a message you expected to be processed exactly once. Both decorators now forward the
  capability and report it based on what the store underneath them actually supports, so wrapping a store no
  longer changes its guarantee. A store that deliberately declines the atomic contract — such as a Cosmos DB
  container configured without the shared partition key its transactional batch requires — is still reported
  honestly rather than re-advertised as atomic. If you enabled inbox encryption or telemetry on a document
  store, your handlers were running under at-least-once delivery and needed to be idempotent; after this
  release they run under the guarantee the store advertises.

- **The dead-letter queue's operator paths could not reach another tenant's entries.** The queue is an
  operator surface whose inspection, replay and purge are documented as estate-wide, but the scope every
  entry point resolved was never "no scope": an absent tenant context mapped to the untenanted
  partition, which matches only entries carrying the sentinel. An operator inspecting or replaying a
  tenant's dead letter got "not found". Estate-wide access now works as documented. This does not widen
  a multi-tenant deployment -- a host with tenancy registered still resolves a real tenant and stays
  scoped, and one whose context resolves nothing still fails closed; only a host with no tenant context
  changes, and there every entry carries the untenanted sentinel anyway, so the same rows are selected.

- **Elasticsearch inbox cleanup deleted entries it should have kept.** It filtered on age alone, so it
  removed `Failed` entries -- dropping the record of work still needing attention -- and `Pending`
  ones, dropping the deduplication record so the message would be processed again on redelivery, which
  is the one thing an inbox exists to prevent. It also keyed on `ReceivedAt` rather than `ProcessedAt`,
  so a long-running or recently-retried entry was deleted purely for having arrived early. Cleanup now
  removes only processed entries, past their processed time, as the SQL providers already did.

- **The documented SQL Server CDC idempotency schema was missing a column the filter writes, and its
  primary key was wrong.** The published `CREATE TABLE` for the processed-events table declared
  `TableName`, `Lsn`, `SeqVal` and `ProcessedAt`, keyed on the first three. The filter writes and
  dedupes on `ConsumerId`, which the schema did not declare at all, so a table created from the
  documentation failed on the first processed event with `Invalid column name 'ConsumerId'`. The key
  mattered as much as the column: `ConsumerId` scopes the dedupe namespace to one consumer, and without
  it in the key the first consumer to process a change marks it done for every other consumer of that
  table — the others then skip a change they never saw, silently. That is the multi-instance
  configuration the same page recommends. The documented schema now declares the column and includes it
  in the key.
  **If you created this table from an earlier version of the documentation, alter it before upgrading:**
  add the `ConsumerId` column and rebuild the primary key to include it. A table created by hand without
  the column has never successfully recorded a processed event; one created with the column but keyed
  only on `(TableName, Lsn, SeqVal)` may have suppressed changes for every consumer after the first, and
  those changes will not be re-delivered by fixing the key alone.

- **The SQL Server outbox no longer reports completed messages as still sending.** Marking a message
  sent left its lease columns populated, while the statistics query counts in-flight work as any leased
  row without regard to status. Every message ever sent therefore stayed in that count permanently, so
  the sending total grew without bound for the life of the table and never returned to zero. Sending now
  releases the lease, and the count reflects work actually in flight.

- **Tenant key columns in the shipped schemas now pin a binary collation.** SQL Server's default
  server collation is case-insensitive, so `Acme` and `acme` resolved to one row set in the database
  while the framework compared tenant identity case-sensitively in .NET. The two layers disagreed and
  the storage layer was the permissive one, which means a tenant-scoped lookup could return another
  tenant's rows. The schema scripts and the SQL examples in the documentation and samples now declare
  these columns `COLLATE Latin1_General_BIN2`, matching the comparison the framework performs.
  Oracle expresses this differently — a column-level `COLLATE` is not portable there and would fail
  the install on a standard configuration — so Oracle is handled at the session level instead.
  The upgrade scripts remediate existing databases as well as fresh installations. They key on the
  column's actual collation rather than on whether the column exists or is nullable, because a column
  can be present, `NOT NULL`, fully migrated, and still carry the wrong collation — an earlier form of
  these guards skipped exactly the already-multi-tenant databases where a cross-tenant match is
  possible. Re-running a script against an already-correct database changes nothing. Four tables are
  covered: `OutboxMessages`, `OutboxMessageTransports`, `DeadLetterQueue`, and `inbox_messages`.

- **The outbox sample's schema now creates the `OutboxFence` table.** The drain names it
  unconditionally, so a consumer who followed the sample verbatim built a schema that failed on the
  first drain — including on a single instance, where nothing suggests a fence is involved.

- **Outbox retention is documented per provider instead of as one claim about all of them.** The
  pages described retention as unbounded by default, including in an erasure context; five of eleven
  providers expire delivered entries natively. A reader could have built a deletion mechanism they
  did not need, or described their own retention posture inaccurately.

- **A dead-letter warning that told consumers their reads were not tenant-scoped has been removed.**
  The reads are scoped. The warning instructed readers not to expose either interface to a tenant,
  which was false and more damaging than the gap it originally described.

- **The inbox and its processor no longer advertise exactly-once delivery.** The XML documentation
  that ships in the package promised exactly-once while the subsystem's guarantee contract states
  at-least-once. A consumer reading IntelliSense at the moment they decide whether their handler
  needs to be idempotent was being told it did not. It does.

- **Crypto-shred documentation now matches what the decorators implement.** The markers promised
  per-subject shredding; the decorators use a single default context. The claim is scoped to what
  the type can actually express.

- **Dead-letter stores kept message bodies with no tenant concept at all.** The poison-message store family
  paralleled `IDeadLetterQueue` but had no tenant term, so failed-message payloads were readable across
  tenants. All three implementations and their registration paths now scope by tenant, and the tenant
  context is supplied by the DI factories rather than at the call site, so a consumer cannot present an
  unwired store as a tenant-scoped one. The conformance kit asserts both directions — a scoped read does not
  observe another tenant's entry, and does still return its own — so a store that returns nothing to anybody
  cannot pass.

- **The outbox was documented as exactly-once; it is at-least-once.** Six consumer-facing pages described a
  delivery guarantee the implementation does not provide, contradicting the subsystem's own architecture
  contract. A message may be delivered more than once, the duplicate window is bounded by the retry floor,
  and handlers must be idempotent. Documentation describing exactly-once *processing* via inbox or
  idempotent-consumer dedupe is unchanged and remains accurate.

- **Recording a data-breach notification no longer claims subjects were notified when nothing was sent.**
  The built-in `IBreachNotificationService` records breach state and has **no notification transport** — it
  cannot deliver anything to anyone. It nevertheless set the breach status to "subjects notified", stamped
  the notification timestamp, and logged a successful send. That value then flows into the compliance
  evidence a customer hands to an auditor, so the framework was manufacturing an attestation that a GDPR
  Article 34 obligation had been discharged when no subject had been contacted. `NotifyAffectedSubjectsAsync`
  now **throws** rather than record a delivery it did not perform, and when `AutoNotify` is enabled the same
  refusal is raised from `ReportBreachAsync` — but only *after* the breach and its Article 33 deadline have
  been persisted, so the report survives and only the false claim is lost. Register an
  `IBreachNotificationService` implementation that performs real delivery, or disable `AutoNotify`.

- **Outbox retention cleanup now declares that it deletes across every tenant.** `CleanupSentMessagesAsync`
  was a range delete over the tenant-bearing outbox table, running under a store exemption that justifies
  global reach for statements addressing a globally-unique id — but this statement addresses no id at all,
  so it had inherited an exemption that never covered its shape. Retention sweeping *is* definitionally an
  operator-wide operation, so the behavior was correct; its undeclared globality was not. **Renamed to
  `CleanupAllTenantsSentMessagesAsync`** (and the bulk-cleanup sibling likewise) across the interface, all
  eight provider stores, the bulk-cleanup adapter, and the conformance kit, so a caller cannot reach
  cross-tenant deletion without naming it.

- **A host registering leader election could resolve nothing and drain its outbox unfenced.** The
  standalone Postgres and SQL Server registrations added `ILeaderElection` only under a service key, but
  consumers of a single leader election — including the outbox leader gate — resolve `ILeaderElection`
  directly, and a keyed registration does not satisfy an unkeyed request. The result was no leader gate
  at all, so an outbox drain proceeded without one.
  Both providers now also register the interface unkeyed, via `TryAdd` so a consumer's own registration
  still wins.

- **Selecting the `strict` pipeline profile no longer builds a pipeline with its security middleware silently missing.** A profile declared its middleware as bare types, with no way to say that an entry must be present, so every profile-sourced entry was optional by construction: if it could not be created it was skipped with a debug-level log and the pipeline reported success. A host that selected `strict` — the profile intended for external and partner input — without registering the services those middleware depend on built a pipeline **without authentication or authorization** and processed requests unauthenticated, with nothing logged above debug.
  Profile entries now carry a criticality. An entry marked `Required` that cannot be materialized **fails the build**, naming the service it needed and listing every unresolved entry together so they can be fixed in one pass. An entry marked `Optional` is still skipped, so an unwired outbox or audit sink does not prevent a correctly configured application from starting.
  All entries in the shipped profiles now declare their criticality explicitly. In `strict`, the five middleware that **enforce** a boundary — rate limiting, authentication, tenant identity, input sanitization and authorization — are `Required`. The remaining entries, and every entry in the `default`, `internal-event` and `batch` profiles, are `Optional`; `default` in particular runs on a zero-configuration setup where none of its entries materialize, and must continue to build.
  **A profile you implement yourself can now mark an entry `Required` too.** The previous guidance to avoid profiles for security middleware and use explicit `Use…()` calls instead no longer applies.
  **One limitation remains and is not closed by this change.** `Required` guarantees a middleware can be **created**; it does not widen the message kinds that middleware **applies to**. Authentication and authorization declare that they apply to actions only, while `strict` accepts both actions and events — so **an event dispatched through `strict` is not authenticated or authorized**, even though the build-time check passed, because the check and the applicability filter answer different questions. Rate limiting, tenant identity and input sanitization do apply to events. If you dispatch events that carry an authorization boundary, enforce it in the handler or in middleware that applies to events, and do not read a successful `strict` build as evidence that events are authorized.

- **Oracle outbox: reporting a message failed on a reserved row is no longer a silent no-op.** When the Oracle store reserves a row it stamps a per-claim dispatcher id of the form `{dispatcherId}:{token}`, but its mark-failed and mark-backoff guards matched the bare `dispatcher_id` — so on the reserved drain path every failure matched zero rows: the retry count was never incremented, the error was never recorded, the retry floor was never stamped, and the lease was never released. A poison message was therefore never dead-lettered and failures were invisible to `GetFailedMessagesAsync`. The guards now match on an exact dispatcher-id prefix (no `LIKE` wildcards), so a failure report from the owning processor is applied and one from a superseded processor is a no-op. The same defect in the crash-recovery reservation reset — which could clear a *foreign* live reservation and double-deliver — is fixed the same way. (Oracle only; the other providers were already correct.)
- **PostgreSQL and Oracle outbox reservation timeout is measured in seconds, not milliseconds.** Both stores wrote the reservation window as seconds but consumed it as milliseconds, so the default 300-second window became 300 ms — a claim expired mid-send under normal latency and another dispatcher re-claimed the in-flight message, double-delivering on the exactly-once path. The unit is now seconds end-to-end with the intended default.
- **Outbox `MarkFailedAsync` now behaves identically across every provider.** The in-memory, PostgreSQL, Oracle, and SQL Server outbox stores previously diverged on what marking a message failed meant — terminal drop, immediate re-claim (a retry hot-loop), or lease-timeout expiry — and the conformance suite did not catch it. All four now share one contract: a failed message is not re-claimable until a failure-anchored retry floor elapses (so a failing message cannot busy-loop), a processor that does not own the reservation cannot release it by reporting failure, and the recorded retry count never decreases under a late, lower-count failure report.
- **PostgreSQL outbox: scheduling a message with a non-UTC `DateTimeOffset` no longer fails to stage it.** `ScheduleAsync`/`EnqueueAsync` bound `ScheduledAt` and `NextAttemptAt` as raw `DateTimeOffset`, which Npgsql rejects for any value whose offset is not zero (`Cannot write DateTimeOffset with Offset=-05:00:00 … only offset 0 (UTC) is supported`). On a host in any non-UTC timezone the natural call — `ScheduleAsync(message, DateTimeOffset.Now.AddMinutes(5))` — therefore **threw and the message was never staged**, while the same call on a UTC host succeeded. Both parameters now normalize to UTC before binding, so scheduling behaves identically regardless of host offset.
- **PostgreSQL outbox: marking a message failed no longer releases another processor's reservation.** `MarkFailedAsync` cleared `dispatcher_id`/`dispatcher_timeout` unconditionally, so a late failure report from a superseded processor would release the reservation held by the processor that currently owned the message — making it immediately claimable by a third while still in flight, a double-delivery window on the exactly-once path. The update now matches only an unreserved row or the caller's own reservation; a report against someone else's live lease is a no-op. Staging a message and reporting it failed without ever reserving it remains supported.
- **Oracle fenced outbox commands bind parameters by name.** The fenced claim/delete commands previously relied on ODP.NET positional binding, feeding the same fencing token and tenant scope through several duplicate positional parameters kept in hand-maintained order; a mis-ordering would have compared the wrong token silently. They now set `BindByName` so each named value binds once, resting the fencing invariant on the language rather than parameter order.
- **PostgreSQL and Oracle outbox now preserve the caller's `CreatedAt` and deliver same-partition messages in order.** When a staged message was reloaded during draining, the PostgreSQL and Oracle stores silently re-stamped its `CreatedAt` to the current time (a query column-alias/property mismatch left the persisted timestamp unhydrated) and dropped its `SequenceNumber` — so a consumer reading outbox timestamps saw the drain time rather than the enqueue time, and same-partition ordering was not enforced on those two providers. Both stores now carry the original `CreatedAt` and `SequenceNumber` through persist and drain-reload, and their claim query orders by `(partition_key, sequence_number, occurred_on)` for per-partition FIFO, matching the SQL Server store. **PostgreSQL outbox users must add a `sequence_number` column** (a non-null 64-bit integer defaulting to zero) to the `outbox` table — see [Outbox schema → PostgreSQL](docs-site/docs/patterns/outbox.md#postgresql) for the exact column definition.
- **PostgreSQL outbox: failed-message retrievability and scheduled-delivery timing corrected.** Marking a message failed now records the retry count and error on the row so it remains retrievable via `GetFailedMessagesAsync` and is counted by statistics; the dead-letter transition at the retry ceiling is owned by the outbox processor, not silently applied by the store on `MarkFailed` (matching every other provider). Separately, `scheduled_at` values now bind and round-trip as `timestamptz`, fixing a delivery-time skew that could shift a scheduled message by the host's UTC offset.
- **Oracle inbox is now tenant-scoped, matching the other multi-tenant providers.** The Oracle inbox store derives a tenant scope from the ambient `ITenantContext` on all keyed operations (dedup, claim, mark-processed), so inbox reads and idempotency are isolated per tenant — bringing it to parity with the SQL Server and PostgreSQL inbox stores. Previously the Oracle inbox was not tenant-scoped, which could cross tenant boundaries in a multi-tenant deployment.
- **The inbox dedup/claim key is now tenant-column-agnostic per deployment, closing a silent cross-tenant deduplication collision.** The relational inbox stores (SQL Server, PostgreSQL, Oracle) now select their physical schema by deployment mode instead of carrying a nullable `TenantId` on the pair key. A **single-tenant** deployment (the default) keys on the pair `(MessageId, HandlerType)` with **no `TenantId` column** — a single-tenant consumer pays nothing for a discriminator it never uses. A **multi-tenant** deployment (`AddMultiTenancy()` registered) keys on the triple `(MessageId, HandlerType, TenantId)` with `TenantId` **`NOT NULL`**, so two tenants sharing a `(MessageId, HandlerType)` can never dedup against each other. Previously the multi-tenant schema left `TenantId` nullable on the pair key, and because SQL treats NULLs as distinct, first-writer-wins never fired for an untenanted row — duplicates slipped through with no error. The store now **verifies the physical key against the registered mode at startup and fails fast on a mismatch** — a multi-tenant store can never silently run against the single-tenant (column-absent) schema, and vice versa. Each provider ships two labelled scripts (`001_CreateInboxSchema.sql` single-tenant, `001_CreateInboxSchema.MultiTenant.sql`) plus an expand-contract `002_MigrateToMultiTenant.sql` that grows an existing single-tenant table into the triple key, anchoring existing rows to the reserved `__untenanted__` sentinel. See [Inbox Pattern](docs-site/docs/patterns/inbox.md).
- **`JsonClaimCheckSerializer` defaults to the framework camelCase JSON policy** (camelCase + case-insensitive) when constructed without explicit options, instead of falling through to System.Text.Json's PascalCase/case-sensitive defaults — so claim-check payloads interop with every other `ISerializer`. The two `ISerializer` implementations that previously disagreed on naming/null-contract are now reconciled.
- **Outbox leadership fencing is now an atomic compare-and-swap on PostgreSQL and Oracle.** The fenced drain (`GetUnsentMessagesAsync`) and mark-sent (`MarkSentAsync`) on the PostgreSQL and Oracle outbox stores previously performed the fencing-token check and the mutation as two separate round-trips, leaving a check-then-act window in which a demoted leader — one whose token had already been superseded — could still delete or claim a message and double-deliver on the exactly-once path. Both operations are now a **single-statement compare-and-swap** (a writable CTE on PostgreSQL, a PL/SQL block on Oracle), so the token check and the mutation execute atomically and a stale-token operation affects no rows. Fenced (leader-elected) deployments add a small `outbox_fence` control table holding one monotonic high-water mark per scope; single-instance outboxes are unaffected. See [Outbox schema notes](docs-site/docs/patterns/outbox.md#postgresql).
- **MongoDB leader election now fences durably by default.** When no `IFencingTokenProvider` is supplied, MongoDB leader election defaults to a **durable per-resource fencing counter** in a separate, TTL-free collection instead of a token stored in the lock document. The lock document is destroyed on graceful release and expired by its TTL index, which reset the in-document token to its initial value on restart and could let a stale token from a restarted instance validate as current (split-brain). The durable counter never resets. Supplying your own provider (e.g. `AddMongoDbFencingTokenProvider()`) still overrides the default. See [Leader Election → Fencing tokens](docs-site/docs/leader-election/index.md#fencing-tokens).
- **Exactly-once dedup counter is now collected by OpenTelemetry.** The exactly-once messaging meter is registered in the framework's meter-name set, so the duplicate-suppression counter is exported through the standard OpenTelemetry wiring instead of being silently dropped.
- **SQL Server inbox builder path enforces the SQL-identifier allowlist.** The builder-based inbox registration now applies the same SQL-identifier allowlist validation as the options-based path, closing a configuration-validation parity gap.
- **Ordering-validation middleware advances its per-key watermark on handler success, not on receipt.** The order check still runs before the handler — an out-of-order or duplicate sequence is rejected with `OutOfOrderMessageException` and the rest of the pipeline is not invoked — but the high-water mark now advances only after the handler completes successfully. A handler that throws no longer poisons its ordering key: the transport can redeliver the failed sequence and it is re-attempted in order, while a later sequence still cannot jump ahead of an unprocessed one.
- **Redis and MongoDB outbox stores persist the short message type name as the fallback destination, matching the SQL Server and PostgreSQL stores.** When no explicit routing destination is set on the message context, the Redis and MongoDB outbox now fall back to the message's short type name (rather than a fully-qualified type name), so the persisted destination is consistent across all outbox providers.
- **Redis and MongoDB outbox stores honor the retry backoff schedule.** The Redis and MongoDB outbox claim-gate now respects each message's `NextAttemptAt` (computed via `TimeProvider`), so a failed message is not re-claimed before its backoff window elapses — matching the SQL Server and PostgreSQL stores.
- **Inbox atomic lease-claim re-admits a failed entry for retry instead of dropping the message.** Under the self-expiring lease claim, a handler failure now leaves the entry in a `Failed` state that a redelivery re-claims (with a monotonically increasing retry count), so a transient failure is retried rather than silently lost. Only a `Processed` entry is terminal for claiming.
- **The outbox persists the real routing destination.** `EnqueueAsync` now derives each message's delivery destination from the message context instead of a hardcoded `"default"`, so a consumer's configured destination is persisted through enqueue → reserve → dispatch and honored on publish.
- **Idempotent handler middleware surfaces both the handler failure and a claim-release failure.** When a handler throws and the subsequent claim release also fails, both are now reported (aggregated) rather than the original handler exception being masked by the release error.
- **Leader-election fencing token is carried through leadership events, and the health path honours cancellation.** The fencing token issued on acquisition now propagates to `LeaderChangedEventArgs` consumers, and leader-election health checks observe the supplied `CancellationToken` instead of running unbounded.
- **Kubernetes leader-election validator rejects split-brain-prone lease/renew combinations.** The `KubernetesLeaderElectionOptions` validator now enforces the lease-duration/renew-interval sum invariant and a restore-retry lower bound, so a configuration that could permit two simultaneous leaders is rejected at startup.
- **Google Pub/Sub nacks an oversized/poison message to the dead-letter policy instead of silently acking-and-dropping it.** An over-limit or un-processable delivery on the streaming-pull path is now negatively acknowledged so it flows to the configured dead-letter topic, rather than being acked and lost.
- **The transactional outbox preserves `TenantId` on both message-conversion paths.** Both conversion paths in the outbox processor now carry `TenantId` through enqueue → reserve → dispatch for the relational and document providers (SQL Server, PostgreSQL, Redis, MongoDB, Elasticsearch, and in-memory), so tenant isolation is not lost in transit. (Cloud-native change-feed outbox providers — Cosmos DB, DynamoDB, Firestore — are tracked separately.)
- **DynamoDB inbox store auto-creates its backing table** when missing, matching the other DynamoDB stores, instead of failing on first use against an unprovisioned table.
- **The Postgres outbox persists `TenantId` across every stage and scheduled path**, preserving tenant isolation through enqueue → reserve → dispatch (previously dropped on conversion). **Upgrade note:** consumers on a pre-existing outbox schema must add the `tenant_id` column, or staged messages fail with `column "tenant_id" does not exist`.
- **Outbox `Headers`/metadata round-trip across providers** -- the ElasticSearch, MongoDB, and Redis outbox stores now persist and restore message headers/metadata on reload instead of dropping them.
- **Outbox/inbox staging round-trips through the consumer-configured serializer** -- staging now uses the injected `DispatchJsonSerializer` (honoring the configured converter/resolver) instead of bypassing it.
- **Six inbox providers implement the atomic first-writer-wins claim** (`IClaimableInboxStore`) using each store's native primitive (Cosmos 409, DynamoDB `attribute_not_exists`, MongoDB duplicate-key, Redis `SETNX`, ElasticSearch/Firestore create-conflict), so concurrent duplicates cannot both be admitted.
- **Inbox TTL is honored for Cosmos DB and DynamoDB** (was configured-but-dead).
- **Outbox `EnableParallelProcessing(N)` and `WithProcessorId(...)` now reach the surfaces that read them** — parallel drain engages, and the configured processor id flows to the SQL lease `LeasedBy` column for correct claim ownership.
- **`TenantId` (and correlation/causation) preserved on direct outbox enqueue (`Excalibur.Outbox.*`, `Excalibur.Dispatch.Abstractions`)** -- direct `IOutboxStore.EnqueueAsync` paths now build the outbound message through a structural `OutboundMessage.FromContext(...)` factory, so the convenience path no longer drops `TenantId`/`CorrelationId`/`CausationId`.
- **CDC restart-redelivery correctness (`Excalibur.Cdc.Postgres`, `Excalibur.Cdc.MongoDB`)** -- Postgres CDC state-store DDL drops the `COALESCE`-in-primary-key that could collapse distinct checkpoints, and the Mongo processor handles an empty aggregation pipeline correctly, so a restart resumes from the true last-processed position.
- **Redis outbox poll-claim is atomic (`Excalibur.Outbox.Redis`)** -- claim + reclaim now run as a single atomic Lua lease-claim, so concurrent pollers cannot double-claim a message.
- **Redis outbox staging is atomic (`Excalibur.Outbox.Redis`)** -- the stage operation no longer leaves an orphaned partial hash on a mid-write failure.
- **`MessageMetadata` attributes/items/claims survive the JSON round-trip (`Excalibur.Dispatch`)** -- the metadata `Attributes`, `Items`, and `Claims` collections are now preserved through serialize→deserialize.
- **A disposed outbox store fails loud instead of swallowing writes as a dup-id no-op (`Excalibur.Outbox`)**.
- **Leader-election fencing tokens, fail-closed (`Excalibur.LeaderElection.Redis`/`.Postgres`/`.SqlServer`)** -- a monotonic fencing token is now minted **before** leadership is granted (Redis mint-before-grant with post-fence event ordering; SqlServer and Postgres `SEQUENCE`-backed fencing-token providers, plus a corrected T-SQL create that previously failed to parse on real SQL Server), so a stale leader cannot act with a lower token, and token issuance failure fails closed (no grant).
- **AWS SQS bus is DI-resolvable and FIFO ordering applies on every publish path (`Excalibur.Dispatch.Transport.AwsSqs`)** -- `AwsSqsMessageBus` now resolves via `IOptions<AwsSqsOptions>`, and the FIFO message-group id + dedup id are applied on **all** publish paths (previously inert on some).
- **Outbox restores W3C `baggage` on the consume hop (`Excalibur.Outbox`)** -- baggage is now restored symmetrically with `traceparent`.
- **Inbox retry now honors exponential backoff (`Excalibur.Inbox.SqlServer` + `Excalibur.Outbox`)** -- the inbox processor scheduled failed entries with a hardcoded 5-minute window and never persisted the computed backoff. It now persists `NextAttemptAt = now + CalculateDelay(attempt)` via the new optional `IBackoffSchedulableInboxStore` capability (`MarkFailedWithBackoffAsync`) and fetches only entries with `NextAttemptAt IS NULL OR NextAttemptAt <= now`; the SQL Server inbox store implements it, stores without it fall back to the immediate-retry `MarkFailedAsync` path (fail-open), and the capability is forwarded through the telemetry/encrypting inbox decorators. **SQL Server inbox users must add a `NextAttemptAt DATETIMEOFFSET NULL` column** to the inbox table — see [Inbox → Retry Backoff Schedule](docs-site/docs/patterns/inbox.md#retry-backoff-schedule).
- **PostgreSQL outbox now applies retry backoff (`Excalibur.Outbox.Postgres`)** -- the Postgres outbox store now implements `IBackoffSchedulableOutboxStore` (`MarkFailedWithBackoffAsync`, signature-identical to SQL Server), so the computed backoff throttles re-claim and the claim query excludes not-yet-due rows. Remaining providers (Redis/MongoDB/Elasticsearch/DynamoDB/Cosmos DB) retain the fail-open immediate-retry path and are tracked as follow-ups. See [Outbox → Ordering and Retry Scheduling](docs-site/docs/patterns/outbox.md#ordering-and-retry-scheduling).
- **Sagas persist before they dispatch (`Excalibur.Saga`)** -- commands/events emitted during `HandleAsync` (via `SendCommandAsync`/`PublishEventAsync`) are now buffered and dispatched only **after** the saga state is durably persisted (save-then-dispatch, FIFO order). Previously a command dispatched immediately and `SaveAsync` ran afterward, so a persistence failure + replay re-dispatched it (duplicate side effects); now a `SaveAsync` failure dispatches nothing and the emitted messages re-buffer on the next delivery. The helpers remain `protected` but no longer return a dispatch result. See [Sagas → Save-Then-Dispatch Ordering](docs-site/docs/sagas/index.md#save-then-dispatch-ordering).
- **`ISagaNotFoundHandler<TSaga>` is now invoked (`Excalibur.Saga`)** -- an event arriving for a non-existent saga previously only logged-and-returned even though `ISagaNotFoundHandler<TSaga>` existed and was registered. The coordinator now resolves and invokes it; a default `LoggingNotFoundHandler<TSaga>` is registered out of the box, and `WithNotFoundHandler<TSaga, THandler>()` registers a custom handler to dead-letter/park/compensate (fail-open to the warning log if none is resolvable). See [Sagas → Handling Events for Missing Sagas](docs-site/docs/sagas/index.md#handling-events-for-missing-sagas).
- **The default dispatch pipeline now runs registered middleware on `DispatchAsync` (`Excalibur.Dispatch`)** -- `AddDispatch`'s default pipeline resolved to an empty profile, so `DispatchAsync` bypassed **all** middleware and outbox staging silently never ran on the default path. The default pipeline is now wired to the `default` profile, so the registered default-profile middleware (notably `OutboxStagingMiddleware`) execute out of the box; profile middleware the consumer has not registered skip gracefully (fail-open) with an `InvokerMiddlewareSkipped` (event ID 10024) debug log — only registered middleware run. **Behavior change** — outbox staging and the other default middleware now run by default. See [Pipeline Profiles](docs-site/docs/pipeline/profiles.md).
- **Outbox ordering keys are persisted and honored, and exponential backoff is actually applied (`Excalibur.Outbox.SqlServer` + `Excalibur.Dispatch.Abstractions`)** -- messages now store `PartitionKey`/`GroupKey`/`SequenceNumber`, and the SQL Server claim query selects rows in `(PartitionKey, SequenceNumber)` order so same-partition messages are delivered in ascending sequence (per-partition FIFO). On a delivery failure the processor records the next-attempt time on `NextAttemptAt` and the claim predicate excludes the message until it elapses, so the computed exponential backoff genuinely throttles re-delivery — previously the backoff was computed but never applied, so a failed message was re-claimed as soon as its lease expired. A circuit-breaker-open short-circuit is excluded from backoff (no delivery was attempted, so it stays immediately retryable). The new optional `IBackoffSchedulableOutboxStore` capability (`MarkFailedWithBackoffAsync`) carries the schedule; the SQL Server store implements it, stores without it fall back to the existing immediate-retry `MarkFailedAsync` path (fail-open), and the capability is forwarded transparently through the telemetry and encrypting store decorators. **SQL Server outbox users must add the `PartitionKey`/`GroupKey`/`SequenceNumber`/`NextAttemptAt` columns and the `IX_OutboxMessages_Claim` index** to the `OutboxMessages` table — see [Outbox schema](docs-site/docs/patterns/outbox.md#sql-server).
- **Outbox publishing propagates `TenantId` and `CausationId` to the transport message (`Excalibur.Outbox`)** -- both were dropped when the background publisher rebuilt the message context from the staged outbox row, breaking multi-tenant routing and cause-effect tracing for outbox-delivered messages; they are now carried through symmetrically with the inbox restore side.
- **Kafka dead-letter options are validated unconditionally at startup (`Excalibur.Dispatch.Transport.Kafka`)** -- DLQ options were registered with **no validation** across all three registration paths (action, named-transport, `IConfiguration` overload), so an invalid DLQ config (e.g. `MaxDeliveryAttempts = 0`, empty `TopicSuffix`) surfaced only at first use. A new `KafkaDeadLetterOptionsValidator` (`IValidateOptions<KafkaDeadLetterOptions>`) is wired with `ValidateOnStart()` on every path, so invalid options now throw `OptionsValidationException` at host start.
- **InboxProcessor honors the configured retry ceiling (`Excalibur.Outbox`)** -- the reservation query hardcoded `maxRetries = 3` instead of the configured `MaxAttempts`, so a consumer's retry policy was silently ignored. It now uses `_options.MaxAttempts`.
- **OutboxMiddleware logs the honest staged count (`Excalibur.Dispatch`)** -- on a partial staging failure the middleware logged full success (`outboundMessages.Count`); it now logs only the actually-staged count and emits `LogStagingPartialFailure(staged, total, failed)` (Warning) instead of a phantom success.
- **JsonClaimCheckSerializer honors the serializer error contract (`Excalibur.Dispatch.Patterns`)** -- all four serialize/deserialize methods now throw `SerializationException` on a null/failed result instead of returning a null-forgiving value.
- **End-to-end W3C trace context now survives the outbox hop (`Excalibur.Dispatch` + `Excalibur.Dispatch.Observability`)** -- distributed tracing was broken across every async outbox boundary: staging never captured the ambient `Activity.Current`, so outbound envelopes carried an empty `traceparent`, and `TracingMiddleware` started a **new root span** instead of childing the restored inbound context — orphaning traces. Staging now captures the ambient `traceparent` (a caller-set value takes precedence; no activity and no caller value → no header), publishing restores it onto the outgoing transport context, and the dispatch span re-parents to the restored context as an `ActivityKind.Consumer` child (or, when an ambient activity is already in scope, attaches it as an `ActivityLink` rather than hijacking the local trace). Malformed/absent `traceparent` fails open (new in-process root, never throws); the no-listener fast path is preserved. A producer → outbox → publish → consumer flow is now **one connected trace**.
- **Leader-election lock paths are reentrancy-safe and probe real ownership (`Excalibur.LeaderElection.SqlServer`, `Excalibur.LeaderElection.Postgres`, `Excalibur.LeaderElection.Redis`)** -- two correctness defects: (1) on the Lost/Stop paths all three providers raised `LostLeadership`/`LeaderChanged` handlers **inside** the coordinator `_lock` (only `BecomeLeader` was correct), risking reentrancy/deadlock if a handler re-entered the coordinator — handlers are now snapshotted under the lock and invoked **outside** it; (2) `VerifyLockAsync` ran `SELECT 1` (connection liveness), which could mask a silently-lost lease, and now probes **actual session lock ownership** (SqlServer `APPLOCK_MODE('public', @Resource, 'Session')`, Postgres `pg_locks` advisory entry).
- **ClaimCheck serializer frames payloads with a 1-byte tag instead of an in-band magic prefix (`Excalibur.Dispatch.Patterns`)** -- envelope-vs-inline classification used a `"CC01"` magic prefix that a binary base serializer (MessagePack/MemoryPack/Protobuf) payload could coincidentally begin with, causing misclassification (sync round-trip throw, async corruption). Every emitted payload now carries a leading 1-byte frame tag the ClaimCheck layer exclusively owns (`0x00`=inline, `0x01`=envelope); a payload with an unrecognized leading tag throws a typed `SerializationException` rather than falling back to a colliding heuristic. **Format change** (, no shipped consumers): a payload written by a prior build is not readable by the framed reader.
- **`InboxProcessor` retries on an open circuit breaker instead of dead-lettering (`Excalibur.Outbox` + inbox stores)** -- both the pre-dispatch check and a mid-dispatch `CircuitBreakerOpenException` now leave the inbox entry re-admittable for retry with its **attempt count unchanged** (no attempt consumed) and **without writing the deduplication store** (a dedup write would make the retry look like a false duplicate), rather than routing it to the DLQ. Only genuine `MaxAttempts`-exhausted failures dead-letter (`DeadLetterReason.MaxRetriesExceeded`).
- **`OutboxProcessor` leaves a record re-claimable on an open circuit breaker (`Excalibur.Outbox`)** -- the single-record (`DispatchReservedRecordAsync`) and high-volume batch paths now leave a circuit-breaker-open record re-claimable with its attempt count unchanged, so the next poll retries once the breaker recovers, instead of dead-lettering (which on the batch path caused bulk loss on a transient outage). Only `MaxAttempts`-exhausted failures dead-letter.
- **`KeyedLock` closes the keyed-semaphore cleanup race (`Excalibur.Dispatch`)** -- the per-key `SemaphoreSlim` could be removed and disposed while a concurrent waiter still referenced it (a waiter observing `ObjectDisposedException`, or two holders acquiring one key). Each key now carries a reference count mutated exclusively under the lock; the semaphore is removed and disposed only when the last reference is released, making "remove a key's semaphore while it is still referenced" structurally inexpressible. A follow-up made `LockHandle._disposed` `volatile` to satisfy the project's disposed-field memory-visibility conformance. Public signatures unchanged.
- **Atomic claim-protocol for inbox idempotency (`Excalibur.Dispatch` + inbox/dedup stores)** -- `IdempotentHandlerMiddleware` used a racy check-then-act (`IsProcessedAsync`/`IsDuplicateAsync` then a later mark), so two concurrent duplicates could both pass the check. It now **claims atomically before the handler runs** via the new `IClaimableInboxStore`/`IClaimableDeduplicator` capability (Postgres `INSERT … ON CONFLICT DO NOTHING`, SqlServer `MERGE WITH (HOLDLOCK)`, in-memory `ConcurrentDictionary.TryAdd`) and **releases the claim on handler failure** so a redelivery is re-admitted (a claim-then-leave-terminal would silently drop a failed message). A startup `ValidateOnStart` guard fails fast if a registered store/deduplicator lacks the capability; store decorators forward it and fail loud (`NotSupportedException`) on a non-claimable inner.
- **`OutboxMiddleware` documents an honest delivery contract (`Excalibur.Dispatch`)** -- the XML doc claimed transactional "Atomicity / guaranteed delivery". The default outbox dispatches **after** the business transaction commits — at-least-once with a crash window between commit and publish, not atomic. The contract now states this plainly and points to the Transactional outbox strategy for zero-loss semantics. No false guarantee is advertised.
- **Outbox terminal `DeadLettered` status (`Excalibur.Dispatch.Abstractions` + stores)** -- a retry-exhausted/dead-lettered outbox message had no terminal state: it stayed `Failed`, was re-claimed by the delivery poller after its lease expired, and was re-delivered and re-dead-lettered forever (duplicate delivery + unbounded DLQ growth). Messages now transition to the terminal `OutboxStatus.DeadLettered`, which every store's claim predicate structurally excludes (an explicit allow-list of claimable statuses), so a dead-lettered message can never be re-claimed.
- **Inbox `Processing` status is now durably persisted (`Excalibur.Dispatch` inbox middleware + stores)** -- `InboxMiddleware` marked `Processing` in memory only, so the at-most-once concurrency guard and the stuck-processing timeout operated on state no second consumer could observe — dead code. The middleware now persists `InboxStatus.Processing` (via the new `IProcessingTrackingInboxStore` capability) before the handler runs, so a concurrent delivery of the same `(messageId, handlerType)` is durably skipped and the stuck-timeout can reclaim a crashed in-flight message.
- **Elasticsearch inbox cleanup respects the cutoff (`Excalibur.Data.ElasticSearch`)** -- `ElasticsearchInboxStore.CleanupAsync(olderThan, …)` issued a `MatchAll` query and deleted **every** inbox document regardless of age. It is now date-bound: only documents strictly older than `olderThan` are deleted; documents at or newer than the cutoff are retained.
- **Transactional outbox staging fails fast when its infrastructure is missing (`Excalibur.EventSourcing`)** -- selecting `OutboxStagingStrategy.Transactional` without a registered `ITransactionalOutboxWriter` + transactional event store silently degraded to non-atomic eventually-consistent staging (integration events lost on a crash between append and stage, no diagnostic). A `ValidateOnStart` guard now throws at startup naming exactly what is missing. Only the **explicit** `Transactional` value trips the guard; `Auto` (documented graceful fallback), `EventuallyConsistent`, and `Deferred` are unaffected.
- **GDPR erasure coverage + verification (`Excalibur.Compliance`)** -- erasure uses a key-aware 3-state coverage gate (Covered/Exempt/Uncovered); a `Completed` certificate is unreachable while any data store is uncovered (was: only the event store was erased, yet the certificate could report success with outbox/inbox/projections/saga state untouched). Erasure verification now carries the deleted-key ids and is no longer vacuous.
- **Outbox job lifetime (`Excalibur.Jobs`)** -- `OutboxJob` no longer disposes its injected singleton `IOutboxDispatcher` on every Quartz fire (which caused use-after-dispose after the first cron run).
- **Jobs: `Disabled` flag ignored by CdcJob and DataProcessingJob** -- `CdcJob.ConfigureJob` and `DataProcessingJob.ConfigureJob` registered their job + trigger unconditionally, so `Jobs:*:Disabled: true` was silently ignored — only `OutboxJob` honored it. Both now apply the same schedule-time gate, so `Disabled: true` uniformly means the job's trigger is never registered with the scheduler. Added disabled→not-registered / enabled→registered coverage to `CdcJobShould`, `DataProcessingJobShould`, and `OutboxJobShould` (the reference impl was previously untested for the gate). **Caveat:** under a persistent Quartz job store the schedule-time gate does not remove an already-persisted job — use the runtime watcher (`AddJobWatcher<TJob, TOptions>`, which pauses via the scheduler) or delete the job. See the Jobs guide (`docs-site/docs/patterns/jobs.md`).
- **Outbox dispatcher/processor only available with A3** -- `IOutboxDispatcher` (`MessageOutbox`) and `IOutboxProcessor` (`OutboxProcessor`) were never registered by the outbox subsystem. The only `IOutboxDispatcher` registration in the framework was A3/Audit's fail-fast `DefaultOutboxDispatcher` stub, so `OutboxJob`, `OutboxBackgroundService`, and audited dispatch could not resolve a real dispatcher unless A3 audit was added. (The registrations were dropped when the implementations moved from `Excalibur.Dispatch` to `Excalibur.Outbox` and never restored.) `AddExcaliburOutbox`/`AddOutbox` now registers both: `OutboxProcessor` as **Transient** (per-instance `Init(dispatcherId)` state — each background partition and dispatcher needs its own) and `MessageOutbox` as **Singleton**. The outbox registration removes A3's fail-fast `DefaultOutboxDispatcher` stub (identified by type) before `TryAdd`ing `MessageOutbox`, so the real dispatcher wins regardless of whether audit or the outbox is composed first, while a consumer-supplied `IOutboxDispatcher` still takes precedence. Added registration + composition-order regression tests.
- **Jobs documentation: built-in job registrations** -- `docs-site` jobs guide now shows the service registration each built-in job requires (`AddSqlServerCdcJob` for `CdcJob`, `AddOutbox(...)` for `OutboxJob`, `AddDataProcessing(...)` for `DataProcessingJob`) instead of only `ConfigureJob` (which merely schedules). Also corrected the examples to pass the root `IConfiguration` to `ConfigureJob`, the two-argument `ConfigureHealthChecks(IHealthChecksBuilder, IConfiguration)` signature, the `OutboxJobOptions` type name, and the `Jobs:OutboxJob` section name.
- **JobWorkerSample no longer schedules unwired jobs** -- The deployment job-host sample scheduled `CdcJob`/`OutboxJob`/`DataProcessingJob` without registering their dependencies (they would fail to activate at trigger time). Since the sample is intentionally database-free (in-memory Quartz store + coordination focus), those jobs are no longer scheduled; the exact registration each requires is documented inline, pointing to `CdcJobQuartz` for a complete runnable CdcJob worker.
- **Elasticsearch/OpenSearch index names lowercased across all composition sites** -- Beyond the projection store, several places composed `{consumerPrefix}-…` index names without lowercasing and would hit the same `invalid_index_name_exception` with an uppercase prefix (e.g. an environment segment): `EventualConsistencyTracker`, `ProjectionRebuildManager`, `SchemaEvolutionHandler`, the Elasticsearch/OpenSearch dead-letter handlers, and the Elasticsearch/OpenSearch audit exporters/sinks. Introduced a shared internal `IndexNameNormalizer` in the Data.ElasticSearch/Data.OpenSearch packages and lowercased the audit-sink prefixes. (Outbox/Inbox use the consumer's raw `IndexName` directly, not a composed name, so they are unchanged.)
- **SqlServerCdcIdempotencyFilter** -- Persistent CDC event deduplication using `[Cdc].[CdcProcessedEvents]` table with composite primary key (TableName, Lsn, SeqVal). Supports configurable retention with batched cleanup via `SqlServerCdcIdempotencyFilterOptions` (schema, table name, retention period, cleanup batch size). Registered via `UseSqlServerIdempotencyFilter()` builder extension on `ICdcBuilder`. Includes `IValidateOptions<T>` validator with `ValidateOnStart()`. Complements the `InMemoryCdcIdempotencyFilter` added in for single-instance scenarios.
- **ICdcIdempotencyFilter abstraction** -- Internal interface for CDC event deduplication with `IsProcessedAsync` and `MarkProcessedAsync`. Default `InMemoryCdcIdempotencyFilter` uses bounded `ConcurrentDictionary` (10K cap, skip-when-full). Opt-in via `UseInMemoryIdempotencyFilter()` on `ICdcBuilder`. Integrated into `CdcChangeApplier` — checks before handler dispatch, marks after success.
- **CDC idempotency documentation** -- New docs-site content covering idempotency filter overview (why at-least-once needs dedup), InMemory vs SqlServer filter comparison, DI registration examples, and retention/cleanup guidance. Added to `docs/patterns/cdc.md` and `docs/operations/cdc-troubleshooting.md`.
- **DefaultOutboxDispatcher sentinel** -- `GetPendingMessagesAsync` returns `Enumerable.Empty` instead of throwing when no real outbox is configured. Write operations still throw as fail-fast.

- **The saga package now ships a guarantee contract.** `Excalibur.Saga/ARCHITECTURE.md` states the
  tenant-isolation guarantee in falsifiable terms and names, for each of the seven providers, the seam
  that enforces it — separated by whether the tenant term is applied server-side in the query or
  client-side after the read, because those two forms fail differently and a consumer auditing their
  own deployment needs to know which one they have. Source anchors are aids for a reader checking the
  claim, not a stable contract: re-locate by the described mechanism if a line has moved.

- **CreateScope → CreateAsyncScope** across 12 framework services -- `DataProcessingHostedService`, `DataProcessor<T>`, `SagaTimeoutDeliveryService`, `QuartzJobAdapter`, `OutboxProcessor`, `InboxProcessor`, `PoisonMessageHandler`, `SnapshotCreationJob`, `ProjectionRebuildJob`, `OutboxProcessorJob`, ElasticSearch/OpenSearch `HostExtensions`, and `JitAccessExpiryService` now use `CreateAsyncScope()` to correctly dispose services implementing `IAsyncDisposable` (fixes `InvalidOperationException` when processors inherit from `DataProcessor<T>`)
- **`Templates` multi-target-template brokenness**: `template.json` advertised net8/net9 Framework choices but csprojs hardcoded net10.0; `--Framework net8.0` silently produced net10.0 output. All 8 templates + 7 Dockerfiles + `eng/test-templates.ps1` + `templates-ci.yml` collapsed to net10.0 only. Also fixed 2 pre-existing JSON syntax errors (trailing comma + duplicate brace) in `excalibur-outbox` and `excalibur-saga` template.json

#### Event sourcing, sagas and projections

- **An inline projection could not learn which aggregate it was projecting.** Domain events no longer
  carry the aggregate identifier — the stored envelope is authoritative — but the context handed to a
  three-argument `When` handler did not carry it either, so the most ordinary thing a projection does,
  stamping its own identity, became impossible to express inline. `ProjectionContext` now exposes
  `AggregateId`, and every path that applies an event from a stream populates it. **This matters beyond
  convenience:** a projection store keys the stored document by the projection ID but a read returns the
  document body alone, so a projection that never wrote its identity into the body hands a client every
  field except the one identifying what it loaded — and that client then has nothing to send to an update
  command. The failure is silent; the read model looks correct until someone tries to change it.
  Two further defects were found and fixed on the same paths while verifying it: the rebuild and recovery
  services reported `IsReplay` as **false while replaying**, defeating the one thing that flag exists for,
  and a projection using a `KeyedBy` selector risked being handed the projection key in place of the
  aggregate ID, which are deliberately different values.

- **The Cosmos DB snapshot store could abandon a write without reporting it.** After exhausting its
  optimistic-concurrency attempts the save returned normally, so a caller was told the snapshot had been
  stored when it had not. It now raises a concurrency error carrying the version it expected and the
  version actually stored. The attempt bound is a guard against an unbounded spin, not a budget on how many
  writers may contend.

- **The Firestore snapshot store surfaced a transport exception on write contention.** Concurrent saves to
  one aggregate contend on a single document, and the loser received a raw gRPC status where every other
  provider reports a concurrency error. Contention is now retried within a bound — safe because the store's
  version guard makes a save idempotent, so a writer that is overtaken while waiting finds the newer
  version already stored and returns without writing — and reported as a concurrency error if the bound is
  exhausted.

- **Disposing one Cosmos-backed store could break Cosmos access for the whole application.** The Cosmos
  snapshot store and saga store disposed their `CosmosClient` unconditionally, including when the client
  had been injected — and an injected client is normally a singleton shared by every consumer. Disposing
  a single store therefore left later operations elsewhere throwing `ObjectDisposedException: Accessing
  CosmosClient after it is disposed`, an error that pointed at the disposal rather than at whatever code
  happened to run next. Each store now disposes the client only when it constructed it, matching the
  ownership rule the MongoDB, DynamoDB and AWS stores already follow. If you inject a shared
  `CosmosClient`, you no longer need to keep every store alive for the process lifetime to avoid this.

- **Concurrent appends to DIFFERENT Firestore aggregates could fail each other with a transaction lock
  timeout.** The event store's optimistic-concurrency check ran as a transactional *query*, filtered on
  stream and ordered by version. A transactional query in Firestore locks the index range it scans, not
  merely the documents it returns, so appends to unrelated streams took overlapping range locks and
  aborted one another — aggregates that share no stream, and cannot genuinely contend, were contending.
  The check now uses point reads against the deterministic document ids, which lock exactly the documents
  named: the slot after the expected version must be empty, and the expected version itself must exist.
  If you saw sporadic concurrency failures under parallel writes to distinct aggregates, that is this.

- **The SQL Server snapshot store could not read a table created by its own setup script.** The store
  materialised `CreatedAt` as a `DateTime` while the shipped `002_CreateSnapshotSchema.sql` declares it
  `DATETIMEOFFSET`, so no constructor matched the returned columns and every snapshot read failed
  outright. Anyone who ran the documented setup hit this on their first read. The store now reads the
  column as a `DateTimeOffset` and passes it through unchanged; previously it forced the value to UTC,
  discarding the offset for any non-UTC writer.

- **The Postgres snapshot store let an older snapshot overwrite a newer one.** Its upsert applied
  unconditionally, so with several instances snapshotting the same aggregate the last write won
  regardless of version and `GetLatestSnapshot` could go backwards. It now only ever moves a snapshot
  forward, matching the SQL Server store.

- **Concurrent snapshot saves failed on Oracle.** Two sessions could both take the MERGE's not-matched
  branch and the second raised `ORA-00001`. The save now retries once, which is sufficient: the row
  exists by then and the existing version guard decides the outcome.

- **DynamoDB never created its tables.** Two exception types share the name `ResourceNotFoundException`
  -- the AWS one and Excalibur's -- and the enclosing namespace wins over a `using`, so every `catch`
  in the DynamoDB package bound to the wrong type and the AWS one passed straight through. It compiled,
  so nothing reported it. `CreateTableIfNotExists` and `AutoCreateTable`, both defaulting to `true`,
  silently did nothing, and every operation failed with "Cannot do operations on a non-existent table"
  -- raised from inside the method whose job is to create that table. Affects the snapshot store,
  projection store, and persistence provider.

- **A saga completed at a non-UTC offset could not be saved on Postgres.** Npgsql accepts a
  `DateTimeOffset` for `timestamptz` only at offset zero and rejects anything else, so the save threw.
  The retention threshold had the same hole, so a sweep expressed in a local offset threw instead of
  purging. Both now normalise to UTC, preserving the instant.

- **The in-memory saga store disclosed other tenants' sagas.** `QuerySagas` applied only the *optional*
  tenant filter and `GetSummary` applied none, so a multi-tenant host received every tenant's saga ids
  and types whenever no filter was passed -- the default. Both are now scoped to the ambient tenant,
  matching the SQL providers. Statistics remain estate-wide for an unscoped caller, which is the
  intended operator diagnostic.

- **Snapshots no longer leak or overwrite across tenants on SQL Server.** The SQL Server snapshot
  registrations built the store without a tenant context. That parameter is optional and defaults to
  none, so every tenant's snapshot was written under the framework's reserved untenanted marker: all
  tenants shared a single row per aggregate id, and whichever tenant saved last silently overwrote the
  others. Any multi-tenant host using the SQL Server event-sourcing registration was affected, and the
  loss was silent — reads returned another tenant's state rather than failing. The registrations now
  resolve the ambient tenant context. Single-tenant hosts are unaffected: with no tenant registered the
  scope remains untenanted, which is the correct behaviour for them.

- **DynamoDB snapshot stores no longer fail on first use against a new table.** Table creation is
  eventually consistent: for a short window after the table is created, describing it can still report
  it as missing. That error escaped the very routine responsible for creating the table, surfacing as
  "Cannot do operations on a non-existent table" on a cold start. The wait now treats a not-yet-visible
  table as pending rather than as failure, and is bounded — previously a table that never became active
  would wait forever holding the initialisation lock, hanging the caller instead of reporting an error.

- **Saving an existing saga no longer fails on Oracle.** The version-gated upsert referenced `TenantId`
  in the `MERGE` `ON` clause and also assigned it in `WHEN MATCHED THEN UPDATE SET`. Oracle rejects that
  combination outright (`ORA-38104: Columns referenced in the ON Clause cannot be updated`), so every
  save against a saga that already existed failed — the entire update path on this provider. Creating a
  saga was unaffected, which is why the failure only appeared once a saga advanced. The assignment has
  been removed: a matched row already carries the tenant the statement matched on, so writing it again
  was always a no-op. Tenant isolation is unchanged — the tenant term remains an unconditional part of
  the match, and new rows still stamp it on insert. Other providers were never affected; the restriction
  is specific to Oracle.

- **Saga loads, purges and summary queries no longer cross tenants on the unscoped path.** Every saga
  request built its tenant predicate conditionally — present when a tenant scope was set, and **absent
  entirely when one was not**. An unscoped load therefore matched on saga id and saga type alone and
  returned whichever tenant's saga held that id. This was the ordinary load path, not an exotic one, and
  it behaved this way in SQL Server, PostgreSQL and Oracle alike. The predicate is now unconditional:
  an unscoped caller resolves to the reserved untenanted partition rather than to "no predicate", which
  is the same resolution the write side already performed — so a saga saved under a given scope is
  loadable under that scope and no other. The saga tables are re-keyed on `(TenantId, SagaId)` to match.
  **If you have an existing saga database, run the upgrade script for your provider**
  (`SagaTimeouts.Upgrade.sql`, shipped in the SQL Server and Oracle packages). The create scripts are
  unguarded, so re-running them against a provisioned database will error; the upgrade scripts guard
  each statement on the condition it repairs and are safe to run repeatedly. Execute them with a tool
  that honours batch separators. A database provisioned from the current create script already has the
  correct shape and needs nothing.
  `SagaState.TenantId`'s documentation now states plainly that **the strength of this binding differs by
  store**, and that a populated value does not by itself mean the store refuses a cross-tenant read —
  under the weaker shape the row leaves the database and enters your process before it is rejected,
  which is materially different for compliance, for memory, and for a crash dump.

- **A cloud-snapshot archive sample taught permanent data loss.** The manual archive runner wrote events to
  cold storage, discarded the returned watermark, and deleted hot events up to the version it had *requested*
  rather than the version cold storage had durably stored. On any partial or deferred cold write it deleted
  the only surviving copy. The sample and its README now mirror the framework's own archive seam.

- **Saga stores now scope tenant access on every keyed path, and refuse rather than guess when they
  cannot.** Previously the four document-store providers (MongoDB, Cosmos DB, DynamoDB, Firestore)
  persisted a tenant on each saga and never filtered on it, so a read keyed by saga id could return
  another tenant's saga. On Cosmos, a save at another tenant's saga id read that tenant's document for
  its version, found the versions in agreement, and **overwrote it** — optimistic concurrency was
  satisfied because the version checked belonged to the victim.
  All four now carry the tenant as a first-class, filterable field and check ownership on every keyed
  operation, including the read-modify-write path that no query filter can cover. Purges scope to the
  caller's tenant or refuse. **A tenancy violation now raises a distinct exception type**, so it cannot
  be mistaken for a concurrency conflict and retried indefinitely.
  **Retry classifiers now refuse to retry a tenancy violation.** Both retry surfaces previously defaulted
  to retrying an unrecognised exception, so the new distinct tenancy type would have been retried
  indefinitely — a caller looping forever on a write that can never succeed. The floor composes with
  `AND`, so a consumer's own predicate can narrow what is retried but never widen it back.
  **Integration coverage for these paths is still being written**; the behaviour is implemented and
  verified by build and unit tests only.

- **Oracle snapshot pruning ignored tenancy entirely and could delete another tenant's snapshots.** The
  age-based prune declared a tenant predicate and then never placed it in the statement, so the `DELETE`
  matched on aggregate and version alone. A prune run by one tenant removed **every** tenant's snapshots
  for that aggregate below the cutoff. Snapshots are rebuildable from the event stream, so this is a
  loss of the optimization rather than of history — **replay after such a prune is correct but slow.**

- **SQLite and SQL Server snapshot stores now apply tenant predicates unconditionally**, matching the key
  their writes already use. Previously a read or delete taken without a tenant context emitted no tenant
  filter and could match any tenant's row.
  **Oracle briefly regressed during this change and is now fixed.** An interim revision compared against
  `NVL(@TenantId, '')`, but Oracle converts the empty string to `NULL`, so that predicate was never true and
  a single-tenant host could not read back the snapshots it wrote. Oracle now uses `TENANTID IS NULL` for
  the untenanted partition, which is the only predicate that can address it on that platform. Confirmed
  against a live Oracle instance.

- **SQLite snapshot store: an unscoped read could return another tenant's snapshot.** The write path
  stored every row under a `COALESCE(@TenantId, '')` sentinel and keyed the upsert on
  `(AggregateId, AggregateType, TenantId)` — the tenant was always part of the key. The read and delete
  paths, however, emitted a tenant predicate only when a tenant context was present, so a read taken
  **without** one carried no tenant filter at all and matched any tenant's row for that aggregate.
  Neither half was wrong on its own; they disagreed about whether the tenant is part of the key. Reads
  and deletes are now unconditional and agree with the write. **A single-tenant host is unaffected** —
  its rows live under the sentinel and continue to match. **A multi-tenant host that ever resolved a
  snapshot outside a tenant scope should treat those reads as suspect.**

- **Snapshots are now keyed by tenant on every persistent store, so two tenants holding the same aggregate
  no longer overwrite each other.** The snapshot key was
  `(AggregateId, AggregateType)`. In a multi-tenant host the second tenant's save matched the first
  tenant's row and replaced it, and the save API reported success. No column distinguished the survivors,
  so the loss was not detectable from the data afterwards.
  The tenant now participates in the upsert's match key, not only in the inserted columns. Writing a
  discriminator without keying on it would leave the original key in place and lose data while appearing
  fixed.
  **Every persistent snapshot store now implements tenant scoping:** SQL Server, PostgreSQL (both
  providers), Redis, SQLite, Oracle, MongoDB, Cosmos DB, DynamoDB, Firestore and in-memory. Snapshot
  decorators — compression and encryption — forward the tenant rather than dropping it, so a snapshot
  passing through them keeps its owner.
  **Conformance coverage lags the implementation.** The provider conformance suites do not yet exercise
  tenant isolation on most stores, and two providers have no snapshot conformance suite at all. The
  behaviour is implemented on every store; it is not yet independently verified on every store.
  **Single-tenant hosts are unaffected on every provider.** Tenant scoping is conditional: an unscoped
  host emits no tenant column and its schema is unchanged.
  **Multi-tenant hosts must update their snapshot table.** The published schema declares the tenant
  column `NOT NULL` and includes it in the primary key. It carries **no default**, deliberately: the
  tenant is a component of the row's identity, not an optional filter, and a key column is not
  defaulted. With a default, an `INSERT` that omitted the tenant would land the row silently in the
  untenanted partition, making "I forgot to supply the tenant" indistinguishable from "this row is
  deliberately untenanted." Without one, that statement fails outright. Every published schema, sample
  script and initializer declares the column this way.

- **Shipped database schemas in the documentation and samples did not match the columns the code writes — including one that instructed storing personal identifiers in plaintext.** Several `CREATE TABLE` scripts published in the documentation and sample projects had drifted from the code that reads and writes those tables, and a consumer who provisioned from them got a database the framework cannot use correctly.
  **If you provisioned any of the following from our documentation or samples, check your schema:**
  - **GDPR erasure request table.** The published schema declared the data-subject identifier as a plaintext column and omitted most of the columns the store writes. **The store hashes that identifier before persisting it** (keyed HMAC-SHA-256 with a required pepper) and never stores it in the clear. A consumer following the published script created a table whose column set the store could not populate, and whose naming invited storing subject identifiers in plaintext — on the page describing how to honour erasure requests. **The erasure store provisions its own schema and always did; the published script should never have been there and has been removed.** Both the SQL Server and PostgreSQL erasure stores create their tables on first use.
  - **Event store tables.** Four published schemas were not merely missing columns but used different column names than the insert path, so a consumer following them failed on the first append.
  - **Event store payload column nullability.** Sample schemas declared the event payload column `NOT NULL`, while GDPR erasure works by nulling that column. Erasure against a schema provisioned from those samples could not succeed — and the failure surfaced only when a data subject exercised a right.
  All published schemas now match the code that writes them, and the schemas the framework provisions itself are no longer duplicated in documentation where they could drift again.

- **PostgreSQL projection store validates filter and order-by property names, closing a SQL-injection vector.** `PostgresProjectionStore` interpolated projection filter keys and `QueryOptions.OrderBy` values directly into the generated SQL, so a crafted property name could break out of the JSON-path expression. Both are now validated against a strict identifier pattern and rejected with `ArgumentException` before any SQL is built, matching the SQL Server projection store, which was already guarded. The tenant predicate was already parameterized and was never exposed.
- **`IntervalSnapshotStrategy` rejects a non-positive interval.** Constructing the strategy with an interval of zero or a negative value now throws at construction, instead of silently never taking a snapshot.
- **Single-tenant applications can resolve a saga store again.** The SQL Server, PostgreSQL, and Oracle saga registrations did not register a default `ITenantContext`, so resolving `ISagaStore` in an application that had not configured multi-tenancy threw at resolve time. All three now call `AddDefaultTenantContext()` (as the other 11 store registrations already did); it is `TryAdd`-based, so an application that registers ambient multi-tenancy still wins and the tenant-isolation guarantee is unchanged.
- **Snapshot encryption now applies on the keyed store-resolution path.** When a snapshot store is registered **keyed** (e.g. `"default"`, the shape the GDPR snapshot-erasure / repository path resolves), `AddSnapshotEncryption()` now re-registers the encrypting decorator **keyed-if-keyed**, so a `[PersonalData]` snapshot field resolved through `GetRequiredKeyedService<ISnapshotStore>("default")` is encrypted at rest. Previously the decorator was re-registered non-keyed, leaving the keyed resolution pointing at the bare store and persisting personal data in plaintext — a crypto-shred bypass.
- **`SagaManager` no longer re-runs a completed saga.** When an event arrives for a saga already in `SagaState.Completed`, `SagaManager` now short-circuits at load time — skipping **both** the handler invocation and the save (no spurious version bump on a finished workflow) — matching `SagaCoordinator`. The event that itself completes the saga still proceeds. See [Sagas → Optimistic Concurrency](docs-site/docs/sagas/index.md#optimistic-concurrency).
- **Event-sourced aggregates whose events implement `IDomainEvent` directly could never be reloaded.** `AggregateRoot.RaiseEvent` stamped an event's version only for events deriving from `DomainEvent`; an event that implemented `IDomainEvent` directly was silently left unversioned, so any aggregate whose stream reached two or more such events threw `EventStreamContiguityException` on reload. The read path no longer consults the payload's version at all — the event store's recorded version is authoritative and is carried alongside each event on replay. Existing event data is unaffected and no migration is required.
- **Tiered event storage reads through to the cold tier on a hot-tier miss.** `UseTieredStorage(...)` now binds the read-through decorator onto the event store that every reader resolves, so once aged events are archived and trimmed from the hot tier, loading a stream transparently reads the older events back from cold storage instead of returning truncated history. The background archive service and the default `IEventStoreArchive` bind the raw hot tier only, so trimming never reads through cold; tiered storage fails fast at startup if the configured hot store cannot archive rather than silently skipping the archive.
- **SQLite event store returns the canonical no-position result on an empty append.** Appending an empty event batch now returns `null` (no position) rather than `0`, matching the cross-provider no-position contract so callers can no longer misread a `0` as a real stream position.
- **SQLite event store reports a concurrency conflict instead of an infrastructure error.** A concurrent append that loses the version race now returns a normal concurrency-conflict result (the same shape every other event store returns), re-reading the actual version on a fresh connection, rather than surfacing a lower-level connection exception — so optimistic-concurrency retry loops behave consistently across all event-store providers.
- **Projection replay applies the upcasting pipeline.** Events are now run through the registered upcasters during projection rebuild/replay, so projections built from older event versions see the same upcasted shape as live dispatch.
- **Saga-store tenant-drift guard (`Excalibur.EventSourcing`)** -- `TenantRoutingSagaStore` records the tenant on load and asserts it equals the ambient tenant on save, failing fast on cross-tenant drift.
- **Postgres saga SQL identifier validation (`Excalibur.Saga.Postgres`)** -- a `SagaSqlValidator` now whitelist-validates schema/table identifiers (SQL-injection defense-in-depth), matching the SQL Server saga store.
- **Event-sourcing fail-closed cluster (`Excalibur.EventSourcing` + `Excalibur.Domain` + `Excalibur.EventSourcing.Redis`)** -- snapshot upgrade is fail-closed, eventually-consistent staging recovery re-stages idempotently, erased-event replay honors the `$erased` sentinel, the `AggregateRoot` base `ApplySnapshot` is fail-closed (symmetric with `CreateSnapshot`), and Redis new-aggregate creation requires an empty stream (optimistic concurrency).
- **Saga `LoadAsync` type-isolation across providers (`Excalibur.Saga.SqlServer`/`.Postgres`/`.MongoDB`)** -- a saga load no longer risks cross-contaminating state across distinct saga types.
- **Elasticsearch audit `DeleteByQuery` honors the bounded batch size, and projection exact-match field naming derives from the declared mapping (`Excalibur.Data.ElasticSearch`)**.
- **Event-sourcing concurrency hardening (`Excalibur.EventSourcing` + `Excalibur.Dispatch`)** -- the snapshot-tracking dictionary is now bounded (cap ≈ 1024, re-derive on miss) to prevent unbounded growth for high-cardinality aggregates; `EventVersionManager`'s upgrader map is now thread-safe (`ConcurrentDictionary` + lock, matching `SnapshotVersionManager`); and a handler-warmup-cache TOCTOU NRE on first dispatch racing `FreezeCache()` was closed with a single local-copy read.
- **`GlobalStreamProjectionHost` saves the cursor map before advancing the checkpoint (`Excalibur.EventSourcing`)** -- the checkpoint (the source of truth) was saved **before** the cursor map and the pending-cursor buffer was cleared only on the success path, so a crash or `SaveCursorMapAsync` throw could leave the checkpoint advanced ahead of a durable cursor map (restart divergence) and grow `_pendingCursorUpdates` unboundedly under repeated save errors. The order is inverted to **cursor-map first → checkpoint last** (both the periodic flush and the graceful-shutdown flush), so the checkpoint is never ahead of a durable cursor map, and the pending buffer is bounded by clearing/rebuilding it on the error path too.
- **Snapshot store round-trips metadata and guards against version regression (`Excalibur.EventSourcing.SqlServer`)** -- snapshot save/load dropped the `Metadata` dictionary and could overwrite a newer snapshot with an older one. A `Metadata` column now round-trips, and the MERGE updates only `WHEN MATCHED AND source.Version > target.Version`.
- **Projection hosts no longer silently skip poison events (`Excalibur.EventSourcing`)** -- `AsyncProjectionProcessingHost` and `ProjectionRebuildService` skipped an undeserializable or `null`-deserializing event and advanced past it (silent read-model drift), unlike the-fixed `GlobalStreamProjectionHost`. Per Amendment 4: the **continuous `AsyncProjectionProcessingHost` halts on a deserialize-poison event** (stops without advancing the checkpoint, so the position is re-attempted on the next read); the **one-shot `ProjectionRebuildService` fails the rebuild** (rethrows to a `Failed` state, partial state not persisted — no checkpoint, nothing reprocessed). An **apply** failure is **recorded-not-halted in the shared-checkpoint `AsyncProjectionProcessingHost`** (per-projection error + health + observability; read model rebuildable) because halting the shared checkpoint would force the succeeded projections to re-apply the event.
- **Global-stream ordering + projection poison-halt (`Excalibur.EventSourcing`)** -- the global stream orders and pages by `GlobalPosition` (was per-aggregate `Version`, which skipped and duplicated projection events); the projection host halts on a poison (undeserializable/unappliable) event instead of advancing the checkpoint past it.
- **Aggregate rehydration (`Excalibur.EventSourcing`)** -- `GetByIdAsync` throws on an undeserializable/null event instead of silently skipping it and returning a corrupt source-of-truth aggregate.
- **Saga optimistic concurrency (`Excalibur.Saga.SqlServer`)** -- the SQL saga store now *enforces* optimistic concurrency (store-owns-increment CAS that throws `ConcurrencyException` on a stale write) instead of incrementing a version it never checked.
- **Elasticsearch/OpenSearch projection index names are fully lowercased** -- The index-name convention lowercased only the projection type name, not the consumer-supplied `IndexPrefix`/`IndexName`. An uppercase segment (e.g. an environment-derived `Development`) produced names like `co-transactions-transaction-Development`, which Elasticsearch/OpenSearch reject with a 400 `invalid_index_name_exception` ("must be lowercase") — surfacing as an inline-projection failure during `SaveAsync`. `ElasticSearchProjectionIndexConvention.GetIndexName` and `OpenSearchProjectionStore.GetIndexName` now lowercase the entire composed name (prefix included). No consumer change required.
- **Inline/async projections resolve scoped stores from a scope, not the root provider** -- `InlineProjectionProcessor` (singleton, invoked from `SaveAsync` via `EventNotificationBroker`) and `AsyncProjectionProcessingHost` (singleton `BackgroundService`) passed their captured **root** `IServiceProvider` to each projection's apply delegate, which resolves the **scoped** `IProjectionStore<T>`. Under DI scope validation (the default in the Development host, and the path Quartz jobs exercise) this threw `AggregateException` → *"Cannot resolve scoped service 'IProjectionStore`1[…]' from root provider."* Both now resolve each projection in a freshly created `IServiceScopeFactory` scope (also isolating scoped state across concurrently-applied projections). Notification handlers in `EventNotificationBroker` are likewise resolved from a scope. Latent since inline projections shipped; surfaces whenever projection stores are scoped (SQL Server/Mongo/Elasticsearch/etc.) and scope validation is enabled. Added a scoped-store-under-validation regression test.
- **AddExcaliburAdvancedSagas DI trap** -- Method registered middleware requiring unregistered services. Fixed by deleting Model B entirely.
- **SagaOrchestration sample** -- Rewritten from procedural steps to event-driven choreography using framework types (`SagaBase<T>`, `ISagaTimeout<T>`).
- **ProjectionContext.Replay guard** -- `ProjectionContext.Replay(globalPosition)` now throws `ArgumentOutOfRangeException` for negative values, preventing invalid replay state.
- **ExistsAsync extension method** -- `IProjectionStore<T>.ExistsAsync(id, ct)` checks projection existence without full deserialization. Providers implement `IExistsProjectionStore<T>` escape hatch for optimized paths (e.g., SQL `SELECT TOP 1 1`, CosmosDB `HEAD`); fallback uses `GetByIdAsync` + null check.
- **DistinctValuesAsync extension method** -- `IProjectionStore<T>.DistinctValuesAsync(propertyName, filters, ct)` returns distinct property values for filter dropdown faceting. Providers implement `IDistinctValuesProjectionStore<T>` for native queries (e.g., SQL `DISTINCT`, MongoDB `distinct()`); fallback uses reflection.
- **AddProjection&lt;TProjection, TConfig&gt;()** -- Explicit generic registration for `IProjectionConfiguration<T>` implementations. AOT-safe alternative to `AddProjectionsFromAssembly()` assembly scanning.
- **Provider-specific QueryPagedAsync/QueryCursorAsync** -- Single-roundtrip pagination overrides via ISP sub-interfaces: `IPageableProjectionStore<T>` (SqlServer `COUNT(*) OVER()`, CosmosDB/MongoDB parallel count) and `ICursorProjectionStore<T>` (DynamoDB `ExclusiveStartKey`/`LastEvaluatedKey` with opaque cursor tokens). Eliminates N+1 roundtrips for paged/cursor queries.
- **AddElasticSearchProjectionStore&lt;T&gt;()** -- Builder chain extension on `IEventSourcingBuilder` for single-projection ES store registration. Two overloads: options-based and URI-based. Bridges to existing `IServiceCollection` extensions.
- **IIndexMappingConvention** -- Pluggable ES index mapping conventions. Single-method ISP interface (`ConfigureMappings`) with `DefaultIndexMappingConvention` singleton pass-through. Configurable via `ElasticSearchProjectionStoreOptions.IndexMappingConvention`.
- **AOT-safe serialization options** -- Consumer-provided `JsonSerializerOptions` property on CosmosDB and DynamoDB projection store options for AOT-safe serialization via source-gen `JsonSerializerContext`. Consolidated 15+ scattered IL2026/IL3050 suppressions to file-level pragmas. Added `[DynamicallyAccessedMembers]` on TProjection for CosmosDB, DynamoDB, and ElasticSearch stores.
- **Flat projection storage across all document-store backends** -- Removed the `data: {... }` envelope wrapper from MongoDB, CosmosDB, and DynamoDB projection stores. Projection fields now live at the document root alongside lightweight `_projection` metadata (id, type, updatedAt). ElasticSearch was flattened previously; all four backends now share the same flat storage pattern. Consumer query repositories using `ElasticRepositoryBase<T>` should remove `data.` field path prefixes. **Breaking change** for consumers with custom queries against the old `data.*` field paths or deserializing the envelope `MongoDbProjectionDocument`/`CosmosDbProjectionDocument` types.
- **MongoDbRepositoryBase\<T\>** -- Base class for custom MongoDB query repositories sharing projection collections, matching the existing `ElasticRepositoryBase<T>` pattern. Includes `IMongoDbRepositoryBase<T>` (CRUD) and `IMongoDbRepositoryBaseQuery<T>` (query) ISP interfaces, plus `MongoDbProjectionCollectionConvention` for consistent collection naming.
- **CosmosDbRepositoryBase\<T\>** -- Base class for custom CosmosDB query repositories sharing projection containers. Includes `ICosmosDbRepositoryBase<T>` (CRUD) and `ICosmosDbRepositoryBaseQuery<T>` (SQL query) ISP interfaces, plus `CosmosDbProjectionContainerConvention` for consistent container naming.
- **DynamoDbRepositoryBase\<T\>** -- Base class for custom DynamoDB query repositories sharing projection tables. Includes `IDynamoDbRepositoryBase<T>` (CRUD) and `IDynamoDbRepositoryBaseQuery<T>` (scan) ISP interfaces, plus `DynamoDbProjectionTableConvention` for consistent table naming.
- **MongoDB regex injection in projection queries** -- `BuildContainsFilter` now uses `Regex.Escape()` before constructing `BsonRegularExpression`, preventing regex metacharacters in filter values from being interpreted as patterns.
- **DynamoDB partition key collision** -- `DynamoDbProjectionStore` now preserves the original partition key value in `_projection.origPk` metadata when a projection property name collides with the configurable partition key name. Restored transparently on read.
- **MongoDbTenantEventStoreResolver MongoClient leak** -- Cached tenant event stores held undisposed `MongoClient` instances (leaking connection pools since MongoDB.Driver 3.x makes `MongoClient` `IDisposable`). Resolver now implements `IAsyncDisposable` with proper `_clientCache` tracking and ordered disposal.
- **Money value object STJ deserialization** -- `Money` had two parameterized constructors with no `[JsonConstructor]`, causing `NotSupportedException` during System.Text.Json deserialization (e.g., in ElasticSearch projections). Added private `[JsonConstructor]` constructor. Also added defensive `[JsonConstructor]` to `Address` to prevent the same issue if a second constructor is ever added.
- **Load balancer thread-safety** -- `WeightedRoundRobinLoadBalancer` counters now use `Interlocked.Increment`; both load balancers add `volatile` to snapshot fields for correct double-checked locking
- **dependency-review-action@v5 → v4** -- CI security workflow referenced non-existent action version
- **Nullability test fixes** -- `DataProcessingBuilderShould` CS8764 (`DbConnection.ConnectionString` override) and `EphemeralProjectionEngineExtendedShould` CS8620 (FakeItEasy `Returns` type inference)
- **Saga flaky test family** (`Excalibur.Saga.Tests.StateMachine.*` under parallel load) resolved via xUnit `CollectionDefinition(DisableParallelization=true)` -- confirmed by 20× shard-08 iterations

#### Change data capture

- **The Postgres GDPR compliance store had no tenant term, so one tenant could revoke another's consent.**
  Consent, erasure-log and subject-access rows carried no tenant discriminator, and the consent upsert
  conflicted on `(subject_id, purpose)` alone. Two tenants recording consent for the same data subject
  collapsed onto a single row: one tenant's withdrawal silently revoked the other's grant, and a grant
  silently reinstated a consent the other tenant's subject had withdrawn. Reads keyed the same way, so one
  tenant's `legal_basis` was returned to another. The tenant term is now bound at every SQL site and leads
  every key. The three tables are also provisioned rather than assumed to exist, with `tenant_id TEXT NOT
  NULL` in each primary key — `NOT NULL` is load-bearing rather than stylistic, because `NULL != NULL` makes
  every untenanted row distinct and silently disables the constraint it appears to add. The MongoDB
  compliance store carried the same defect — a unique index on `(subject_id, purpose)` with no tenant term,
  so the collapse was enforced by the database itself — and is fixed alongside it. **Migration:** existing
  consent, erasure-log and subject-access rows have no tenant value; assign them one before applying the
  new keys, or rows that belong to no tenant stop matching every tenant-scoped read.

- **Consumer-facing messages no longer cite internal document numbers.** Package descriptions, a
  `NotSupportedException` raised on an unsupported change feed mode, and the strings the SOC2 control
  validators emit into compliance reports all referenced internal architecture-decision identifiers that
  are not published with the framework. The compliance-report case was the least appropriate: those
  strings reach an auditor, not a developer.
  Every technical statement is unchanged; only the unresolvable reference was removed.

- **Firestore CDC state store enforces monotonic-forward position updates.** The Firestore CDC state store now performs its watermark update inside a Firestore transaction with a read-in-transaction compare-and-set, rejecting an out-of-order (older-over-newer) position with `FirestoreStalePositionException` instead of silently overwriting a newer checkpoint under concurrency.
- **Vault key-suspension check fails closed on a missing mount.** `VaultKeyProvider` previously swallowed every HTTP 404 when checking whether a key was suspended — including a *missing suspension mount* — so if the KV mount became unavailable mid-run a suspended key could read as active (fail-open). The suspension check now propagates a mount-missing 404 at every public seam (`IsKeySuspendedAsync`, `GetKeyAsync`, and the key-listing path), so a key whose suspension state cannot be confirmed is treated as unusable rather than active. **Security fix.**
- **CDC checkpoint never advances past an unprocessed change (`Excalibur.Cdc` + provider processors)** -- every processor routes its per-iteration decision through a single pure `CdcFatalGuard.Decide(...)`: success advances, a fatal fault stops loudly, a transient fault reconnects from the un-advanced checkpoint. `DynamoDbCdcProcessor` no longer masks the original exception on a mid-batch state-store save. See [CDC Troubleshooting](docs-site/docs/operations/cdc-troubleshooting.md#during-the-restore-database-unavailable).
- **CDC fatal-error handoff guard (`Excalibur.Cdc` + provider processors)** -- a fatal change-feed error now flows through a single `CdcFatalGuard.Decide(...)` returning a `CdcFatalDecision` (advance-checkpoint / stop / reconnect), so the five CDC processors share one consistent fatal-handling policy instead of each diverging.
- **Serializer-agnostic Cosmos checkpoint document (`Excalibur.Data.CosmosDb`)** -- the change-feed checkpoint document is now dual-annotated (`[JsonPropertyName]` for System.Text.Json **and** `[JsonProperty]` for Newtonsoft) on all four properties, so durable continuation is no longer inert under the Cosmos SDK v3 default (Newtonsoft) client.
- **SqlServer leader-election `DisposeAsync` no longer hot-spins on error, and renewal filters `OperationCanceledException` (`Excalibur.LeaderElection.SqlServer`)**.
- **Leader-election renewal timestamps are read lock-free without a torn read (`Excalibur.LeaderElection.Redis`/`.Postgres`/`.SqlServer`)** -- the last-successful-renewal time was a multi-field `DateTimeOffset` read outside the lock in the renewal loop but written inside it, so a torn read could miscompute the grace/split-brain window. All three stores now store ticks in a `long` and read/write via `Interlocked.Exchange`/`Read`.
- **DynamoDB cursor pagination reports a true total and fills each page (`Excalibur.Data.DynamoDb`)** -- `QueryCursorAsync` issued a full `Select.COUNT` scan **per page** and reported a truncated partial page as the `TotalCount`. It now fills each page to `pageSize` *matched* items by looping `LastEvaluatedKey` (DynamoDB's `Scan` `Limit` applies pre-filter), computes the true total once and carries it in the cursor (`[pk, total]`) for ≤1 COUNT scan per walk, and returns a `null` cursor on exhaustion (no short page with a phantom continuation cursor).
- **CDC processors advance the commit position only at the batch boundary (`Excalibur.Cdc.DynamoDb` + `Excalibur.Cdc.Postgres`)** -- the DynamoDb processor advanced its shard iterator **before** handling records (loss on a mid-batch throw); it now advances only after the whole batch is handed off and re-acquires via `AFTER_SEQUENCE_NUMBER` of the last handled record on a throw. The Postgres processor adds a durable commit-boundary WAL-ack (`ConfirmCommitAsync`), removing the per-message status advance + mid-transaction position save.
- **Handler scope resolution now detects *transitively* scoped constructor dependencies (`Excalibur.Dispatch`)** -- the scope resolver inspected only a handler's **direct** constructor dependencies for a `Scoped` lifetime, so a handler that reached a scoped service through a `Transient` intermediary was still resolved from the root container — a captive dependency (silent under `ValidateScopes=false`). The resolver now walks the constructor-dependency graph recursively (cycle-guarded, registration-metadata only, biasing to a scope on an unprovable edge), so a transitively-reachable scoped dependency correctly forces a per-dispatch scope. The root-resolvable hot path (transient/singleton-only graphs) is unchanged and cached. See.
- **CDC checkpoint (`Excalibur.Cdc.SqlServer`)** -- the checkpoint no longer advances past a swallowed failed change when a later change to the same table succeeds.
- **SQL Server CDC builder registers the CdcJob factory** -- `AddCdcProcessor(cdc => cdc.UseSqlServer(...))` now also registers `IDataChangeEventProcessorFactory`, so configuring SQL Server CDC makes `CdcJob` resolvable without a separate call. The focused `AddSqlServerCdcJob(IConfiguration)` entry point remains for job-only workers that don't set up the full CDC processing builder.
- **CdcJob processor factory never registered** -- `CdcJob` depends on `IDataChangeEventProcessorFactory`, but no DI extension registered it — Quartz activation failed with *"Unable to resolve service for type 'IDataChangeEventProcessorFactory'"*. Added a single feature-registration entry point `services.AddSqlServerCdcJob(IConfiguration)` (in `Excalibur.Jobs.Cdc`, namespace `Microsoft.Extensions.DependencyInjection`) that binds `CdcJobOptions` from `Jobs:CdcJob` and `TryAdd`s the processor factory plus its SQL Server data-access policy factory. Updated the `CdcJobQuartz` sample (its `AddCdcProcessor()` call never registered the factory despite the comment) and added an `ActivatorUtilities` regression test.
- **CDC SQL Error 313 stale LSN recovery** -- SQL Error 313 ("insufficient arguments") thrown by CDC table-valued functions when LSN falls outside the valid range (e.g., after CDC cleanup jobs) now triggers graceful stale position recovery. Dual-layer defense: (1) defensive pre-check in `CdcChangeDetector.EnqueueTableChangesAsync` validates lastLsn against `fn_cdc_get_min_lsn` per capture instance and resets checkpoint proactively; (2) error code 313 added to `CdcStalePositionDetector.StalePositionErrorNumbers` as safety-net catch filter. New `StalePositionReasonCodes.TvfInsufficientArguments` reason code for diagnostics.
- **CDC adaptive polling error backoff** -- `CdcProcessingHostedService` now distinguishes no-work cycles (normal delay) from error cycles (exponential backoff). Consecutive errors increment a backoff multiplier capped at 5× `PollingInterval`, reset to 1× on first successful cycle. Prevents tight error-retry loops under sustained failure conditions.
- **CDC SQL timeout from range queries** -- Reverted `fn_cdc_get_all_changes` from range query `(@fromLsn, @maxLsn)` to point query `(@lsn, @lsn)`. The TVF materializes ALL rows in the `[fromLsn, toLsn]` range before `TOP`/`WHERE` filtering, causing execution timeouts on high-volume tables with large checkpoint gaps. Point queries bound the TVF scan to a single LSN. The outer loop in `ProducerLoopCoreAsync` handles LSN-by-LSN advancement.
- **CDC per-row log noise** -- Demoted `DataChangeEventProcessor.LogChangeEventProcessed` from `Information` to `Debug`. Per-row success logging flooded consumer logs with hundreds of identical lines per poll cycle. The batch summary at `CdcChangeApplier.LogCompletedProcessing` already provides operator-level Information totals.
- **CDC batch checkpoint data loss** -- Fixed critical bug where `onFatalError`-swallowed exceptions allowed later same-table events to advance the checkpoint past the failed event, permanently skipping it. The table is now removed from checkpoint tracking on failure, ensuring the failed event is reprocessed on the next cycle.
- **CDC SqlServer XML doc improvements** -- Added XML documentation to `ICdcRepository`, `IDatabaseOptions`, and `DataChangeEventProcessor` in `Excalibur.Cdc.SqlServer`. No behavioral changes.
- **CachingMiddleware** -- explicit null check on `DeserializeCachedValue` return (was `null!`); swallowed `ICachePolicy` exceptions now logged via `LogWarning`

#### Compliance, auditing and access control

- **Stores could throw `NullReferenceException` the first time two threads used them at once.** Every store
  that connects on first use — across MongoDB, Cosmos DB, Firestore, DynamoDB, PostgreSQL, Elasticsearch and
  OpenSearch — built its client, database handle and collection handle as separate assignments with no
  synchronisation. A second caller arriving mid-sequence saw the client already set, skipped the remaining
  setup, and used a handle that was still null. The window is a few instructions wide, so it appeared
  intermittently and only under load — the ordinary shape of a web application serving concurrent requests
  immediately after start-up, where it was most likely to strike and least likely to be reproduced. Two
  stores were seen failing this way in a single continuous-integration run, one of them on operations
  against unrelated records that could not otherwise contend. Initialisation is now serialised and runs
  exactly once per store, so no caller can observe a partly-built store. No API changed and no
  configuration is required.
  Two further faults in the same area are fixed with it. Stores that had acquired a lock still published
  their "ready" flag without a memory barrier, so a caller taking the fast path could see a store report
  itself ready while the handles it was about to use were not yet visible to that thread — benign on x64,
  observable on arm64 (AWS Graviton, Apple silicon, Windows on ARM). And where a lock was held without
  re-checking that flag after acquiring it, a waiting caller repeated the whole of initialisation,
  re-running index and schema creation rather than merely wasting a round trip.

- **Erasure and legal-hold reads were not scoped to a tenant.** A caller that omitted the tenant argument,
  or supplied another tenant's identifier, could read records belonging to a different tenant, including
  case references. Scoping is now applied across all three data-inventory implementations. The conformance
  kit could not previously observe this at all — with no tenant scope change between writes, its isolation
  check was comparing names rather than isolation — so it gains an explicit scope switch, declared as a
  required member so that a provider cannot silently omit it.

- **The Polly circuit breaker never executed. If you registered it, you still got the built-in breaker.**
  `ICircuitBreakerFactory.GetOrCreate` declared a concrete return type, and that class declares no virtual
  members — so the Polly implementation could not override anything and instead re-declared every member
  with `new`. `new` hides rather than overrides and binds by the *static* type, so every caller, holding the
  declared concrete type, reached the built-in breaker's code. The Polly package was referenced, registered,
  constructed, and inert. The same wrapper also replaced your `CircuitBreakerOptions` with defaults on the
  way through, so any thresholds you configured were discarded. `GetOrCreate` now returns the
  `IResiliencePattern` abstraction that both breakers already implemented, and the Polly factory returns its
  adapter directly. **This is a breaking signature change**: if you assign the result to a variable typed as
  the concrete breaker, change it to `IResiliencePattern` (or `var`). If you selected Polly for its
  behaviour — its half-open probing and its metrics — you were not getting it before and are now.

- **Purpose-based key selection never worked in the Vault key provider.** `RotateKeyAsync` accepted a
  `purpose` and did not persist it, key metadata hardcoded the purpose to null, and `ListKeysAsync` then
  filtered on that field — so `GetActiveKeyAsync` with any non-null purpose could not return a key, for
  any key, under any configuration. The feature was inert rather than unreliable, on a shipped compliance
  provider. The purpose is now persisted alongside the key and read back into its metadata. Rotating with
  a null purpose preserves an existing one rather than erasing it, so a caller that rotates without
  restating the purpose does not silently drop it.

- **The legal-hold stores leaked the raw database exception when a hold was placed twice.** `ILegalHoldStore`
  requires `InvalidOperationException` for a duplicate, and both the SQL Server and PostgreSQL stores let
  the provider's own exception escape instead — SQL Server errors 2627 and 2601, PostgreSQL SQLSTATE 23505.
  A consumer writing `catch (InvalidOperationException)` therefore handled the duplicate correctly against
  the in-memory store and **missed it entirely against a real database**, so a legal hold could fail to
  register without the caller noticing. Both providers now translate it and preserve the original as
  `InnerException`.

- **Audit queries are scoped to the ambient tenant instead of filtering on a caller-supplied one.**
  A query that omitted the tenant returned every tenant's audit events, and a query naming another
  tenant returned theirs. Four audit stores carried the defect. The tenant term is now bound from
  the ambient context on every read and the caller-supplied argument is not consulted — matching
  the behaviour our documentation already described. Hosts that relied on passing a tenant argument
  to read another tenant's audit trail were relying on a disclosure bug; use an ambient scope.

- **Conformance kits are attributed to the correct package and path**, including in two compliance
  checklists, and an unsupported test count has been dropped rather than replaced with another.

- **`AddMongoDbComplianceStore` now produces a resolvable store.** Both overloads register the
  single-tenant default context that `MongoDbComplianceStore` requires, so calling either one and
  nothing else yields a working `IComplianceStore` instead of throwing on first resolve. Hosts that
  compose multi-tenancy are unaffected — the ambient context still wins.

- **The audit annotation store binds its untenanted sentinel as a parameter instead of interpolating
  it into the statement text.** The interpolated form was safe only by accident — the value is a
  framework constant, never consumer input — but it placed a framework value inside a SQL string, a
  shape that stays safe only while nobody changes where the value comes from. The predicate is now
  byte-identical to the one the audit store emits.

- **`SqlServerAuditAnnotationStoreOptions.EventsTableName` is validated as non-empty at startup.**
  An annotation derives its tenant by joining the audit events table. With the name blank the store
  did not fail loudly — it resolved a join against the wrong table and every tenancy predicate
  silently matched nothing.

- **Registering separation-of-duties enforcement with an empty policy store now fails at startup.** With
  zero policies loaded, every separation-of-duties check reports "no conflicts" regardless of the grants
  held — enforcement is registered, advertised, and completely inert, and the result is indistinguishable
  at evaluation time from a genuinely conflict-free request. A startup check now throws when the configured
  policy store loads no policies, naming the store type. Load the policy set the deployment expects, or do
  not register separation-of-duties enforcement on hosts that genuinely have none.

- **Disabling automatic schema creation now verifies the schema exists instead of assuming it.** With
  `AutoCreateSchema` set to `false`, the compliance stores created nothing, checked nothing, and marked
  themselves initialised. A deployment that manages its own schema — the reason to disable the option —
  got a store that reported itself ready against a database it had never looked at, and the first
  indication of a missing table arrived later, at an unrelated call site.
  The disabled path now verifies the schema is present and fails at initialisation with a message naming
  what is missing. Applies to the erasure, legal-hold and data-inventory stores on both the PostgreSQL
  and SQL Server providers.
  **The default is unchanged.** If you rely on automatic creation nothing about your setup changes; if
  you disable it, a missing schema is now reported when you start rather than when you first use the
  store.

- **Google Cloud Logging audit exporter now includes audit-event metadata.** The exporter previously dropped the `Metadata` dictionary from an audit event; it now emits each entry as a flat `metadata.<key>` field on the log payload (Google Cloud's payload model is string-keyed and cannot nest), so custom audit metadata is no longer silently lost.
- **JSON serializers fail loud on empty/null instead of returning silent `null`.** `DispatchJsonSerializer` deserialization now throws `SerializationException` on an empty payload (and on a `null` result for a non-nullable type), and the JSON event serializers (`JsonEventSerializer`/`AotJsonEventSerializer`) now wrap **write-path** failures in `SerializationException` — aligning the whole `ISerializer` family on one null/empty poison-signal contract instead of masking data loss. **Behavior change** — see [Serialization → Troubleshooting](docs/serialization/troubleshooting.md).
- **Authorization startup guard no longer over-fires on the built-in `strict` profile.** The fail-closed authorization startup guard now keys on the **default/selected** pipeline profile (via `PipelineProfileRegistry.GetDefaultProfileName()`), so `AddDefaultDispatchPipelines()` no longer throws at startup merely because the always-seeded `strict` profile declares `AuthorizationMiddleware`. The guard still fails closed when authorization is the consumer's intended-and-selected profile but its services are unresolvable — a real bypass — rather than false-failing a consumer who never selected authorization.
- **`AwsKmsProvider` alias→key-id cache is bounded.** The internal alias resolution map is now capped (LRU-style eviction) instead of growing unbounded, preventing memory growth under churn of distinct aliases.
- **SQLite table initialization is keyed per table + connection, not a process-global flag.** `SqliteTableInitializer` previously tracked "already initialized" in a process-wide static, so a second SQLite store (a different database file / connection in the same process) saw the flag set and skipped creating its own tables — failing on first use against an unprovisioned schema. Initialization is now keyed by table + connection/file, so every distinct store provisions its own tables.
- **Caching middleware fails open on tag-store and poison-marker errors (`Excalibur.Dispatch.Caching`)** -- tag registration (`RegisterKeyAsync`) and poison-marker removal are now wrapped so a tag-store backend error is logged and skipped rather than propagating out of dispatch and breaking core message handling (cancellation still propagates). This completes the cross-cutting-cache-must-fail-open mandate; the sibling poison-marker path already failed open.
- **`CacheResilienceOptions` (circuit breaker / `EnableFallback`) are now wired into the cache pipeline (`Excalibur.Dispatch.Caching`)** -- previously advertised-but-inert configuration now actually engages. Additional caching-cluster correctness: negative-result cache poisoning fixed, `CachingMiddleware` no longer records a MISS for any value, key-builder is applied to `ICacheInvalidator` keys, invalidation no longer runs after the handler, and `DistributedCacheTagTracker` registration is atomic.
- **Package-wide Cosmos serializer reconcile (`Excalibur.Data.CosmosDb` + persisted document types)** -- framework-owned clients use System.Text.Json; injectable/consumer-supplied documents are dual-mapped (`[JsonPropertyName]` + `[JsonProperty]`) so they emit correct wire keys under the Cosmos SDK v3 default (Newtonsoft) serializer.
- **Audit-trail integrity consolidated to one keyed-MAC + round-trip-stable canonicalization seam (`Excalibur.Dispatch.Security` + `Excalibur.Data.ElasticSearch`)** -- three inconsistent integrity mechanisms replaced by a single keyed-MAC over a canonical serialization.
- **Keyed-DI hardening sweep + structurally keyed-safe `ServiceDescriptor` accessor (`Excalibur.Dispatch`)** -- the inner message-bus build reads keyed accessors so a keyed registration is no longer silently bypassed.
- **Google Pub/Sub ordering and flow-control are applied on the real publish path (`Excalibur.Dispatch.Transport.GooglePubSub`)** -- message ordering keys and flow-control settings are now honored on publish rather than configured-but-inert.
- **Rich keyed `ITransportSender`/`ITransportReceiver` are wired across all five transports (`Excalibur.Dispatch.Transport.*`)** -- the keyed sender/receiver resolution advertised for RabbitMQ, Kafka, Azure Service Bus, AWS SQS, and Google Pub/Sub is now actually registered and resolvable; a **subscriber-only** Google Pub/Sub registration (no `TopicId`) no longer throws on the sender guard.
- **The `$erased` GDPR sentinel is centralized on `ErasedEventMarker.EventType` (`Excalibur.EventSourcing`)** -- removing a divergent inline literal.
- **A consumer-registered `IPipelineProfileRegistry` is preserved instead of clobbered (`Excalibur.Dispatch`)** -- the `DispatchBuilder` constructor unconditionally `Services.Replace(...)`'d the profile registry, discarding a consumer's override. It now guards the replace to a framework-default whitelist (only replacing the framework's own default registration), and `UseProfile` on an unknown profile key throws `ArgumentException` at configuration time (fail-loud) rather than silently resolving an empty pipeline.
- **Removed fabricated `HealthMetrics` properties (`Excalibur.Dispatch.Resilience.Polly`)** -- `HealthMetrics.ResponseTimeMs`/`ActiveConnections` were advertised-but-unwired (hardcoded `0`, never read by `DetermineLevel`). Per Microsoft-first "don't ship a fake signal" they are **removed** rather than wired to a synthetic source. **Breaking**.
- **`LruCache<TKey,TValue>` no longer holds its lock across the value factory (`Excalibur.Dispatch.Caching`)** -- `GetOrAdd` invoked the user-supplied `valueFactory` while holding the cache lock, so a slow factory (a database read, HTTP call, or deserialization) serialized every other key's cache operation behind it, and a factory that re-entered the same cache could deadlock or corrupt LRU state. The factory now runs **outside** the lock — matching the `ConcurrentDictionary.GetOrAdd` contract (under concurrent misses for the same key the factory may run more than once, but exactly one entry is committed and every caller receives it) — followed by a lock re-acquire + double-check that returns the winning value if another thread committed first, with the winner inserted **inline** (never via a re-entrant `Set()`, closing the evict-and-discard defect). Public signature unchanged.
- **`DefaultCacheKeyBuilder` fails open instead of fabricating a cache key (`Excalibur.Dispatch.Caching`)** -- when a cache key could not be derived — an `ICacheable<T>` action whose `GetCacheKey()` reflection failed, a runtime type with no resolvable name, or an unserializable action — the builder risked returning a fabricated/guessed key that could cause a false cross-request cache hit (one caller's data served to another). `CreateKey` now returns `null` ("do not cache") for any "cannot derive a key" condition — never throwing, never fabricating a substitute key — and the caching middleware skips the cache and invokes the handler directly. A cross-cutting cache must never break (or corrupt) the core operation. Skipped derivations are logged at `Debug`. See [Caching → Key derivation and fail-open behavior](docs-site/docs/performance/caching.md).
- **`DefaultAuditLogger` is now fail-closed (`Excalibur.AuditLogging` / `Excalibur.Compliance.Abstractions`)** -- a store failure in `IAuditLogger.LogAsync` was caught and masked behind a success-shaped `AuditEventId` (the `SequenceNumber == -1` sentinel), so a dropped compliance event looked durably recorded. `LogAsync` now **throws the new `AuditPersistenceException`** on a store failure; a returned `AuditEventId` therefore always denotes a durably persisted event. Genuine cancellation (`OperationCanceledException`) is rethrown unwrapped. Callers that need fail-open availability must catch `AuditPersistenceException` and apply their own retry/queue policy. **Behavior change** — see [Audit Logging → Failure Handling](docs-site/docs/security/audit-logging.md).
- **Postgres `GlobalPosition` is now populated (`Excalibur.EventSourcing.Postgres`)** -- `PostgresRangeQueryEventStore` returned `StoredEvent` rows with `GlobalPosition = 0` (the ctor default), breaking global-ordinal ordering and idempotency keys for consumers reading the Postgres global stream. It now selects and maps the real `global_position` column.
- **Audit persistence (`Excalibur.Security`)** -- `AddSecurityAuditing` now **fails fast at registration** when `StoreType=SQL` (no SQL-backed audit store ships in the package) instead of wiring a placeholder that silently discarded every audit event.
- **Audit-log encryption after key rotation (`Excalibur.Security`)** -- decryption honors each record's stored `KeyVersion` instead of a hardcoded `1`, so data encrypted under an older key stays readable after rotation; the envelope gains a 1-byte format-version discriminator (distinct from the 4-byte key version).
- **Audit archival cutoff (`Excalibur.Data.ElasticSearch`)** -- `ArchiveAuditEventsAsync`/`DeleteArchivedEventsAsync` are date-bound to `cutoffDate` (was `MatchAllQuery`, which archived and deleted *every* audit event regardless of cutoff); deletes only the archived ids, with flush-before-delete ordering so a write failure deletes nothing.
- **ElasticSearch field-encryption key rotation (`Excalibur.Data.ElasticSearch`)** -- rotation retains prior key versions and decrypts by the stamped version, so previously-encrypted data survives a rotation (was: permanently destroyed all prior ciphertext).
- **AOT suppression audit false positives** -- `Invoke-AotSuppressionAudit.ps1` now uses fingerprint-based matching (file + warningId + justification) instead of line numbers. Line shifts from code edits no longer trigger false NEW/STALE pairs.
- **DataProcessing: invalid filtered index in DDL** -- `WHERE [Attempts] < [MaxAttempts]` uses column-to-column comparison, which SQL Server filtered indexes do not support. Replaced with a covering index keyed on `[CreatedAt]` (the polling query's ORDER BY column).
- **Idempotent DI registrations** -- converted `AddSingleton`/`AddScoped` → `TryAddSingleton`/`TryAddScoped` across Security, Observability, GooglePubSub, Compliance, and Serverless packages to prevent duplicate registrations on repeated calls; `ICredentialStore` uses concrete-type guard instead (multi-registration interface where multiple stores coexist)
- **IAsyncDisposable** -- added to `MultiRegionKeyProvider` (replaces spin-wait), `LongPollingOptimizer`, `StreamHealthMonitor` (fixes disposal race), `CloudMonitoringExporter` (added `_disposed` guard)
- **Flaky CI**: `ErasureSchedulerBackgroundServiceShould.Continue_after_processing_error` timeout increased from 5s to 10s to match peer background-service tests under full-suite CI load
- **15 orphan `src/Dispatch/Excalibur.Dispatch.{AuditLogging*,Compliance*}/` directories** removed

#### Providers, schemas and connections

- **The Record-of-Processing-Activities data map failed on every call, on both SQL providers.** The query
  referenced a tenant parameter that was never supplied to the command, so the data-map read threw
  unconditionally on SQL Server and PostgreSQL alike — it could not succeed under any input. Every existing
  test for this path substituted the query store, so no query was ever executed against a database and the
  defect passed the full suite. The parameter is now bound, and the coverage gap is disclosed on the What's
  New page: repairing the query does not create the test that would have caught it.

- **The Cosmos DB client recipe we publish omitted the serializer, and following it produced a client
  whose point-reads silently miss.** Both the emulator fixture's documentation and the
  `Excalibur.Data.CosmosDb` README showed a `CosmosClientOptions` carrying only `LimitToEndpoint` and
  `ConnectionMode`. The Cosmos SDK's default serializer emits PascalCase property names, so a client
  built that way writes `Id` where Cosmos requires `id`, and a subsequent point-read by id finds
  nothing — with no error to indicate why. Both recipes now configure camelCase property naming, using
  the same shape our own stores use. **If you built a client from either recipe, add
  `SerializerOptions` with `PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase`;** documents
  already written by an unconfigured client carry PascalCase names and will not be found by an
  id-based read.

- **The bundled Cosmos DB emulator fixture defaulted to an image that could not create a database.** It
  pinned a floating `:latest` tag, which became ready, answered its readiness probe and then failed on
  first use — presenting as a timeout rather than as a broken image. It now defaults to a version-anchored
  image, and the version is stated in the fixture rather than implied.

- **The Cosmos DB emulator image could not be changed without deriving a type.** Choosing a different
  image required subclassing the fixture, which is not something a consumer of a testing package should
  have to do. It is now overridable through public API and through an environment variable, with the
  resolved image exposed so a test can assert which one it got.

- **Kafka decodes Confluent Schema Registry framing on consume.** A Confluent Schema Registry-configured Kafka transport now strips the 5-byte Confluent wire-format header (magic byte + schema id) from inbound payloads before the canonical deserializer runs, so Confluent-framed messages deserialize correctly. Previously the raw framed bytes were passed downstream undecodable. Non-framed payloads pass through untouched.
- **Redis leader election fails fast with an actionable error when no connection is configured** instead of a null-reference/opaque failure at first use — the startup error names the missing Redis connection registration.
- **OpenSearch query metrics are emitted** via a cached-reflection reflector (previously not recorded).
- **Gap-tolerant cross-provider range paging (`Excalibur.EventSourcing.SqlServer` + `Excalibur.EventSourcing.Postgres`)** -- `ReadRangeAsync` stopped at the first empty batch (`break`), so a gap in the global position sequence silently truncated parallel catch-up reads. Both stores now advance `currentPosition = batchEnd + 1` past gaps, bounded by the caller's `toPosition` (no unbounded tail scan), verified by Docker SQL + Postgres integration engage-tests.
- **Elasticsearch cursor pagination off-by-one (phantom next page)** -- `ElasticSearchCursorHelper.ToCursorResult` set `NextCursor` whenever `hits.Count >= pageSize`, so a final page of exactly `pageSize` items reported `HasMore = true` and the next `search_after` fetch returned an empty page (a blank "next" page in the UI). Boundary detection is now driven by the over-fetch peek row, so `HasMore` is `false` on an exactly-full last page. The cursor logic was extracted into a pure, store-agnostic `ResolveCursorBoundaries` core with 8 unit tests (previously untestable because `SearchResponse<T>` cannot be constructed in-process).
- **CdcJob Quartz activation crash (ambiguous constructor)** -- `CdcJob` declares two public 5-parameter constructors (a `Func<string, SqlConnection>` variant and an `IConfiguration` variant). Quartz's `MicrosoftDependencyInjectionJobFactory` activates jobs via `ActivatorUtilities`, which throws *"Multiple constructors accepting all given argument types"* when both are DI-satisfiable. Marked the `IConfiguration` constructor with `[ActivatorUtilitiesConstructor]` so container activation deterministically selects it (`IConfiguration` is always host-registered, so activation needs no `Func<string, SqlConnection>` registration). Added `ActivatorUtilities` regression tests.
- **SqlServer MaterializedViewStore** -- `UseMaterializedViewStore()` builder extension on `ISqlServerEventSourcingBuilder` registers `IMaterializedViewStore` backed by SQL Server. Features `EnsureSchemaAsync()` for idempotent DDL creation, `UPDLOCK,ROWLOCK` position tracking, and configurable table names. Default tables: `MaterializedViews` + `MaterializedViewPositions`.
- **CosmosDB double-parse in GetByIdAsync** -- Changed from `ReadItemAsync<JsonElement>` + `GetRawText()` + `JsonNode.Parse()` to `ReadItemStreamAsync` + `JsonNode.ParseAsync(stream)` for single-parse deserialization.
- **HashiCorpVault DI double-registration** -- Changed to singleton forwarding pattern: concrete type registered once, both `ICredentialStore` and `IWritableCredentialStore` forwarded to same instance.
- **SqlServerIdentityMapStore.CreateConnection() infinite recursion** -- `_connectionFactory?.Invoke() ?? CreateConnection()` called itself when no explicit connection factory was registered (i.e., `ConnectionString()` or `BindConfiguration()` paths), causing `StackOverflowException` on every database operation. Fixed to fall back to `new SqlConnection(_options.ConnectionString)`.
- **Elastic SDK seam regression.** CI integration-tests surfaced 12 Elasticsearch conformance/integration failures with `Elastic.Transport.UnexpectedTransportException: The JSON value could not be converted to Elastic.Clients.Elasticsearch.IndexManagement.IndexMappingRecord` plus cascade `NullReferenceException`s. Root cause: `Elastic.Transport` is a pre-1.0 library with breaking minor-version changes;'s 0.10.1→0.16.0 bump combined with `Testcontainers.Elasticsearch` 4.7→4.11 (newer ES server image) produced a client/server JSON schema mismatch for `IndexMappingRecord`. Pinned both back (`Elastic.Transport` → 0.10.1, `Testcontainers.Elasticsearch` → 4.7.0) until the paired `Elastic.Clients.Elasticsearch` 8→9 migration completes (follow-up tracked separately). Both `Directory.Packages.props` pins carry inline comments documenting the revert rationale.
- **`DefaultFunctionContext.Items` fresh-dictionary bug** in `Excalibur.Dispatch.Hosting.AzureFunctions` -- `get => new Dictionary<>()` caused silently-lost writes; replaced with stable backing field + regression test
- **THIRD-PARTY-NOTICES.md regenerated** -- was stale with respect to dep bumps (Medo.Uuid7 1.4.0→3.2.0, Polly 8.6.4→8.6.6, Microsoft.ApplicationInsights 2.23→3.1, Serilog 3.1→4.3, Google.Cloud.Firestore 3.7→4.2, System.Text.Json 10.0.0→10.0.6, ~170 other ripple updates)

#### Transports and serialization

- **`CloudEventMessage` and `TimerInfo` are now classified as events.** Both implemented only the base
  message interface, so the pipeline could not determine what kind of message they were and fell back to
  a default. Message classification is by type, so declaring the event interface is what makes the
  determination correct.

- **CloudEvents content-type negotiation is case-insensitive (RFC 2045).** Incoming CloudEvents whose `Content-Type` differs only in letter case (e.g. `Application/CloudEvents+JSON` vs `application/cloudevents+json`) are now recognized and processed, instead of being rejected as unsupported — content-type/media-type comparison is ordinal-case-insensitive per RFC 2045.
- **Transport DI is registered iff configured (`Excalibur.Dispatch.Transport.*`)** -- closes a partial registered-iff-configured guard.
- **RabbitMQ publisher confirms make publishing at-least-once (`Excalibur.Dispatch.Transport.RabbitMQ`)** -- the sender now waits for broker publisher confirms (`RabbitMqPublisherOptions.EnableConfirms`/`ConfirmTimeout`, on by default), so a publish that the broker never acknowledged is surfaced as a failure instead of being silently dropped (at-most-once → at-least-once).
- **Azure Service Bus ordered-sessions consumer (`Excalibur.Dispatch.Transport.AzureServiceBus`)** -- the session-enabled consumer now preserves per-session FIFO ordering on the receive path.
- **Kafka subscribe path now resolves its `IConsumer` (`Excalibur.Dispatch.Transport.Kafka`)** -- the consumer was advertised but never wired, so the subscribe path could not resolve; DI now provides it.
- **Opt-in `UseReconnect` builder extension makes `ReconnectingTransportSubscriber` reachable (`Excalibur.Dispatch.Transport.Abstractions`)** -- the reconnecting decorator was unreachable; an explicit builder extension now opts it in.
- **Transport adapter start/stop is now race-free (`Excalibur.Dispatch`)** -- `TransportAdapterHostedService` mutated its `_startedAdapters` list without `_lock` on the `IHostedService` path while the lifecycle-manager path already synchronized it — a data race / torn-state hazard. All access is now consistently guarded by the existing `_lock`.
- **10 flaky test fixes** -- Timing thresholds increased (500ms→2000ms CTS, 5s→30s background services), `OperationName`-filtered activity assertions, async delegate fixes, per-test Kafka topic isolation, async disposal for ES adapter.
- **Serializer double-dispose** -- added `_disposed` guard to `DispatchJsonSerializer`, `CompositeAotJsonSerializer`, and `AotJsonSerializer` (`ThreadLocal<T>.Dispose()` throws `ObjectDisposedException` on double-dispose)
- **23 npm vulnerabilities resolved** -- upgraded Docusaurus 3.9→3.10 (added `@docusaurus/faster`), overrode `minimatch@10.2.5` and `serialize-javascript@7.0.5`
- Testing and CloudEvents samples registered in governance matrix
- AOT annotation inheritance on override methods (`IEventSerializer.ResolveType`, `AotJsonEventSerializer`, Jobs.* packages)

#### Configuration, startup and hosting

- **The data-inventory conformance kit's tenant-isolation arm could not fail for cross-tenant disclosure.**
  The assertion was an `OR` — it passed if either the caller's own row or the untenanted row was returned,
  and it passed equally when a *second tenant's* rows were returned alongside them. A second tenant's
  registration was created, saved, and then never referenced, so the check that would have caught
  disclosure did not exist. The arm now requires each expected row independently and fails on any row
  belonging to another tenant. **If you certified a store against the previous kit, that certification did
  not test tenant isolation** — re-run it.

- **Middleware you add explicitly to a pipeline now fails the build when it cannot be created, instead of being silently dropped.** A middleware added through an explicit `Use…()` call is treated as an instruction rather than a suggestion: when it cannot be materialized from the service provider — because the middleware type itself is not registered, or because one of its own constructor dependencies is missing — building the pipeline now **fails**, and the error names every unresolved entry together with the reason for each. Previously the entry was skipped with a debug-level log and the pipeline reported success, so a host could start and process traffic without middleware it had explicitly asked for. The failure occurs at startup rather than on first dispatch.
  **The profile-selection gap this originally left open has since been closed — see the next entry.**

- **MediatR compatibility layer no longer invokes the consumer `configure` callback twice.** `AddMediatRCompat(configure)` previously ran the callback once directly and again when `IOptions<MediatRCompatOptions>` materialized, double-firing any side effects inside it. The callback now runs exactly once.
- **`UseCaching(WithCachingOptions: ...)` runs the configure callback exactly once.** The caching options configure delegate was previously capable of running more than once during registration; it now applies a single time.
- **Caching health check self-wires `ICacheHealthMonitor`.** Registering the caching health check no longer requires the consumer to separately register the health monitor.
- **Regex-based tenant-identity matching has a bounded ReDoS timeout.** The tenant-identity consumer pattern now runs with an explicit match timeout (and drops `RegexOptions.Compiled`), so a pathological input cannot hang the matcher.
- **Serverless handler timeout is fail-closed across all three hosts (`Excalibur.Dispatch.Hosting.AwsLambda`/`.AzureFunctions`/`.GoogleCloudFunctions`)** -- when the remaining invocation time is at or below the internal cleanup reserve, the host now **cancels the handler immediately** instead of scheduling no timeout and letting it run unbounded toward the hard platform kill (the prior `executionTimeout > 0` guard silently skipped cancellation when the remaining time was already exhausted). The timeout is derived uniformly via a shared `ComputeExecutionTimeout` floored at zero, and the cleanup-reserve + `ValidateOnStart` wiring is uniform across AWS/Azure/GCP. See [AWS Lambda → Timeout Errors](docs-site/docs/deployment/aws-lambda.md#timeout-errors).
- **Builder `Add*` accumulates instead of replacing (`Excalibur.Dispatch`)** -- repeated `Add*` builder calls no longer silently discard earlier registrations, which silently lost configuration.
- **Polly resilience options validate on the convenience overload too (`Excalibur.Dispatch.Resilience.Polly`)** -- `AddPollyResilience()` called `ValidateOnStart()` only inside the `configuration != null` branch, so the convenience (no-configuration) overload registered the resilience options **without** their validators — invalid values were never caught at startup. `AddOptions<T>().ValidateOnStart()` now runs unconditionally for `TimeoutManagerOptions`, `GracefulDegradationOptions`, and `DistributedCircuitBreakerOptions`; only `.Bind(configuration)` stays gated on a supplied configuration.
- **JobOptionsHostedWatcherService closes an async-void escape (`Excalibur.Jobs`)** -- an unobserved async-void path could let an exception escape the watcher; the handler is fixed (with a justified `CA1031` suppression for the boundary catch).
- **Scoped handlers resolved from the root container (captive dependency)** -- Dispatching a handler registered `Scoped` (or a handler with a scoped dependency) through the context-less / ultra-local fast paths failed with `Cannot resolve scoped service '…' from root provider` (surfacing as a 500 / failed `IMessageResult` titled "Direct local dispatch failed"). The singleton `LocalMessageBus` now resolves such handlers from a DI scope — the ambient request scope when an `IDispatchAmbientScopeAccessor` supplies one (shared request-scoped state), otherwise a fresh `IServiceScopeFactory` scope disposed after the handler completes. The scope verdict is deterministic (registered lifetime + constructor inspection) and cached, so the root-resolvable hot path (transient/singleton handlers) is unchanged. Scoped handlers decline the no-context ultra-local fast paths and route exclusively through the context-aware dispatch path, so a context-bound dispatch shares the caller's request scope (`IMessageContext.RequestServices`) rather than resolving from a fresh scope. AOT-safe. See.
- **SecurityEventLogger dispose race** -- `Dispose()` no longer races with `StopAsync()`. Added `volatile _disposed` guard, `IAsyncDisposable` implementation, and cancel-before-dispose sequencing to prevent `ObjectDisposedException` during hosted service shutdown.
- **DataProcessorDiscovery AOT split** -- `TryGetRecordType` split into AOT-safe (attribute-only) and `TryGetRecordTypeWithReflection` (fallback). Assembly-scanning DI path uses reflection; all other paths are AOT-compatible. `[RequiresUnreferencedCode]` scoped to reflection-only path.
- **DataProcessorRegistry DI mismatch** -- All 4 `AddDataProcessor` overloads + assembly-scanning path now register both concrete type and `IDataProcessor` interface.
- **DI forwarding registration** -- `DataProcessingBuilder.AddProcessor<T>()` now registers concrete type so `DataProcessorRegistry` can resolve processors by concrete type (fixes `InvalidOperationException: No service for type`)
- **AzureFunctions test-bootstrap types moved out of prod** -- `DefaultFunctionContext`, `DefaultTraceContext`, `DefaultRetryContext`, `DefaultInvocationFeatures` relocated from `src/Dispatch/Excalibur.Dispatch.Hosting.AzureFunctions/` into `tests/unit/Excalibur.Dispatch.Hosting.Serverless.Tests/Bootstrap/` (prod file shrank 329 → 203 LOC)
- **`SamplesOnly.slnf`** missing `samples/05-serverless/AzureFunctions` entry added

#### Dispatch pipeline, resilience and telemetry

- **A message type that declares no kind now receives every middleware, not the fewest.** A type
  implementing only the bare `IDispatchMessage` marker had no kind, and three separate classification
  sites defaulted it to `Document`. Document-kind messages are not covered by the authentication,
  authorization, or validation middleware, so the type the framework understood least received the
  least protection — silently, with nothing in the pipeline to indicate it.
  All three sites now route through a single fall-through: an unclassified type is treated as
  `MessageKinds.All`, so every middleware applies to it. Because failing closed is silent, and silence
  is how this survived, the fall-through also emits an `Activity` event naming the type and the
  interfaces it may declare — so the cause surfaces as itself rather than downstream as an
  authorization failure that names the wrong problem.
  Declare `IDispatchAction`, `IDispatchEvent`, or `IDispatchDocument` to choose a kind deliberately.
  `GenericDispatchMessage` now declares `IDispatchAction`, which is what it always was.

- **Events dispatched through a profile that accepts them are now authenticated, authorized and
  validated.** Authentication, authorization and validation each declared that they apply to actions
  only — in both the applicability attribute and the interface property — so an event dispatched through
  a profile accepting actions and events reached none of the three. Input sanitization and tenant
  identity did apply to events, so the security surface was split with nothing stating that it was: a
  build that selected a security-enforcing profile and succeeded still processed events without
  authentication or authorization.
  All four affected middleware now apply to actions **and** events. Both the attribute and the interface
  property are widened together, because the applicability evaluator prefers the attribute and falls
  back to the property — changing only one leaves the narrowing in place while appearing to remove it.
  **If you dispatch events and relied on the previous behaviour**, events now pass through
  authentication and authorization, and an event that cannot satisfy them will be rejected where it
  previously proceeded. This is the intended behaviour of a security-enforcing profile.

- **Telemetry context enrichment fails open when an enricher throws.** `ContextEnrichingExporter` now skips and logs an enricher that throws rather than propagating the exception into the export pipeline, so a faulty enricher can no longer break telemetry export.
- **Caching honors `ICacheable.ShouldCache`.** The caching middleware now evaluates a handler result's `ShouldCache` decision (via `IMessageResult.UntypedReturnValue`), so a result can opt out of caching per-invocation instead of being cached unconditionally.
- **Dispatch middleware propagates `OperationCanceledException` unwrapped.** When a handler or downstream middleware observes cooperative cancellation, the base dispatch middleware now rethrows the `OperationCanceledException` (including `TaskCanceledException`) intact — preserving its original stack trace — instead of wrapping it in an `InvalidOperationException`. Callers can once again catch cancellation and the cooperative-cancellation contract holds; unexpected exceptions still carry the diagnostic middleware-name wrap.
- **Streaming / progress / document dispatch pipeline-bypass is detected loudly (`Excalibur.Dispatch`)** -- these dispatch paths that bypass the middleware pipeline now emit a LOUD diagnostic (event IDs `40208`/`40209`) so an unintended bypass is observable rather than silent.
- **Observability middleware fails open on instrumentation failure (`Excalibur.Dispatch.Observability`)** -- an exception while recording telemetry no longer breaks dispatch; the core operation continues and the failure is logged.
- **Cron `GetMissedExecutions` excludes the current (`== now`) occurrence (`Excalibur.Dispatch`)**.
- **`RetryMiddleware` now classifies failed *results* as transient vs permanent instead of retrying every failure (`Excalibur.Dispatch`)** -- a failed `IMessageResult` is retried only when its RFC 7807 status is transient (`408`, `429`, or `5xx`), matching Polly / `HttpClientFactory` `HandleTransientHttpError` semantics. A `4xx` other than 408/429, and a failed result with no `ProblemDetails`/`Status`, are now **permanent → not retried** — previously every non-success result was retried, re-running non-idempotent handlers on permanent client errors. Exception-based retry (`RetryableExceptions`/`NonRetryableExceptions`) is unchanged. The computed backoff is also clamped to `MaxDelay` *before* the `TimeSpan` is constructed, so a high attempt count collapses to `MaxDelay` instead of throwing `OverflowException` (the `ExponentialWithJitter` path previously returned an uncapped delay). **Behavior change** — see [Retry Middleware](docs-site/docs/middleware/built-in.md#retry-middleware).
- **BatchChannelReader uses a fresh timeout per flush window (`Excalibur.Dispatch`)** -- a reused `CancellationTokenSource` across windows meant a once-cancelled token stayed cancelled (no further timed flushes); each window now builds a fresh `timeoutCts`+`linkedCts`, and a timeout `OperationCanceledException` is never surfaced as an error.
- **`DistributedCircuitBreaker` manual-path cross-instance recovery (`Excalibur.Dispatch`)** -- the manual `RecordSuccessAsync` close-gate read a stale local `_lastKnownState` instead of the authoritative shared store, so a breaker opened on one instance never recovered via another instance's successes. The close-gate now reads `GetStateAsync` (the authoritative store); the `ExecuteAsync` fast path is preserved.
- **HandlerInvokerRegistry ValueTask support** -- `CreateInvoker` now handles `ValueTask` and `ValueTask<T>` return types. `TargetInvocationException` unwrapped via `ExceptionDispatchInfo` to preserve stack traces.
- **StaticPipelineGenerator CS0122** -- Source generator no longer casts to internal `Dispatcher` class; uses `IDispatcher` interface instead. Namespace filter prevents interceptor recursion.
- **ContextFlowMetrics null safety** -- 13 counter/histogram fields in `ContextFlowMetrics` used `null!` initialization. Added null-conditional operators (`?.`) to prevent `NullReferenceException` if meter instrument creation fails.
- **CreateScope → CreateAsyncScope** -- `ColdStartOptimizerBase` and new `DispatchTestHarness.CreateAsyncScope()` (missed in prior sweep)
- **AOT pre-warm guard**: skip reflection-based `HandlerActivator`/`HandlerInvoker` cache pre-warm when `RuntimeFeature.IsDynamicCodeSupported` is `false`; prevents `PlatformNotSupportedException` in native AOT deployments
- **Governance: Core package no longer pulls Azure.* transitives.** Removed unused `Microsoft.ApplicationInsights` PackageReference from `Excalibur.Dispatch.csproj` (zero.cs consumers; dead weight). Post- the v3 transitive graph pulled `Azure.Core` + `Azure.Monitor.OpenTelemetry.Exporter` into the Core package, which the `transitive-bloat-report.ps1` governance gate correctly flags as a prohibited provider-SDK intrusion. Telemetry/OTel integration belongs in `Excalibur.Dispatch.Observability`, not Core.
- **Governance manifest drift** (pre-existing): removed 3 stale `src/Dispatch/Excalibur.Security*` entries, added 2 missing `src/Excalibur/Excalibur.Security.{Aws,Azure}` entries -- `eng/validate-solution.ps1` now PASSES 342=342=342 projects

#### Other correctness fixes

- **The legal-hold conformance kit can now detect a tenant leak.** Its fixture held a single tenant,
  so a store that ignored the tenant argument entirely returned that tenant's holds and passed
  certification. The kit now seeds two tenants and asserts both arms: a scoped read never returns
  another tenant's hold, and still returns its own. Implementers who passed the old kit should re-run
  it — a green from the previous version did not establish tenant scoping.

- **Circuit-breaker state machines unified** onto the canonical `CircuitState` + `IDistributedCircuitBreaker`/`ICircuitBreakerPolicy` contracts, replacing 4+ divergent implementations with one conformance-tested seam.
- **`CronScheduler` honors `EnableExtendedSyntax = false`**, rejecting extended cron expressions when disabled instead of accepting them.
- **`SqlServerRangeQueryEventStore` reads the correct column (`Excalibur.EventSourcing.SqlServer`)** -- `ReadRangeAsync` queried a non-existent `GlobalPosition` column and threw a missing-column SQL error at runtime on parallel catch-up (masked by in-memory-only tests). It now references the actual global-ordinal `Position` column and returns the events in `[fromPosition, toPosition]` ordered by the global ordinal, verified by a Docker SQL integration engage-test.
- **NU1608 Roslyn version conflict (benchmarks build)** -- WolverineFx → JasperFx.RuntimeCompiler transitively pulled the `Microsoft.CodeAnalysis` meta-package plus the CSharp.Scripting/Scripting.Common/VisualBasic/VisualBasic.Workspaces satellites at 5.0.0, whose exact-match (`= 5.0.0`) dependencies conflicted with the 5.3.0 Common/CSharp/Workspaces pins. Under `-warnaserror` the NU1608 warnings were fatal. Pinned the whole Roslyn family to 5.3.0 in `Directory.Packages.props` so it stays in lockstep.
- **DataProcessing: ProcessedCursor never persisted** -- The consumer loop passed `null` for `processedCursor` on every checkpoint, so `COALESCE` in SQL always preserved the existing `NULL` value. Introduced internal `PagedRecord` struct that tags the last record per producer page with the page cursor; consumer now persists the cursor at page-boundary checkpoints, enabling correct crash-recovery resume.
- **DataProcessing: DDL CompletedCount INT → BIGINT** -- Column type mismatched the `long` in C# (`DataTaskRequest.CompletedCount`), risking overflow at ~2.1B records. Fixed in docs-site DDL and sample setup script.
- **DataProcessing: IAsyncDisposable record disposal** -- Consumer now prefers `IAsyncDisposable.DisposeAsync()` over `IDisposable.Dispose()` for record cleanup, consistent with framework-wide async disposal pattern.
- **SecurityEventLogger hard-cast** -- replaced unsafe `(SecurityEventLogger)sp.GetRequiredService<ISecurityEventLogger>()` with forwarding pattern (fixes `InvalidCastException` when consumers provide custom `ISecurityEventLogger`)
- **Docusaurus MDX v3 parse errors** -- 4 docs files using `{#custom-id}` heading syntax converted to `<div id="..." />` anchors
- **Governance: `management/package-map.yaml` restored** with comprehensive categorization of all 170 shipping packages (Abstractions / Core / Framework / Hosting / Provider / Excalibur / Testing / Tool / Metapackage). The `transitive-bloat-report.ps1` governance gate no longer falls back to conservative heuristics; it now deterministically categorizes every project. File was deleted during a 2025 cleanup and had been silently missing since.
- 154+ CI build errors: broken XML crefs, AOT annotation mismatches, null dereferences in source generators
- TrimmerRoots.xml stale reference to deleted `Messaging.MessageResult`
- PublicAPI baselines promoted (all Unshipped -> Shipped), `*REMOVED*` entries cleared
- Internal type crefs in public XML docs replaced with `<c>` tags (cross-assembly resolution)
- **ProblemDetailsOpenApi NuGet packaging** -- `problem-details.openapi.yaml` was packed as `contentFiles/any/any/`, causing NuGet to inject the YAML file into every consumer project and producing CS build errors. Switched to `EmbeddedResource`; replaced `GetYamlPath()` with `GetYaml()` and `GetYamlStream()` APIs that read from the embedded resource

### Security

- **Audit annotation access checks can no longer be skipped by registration order.** The SQL Server
  package bound `IAuditAnnotationStore` to its own store while the core package bound the same
  interface to the role-checking decorator. Both used `TryAdd`, which is first-registration-wins, so
  whichever extension method a host called first decided whether access checks ran at all — calling
  `AddSqlServerAudit…` before `AddAuditAnnotations` produced an undecorated production store with no
  warning and no failure. **If you register the SQL Server audit annotation store, assume annotation
  reads were unfiltered and review who could reach them.** The interface now has a single binding
  that resolves the underlying store from a well-known key after all registration has completed, so
  ordering cannot affect the result. A host that registers no underlying store now fails at
  resolution instead of silently falling back to the in-memory one.
  The generic `AddAuditAnnotations<TStore>()` overload was initially missed and bound the interface
  straight to the supplied store; it now registers that store as the inner store like every other
  path. **All three registration overloads are covered**, and the store you supply is wrapped rather
  than replacing the decorator. Stated as an enumeration so you can check it: the only unkeyed binding
  of `IAuditAnnotationStore` is the decorator itself, and the in-memory default, a caller-supplied
  store, and the SQL Server store are all registered under the inner-store key.

- **Key-escrow split threshold must be at least 2.** A `SplitThreshold` of 1 — a "1-of-N" quorum any single custodian could reconstruct alone — is now rejected as a fail-fast startup configuration error, and `TotalShares` must be at least the threshold.
- **Shamir secret-sharing field arithmetic is constant-time.** The GF(256) multiply and inverse underlying key-share splitting and reconstruction are now branchless and constant-time, removing a timing/cache side channel from operations on secret key material.
- **`System.Security.Cryptography.Xml` updated to 10.0.10, closing an XML-encryption bypass.** The pinned 10.0.7 carries four high-severity advisories: three denial-of-service flaws in XML encryption handling, where crafted encrypted XML causes uncontrolled resource consumption (CVE-2026-50648, CVE-2026-50525, CVE-2026-47302), and — more seriously — a security-feature bypass in `EncryptedXml` that allows an attacker to circumvent encryption protections and read encrypted data (CVE-2026-47304, CVSS 8.1). The package reaches this framework transitively through `Microsoft.AspNetCore.DataProtection`, which backs the shipping security packages, so consumers using data protection were exposed even though no framework code calls `EncryptedXml` or `SignedXml` directly. All four are fixed in 10.0.10.
- **Tenant-facing event-store, inbox, and projection reads/writes fail closed on a missing ambient tenant.** The multi-tenant event-store, inbox, and projection-store paths previously fell back to an un-scoped query when no tenant resolved (an internal `?? string.Empty` residue), which could return or overwrite another tenant's rows — a cross-tenant read-leak and message-suppression vector. Every tenant-facing path now throws `ArgumentException` when the resolved tenant is null or whitespace, so the query is **always** tenant-scoped and a misconfiguration fails loudly instead of silently crossing the tenant boundary. The inbox dedup conflict target is always `(message_id, handler_type, tenant_id)`, making cross-tenant message loss structurally inexpressible. Dependency injection always registers a non-null default tenant context, so single-tenant applications are unaffected.
- **Key-escrow quorum secret is zeroed immediately after it is persisted.** The reconstructed quorum secret is scrubbed from memory as soon as the token is persisted, closing the window in which recovered key material lingered in a heap buffer.
- **Real secret scrubbing for in-memory plaintext.** The shared secret-handling helper now holds plaintext in a pinned `char[]` and zeroes it in a `finally` on all paths (including delegate-throw), replacing prior copy-then-zero-a-throwaway behavior that left the real buffer un-scrubbed.
- **HashiCorp Vault credential store rejects a non-`https` URL at construction**, preventing a plaintext token over an insecure transport.
- **Vault secret paths are `Uri.EscapeDataString`-encoded**, preventing reserved characters in a path segment from altering the request.
- **Honest AOT signal for `Excalibur.Security.Aws`** — the package no longer claims AOT compatibility it could not deliver; the trim/AOT status is reported truthfully.
- **MessagePack untrusted-data hardening, audit keyed-MAC, and raw-PII masking** -- the MessagePack serializer's no-options default now deserializes in `MessagePackSecurity.UntrustedData` mode (MessagePack-CSharp's guidance for off-process transport/inbox input, guarding against deep-nesting / hash-collision attacks), and the default System.Text.Json options enforce a bounded `MaxDepth`. Audit-trail integrity moves to a keyed-MAC (tamper-evident under a secret key, not a bare hash) over a round-trip-stable canonical serialization, and `SecurityAuditWriter` no longer writes raw PII (it follows the existing hashing-sanitizer pattern). See [Serialization Providers → MessagePack](docs-site/docs/middleware/serialization-providers.md#messagepack).
- **`JsonEventSerializer` rejects unregistered event types by default (`Excalibur.Dispatch.Abstractions`)** -- deserialization previously resolved an arbitrary type name by scanning every loaded assembly (`AppDomain.CurrentDomain.GetAssemblies()`), a gadget-chain deserialization vector that could resolve an attacker-chosen type. The assembly scan is now **off by default**: an unregistered type name is rejected with `UnknownEventTypeException`. Register your event types — `AddEventTypes<TEvent>()`, `AddEventTypes(params Type[])`, or `AddEventTypesFromAssembly(Assembly)` (secure, recommended) — and a registered type resolves through the allow-list **independently of any scan**, so the secure default is fully usable for event sourcing. For AOT/trimming use `AotJsonEventSerializer` (source-generated type map). To restore the legacy reflection scan in a trusted environment, construct `JsonEventSerializer(allowAssemblyScan: true)`. **Behavior change / security hardening.**
- **ASP.NET Core authorization faults no longer leak (`Excalibur.Dispatch.Hosting.AspNetCore`)** -- when the authorization middleware's evaluation **threw**, it returned HTTP 403 carrying the raw `ex.Message`, both masking a server-class error as a denial and leaking internal detail across the trust boundary. An evaluation exception now returns **HTTP 500** with a generic sanitized message and logs the full exception server-side; an authorization **denial** (not an exception) still returns 403.
- **DynamoDB & Firestore projection queries now apply filters server-side (`Excalibur.Data.DynamoDb`, `Excalibur.Data.Firestore`)** -- `IProjectionStore<T>.QueryAsync`/`CountAsync` silently **ignored the `filters` argument** and returned unfiltered (over-broad) result sets — a data-correctness defect that could leak rows across a filter boundary. Both stores now translate filters into provider-native predicates: DynamoDB AND-combines them into a server-side `ScanRequest` `FilterExpression` (distinct `#f{n}`/`:v{n}` placeholders so a filter key equal to the type discriminator does not collide; string/number/bool attribute mapping), and Firestore issues real `Where(key, ==, value)` against a write-only flat `_q` index map (top-level scalar properties as Firestore-native camelCase values; the canonical `data` JSON blob stays the deserialization source of truth, preserving exact `decimal`/`DateTimeOffset` round-trip fidelity). A null/empty filter returns all rows; an untranslatable (e.g. nested-key) filter throws `NotSupportedException` rather than silently returning unfiltered.
- **Authorization grants now filter expired entries by default across every store (`Excalibur.A3.*` + all 7 grant stores)** -- `IGrantStore.GetAllGrantsAsync` honored expired grants on the read/decision path, so a lapsed grant could still authorize. The query is now **default-secure (active-only)** with an explicit `includeExpired` opt-in across InMemory/SqlServer/Postgres/MongoDB/CosmosDb/DynamoDb/Firestore (server-side filtering where the provider supports it), backed by pure `Grant.IsActive(asOf)`/`IsExpired(asOf)` predicates; honoring an expired grant on the decision path is now structurally inexpressible. The risk assessor also fails safe to `MaxRiskScore` (100) on an unknown risk.
- **Audit-log integrity is now a keyed HMAC, fully fail-closed (`Excalibur.Data.ElasticSearch`)** -- audit records were integrity-stamped with an **unkeyed** `SHA-256` (forgeable: anyone could recompute it), and verification masked an unavailable key. Both the write and verify paths now use **HMAC-SHA256 via the new `IAuditSigningKeyProvider`** (`v1:{keyId}:{base64(tag)}` token, constant-time compare); a tampered record fails verification, and an unavailable/unknown key **fails closed** (verification returns false, write throws) rather than emitting an unkeyed tag. Shamir secret sharing additionally rejects sub-threshold reconstruction and tampered shares.
- **Message-signing key resolution is fail-loud; the dead fabrication path is removed (`Excalibur.Security`)** -- `AddMessageSigning` registered an HMAC signer needing an `IKeyProvider` that nothing supplied, and the only `IKeyProvider` impl (`SecureKeyProvider`) was compile-excluded dead code that would have **minted a key on a miss** (silent fabrication). `SecureKeyProvider` is **deleted** (no fabrication route), and a new `SigningKeyProviderStartupValidator` **fails loud at host start** (`InvalidOperationException` naming the missing provider) instead of failing at first dispatch.
- **HashiCorp Vault & AWS Secrets Manager credential stores now persist for real (`Excalibur.Security`, `Excalibur.Security.Aws`)** -- both stores were config-fallback placeholders that read plain `IConfiguration` and **silently discarded** every `StoreCredentialAsync` call while logging success. The Vault store now reads/writes the real KV v2 HTTP API via an injectable `IVaultSecretClient` seam; the AWS store persists through `IAmazonSecretsManager` (new `AWSSDK.SecretsManager` dependency, AWS package only). A `StoreCredentialAsync` followed by `GetCredentialAsync` now round-trips against the backend, and a backend failure is surfaced as an error (never logged-as-success). **Behavior change:** the HashiCorp Vault store is **no longer default-registered** — `AddSecureCredentialManagement` registers `EnvironmentVariableCredentialStore` as the default `ICredentialStore` and only wires the Vault store when `Vault:Url` is configured.
- **Transitive CVE remediation** -- `MessagePack` 3.1.4 → 3.1.7 (CVE-2026-48109: LZ4 decompression denial-of-service). `SQLitePCLRaw` 2.1.11 → bundle 3.0.3 / `lib.e_sqlite3` 3.50.3 (CVE-2025-6965: bundled SQLite < 3.50.2), pulled transitively by `Microsoft.Data.Sqlite`; remediated via Central Package Management transitive pinning. Verified clean via `dotnet restore eng/ci/shards/ShippingOnly.slnf` and `dotnet list package --vulnerable`.
- **Snappier 1.3.0 → 1.3.1** ([GHSA-pggp-6c3x-2xmx](https://github.com/advisories/GHSA-pggp-6c3x-2xmx)) -- Infinite-loop vulnerability in `SnappyStream` decompression; 15 bytes of malformed framed-format data can freeze a thread. Transitive dependency via MemoryPack affecting 55 packages. Resolved by bumping `Directory.Packages.props`.

## [3.0.0-alpha] - Pre-release Development

The 3.0.0 alpha series represents a complete ground-up redesign of the Excalibur.Dispatch framework. This section captures the cumulative changes across the alpha development cycle.

### Architecture & Core

- **Microsoft-style transport layer**: `ITransportSender` (3 methods), `ITransportReceiver` (3 methods), `ITransportSubscriber` (push-based) -- replacing bloated `ICloudMessagePublisher` (10 methods) and `CloudMessage` (36 properties)
- **TransportMessage** (9 properties) with `DelegatingTransport*` decorator bases and builder pattern (`Use()` + `Build()`)
- **Ultra-local dispatch API** via `IDirectLocalDispatcher` with `ValueTask`/`ValueTask<T>` paths for local success scenarios
- **Precompiled middleware chain pathing** and no-middleware fast path for zero-overhead dispatch routing
- **MessageResult unification**: single `Abstractions.MessageResult` static factory with `Success()`, `Cancelled()`, `Failed()` methods and cached singletons
- **MessageContext** with pooled defaults and lazy `Items` to reduce hot-path allocations
- **Endpoint mapping** aligned to action semantics (`Dispatch*Action` naming) with strict cancellation propagation

### Transport & Messaging

- **Dead Letter Queue** universal support: Kafka (`{topic}.dead-letter`), AWS SQS (native), Azure Service Bus (`$DeadLetterQueue`), RabbitMQ (DLX), Google PubSub
- 8 transport decorators: Telemetry, DeadLetter, Ordering, Retry, and more
- DI registration parity: 3 interfaces x 5 transports = 15 builder registrations
- Transport conformance test kit validating all providers
- `CancellationToken = default` removed from entire codebase (~1,806 instances)
- `ConfigureAwait(false)` added to ~329 await statements

### Quality & Safety (985+ fixes)

- **110 critical fixes**: SQL injection prevention, thread-safety (`volatile`, `ConcurrentBag`, `Interlocked`, bounded `ConcurrentDictionary`), async void elimination, disposal safety (`IAsyncDisposable` + drain pattern)
- **875+ bug fixes**: resilience, middleware, DI, namespace conventions, AOT annotations
- `volatile _disposed` sweep: 202 fields across 152 files
- `[GeneratedRegex]` for SQL validation (AOT-safe)
- HMACSHA256 signing for GDPR data subject hashing

### PII-Safe Telemetry

- `ITelemetrySanitizer` (2 methods), `HashingTelemetrySanitizer` (SHA-256 with bounded cache), `NullTelemetrySanitizer`
- `SetSanitizedErrorStatus` extension for OTel spans
- 7 middleware PII-hardened: Authentication, JwtAuthentication, Authorization, AuditLogging, Logging, TenantIdentity, MetricsLogging
- `SensitiveDataPostConfigureOptions` flows `IncludeRawPii` to all `IncludeSensitiveData` flags
- Consumer migration guide: `docs/guides/pii-telemetry-migration.md`

### Interface & Options Compliance

- **94 interfaces** decomposed to ISP compliance (<=5 methods)
- **69 Options types** split to <=10 properties with sub-options composition
- **ValidateOnStart** for ~100 DI registrations across all packages
- **DataAnnotations** `[Required]`/`[Range]` on ~60 Options classes
- **IValidateOptions<T>** cross-property validators for 15+ Options types
- `IMeterFactory` lifecycle migration: static `new Meter(...)` to DI-managed across 5 subsystems
- 85 backward-compat shims removed
- 13 ElasticSearch `*Settings` renamed to `*Options`

### Event Sourcing & Domain

- Snapshot upgrading: `SnapshotUpgrader<TFrom,TTo>` + `SnapshotVersionManager` (BFS shortest-path)
- GDPR: `DataSubjectHasher`, `IEventStoreErasure`, atomic `InMemoryErasureStore`
- `IEventStore` simplified to 3 methods: `LoadAsync` x2, `AppendAsync`
- `DomainEventBase` abstract record, `DomainException` decoupled from `ApiException`
- `DateTime` to `DateTimeOffset` migration
- IdentityMap feature with CompositeKey validation and MERGE pattern

### Patterns & Infrastructure

- CDC: `CdcProcessor` SRP split into `CdcChangeDetector` + `CdcCheckpointManager` + `CdcChangeApplier`
- `ISagaBuilder` Microsoft-style `AddExcaliburSaga(Action<ISagaBuilder>)` with Use/Build
- `IOutboxStore` ISP: core (5 methods) + `IOutboxStoreAdmin` across 10 providers
- `IRepository` abstraction, `IDomainEventEnricher`, `TelemetryPersistenceProvider`
- `ColdStartOptimizerBase` shared serverless cold start optimization
- `TransactionScopeBase` shared base for ITransactionScope implementations
- `IAuditActorProvider` configurable actor identity for audit logging

### Testing & DX

- `AddDispatchTesting()` DI, `SagaTestFixture`, `AggregateTestFixture`
- Transport test doubles: `InMemoryTransportSender/Receiver/Subscriber`
- `Excalibur.Dispatch.Testing.Shouldly` assertion package
- `TestMeterFactory` helper for unit tests needing functional meters
- 2,413 test files migrated to standardized trait constants
- 35,000+ tests across 80+ test projects

### AOT & Trimming

- `IsAotCompatible` for ~42 packages
- Source generators for compile-time handler resolution
- `[LoggerMessage]` source-gen migration for structured logging
- Explicit generic DI registration for AOT safety

### Analyzers

- **DISP001**: Handler Not Discoverable
- **DISP002**: Missing AutoRegister Attribute
- **DISP003**: Reflection Without AOT Annotation
- **DISP004**: Optimization Hint
- **DISP005**: Handler Should Be Sealed
- **DISP006**: Message Type Missing Dispatch Interface
- **DISP101**: DI Extension Wrong Namespace
- **DISP102**: Extension Class 'I' Prefix
- **DISP103**: CancellationToken Default in Interface
- **DISP104**: '.Core.' Namespace Segment
- **DISP105**: Missing ConfigureAwait(false)
- **DISP106**: Blocking Call in Async Method

### CI/CD & Governance

- 18 GitHub Actions workflows (CI, release, quality gates, governance, performance, AOT validation, CodeQL, secrets, docs)
- 25+ PowerShell/shell quality gate scripts
- 14 CI shards for parallel test execution
- CycloneDX SBOM generation in security and release pipelines
- Public API baseline enforcement (RS0016/RS0017 as errors)
- Solution governance validation with 317/317 project compliance
- Template validation, DocFX API docs generation

### Packaging

- 175+ shipping NuGet packages
- Triple-targeting: net8.0, net9.0, net10.0
- SourceLink, deterministic builds, symbol packages
- Per-package README.md for NuGet.org display
- Multi-license stack: Excalibur 1.0 / AGPL-3.0 / SSPL-1.0 / Apache-2.0
  (Historical, for the version described above. The licence set CHANGED in 10.0.0-alpha.12 — Apache-2.0 is no longer offered. See the Licensing entry under [10.0.0-alpha.12].)
- 8 `dotnet new` templates: dispatch-api, dispatch-minimal-api, dispatch-worker, dispatch-serverless, excalibur-ddd, excalibur-cqrs, excalibur-saga, excalibur-outbox
- 68 sample projects across 13 categories

[Unreleased]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.22...HEAD
[10.0.0-alpha.22]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.21...v10.0.0-alpha.22
[10.0.0-alpha.21]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.20...v10.0.0-alpha.21
[10.0.0-alpha.20]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.19...v10.0.0-alpha.20
[10.0.0-alpha.19]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.18...v10.0.0-alpha.19
[10.0.0-alpha.18]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.17...v10.0.0-alpha.18
[10.0.0-alpha.17]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.16...v10.0.0-alpha.17
[10.0.0-alpha.16]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.15...v10.0.0-alpha.16
[10.0.0-alpha.15]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.14...v10.0.0-alpha.15
[10.0.0-alpha.14]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.13...v10.0.0-alpha.14
[10.0.0-alpha.13]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.12...v10.0.0-alpha.13
[10.0.0-alpha.12]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.11...v10.0.0-alpha.12
[10.0.0-alpha.11]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.10...v10.0.0-alpha.11
[10.0.0-alpha.10]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.9...v10.0.0-alpha.10
[10.0.0-alpha.9]: https://github.com/TrigintaFaces/Excalibur/compare/v10.0.0-alpha.8...v10.0.0-alpha.9
[10.0.0-alpha.8]: https://github.com/TrigintaFaces/Excalibur/compare/v3.0.0-alpha.216...v10.0.0-alpha.8
[3.0.0-alpha]: https://github.com/TrigintaFaces/Excalibur/releases/tag/v3.0.0-alpha.216
