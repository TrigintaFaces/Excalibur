# CQRS application

Run `dotnet restore` and configure `ConnectionStrings:EventStore` for the selected database.

Give each new domain event a distinct, stable `EventId`. Stores reject repeated IDs within
one append batch before storage access. A retry of that append must retain its original
ordered events and identities; do not generate replacement IDs to bypass validation or
to resolve an uncertain commit.

For SQL Server or PostgreSQL, create the database and apply the matching provider package's
event-store, snapshot, and `004_CreateSubscriptionCheckpointSchema.sql` scripts before starting
the application. SQL Server uses `001_CreateEventStoreSchema.sql` and `002_CreateSnapshotSchema.sql`;
PostgreSQL uses `001_CreateSnapshotSchema.sql` and `002_CreateEventStoreSchema.sql`.
The restored `Excalibur.EventSourcing.SqlServer` or `Excalibur.EventSourcing.Postgres` package
contains these scripts; `dotnet nuget locals global-packages --list` locates the package cache.
The application creates the versioned projection table using the provider's schema generator.
For production, run this same schema generation during deployment with migration credentials.

The durable database variants persist both projection rows and checkpoints in the selected database.
Multiple application instances use the same read model. The in-memory variant is for development:
its events, projections, and checkpoints all disappear when the process stops.
In-memory event reads return detached payload and metadata buffers. Compare persisted event
identifiers and values across reads; modifying a returned buffer does not update the event store.
Keep these three stores together: pairing an in-memory read model with durable checkpoints is
refused after its instance is replaced, because an empty dictionary cannot inherit completed progress.

Run `dotnet run`. Projection processing runs in the background. Pass a successful command's
`Session` receipt to `new GetOrderQuery(created.OrderId, created.Session)` for reads that must
observe that write. The query returns both `Projection` and `Freshness`; omitting the session
performs an immediate read without waiting. An incomplete projection does not undo an
event commit; retry the read rather than submitting the command again.

Keep `orders-read-models` stable when adding projections. Increment `ProjectionVersion` when
changing existing persisted semantics and use a new physical generation. Do not rename the
subscription to force a replay. Aggregate snapshots are optional and do not replace projection
checkpoints or the retained events needed to populate a new projection.

If you enable automatic snapshots, keep custom policy event counts as `long`.
Snapshot policy or storage failures after commit preserve the successful save receipt;
monitor snapshot warnings and retry derived work, not the already committed command.

If you select Redis, use Redis 7.0 or newer and grant the event-store script its required command/key
permissions. Append preflight rejects insufficient permissions before writing events or retry metadata.
Pass cancellation tokens through the repository calls. Redis rejects cancellation
observed before dispatch, including during event preparation. After dispatch it awaits the response;
an acknowledged commit remains successful even when the request token is cancelled. An unknown
append outcome needs reconciliation and must not be treated as proof that nothing was written.

For NativeAOT, pair `AddAotEventSerializer` and a generated JSON context with explicit
`RegisterEventTypes<TEvent>()` registrations for every persisted event name. Startup checks the
built-in serializer's actual registry; a generated context alone does not register stored names.

Enable `WithProjectionHealthChecks()` for gap and lag monitoring. A persistent observed global-stream
gap clears only after a read covers that missing position. An incomplete gap-inventory warning means
unresolved-position capacity was exceeded or a delayed read outlived retained recovery evidence;
investigate and repair the store before resetting monitoring by
restarting the host. A restart alone does not repair event history.

The sample exposes `POST /api/orders` with `{ "productId": "widget", "quantity": 2 }`,
`POST /api/orders/{id}/ship`, and `GET /api/orders/{id}`. Carry the write response's
`sessionToken` as `?after=<token>` on GET when consistency is required. A bounded read that
cannot confirm freshness returns HTTP 202; a confirmed read returns its projection and freshness.
The create response nests its token under `session`; the ship response is the receipt itself.

Projection storage admission is registered automatically. Defaults allow four reads and four writes
per configured resource, with an application-wide limit of 16 operations. Each host has its own
budget. For smaller shared databases, configure `ProjectionCapacityOptions` with lower limits;
reserve capacity for other application work. These limits govern framework logical operations,
not exact SDK connection counts. See the projection evolution documentation for queue metrics,
resource identity, and deployment limits.

## Repository operations and transactional models

The generated command handlers use the registered `IEventSourcedRepository<Order, Guid>` directly.
Load with `GetByIdAsync`, invoke the aggregate's business method, then call `SaveAsync`. The framework
tracks committed versions and appends pending events; no provider-specific repository implementation
or start-versus-append branch is required. For client preconditions, pass an opaque client ETag to
`SaveAsync(order, expectedETag, cancellationToken)` and return `order.ETag` after success.

This template deliberately defaults to **Async** projections with DI handlers and session-aware reads.
Those semantics remain unchanged. If an aggregate-local read model must commit atomically with its
events in SQL Server or PostgreSQL, use `TransactionalInline` starting in `10.0.0-alpha.21`.
This requires a dedicated transactional table, synchronous deterministic `When` handlers, and reading
that model through `IProjectionStore<T>`. Changing `.Async()` to `.TransactionalInline(...)` alone is
insufficient: `WhenHandledBy` and global session-token reads are not supported for transactional models.
Keep the existing background host for any separate Async/Inline projections you retain. The in-memory
variant does not implement TransactionalInline.

Follow the [consumer repository guide](https://docs.excalibur-dispatch.dev/docs/event-sourcing/consumer-repository)
and [relational provider setup](https://docs.excalibur-dispatch.dev/docs/event-sourcing/transactional-inline).

## Optional SQL Server historical imports

The database choice configures the generated event-sourcing application. A CDC/backfill pipeline is
an explicit application addition. Add `Excalibur.Cdc.SqlServer`, `Excalibur.Data.DataProcessing`, and
`Excalibur.Data.SqlServer` when that pipeline is needed, provision its state/queue/target schemas, and
prepare a shared cutoff before starting workers. Use the same persisted window for both sides.

The [SQL Server backfill recipe](https://docs.excalibur-dispatch.dev/docs/patterns/data-processing#reusable-sql-server-target-helper)
shows a typed handler backed by reusable batch existence checks and atomic missing-only inserts.
Its target keeps live rows and tombstones under one complete unique key, including tenant identity.
Keep CDC writes ordered and retain deletion coverage while historical imports can still arrive.
This is separate from this template's event-sourced read-model projections; adding a helper does not
change projection ownership or turn an ordinary handler into a missing-only backfill handler.
The complete runnable consumer sample is `samples/02-event-sourcing/TransactionalInline` in the repository;
it covers SQL Server, PostgreSQL, SQLite and Oracle, scoped services, ETags, audit metadata and rollback.

## Aggregate decisions with commit receipts

The shipping command uses `AddAggregateHandlerWithResult<Order, Guid, ShipOrderCommand>`.
Its decision only calls `Order.Ship()`; the registered handler loads the aggregate, captures its ETag,
and persists the decision with optimistic concurrency. The endpoint returns the exact `SaveResult`,
whose session token can be supplied as `after` on a read that must observe the write. Missing orders
raise `ResourceNotFoundException`, mapped to HTTP 404 by the configured exception handler.

Do not also register a handwritten shipping handler or the void aggregate-handler form for this
command. Event creation still uses the existing creation handler because aggregate decisions require
an existing aggregate. A commit receipt does not itself stage an outbox message or prove projection
freshness. The generated test suite verifies the shipping receipt and load-time concurrency token.

## Retrying in-memory event appends

When using the in-memory development provider, preserve the complete ordered event batch on a retry.
It recognizes the original batch even after later writes; partial overlaps, reordered identities and
cross-stream identity reuse are rejected before the batch is written. Do not regenerate events or
rebase the expected version after an uncertain acknowledgement. Identity recognition does not verify
changed payloads, and in-memory receipts do not survive process restart. Persistent providers require
their own documented retry and transaction guarantees.

When enabling automatic snapshots, metric measurement callback exceptions do not prevent snapshot policy evaluation
or persistence and do not turn a successful snapshot into a reported failure. Snapshot failures remain
best-effort after the event commit. The generated application does not enable snapshots by default;
configure them explicitly for aggregates that support snapshot creation and restoration.

Global `UseAutoSnapshots` settings apply to all aggregate names; `UseAutoSnapshots<TAggregate>` overrides
inherit untouched settings and take precedence in either registration order. Both registration forms
validate thresholds at startup. Configuration-based registration uses generated binding.

To copy an event stream into another, add a `MigrationPlan` (aggregate type, source identifier, target
identifier) to `MigrationRunnerOptions.Plans` through `AddEventSourcingMigration` and call
`IMigrationRunner.RunAsync`. `DryRun`, `ContinueOnError`, `ParallelStreams`, `BatchSize` and `MaxEvents` can
be bound from configuration; plans are added in code. Stop writers to the source first, and expect the
copied events to carry new identifiers. Running the same plan again completes an interrupted copy.
