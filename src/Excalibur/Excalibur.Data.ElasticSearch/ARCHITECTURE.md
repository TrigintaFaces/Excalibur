# Excalibur.Data.ElasticSearch — projection error persistence

## Which event-driven pattern this is

THE CQRS READ SIDE. This is the query model: documents here are PROJECTIONS built from events, never the
authority for anything. The write model lives in the event store, and nothing in this subsystem may be
treated as the source of truth.

The other two thirds of the pattern live elsewhere, named here so a consumer can find them: the
command/query VOCABULARY is `Excalibur.Application` (`ICommand`, `IQuery<TResult>`, `CommandBase`,
`QueryBase<TResponse>`), and the WRITE MODEL is `Excalibur.EventSourcing`. `Excalibur.Dispatch` sits
beneath all three and is deliberately agnostic to them.

CONSUMER OBLIGATION, and it is the one CQRS readers get wrong: this side is EVENTUALLY CONSISTENT with the
write model. A read here may not reflect a write that has already been accepted, so a consumer must not
make a write decision on what it reads here -- validate against the write model, project for queries. A
read-your-own-write expectation is not satisfied by this subsystem and is not meant to be.


This document carries two guarantees. The first, and the bulk of what follows, is **projection error
persistence**. The second, at the end, is **projection index identity** — narrow, and separate because
it concerns where a projection writes rather than how a failure is recorded.

Scope: the store that records *why a projection failed*. Not the projections themselves, and not the
read path — this document covers the write that captures a failure so somebody can see it later.

---

## Guarantee

**A projection-error record is persisted at-least-once, and a replay cannot duplicate it.**

Stated so it can be falsified:

- A create is **replayed** until Elasticsearch returns an outcome it actually produces for a create.
  The settled set is closed: `201` (stored), `409` (an earlier attempt of this execution stored it), or
  a conclusive client error (`400`, `401`, `403`, `404`, `405`, `413`, `422`).
- **Every other answer is unknown, not settled.** A `200`, any `5xx`, a `408`, a `429`, an absent
  status, a body that could not be read, or an exception of any kind leaves the record's fate unknown
  and the create is replayed, bounded by the configured attempt budget.
- **A replay cannot create a duplicate.** The document id is a GUID minted by this execution, and the
  write is `op_type=create`, so a committed first attempt answers `409` rather than overwriting.
- **A bulk response is interpreted in two independent halves.** If the response talks about records
  that were not sent — an unknown id, an operation that was not issued, the same id twice — it is
  terminal, because that is evidence about the responder and no replay changes who answered. If it is
  merely *silent* about records that were sent, the whole validated set is replayed, because loss omits
  and cannot invent.
- **Caller cancellation is terminal.** The caller's own token decides that, and nothing downstream can
  override it.

What this does **not** guarantee: that the record is persisted at all. If the attempt budget is
exhausted the failure is reported through the handler's logging and the record is not stored. The
guarantee is about never *silently* concluding a write succeeded or failed on no evidence.

---

## How it is achieved

| property | seam |
|---|---|
| the settled set for a create | `Resilience/ProjectionErrorPersistenceRetry.cs` — `IsSettledCreateStatus`, over `IsConclusiveClientError` |
| unknown ⇒ replay, for a create | `Resilience/ProjectionErrorPersistenceRetry.cs` — `IsUnsettledCreateOutcome` |
| unknown ⇒ replay, for a bulk envelope | `Resilience/ProjectionErrorPersistenceRetry.cs` — `IsUnsettledBulkEnvelope`, called only where the response carried no interpretable item list |
| per-item outcome | `Resilience/ProjectionErrorPersistenceRetry.cs` — `ClassifyBulkItem` (`Stored` / `Rejected` / `Unknown`) |
| attribution before selection | `Projections/ProjectionErrorHandler.cs` — the shape check (ids are ours, operation is `create`, no duplicates within the response) runs *before* any replay subset is chosen |
| idempotent identity | `Projections/ProjectionErrorHandler.cs` — `Id = Guid.NewGuid().ToString()`, written with `CreateRequest` / `BulkCreateOperation` |
| a thrown exception is never classified by type | `Resilience/ProjectionErrorPersistenceRetry.cs` — the retry predicate treats any throw as an uninterpreted outcome |

The classification deliberately asks **"did Elasticsearch answer?"** rather than **"does this failure
look transient?"**. The settled set is small, closed, and fixed by Elasticsearch's create contract; the
set of ways a request can fail is neither, which is why an allowlist of transient faults cannot be
completed and must not be reintroduced.

---

## Evidence

Conformance arms in `Excalibur.Data.ElasticSearch.Tests`,
`ProjectionErrorPersistenceRetryShould`
(`tests/unit/Excalibur.Data.ElasticSearch.Tests/ElasticSearch/Projections/`). Each is mutant-proven: the named
arm goes RED under a one-token change to the property it defends, and nothing else does.

| arm | what it RED-detects |
|---|---|
| `ProjectionErrorPersistenceRetryShould.RecoverDroppedAcknowledgementWithinSameCreateBudget` | a severed acknowledgement treated as settled — covers **both** shapes, a reset before any status and a status whose body never arrives |
| `ProjectionErrorPersistenceRetryShould.ReplayACreateOnlyUntilElasticsearchSettlesIt` | a status wrongly added to or removed from the settled set, with the settled rows as the liveness half so a stored record cannot loop |
| `ProjectionErrorPersistenceRetryShould.SettleA408NeitherWay` | `408` treated as a verdict |
| `ProjectionErrorPersistenceRetryShould.ReplayABulkEnvelopeItCouldNotInterpret` | an uninterpretable bulk envelope treated as settled |
| `ProjectionErrorPersistenceRetryShould.ReplayABulkItemItCouldNotInterpret` | a per-item `5xx`, `408`, or absent status counted a permanent failure |
| `ProjectionErrorPersistenceRetryShould.ReplayAnIncompleteBulkResponseBecauseAbsenceIsNotEvidence` | a response listing fewer items than were sent treated as terminal |
| `ProjectionErrorPersistenceRetryShould.RefuseMalformedBulkAuthority` | the converse — an unattributable response wrongly replayed |
| `ProjectionErrorPersistenceRetryShould.CountAConflictAsStoredBecauseOnlyThisExecutionMintsTheId` | a conflict counted as a failure rather than as storage |
| `ProjectionErrorPersistenceRetryShould.ReplayAThrownFailureWithinTheBudgetThenPropagateIt` | a throw classified by exception type, and an unbounded budget |

---

## Consumer obligations

- **Reads of the projection-error store must tolerate a replayed write.** The guarantee is
  at-least-once; a replay is refused by the document id rather than prevented, so a reader sees one
  record per id and never a partial one.
- **The attempt budget is yours to size.** `MaxIndexAttempts` and `MaxBulkAttempts` bound how long an
  indeterminate outcome is pursued. A budget of 1 disables replay entirely and returns this seam to
  reporting a single attempt's result.
- **Do not place a proxy in front of Elasticsearch that synthesises its own status codes.** A `200`
  from an intermediary on a create is treated as unknown — correctly, since Elasticsearch does not
  answer a create that way — and will be replayed.

---

## Known gaps

- **The record can still be lost when the budget is exhausted**, and the only trace is a log line. The
  seam guarantees no silent *conclusion*, not delivery.
- **No property-based coverage.** The arms above are examples chosen by hand; they sample the status
  space rather than generate it. Treat this seam as unproven against inputs nobody thought of.
- **No model of the replay/attribution interaction.** The bulk path's division into attribution and
  completeness is argued and tested, not checked against a state space.
- **The single-create and bulk paths share a classification vocabulary but not a predicate.** They are
  deliberately separate because `200` settles a healthy bulk envelope and is never a valid create
  answer. Nothing structurally prevents a future edit from collapsing them.

---

# Second guarantee — projection index identity

Scope: which Elasticsearch index a registered projection store writes to, and nothing else. Not the
fold, not the cursor, not the error path above.

---

## Guarantee

**No two projection types can write to the same index on the same cluster without being refused at
start-up.**

Stated so it can be falsified:

- An index name resolves to `{IndexPrefix}-{IndexName ?? simple type name}`, lowercased, followed by
  `-v{n}` when the projection declares `[ProjectionVersion(n)]` with `n` greater than 1. The default
  uses the projection's **simple** type name, so two types with one simple name in different
  namespaces resolve to one index.
- **A projection that declares no version, and one that declares version 1, resolve to the SAME index.**
  A generation segment appears only from 2 onward. This is the load-bearing half: every read model
  written before generations existed declares nothing, so a rule that appended unconditionally would
  rename every index this provider addresses, each folding from zero and each abandoning a cursor that
  was serving correctly. Adopting `[ProjectionVersion(1)]` on a live read model is therefore free and
  moves nothing.
  Evidence: `ProjectionVersionDestinationShould` —
  `ResolveTheUnchangedIndexAndIdentityForAProjectionDeclaringNoGeneration` pins the unversioned name as a
  literal rather than recomputing it through the convention, so a drift in the convention reddens it;
  `ResolveADifferentIndexAndIdentityWhenTheDeclaredGenerationIsBumped` is its safety counterpart.
- **A version bump is a new destination, not a migration of the old one.** The new generation
  folds from the event stream while the previous generation keeps its cursor and serves readers.
  `ProjectionGenerationCutover` gates the framework reader pointer on a recorded cursor, verified
  destination scope, and the configured maximum lag. Its revision comparison protects the durable
  pointer against stale transitions.
- **Native aliases and retirement are separate administrative operations.** Framework cutover does
  not automatically swap a search alias or release the old binding. If direct search clients use an
  alias, serialize all alias administration, verify its resolved target after the swap, and retain
  both generations if the result is uncertain. A native alias comparison uses destination names;
  it does not fence an A-to-B operation across an intervening A-to-C-to-A sequence.
  Retire the old binding explicitly only after the rollback window and old readers/writers drain.

  Evidence: `CutoverIntegrationTestBase` exercises absent-cursor and excessive-lag
  refusal, plus `CutOverAndRetainThePreviousGenerationWhenTheNewOneIsWithinTheThreshold`.
  The retained old binding is intentional; no cross-system atomic transaction is claimed.
- Their **options buckets do not collide** — those are keyed on the full type name — so no other part
  of the registration path notices.
- A composition in which two distinct projection types resolve to the **same index on the same
  cluster** is **refused before any fold runs**, naming both types and the index.
- **The cluster is part of the identity.** One index name on two clusters is permitted: the stores
  never address the same Elasticsearch, so neither can overwrite the other.
- **The cluster is compared NORMALISED, so one cluster spelled two ways is one cluster.** A trailing
  slash, host case, surrounding whitespace, and the same address supplied through `NodeUri` on one
  projection and `NodeUris` on another all fold together. A base PATH is significant, because a node
  behind a reverse proxy is distinguished that way. An address that will not parse folds by case
  instead of being dropped, so an unparseable pair still GROUPS — where normalisation is uncertain the
  conservative answer is "these might be the same cluster", because separating risks the silent
  overwrite and grouping only risks a refusal the consumer can act on.
- **The credential is not part of the identity.** The same nodes reached under two different
  credentials are one cluster for this purpose, because two stores there overwrite each other
  regardless of who authenticated.
- **A tenant-sharded store writes to the index its projection was REGISTERED with**, prefixed by the
  shard. The per-shard store is built from the registered options, so a distinct index name given to
  keep two read models apart is not undone one shard at a time.
- The same projection type registered more than once is **one claimant**, not a collision.

What this does **not** guarantee: that two projections writing to one index would actually corrupt
each other. That depends on their document ids overlapping. The refusal is unconditional because the
overlap is unknowable at start-up and the failure it prevents is silent.

---

## How it is achieved

| property | seam |
|---|---|
| the refusal | `Projections/ElasticSearchProjectionIndexIdentityValidator.cs` — `Validate()` |
| the identity it keys on | same file — `(DescribeClusterNodes(options), GetIndexName(options, type.Name))` |
| cluster identity without the credential, normalised | `Projections/ElasticSearchProjectionClientSettings.cs` — `DescribeClusterNodes` over `NormaliseNode`, which `DescribeCluster` composes so the two cannot drift |
| registered settings reaching a shard | `Projections/ElasticSearchProjectionStoreOptions.cs` — `CloneForShard`, called by `Sharding/ElasticSearchTenantProjectionStoreResolver.cs` |
| the contract's declared exception | `Projections/ElasticSearchProjectionIndexIdentityValidator.cs` — resolving options is wrapped, so a consumer's options failure is reported as this contract's `InvalidOperationException` rather than escaping as `OptionsValidationException` |
| the index string, derived once | `Projections/ElasticSearchProjectionIndexConvention.cs` — `GetIndexName`, the same call `ElasticSearchProjectionStore`'s constructors make |
| the registered population | `Projections/ElasticSearchProjectionStoreExtensions.cs` — `ProjectionOptionsNameClaims`, populated by `ClaimOptionsName` on every registration path |
| the cutover's gate, ordering and verification | **not here** — `Projections/ProjectionGenerationCutover.cs` in the event-sourcing package, `CutOverAsync`. Provider-agnostic on purpose: a provider that re-derived the gate could disagree with the others about when a cutover is safe |
| the alias swap, and its read-back | `IndexManagement/AliasGenerationRepoint.cs` — `RepointAsync` submits the removals and the add as ONE alias update, which Elasticsearch applies atomically; `GetActiveDestinationAsync` asks the cluster, never its own last write |
| an ambiguous alias refused rather than resolved | same file — `GetActiveDestinationAsync` reports `null` for zero indices and for two, so an alias spanning both generations cannot satisfy the verification |
| reachable from a host | `Projections/ElasticSearchProjectionStoreExtensions.cs` — `WireIndexIdentityValidation` registers both `IHostedService` and `IStartupPrerequisiteValidator` |

The check runs where the whole registration set is known. A single registration cannot see its future
sibling, and the resolved index depends on options that configuration and per-projection callbacks have
not finished supplying at registration time.

---

## Evidence

`ElasticSearchProjectionIndexIdentityShould`
(`tests/unit/Excalibur.Data.ElasticSearch.Tests/ElasticSearch/Projections/`), 10 arms, safety paired
with liveness throughout.

| arm | what it RED-detects |
|---|---|
| `RefuseTwoProjectionsResolvingToOneIndex` | the refusal absent entirely; asserts the exception type, so a failure for an unrelated reason does not satisfy it |
| `RefuseACollisionWhenAHostStartsItsServices` | the hosted registration dropped while every type stays present — the half-wired case, proven RED by severing that one registration |
| `RefuseOneIndexNameOnOneClusterReachedUnderDifferentCredentials` | the credential folded into the cluster identity, which would separate two stores that do collide |
| `AllowOneIndexNameOnTwoDifferentClusters` | the cluster dropped from the identity, which would refuse a sound multi-cluster composition |
| `RefuseACollisionWhenOneClusterIsSpelledTwoWays` | the cluster key compared RAW — proven RED on a trailing slash and on host case, the silent direction |
| `RefuseACollisionAcrossTheNodeUriAndNodeUrisForms` | the two node-address forms read as two clusters |
| `AllowTwoClustersDistinguishedOnlyByBasePath` | normalisation folding too far, discarding a significant base path |
| `KeyOnTheIndexTheStoreItselfResolves` | the check and the store deriving the index differently — reads both real stores' own resolved index |
| `TellTheConsumerWhatToTypeAndThatTheExistingIndexNeedsRebuilding` | a message that names a property path but no pasteable line, and says nothing about data already interleaved |
| `ShardedProjectionIndexIdentityShould.CarryTheRegisteredIndexNameIntoThePerShardStore` | the registered index name dropped per shard, which re-creates the collision after this check certified the composition |
| `ShardedProjectionIndexIdentityShould.CarryTheOtherRegisteredSettingsIntoThePerShardStore` | the same mechanism dropping the credential, replica count, refresh interval and initialise flag |
| `ShardedProjectionIndexIdentityShould.DropTheRegisteredNodeListSoTheShardAddressIsUsed` | a retained node list outranking the shard's own address |
| `AllowTwoSameNamedProjectionsGivenDistinctIndexNames` | a guard that refuses everything; also resolves both stores through real DI |
| `AllowSameNamedProjectionsSeparatedByPrefix` | a check keyed on the type name rather than the resolved index |
| `AllowOneProjectionTakingTheConventionalDefault` | a guard that refuses the common single-projection case |
| `AllowTheSameProjectionRegisteredTwice` | idempotent registration read as two owners |
| `AllowProjectionsWithDistinctSimpleNames` | over-broad grouping |
| `StartHostedServicesForADistinctlyNamedComposition` | a hosted check that throws on a legitimate composition |

The cutover arms are separate because they need a running Elasticsearch: the alias swap and its read-back
are decided by the engine, and a faked alias manager answers whatever it was told.
`ElasticSearchProjectionGenerationCutoverShould`, 5 arms, never skipped — the engine's availability is
asserted, because an arm that returns early when it is absent reports PASS and establishes nothing.

| arm | what it RED-detects |
|---|---|
| `NotRepointTheAliasWhenTheNewGenerationHasNoCursor` | a missing cursor read as a position — the threshold is deliberately wide enough that only the presence check can refuse, so the arm binds that check and not the comparison beside it |
| `NotRepointTheAliasWhenTheNewGenerationsLagExceedsTheThreshold` | the threshold comparison dropped or inverted |
| `NotReleaseThePreviousGenerationWhenTheSwapIsNotVerified` | the release ordered before the verification; the repoint really runs and really moves the alias, onto an index other than the one requested |
| `RepointTheAliasAndReleaseThePreviousGenerationWhenTheNewOneIsWithinTheThreshold` | a cutover that is safe by never cutting over, which satisfies all three arms above |
| `RejectAnAliasAsAGenerationDestinationEvenWhenItResolvesToOneIndex` | an alias accepted as a generation destination. An alias that resolves to exactly one index today is still not a stable destination — the next cutover moves it, and a generation bound to it would silently follow. The arm binds the refusal on both the scope read and a document read, and accepts a CONCRETE index in the same arm as its liveness half, so a reader that refused every destination would not pass |

---

## Consumer obligations

- **Give each read model its own index name when two share a simple type name.** Set
  `Index.IndexName`, or separate them with `Index.IndexPrefix`. The refusal names both types.
- **An index name is live coordination state.** Changing one points the store at a different index and
  orphans whatever is in the old one; it is a migration, not a settings change.
- **Bumping `[ProjectionVersion]` creates an empty index and nothing fills it for you.** A consumer who
  bumps without running a rebuild serves an **empty read model** from the new generation. Plan the bump,
  the re-fold and the reader cutover as one operation, and keep capacity for two live generations while
  it runs. The re-fold reads the event stream, so its cost is time rather than downtime — for a large
  store that time is substantial. **The cutover follows the re-fold and does not perform one**: it moves
  readers and releases the previous generation, nothing more.
- **The lag threshold is yours to size, and there is deliberately no default.** No value is universally
  safe, so this provider supplies none rather than one that implies it is. The two ends of the range
  behave very differently: an idle stream reaches a lag of zero trivially, so almost any threshold passes
  at once, while a stream under sustained write load may never reach a small threshold at all, because
  the head advances as fast as the re-fold consumes it. A threshold below your write rate is a cutover
  that never happens rather than one that happens carefully. Size it against how stale a reader may be
  at the instant of the swap, then check it is reachable.
- **Readers must query the alias, not the index.** The cutover moves an alias. A reader holding a
  concrete index name is not repointed by it and keeps reading the previous generation after its cursor
  has been released.
- **The declared version is read once, when the store is constructed.** Changing the attribute requires a
  process restart to take effect. That is deliberate: the destination identity is composed in the
  constructor and hashed into durable state, so a version that could change under a running store would
  make the advertised identity untrue.
- **A host-less consumer must call `ValidateStartupGates()`** after building the provider. A host that
  starts its services reaches the check without it.

---

## Known gaps

- **A registration-supplied client hides its cluster.** When the client comes from a factory rather
  than from node addresses, the node set is unknown and all such stores group together, so the check is
  conservative there: it may refuse two stores that in fact address different clusters. The refusal says
  so explicitly rather than implying the clusters matched, and the remedy is the same explicit index
  name, so it stays actionable.
- **Index settings are per call, and there are no framework-wide defaults for them.**
  `AddElasticsearchIndexManagement()` binds no configuration section. Shard count, replica count,
  refresh interval, lifecycle phase durations and merge policy are supplied on the call that uses them —
  `IndexTemplateConfiguration` (index settings ride in its `SettingsJson`), `IndexLifecyclePolicy`,
  `RolloverConditions`, `IndexOptimizationOptions`. A consumer who wants one shard count applied across
  every template must pass it on each call; that is a real gap and it is the honest state, where the
  previous configuration tree was validated at startup and then read by nothing.
- **Only REGISTERED projection stores are seen.** The population is the types that went through an
  `Add*` entry point. A consumer who constructs `ElasticSearchProjectionStore<T>` directly, registers
  their own `IProjectionStore<T>`, or points a custom `ElasticRepositoryBase<TDocument>` at a
  projection's index — a pattern this package's own documentation shows — is invisible to the check.
  Deliberate sharing is fine; an accidental collision between two such writers gets no help here.
- **The check runs as a hosted service, so another hosted service registered BEFORE the first
  projection store starts first.** A processor that writes on start could therefore write once before
  the refusal. The host-less `ValidateStartupGates()` path starts no hosted services and is unaffected.
- **Options changed after start-up are not re-checked.** The check reads options once. A consumer who
  mutates an index name through a change token afterwards is outside this guarantee.
- **The refusal is unconditional, not evidence of overlap.** Two projections on one index are refused
  whether or not their document ids would ever have collided.
- **The lag reading is a point-in-time snapshot, and nothing makes it fresh at the moment of the swap.**
  The stream can advance, and another host can bind a roster member, between the cursor being read and
  the alias being repointed. What bounds that window is the post-swap verification, not the read being
  current: the previous generation is released only after the alias is observed resolving to the new
  index. A guarantee that the decision were taken on a reading nothing could overtake is **not** claimed
  here.
- **A roster read taken before an attestation can itself be overtaken.** That is a property of the
  subscription roster rather than of the cutover, and the cutover inherits it. The verification above is
  what the cutover does about it; it does not close the roster window in general.
- **Nothing stops a cutover from running while a re-fold is still in flight.** The gate measures how far
  behind the new generation is and nothing more; if the threshold admits a generation that is still
  filling, readers see it still filling.
- **No property-based coverage of the gate, and no model of it.** The arms sample the lag, cursor and
  verification space by hand.
- **No property-based coverage and no model.** The arms above are examples chosen by hand; they sample
  the composition space rather than generate it. This guarantee is verified at the contract-and-arm
  level only — treat it as unproven against compositions nobody thought of.


## Scoped projection-store readiness logging

Event `106910` (`ProjectionStoreInitialized`) is a Debug-level diagnostic that a scoped projection-store
instance is ready for its resolved index and projection type. It is not an index-created notification.
A fresh used store instance still checks index existence and validates the mapping; an existing index
returns before creation. This logging change does not cache verification across scopes, change store or
client lifetimes, skip mapping checks, or alter provisioning and cancellation behavior.


---

# Third guarantee — projection-management documents are stored whole on every host

**Seam:** the documents `SchemaEvolutionHandler` and `EventualConsistencyTracker` store for themselves —
schema history, migration history, and the three consistency-tracking documents (write event, read event,
projection checkpoint).

## Guarantee

**A document one of these components stores contains every field of that document, on a host with
reflection-based JSON serialization and on a trimmed or Native AOT host without it, whatever
`ElasticsearchClient` the component was given.** The stored field names and value formats are the same on
both kinds of host. The failure this replaces was silent: the write succeeded, the document was
`"_source": {}`, and the component's own read then returned nothing.

**A history write Elasticsearch does not accept is reported to the caller.** `RegisterSchemaVersionAsync`
and `ExecuteMigrationAsync` throw `InvalidOperationException` rather than returning as though the record
existed.

What would falsify it: a stored document missing a field its type declares; a field name or value format
that differs between a managed and a native host; or either call returning normally after the store reported
the write as not accepted.

## How it is achieved

- The five document types have source-generated metadata in `Internal/ProjectionManagementJsonContext.cs`,
  declared with camel-case names and null values omitted, which is the shape these documents have always
  had in the index and the shape the adapters' queries and index mappings name.
- The adapters serialize with that metadata and send the JSON themselves through the client's transport
  (`Internal/ManagementDocumentTransport.cs`). The document never passes through the client's source
  serializer, so a client built with default settings, or built by the consumer, cannot change what is
  stored. Reads take the `_source` of each hit and deserialize it with the same metadata.
- `SchemaEvolutionHandler.RegisterSchemaVersionAsync` and `StoreMigrationResultAsync` throw when the store
  reports the write as not accepted.

## Evidence

- **Native:** `tests/harnesses/ConsumerTypeJsonAotProbe` (modes `schema`, `migration`, `tracking`), a
  published win-x64 Native AOT executable run against a real Elasticsearch by `Run-Local.sh`. It refuses to
  run where reflection-based serialization is available. It builds its client with default settings and
  drives both components through their public constructors. For each document it reads the stored
  `_source` over plain HTTP and requires every field, then requires the component's own read to return what
  was written. Before the change the same probe found `{}` for the schema-history, migration-history and
  write-event documents. Putting the schema-history adapter back on the client's source serializer and
  taking its document out of the generated context turns that document's stored-fields check red again while
  the other documents stay whole. Taking the document out of the generated context alone does not compile.
- **Managed:** `ProjectionManagementStoredDocumentShould` (integration, real Elasticsearch) pins the exact
  stored bytes of all five documents and every query the adapters issue. The expected strings were captured
  from the adapters before they stopped using the client's source serializer; renaming a field turns it red.
- **Failed write:** `SchemaEvolutionHandlerBehaviorShould`, the two arms named `...WhenTheStoreRejects...`.

## Consumer obligations

- **None for the client.** A client you register or pass in needs no source serializer and no type metadata
  for these documents.
- **Handle the exception from a failed history write.** After `ExecuteMigrationAsync` throws for this
  reason the plan's steps have already run and are not undone; do not run the plan again on that error
  alone.
- **Your own schema object is still yours.** `SchemaVersionRegistration.Schema` given as anything other than
  a `JsonElement`, a `JsonDocument` or a `string` is refused on a host without reflection-based
  serialization.

## Known gaps

- **Verified natively on win-x64 only.** No linux-x64 publish has been run.
- **The repositories and the persistence provider are not covered by this guarantee and have not been
  measured under Native AOT.** They store the consumer's own document type, for which the consumer's client
  must carry metadata. The other documents this package stores for itself are covered by the fourth
  guarantee below.
- **A consistency-tracking write that is not accepted is logged, not thrown, and that is deliberate.**
  `EventualConsistencyTracker` is diagnostic and is called from the consumer's write and projection paths;
  throwing would turn an outage of the tracking indices into failed commands and failed projections. The
  warning names the event, or the projection, whose write was lost. Lag figures are then computed without it.
- **A history index that cannot be created is still only logged.** `SchemaEvolutionHandler` warns once and
  does not try again; a later write may then have Elasticsearch create the index with inferred mappings.
- **Tracking can be turned off, and then there is no history to read.** With
  `SchemaEvolution.Enabled` false neither tracking index is created and a completed migration's result is
  not recorded (`Projections/SchemaEvolutionHandler.cs:892`). Comparing, planning, dry-running and
  executing a migration are unaffected. `RegisterSchemaVersionAsync` and `GetSchemaHistoryAsync` throw
  rather than answer empty, because an empty history reads as a measurement. Arms:
  `SchemaEvolutionHandlerTrackingEnabledShould`.
- **Two members of `SchemaEvolutionOptions` are read by nothing and are not safe to wire as written.**
  `ValidateBackwardsCompatibility` is inert and its inertness currently errs safe: a consumer who sets it
  false still gets the comparison. Honouring it literally would hand them a switch that turns a
  compatibility check off, which is worse than the present gap, so the direction the knob points is a
  contract question. `DefaultMigrationStrategy` defaults to `"AliasSwitch"` and names a mechanism; the
  strategy actually used is the one on the request, so reading the default is only safe once every
  strategy it can name is reachable. `AllowBreakingChanges`, `Enabled` and `AutoBackup` are read.
- **The pre-migration backup is a reindexed copy, not a snapshot.** With `SchemaEvolution.AutoBackup` set,
  `PlanMigrationAsync` leads every plan with a critical backup step that reindexes the source index into
  `{sourceIndex}-backup-{planId}`
  (`Projections/SchemaEvolutionHandler.cs:173`, executed at `Projections/SchemaEvolutionHandler.cs:826`). A
  backup Elasticsearch does not accept stops the migration. Restoring is yours to perform, and the backup
  index is yours to delete; nothing in this package ages one out. Arms:
  `SchemaEvolutionHandlerAutoBackupShould`.
- **Every declared migration step type is performed.** `StepOperationType` numbering is not contiguous:
  values 3, 4 and 6 named document transformation, integrity validation and index deletion, none of which
  was ever built, and they are no longer members — a plan cannot ask for one. Earlier versions declared
  them, and before that they reported success for work that never happened. Deleting an index is available
  as its own operation on `IIndexOperationsManager.DeleteIndexAsync`; it is not a plan step, so the plan
  never deletes an index on your behalf. A step carrying a value cast in from outside the enum throws
  `NotSupportedException` naming the step, and the steps before it have already run. Arm:
  `SchemaEvolutionHandlerBehaviorShould.ExecuteMigrationAsync_PerformsEveryDeclaredOperationType`.
- **`DryRunMigrationAsync` sampling was measured working natively before and after and was left as it was.**
  It reads document ids only.
- **No property-based coverage and no model.** The arms are examples chosen by hand.

---

# Fourth guarantee — the other documents this package stores for itself are stored whole on every host

**Seam:** the documents written by `ElasticsearchDeadLetterHandler`, the security auditor and monitor,
`ElasticSearchMaterializedViewStore`, `ProjectionErrorHandler` and the projection rebuild manager.

## Guarantee

**A document one of these components stores contains every field of that document, and the component's own
read returns it, on a host with reflection-based JSON serialization and on a trimmed or Native AOT host
without it, whatever `ElasticsearchClient` the component was given.** Field names and value formats are the
same on both kinds of host and are the ones existing indices already hold.

**A dead-lettered document whose type has no metadata on a host without reflection is refused, never stored
empty.** `HandleDeadLetterAsync` throws `NotSupportedException` naming the type and nothing is written.

What would falsify it: a stored document missing a field its type declares; a stored field name or value
format that differs between a managed and a native host; a read that throws or returns nothing for a document
that is stored; or an empty `originalDocument` in a stored dead letter.

One line per document family, with what was measured on a published Native AOT executable before and after:

| Family | Before | Now |
|---|---|---|
| Dead letter (`DeadLetterDocument<T>`) | stored `{}`, write reported success; the retry read threw | **fixed**: stored whole and counted by the read; an uncovered payload type is refused by name |
| Security audit event, write | stored whole | **unchanged**, verified natively |
| Security audit event, reads (search, integrity validation, archival) | every read threw on the event's details dictionary | **fixed**: search returns the event, the event read back verifies against its integrity tag, the archived copy carries its fields |
| Security monitoring event | stored `{}`; a write Elasticsearch refused was reported as monitored | **fixed**: stored whole; a refused write throws |
| Threat indicators | not measured before | stored whole, verified natively |
| Stored security events read by the monitor | the risk calculation threw | **fixed**: read with their fields |
| Failed sign-in (`AuthenticationEvent`), write and read | never stored by anything; detection counted only documents the application stored itself | **fixed**: a failed sign-in handed to the monitor is stored whole and counted. Verified natively: the probe's `monitor` mode hands the monitor five failed sign-ins, reads a stored one over plain HTTP with its fields, and gets the threat on the fifth |
| Detected threat (`DetectedThreat`), write and read | never stored by anything; the search for it was malformed on every host, with or without reflection | **fixed**: stored when detected and read back by alert generation. Verified natively: the probe's `monitor` mode reads the stored threat over plain HTTP and requires all seven fields |
| Security alert (`SecurityAlert`), write, read and status changes | generated but never processed: the processing read selected a `status` field no stored alert had | **fixed**: stored with `status` `Pending` under an identifier derived from its threat, claimed (`Claimed`, with `claimedBy` and `claimedAt`), then marked `Processed`. Verified natively: the probe's `monitor` mode gets one alert for a window containing the threat and none for a window that excludes it, reads the stored alert over plain HTTP with its status, has it processed exactly once with one automated response raised, reads the new status, has a second pass process nothing, has an alert planted `Claimed` with an expired lease processed, and has a second generation store no second alert |
| Materialized view document | stored `{}`; the read threw | **fixed**: stored whole and read back |
| Materialized view position | stored whole (it is written by a server-side script); the read threw | write **unchanged**; read **fixed** |
| Projection error record (single and bulk) | stored `{}`; the read returned nothing | **fixed**: stored whole, read back, and resolved by its stored id |
| Rebuild operation | stored `{}`; the status read threw, the list returned nothing | **fixed**: stored whole; status and list return it |

## How it is achieved

- The document types have source-generated metadata in `Internal/FrameworkDocumentJsonContext.cs`. Its
  options reproduce what the client's default source serializer wrote: camel-case names, null values omitted,
  enumerations as names, and a floating-point value always carrying a fractional part.
- The components serialize with that metadata and send the JSON through the client's transport
  (`Internal/FrameworkDocumentTransport.cs`, alongside `Internal/ManagementDocumentTransport.cs`), and read
  the `_source` of each hit the same way. The queries are written by the component, not by the client's
  query serializer.
- A dead letter's original document is the application's type. Where reflection-based serialization is
  available it is written by reflection, as before. Where it is not, it is written with
  `ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver`. The two host switches are tested inline in
  `ElasticsearchDeadLetterHandler.SerializePayload`, so a trimmed build does not carry the reflective call.
- The free-form `object` dictionaries some of these documents carry (an error record's or rebuild request's
  metadata, an alert's context, an audit event's details on read) are covered for strings, booleans, numbers,
  dates, GUIDs, JSON elements and nested dictionaries and lists of those.

## Evidence

- **Native:** `tests/harnesses/ConsumerTypeJsonAotProbe`, modes `esdeadletter`, `monitor`, `audit`, `views`,
  `projerrors` and `rebuild`, run by `Run-Local.sh` against a real Elasticsearch. The probe drives each
  component through its public constructor or its public registration, names no property of a framework
  document (a property the probe read would be kept by the trimmer and hide the defect), reads each stored
  `_source` over plain HTTP and requires every field, then requires the component's own read. The "Before"
  column above is the same probe on the unchanged components.
- **Native, non-vacuity:** putting a family's write back on the client's source serializer and taking its
  document out of the generated context turns that family's stored-fields check red (`{}`) while the families
  left alone stay green in the same executable. Putting the audit reads back turns the audit search,
  integrity and archival checks red.
- **Managed:** `DocumentFamilyStoredDocumentShould` (integration, real Elasticsearch) pins the exact stored
  bytes of each family and the reads that consume them. The expected strings were captured from the
  components before they stopped using the client's source serializer; renaming a stored field turns it red.
  Two shapes are newer than that capture and are pinned as the components now write them: a security alert,
  which gained `status` between `timestamp` and `isAcknowledged` and, once claimed, `claimedBy` and
  `claimedAt` at the end, pinned before and after processing; and a stored failed sign-in.
- **Unit:** `FrameworkDocumentSerializationShould` covers the paths only a host without reflection takes: the
  dead-letter payload written from supplied metadata, the refusal of an uncovered type, the free-form
  dictionary written from generated metadata alone, and a refused monitoring write surfacing as an exception.

## The security monitor: index ownership, sign-ins, threats and the alert lifecycle

Stated separately because these are behaviours of `Security/Monitoring/SecurityMonitor.cs`, not of
serialization.

### Index ownership

**Every document the monitor stores or reads lives in the index `SecurityMonitoringOptions.Indices` names for
that kind of document, and every request names that index.** The supplied client provides the connection and
nothing else: its default index and its `DefaultMappingFor<T>` mappings are not consulted, and a client with
neither works. A name left unset is `{Prefix}-alerts`, `-threats`, `-signins`, `-events`, `-monitoring` or
`-indicators`, with `Prefix` defaulting to `excalibur-security`
(`Security/Configuration/SecurityMonitoringIndexOptions.cs`). Falsified by: a monitor document stored in, or
a monitor read answered from, any other index; or an operation that fails because the client resolves no
index.

**The names are validated when the host starts** (`Security/SecurityMonitoringOptionsValidator.cs`, registered
with `ValidateOnStart` by every entry point that registers the options): a prefix or a name Elasticsearch
would reject as an index name, and two kinds of document resolving to one index, each fail start-up with the
setting named. Falsified by: a host that starts with an upper-case name, a name containing a space, comma or
wildcard, an empty prefix, or the alert and threat names both set to the same index.

**The monitor creates the alert, threat and sign-in indices and declares the fields its searches filter and
sort on** (`EnsureIndexAsync`): `alertId`, `status`, `claimedBy` as `keyword` and `detectedAt`, `claimedAt` as
`date`; `threatId`, `threatType`, `source` as `keyword` and `detectedAt` as `date`; `eventId`, `userId` as
`keyword`, `success` as `boolean` and `timestamp` as `date`. An index that already exists keeps its mappings
and gains these; one whose existing mappings conflict makes the operation throw `InvalidOperationException`
naming the index.

### Sign-ins, detection and retention

**Detection reads what the monitor itself stored.** `AnalyzeAuthenticationEventAsync` stores a failed sign-in
it is handed in the sign-in index under the sign-in's event identifier, waits until it is searchable, and
counts that user's failed sign-ins of the last 30 days, this one included, stopping at the threshold
(`StoreAndCountFailedSignInsAsync`). At `SecurityMonitoringOptions.FailedLoginThreshold` it raises
`ThreatDetected` and stores a `DetectedThreat` (`StoreThreatAsync`). With the default threshold of five, the
fifth failed sign-in of a user is the threat. A successful sign-in is neither stored nor counted, and
analyzing one event twice counts it once. Falsified by: five failed sign-ins of one user handed to the
monitor that produce no threat; a threat below the threshold; a successful sign-in or another user's sign-in
that is counted.

**A sign-in store or read that fails is reported on the result (`HasError`), not as zero failed sign-ins. A
detected threat Elasticsearch does not store makes the call throw `InvalidOperationException`**; the event
has already been raised.

**A stored sign-in is personal data and is deleted once it is older than
`SecurityMonitoringOptions.SignInRetentionPeriod`.** What is stored is the `AuthenticationEvent` as handed
over: event identifier, timestamp, user identifier, authentication method, result, and the optional IP
address, user agent, session identifier, location, failure reason and context. On every pass the hosted loop
calls `DeleteExpiredSignInsAsync`: one delete-by-query for sign-ins whose `timestamp` is older than the
retention period by Elasticsearch's clock, limited to 10,000 documents; the next pass deletes the next ones.
The default period is 30 days, equal to the detection window; a shorter one shortens what detection can
count. A deletion Elasticsearch does not carry out throws, and the loop logs it as an error with event id
106704 (`SecuritySignInRetentionFailed`) and continues. The period is validated at start-up as a whole number
of seconds of at least one. Falsified by: a sign-in older than the period still stored after a pass on a
running host; a sign-in younger than the period deleted; a failed deletion reported as zero deleted.

Retention is applied by the loop to the monitor this package registers (through the internal
`ISecuritySignInRetention`). **It is not applied when the loop does not run** (`Enabled` false, or a host that
never starts hosted services), **and it is not applied to a monitor the application registered in its
place.**

### Alert generation and identity

**Alert generation reads the stored threats a request selects, all of them.**
`GenerateSecurityAlertsAsync(SecurityAlertRequest, ...)` searches the threat index for threats detected from
`StartTime` to `EndTime` inclusive, of one of `Criteria.EventTypes` when any are given, from one of
`Criteria.TargetSystems` when any are given (`WriteThreatQuery`). The read is paged, 100 at a time, ordered by
detection time and then threat identifier, each page starting after the last threat of the page before
(`ReadPagesAsync`), until none is left. There is no upper bound: the window bounds the work. Falsified by: a
stored threat inside the window and matching the criteria that produces no alert, however many threats the
window holds; or one outside the window or failing a criterion that produces one.

**A threat has one stored alert, however often alerts are generated for it.** An alert's identifier is the
first sixteen bytes of the SHA-256 of the threat's identifier and the alert type (`AlertIdFor`), and the alert
is stored under that identifier with a create-only write (`StoreAlertsAsync`), in batches of 500. A create
Elasticsearch answers with a conflict means the alert exists: it is not written, `SecurityAlertGenerated` is
not raised for it, and the generating call returns the alert as it is stored, read by identifier in real
time (`ReadStoredAlertsAsync`), with its current status. So a second call over the same window returns the
same alerts and creates nothing. Falsified by: two calls over one window leaving two alerts for one threat,
raising the event twice, or leading to two processings; or two different threats sharing one alert.

Two limits, both stated in the XML documentation. A threat whose identifier is `Guid.Empty` cannot be
recognised again and gets a new alert on every call. With `StoreAlertsInElasticsearch` false nothing is
stored, so nothing can be recognised, and every call generates and announces every alert.

**A generated alert is stored before it is announced, and an alert that is not stored throws.** Only after
the store is `SecurityAlertGenerated` raised, and only for alerts this call created. If Elasticsearch does
not store every new alert, or the existing ones cannot be read, both `GenerateSecurityAlertsAsync` overloads
throw `InvalidOperationException` and no event is raised. Falsified by: a generating call that returns
normally while the alert index lacks an alert it returned.

### Alert processing: at least once, never lost

**Guarantee.** A stored alert that is `Pending`, or that was `Claimed` longer ago than
`SecurityMonitoringOptions.AlertClaimLeaseDuration` and never completed, is processed by the next pass of any
host that reaches it. An alert's response runs at least once. While a claim's lease runs, no second host
processes that alert. A response can run more than once.

**How.** `ProcessSecurityAlertsAsync` reads the claimable alerts, paged and oldest first, asking for each
document's sequence number and primary term (`ReadClaimableAlertsAsync`, `WriteClaimableQuery`). For each:

1. **Claim** (`TryClaimAlertAsync`). An update, conditional on that sequence number and primary term, runs a
   script that sets `status` to `Claimed`, `claimedBy` to this monitor instance and `claimedAt` to the clock
   of the Elasticsearch node that accepts the write. Elasticsearch accepts that write from one caller per
   version of the document and answers every other with a conflict; a caller answered with a conflict leaves
   the alert alone. The accepted caller keeps the sequence number and primary term its claim wrote.
2. **Respond** (`ProcessSecurityAlert`). A log entry, and `AutomatedResponseTriggered` for a high-severity
   alert when `AutomatedResponseEnabled` is set. A response that throws is logged as an error and the alert
   is left `Claimed`.
3. **Complete** (`TryCompleteAlertAsync`). An update that sets `status` to `Processed`, conditional on the
   sequence number and primary term the claim wrote. If the alert changed after the claim, the completion is
   answered with a conflict: it is not recorded, a warning names the alert, and the alert is not counted.

**The interleavings this closes.**

- *Two hosts read one pending alert.* A's claim is accepted and the alert moves to a new version; B's claim,
  conditional on the version B read, is answered 409 and B skips the alert. The same holds when B's read was
  merely stale, taken before a refresh made A's claim searchable.
- *A host stops after claiming.* The alert stays `Claimed`. Reads inside the lease do not return it. The
  first read after the lease returns it, and the reader's claim, conditional as before, takes it over and
  processes it.
- *A slow host's lease runs out while it responds, and a second host takes the alert over.* The slow host's
  completion is conditional on the version its own claim wrote, which the takeover replaced: it is refused
  and reported. The second host's completion is accepted. The response ran on both.

**Time.** The lease is compared on one clock. The claim instant is written by the Elasticsearch node that
accepts the claim (`ctx._now` in the claim script), and the read compares it against the node's `now` in date
math. The hosts' clocks play no part, so clock skew between hosts neither shortens nor lengthens a lease. The
monitor takes no `TimeProvider` for this for that reason: a host-side clock would make the lease depend on
agreement between hosts. The lease is validated at start-up as a whole number of seconds of at least one,
because the comparison is date math in seconds.

**What bounds the duplicate window.** A response runs a second time only for an alert whose completion was
never recorded, and the second run starts no earlier than the lease after the claim. Three causes: a host
stopped between responding and recording the completion; a response threw; a response outlasted the lease.
The third is the consumer's to prevent by setting the lease longer than the slowest response.

**A read, claim or completion Elasticsearch did not answer throws.** `ProcessSecurityAlertsAsync` throws
`InvalidOperationException`; the alerts it had not reached stay as they were, and an alert it had claimed
stays `Claimed` until its lease runs out. An alert index that does not exist yet holds no alerts.
`CalculateSecurityRiskAsync(RiskCalculationRequest, ...)` and the threat read throw the same way.

**The hosted loop survives a step that throws.** `SecurityMonitoringBackgroundService` logs a failed alert
pass as an error with event id 106703 (`SecurityAlertProcessingFailed`), runs the sign-in retention step
regardless, and runs the next pass after `MonitoringInterval`.

What would falsify the guarantee: an alert claimed by a host that then stopped and never processed by any
later pass; one alert for which two hosts hold a claim inside one lease; a completion accepted from a host
whose claim was taken over; a response that threw recorded as processed; or an alert processed again after
its completion was recorded.

### The risk calculation

`CalculateSecurityRiskAsync(RiskCalculationRequest, ...)` reads at most 1000 security events of the last 24
hours from the security event index, which only the application writes. **When more than 1000 match, the
risk is calculated from 1000 of them, in no defined order, and a warning is logged saying so.** The result
type has no member to carry this, so the log is where it is said. Falsified by: a calculation over more than
1000 matching events that logs nothing, or one over fewer that logs the warning.

### Evidence

All against a real Elasticsearch on a managed host unless marked.

- `SecurityMonitorAlertClaimShould`, with every interleaving forced by driving the monitor's own store steps
  (`ReadClaimableAlertsAsync`, `TryClaimAlertAsync`, `TryCompleteAlertAsync`) in order and by rewriting the
  stored claim instant; nothing waits:
  `ProcessAnAlertWhoseClaimantStoppedBeforeResponding_OnceItsLeaseHasRunOut_AndNotBefore`;
  `LetOneOfTwoHostsClaimAnAlertTheyBothRead`;
  `RefuseTheCompletionOfAHostWhoseClaimWasTakenOver_AndReportIt`;
  `LeaveAnAlertClaimed_WhenItsResponseThrows_SoALaterPassRunsItAgain`;
  `StoreOneAlertPerThreat_HoweverOftenAlertsAreGeneratedOverOneWindow` with
  `StoreAnAlertForEachOfTwoThreats` as its liveness half;
  `SayThatTheRiskReadWasCut_WhenMoreEventsMatchThanItReads_AndOnlyThen`;
  `DeleteFailedSignInsOlderThanTheRetentionPeriod_AndKeepTheRest`.
- `SecurityMonitorAlertLifecycleShould`: `ProcessAGeneratedAlertOnce_AndNotAgain` (the healthy pass);
  `LetOnlyOneOfTwoHostsProcessAnAlert` (the alert index is created with refresh disabled, so the second
  monitor's read is certain to be stale); `Throw_WhenAGeneratedAlertIsNotStored`;
  `Throw_WhenThePendingAlertReadFails_AndReturnZero_WhenNoAlertWasEverStored`;
  `ReadEveryStoredThreatInTheWindow_BeyondOnePage` (250 threats in the window, several at one instant, and 5
  outside it); `StoreAndReadInTheIndicesItsOptionsName_WhateverTheClientResolves`;
  `DetectAThreat_FromTheFailedSignInsItWasHanded_AndFromNothingElse`.
- `SecurityMonitorStoredThreatAlertsShould`: `GenerateAnAlert_FromAThreatTheMonitorDetected`;
  `ReturnOnlyTheThreatsTheCriteriaSelect`; `ReturnNoAlert_AndNotThrow_WhenNoThreatWasEverStored`;
  `Throw_WhenTheThreatSearchFails`; `NotReadADocumentOfAnotherKindInAnotherIndex`.
- Unit, `SecurityMonitoringLoopAndIndicesShould` and `SecurityMonitoringLeaseAndRetentionShould`: the loop
  continuing after an alert pass that throws and after a retention step that throws, with events 106703 and
  106704; retention called on every pass; the derived and named index names; binding from configuration;
  each refused name, lease and retention period; and start-up succeeding with usable values.
- Mutations of the final code that turn an arm red: the expired-claim clause removed from the claimable read
  (the abandoned alert is never processed); the completion made unconditional (the superseded host's
  completion is accepted); the claim made unconditional (both hosts claim); the response's exception
  swallowed again; a random alert identifier; the alert stored without throwing on failure; the threat read
  stopped after its first page; one write sent to the index the client resolves; the sign-in not stored; the
  retention comparison reversed; the risk warning removed; the loop's handlers removed; the duplicate-index
  check and the duration checks removed.
- **Native AOT:** the `monitor` mode of `tests/harnesses/ConsumerTypeJsonAotProbe` runs on a published native
  executable with a client that has no default index: five failed sign-ins handed to the monitor, the threat
  on the fifth, the stored sign-in, threat and alert each read over plain HTTP with their fields, the alert
  stored `Pending`, processed once with one automated response, stored `Processed`, and not processed by a
  second pass; an alert planted `Claimed` with a claim instant years old processed by the next pass and
  stored `Processed`; and a second generation over the same window storing no second alert. Not verified
  natively: two live hosts, the takeover of a completion, the failure throws, sign-in retention, and a threat
  read of more than one page.

## The monitored client: telemetry labels without reflection

**Seam:** `Resilience/MonitoredResilientElasticsearchClient.cs` with `Monitoring/ElasticsearchMonitoringService.cs`,
`Monitoring/ElasticsearchRequestLogger.cs` and `Monitoring/ElasticsearchActivitySource.cs`.

**The trace, the metrics and the request log of a monitored operation carry the index and document identifier
the request itself names, on every host.** They are read from the request's typed properties (`Index`,
`Indices`, `Id`) and rendered by the client's own settings (`Label`); an index request that names no index is
labelled with the index the client resolves for its document type, which is where the client sends it. **A
request that names neither carries neither label, and a label that cannot be resolved is left out: none is
guessed, and resolving one never fails the operation.** Nothing in this path uses reflection, and the package
publishes with no trim or Native AOT diagnostic on a framework type.

Before this was fixed the labels were read by reflection from a member the client library no longer exposes,
so every monitored operation was recorded with no index and no document identifier on every host, managed
included; the reflection sat behind a file-wide suppression and produced twenty trim and AOT diagnostics when
the assembly was analysed whole.

**Bodies.** A request body is recorded only when `Tracing.RecordRequestResponse` or
`RequestLogging.LogRequestBody` asks for one, and is the request as the client's own serializer writes it,
produced at most once per operation. A response body is the bytes Elasticsearch sent, recorded only when the
client captured them (`DisableDirectStreaming`). A body that cannot be produced is left out. Before, both
were a reflection dump of the request or response object.

**Registration.** `AddMonitoredResilientElasticsearchServices(client, options)` registers the monitored client
around a client that is already built, taking the resilience and monitoring settings from an options object
and binding nothing; it validates the monitoring settings when it is called. This is the registration a
trimmed or Native AOT host uses. The overloads that take `IConfiguration` bind by reflection and are
annotated as requiring unreferenced and dynamic code. On a host where the binder delivers nothing, a
configured connection target that did not reach the options fails start-up with a message naming the
registrations to use instead (`ConnectionTargetWasNotBound`).

**The retry and circuit-breaker pipeline is built from the resilience settings of the registered options**
(`AddResilienceComponents`), whether they were bound from `ElasticSearch:Resilience` or handed over. Before,
the pipeline was built from default settings in every registration, and
`AddResilientElasticsearchServices(client, options)` discarded the options it was handed.

What would falsify it: a monitored index, get, update, delete, search or bulk operation whose trace lacks the
index its request names; a single-document operation whose trace lacks its document identifier; a label on an
operation whose request names nothing; a pipeline whose retry count differs from the configured one; or a
trim or AOT diagnostic whose subject is a type of this package.

Evidence: `MonitoredClientTelemetryLabelsShould` (integration, real Elasticsearch):
`LabelEachOperation_WithTheIndexAndDocumentItsRequestNames` reads the `elasticsearch.index.name` and
`elasticsearch.document.id` tags of the six operations, and was red before the change with no index on the
first; `CarryNoLabel_WhenTheRequestNamesNoIndexOrDocument`. Unit, `SuppliedClientRegistrationShould`: the
pipeline's settings under each registration, the monitored registration from a client and options, the
refusal of invalid monitoring settings, and the unbound-target predicate.
`tests/harnesses/WholeAssemblyTrimAnalysisProbe` publishes the assembly rooted whole under Native AOT and
lists every diagnostic whose subject is a framework type: twenty for this package before, none after.
**Native:** the `monitor` mode of `tests/harnesses/ConsumerTypeJsonAotProbe` registers the monitored client
through the client-and-options overload on a published native executable, sends a delete through it, and
reads the index and document labels from the recorded activity; in the same run the configuration-bound
overload is refused with the message that names the overload to use. Only the delete operation's labels were
read natively.

`ElasticsearchActivitySource.EnrichWithRequestDetails` and `EnrichWithResponseDetails` remain public, remain
annotated as requiring unreferenced and dynamic code, and still serialize the object they are given by
reflection. The package no longer calls them.

## Connecting to an Elastic Cloud deployment

**An Elastic Cloud identifier is decoded into the deployment's address and is always paired with
credentials.** With `ElasticSearch:CloudId` configured, the client is built with the identifier and the
credentials from `Connection` (`CreateElasticsearchClientSettings`); with none configured, building the
client throws naming the settings. The builder takes them together, `CloudId(cloudId, credentials)`;
`CloudId(cloudId)` alone makes `AddExcaliburElasticSearch` throw. Before, both paths passed the identifier to
the client as if it were a URL.

Evidence: `ElasticCloudConnectionShould` (unit): the node the built client addresses is the one a synthetic
identifier encodes, for the configuration and the builder path; the refusal without credentials on each; and
a plain URL still connecting without credentials. **Not verified against a real Elastic Cloud deployment.**

## An index move behind an alias

**A rebuild that moves an index behind an alias succeeds whether or not the alias exists yet.**
`ProjectionRebuildManager.SwitchAliasAsync` reads the indices that carry the alias; when none does it creates
the alias on the index it filled, and when some do it moves the alias in one atomic request. An alias that
could not be created or moved fails the rebuild with the reason in its status. Reading the aliases of a name
nothing carries is an empty answer (`IndexAliasManager.GetAliasesAsync` treats Elasticsearch's 404 as "no
alias"); only a read Elasticsearch did not answer is "the alias state could not be read".

Before, the 404 was treated as an unreadable alias state, so the first rebuild into a new alias always
failed, and `CreateAliasAsync` returning false was ignored, so a rebuild whose alias was not created reported
success.

What would falsify it: a first index move into an alias that does not exist finishing as failed; a second move
leaving the alias on two indices or on the old one; or an alias read against an unreachable cluster returning
an empty list.

Evidence: `ProjectionRebuildAliasingShould` (integration, real Elasticsearch):
`CreateTheAlias_WhenItDoesNotExistYet_AndMoveIt_WhenItDoes` and
`ReadNoAliases_ForANameNothingCarries_AndStillThrow_WhenTheReadIsNotAnswered`. Natively, the `rebuild` mode
of `tests/harnesses/ConsumerTypeJsonAotProbe` runs a move into an alias that does not exist and reads the
moved documents through the alias.

## Consumer obligations

- **On a trimmed or Native AOT host, set `ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver`** to
  source-generated metadata covering every document type you dead-letter. Without it the handler refuses the
  document with `NotSupportedException`. On a host with reflection nothing is required and nothing changes.
- **Keep free-form values simple on a trimmed or Native AOT host.** A metadata or context value of an
  application type is refused there with `NotSupportedException` naming the type. `ProjectionErrorHandler`
  logs that failure, as it logs every failure to store an error record; the rebuild manager lets it reach the
  caller.
- **On a trimmed or Native AOT host, register with a client you build**: `AddExcaliburElasticSearch`,
  `AddResilientElasticsearchServices(client, options)` or
  `AddMonitoredResilientElasticsearchServices(client, options)`. The registrations that take `IConfiguration`
  do not populate their settings there.
- **Handle the exception from `MonitorSecurityEventAsync`** when Elasticsearch does not accept the event.
- **Make automated responses idempotent.** A response can run more than once for one alert, as described
  above. **Set `AlertClaimLeaseDuration` longer than your slowest response**; a response that outlasts it is
  run a second time by another host while the first is still running.
- **Do not let a responder throw for a condition that will not clear.** An alert whose response throws stays
  claimed and is processed again after every lease, with an error logged each time.
- **Hand every sign-in to `AnalyzeAuthenticationEventAsync`.** Detection counts the failed sign-ins the
  monitor was handed and stored, and nothing else. Check `HasError` on the result. Expect a failed sign-in's
  analysis to take up to the sign-in index's refresh interval (one second by default), because the store
  waits until the sign-in is searchable.
- **Choose `SignInRetentionPeriod` for the personal data you are allowed to keep,** and run the hosted loop:
  retention is applied by the loop and by nothing else.
- **Store your security events yourself, in the index named by `Indices.SecurityEvents`,** with `timestamp`
  mapped as a date, if you use `CalculateSecurityRiskAsync(RiskCalculationRequest, ...)`. This package writes
  nothing there.
- **Do not point two kinds of monitor document at one index, and do not write other documents into the
  monitor's indices.** The first is refused at start-up; the second is yours to avoid.
- **Give the alert and threat indices a retention policy.** Nothing in this package deletes from them.
- **Give every threat you hand to `GenerateSecurityAlertsAsync` an identifier.** A threat with
  `Guid.Empty` gets a new alert on every call.
- **Handle the exceptions listed in the monitor section above**: a detected threat that was not stored, a
  generated alert that was not stored, a failed threat, alert or security-event read.
- **Name a rebuild's aliased target after the alias you want readers to use,** not after an existing index:
  an alias cannot take the name of an index.
- **Enable `DisableDirectStreaming` on the client if you want response bodies in logs or traces.** Without it
  there is no captured response body and none is recorded.
- **None for the client the monitor is given.** It needs no source serializer, no type metadata, no default
  index and no type mapping for these documents.

## Known gaps

- **Verified natively on win-x64 only.** No linux-x64 publish has been run.
- **Metrics emission is conditional; the labels this guarantee is about are not.** Every flag on
  `MetricsOptions` decides whether the instrument it names is created, and `Metrics.Enabled` false means no
  meter and no instrument at all (`Monitoring/ElasticsearchMetrics.cs:46`). The guarantee above is
  unaffected: it states which labels a trace, a metric and a request log carry **when one is emitted**, not
  that metrics are always emitted. Arms: `ElasticsearchMetricsOptionsShould`.
- **`Tracing.RecordOperationDetails` is read by nothing.** Setting it changes no span. The only tags it
  could plausibly gate are the index and document identifier the guarantee above states unconditionally,
  so whether a knob may narrow a guaranteed label is a contract question rather than an implementation
  one, and it has not been decided. Every other member of `TracingOptions` is read.
- **A response that outlasts the lease runs twice, concurrently.** Nothing renews a lease while a response
  runs, and nothing tells the first host its lease ran out until its completion is refused.
- **An alert whose response always throws is retried after every lease, forever.** There is no attempt limit
  and no dead-letter state for alerts.
- **Any change to a claimed alert's document refuses the completion**, not only a takeover: an application
  that updates an alert (for example to acknowledge it) between the claim and the completion causes the
  alert to be processed again after the lease.
- **The claim script needs inline scripting enabled on the cluster**, which is Elasticsearch's default. With
  it disabled every claim is refused and `ProcessSecurityAlertsAsync` throws.
- **The risk calculation reads at most 1000 security events, in no defined order,** from an index only the
  application writes; the cut is logged, not returned.
- **Nothing deletes stored threats or alerts.** Sign-in retention is not applied when the hosted loop does
  not run, and deletes at most 10,000 sign-ins per pass.
- **Retention goes by the sign-in's own timestamp**, which the application supplies. A sign-in handed over
  with a timestamp already older than the period is stored and deleted by the next pass.
- **`AnalyzeAuthenticationEventAsync` reports a failed sign-in store or read on its result rather than
  throwing**, so a caller that does not check `HasError` reads the analysis as "no threat".
- **An audit event's details are written through the client's source serializer** and were measured whole
  for the values the auditor itself puts there. A value of an application type placed in a security event's
  additional data was not measured.
- **The Elastic Cloud connection was verified against a synthetic identifier, not a deployment.**
- **`es.CloudId(cloudId)` without credentials remains on the builder and can only throw.**
- **No property-based coverage and no model.** The arms are examples chosen by hand; each forces one
  interleaving and does not search the others.
