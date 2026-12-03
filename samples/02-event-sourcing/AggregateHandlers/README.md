# Aggregate handlers with commit results

Run from the repository root:

```powershell
dotnet run --project samples/02-event-sourcing/AggregateHandlers -c Release -p:BuildExamplesAndTests=true
dotnet publish samples/02-event-sourcing/AggregateHandlers -c Release -r win-x64 -p:BuildExamplesAndTests=true
./samples/02-event-sourcing/AggregateHandlers/bin/Release/net10.0/win-x64/publish/AggregateHandlers.exe
```

The sample seeds an existing aggregate, dispatches a decision through
`AddAggregateHandlerWithResult`, verifies the persisted state and exact commit receipt, and checks
no-event and missing-aggregate decisions. Generated event metadata and generated result wrapping
allow the same consumer to run as a native executable. A second scenario uses the real in-memory
outbox, withholds its acknowledgement after acceptance, and verifies recovery with the original event
identities and session token.

Pass the returned `SaveResult` to `IProjectionSessionReader` when reading a separately configured
projection that must observe this write. This sample has no projection; a commit receipt alone
does not prove a separate projection has advanced. See `TransactionalInline` for transactional projection scenarios.
The in-memory event store is for development and loses data on restart.

`Program.CreateProvider` also accepts store and service registration callbacks. The SQL integration
tests in `AggregateHandlerTransactionShould` use those callbacks to compose this same handler and
event with SQL persistence, transactional outbox staging, and an actual outbox publisher. They verify
fresh-provider replay, the returned position, no-op saves, and rollback when staging throws before
event insertion. The test publisher observes delivery through an adapter; it does not prove a remote
broker's delivery guarantees. These managed SQL tests do not establish SQL NativeAOT support.

`OrderRenamed` explicitly implements `IIntegrationEvent`. When enabling outbox staging, register an
`IPayloadSerializer` backed by metadata for that concrete event, as the integration test does with
`OrderJson`. Persistence uses the separately registered `IEventSerializer`; replay must use the same
codec as the store. Outbox messages require the framed messaging codec consumed by the publisher.
A missing messaging codec or a failure preparing any integration payload fails the save before
append. The first scenario has no outbox. The recovery scenario registers both the messaging codec and
generated `OutboxMetadataSerialization`.

Builder registration supplies the repository with the registered tenant context. Manual construction
must pass that same context through `tenantContext`. Eventually-consistent saves containing integration
events require both explicit tenant provenance and `IOutboxPreparer` on the selected outer outbox store;
missing support fails before append. SQL Server and in-memory stores expose preparation when generated
metadata is configured. Unsupported providers or decorators are not silently bypassed. Transactional
staging keeps its separate transaction-owned route.

The repository prepares every message before append, retains the immutable handles, and accepts only
`Staged` or `AlreadyStaged`. A confirmed prefix is remembered, so retry resumes at the first unresolved
message even if an earlier receipt expires. `Unknown`, `Conflict`, `AdmissionExpired` and exceptions
leave the operation pending. Recovery preserves the original append session token. A duplicate-looking
exception or an existing delivery row never substitutes for receipt evidence.

`EventSourcedRepositoryOptions.OutboxAdmissionWindow` defaults to 24 hours and must be positive.
One deadline is captured before encoding and never renewed after an append may have committed.
If preparation consumes the window, append is refused. An uncertain append cannot be retried through
an append-capable API after observed expiry: that retry could create fresh events whose messages are
no longer admissible. This refusal stays latched if the local clock moves backward. Confirmed appends
may still reconcile retained receipts after expiry. Expiry can leave committed events unpublished;
inspect authoritative persistence state and preserve the operation instead of inventing new identities.

Keep the repository, aggregate, event identities and tenant scope available until recovery finishes.
A change before append prevents the write; a change after possible commit raises
`AppendOutcomeUnknownException`. Explicit event tenant metadata must match the captured context;
missing tenant metadata is filled from that context for the outbox envelope and stream partition.

Each repository admits at most 1,024 unresolved integration-event operations, with one per tenant,
aggregate type and aggregate ID. Concurrent retries and replacement operations are refused before
persistence. Success frees capacity; uncertainty retains it. This bounds operation count, not payload
bytes, and provides neither cross-process exclusion nor restart recovery. Process termination between
event append and outbox acceptance remains a known gap: the two are not yet one atomic step, so a crash
between them can leave an appended event whose integration message was never accepted. Use a supported
transactional strategy when the event and outbox writes must commit together. No new project template
is required: the sample extends the existing host registration and generated metadata.


## Typed live subscription

The live consumer also runs with a logger that throws from `Log`, then one that throws from
`IsEnabled`. Both cases must still deliver the typed event and finish scope-owned shutdown; the sample
checks that the failing callbacks actually ran. These controls run in managed and NativeAOT modes.
This protects against callback exceptions, not blocking loggers or arbitrary callback side effects.

`Program.CreateProvider` calls `es.AddSubscriptions()` on the existing event-sourcing builder.
The scenario resolves `IEventSubscriptionManager` from an asynchronous DI scope, creates a named
subscription, and verifies that disposing the scope shuts down the manager and refuses later creation.
The registration selects the final `"default"` keyed outer store and requires its governing
`ITenantContext`, serializer and logger factory. It does not bypass an outer decorator's capability denial.

The final scenario subscribes with both the aggregate ID and its aggregate type, using the same
generated `OrderJson` metadata as persistence. It saves an event before subscription, starts at `End`,
then verifies that a subsequent rename is delivered with its concrete event type and data. This
scenario runs in both the managed and native executable. It uses the development-only in-memory
store and a stable single-tenant scope; it does not establish durable subscription restart recovery.

`EncryptedSubscription.cs` also registers `AddEventSourcingCryptoShredding()` after the store and starts
the registered hosted services. It appends a `[PersonalData]` event through the selected outer store,
checks that encryption transformed the field before persistence, and receives its plaintext through a
bounded typed subscription. `OrderJson` includes the event's generated metadata. The sample uses real
AES-GCM with development-only in-memory keys and an explicit sample pepper; production deployments
must supply their own key management, secret configuration and durable erasure store. This scenario
does not demonstrate erasure execution or durable subscription recovery.

Every start mode requires `IEventStoreStreamReader` from the selected outer store. `End` starts
strictly after its authoritative head observation during setup. Missing capability or failed head
observation fails setup. `BufferSize` bounds fetched rows before materialization, including tombstones;
`MaxBatchSize` separately limits handler batches. These are row-count limits, not byte or latency limits.
The constructor requires the `ITenantContext` governing the selected store. The run captures its exact
partition before asynchronous setup; providers still authorize each read. Keep the store and tenant
scope alive until subscription shutdown. Separate reads do not fence a later erasure.

The alpha signature now requires `SubscribeAsync(aggregateId, aggregateType, handler, token)`.
There is no overload that invents a type from the aggregate ID. No template change is required for
this scenario; it extends the existing host, store and generated serializer registration.

The sample also resolves `IEventStoreStreamReader` directly and checks a one-row tenant-bound page
and the authoritative in-memory head. Live polling now consumes that same bounded capability.
It repeats the scenario through `TenantScopedEventStore`, composed with the public
`DecorateKeyedStores<IEventStore>` factory and a stable tenant identifier containing a trailing space.
The repository, scoped subscription manager, and bounded reader all use the decorated default store;
the page must preserve that exact tenant identifier. The decorator authorizes the requested partition
on every reader call and forwards its explicit address unchanged. The provider also authorizes reads.
The sample does not establish durable restart recovery or compatibility of every provider/decorator.

## Diagnostic failure isolation

The sample also composes `TelemetryEventStore` and `EventStoreThroughputMetrics` through the public
store decoration factory. It saves and reloads an aggregate while activity-start, activity-stop,
counter and histogram listeners throw. Commit/session information and persisted replay survive these
failures; independent metric instruments are still attempted. This scenario runs in managed and native modes.
It also performs bounded head and page reads through the same stack and requires exactly one
`get_head` and one `load_page` operation measurement, even when the listener throws after observing them.
Head observations emit operation telemetry but do not add loaded rows or payload-load duration.

`events_appended` measures newly committed events acknowledged by the provider. Recognized retries,
conflicts, failures and unknown outcomes do not add newly committed events. Unknown outcomes and
failed diagnostic delivery mean these metrics are not a durable event census. Load counts describe
returned stored rows, including tombstones, rather than successfully handled domain events.
The change uses existing registration and generated metadata, so no new template is needed.

## Exact tenant shard mapping

The hosted shard-map scenario uses `AddInMemoryTenantShardMap` with ordinal dictionaries and validates
case-distinct and padded tenant/shard identifiers, an explicit default, and copied configuration.
It clears the caller's dictionaries before starting the host, proving registration captured its own
configuration. Physical shard lookup never uses the unknown-tenant fallback. The scenario runs in
managed and native modes; its illustrative connection strings do not open database connections.
It also starts the event-sourcing host with an ambient tenant accessor, before establishing a tenant
scope, and a development-only resolver
that owns a separate publicly registered in-memory provider per shard. Saving and reloading one
aggregate ID under all three tenants verifies the keyed repository path reaches the intended store.
The keyed default and unkeyed aliases select the same router. The scoped subscription manager starts
at each tenant's observed stream end and receives a subsequent typed rename with a one-row fetch bound.
The reader retains its exact tenant and outer-store binding. Every call reauthorizes and checks that
binding; a replacement store or wrapper is refused. This does not fence live migrations or detect
an unobserved mapping change away and back to the same instance.
No new template is needed: this is an opt-in registration using the existing hosting/options pipeline.
