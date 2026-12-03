# Excalibur.EventSourcing.Redis

Redis implementations for Excalibur event sourcing using Redis Streams for event storage and Redis Hash for snapshots.

## Features

- **RedisEventStore** - Event store using Redis Streams with Lua-scripted optimistic concurrency
- **RedisSnapshotStore** - Snapshot store using Redis Hash with optional TTL
- Undispatched event tracking via Redis Sorted Set for outbox pattern support

## Quick Start

```csharp
// Registers the Redis event store and snapshot store together.
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseRedis(redis => redis.ConnectionString("localhost:6379"))));

// With a key prefix and a non-default database index:
services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
    es.UseRedis(redis => redis
        .ConnectionString("localhost:6379")
        .KeyPrefix("es")
        .Database(0))));
```

## Cancellation

Pass the request token to event and snapshot operations. An already-cancelled token throws
`OperationCanceledException` before work starts, including an empty append. Append and snapshot save
check again after preparing consumer data and before dispatching the Redis command.

Cancellation is cooperative: a cancellation racing with dispatch cannot guarantee that the server
did not execute the command. Once dispatched, the provider awaits the Redis response and preserves
an acknowledged commit even if the token is cancelled. A lost append acknowledgement remains
`AppendOutcome.Unknown`; cancellation is not proof of rollback. Redis client timeouts still apply.

## Redis Data Model

Event appends require **Redis 7.0 or newer**. The append script checks every required mutation's
permissions before executing any write, including receipt publication and pruning. This prevents an ACL
denial on a later command from leaving events without their version counter or retry identity.
The script rejects unsupported servers, incompatible stream-key types and denied mutation permissions
before changing data. An acknowledged preflight rejection returns `AppendOutcome.Failed`.

This does not promise rollback for every possible script failure. If a reply is lost or execution
fails without an explicit rejection result, the outcome remains unknown and needs reconciliation.
Recognized retries and concurrency-conflict checks do not require mutation permissions.

### Event Streams
- Key pattern: `es:{aggregateType}:{aggregateId}`
- Each entry contains serialized `StoredEvent` JSON
- A companion per-stream version counter is used for optimistic concurrency control

### Snapshots
- Key pattern: `snap:{aggregateType}:{aggregateId}`
- Stored as Redis Hash with fields: snapshotId, aggregateId, aggregateType, version, createdAt, data, metadata
- Only latest snapshot is stored per aggregate

## Requirements

- Redis 7.0+ (for in-script permission preflight)
- StackExchange.Redis 2.x

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

## Bounded append retry receipts

Retries must carry the original expected version and complete ordered event-ID list in the same
tenant-qualified stream. The receipt does not recognize a subset, reordered list, partial match,
or combination of independent commits. If any ID is blank, the whole batch has no retry receipt.
Identifiers must be well-formed UTF-16. Per-stream versions are limited to 9,007,199,254,740,991
so Lua arithmetic, stored counters, and receipt scores remain exact.

Receipts use the versioned `:retry:v2` companion key. Legacy `:retry` metadata is neither interpreted
as a complete receipt nor deleted. `RetryRecognitionWindow` bounds the number of identifiable
appends retained; receipt memory also grows with batch size and ID lengths. After eviction, a retry
cannot be certified. This is not permanent event-ID ownership, refreshed-head retry detection,
payload equality, or stream incarnation protection.

The script checks supported command permissions before writes and publishes a receipt only after
all events and the version update. Redis script execution does not roll back earlier writes after a
runtime error. Lost replies and errors after dispatch therefore remain `Unknown`; absence of a
receipt is not proof of rollback. A successful receipt can reconcile completed event writes even
when later receipt pruning failed.

### Executable retry examples

The [retry witness scenarios](../../../tests/integration/Excalibur.Integration.Tests/Data/EventStore/RedisAppendRetryWitnessShould.cs)
show exact retries after subsequent commits, rejected subsets and reordered batches, anonymous IDs,
and numeric boundaries against a real Redis container. The
[recognition-window scenarios](../../../tests/integration/Excalibur.Integration.Tests/EventSourcing/Redis/RedisEventStoreRetryRecognitionWindowShould.cs)
show eviction and coexistence with legacy metadata. Run them from the repository root with Docker available:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj `
  -p:BuildExamplesAndTests=true -p:SolutionDir="$PWD/" -p:SolutionName=Excalibur `
  --filter "FullyQualifiedName~RedisAppendRetryWitnessShould|FullyQualifiedName~RedisEventStoreRetryRecognitionWindowShould"
```

Keep the event IDs, order, and expected version unchanged when retrying an uncertain append.
A conflict outside the receipt window requires reconciliation; it does not prove that the original
attempt wrote nothing. These examples verify Redis runtime behavior, not Native AOT deployment.
The registration API is unchanged, so this repair requires no new template configuration.
