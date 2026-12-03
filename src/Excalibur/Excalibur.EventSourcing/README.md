# Excalibur.EventSourcing

Event sourcing infrastructure for the Excalibur framework.

## Installation

```bash
dotnet add package Excalibur.EventSourcing
```

## Features

- `IEventStore` - Event stream persistence abstraction
- `IEventSourcedRepository<T, TKey>` - Repository pattern for event-sourced aggregates
- `ISnapshotManager` and `ISnapshotStrategy` - Snapshot support for performance optimization
- `IUpcastingPipeline` - Event versioning and migration support
- `InMemoryEventStore` - In-memory implementation for testing
- NativeAOT compatibility depends on configured providers, payload metadata and dependencies; validate by publishing and executing the application’s native binary.

## Usage

```csharp
// Register event sourcing with a provider (SQL Server example)
services.AddExcalibur(x => x.AddEventSourcing(es =>
{
    es.UseSqlServer(opts => opts.ConnectionString(connectionString));
    es.AddRepository<OrderAggregate, Guid>(id => new OrderAggregate(id));
}));

// Or use in-memory for testing
services.AddExcalibur(x => x.AddEventSourcing(es => es.UseInMemory()));

// Use with aggregates
public class OrderAggregate : AggregateRoot<Guid>
{
    public void PlaceOrder(OrderDetails details)
    {
        Apply(new OrderPlacedEvent(Id, details));
    }
}
```

## Scoped live subscriptions

Call `es.AddSubscriptions()` on the event-sourcing builder after configuring your store and serializer.
Resolve `IEventSubscriptionManager` from an asynchronous DI scope:

```csharp
await using var scope = serviceProvider.CreateAsyncScope();
var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
var subscription = manager.CreateSubscription("order-changes", new EventSubscriptionOptions
{
    StartPosition = SubscriptionStartPosition.End,
    BufferSize = 100,
    MaxBatchSize = 50
});
await subscription.SubscribeAsync(order.Id.ToString(), order.AggregateType, HandleEvents, cancellationToken);
// Keep the scope alive for the subscription's intended lifetime.
```

The manager uses the final `"default"` keyed outer store and requires its governing `ITenantContext`,
`IEventSerializer` and `ILoggerFactory`. The store must expose `IEventStoreStreamReader`; missing
capability fails subscription setup. `End` observes the authoritative head, while `BufferSize` bounds
stored rows before materialization and `MaxBatchSize` bounds handler delivery. The row limit does not
bound bytes or latency. Delivery is at least once, with process-local positions.

The encrypting decorator mediates bounded reads when the inner store supports them. It authorizes the
explicit tenant, captures encryption settings before storage access, and validates the whole page before
decryption. Personal fields and encrypted metadata remain transparently decrypted; erased markers pass
through without key access. No unbounded load fallback is used.

Exceptions from the subscription logger's `IsEnabled` and `Log` callbacks do not change lifecycle,
delivery or cursor outcomes. Actual storage, decoder and handler failures retain their retry behavior.
Blocking diagnostics can still delay execution; logger-factory creation, scope callbacks and callback
side effects are outside this exception-isolation guarantee.

Asynchronous scope disposal waits for active handlers before releasing scoped dependencies. Call
shutdown outside subscription callbacks. See the
[AggregateHandlers sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/02-event-sourcing/AggregateHandlers)
for generated event metadata, public registration and managed/native execution.

## Static tenant shard maps

Register the built-in map with `services.AddInMemoryTenantShardMap(shards, tenantMappings, configure)`.
Both inputs are copied at registration and use exact ordinal tenant and shard identifiers, including
case and trailing spaces. Construct the input dictionaries with `StringComparer.Ordinal`; previously
collapsed entries cannot be recovered. Each shard key must match its `ShardInfo.ShardId`.

The optional configuration shares `ShardMapOptions` with `EnableTenantSharding`. Startup validation
rejects empty maps and missing default shards. Unknown tenants use the configured default or fail;
physical shard lookup never falls back. The map is immutable and does not implement live migration.
An existing custom `ITenantShardMap` is preserved; repeated registration retains the first map.

When sharding is enabled, keyed `"default"` and unkeyed event-store aliases select the same singleton
router, keeping repository and subscription consumers on the routed path. Resolver and tenant-context
dependencies must be singleton compatible. The AggregateHandlers sample verifies hosted registration
and three separate in-memory shard stores in managed and native modes. Optional capability refusal
is preserved rather than bypassed.

When the selected outer shard store exposes `IEventStoreStreamReader`, the router returns a mediated
reader that captures the tenant and outer store instance. Each read checks exact tenant authorization
and the same binding. A replacement fails the read; stop the run and resolve a new reader. This is not
a live migration fence and cannot detect replacements restored between reads or changes hidden inside
the same binding or external endpoint. The sample also exercises routed typed live subscriptions.

## Store diagnostics

`TelemetryEventStore` and `EventStoreThroughputMetrics` isolate throwing activity and metric
callbacks from ordinary load/append results, provider exceptions and cancellation. Independent
instruments are attempted separately, and activity shutdown restores the preceding ambient activity.
The AggregateHandlers sample exercises real in-memory persistence and replay through both decorators
with throwing listeners in managed and native executables.

`events_appended` counts only newly committed events acknowledged by the provider. Recognized retries,
conflicts, failures and unknown outcomes add zero. This is observed throughput, not a durable census;
uncertain outcomes and failed measurement delivery can leave events uncounted. Load counts describe
returned stored rows, including tombstones. The bounded reader capability is mediated by both decorators:
`get_head` and `load_page` receive operation telemetry, and pages contribute stored-row throughput.
Head observations do not contribute loaded rows or payload-load duration. Other optional capabilities
require separate mediated instrumentation.

## Migrating an event stream

`IMigrationRunner` copies one event stream into another. Describe each copy with a `MigrationPlan` and add
it to `MigrationRunnerOptions.Plans`:

```csharp
services.AddEventSourcingMigration(migration =>
    migration.Plans.Add(new MigrationPlan(
        AggregateType: "Order",
        SourceAggregateId: "order-42",
        TargetAggregateId: "order-42-v2")));

var result = await runner.RunAsync(options.Value, cancellationToken);
```

A plan may also name a `TargetAggregateType`, an `EventFilter` and a `TransformFunc`. The runner returns one
`MigrationPlanResult` per plan with an outcome of `Completed`, `Truncated`, `Failed`, `Unknown` or `NotRun`,
and refuses a run with no plan, two plans with the same target, or a target that is a plan's source.

The target stream is the only checkpoint. Each run verifies that every event already in the target is the
one the plan produces at that position (identifier, type, payload bytes, metadata bytes) and appends the
rest in batches chained by expected version. The first append that is not confirmed stops the plan, and a
reported count never exceeds what the store confirmed. Running the same plan again completes the copy;
`Unknown` means the last batch may or may not be there, and the next run finds out. A source event with no
payload fails the plan before anything is written. `DryRun` writes nothing.

`services.AddEventSourcingMigration(configuration.GetSection("EventMigration"))` binds the scalar
settings `DryRun`, `ContinueOnError`, `ParallelStreams`, `BatchSize` and `MaxEvents` using generated BCL
configuration binding. Missing keys preserve earlier settings; empty or malformed values fail with an
actionable error, and range validation runs at host startup. Plans are added in code.

What you must do:

- Stop writers to the source for the duration. Later events are copied by a later run of the same plan;
  `LastSourceVersionRead` reports where a run stopped reading.
- Expect migrated events to be new events, with new identifiers and new global positions. Global-stream
  projections and subscribers see them as new.
- Keep `BatchSize` within the provider's atomic append limit.
- Treat the copy as a separate stream for erasure: erasing the source does not reach it.
- Size the run for memory: both streams are read whole.

Verified against the in-memory event store only. These APIs are separate from the SQL schema migration CLI.

## Related Packages

- `Excalibur.EventSourcing.SqlServer` - SQL Server event store implementation
- `Excalibur.Domain` - Domain building blocks (AggregateRoot, entities)
- `Excalibur.Dispatch.Abstractions` - Domain event interfaces

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
