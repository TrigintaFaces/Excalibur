---

sidebar_position: 2

title: What's New

description: What changed in Excalibur 10.0.0, grouped by subsystem, with everything you must do to upgrade.

---



# What's New



## 10.0.0 (pre-release)



**10.0.0 is the first release on the 10.x line.** It single-targets `net10.0`, and the major version tracks the .NET major it targets. The previously published line was `3.0.0-alpha`, so everything on this page arrives in a single step for anyone moving from it.



That is why this page is organised by **subsystem rather than by date**: no part of it shipped separately, so there is no chronology for you to navigate. If you are upgrading, read [Before you upgrade](#before-you-upgrade) first — it is the only section that requires action.



:::warning Known issues in this pre-release

This release has identified defects, including tenant-isolation and coverage gaps that affect what you can safely rely on. **[Read the known issues](./known-issues.md)** before depending on this release in production.

:::



---



## Licensing

**Licensing.** As of 10.0.0-alpha.12 the licence set is Excalibur License 1.1 OR AGPL-3.0-or-later OR SSPL-1.0. Apache-2.0 was part of the set up to and including 10.0.0-alpha.11 and is not offered in alpha.12 or any later version. Each package declares its licence as a bundled file, so the `LICENSE` inside the version you installed is the authoritative statement of terms for that version. Packages built from the current source additionally bundle `licenses/LICENSE-APACHE-2.0.txt` as a third-party attribution, for code adapted from the Apache-2.0 licensed CloudEvents C# SDK; it is an attribution and not an addition to the licence set, and the bundled `LICENSE` remains the statement of the terms you may choose from.

## New hosting packages



**`Excalibur.Dispatch.Hosting.Grpc`** maps gRPC methods to Dispatch handlers: unary, server, client and duplex streaming, with no reflection, so a gRPC service publishes as Native AOT. A failed dispatch ends the call with the gRPC status that matches the HTTP endpoints' verdict. See [gRPC endpoints](./deployment/grpc-endpoints.md).



**`Excalibur.Dispatch.Aspire`** adds every Excalibur activity source and meter, and the transport health check, to a .NET Aspire application's service defaults with `builder.AddDispatchServiceDefaults()`. See [.NET Aspire](./deployment/aspire.md).



## Before you upgrade



Everything on this page that requires you to change code, change a schema, or make a decision — collected in one place. Nothing else in this document needs action.

### A change-feed start position is now one value, and a missing companion cannot be built (breaking)

**If you set `StartPosition`, `ContinuationToken` or `StartTimestamp` on `ChangeFeedOptions`, replace all three with `Position`. The compiler will find every site.**

<!-- The fence is `csharp ignore` deliberately. Its LEFT column is a counter-example by construction: it
     shows the members this release REMOVED, so it cannot compile and must not -- that is the whole point
     of a migration note's "before". Marking it is what the doc-example arm asks for in exactly this case,
     and the arm caught it the moment the members went away, which is the arm working. The side-by-side
     layout is not compilable C# either way, since each line carries two statements. -->

```csharp ignore
// Before                                              // After
new ChangeFeedOptions {                                new ChangeFeedOptions {
    StartPosition = ChangeFeedStartPosition.Beginning      Position = ChangeFeedPosition.Beginning
};                                                     };

new ChangeFeedOptions {                                new ChangeFeedOptions {
    StartPosition = ChangeFeedStartPosition.Now            Position = ChangeFeedPosition.Now
};                                                     };

new ChangeFeedOptions {                                new ChangeFeedOptions {
    StartPosition = ChangeFeedStartPosition.FromTimestamp, Position = ChangeFeedPosition.FromTimestamp(at)
    StartTimestamp = at                                };
};

new ChangeFeedOptions {                                new ChangeFeedOptions {
    StartPosition =                                        Position = ChangeFeedPosition.FromContinuation(token)
        ChangeFeedStartPosition.FromContinuationToken, };
    ContinuationToken = token
};
```

`ChangeFeedOptions.FromContinuation(token)` and `ChangeFeedOptions.FromTimestamp(at)` are unchanged and remain the shortest way to write the last two. `ChangeFeedStartPosition` is gone; `ChangeFeedPositionKind` names the four kinds if you need to switch on one, and `ChangeFeedPosition.Kind` reports it.

**Why, and it is a data-loss fix rather than a tidy-up.** A kind and the value it needed used to be three independently-assignable members, so `StartPosition = FromContinuationToken` with a null token was a legal object. Four providers then read that state through a total switch whose fallthrough arm meant "start at now" — so a consumer who reloaded a continuation token they had persisted, got back null because nothing had been saved, and passed it in the documented way, silently resumed at the present instant and lost every change written while they were down. No exception, no log, nothing downstream able to tell. The kind and its value are now one value reached only through a factory, so that state is not representable rather than guarded against, and the guard is what gets forgotten.

**Two smaller changes travel with it.** `MaxBatchSize`, `PollingInterval` and `MaxConsecutiveCheckpointFailures` now reject a non-positive value at construction instead of only documenting that they must be positive — a zero used to reach the providers. And a provider that cannot honour a position you supply now throws `NotSupportedException` naming itself and the position, before it yields anything, instead of starting somewhere else: DynamoDB Streams has no instant-based iterator, so a timestamp position is refused there rather than quietly becoming the start or the end of the retained window.

### CloudEvents moved to its own package (breaking)

**If you use CloudEvents, add one package reference. If you do not, you now carry no CloudEvents dependency at all.**

```bash
dotnet add package Excalibur.Dispatch.CloudEvents
```

The CloudEvents encoding — `CloudEventEnvelopeConverter`, `CloudEventMiddleware`, `CloudEventSerializer`, `CloudEventOptions`, the schema registry, `AddCloudEvents()`, `UseCloudEvents()` and `UseCloudEventBatching()` — now ships in `Excalibur.Dispatch.CloudEvents` instead of `Excalibur.Dispatch`. The namespaces, the type names, the registration calls and the attribute names on the wire are all unchanged, so the only edit is the package reference; a project that referenced a transport package gets it transitively where that transport offers `UseCloudEvents()`.

**Why.** `Excalibur.Dispatch` referenced the CloudEvents SDK unconditionally, and its default serializer composed the SDK's source-generated JSON metadata into the resolver chain every consumer gets. A source-generated context roots every type it covers, so the trimmer could not remove the SDK even from a build that never mentions a CloudEvent — and the rooted metadata is built on first use, which is startup cost. A consumer replacing MediatR with this framework paid both for an encoding they never touch, and that cost is heaviest exactly where it is least affordable: a serverless or edge instance pays startup on every scale-out.

**One guarantee changed with it, and it is a timing change rather than a behaviour change.** The framework used to prove its CloudEvents envelope metadata resolvable while building that default serializer. It now proves the same thing in our own test suite, against both CloudEvents serialization paths, so a regression fails our build instead of your first publish. Nothing about what goes on the wire is affected.

### The message context accessor is opt-in, and a follow-up dispatch names its parent

`AddDispatch()` no longer registers `IMessageContextAccessor`, and the dispatcher publishes an ambient
context only on a host that registered it. `UseContextEnrichment()` and `UseAllFeatures()` do not register
it either. This is the model ASP.NET Core uses for `IHttpContextAccessor`. A handler does not need the
accessor: it receives its context as the `context` parameter of `HandleAsync`.

**What you gain.** On a default host a dispatch publishes nothing. Measured in November 2026 in a Release build under the
unit-test host, with singleton handlers that complete synchronously, a command and a typed query each
allocate 0 B per dispatch, both on a context the caller supplies and with no context passed. With the
accessor registered the same dispatches allocate 160 B (on a caller's context) or 184 B (no context passed). Tenant and authorization middleware and
scoped handlers add their own allocations and were not part of this measurement.

**What to change.** Three things, each only if it applies to you:

1. **You inject `IMessageContextAccessor`.** Resolving it now fails unless the host registers it. Inside a
   handler, use the `context` parameter instead. In a service beneath a handler, take the context as an
   argument, or register the accessor and accept one `AsyncLocal` write per dispatch:

   ```csharp
   services.AddDispatch();
   services.AddMessageContextAccessor();
   ```

2. **A handler dispatches a follow-up message.** Pass the child context
   (`CreateChildContext` is in namespace `Excalibur.Dispatch.Features`):

   ```csharp
   // before: a child only because the dispatcher published an ambient context
   await dispatcher.DispatchAsync(new ReserveStock(action.Sku), cancellationToken);

   // after: a child on every host
   await dispatcher.DispatchAsync(new ReserveStock(action.Sku), context.CreateChildContext(), cancellationToken);
   ```

   The first form still compiles. On a default host it now starts a **new root**: the follow-up carries
   none of the parent's correlation, causation, tenant or user, and nothing fails. Analyzer
   [DISP009](./diagnostics/DISP009.md) reports it as a warning and its code fix rewrites it. With the
   accessor registered the first form is still a child.

3. **You call `IOutboxWriter.WriteAsync` or `WriteScheduledAsync`.** Both take the context as a required
   parameter before the cancellation token. Inside a handler, pass `context`:

   ```csharp
   await outboxWriter.WriteAsync(new OrderCreatedEvent(orderId), destination: "orders", context, cancellationToken);
   ```

   The writer no longer reads an ambient context, so the outbox works on a default host.

**Known gap.** DISP009 sees only calls written inside `HandleAsync`. A service called by a handler that
dispatches with `DispatchAsync(message, cancellationToken)` on a default host starts a root, and nothing
reports it. Pass the context down to that service.

**One dispatch per context.** `DispatchAsync(message, context, cancellationToken)` dispatches **on** the
context it is given. Passing the context a handler is currently running with is refused with
`InvalidOperationException` only on a host that registered the accessor. On a default host nothing refuses
it; dispatching one message at a time per context is your obligation, and `context.CreateChildContext()`
is the form that keeps it.

### A received message that nothing handles is dead-lettered at once

An event received through `AddTransportInboundPump` or the serverless inbound dispatcher that has no handler
registered in the receiving process used to be acknowledged, which removed it from the broker with no handler
having run and no error. It is now dead-lettered at once with the reason "no handler is registered". A
received command with no handler, which used to be retried up to `MaxDeliveryAttempts` first, is
dead-lettered on its first delivery.

If an endpoint legitimately receives event types it does not handle, for example a subscription to a topic
other services publish to, set the option on that endpoint; such messages are then acknowledged and logged as
a warning:

```csharp
services.AddTransportInboundPump("orders", consumer => consumer.AcknowledgeUnhandledMessages = true);
```

`MessageDisposition` gains `Unhandled`, reported with a failed result for such an event. An event published
in-process with no subscriber still succeeds.

### A message received at an older version reaches the current version's handler

With `AddMessageUpcasting` registered, an event or action that is dispatched or received at an older version is
upcast to the latest registered version before its handler is chosen. Before, this happened only for events
read back from the event store and for events published through the opt-in bus decorator, and a message
received from a transport was not upcast at all. `AddUpcastingMessageBusDecorator` is no longer needed for
this and may be removed from a host; leaving it registered changes nothing.

The upcast happens after the inbox has identified the message, so deploying a new version does not change
how a message already in flight is deduplicated.

### `RequireTransactionalExactlyOnce` checks what the pipeline actually runs

A host that sets `RequireTransactionalExactlyOnce` is now refused at start-up in three cases where it used to
start and deliver a weaker guarantee than it asked for:

- the inbox is not in the dispatch pipeline. Add it with `AddDispatch(dispatch => dispatch.UseInbox())`;
- the inbox store offers `ITransactionalInboxStore` but not `IScopedTransactionalInboxStore`, the seam the
  inbox middleware commits through. Every store this framework ships offers both;
- a different inbox store is registered without a key than under the `"default"` key. Register one.

### Inbox options that configured nothing are removed

Nine options suggested they set how long the inbox remembers a processed message, and nothing read them.
They are removed; setting them had no effect, so removing them changes no behaviour. If your code or
configuration sets one, delete the line:

- `ExactlyOnceOptions.DeduplicationTimeToLive` (and the static `ExactlyOnceOptions.Validate`)
- `InboxOptions.DefaultMessageTimeToLive` in `Excalibur.Dispatch.Options.Delivery`
- `InboxConfigurationOptions.MaxRetention`, `CleanupInterval`, `CleanupIntervalSeconds` and `RetentionDays`
- the `InboxRetentionOptions` class in `Excalibur.Dispatch.Options.Configuration` (the class of the same name in
  `Excalibur.Compliance.Retention` is unaffected and is the one that works)
- `FirestoreInboxOptions.DefaultTtlSeconds`
- `ElasticsearchInboxOptions.RetentionDays`

How long a processed message is actually remembered is a setting of each inbox store. On SQL Server,
PostgreSQL, Oracle, Firestore and Elasticsearch nothing removes processed entries by default: enable inbox
retention, or the table grows without bound. See the inbox pattern page for the window on each store.

### Integration events from an event-sourced aggregate need a SQL Server or in-memory outbox store

Saving an aggregate that raised an integration event stages it through a capability (`IOutboxPreparer`) that
only the SQL Server and in-memory outbox stores offer. Both offer it with no serialization registration — the
framework supplies default header metadata, and you register `OutboxMetadataSerialization` only to replace it
when your headers carry your own object types. Staging still needs your own `IPayloadSerializer`, because the
payload is your event type; a host that would stage without one is refused at start-up, naming the line to
add. Over a store that does not offer it the save throws
`InvalidOperationException` before anything is
appended, including under the default staging strategy; beside a Cosmos DB, DynamoDB or Firestore outbox, which
gives the repository no store at all, the save throws for the same reason unless the repository states
`OutboxStagingStrategy.Deferred`. Nothing is saved and nothing is lost. Earlier 10.x prereleases staged through
every store.

Changed in this release: a host whose repository would stage through a store that cannot do this, under an
explicit strategy or the default one, is refused at start-up instead of at the first save when at least one
integration event type is registered. Both refusals name the store, the missing capability and the alternatives
(`Transactional`, or `Deferred`).

### A health-based leader that reported unhealthy once never competed again

On the SQL Server and PostgreSQL health-based electors, a leader that called `UpdateHealthAsync(false)` stepped
down (with `StepDownWhenUnhealthy`, the default) and was then out for the life of the process: reporting healthy
did nothing, and `StartAsync` returned successfully without starting anything. If one dependency made every
candidate report unhealthy once, the resource had no leader until the processes were restarted, with no error
anywhere. The step-down now suspends the candidate, and its next healthy report makes it compete again. A
candidate the host stopped is not restarted by a health report.

Affected: every 10.x prerelease of `Excalibur.LeaderElection.SqlServer` and `Excalibur.LeaderElection.Postgres`
that includes the health-based elector; this is stated inclusively and was not narrowed per version.

### A leader-election candidate dropped out for good after one failed release

On the Redis, PostgreSQL, SQL Server, Consul and Kubernetes electors, a release or cleanup call that failed
while the election was running (a timeout is enough) ended that candidate's participation for the life of the
process: `IsLeader` stayed false and a later `StartAsync` threw. The release runs on every attempt that loses
the race, so every follower was exposed on every retry interval, and one shared blip could remove all of them.
A failed release while running is now logged and the candidate attempts again at its next retry interval. A
release that fails during a stop is still reported by `StopAsync` and `DisposeAsync`. MongoDB already behaved
this way.

Affected: every 10.x prerelease of those five packages; stated inclusively, not narrowed per version.

### A cache policy of "do not cache null" turned caching off for the whole message

The caching middleware asked the result cache policy about a `null` result before the handler ran, and read a
refusal as "never use the cache for this message". A policy such as `(message, result) => result is not null`
therefore disabled caching silently: every request reached the handler and the hit rate was 0%. This affected a
global policy on `ICacheable<T>` messages, and a per-message `IResultCachePolicy<TMessage>` on both `ICacheable<T>`
and `[CacheResult]` messages. The policy is now asked only with the result the handler produced.

Behaviour to be aware of: the cache is now always consulted for a cacheable message, including one whose policy
refuses every result. A policy was never a way to skip the lookup; a refused result is simply not stored.

Also fixed: a per-message policy class that also implemented `IResultCachePolicy` failed every dispatch of its
message with `AmbiguousMatchException` (outside trimmed and Native AOT builds, which were unaffected).

### On Cosmos DB and MongoDB, `ProcessBatchAsync` no longer saves the CDC position itself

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

### Access reviews: `RevokeUnreviewed` revokes the undecided items, if your store reports them

`RevokeUnreviewed` previously had one path: it revoked the campaign's whole scope, and only while no item
had been decided — because revoking the scope of a partly reviewed campaign would also revoke the grants
reviewers had approved. A partly reviewed campaign therefore revoked nothing and stayed open.

It now takes a per-item path when one is available: it revokes **exactly the items nobody decided** and
leaves approved grants in place, so a partly reviewed campaign is handled correctly.

**Which path runs is decided by your store, not by configuration.** If your `IAccessReviewStore` populates
the campaign summary's per-item collection, you get the per-item path. If it reports only counts, the old
scope-wide fallback applies unchanged, a partly reviewed campaign still revokes nothing, and the sweep logs
a warning on every pass — that warning is the only signal, so read it as a prompt to report per-item
decisions. Either path also needs your grant store to offer grant querying; without it nothing is revoked
and the sweep logs that instead.

Are you affected? Only if you implement `IAccessReviewStore` yourself. Nothing you must change: the
count-only behaviour is identical to before. To get precise revocation, report per-item decisions. See
[Authorization](security/authorization.md#access-review-campaigns) for the full behaviour.

### Security: a message marked sensitive could be sent in plaintext by an exclusion or a context flag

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

### Loading an erased aggregate throws `ErasedStreamException`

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

### The DynamoDB outbox stopped sending once a batch of published messages was the oldest in a partition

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

### An erasure that relies on a single-process retention view now says so

Retention declarations are compared against a deployment-wide record so that one instance cannot destroy data
another instance declares retained. With no record registered the comparison is skipped, which is correct only
while a single process performs erasures. Nothing reported it when that stopped being true. Now, when a
retention is declared, no `IErasureRetentionDeclarationLedger` is registered, and the erasure store is not the
in-memory one, each erasure that proceeds logs a warning. The SQL Server and PostgreSQL erasure stores register
the record and are unaffected; this concerns an erasure store you implemented yourself, or an `ErasureService`
you construct by hand. Behaviour is otherwise unchanged: the erasure still proceeds.

### The DynamoDB outbox push subscription stopped after the stream's first shard rollover

`DynamoDbOutboxStreamsSubscription` read the stream's shards once and ended its feed when they had all
closed or their iterators expired. DynamoDB closes a shard and opens successors as a matter of course
(at least every few hours), so the consumer's `await foreach` completed normally, with no exception and
no log, and new outbox messages were no longer pushed. The subscription now re-reads the shard set on
every poll, reads successor shards from their start, replaces an expired iterator at the last record
read, and throws if the stream has been disabled.

Affected: every 10.x prerelease of `Excalibur.Outbox.DynamoDb`, stated inclusively. Messages were not
lost: they stayed in the table. If you rely on the push subscription alone, without the polling claim,
messages staged after the first rollover were not sent until something else read them.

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
[Migrating an event stream](./event-sourcing/event-store.md#migrating-an-event-stream).

### A security event query read the whole matching set to return a limited result

`ISecurityEventStore.QueryEventsAsync` on the audit-store bridge (`AddSqlSecurityEventStore`) read every page
of the audit store into memory and only then applied `MaxResults`. Asking for fifty events over a wide date
range materialised every matching event, and on a large store could end the process with an out-of-memory.
It now filters each page as it arrives and stops once it holds `MaxResults`. The events returned are the
same ones as before; only the reading stops earlier. A non-positive `MaxResults` returns nothing without
reading.

### A master-key backup records the wrapping-key version it was sealed under (breaking)

`MasterKeyBackup` did not record which version of the wrapping key encrypted it, and
`InMemoryMasterKeyBackupService` restored every backup as if that version were 1. A backup taken after the
wrapping key had rotated failed to restore with "Failed to decrypt backup". `MasterKeyBackup` now has a
required `WrappingKeyVersion`, plus `WrappingKeyGeneration` and `WrappedDataKey` for providers that report a
generation or wrap a data key, and restore uses them. Code that constructs a `MasterKeyBackup` must set
`WrappingKeyVersion`; a backup serialized before this change does not carry it and must be taken again.

The in-memory escrow service's receipt (`EscrowReceipt.MasterKeyVersion`) also reported 1 regardless of the
version used; it now reports the version the escrow was sealed under, as the SQL Server service already did.

### A manual CDC batch on Firestore is refused instead of appearing to work (breaking)

`FirestoreCdcProcessor.ProcessBatchAsync` now throws `NotSupportedException` naming `StartAsync`. The call it
replaces reported a positive count on every invocation, never advanced the stored position, so the same
changes were handed to your handler again each time, and within one call passed over documents whose update
order and id order disagreed, all without an error. Firestore has no change log; a sound manual batch needs
every page read at one instant and a full collection scan per call, and this provider does not ship one.
Use the continuous path (`StartAsync`), which follows the collection through a real-time listener and
confirms each change after its handler returns.

Affected: every 10.x prerelease of `Excalibur.Cdc.Firestore`, stated inclusively. If you drove Firestore CDC
with `ProcessBatchAsync`, your handler received repeats and may have missed changes; nothing was confirmed.

### A Firestore CDC checkpoint could be rewound to the beginning

`FirestoreCdcStateStore.SavePositionAsync` refused a backwards save only when both the stored and the incoming
position carried an update time. A position with none (the beginning of the collection) was written over a
real one. With two instances of one processor, one starting cold while the other had already confirmed a
position, the cold one could save the beginning and every document was delivered again. Nothing was lost;
handlers saw repeats. The beginning position is now refused once a real position is stored, and still
admitted when nothing is stored.

Affected: every 10.x prerelease of `Excalibur.Cdc.Firestore`, stated inclusively.

### A CDC checkpoint save reports whether it actually advanced (breaking)

The provider-typed `SavePositionAsync` on `ICosmosDbCdcStateStore`, `IDynamoDbCdcStateStore`,
`IFirestoreCdcStateStore` and `IMongoDbCdcStateStore` returned plain `Task`. Every one of these stores can
decline a checkpoint — the DynamoDB and MongoDB stores carry a monotonic guard that refuses a position the
stored one is already at or beyond, and all four can lose the write to a concurrent writer — so "it refused"
and "it wrote" were the same observation, and each processor recorded the position it offered either way.
On MongoDB that position is the resume token the change stream is reopened from, so a reconnect could
resume past changes no stored checkpoint covered.

All four now return `Task<CdcPositionSaveOutcome>`, the same vocabulary `ICdcStateStore.SavePositionAsync`
has always answered with: `Advanced`, `RefusedAsStale`, `Contended`, `Unknown`. Each processor's
`ConfirmPositionAsync` advances its in-memory position only on `Advanced`; anything else leaves it where it
was, logs a warning, and the changes are redelivered, which at-least-once already requires your handler to
tolerate.

**What you must do:** nothing, if you only `await` the call — `Task<T>` awaits as before. If you implement
one of these interfaces, change the return type and report an outcome: `Advanced` when your store wrote the
position offered, `RefusedAsStale` when it holds one at or beyond it, `Contended` when a concurrent writer
kept the write from applying. If you call it and act on the result, test for `Advanced` **by name** rather
than excluding the refusals — `Unknown` is the value a `default` produces, and excluding refusals would
treat it, and every outcome added later, as success.

Two refusals still arrive as exceptions from the provider-typed overload, deliberately:
`CdcLeadershipSupersededException` on Cosmos DB (a superseded instance must stop, not continue) and
`FirestoreStalePositionException` on Firestore (its message names both positions, which an enum cannot).
The `ICdcStateStore` overload reports those as `Contended` and `RefusedAsStale`, so code written against
the shared contract needs neither provider package to handle them.

Affected: every 10.x prerelease of `Excalibur.Cdc.CosmosDb`, `Excalibur.Cdc.DynamoDb`,
`Excalibur.Cdc.Firestore` and `Excalibur.Cdc.MongoDB`, stated inclusively.

### A key version number is an identity, not a count; Azure Key Vault keys name their operations (breaking)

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

### A SQL Server change-capture poll cancelled mid-query reported a database fault

Cancelling a poll while one of its queries was running on the server surfaced SqlClient's provider fault
("Operation cancelled by user") instead of an `OperationCanceledException`, so a graceful shutdown was
retried as a database failure and counted toward the circuit breaker. An earlier fix translated the row
fetch only; the position and existence queries that run before it on every poll were not covered. Every
query the SQL Server change-capture repository runs under the caller's token now reports its own
cancellation as a cancellation.

### A Cosmos DB change-feed checkpoint is advanced by compare-and-set (breaking)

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

### A security event query returned other audit records as security events

The security event store registered by `AddSqlSecurityEventStore` reads from the shared audit store. A query
with no event type asked that store for every record in range, and a record written by any other audit
writer came back as a fabricated security event: low severity, `AuthenticationSuccess`, an empty identifier.
The query now returns only records the security event store wrote.

### Firestore change capture over a collection group could permanently skip a document

With `UseCollectionGroup`, two documents that share an id under different parents and were written in one
commit tied in the checkpoint order, and once the first was confirmed the second was never delivered. The
order now uses the full document path for a collection group, and a collection-group change reports that
path in `DocumentId`. A plain collection is unchanged. A collection-group position stored by an earlier
prerelease is not migrated: delete that processor's stored position so it starts again.

### Three projection-store registrations hid a trimming requirement from Native AOT consumers

`AddCosmosDbProjectionStore<TProjection>`, `CosmosDbProjectionRegistrar.Add<TProjection>`,
`AddDynamoDbProjectionStore<TProjection>` and `UseElasticSearchTenantProjectionStore<TProjection>` register a
store that needs the projection type's public properties (and constructors or interfaces) preserved, but
did not declare that on their own type parameter and silenced the warning internally. A trimmed or Native
AOT publish was therefore clean while the store could find the members it reads removed. The type parameter
now carries the requirement. Calling these with a concrete type needs no change; a generic wrapper of your
own that forwards its type parameter will now get the trim analyzer warning it should always have had, and
should carry the same `[DynamicallyAccessedMembers]` annotation.

### A relational projection table without its position column now stops the host at start-up

Every statement the SQL Server, PostgreSQL, SQLite and Oracle projection stores run binds the position
column (`LastAppliedPosition`, or `last_applied_position` on PostgreSQL). Against a table created before
that column existed, every projection read and write failed with the database's own error — `Invalid
column name 'LastAppliedPosition'` on SQL Server, `42703` on PostgreSQL — which names the column and not
what to do about it.

The host now checks each registered projection table once when it starts:

| The table | The host |
|---|---|
| has the column | starts |
| exists without the column | throws `InvalidOperationException` and does not start |
| could not be checked — it does not exist, or the catalog query failed | starts, and logs one error naming the table, the cause and the script |

The exception names the table, the column, its declaration, and where to take the declaration from: the
provider's schema type (`SqlServerProjectionSchema`, `PostgresProjectionSchema`, `SqliteProjectionSchema`,
`OracleProjectionSchema`) and, for SQL Server and PostgreSQL, the packaged
`scripts/005_CreateProjectionSchema.sql`. Add the column exactly as the script declares it and backfill
each row with the position you can justify, or rebuild those projections, then restart.

Only a definite answer stops the host. A table that does not exist does not, because the stores never
create their own table and yours may be created by a later start-up step. Neither does a check that could
not be made — the database was unreachable when the host started, or the login may not read the catalog —
because that says nothing about the schema; the error names the exception's type and message. The check runs when a host starts; an application that
builds a service provider without starting a host is not checked.

### Azure Key Vault listed every key version on each encrypt

Every encrypted value wraps a data key, and the Azure Key Vault provider resolved the wrapping version by
listing all of the key's versions each time: one extra network listing per value, growing with the number
of rotations. A resolved version is now remembered for `MetadataCacheDuration`. A number that resolves to
nothing, or to more than one version, is never remembered.

### The Cosmos DB event-store change feed could skip events after a stop mid-page

`CosmosDbEventStoreChangeFeedSubscription` checkpointed a feed page's continuation token after handing over
only part of that page. A process that stopped before the rest was read resumed after the whole page, and
the events not yet handed over were never delivered, with nothing reporting it. The checkpoint now advances
only once the last event of a page has been handed over. Delivery is at-least-once with a duplicate window
of one page.

### AWS KMS answered a request for key version 1 with a later version

`AwsKmsProvider.GetKeyVersionAsync(keyId, 1)` fell back to the key's current version whenever version 1 had
no alias of its own, which is the case for a key provisioned before per-version aliases existed. After that
key had been rotated, the caller received well-formed metadata for version 2 or later. The fallback now
answers only when the current key is itself version 1; otherwise the lookup returns `null`.

### Metadata and header dictionaries are written without reflection on trimmed and Native AOT hosts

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

See [Native AOT](./advanced/native-aot.md) for the generated-metadata rules.

### `WithMetadataSerialization` is found without an extra `using` (breaking for code naming its class)

`OutboxMetadataSerializationBuilderExtensions` moved from `Excalibur.Outbox` to
`Microsoft.Extensions.DependencyInjection`, where every other outbox and event-sourcing builder extension
already lives. `outbox.WithMetadataSerialization(...)` now resolves wherever the builder is in scope. Code
that calls the extension method is unaffected; code that names the static class must change its namespace.

### Work a handler started and did not await could dispatch under another message's tenant

On a host that registered `IMessageContextAccessor`, work a handler started and did not await could, in one
ordering, dispatch as a child of a different message and carry that message's tenant, user and correlation,
with no error. The ordering: the leftover work dispatches a message while its handler is still running; that
dispatch is still in progress when the handler returns and the pooled context is handed to the next
message; the dispatch then finishes, and the next context-free dispatch from the same work is a child of the
next message. The dispatcher now puts back exactly the ambient value the work held before each dispatch, so
once the handler's message has finished, a context-free dispatch from leftover work starts a new root with
no tenant. Awaited work is unaffected.

Two limits remain and are yours to respect. A read of the ambient context already in progress when the
context is recycled can observe the next message's values. A reference to the context object itself (the
handler's `IMessageContext` parameter, or one read from the accessor and kept) is the pooled instance: once
it has been handed to another message it reads and writes that message's context and nothing detects it.
Work that outlives its handler takes a child created with `context.CreateChildContext()` **before the
handler returns**, or copies the values it needs.

### A context's own service provider is no longer bypassed on what it says about itself

Handler activation sent a dispatch to the host's root provider whenever the context's provider implemented
`IServiceProviderIsService` and answered `false` for `IServiceProvider`. A container that answers that way
while holding the handler had the handler activated from the root instead, with no error. Only the
framework's own placeholder (the provider a `MessageContext` built without one carries) is now sent to the
root; every other provider is attempted first and the root is the fallback, as before.

**What changes for you.** A hand-written provider on the context that implements `IServiceProviderIsService`,
answers `false`, and holds no handlers was previously skipped at no cost. It is now attempted and the root
is the fallback, which costs a thrown and caught exception on every dispatch. If your provider holds no
handlers, leave it off the context. See
[Supplying Your Own Service Provider on a Context](./core-concepts/dependency-injection.md#supplying-your-own-service-provider-on-a-context).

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

### A legal-hold check takes the instant that lapse is judged against

**BREAKING.** `ILegalHoldService.CheckHoldsByHashAsync` and `ILegalHoldService.CheckHoldsAsync` take a
required `DateTimeOffset lapseEvaluatedAt` immediately before the cancellation token.

```csharp
// Before
var holds = await legalHolds.CheckHoldsAsync(subjectId, idType, tenantId, cancellationToken);

// After: one instant per logical operation, from your TimeProvider
var lapseEvaluatedAt = timeProvider.GetUtcNow();
var holds = await legalHolds.CheckHoldsAsync(subjectId, idType, tenantId, lapseEvaluatedAt, cancellationToken);
```

**What the instant pins, and what it does not.** It decides only whether a hold that was observed had already
lapsed: a hold whose `ExpiresAt` is at or before the instant is not reported. It does not select which holds
are read. The store is queried fresh on every call, so a hold created after the instant is still reported.

**What to pass.** A single check passes the current time, which reproduces the previous behaviour. An
operation that checks more than once passes the instant it took before its first check to every later check,
so a hold cannot be in force for one step and lapsed for the next only because the clock moved.

**If you implement `ILegalHoldService`.** Add the parameter and judge expiry against it instead of your own
clock. Do not use it to exclude holds created after it: that hides a newly placed hold from a caller that
re-checks before deleting data.

**What changes during an erasure.** An erasure takes one instant before its first hold check and passes it to
every check in that execution, including the check before each key it destroys. Previously each check read
the clock again. A hold placed while an erasure is running still stops it at the next key. One case behaves
differently: a hold that is placed during an erasure and whose expiry passes before the next key is destroyed
now stops the erasure, where before it did not. The request is left unfinished and the next execution, which
takes a new instant, completes it.

### Contract versioning on Native AOT: declare how a version property is read

`UseContractVersioning()` reads an event's version from the version header, from `IVersionedMessage`, from
`[ContractVersion]`, or, failing those, from a public property named `Version` or `ContractVersion` that it
finds by reflection. In a Native AOT or trimmed publish that last lookup generally finds nothing, because the
property metadata of a message type is not kept. The event was then treated as unversioned and, unless
`RequireExplicitVersions` was set, reached its handler even when its version was one your
`IContractVersionService` refuses. A host with reflection refused the same event.

You can now declare the reader, which needs no reflection and behaves the same on every host:

```csharp
services.Configure<ContractVersionCheckOptions>(options =>
{
    options.SupportedVersions = ["1.0", "1.1"];
    options.ReadVersionFrom<OrderPlaced>(message => message.Version);
});
```

The reader is consulted after the header, the interface and the attribute, and before the property lookup,
which is unchanged. On a host without dynamic code the middleware also logs one warning per process (event id
31304) the first time an event yields no version and no such property is visible.

**What to do.** If you publish trimmed or as Native AOT and rely on the property convention, declare a reader
for each such message type, or move it to `IVersionedMessage` or `[ContractVersion]`. See
[Contract Versioning Middleware](./middleware/built-in.md#contract-versioning-middleware).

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

### Fixed — `UseContractVersioning()` works with no other registration

`dispatch.UseContractVersioning()` on its own failed when the pipeline was built: nothing registered the
version service the middleware needs. The only registration was inside `AddDefaultDispatchPipelines`,
which is marked as unsafe for trimming and Native AOT. The call now registers the middleware and the
built-in version service itself. Both are replaceable: register your own `IContractVersionService` to
apply a richer compatibility rule. The built-in one allows every version until `SupportedVersions` is set,
then allows exactly the listed versions.

### Fixed — contract versioning honours `BypassVersionCheckForTypes`, and a logger that returns no scope no longer fails every event

`ContractVersionCheckOptions.BypassVersionCheckForTypes` was read by nothing, so a type listed there was
checked like any other. It is now honoured: an entry matches a message whose runtime type has that simple
name or that full name, compared ordinally, and such a message is passed on without a version check. A
derived type is not matched by its base type's name.

Separately, the middleware threw on every event when the logging provider returned no scope from
`BeginScope`, which the logging contract allows. It now carries on without one.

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

### Elasticsearch security alert generation from stored threats did not work on any host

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
the monitor's options rather than resolved by the client: see "Elasticsearch: security alerts are processed, the monitor owns its indices, and other fixes in `Excalibur.Data.ElasticSearch`".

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

### Erasure: a hold that arrives mid-run, a lost claim, a re-provisioned key and a skipped key are now each stopped or named

Four ways an erasure could end wrongly without saying so are fixed. Three of them need no unusual
configuration.

| before | now |
|---|---|
| A legal hold committed after the last per-key hold read was read by nothing, and the erasure completed with a certificate. A single-key subject is always the last key. | The hold is read again after the last key, before any outcome is recorded, and before a waiting request is completed. The run ends `PartiallyCompleted`, naming the hold and the key handles already destroyed. |
| An executor paused past its claim resumed and destroyed keys although another instance had taken the request. | It is refused before its next key and returns `ErasureExecutionOutcome.Superseded`. |
| A key handle re-provisioned after its destruction was scheduled left the request `AwaitingKeyDestruction` forever. | The request completes if the key provider can answer for the staged generation, and otherwise ends `PartiallyCompleted` naming the handle. |
| A key already deleted-but-recoverable when the erasure reached it left no record, and the request could complete anyway. | Every enumerated handle ends with a recorded outcome, and the request completes only when each is `Destroyed` or `Absent`. |

**What a legal hold still cannot do.** It cannot recall a destruction already sent to the key provider.
The change stops the framework *certifying* a clean erasure over a hold it could have read; the handles
already destroyed are named on the request.

**Ordering a hold against a key, and when it applies.** When the legal-hold store and the erasure store
are the same SQL Server or PostgreSQL database, and both connection strings name it, a hold that commits
before a key's destruction decision always blocks that key. When they are different databases, or either is in-memory or your own
implementation, that ordering does not exist: a hold committed in the moment between a key's hold read and
its decision does not block that key, and the run still ends without a clean certificate.

**One provider call can follow a lost claim.** If the claim is lost after a key was staged and before it
was destroyed, that one destruction still happens. The `Superseded` result names the key, and the run that
destroyed it records it as destroyed.

**What you need to do**

- **Apply the new script** before starting this version: `011_AddErasureHandleOutcomes.sql` for SQL Server,
  `010_AddErasureHandleOutcomes.sql` for PostgreSQL. The erasure store refuses to start without the column.
  A request that was already `AwaitingKeyDestruction` when you upgrade carries no per-handle outcomes and
  is not completed by the background pass; its status message says so.
- **Handle `ErasureExecutionOutcome.Superseded`** if you call `ErasureService.ExecuteAsync` yourself. It is
  not a failure and not a refusal: another instance holds the request and finishes it. Do not retry it.
- **Read `ErasureStatus.HandleOutcomes`** on a `PartiallyCompleted` request to see which handles are
  `Destroyed`, `Absent` or `CannotBeConfirmed`, and why.
- **If you wrote your own key provider** and it can say whether one generation of a key is irrecoverable,
  implement `IKeyGenerationDestructionStatusProvider`. Without it a re-provisioned handle ends
  `CannotBeConfirmed`. The shipped Vault, Azure Key Vault, AWS KMS and multi-region providers do not
  implement it yet; the in-memory provider does.
- **If you wrote your own `IErasureStore`**, three members changed and one is new:

```csharp
// Both now take the claim and answer ClaimLost when the request no longer carries it. The stage writes
// only for the holder. The record is also written when this request staged that pair; see the entry above.
Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
    Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken);

Task<ErasureJournalWriteOutcome> RecordKeyDestroyedAsync(
    Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken);

// New. The latest outcome recorded for a handle is the one ErasureStatus.HandleOutcomes reports.
Task<ErasureJournalWriteOutcome> RecordHandleOutcomeAsync(
    Guid requestId, ErasureHandleOutcome outcome, string claimIdentity, CancellationToken cancellationToken);

// Same signature, wider answer: the intents staged at the handle by ANY request of the same data subject
// in the same tenant, and none from another subject.
Task<IReadOnlyList<string>> GetStagedKeyGenerationsAsync(
    Guid requestId, string keyHandle, CancellationToken cancellationToken);
```

  The erasure store conformance kit has four new arms for these; wrap them as you wrap the others.

### Endpoint helpers you can call from a Native AOT application, and a cold store that now says it cannot run there

**Mapping Dispatch endpoints without reflection.** In `Excalibur.Dispatch.Hosting.AspNetCore`, two families
of helpers no longer need reflection and carry no trimming or AOT requirement:

- `DispatchPostBodyAction` reads its JSON body through the metadata you register with
  `ConfigureHttpJsonOptions`.
- Eight new overloads of `DispatchPostAction`, `DispatchGetAction`, `DispatchPutAction`,
  `DispatchDeleteAction` and `DispatchPostEvent` take a binder in which you build the message from the
  `HttpContext`.

```csharp
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

app.DispatchPostBodyAction<CreateOrderRequest, CreateOrder, OrderCreated>(
    "/orders", (request, _) => new CreateOrder(request.Sku, request.Quantity));
app.DispatchGetAction<GetOrder, OrderView>(
    "/orders/{id}", (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
```

What changes for you:

- **A request or response type with no JSON metadata stops the application at start-up**, naming the type
  and the route, instead of failing the first request that carries it. On a host with reflection-based
  serialization every type has metadata, so nothing changes there.
- On a trimmed or Native AOT host, `DispatchPostBodyAction` answers 400 for a missing, malformed or `null`
  body and 415 for a non-JSON content type, and does not produce OpenAPI metadata inferred from a handler
  signature.
- The helpers that bind a request type from route, query and header values still use reflection and still
  say so at build time. Use the binder overload of the same name instead.

A Native AOT web application that maps one endpoint of each kind, serves them and calls them over HTTP
verifies this, and its publish reports no trim or AOT diagnostic about the framework. See
[Minimal API Hosting Bridge](deployment/minimal-api-bridge.md#native-aot-and-trimming).

**`Excalibur.EventSourcing.Gcs` is not supported under Native AOT.** Run as a native executable, the Google
Cloud Storage client library sent requests with their parameters missing and reported the first one as
absent. The package now declares that: `UseGcsColdEventStore` warns at build time in a project with trim or
AOT analysis on, and throws `PlatformNotSupportedException` during registration on a host without dynamic
code. Use the AWS S3 or Azure Blob cold store in an application you publish as Native AOT.

**Options bound from configuration without reflection in 55 more packages.** Where a registration builder
binds its options from a configuration section, 55 packages now do it with generated code instead of the
reflection-based binder, and no longer suppress the trim and AOT analyzers at those calls. Ten packages
still bind by reflection because the generator cannot bind a member of their options type; the changelog
lists them.

Generated binding code does not assign `init`-only properties when it binds an existing options instance, and says
nothing when it skips one. Three members the reflection binder used to set were `init`-only and are now settable, so
a value you configure for them still applies: `OpenSearchConfigurationOptions.Url` and
`OpenSearchConfigurationOptions.Urls` in `Excalibur.Data.OpenSearch`, and `EncryptionOptions.ExcludedMessageTypes` in
`Excalibur.Security`. Setting them in an object initializer works as before. If you bind your own options type with
generated code, give every configured member a public setter.

**Handler promotion in a trimmed application.** `AutoPromoteStatelessHandlersToSingleton` is sound in an
application published trimmed but not ahead-of-time compiled: a published trimmed application kept one
instance per dispatch for every handler holding state and shared a stateless one. Under Native AOT nothing
is promoted, as before.

Not changed, and worth knowing: `Excalibur.Data.Firestore` and `Excalibur.Caching` declare themselves not
AOT compatible and a publish still reports reflection inside them; the GCS provider has not been run in a
trimmed application that is not ahead-of-time compiled.

### Elasticsearch: security alerts are processed, the monitor owns its indices, and other fixes in `Excalibur.Data.ElasticSearch`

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

### Erasure: a destroyed key is recorded even when the claim was lost, and hold ordering needs a named database

A follow-up to the erasure entry above.

| before | now |
|---|---|
| An executor that lost its claim right after the key provider reported a key destroyed could not record it. With a key provider that cannot report destruction status afterwards, the request could never complete. | The record is written whenever the request itself staged that key generation. The superseded executor is still told `ClaimLost` and stops. |
| Two stores whose connection strings name no database were treated as one database for hold ordering. | A store orders holds only when its connection string names its database. |
| Nothing said whether hold ordering was in force. | One Warning at start-up names the reason when it is not. |
| Updating a legal hold (reactivating or extending it) was not ordered against a key decision in flight. | An update waits exactly as a placement does. |
| A scheduled destruction cancelled at the key provider left the request `AwaitingKeyDestruction` forever. | The handle is recorded `DestructionCancelled` and the request ends `PartiallyCompleted`. |

**What you need to do**

- **Name the database in both connection strings** (`Database=` for PostgreSQL, `Initial Catalog=` for SQL
  Server) and spell the server the same way in both. `.`, `localhost` and `(local)` are compared as
  written. Check the start-up log for the Warning that begins "A legal hold coming into force is NOT
  ordered".
- **A `DestructionCancelled` handle is not destroyed again by the framework.** Somebody cancelled the
  deletion at the key provider. File a new erasure request for the data subject to destroy the key.
- **A legal-hold write may log a Warning that it waited.** It means a key destruction decision, or another
  hold write, was open in that database when the hold was written. Read the erasure request's
  `HandleOutcomes` to see which keys were already acted on.
- **If you wrote your own `IErasureStore`**, the three journal writes return `ErasureJournalWriteOutcome`
  and throw `KeyNotFoundException` for a missing request:

```csharp
// Written only for the holder of the claim; ClaimLost otherwise, and nothing staged.
Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
    Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken);

// Write the record when the claim matches OR this request's own staged intent for (keyHandle, keyGeneration)
// exists. Return Applied only when the claim matches; ClaimLost otherwise, even when the record was written.
// Remove the staged intent only after the record exists.
Task<ErasureJournalWriteOutcome> RecordKeyDestroyedAsync(
    Guid requestId, string keyHandle, string keyGeneration, string claimIdentity, CancellationToken cancellationToken);

// Written only for the holder of the claim.
Task<ErasureJournalWriteOutcome> RecordHandleOutcomeAsync(
    Guid requestId, ErasureHandleOutcome outcome, string claimIdentity, CancellationToken cancellationToken);
```

  Wrap the four new conformance arms, and rename
  `RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldBeRefusedAndKeepTheIntent` to
  `RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost`.
  See [conformance kit arms](migration/conformance-kit-arms-added.md).
- **`IErasureHoldOrdering`, `IHoldOrderedKeyDestructionStore` and `HoldOrderedStageOutcome` are no longer
  public.** A store outside the framework could not take the lock they describe.

### Elasticsearch outbox and inbox: the store creates its index and refuses any other mapping; a failed read is an error; a processed inbox entry stays processed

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

### An event-sourced repository beside an outbox that cannot stage its integration events is refused at start-up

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

### Erasure reaches every registered snapshot store, and requested event store encryption is applied in either registration order

The event sourcing core reads and writes the keyed `default` event store and snapshot store. Three
registration paths left that store out, each without an error.

**Cosmos DB, DynamoDB, Firestore and MongoDB snapshot stores.** `AddCosmosDbSnapshotStore`,
`AddDynamoDbSnapshotStore`, `AddFirestoreSnapshotStore` and `AddMongoDbSnapshotStore` registered the plain
`ISnapshotStore` contract only. A snapshot trigger such as `UseIntervalSnapshots` wrote no snapshots, and
an erasure deleted none. They now also register the keyed `default` store. You do not need to change your
registration.

**A snapshot store of your own.** Registering it as plain `ISnapshotStore` is now enough: the built-in
snapshot manager writes to it and erasure deletes from it. If you write snapshots through your own
`ISnapshotManager` and register no `ISnapshotStore`, erasure now fails each mapped aggregate by name
instead of completing. Register the store your manager writes to. A store of your own should take its
tenant term from the injected `ITenantContext`, as the shipped stores do, and not from
`TenantContextHolder.Current`: with no tenancy configured the two differ between a save and an erasure.

**Decorators registered after a store that was itself registered before event sourcing.** In the order
store, then `AddExcaliburEventSourcing(...)`, then the decorator:

- `AddEventSourcingCryptoShredding` did not encrypt the event store. Personal fields were stored in
  plaintext and the start-up check passed.
- `AddEventStoreThroughputMetrics` recorded nothing.
- `AddSnapshotCompression` and `AddSnapshotEncryption` had no effect.

Registering the store inside the builder (`es.UseSqlServer(...)` and its siblings) was not affected. All
four now apply in either order, and asking for encryption before any event store is registered is refused
at start-up.

:::warning What upgrading does not fix
- **Snapshots of subjects you erased before this version** are still in the store if you used one of the
  four document stores, or your own plainly registered store, and wrote snapshots through your own
  snapshot manager. Snapshot payloads are not encrypted per data subject. For each aggregate of each
  erased subject, call `ISnapshotStore.DeleteSnapshotsAsync` under that subject's tenant, or delete the
  row directly. Every row has an `aggregateId` field. Keys: MongoDB `_id` =
  `t:<tenant>:<aggregateId>:<aggregateType>`; DynamoDB `PK` = `SNAPSHOT#t:<tenant>:<aggregateId>`, `SK` =
  aggregate type; Cosmos DB `id` = Base64 of `t:<tenant>:<aggregateId>`; Firestore document id =
  `t_<tenant>_<aggregateType>_<aggregateId>`, with an underscore inside a segment written `%5F`. Without
  tenancy the tenant is `__default__`.
- **Events appended while encryption was not applied** keep their personal fields in plaintext. Destroying
  a subject's key does not erase them; event-store erasure (`UseEventStoreErasure`) does.
:::

### Saga steps and compensation can be declared by attribute

`Excalibur.Saga` gains `[SagaCompensation]` and `SagaBase<TSagaState>.RunStepsAsync`. Mark the forward
steps of a `partial` saga with `[SagaStep]`, mark the method that undoes each one with
`[SagaCompensation("StepName")]`, and call `RunStepsAsync` from the handler:

```csharp
public sealed partial class ShipmentBookingSaga(
    ShipmentBookingState initialState, IDispatcher dispatcher, ILogger<ShipmentBookingSaga> logger)
    : SagaBase<ShipmentBookingState>(initialState, dispatcher, logger)
{
    public override bool HandlesEvent(object eventMessage) => eventMessage is BookShipment;

    public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
    {
        var outcome = await RunStepsAsync(cancellationToken).ConfigureAwait(false);
        State.Outcome = outcome.ToString();
        MarkCompleted();
        return SagaEventOutcome.Handled;
    }

    [SagaStep(Order = 1)]
    private Task ReserveStockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [SagaCompensation("ReserveStock")]
    private Task ReleaseStockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [SagaStep(Order = 2)]
    private Task BookCarrierAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
```

When a step throws, that step **and** the steps that completed before it are compensated in reverse order
and the call returns `SagaStepsOutcome.Compensated`. The thrown step is included because its exception
says the step's code failed; it does not say the step committed nothing outside the saga, and nothing in
the framework can establish that it did not — an abandoned local socket after the server committed looks
exactly like a step that did nothing. A step whose failure is observed before anything outside the saga
is committed may declare `FailureEffect = SagaStepFailureEffect.None` and is then retried instead, when
nothing else is owed. The attributes are read by the source generator only, so this works
trimmed and under Native AOT. The saga state is saved before each step, so a step that ran in a process
that then stopped is compensated after the restart; a compensation must be idempotent and must tolerate
a step whose work never happened. Declared steps are refused under the atomic SQL profile. See
[Declaring steps and compensation by attribute](./sagas/index.md#declaring-steps-and-compensation-by-attribute)
for what is stored, what a restart repeats, and the compile-time diagnostics.

Six things change for existing code, and two of them will stop your build or throw at run time.

- **`SagaStepDeclarations.Add` takes a fifth argument** and the four-argument form is gone, so a saga that
  overrides `DeclareSteps` by hand **no longer compiles**. Pass `SagaStepFailureEffect.Unknown` to keep
  today's safe behaviour; pass `SagaStepFailureEffect.None` for a step whose failure is observed before
  anything outside the saga is committed. Sagas that declare steps with `[SagaStep]` need no change — the
  generator supplies it, and the attribute's new `FailureEffect` property is how you set it there.
- **`MarkCompleted()` and `MarkCompletedAsync()` now throw `InvalidOperationException`** instead of always
  succeeding. They refuse while a compensation pass is running, while a pass that began has not
  discharged every obligation, and while the saga has stopped at a step it could neither resume nor undo.
  A completed saga is never loaded again, so completing one in any of those states retires an outstanding
  obligation in silence. **Ask `CanMarkCompleted` rather than catching the exception**, which cannot be
  told apart from any other invalid operation. A handler that calls `MarkCompleted()` unconditionally
  after `RunStepsAsync` — the shape the sample previously showed — is the case that now throws.
- **`SagaStepsOutcome` has a third member, `Unresumable`.** A run that stopped with a step in flight
  leaves that step recorded as started; if it declares no compensating action and nothing else is owed,
  there is nothing to undo and nothing safe to re-run, so the saga stops there. It previously reported
  `Compensated` and froze, which was indistinguishable from a clean compensation. **A `switch` written
  before this member existed falls through to its default**, so the saga coordinator also declines every
  delivery to such a saga rather than relying on your handler noticing: the event stays deliverable and
  reaches your dead-letter path. An operator records what the stopped step actually did with
  `RecordStepEffectEstablished(stepName, establishedBy)`, which is written to the saga state, and the saga
  can then be completed. That grants completion, not resumption.
- A project that used `[SagaStep]` did not compile, because the generated registration code was invalid;
  it compiles now.
- A saga that calls `CompensateAsync` now has its state saved before the first compensation runs, which is
  one more save for that delivery, and a failed compensating action is reported to an overridable
  `OnCompensationFailedAsync(stepName, error, cancellationToken)` before the aggregate is thrown.
- A saga state class that declares its own `CompensationStarted`, `DeclaredStepsCompleted`,
  `DeclaredStepStarted`, `UnresumableStep`, `UnresumableStepEffectEstablishedBy` or
  `UnresumableStepEffectEstablishedAt` member now hides a base member and needs renaming.

Two new instruments: `dispatch.saga.unresumable_total` counts sagas that stop this way, once each, and
the `dispatch.saga.stopped` gauge reports how many this process has seen stop and not seen released. The
counter tells you it happened; the gauge is the one that is still true tomorrow.

### `AddElasticSearchProjectionManagement` works without a separate index-management registration

**What changed:** `AddElasticSearchProjectionManagement(configuration)` now registers the index alias manager
that two of its own services depend on. Before, only `AddElasticsearchIndexManagement` registered it.

**Are you affected?** Only if you call `AddElasticSearchProjectionManagement` and not
`AddElasticsearchIndexManagement`. In that case `IProjectionRebuildManager` and `ISchemaEvolutionHandler`
could not be constructed: a host in the Development environment was refused at start-up with
`Unable to resolve service for type 'IIndexAliasManager'`, and any other host threw a missing-service error naming `IIndexAliasManager` the
first time it resolved either service.

**What to do:** nothing. An `IIndexAliasManager` you registered yourself is kept.

### Options that nothing read now take effect or are removed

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
- <a id="elasticsearch-metrics-honour-metricsoptions"></a>`MetricsOptions.Enabled`, `IncludeDuration`,
  `IncludeSuccessFailureRates`, `IncludeCircuitBreakerState`, `IncludeRetryAttempts` and
  `IncludeDocumentCounts` under `ElasticSearch:Monitoring:Metrics`: each flag now decides whether the
  instrument it names is created at all, so one left off costs nothing at startup and nothing per
  operation. With `Enabled` false the package creates no meter and no instrument; it previously emitted
  every Elasticsearch metric whatever these were set to, so a consumer could not turn Elasticsearch
  metrics off or narrow them. **Behaviour change at the defaults:** `IncludeDocumentCounts` defaults to
  false and `elasticsearch_documents_processed` was recorded anyway, so that instrument is no longer
  published unless you set the flag. The duration bucket array moved from a loose `double[]` constructor
  parameter on `ElasticsearchMetrics` to `MetricsOptions.DurationHistogramBuckets`.
- `SchemaEvolutionOptions.AutoBackup` under `ElasticSearch:ProjectionManagement:SchemaEvolution`: a
  migration plan now leads with a critical step that reindexes the source index into
  `{sourceIndex}-backup-{planId}`, and a backup Elasticsearch does not accept stops the migration.
  **Behaviour change at the defaults:** this option defaults to true and took no backup at all, so a
  migration now costs a full reindex of the source index in storage and time and leaves the backup index
  in place for you to delete. Set it to false to decline the copy. A migration plan step whose
  `OperationType` is `Backup`, `Transform`, `Validate` or `DeleteIndex` previously reported success
  without doing anything; `Backup` now performs the copy and the other three throw
  `NotSupportedException` naming the step.
- `SchemaEvolutionOptions.Enabled` under `ElasticSearch:ProjectionManagement:SchemaEvolution`: set false,
  neither schema-tracking index is created and a completed migration's result is not recorded. Comparing,
  planning, dry-running and executing a migration are unaffected — tracking is the two history indices,
  not the ability to migrate. `RegisterSchemaVersionAsync` and `GetSchemaHistoryAsync` now throw
  `InvalidOperationException` naming the option instead of answering empty, because an empty history
  cannot be told apart from one in which nothing was ever registered. The option previously did nothing,
  so schema evolution could not be turned off.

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
- The whole ElasticSearch index-management configuration tree: `IndexManagementOptions`,
  `DefaultTemplateOptions`, `LifecycleManagementOptions`, `OptimizationOptions`, `EnvironmentOptions` and
  the `ElasticSearch:IndexManagement` section they bound. **`AddElasticsearchIndexManagement` now takes no
  `IConfiguration`** — call `AddElasticsearchIndexManagement()`. Every member of that tree was validated
  at startup and then read by nothing but its own validator: a consumer who set `DefaultShards` got a
  startup check that the value was a legal shard count and an index created with the cluster default.
  Nothing replaces the tree, because nothing needs to: each of the four managers is configured per call
  through the parameter it already accepts — `IndexTemplateConfiguration`, `IndexLifecyclePolicy`,
  `RolloverConditions` and `IndexOptimizationOptions`. If you were setting that section, move the values
  to the call that uses them. Note that `IndexTemplateConfiguration` carries index settings as
  `SettingsJson`, so a shard or replica count goes there.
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

### Personal data that cannot be encrypted is refused instead of stored in the clear

With `AddEventSourcingCryptoShredding()` registered, these were stored in plaintext with no error:

- an event whose type carries `[PersonalData]` and has no `[DataSubjectId]` member;
- a `[PersonalData]` member that is not a writable `string` or `byte[]`;
- every snapshot.

An event type like that is now refused at start-up when it is registered, and at the write, naming the type
and the member. To keep storing one type that way on purpose:

```csharp
services.StorePersonalDataUnencrypted<CustomerNoteAdded>();
```

**Our own encryption documentation previously showed the first of those shapes.** The `[PersonalData]`
example on the field-level encryption page declared no `[DataSubjectId]` member, so a record copied from
it is one of the types now refused. If you built on that example, add `[DataSubjectId]` to the member that
identifies the data subject — that is the fix, and it is also what makes the field encrypt, which the old
example did not. The page now shows the annotation and states the scope limits.

Snapshots are now encrypted whole under the configured key. That key is not a data subject's: an erasure
removes a subject's state from the snapshot store by deleting the snapshot. Register the snapshot store
before `AddEventSourcingCryptoShredding()`; the other order refuses the host at start-up.

Nothing re-encrypts what was already stored. Events and snapshots written before this change stay in the
clear.

`[PersonalData]` still encrypts nothing in a projection (use `[EncryptedField]` and
`AddProjectionEncryption<T>()`), in saga state, dead-letter stores, scheduled messages, cached results,
claim-check payloads, materialized views, message headers, or messages sent to a broker, and nothing
refuses those.

### A write for a data subject is refused while an erasure of that subject destroys its keys

An erasure now **seals** its data subject while it enumerates and destroys the subject's keys. While the
subject is sealed, `IFieldEncryptor.EncryptAsync` throws `SubjectSealedForErasureException` for that subject.
Nothing is encrypted. Catch it and retry; see
[When a write is refused because its data subject is being erased](compliance/gdpr-erasure.md#when-a-write-is-refused-because-its-data-subject-is-being-erased).

- **Why:** a key provisioned between an erasure's last look and its completion was live under a certificate
  that said otherwise, and an erasure of a subject under continuous writes never reached `Completed`. Both
  are closed: the final pass destroys what was written while the erasure ran, then completes.
- **What you will see:** two short refusals per erasure for that one subject, never while erasure
  contributors run. A subject whose erasure stopped mid-way stays refused until the request is executed
  again; the exception's `ErasureRequestId` names it.
- **What you must do:** apply `012_AddErasureSubjectSeal.sql` (SQL Server) or `011_AddErasureSubjectSeal.sql`
  (PostgreSQL) before starting; add a retry where you encrypt personal fields; and if you implement
  `IKeyMintLedger`, return the epoch from `RecordMintIntentAsync` (`0` if you keep no seal) and a `bool`
  from `MarkMintedAsync` (`true` if you keep no seal).
- **Applies to** the SQL Server, PostgreSQL and in-memory erasure stores, registered as shipped: the
  erasure store is also the key-mint ledger. A custom store that does not present `IErasureSubjectSealStore`
  never seals and behaves as before, and so does a host whose key-mint ledger is a different object from
  its erasure store or whose erasure store is wrapped by a decorator that hides the seal. Start-up logs a
  warning naming the store in those last two cases.

### Audit integrity verification could report tampering on a log that was only being written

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

See [If a verification reported tampering you cannot explain](./compliance/audit-logging.md#if-a-verification-reported-tampering-you-cannot-explain).

### Registrations that built a host which could not start now start, or say what is missing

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

### Compliance options that nothing read now take effect or are removed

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

### The Cosmos DB, DynamoDB and Firestore outbox is at-most-once on its push subscription

**Earlier builds could store an outbox message on these three providers and never publish it, with no
error. That is still true in this build; what changed is that it is stated, and three subscription defects
are fixed.** The polling outbox stores (SQL Server, PostgreSQL, Oracle, MongoDB, Redis, Elasticsearch,
Marten, in-memory) are not affected.

These packages give you a store and a subscription. Your loop sends and marks published. The framework has
no background worker for them and no sweep.

- **What is lost:** a message stored while no subscription was running, when a Cosmos DB or DynamoDB
  subscription is later started on the default options (the package READMEs recommended
  `ChangeFeedStartPosition.Now`); and on all three, a message whose send failed and whose failure was not
  recorded with `IncrementRetryCountAsync`.
- **What is duplicated:** two subscriptions on one outbox each deliver every message.
- **What changed:** recording a failed send now puts the message back on the feed on DynamoDB and
  Firestore as it already did on Cosmos DB, immediately and with no backoff; such a redelivery carries
  `ChangeFeedEventType.Updated`. A Firestore subscription no longer discards the messages stored before it
  started when its first snapshot arrives early, and `ReadChangesAsync` now throws when the Firestore
  listener stops after an error or a document cannot be read, where it used to go quiet.
- **Find what is stranded:** `GetPendingAsync(partitionKey, batchSize, ct)` per partition, or
  `SELECT c.id, c.partitionKey FROM c WHERE c.isPublished = false` on Cosmos DB, a scan of the
  `ix_pk_createdAt` index filtered on `isPublished = false` on DynamoDB, and
  `WhereEqualTo("isPublished", false)` on the Firestore collection.
- **What you must do:** send and mark those messages; run that read on a schedule beside the subscription;
  record every failed send and stop at your own `RetryCount` limit; run one subscriber per outbox or make
  receivers idempotent on `MessageId`.

The per-provider table, the feed retention periods and the full queries are in
[Change-feed stores: delivery is your code](./patterns/outbox.md#change-feed-stores-delivery-is-your-code).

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

### Commands and queries as AI agent tools

Mark a message with `[AgentTool("transfer_funds")]` and the new `Excalibur.Dispatch.AgentTools` package hands it
to an AI agent as a `Microsoft.Extensions.AI` function. A tool call is an ordinary dispatch, so your pipeline's
authorization, tenancy, validation and audit apply to it.

```csharp
dispatch.AddAgentTools(tools =>
{
	tools.AddTool<TransferFunds>(tool => tool.Name = "transfer_funds");
	tools.UseJsonTypeInfoResolver(AppJson.Default);
	tools.UseCallerResolver<SignedInUserResolver>();
});
```

What to know before you use it:

- **Arguments are strict.** A model that omits an argument, invents one or sends `null` where the member is not
  nullable gets `invalid_arguments`, and nothing is dispatched. The strictness is the package's; your JSON
  context needs no options.
- **You state the caller.** There is no default and no anonymous switch. The caller is resolved for every call.
  `Excalibur.Dispatch.AgentTools.AspNetCore` adds `UseHttpContextCaller()` for web applications.
- **A tool call is not deduplicated.** A handler whose effect must not repeat needs its own operation id.
- **Approval is a marker.** `RequiresApproval = true` is honoured by a host that implements the first-party
  approval flow. The tool does not enforce it.
- **Grant-authorized messages cannot be tools yet.** Authorize tool messages with roles or policies through the
  core authorization middleware.

The core authorization and tenant middleware now read the caller an entry point states for an invocation, so a
handler reached through a tool is authorized as the user of that call. Nothing changes for a message that does
not arrive through such an entry point.

See [AI Agent Tools](./advanced/agent-tools.md).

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
identifier to keep working with that data. Whitespace inside an identifier is unaffected. See
[Multi-tenancy](./multi-tenancy.md#a-tenant-identifier-never-carries-leading-or-trailing-whitespace).

**Not yet a door:** an audit event written with no tenant scope in force records the tenant the event carries as given, so an audit event whose own tenant value is padded is still stored. Scope the write, or do not put a padded value on the event.

### The inbox records a completed handler even when the caller cancels

Previously, if the caller's cancellation token was cancelled after a handler finished but before the inbox
recorded it, the record was never written. With the SQL Server or PostgreSQL inbox, or any inbox store using
a lease, the next delivery of that message ran the handler again. With a store using a claim, every later
delivery was refused as still in flight. A handler's own exception or failed result reached the caller as
`OperationCanceledException` instead.

Now, once the handler has returned, the inbox records the outcome without the caller's token, within
`ProcessingTimeout`. Nothing changes in your code or configuration:

- A cancellation that arrives **before** the handler starts still stops the message.
- The caller sees the handler's own result or exception.
- If the store cannot record the outcome within `ProcessingTimeout`, the inbox logs a warning naming the
  message id and returns the handler's result. On a lease the message can run again after the lease
  expires, so handlers must still be idempotent.
- A host that stops while an outcome is being recorded waits up to `ProcessingTimeout` for that write.

### A handler that is shared and also receives the message context is now refused at start-up

A handler that serves every dispatch from one instance **and** has the message context written into it — by
implementing `IMessageContextAware`, or through a settable `IMessageContext` property — is refused when the
handler index is built, instead of running. The refusal names the handler type.

This combination was already refused when the sharing came from the lifetime you named:

```csharp
services.AddActionHandler<PlaceOrder, OrderId, MyContextAwareHandler>(ServiceLifetime.Singleton);
```

A `Scoped` registration is refused for the same reason. A scope outlives a dispatch, so two dispatches
that overlap inside one scope — `Task.WhenAll` in one request, or a handler whose follow-up message is
handled by its own type — share the instance, and the first one to resume reads the other's context:

```csharp
services.AddActionHandler<PlaceOrder, OrderId, MyContextAwareHandler>(ServiceLifetime.Scoped);   // refused
services.AddScoped<MyContextAwareHandler>();                                                     // refused
```

Register the handler `Transient`, or use the `context` parameter of `HandleAsync` instead of holding a
context. If you scan an assembly at a `Scoped` lifetime and one handler in it has the context written into
it, that handler needs one of those two changes.

It is now also refused when the sharing comes from the handler's own registration, which was previously
accepted and is the same hazard. Every one of these is a single instance for the whole container, so every
one is refused:

```csharp
services.AddSingleton<MyContextAwareHandler>();                 // a singleton registration
services.AddSingleton(new MyContextAwareHandler());             // a ready-made instance
services.AddSingleton(sp => new MyContextAwareHandler(dep));    // a singleton factory
services.AddSingleton<MyContextAwareHandler, MyDerivedHandler>();
```

A keyed registration is not affected, because dispatch resolves the handler type unkeyed.

**What counts as "receives the message context".** Implementing `IMessageContextAware`, or declaring any
instance property of type `IMessageContext` with a setter — **including a private one**, since the framework
looks for the setter rather than at its accessibility. So a handler that merely wants to *record* the
context for later inspection declares itself as context-receiving by accident:

```csharp
public IMessageContext? Seen { get; private set; }   // counts -- this is a context target

public IMessageContext? Seen => _seen;               // does not count -- no setter
```

**Why this is worth a start-up failure.** The context is per-message state, so one shared instance holds
whichever dispatch wrote to it last. Concurrent dispatches then read **each other's tenant and correlation
id** — with no exception, no log entry and no failed request. The wrong tenant's data simply arrives. A loud
refusal at start-up is the lesser outcome.

**What to change.** Any one of these:

```csharp
// 1. Give each dispatch its own handler instance.
services.AddActionHandler<PlaceOrder, OrderId, MyContextAwareHandler>(ServiceLifetime.Transient);

// 2. Or keep the handler shared and use the context parameter instead of holding one.
internal sealed class MyHandler : IActionHandler<PlaceOrder, OrderId>
{
    public ValueTask<OrderId> HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        var tenant = context.GetTenantId();   // correct for THIS dispatch
        // ...
    }
}
```

Option 2 is the one to reach for if the handler is shared because it holds something expensive: the
parameter gives you the current dispatch's context without storing it on the instance.

A shared handler that never receives the context is unaffected, and so is a context-aware handler that is
not shared — which is the default, since handlers are transient unless you say otherwise.

### Event stores append serialized `EventData`; serialization happens once, above the store

`IEventStore.AppendAsync`, `ITransactionalEventStore.AppendWithOutboxStagingAsync` and
`ITransactionalProjectionEventStore.AppendWithProjectionsAsync` take `EventData` (event id, stored type name,
occurrence time, payload bytes, optional metadata bytes) instead of domain events, and a store persists those
bytes exactly as given. Every provider used to serialize events itself while readers decoded them through the
host's `IEventSerializer`, so the two could disagree. Now `EventDataEncoder`, registered by `AddEventSourcing`,
is the one encoder: it writes each payload with the host's `IEventSerializer`, writes metadata as canonical JSON,
and refuses an event type the `AddAotEventSerializer` context does not declare before anything is appended.
`EventSourcedRepository` and the workflow journal use it, so code that saves through a repository needs no change.

If you append to an event store directly, encode first:

```csharp
var encoder = services.GetRequiredService<EventDataEncoder>();
var result = await eventStore.AppendAsync(aggregateId, aggregateType,
    encoder.Encode(events, aggregateId, aggregateType), expectedVersion, cancellationToken);
```

A custom `IEventStore` or decorator changes its `AppendAsync` parameter to `IEnumerable<EventData>`, and an
`ITransactionalProjectionCoordinator` implementation takes the serialized `eventData` alongside the domain events.

**Stored data is unchanged.** Events written by earlier versions read back as before, and new rows are
byte-identical to the rows the providers wrote themselves, with or without a source-generated context. This is
checked against real SQL Server, PostgreSQL, Oracle and SQLite databases using rows those providers wrote before
the change; the document stores take the same encoder but have no such captured-row check.

Removed with this change:

- The serializer, payload-serializer and type-info-resolver constructor parameters of every event store
  (SQL Server, PostgreSQL, Oracle, SQLite, MongoDB, Redis, in-memory, Cosmos DB, DynamoDB, Firestore), and the
  `SqlServerEventStore` and `PostgresEventStore` constructors that took an `IPayloadSerializer`.
- The `EventTypeInfoResolver` option of the PostgreSQL, Oracle, SQLite, MongoDB, Redis, Cosmos DB, DynamoDB and
  Firestore event stores, `IPostgresEventSourcingBuilder.EventTypeInfoResolver(...)`, and `InMemoryEventStoreOptions`.
  Register your context with `AddAotEventSerializer(context)` instead. The SQL Server option remains and supplies
  snapshot metadata only.
- `ResolvedEventPayload`.
- In `Excalibur.Testing.Conformance`, the resolver parameter of `EventStoreConformanceTestKit.ConfigureProvider`
  (it is now `ConfigureProvider(IServiceCollection services)`) and the
  `AppendAsync_EventTypeTheResolverDoesNotDeclare_ShouldThrowAndWriteNothing` arm, because the refusal now happens
  in the encoder, before any store is called.

Two behaviour fixes come with it:

- **`EventBatchMigrator` copies events verbatim.** It used to write every migrated event as an internal wrapper
  type, so the target stream lost each event's type, payload and metadata. It now copies the stored bytes, type
  name and metadata unchanged.
- **The encrypting event-store decorator no longer changes your event objects.** It encrypts personal-data fields
  in the serialized bytes it hands the inner store, so the stored data is protected as before, while the event
  instances you raised, and that notification handlers receive after the save, keep their plaintext values. To
  inspect an event for personal data it resolves the stored type name through the host's `IEventSerializer`; an
  event type the serializer cannot resolve is refused rather than written unencrypted, so register every event
  type you append.
### `StoredEvent.GlobalPosition` is `long?`, and the global-stream read returns `PositionedEvent`

`StoredEvent.GlobalPosition` changes from `long` to `long?`. Stores that allocate global positions (SQL
Server, PostgreSQL, Oracle, SQLite, in-memory) set it on every read path, including the per-aggregate loads
on Oracle and SQLite and the transactional-projection history, which previously returned `0`. Cosmos DB,
DynamoDB, Firestore, MongoDB and Redis leave it `null`; `0` is no longer reported for an event.
`IGlobalStreamQuery.ReadAllAsync` and `ReadByEventTypeAsync` return `PositionedEvent`, whose position is
always 1 or more. MongoDB's `AppendResult` reports no positions, matching what it returns on read.
Projection recovery over a positioned store refuses an event with no position instead of writing a row the
live processor cannot advance. See [Global positions are measured or null](./migration/global-positions-are-measured-or-null.md).

### Apply the audit schema script before upgrading the SQL Server or Postgres audit store

The SQL Server and Postgres audit stores now write an actor index (`ActorIdHash` / `actor_id_hash`, a keyed HMAC-SHA256 of the actor id per tenant) with every record, so an actor lookup works while field encryption is on. Re-run the store's shipped `001_CreateAuditSchema.sql` against an existing database before deploying: it adds the column, widens `ActorId` and `IpAddress` so they hold encrypted values (on SQL Server they were `NVARCHAR(256)` and `NVARCHAR(45)`, which rejected every write under the default `UseAuditLogEncryption()`), and replaces the actor-id index with one over the actor index and the id of the signing key it used (`ActorIdHashKeyId` / `actor_id_hash_key_id`). It is safe to re-run. Writes now need the audit signing key for the index as well as for the integrity tag. If the database holds records written before the index, run `IAuditActorIndexMaintenance.ReindexActorsAsync` once (from `auditStore.GetService(typeof(IAuditActorIndexMaintenance))`); until then an actor lookup with field encryption on throws rather than omitting those records.

If you construct `PostgresAuditStore` yourself, pass the signing-key provider: `new PostgresAuditStore(options, integrity, signingKeys, tenantContext, logger)`, where `signingKeys` is the container's `IAuditSigningKeyProvider`.

### MessagePack and Avro remain unavailable under Native AOT, including with generated metadata

`AddMessagePackSerializer` and `AddAvroSerializer` declare `RequiresUnreferencedCode` and `RequiresDynamicCode`, so a trimmed or Native AOT publish warns where you call them. A resolver built only from MessagePack-CSharp's source-generated `GeneratedMessagePackResolver` can be passed through `AddMessagePackSerializer(options)`, but MessagePack-CSharp 3.x still raises trim and AOT warnings from its own code. Apache.Avro reflects to create records, including `avrogen` output, and parses schemas with Newtonsoft.Json. For a compact format under Native AOT, use MemoryPack or System.Text.Json with generated metadata. See [serialization providers](./middleware/serialization-providers.md#messagepack).

### Framework meters come only from the container's `IMeterFactory`

The registrations listed below now take their meter from the container's `IMeterFactory` and register the factory themselves (`AddMetrics()`), so two hosts in one process, or two test containers, no longer share instruments, and a meter is disposed with its container. Before, these registrations created a process-wide `Meter` whenever nothing else in the container had registered a factory: the AWS SQS and Google Pub/Sub subscribers and the Event Grid sender; the SQL Server and PostgreSQL event and snapshot store telemetry; `AddEventStoreThroughputMetrics`; every leader-election provider's telemetry wrapper and `AddLeaderElectionTelemetry`; `AddDispatchTelemetry`; the in-memory deduplicator; the materialized-view metrics; the identity-map telemetry decorator; the PostgreSQL persistence metrics; the batching middleware's batch processors; the outbox and inbox processors' batch metrics; `AddComplianceMetrics`; `AddKafkaOtelMetrics`; and the timeout counter on a distributed cache bounded by `AddDispatchCaching` (which, before, was not created at all when no factory was registered). The same now holds for the retry, circuit-breaker, context-validation, inbox, metrics-logging and poison-message middleware and the circuit breakers `AddDispatch` creates; `AddAdaptiveTtlCache` and projection-cache invalidation; `AddElasticsearchMonitoring`; `AddSqlServerPersistence`; and projection capacity. A middleware resolved per dispatch creates its instruments once per factory, not once per message. Excalibur.Compliance now depends on `Microsoft.Extensions.Diagnostics` for `AddMetrics()`.

The outbox and inbox processors resolve the factory from the service provider they are given and throw `InvalidOperationException` when it holds none. `BatchProcessingMetrics` reports `dispatch.batch.current_size` and `dispatch.batch.success_rate` as synchronous gauges, recorded when a batch completes.

If you construct these types yourself, pass the factory:

| Removed | Use instead |
|---|---|
| `new EncryptionTelemetry()`, `new EncryptionTelemetry(IMeterFactory?)` | `new EncryptionTelemetry(meterFactory)` |
| `new MaterializedViewMetrics()`, `new MaterializedViewMetrics(TimeProvider)` | `new MaterializedViewMetrics(meterFactory)` or `new MaterializedViewMetrics(meterFactory, timeProvider)` |
| `new PostgresPersistenceMetrics()` | `new PostgresPersistenceMetrics(meterFactory)` |
| `new PostgresPersistenceProvider(options, logger)` | `new PostgresPersistenceProvider(options, logger, metrics)`; the metrics argument is now required |
| `new ComplianceMetrics()`, `new ComplianceMetrics(IMeterFactory?)` | `new ComplianceMetrics(meterFactory)` |
| `new BatchProcessingMetrics(string)`, `new BatchProcessingMetrics(IMeterFactory?, string)` | `new BatchProcessingMetrics(meterFactory, meterName)` |
| `new UnifiedBatchingMiddleware(options, logger, loggerFactory)` | `new UnifiedBatchingMiddleware(options, logger, loggerFactory, meterFactory)` |
| `new InMemoryCacheTagTracker()` | `new InMemoryCacheTagTracker(meterFactory)` |
| `new ContextFlowMetrics(options)` | `new ContextFlowMetrics(meterFactory, options)` |
| `new ElasticsearchMetrics(meterName, version, buckets)`, `new ElasticsearchMetrics(meterFactory, meterName, version, buckets)` | `new ElasticsearchMetrics(meterFactory, meterName, version, metricsOptions)` — the bucket array is now `MetricsOptions.DurationHistogramBuckets` on the options object, which also carries the flags described under [Elasticsearch metrics are configurable](#elasticsearch-metrics-honour-metricsoptions) |
| `new SqlServerPersistenceMetrics(options)` | `new SqlServerPersistenceMetrics(meterFactory, options)` |

The retry, circuit-breaker, context-validation, inbox, metrics-logging and poison-message middleware, `AdaptiveTtlCache` and `ProjectionCacheInvalidator` take an optional `IMeterFactory? meterFactory` as their last constructor parameter. The container supplies it; when you construct one yourself without a factory it records no metrics.

`meterFactory` is the host's `IMeterFactory`: resolve it from the container, or register one with `services.AddMetrics()`.

### Transport message counts and processing duration use the OpenTelemetry messaging metric names

The transport telemetry decorators now emit `messaging.client.sent.messages`, `messaging.client.consumed.messages` and `messaging.process.duration` with `messaging.system.name`, `messaging.operation.name`, `messaging.destination.name` and, on a failure, `error.type`, per the [OpenTelemetry messaging metrics conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-metrics/). These instruments were removed, so update dashboards and alerts built on them:

| Removed | Use instead |
|---|---|
| `dispatch.transport.messages.sent` | `messaging.client.sent.messages` without `error.type` |
| `dispatch.transport.messages.send_failed` | `messaging.client.sent.messages` with `error.type` |
| `dispatch.transport.messages.received` | `messaging.client.consumed.messages` |
| `dispatch.transport.handler.duration` (ms) | `messaging.process.duration` (seconds) |
| `dispatch.transport.handler.errors` | `messaging.process.duration` with `error.type` |
| `dispatch.transport.messages_sent_total` (adapter) | `messaging.client.sent.messages` from the telemetry decorators, or the count of `messaging.client.operation.duration` with `messaging.operation.name` = `send` |
| `dispatch.transport.messages_received_total` (adapter) | `messaging.client.consumed.messages` from the telemetry decorators, or the count of `messaging.client.operation.duration` with `messaging.operation.name` = `receive` |
| `dispatch.transport.send.duration` (ms) | `messaging.client.operation.duration` (seconds) with `messaging.operation.name` = `send` |
| `dispatch.transport.receive.duration` (ms) | `messaging.client.operation.duration` (seconds) with `messaging.operation.name` = `receive` |

The transport adapters' meter (`Excalibur.Dispatch.Transport`) is now created from the container's `IMeterFactory`, so two hosts in one process, or two test containers, no longer share its instruments or its connection-status gauge; registering a transport registers the meter factory. `TransportMeter` keeps its `MeterName` and `MeterVersion` constants for `AddMeter`, and its static recording methods were removed.

### One rate-limiting middleware: `Excalibur.Security`'s `RateLimitingMiddleware` is removed

Two middlewares limited the same messages over the same `PartitionedRateLimiter`, with different option names and partition keys, and a host could register both and charge every message twice. The core `ThrottlingMiddleware` (`UseThrottling()`) is now the only one; it takes a pluggable partition key. Migrate as follows:

| Removed (`Excalibur.Security`) | Use instead (`Excalibur.Dispatch`) |
|---|---|
| `services.AddRateLimiting(...)`, `SecurityOptions.RateLimiting.EnableRateLimiting`, the `Security:RateLimiting` configuration section | `services.Configure<RateLimitingOptions>(...)` and `AddDispatch(d => d.UseThrottling())` |
| Partitioning by tenant, then user, then API key, then client IP | `PartitionKeySelector = RateLimitPartitionKeys.FirstOf(RateLimitPartitionKeys.Tenant, RateLimitPartitionKeys.User, RateLimitPartitionKeys.ApiKey, RateLimitPartitionKeys.ClientIp)` |
| `RateLimitingOptions.TenantLimits["acme"]` | `PartitionLimits["tenant:acme"]` |
| `RateLimitingOptions.DefaultLimits` / `RateLimits` | `DefaultLimit` / `RateLimitOptions` (`TimeSpan` windows instead of seconds) |
| `RateLimitingOptions.TierLimits` | `PartitionLimits` with your own selector; no tier key was ever produced, so these limits never applied |
| A `RateLimitExceededResult` returned as a failed result | `RateLimitExceededException` is thrown, carrying `RetryAfter` and `RateLimiterKey` |
| `RateLimitKeyPrefixes` | the prefixes `tenant:`, `user:`, `apikey:` and `ip:` produced by `RateLimitPartitionKeys` |


### Named resilience pipelines resolve from Polly's registry, and `TelemetryResiliencePipeline` is removed

`AddDispatchResilience(name, configure)` built its pipeline at registration time, outside the container, and registered it behind a type you could not resolve, so the named pipeline was unreachable. It now registers the pipeline in Polly's registry; resolve it with `ResiliencePipelineProvider<string>.GetPipeline(name)`. The registry builds it with the container's `TimeProvider` and Polly's telemetry, which publishes on the `Polly` meter tagged with `pipeline.name` and logs through `ILoggerFactory`. The package now depends on `Polly.Extensions`.

| Removed | Use instead |
|---|---|
| `TelemetryResiliencePipeline` and `services.AddResilienceTelemetry(name)` | `services.AddDispatchResilience(name, ...)` and `metrics.AddMeter("Polly")` |
| The `Excalibur.Dispatch.Resilience` meter and activity source (`dispatch.resilience.*` instruments) | `resilience.polly.strategy.events`, `resilience.polly.strategy.attempt.duration` and `resilience.polly.pipeline.duration` on the `Polly` meter |
| `PollyResilienceAdapterOptions.EnableTelemetry` | nothing to set; nothing ever read it, and the adapters now always emit Polly's telemetry |

The retry, circuit-breaker, transport circuit-breaker, bulkhead and hedging policies registered by this package used to build their pipelines with Polly's defaults, so they ran on the system clock and emitted no telemetry even when you registered a `TimeProvider` and listened to the `Polly` meter. They now build from Polly's registry builder: delays, timeouts, break durations, `LastOpenedAt` and state-change timestamps read the container's `TimeProvider`, and strategy events publish on the `Polly` meter as `Excalibur.Dispatch.Retry`, `Excalibur.Dispatch.CircuitBreaker`, `Excalibur.Dispatch.Bulkhead` or `Excalibur.Dispatch.Hedging`, with the policy name as `pipeline.instance`. A policy constructed with `new` outside a container keeps Polly's defaults.

### Result caching runs trimmed and under Native AOT; `CachedValueJsonConverter` is removed

`AddDispatchCaching()`, `AddCachePolicy<TMessage, TPolicy>()` and `UseCaching()` no longer carry a trimming or dynamic-code requirement. Each cache entry is stored through a HybridCache serializer the registration supplies, and the cached value is written and read with the new `CacheOptions.SerializerOptions`. Two things to do:

- **Trimmed or Native AOT host:** add your source-generated context, `options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default)`, and implement `ICacheable<T>` on every cached action. A result type the options cannot describe is not cached; the handler serves it and a warning names the type. On a JIT runtime nothing changes, because the options fall back to reflection.
- **Code that constructed `CachedValueJsonConverter`:** delete it. The converter and its internal AOT variant are removed, and `CachedValue` no longer carries `[JsonConverter]`. The stored entry keeps the same property names, so entries already in a distributed cache stay readable.

Microsoft.Extensions.Caching.Hybrid 10.5.0, which result caching requires, still reports its own trimming warnings from the default serializer factory `AddHybridCache()` registers. See [Serialization, trimming and Native AOT](./performance/caching.md#serialization-trimming-and-native-aot).

Separately, the `Excalibur.Dispatch` package no longer ships two source generators that emitted code for every `ICacheable<T>` type which did not compile. A project that declared an `ICacheable<T>` message and referenced the package failed to build; it now builds, and nothing consumed the removed output.

### `[RequirePermission]` reads the resource id through `IAuthorizationResource`, not `ResourceIdProperty`

`RequirePermissionAttribute.ResourceIdProperty` is removed. It named a property that the authorization middleware read by reflection, which made `AddExcaliburAuthorization()` unusable in a trimmed or Native AOT application. A message now names its resource by implementing `IAuthorizationResource`, and every `[RequirePermission]` on that message is checked against it. `AddExcaliburAuthorization()` no longer carries a trimming or dynamic-code requirement.

```csharp
// Before
[RequirePermission("orders.update", ResourceIdProperty = nameof(OrderId))]
public record UpdateOrderAction(Guid OrderId) : IDispatchAction;

// After
[RequirePermission("orders.update")]
public record UpdateOrderAction(Guid OrderId) : IDispatchAction, IAuthorizationResource
{
    string? IAuthorizationResource.ResourceId => OrderId.ToString();
}
```

If one message declared several `[RequirePermission]` attributes and only some of them named a resource, those that did not are now checked against the resource as well. Split such a message, or check the unscoped permission with `IRequireCustomAuthorization`.

### Context items on spans and in context snapshots are rendered as text, not JSON

With `IncludeCustomItemsInTraces` on, a context item that is not a string, number or date was written to its `context.item.<key>` span attribute as reflection-based JSON. It is now written as its `ToString()` (a `JsonElement` keeps its raw JSON), so context tracing runs trimmed and under Native AOT; `EnrichActivity` and `CreateContextOperationSpan` no longer carry trimming or dynamic-code annotations. The same rendering is used for the context-observability middleware's snapshots and mutation detection, and the validation-failure span event lists the errors separated by `; `. If a dashboard parses the JSON of a complex context item, override `ToString()` on that type or store the item already serialized. A malformed entry in `SensitiveFieldPatterns` is now rejected when the enricher is created rather than on each traced message.

### Automatic saga cleanup refuses a retention shorter than the redelivery window

A purged saga leaves no tombstone, so a start event delivered after its completed saga was purged starts the saga again. `SagaOptions.CompletedSagaDedupWindow` (default 14 days) states the longest interval within which a start event can still be redelivered, and with `EnableAutomaticCleanup` on, a `SagaRetentionPeriod` shorter than it now fails at startup with `OptionsValidationException`. If you set a shorter retention, either raise it or set `CompletedSagaDedupWindow` to your real redelivery horizon. A threshold you pass to `PurgeCompletedBeforeAsync` yourself is not checked. See [Sagas → Retention & Cleanup](./sagas/index.md#retention--cleanup).

### An authenticated tenant claim now binds the tenant when `UseAuthentication()` establishes the principal

Tenant resolution runs before the in-pipeline authentication step, so a principal's `tenant_id` / `tid` claim used to bind the tenant only when the host had established the principal before dispatch. Now `AuthenticationMiddleware` applies the claim after it authenticates: a header or message tenant that contradicts it is refused with `UnauthorizedAccessException`, and a tenant that was only the configured default is replaced by the claimed tenant for the rest of the pipeline. If your callers send a tenant header that differs from their token's tenant claim, those messages are now refused.

### A store registered after `AddMultiTenancy` refuses to start

A host now refuses to start when an event store or saga store (and, under `RowDiscriminator`, a projection store) is registered after `AddMultiTenancy`. The isolation that call applies covers only the stores present when it runs: row discrimination wraps them, and sharding replaces the event and saga stores with its tenant-routing store. A later registration was left unwrapped, or displaced the routing store as the resolved service, and the startup capability check accepted it whenever another provider of the same contract had attested a tenant mechanism, so a tenant-unaware store could read every tenant's events. Move the store registration before `AddMultiTenancy`.

### A multi-tenant host builds each tenant-owned store at start and refuses one nothing attested

`AddMultiTenancy` used to accept a tenant-owned contract when any provider of it had attested a tenant mechanism. A tenant-unaware store registered beside an attested one, before or after `AddMultiTenancy`, therefore started and read and wrote across tenants. At host start (and from `ValidateStartupGates()`) the check now builds every registered tenant-owned store in a scope, looks through each decorator to the store underneath, and refuses the start unless a tenant-aware registration attested that store's type, naming the contract and the type. Three things may need action:

- **Remove or replace an unattested store.** A store registered with a plain `AddSingleton` beside a provider's tenant-aware registration is now refused. Register it through `AddTenantAwareStore`, or remove it.
- **Stores are constructed at start.** A store that does I/O in its constructor now does it at start. The PostgreSQL outbox's connection-string registration opens its connection there; use its connection-factory registration if the database may be unreachable when the host starts.
- **Your own decorators implement `IStoreDecorator`.** A decorator that implements a store contract directly is judged as the store and refused unless it implements the new `IStoreDecorator` and returns the store it wraps. Decorators derived from `DelegatingEventStore`, `DelegatingSnapshotStore`, `OutboxStoreDecorator` or `IsolatingProjectionStoreDecorator<T>` need no change.

### A leader election refuses an independently registered fencing token issuer

The SQL Server, PostgreSQL, Redis and Consul elections assign the fencing token in the same atomic step as the claim, but only with their own built-in provider. If your container selects an `IFencingTokenIssuer` you registered yourself (for example `services.AddSingleton<IFencingTokenProvider>(myIssuer)` or `AddFencingTokenIssuerSupport<MyIssuer>()` alongside `AddSqlServerLeaderElection()`), the election used to call it after the claim, where token order can invert tenure order. Resolving the election now throws `InvalidOperationException` naming your issuer. Remove the independent registration so the built-in provider is used, or call `WithoutFencingTokens()` if you do not want fencing.

### The Redis fencing counter moved to a key that shares the lock key's cluster slot

For a lock key without a hash tag (the default `excalibur:leader` among them), the Redis fencing counter is now `fencing:{excalibur:leader}` instead of `fencing:excalibur:leader`, so Redis Cluster runs the claim-and-mint script instead of refusing it. The first mint under the new key starts from the value the old key holds, so no token issued before the upgrade outranks one issued after it, and the old key is left in place. **Do not run old and new builds side by side against one lock key:** the old build keeps incrementing the old key, so the two versions would mint from two counters. Stop every instance of the earlier build before starting this one. A lock key that contains `}` without a hash tag cannot share a slot with any counter; on Redis Cluster its claim fails with StackExchange.Redis's cross-slot `RedisCommandException`, so use a hash-tagged key such as `{orders}:leader` there.



### Durable workflows run in episodes, resumed by a pump

**What changed.** A workflow no longer waits in memory. An episode replays the journal and runs the body until
it completes or must wait for a timer, a signal or an activity retry; it journals the wait and ends, and an
instance index records when the instance is next due. A hosted pump (or `IWorkflowResumer.ResumeDueAsync`
from a serverless timer) resumes it, on any node. `StartAsync` creates and claims the instance, runs its
first episode and returns; calling it again for an existing instance does nothing. See
[Durable Execution](./event-sourcing/durable-execution.md).

**What you must change.**

- `IActivity<TInput, TOutput>.ExecuteAsync` takes a `WorkflowActivityContext` between the input and the
  cancellation token. Use its `IdempotencyKey` (tenant, instance, step) to make the activity's effect
  idempotent.
- `AddWorkflow(name, body)` with an untyped `WorkflowBody` is removed. Register
  `AddWorkflow<TInput, TResult>(name, body)`; a resumed instance reads its journaled input back as `TInput`.
- `WorkflowOptions.ActivityClaimDuration` and `ClaimExpiresAt` on `ActivityScheduled` /
  `ActivityAttemptStarted` are removed; the instance lease (`WorkflowOptions.LeaseDuration`) and the episode's
  `FencingToken` replace them.
- A body exception now journals `WorkflowFailed` and the instance reports `Faulted`; `StartAsync` no longer
  rethrows it. A handled `ActivityFailed` no longer reports `Faulted`. Engine conditions (journal conflict,
  store fault, missing definition version, non-determinism, shutdown) release the instance for retry and are
  rethrown from `StartAsync`, but never fail it.
- To resume waiting instances after a restart or on another node, register a durable index:
  `AddSqlServerWorkflowInstanceIndex(...)` and provision `Scripts/002_CreateWorkflowInstanceIndexSchema.sql`.
  Without one, the in-process index resumes instances only within the process that started them.
- Reading an instance whose journal cannot be replayed returns `WorkflowStatus.Unreplayable` instead of
  throwing; `TerminateAsync` ends it. `SignalAsync` to an ended instance throws `WorkflowNotRunningException`.
- PostgreSQL and MongoDB index providers ship: `AddPostgresWorkflowInstanceIndex(...)` (package
  `Excalibur.Workflows.Postgres`, provision `Scripts/001_CreateWorkflowInstanceIndexSchema.sql`) and
  `AddMongoDbWorkflowInstanceIndex(...)` (package `Excalibur.Workflows.MongoDB`, MongoDB 4.2 or later).
- The signal inbox deletes a signal once the journal records it consumed, and empties an ended instance's
  inbox. `IWorkflowSignalInbox` gains `RemoveAsync`; a custom inbox must implement it, and a SQL Server inbox
  principal needs `DELETE` on its table. A deleted signal id no longer deduplicates in the inbox; the journal
  still consumes each signal id at most once.
- Child workflows (`IWorkflowContext.CallChildWorkflowAsync` with a `ParentClosePolicy`), suspend and resume
  and read-only queries (`IWorkflowInstanceControl`, `IWorkflowContext.SetQueryHandler`), activity heartbeats
  (`WorkflowActivityContext.Heartbeat`, `ActivityRetryPolicy.HeartbeatTimeout`) and visibility
  (`IWorkflowStoreAdmin` on every shipped index). `WorkflowStatus` gains `Suspended`. The SQL Server and
  PostgreSQL index tables gain `CreatedAt`/`EndedAt`/`Outcome` columns (`created_at`, `ended_at`, `outcome`);
  re-running the shipped script migrates an existing index table in place.
- A suspended instance's index entry is `WorkflowIndexStatus.Suspended` and is never claimed until
  `ResumeAsync` (or `TerminateAsync`) lifts it; the admin lists it as `Suspended`. `IWorkflowInstanceIndex`
  gains `ResumeAsync`, which a custom index must implement.

### Handlers return `ValueTask`

`IActionHandler<TAction>`, `IActionHandler<TAction, TResult>` and `IEventHandler<TEvent>` return `ValueTask` /
`ValueTask<TResult>` from `HandleAsync`, so a synchronously completing handler allocates nothing for its return
value. Every handler stops compiling until its return type changes. See
[Handlers return ValueTask](migration/handlers-return-valuetask.md).

### The dispatcher returns `ValueTask` and `MessageResult<T>`

`IDispatcher.DispatchAsync` returns `ValueTask<IMessageResult>`, and a typed dispatch returns
`ValueTask<MessageResult<TResponse>>`: a value type that carries the response typed, so a typed query whose
handler completes synchronously allocates no result object and does not box its response. Callers that await
the dispatch compile unchanged. See [The dispatcher returns ValueTask](migration/dispatcher-returns-valuetask.md).

### A staged cache hit is a typed context feature

**BREAKING.** A middleware that serves a cached response and still calls on stages it with
`context.SetCacheHit(response)` and reads it with `context.TryGetCacheHit(out var response)`
(`Excalibur.Dispatch.Features`). The `Dispatch:Result` and `Dispatch:CacheHit` string items no longer stage
anything, so a context carrying only those runs its handler. See
[the migration table](migration/dispatcher-returns-valuetask.md#imessagecontextresult-is-removed).

### `IMessageContext.Result` is removed

**BREAKING.** The handler's response travels only on the dispatch result. Read it from the result a dispatch
returns (`ReturnValue`, or `UntypedReturnValue` on an untyped dispatch), and in middleware from the result the
next delegate returns. An untyped dispatch of an action with a response now returns that response on its result
on every path; previously the direct path left it only on the context. `IMessageBus.PublishAsync` returns
`ValueTask<IMessageResult>`, so a bus reports its outcome, and an action's reply, on the result it returns rather
than through the context. Delete `Result` from any `IMessageContext` implementation and object initializer, and
change each `PublishAsync` of a custom `IMessageBus` to return a result. See
[`IMessageContext.Result` is removed](migration/dispatcher-returns-valuetask.md#imessagecontextresult-is-removed).

### Typed dispatch behaviors

`IDispatchBehavior<TMessage, TResponse>`, registered with `services.AddDispatchBehavior<TMessage, TResponse, TBehavior>()`,
wraps the handler call for one action type with the typed message and response in hand. Behaviors are closed, composed
once per container in registration order, and cost nothing for an action that has none. See
[Dispatch behaviors](pipeline/dispatch-behaviors.md).

### Event handlers receive derived events

A handler registered for an event type now receives every event assignable to it: an `IEventHandler<OrderEvent>`
receives `OrderShipped : OrderEvent`, and a handler for an interface receives every event implementing it. Handlers
for the most-derived type run first. Previously only handlers for the exact runtime type ran. If you registered a
handler for a base type or for an interface such as `IDomainEvent` and relied on it *not* receiving derived events,
narrow its type.

### Compliance tables no longer default an omitted tenant identity to the untenanted marker (PostgreSQL)

:::info Only affects PostgreSQL compliance schemas, and only new provisioning
SQL Server already behaved this way. Nothing in the framework's own write path changes -- it has always
named the column and bound a value.
:::

**What changed.** Four PostgreSQL compliance tables declared their tenant column as
`NOT NULL DEFAULT '<untenanted marker>'` -- the erasure requests table, the legal hold table, and two
data inventory tables. `NOT NULL` already rejected an explicit null, so what the default actually did was
accept a write that *omitted the column altogether*, silently storing the reserved untenanted marker.

**Why that mattered.** Encryption key handles are derived from the tenant identity. A record whose owner
was never captured would have had keys derived -- and, for erasure, destroyed -- under an identity its
data was never encrypted under, while the operation reported success. The field is documented to hold a
*real* tenant identity: a single-tenant deployment files under the default tenant identity, which is a
real identity, not a reserved marker. So the database default supplied the wrong *kind* of value.

**New databases need no action.** Provisioning now creates the column without a default, so a write that
omits the tenant identity fails instead of guessing.

**An existing database keeps its default**, because these statements are `CREATE TABLE IF NOT EXISTS` and
do not alter a table that already exists. If you want the stricter behaviour, drop the default once per
table:

```sql
ALTER TABLE compliance.erasure_requests             ALTER COLUMN tenant_id DROP DEFAULT;
ALTER TABLE compliance.legal_holds                  ALTER COLUMN tenant_id DROP DEFAULT;
ALTER TABLE compliance.data_inventory_registrations ALTER COLUMN tenant_id DROP DEFAULT;
ALTER TABLE compliance.discovered_data_locations    ALTER COLUMN tenant_id DROP DEFAULT;
```

Adjust the schema and table names to your configured values. This is safe to run on a live table: it
changes no existing row and rejects only future writes that omit the column.

:::note The outbox keeps its default, deliberately
The outbox's `tenant_id` default is **not** the same case and was left alone. It backs an
`ALTER TABLE ... ADD COLUMN ... NOT NULL`, where PostgreSQL requires a default to populate rows that
already exist -- removing it would break the migration for any database provisioned before that column
was introduced. Do not drop that one.
:::

### `MessageMetadata.CreateDefault()` now takes the message identity, because it could not invent one

**Breaking, and the compiler will point at every call site.** `MessageMetadata.CreateDefault()` took no
arguments and generated a GUID, assigning it to both `MessageId` and `CorrelationId`. It now requires the
identity:

```csharp
// before
var metadata = MessageMetadata.CreateDefault();

// after -- pass the identity the message already carries
var metadata = MessageMetadata.CreateDefault(order.OrderNumber);

// or join an existing correlation scope
var metadata = MessageMetadata.CreateDefault(order.OrderNumber, checkoutSessionId);
```

**Why we took a breaking change for this.** Deduplication keys on the message identity, and what it needs
is a property of the *value* -- that the same message redelivered presents the same value -- not a
property of the write. A generated id satisfies "somebody set this" and fails "the same message presents
the same value". So a redelivery arrived under a fresh key, no duplicate was recognised, your handler ran
a second time, and the dispatch reported success. **Nothing downstream could learn otherwise**, which is
the failure class we treat as most serious: not a crash, which is loud and recoverable, but a silent
second execution.

Every other field this factory fills is a defensible default -- a content type, a serializer version --
because those describe how a message is *encoded*, which a factory can know. An identity describes *which*
message this is, which it cannot.

:::tip Where to get a value
Use what the message already carries: a broker's own message id, a business key such as an order number,
or a deterministic digest of the payload. If a message genuinely has no stable identity it cannot be
deduplicated by any means, and generating one here would hide that rather than fix it.
:::

The correlation id still defaults to the message identity when you do not pass one, which is correct for a
message that originates work -- it is the root of its own trace. That defaulting was never the problem; the
problem was that the shared value was invented, so the two fields were indistinguishable from each other
as well as from a single delivery.

Two transport adapters that assigned a fresh per-receive id to the message context -- the in-memory
transport and the cron timer -- were corrected in the same line of work and are described above.

### A fenced outbox store reports its refusal instead of throwing

**If you implement `IFencedOutboxStore` yourself, your code will not compile against this build.**
`MarkSentAsync` now returns `ValueTask<OutboxCompletionOutcome>` instead of `ValueTask`. Change your
signature and return an outcome rather than throwing.

**Why it changed, because it decides what your implementation should return.** A fenced mark-sent has
three outcomes, not two: it applied; it was *refused* because a newer leadership tenure exists, which is
the expected result of losing leadership and not an error; or it failed. A method returning nothing can
express only "it threw" or "it did not", so every implementation had to smuggle refusal through an
exception — and each one chose a different encoding, including one where a refusal was reported as an
applied row.

**What to return:**

| your situation | return |
|---|---|
| the row was marked sent | `Applied` |
| this message was re-claimed by another worker — keep draining the rest | `ClaimLost` |
| a newer leadership tenure exists — stop the cycle, you are superseded | `FenceRefused` |
| the message was already in a terminal state | `AlreadyTerminal` |
| no such message | `MessageNotFound` |

`ClaimLost` and `FenceRefused` are the distinction that matters and the one an exception lost: the first
is about **this row** and the drain should continue with the others; the second is about **your whole
tenure** and the drain should stop. If you return the wrong one the processor will either abandon work it
could have completed or keep writing after it has been told it is superseded.

**`StaleOutboxFencingTokenException` still exists and is still handled.** If your store refuses by
throwing it, the drain continues to work — so this is a compile break rather than a behaviour break, and
you can migrate at your own pace within the pre-release line. Returning the outcome is preferred: an
exception cannot distinguish a row-scoped refusal from a tenure-scoped one.

**The unfenced `IOutboxStore.MarkSentAsync` is unchanged.** If you implement that interface and not the
fenced one, nothing here affects you.

### Schema changes



:::danger The database schema was reset for this pre-release

The schema was reset at the start of the 10.x line: each package ships **create scripts already at the

final shape** — tenant-total, portable key widths, and an event-store position the framework allocates

rather than the database.



**A small number of targeted in-place migrations do ship**, and this paragraph previously said otherwise —

it read *"Every in-place migration script was removed"*, which was true at the reset and is not true now.

Where a column was added to a store *within* the alpha line, an `ALTER` ships beside the create script,

because provisioning is guarded by an existence check: on a database that already has the table, the

guard skips and the column is never added, so the first call fails on your database and never on ours.

Those migrations are numbered, idempotent, and safe to re-run. They do not constitute an upgrade path

from the 3.x line.



**There is no general upgrade path from a database provisioned by an earlier pre-release.** Re-provisioning

from the create scripts is the supported route, and the numbered migrations above cover only the columns

added within this line.

Re-provision from the shipped create scripts. The per-store table below tells you what the current schema

contains; on a database you create now, the create script provides all of it and there is nothing to add —

**with one exception: storage the framework does not own.** Projection state is yours to create and no

package ships a script for it, so the create scripts cannot provision it however new your database is. The

projection row in the table below says what the framework requires there.



The migration chain becomes append-only at `10.0.0-rc.1`, when the schema freezes. Until then a schema

change is delivered by changing the create script, so that a new consumer never inherits a chain of edits

that undo each other.

:::



### SQL schema script paths corrected in 10.0.0-alpha.15



Some earlier 10.x packages placed SQL schema files at `scripts//<name>.sql` instead of

`scripts/<name>.sql`. The malformed ZIP path can prevent tooling from finding or accepting the scripts.

The affected range differs by package: AuditLogging.SqlServer starts at `10.0.0-alpha.4`, Cdc.SqlServer at

`10.0.0-alpha.6`, and Data.SqlServer, Compliance.Postgres and Outbox.Postgres at `10.0.0-alpha.9`; all end

at `10.0.0-alpha.14`. All five `10.0.0-alpha.15` packages contain the corrected paths.



Upgrade to `10.0.0-alpha.15` or a later fixed release rather than depending on malformed paths or

modifying the package. See the [measured affected ranges and upgrade guidance](./migration/version-upgrades.md#sql-schema-script-paths-in-earlier-alpha-packages).



These stores do not create their own tables, so provisioning that skips them fails at runtime rather than at startup.



| Store | What to add |

| --- | --- |

| SQL Server outbox | `PartitionKey`, `GroupKey`, `SequenceNumber`, `NextAttemptAt` columns, plus the `IX_OutboxMessages_Claim` index — see the [outbox schema](./patterns/outbox.md#sql-server) |

| SQL Server inbox | `NextAttemptAt DATETIMEOFFSET NULL` — see [retry backoff schedule](./patterns/inbox.md#retry-backoff-schedule) |

| PostgreSQL outbox | `tenant_id` column; without it, staged messages fail with `column "tenant_id" does not exist` |

| Leader-fenced outbox (SQL Server, PostgreSQL, Oracle) | a fence control table (`OutboxFence` / `outbox_fence`) holding one monotonic high-water mark per scope. **Single-instance outboxes need no fence table.** |

| GDPR data inventory (SQL Server, PostgreSQL) | a nullable `StoreKind` column on the registrations table, provisioned by the shipped create script. **The column alone is not enough — you must also classify your existing registrations**, or erasure keeps reporting a non-`Completed` outcome. A registration written before this column existed reads back as an unknown store kind and reaches no contributor; on a database provisioned now the column is present from the start |

| **Event store (SQL Server, PostgreSQL, Oracle, SQLite)** | **`Position` is no longer `IDENTITY` / `BIGSERIAL`.** It is now allocated from a singleton counter row inside the appending transaction, which is what makes global positions gapless. You need the counter table (`EventStoreEventsPosition` / `event_store_events_position`) seeded from `MAX(Position)`, and the `Position` column changed to a plain `BIGINT NOT NULL`. **The supported path for an existing store is to recreate it** — this is a prerelease line and we do not carry data forward, and no in-place upgrade ships. The shipped create script provisions the counter table and the plain `BIGINT` column together. See [the event store](./event-sourcing/event-store.md) |

| **Projection state (all providers)** | **A position column the framework writes and reads** — `last_applied_position` / `LastAppliedPosition` on the relational stores, a position field on the document stores. Signed 64-bit integer, not nullable, **defaulting to `-2`** — the value meaning "this row's position was never established", which is what a defaulted column records. Not `0`, which is a legitimate stream position, and **not `-1`, which means "a caller asserted this state is a complete fold"** and is reserved for the write that asserts it. **Every relational provider ships a create script for these tables** -- `OracleProjectionSchema`, `PostgresProjectionSchema`, `SqlServerProjectionSchema` and `SqliteProjectionSchema` each expose `CreateTransactionalTableScript`, and the PostgreSQL and SQL Server packages also carry the script as packaged content under `scripts/`. Take the column declaration from there rather than writing it by hand: the script carries the default and the constraint that admits a real position alongside the three sentinels. For a table that already exists, add the column exactly as the script declares it and backfill each row with the position you can justify, **or rebuild those projections**. **Until you do, the host refuses to start**: it throws `InvalidOperationException` naming the table, the missing column, its declaration and the create script. Document stores have no schema to change. A row left carrying no usable position is refused by positioned writes until rebuilt, reported as `ProjectionAdvanceOutcome.Unplaceable` |



| **Projection destinations (relational providers)** | **A projection destination now belongs to exactly one apply path, and a store offers only that path's contract.** A store addressing a transactional destination no longer exposes position-conditional writes, and one addressing a positioned destination no longer exposes the transaction-enlisted write. The two have contradictory requirements — a transactional row carries no stream position — so a store that offered both could hand a caller a contract it could not honour, and the only thing refusing that write was a CHECK constraint in the table, reported as a raw provider error. **Most hosts need no change:** the apply path is read from the projection's registered mode, so a projection registered `TransactionalInline` gets a transactional destination automatically. **You must act in two cases.** If you construct a provider projection store DIRECTLY rather than through its registration extension, pass the destination kind — a table you created with `CreateTransactionalTableScript` is a transactional destination. If you register a store for a projection you have not registered, there is no mode to read and the same applies. Getting it wrong fails at startup, naming the projection, rather than writing through the wrong contract |



### Stored data changes



| Store | What to do |

| --- | --- |

| Firestore inbox, Elasticsearch inbox | The document id that identifies an entry is composed differently, because the previous form could address two different messages with one id and drop the second as a duplicate. Entries written by an earlier version are not found by this version. **Drain the inbox before upgrading, or re-key the existing entries** — see [Firestore and Elasticsearch inbox keys change shape](./migration/inbox-document-id-rekey.md). Nothing fails at startup if you skip this; old entries simply stop being recognised, so a redelivered message is processed again. |

| Cosmos DB, DynamoDB, Firestore, MongoDB **event stores** | These four now compose the owning tenant into the document key, so they confine tenants and a multi-tenant host may register them. **Documents written by an earlier version have no tenant segment and are not addressable by the new key.** Nothing is destroyed — the events are still there and still readable by the earlier package version — but **the store now refuses rather than reading them back as an empty stream**: the first read that would have reported a false absence throws `InvalidOperationException` naming the collection and the offending key, and modifies nothing. That is deliberate: an empty stream would be taken for a new aggregate and appended at version 0, leaving two disjoint histories under one identity. **Re-key existing documents before you upgrade** — see [Cosmos DB, DynamoDB, Firestore and MongoDB keys carry the tenant](./migration/nosql-tenant-key-rekey.md). Only the **event** documents change: the snapshot stores on these backends have been tenant-keyed since an earlier release, and a snapshot that misses is harmlessly rebuilt from the event stream. |

| Cosmos DB, DynamoDB, Firestore, MongoDB **saga stores** | The same change, on the same four providers, for saga documents. A saga document is keyed on the tenant composed with the saga identifier, because a saga identifier is a business correlation key that two tenants legitimately share — keyed on it alone they are one document, and the check that refuses a cross-tenant overwrite also refuses the second tenant a saga of its own. **Saga documents written by an earlier version are not addressable**, and these stores refuse the same way the event stores do: without the guard, a load reporting *no saga in flight* would make your coordinator start the saga again and **re-fire every compensating action and external call it had already performed**. **Drain in-flight sagas before upgrading, or re-key them** — see [the migration guide](./migration/nosql-tenant-key-rekey.md). The relational saga stores are unaffected; their tenant is already part of the primary key. |

| MongoDB **outbox** | Every instant is now stored as a BSON date rather than the driver's default sub-document, because the claim query compares against the server's clock and that comparison is only expressible against a date. **Delivery is unaffected** — the store reads both shapes wherever it compares an instant, so a message staged by an earlier version is still claimed, scheduled and swept correctly. **One thing does not carry over: the TTL index does not expire messages your deployment had already marked sent.** MongoDB's expiry monitor acts only on a date and skips the older shape silently. The retention sweep does remove them, so a deployment that runs it is unaffected; one relying on the TTL index alone retains those messages indefinitely. **This is the one item on this page to do AFTER your rollout completes, not before** — while an older instance is still running it keeps writing the older shape. See [MongoDB outbox timestamps change shape](./migration/mongodb-outbox-instant-format.md) for the count query and the in-place rewrite. |

| Cosmos DB, DynamoDB, Firestore, MongoDB authorization grants | Grants stored with no tenant were filed under a reserved literal that was part of the partition key or document id, so correcting one is a delete-and-reinsert rather than an update. **Rewrite or delete those grants before you upgrade** — see [Authorization grants require a tenant](./migration/authorization-tenant-required.md). Nothing fails at startup if you skip this; the affected grants simply read back carrying the literal `__null__` as their tenant on Cosmos DB, DynamoDB and Firestore, and a null tenant on MongoDB. Each provider stores grants in **two** containers — the guide names both. |

| MongoDB **compliance store**, Elasticsearch / OpenSearch / MongoDB **materialized views** | These now compose their document key through the shared tenant-scoped composer rather than each formatting its own. The previous form carried a **length prefix** on each term (`{tenant.Length}:{tenant}:…`) that the composer does not emit, so **every document written by an earlier version is addressed by a different key — this is not limited to unusual identifiers.** **Re-key or re-create these documents before you upgrade.** Nothing fails at startup if you skip this, and nothing is reported at run time either: the affected documents are simply never matched by a read. For a materialized view that means a rebuild from its source. **For the compliance store it means an erasure request or consent record reads as though it was never made** — do that store first. |

| **Projection state written by `10.0.0-alpha.13`** | That version could stamp a position onto projection state that does not hold it, so a read model can double-count or omit events while reporting a position saying otherwise. Most likely if you **ran an erasure recovery** or **added the position column with a default in the negative range**. **Rebuild the affected projections** — your events are intact; only the read model's claim about them is affected. See [known issues](./known-issues.md) |



### Global-stream reads stop at the first gap



This is the behavioural half of the event-store schema change above, and it needs a decision from you

even if you recreate the store.



A read of the global event stream now returns only the **contiguous run** starting after your position

and stops at the first missing position. Previously it returned whatever the query found, which is how a

subscriber could pass a slot while it was uncommitted and **permanently skip a committed event** — no

error, no retry, and nothing downstream ever learning.



**The trade is deliberate: a permanently absent position now stalls a subscriber instead of being

skipped past.** A stall is loud and recoverable; a skipped event is silent and is not. But it means a

store carrying holes — which older archival produced, because it DELETED rows — will stop a subscriber

rather than run past them. Archival now tombstones a row instead of deleting it, so a store provisioned

by the shipped create script cannot acquire a permanent hole.



**A rebuild now fails rather than reporting `Completed`** when it meets a gap, for the same reason.



`ReadByEventTypeAsync` is unchanged and passes through unfiltered: a type-filtered stream is sparse by

construction, so a gap there carries no information. The contiguous-read decorator is wired for **SQL

Server only**, deliberately — the skip it prevents depends on a non-atomic scan, which is a property of

SQL Server's locking `READ COMMITTED`; the other providers rest on gapless allocation alone.



See [Global-stream reads stop at gaps](./migration/global-stream-reads-stop-at-gaps.md).



### The tenant context no longer depends on registration order



A web host that called both `AddTenantContext()` and `AddHttpGrantAuthorization()` got whichever tenant context was registered **last**. In one of the two orders, the request principal's tenant claim was never read, and nothing reported it. `ITenantContext` now resolves to the highest-precedence context registered, in either order: the HTTP context when it is registered, which falls back to the ambient tenant outside a request. See [Which tenant context you get](./multi-tenancy.md#which-tenant-context-you-get).



The HTTP tenant context is now a **singleton**, not scoped. It never held per-request state, and as a scoped service it made the container refuse any singleton that depended on `ITenantContext` under scope validation. **No action is needed.**



### Activity-group grant sync is atomic, and four providers must say they accept the alternative



Synchronizing activity-group grants from a remote authority is a **full refresh**, and it now replaces a

set of grants in one step rather than deleting them and inserting the new ones. SQL Server, PostgreSQL and

the in-memory store do that in one transaction. Cosmos DB, DynamoDB, Firestore and MongoDB cannot, so a

host composed on one of those **fails at start-up** until it accepts the non-atomic sync explicitly:



```csharp

services.Configure<ActivityGroupSyncOptions>(o =>

    o.GrantSyncAtomicity = GrantSyncAtomicity.BestEffort);

```



**This affects you only if you call the `IActivityGroupService` sync methods** — nothing in the framework

calls them. The window `BestEffort` accepts is stated where the setting is documented: between the delete

and the last insert a reader observes a partial set and is denied access the snapshot confers, and a sync

that fails part-way leaves the set partial until the next one succeeds.



The same change makes an **empty per-user payload revoke** that user's activity-group grants rather than

being refused — an empty set for one user is a legitimate state, where an empty estate-wide payload is

still refused because it would revoke everyone's at once. It also carries two provider fixes: every SQL

Server grant operation failed with a syntax error because the table name was not delimited, and the

PostgreSQL activity-group grant insert addressed a differently-cased table from the one the reads use.

Both are fixed and neither needs action. See

[Activity-group grant sync is atomic](./migration/activity-group-grant-sync-atomicity.md).



### Message-context items are request-local, and propagation is now an explicit call

`MessageContext.Items` used to reach the far side on some paths and not others. An item could be staged
into the SQL Server outbox and replayed onto a broker header **under its key unchanged**, written into
message metadata, and projected onto a CloudEvent as an extension attribute — while the same item on a
different provider went nowhere. Which happened depended on your transport and your outbox provider, not
on anything in your code.

**`Items` is now request-local everywhere.** Nothing in this framework serializes, persists, transmits or
emits it. Values that must travel are marked, one call per value:

```csharp
context.SetPropagatedItem("order-region", "eu-west");   // travels, string-keyed and string-valued

foreach (var (key, value) in context.GetPropagatedItems())
{
    // the marked values, on either side of the boundary
}
```

This is the split `System.Diagnostics.Activity` already makes between `Tags` (local) and `Baggage`
(propagated), and it is two collections for the same reason: whether a write crosses a trust boundary is
decided by **which method you call**, not by how you spell a key — so a line of your own code tells you
where the value goes. There is deliberately **no option** that propagates `Items` wholesale, because a
switch would make the meaning of a write depend on deployment configuration.

Marked values are `string`, because a string is already its own wire form. Previously a non-string item
was rendered with `ToString()` on the way out, so a dictionary became its own type name and a live
`CloudEvent` became `"CloudNative.CloudEvents.CloudEvent"` — a loss that reported success.

**This also removes a provider divergence that silently lost data.** The staging factory took these
headers as an optional argument and **seven of the nine outbox stores never passed it**, so the same
consumer code carried a value through on some providers and dropped it on the rest, with nothing
downstream able to tell which had happened. The factory now carries marked values itself, for every
provider.

**What to check before upgrading:** if you relied on an item reaching another service, change that write
to `SetPropagatedItem` — the key is carried unchanged, so nothing else needs to move. If you did not,
nothing changes for you. Note the failure mode if you miss one: nothing throws, the value is simply
absent on the far side, so a reader that tolerates a missing key will silently see one.

`IMessageContext.Items` also now states the contract an implementation must keep — the same collection
instance on every call, for the life of the context. If you implement `IMessageContext` yourself and
return a fresh dictionary per call, that compiled before and still compiles, and it was always wrong:
several framework components write through one call and read back through another.

**Removed:** `IMessageContext.GetHeaders()` and `IMessageContext.GetAttributes()`. Both returned every
item whose key did not begin `__`, which is a propagation decision made by a naming convention — exactly
the thing this change removes. They were two names for one method and had no caller in this framework.
Use `GetPropagatedItems()` for the values a message carries.

### W3C baggage no longer flows into the message context unless you name the keys



Previously **every** baggage entry on the ambient activity was copied into `MessageContext.Items` — no allowlist, no limit on how many entries or how large. The runtime parses an inbound `baggage` header into that activity without being asked, so on any publicly reachable endpoint those keys and values are chosen by whoever made the request. They then rode every message that request produced: onto the wire for remote transports, and into the logs, telemetry and stores of every service downstream.



**The copy is now default-deny.** Nothing is propagated unless the application opts the key in:



```csharp

services.Configure<BaggagePropagationOptions>(o =>

{

    o.AllowedKeys.Add("tenant-hint");   // arrives as context.Items["baggage.tenant-hint"]

    o.MaxEntries = 8;                   // caps apply after the allowlist

    o.MaxValueLength = 256;             // an oversized value is dropped, never truncated

    o.MaxTotalLength = 1024;

});

```



**What to check before upgrading:** if any code reads `context.Items["baggage.…"]`, add that key to `AllowedKeys` or it will no longer be present. Nothing fails at startup — the item is simply absent, so a reader that tolerates a missing key will silently see one.



The allowlist and the caps address different problems and neither covers the other. The allowlist keeps caller-supplied values out of trusted sinks; the caps bound how much a **permitted** key can amplify, since one cheap request otherwise rides every downstream message. A value that exceeds a cap is dropped rather than trimmed, because a trimmed value is read downstream as though it were complete.



### A handler reads its context from the `HandleAsync` parameter

Every handler receives the context of the message it is handling as the `context` parameter of
`HandleAsync`. Nothing is published for it to find, and it needs no accessor, property or interface to
read it. See [the accessor entry above](#the-message-context-accessor-is-opt-in-and-a-follow-up-dispatch-names-its-parent)
for what changes if you relied on the ambient context.

`MessageContextHolder` is internal. If you read `MessageContextHolder.Current` anywhere, use the handler's
`context` parameter, or register `services.AddMessageContextAccessor()` and read
`IMessageContextAccessor.MessageContext`.

:::note If you read an earlier version of this entry

It said the dispatcher published the current message context for the duration of every handler, so that a
handler injecting `IOutboxWriter` worked without declaring a context and a
`DispatchAsync(message, cancellationToken)` inside a handler was always a child. Both now hold only on a
host that calls `services.AddMessageContextAccessor()`. On a default host `IOutboxWriter` takes the context
as a parameter, and a follow-up dispatch is a child when you pass `context.CreateChildContext()`.
:::

### A generic event type must declare a name on its definition



An event type that is generic — `EntityCreated<T>` and the like — now needs `[MessageName]` on the

open definition, and **an application that has one without it will not start**. The startup

validator names the offending type and the fix is one attribute.



This is a rule the framework already applied to every non-generic event; generics were exempt only

because, until now, declaring a name on them did not work. An attribute on an open definition is

inherited by every closed construction, so one declaration made `EntityCreated<Order>` and

`EntityCreated<Invoice>` claim the same name — and a name two types claim resolves to neither. The

exemption was correct while that was true.



It is no longer true. A closed generic now composes its own name from the declaration plus its type

arguments, following the convention `DataContractSerializer` has used since .NET 3.0 — the declared

name, the literal `Of`, then each argument's name. So `[MessageName("Ordering.EntityCreated")]` on

the definition yields `Ordering.EntityCreatedOfOrder` and `Ordering.EntityCreatedOfInvoice`:

distinct, stable across runs and machines, and carrying no assembly or version.



**These names are wire contract.** They are what a stored event is written under and read back by,

so choose the declared name once and do not change it afterwards.



One case is worth checking before you upgrade: a generic event base you never actually construct —

used only through named non-generic derivatives — will now stop your application from starting even

though nothing ever appends it. Give it a name, or mark it `abstract`, which is what it is.



### The legal-hold in-force queries take the instant you are asking about

**BREAKING.** The three in-force members of `ILegalHoldQueryStore` -- `GetActiveHoldsForDataSubjectAsync`,
`GetActiveHoldsForTenantAsync` and `ListActiveHoldsAsync` -- take a `DateTimeOffset asOf` before the
cancellation token. Pass the instant you are asking about; `DateTimeOffset.UtcNow` reproduces the previous
behaviour exactly.

A hold is in force at `asOf` when it was released at no point and had not lapsed by then. Those are two
independent facts and neither is a proxy for the other.

**Why this is worth changing a shipped signature.** *"The holds in force at `asOf`"* is decidable; *"the
holds in force at a time the store chooses"* is not -- so two correct implementations could disagree and
neither would be wrong. It also lets a caller that must read twice pin both reads to one instant: the
erasure gate reads subject-specific holds and tenant-wide holds and unions them, and while each read used
its own clock the two could straddle an expiry boundary, making the union a set that was never
simultaneously true. The framework already made this call for the neighbouring status record, for the same
reason -- a type cannot carry an injected clock, so a value derived from one is untestable at its boundary
and non-deterministic on every read.

That change left `ILegalHoldService` as it was. Its two check members have since gained a parameter of their
own: see [A legal-hold check takes the instant that lapse is judged against](#a-legal-hold-check-takes-the-instant-that-lapse-is-judged-against). `GetExpiredHoldsAsync` is also unchanged: it asks
the complementary question -- which holds have lapsed while still unreleased -- and keeps its own clock
deliberately.

### An erasure that was refused no longer reports itself as failed

**BREAKING, and it fixes an answer that was wrong.** `ErasureExecutionResult` gains a required
`Outcome` of the new `ErasureExecutionOutcome`, and `Success` becomes a derived read-only property.

**What was wrong.** The result carried one `Success` flag, so there was no way to say *refused* — and five
of the executor's seven unsuccessful returns were not failures. The one that matters: **an erasure
deferred by a legal hold was reported as a failure.** Nothing failed. The law required the data kept, the
framework correctly withheld the destruction, and only the answer was dishonest. The others were a request
that does not exist, one another executor already owns, and one whose status makes it ineligible.

**Why it also cost you behaviour, not just wording.** The scheduler treated every unsuccessful result as a
fault, so a refusal spent the request's retry budget — and at exhaustion wrote a terminal `Failed` that the
scheduler's own query never returns and no pass enumerates. A correct withholding became a permanent
non-erasure within `MaxRetryAttempts` poll intervals. The scheduler now reads `Outcome` and leaves a
refused request exactly as the executor left it.

| you were doing | now |
| --- | --- |
| reading `result.Success` | unchanged — it still means "ran and covered everything", and is `true` for exactly the same results as before |
| constructing a result with `Success = …` | set `Outcome = ErasureExecutionOutcome.…` instead; `Success` follows from it and is no longer settable |
| treating every `Success == false` as a failure | check `Outcome`: `Refused` means nothing was attempted and nothing destroyed, so retrying is not the remedy |

`Outcome` is `required`, so a consumer that constructs a result by object initializer gets a compile error
rather than a silently-defaulted value. `ErasureExecutionOutcome.NotDetermined` is the zero value
deliberately: an unassigned field reads as "nobody decided", never as a success.

### An aggregate declares its stream name, and its key formats with the invariant culture

**BREAKING.** An aggregate derived from `AggregateRoot<TKey>` no longer takes its stream name from its
class name: `AggregateType` returns the name declared with `[MessageName]`, and `AddRepository` refuses an
aggregate that declares none. A stream key is the id as a `string`, or formatted through `IFormattable`
with the invariant culture; `AddRepository` refuses a key type that is neither, so a
`record struct OrderId(Guid Value)` key must implement `IFormattable` instead of relying on its generated
`ToString()`.

**Your existing streams were written under the class name.** To keep reading them, declare the current
class name: `[MessageName("OrderAggregate")] public class OrderAggregate : AggregateRoot<Guid>`. An
aggregate that overrode `AggregateType` declares the same string with `[MessageName]` instead. A Guid,
integer or string key formats exactly as before. See [declared stream names](./event-sourcing/concepts.md#declared-stream-names).

### Every event reader applies the same upcasting

Async projections, materialized views, ephemeral projections, projection recovery and live subscriptions
previously folded the **stored** shape of an event while aggregates, rebuild and the global-stream host
folded the upcast one. With `AddUpcastingPipeline(u => u.EnableAutoUpcastOnReplay())`, every reader now
hands you the latest registered shape. **If you registered an upcaster and an async projection, rebuild that
projection**: its rows were folded from the old shape and handlers for the new shape never ran.
`EventSourcedRepositoryOptions.EnableAutoUpcast` is removed; `EnableAutoUpcastOnReplay()` is the one switch.
An upcaster that returns something other than a domain event now fails the read instead of letting the old
event through.

### Repository and rebuild behaviour that changed

- **A projection rebuild that cannot run now throws** instead of returning a completed task: a missing
  `IGlobalStreamQuery` or projection registration throws `InvalidOperationException`, and a projection built
  with the immutable builder throws `NotSupportedException` (in-place rebuild does not support it).
- **A save writes at most one snapshot.** When both a snapshot strategy and auto-snapshot thresholds are
  configured and the strategy decides to snapshot, the thresholds are not also evaluated.
- **`ExistsAsync` asks the store for the stream's highest version** where the store supports it (SQL Server,
  Postgres, in-memory) instead of loading the stream.
- **`SizeBasedSnapshotStrategy` measures the snapshot payload** rather than the JSON of the whole snapshot
  object, so a size threshold fires somewhat later, and the strategy no longer needs reflection.

### Signatures and namespaces that changed

Each of these fails your build where it applies, and the fix is the line named.

- **BREAKING: handler interfaces are in `Excalibur.Dispatch`.** `IActionHandler<T>`, `IActionHandler<T, TResult>`,
  `IEventHandler<T>`, `IDocumentHandler<T>`, the streaming and progress handler interfaces and `IInvocableHandler`
  moved from `Excalibur.Dispatch.Delivery`. Where a handler name no longer resolves, add `using Excalibur.Dispatch;`.
  See [handler and builder namespaces](./migration/handler-and-builder-namespaces.md).
- **BREAKING: provider extensions on framework builders are in `Microsoft.Extensions.DependencyInjection`.**
  `UsePostgres`, `UseSqlServer`, `UseCosmosDb`, `UseOracle`, `UseMongoDB`, `UseRedis`, `UseInMemory`,
  `UseElasticSearch`, `UseOpenSearch` on the event-sourcing, outbox, inbox, saga, CDC and materialized-view
  builders, and `UseDefaults` / `UseDeferred` on `IPipelineBuilder`, no longer need the provider's `using`. Delete
  `using Excalibur.Saga.Oracle.DependencyInjection;`, `using Excalibur.Saga.Postgres.DependencyInjection;` and
  `using Excalibur.Saga.SqlServer.DependencyInjection;`: those namespaces no longer exist.
- **BREAKING: `IAuthorizationService.AuthorizeAsync` takes a `ClaimsPrincipal`** in place of `object authContext`.
  An implementation changes that parameter to `ClaimsPrincipal principal`. See
  [Dispatch core authorization](./middleware/built-in.md#dispatch-core-authorization).
- **BREAKING: `ILeaderProcessingGate` gains `RelinquishAsync(CancellationToken)`.** The outbox calls it when the
  fence refuses the gate's token, so the next acquisition mints a new one. A custom gate implements it by giving
  up the tenure it holds.
- **BREAKING: `ISnapshotManager.GetLatestSnapshotAsync(aggregateId, aggregateType, cancellationToken)`** replaces
  `GetLatestSnapshotAsync(streamId, cancellationToken)`. Pass the aggregate type you load.
- **BREAKING: `Grant.IsActive()` and `Grant.IsExpired()` take the instant you are asking about:**
  `grant.IsActive(timeProvider.GetUtcNow())`. The Compliance and A3 services that decide expiry
  (`ConsentService`, `AesGcmEncryptionProvider`, `InMemoryKeyManagementProvider`, `LegalHoldService`,
  `KeyEscrowBackupService`, `ProcessingRestrictionService`, `GrantRepository` and others) take an optional
  `TimeProvider`; source that constructs them compiles unchanged, but rebuild. A persisted grant that has expired
  now loads and reports itself expired instead of throwing.
- **`MessageDisposition.InFlightElsewhere` is a new member.** A `switch` over `MessageDisposition` handles it; see
  the inbox entry under [Changed defaults](#changed-defaults).
- **BREAKING: the MongoDB CDC stale-position codes are corrected.** `MongoDbStalePositionDetector.ChangeStreamHistoryLost`
  is `286` (was `136`), `ChangeStreamFatalError` is `280` (was `286`), `CappedPositionLost` is new at `136`, and
  `StaleShardVersion` is removed (`133` is a transient routing fault, not a stale position). Code comparing
  against the constants by name recompiles to the correct values; code comparing literals needs updating.
- **`AddHandlersFromAssembly(Assembly, ...)` on the dispatch builder carries `[RequiresUnreferencedCode]`**, and
  analyzer `DISP007` warns where a trimmed or Native AOT project scans assemblies for handlers. Replace the call
  with the generated `AddDiscoveredHandlers()`, or `UseSourceGeneration(context)` below; the warning ships with a
  code fix. A build that treats warnings as errors fails until you do.
- **Handler analyzers now see the shipped handler interfaces.** They looked the interfaces up by names that did
  not exist, so they reported nothing. `DISP001` (Warning) now reports an open generic handler class, which
  `AddDiscoveredHandlers()` cannot register; a closed handler is never reported, with or without
  `[AutoRegister]`. `DISP005` (Warning, unsealed handler) now also covers the streaming and progress handler
  interfaces. `DISP002` and `DISP004` are retired and no longer reported: the first advised `[AutoRegister]` for
  discovery the generator does without it, and the second duplicated `DISP005` or advised a return type the
  handler interface does not allow. A build that treats warnings as errors fails on an unsealed handler or an open
  generic one until you fix it.
- **`ISnapshotStrategy.ShouldCreateSnapshot` no longer carries `[RequiresUnreferencedCode]`.** Remove the attribute
  from your own implementation if you copied it, or the trim analyzer reports the mismatch.
- **The generated `PrecompiledHandlerRegistry` and `PrecompiledHandlerMetadata`, and the interceptor generators,
  are no longer emitted.** Nothing in the framework called them. Code in your own assembly that called
  `RegisterAll`, `ResolveHandlerType` or `CreateHandler` stops compiling; register handlers with
  `AddDiscoveredHandlers()`.
- **New: `dispatch.UseSourceGeneration(MyJsonContext.Default)`** is generated beside `AddDiscoveredHandlers()` and
  states the whole source-generation relationship in one call: the discovered handlers, the source-generated event
  serializer, every `IDomainEvent` the context declares with `[JsonSerializable]`, and the same context as the
  type-info resolver the event encoder uses. It replaces
  `AddDiscoveredHandlers()` + `AddAotEventSerializer(...)` + one `AddEventTypes<T>()` per event.
  See [Native AOT](./advanced/native-aot.md).
- **The `TenantIdentityMiddleware` and `AuthenticationMiddleware` constructors changed.** This matters only if you
  construct them yourself; the registrations supply the new parameters.

### Removed APIs



| Removed | Use instead |

| --- | --- |

| `UseDispatch(...)` | [`AddDispatch(...)`](./handlers.md) — identical behaviour. `Add*` registers services, `Use*` is reserved for pipeline ordering, matching the Microsoft convention |

| `Kind` on `CommandBase`, `JobBase`, `NotificationBase`, `QueryBase<TResponse>`, `MemoryMessage`, `CloudEventMessage`, `GenericDispatchMessage`, `TimerInfo` | a type check — `message is IDispatchEvent` rather than `message.Kind == MessageKinds.Event` |

| `AggregateId` and `Version` on `IDomainEvent` / `DomainEvent` | the aggregate id is an explicit parameter to `AppendAsync`/`LoadAsync`; the version is assigned by the store and surfaced on `HistoricEvent.Version` / `StoredEvent.Version`. Delete any `public override string AggregateId => …` from your event records — there is nothing left to override. See [domain events](./event-sourcing/domain-events.md) |

| `EventType` on `IDomainEvent` / `DomainEvent`, and `EventBuilder.WithEventType(...)` / `TestDomainEvent.EventType` in the testing package | the required `[MessageName]` attribute. Delete any `public override string EventType => …` from your event records and put the name in the attribute instead; where you set a name in a test builder, declare it on the test event type. See [stable message names](./event-sourcing/domain-events.md#stable-message-names) |

| `IOutboxBulkCleanup.BulkCleanupFailedMessagesAsync` | the dead-letter and retry paths. Bulk-deleting failed messages discarded records that still needed inspection. `BulkCleanupAllTenantsSentMessagesAsync` is unchanged |

| `TransportDeliveryStatistics.SendingCount` (always `0`) | `OutboxStatistics.SendingMessageCount`, derived from active leases |
| The `fencingTokenProvider` parameter of the `MongoDbLeaderElection` constructor | nothing — the election assigns the token from its own lock document in the claiming write. `MongoDbFencingTokenProvider` is now a reader (`IFencingTokenProvider`) and is not an `IFencingTokenIssuer` |

| `PayloadTypeInfoResolver` on `CloudEventOptions` | the `AddCloudEvents(resolver, configure)` overload, which is the only place the resolver can take effect. **Setting the property did nothing**: the serializer is constructed when the registration runs and the `configure` callback runs after it, so a resolver assigned there could never reach the formatter -- a consumer who set it for a Native AOT publish got reflection anyway, with no warning. It was never read by any code. The same-named property on `WorkflowOptions` is unaffected and still works |

| `BlockingHold` on `ErasureStatus` | re-read the legal-hold store for the request's own recorded tenant. The property was never populated by any store, so it read `null` on every row forever — and populating it would not have helped: a hold carried on the row is stale by construction at the moment a worker acts on it, because the hold may have changed since the page was read. **Delete the member from any object initializer**; the same-named property on `ErasureResult` is unaffected and still carries the hold that blocked a request |

| `AutoFulfill` on the subject-access options | `FulfillRequestAsync(...)`. The option marked a request `Fulfilled` without anything having been exported, so the status recorded an act nobody performed. It is **removed rather than obsoleted** — setting it no longer compiles, which is deliberate: a silent repair would have left the status meaning something different with no signal. A request is now always created `Pending`, and only an explicit call moves it |

| `IRabbitMqStreamConsumer`, `RabbitMqStreamOptions`, `StreamOffset`, `AddRabbitMqStreamQueues` | the standard RabbitMQ queue transport. These registered no working consumer — if you referenced them, they were non-functional |

| `AddComplianceEncryption<TKeyManagement>(...)`, `AddComplianceEncryptionWithRotation(...)` | one fluent builder: `AddComplianceEncryption(e => e.WithInMemoryKeyManagement().WithEncryption().WithKeyRotation())` |

| `KeyedTenantPartition.FromContext(ITenantContext?)` and `TenantScope.FromContext(ITenantContext?)` — the null-accepting overloads | the non-nullable `FromContext(ITenantContext)`. If your context is optional, choose the fallback yourself: `ctx is null ? KeyedTenantPartition.Untenanted : KeyedTenantPartition.FromContext(ctx)`. The old form silently turned *"no context was wired"* into *"this row has no tenant"* — see [multi-tenancy](./multi-tenancy.md#keyed-stores-always-bind-a-tenant-term) |

| `DispatchHealthCheckOptions.IncludeSaga` | nothing — it referenced a deleted service |

| `IDirectLocalDispatcher`, and both `DispatchLocalAsync` overloads | `IDispatcher.DispatchAsync` — no cast, nothing to opt into. The local fast path still exists; it is internal and selected automatically. This API was removed because it bypassed middleware **unconditionally** — its eligibility check asked whether the invoker was concrete and whether retries were off, never whether middleware was registered, so validation, authorization and telemetry were skipped for consumers who had registered them. It was also slower than the path it optimised, so nothing is given up by moving. See [migrating off IDirectLocalDispatcher](./performance/ultra-local-dispatch.md) |

| `MessageContextHolder` (now `internal`) | a handler uses the `context` parameter of `HandleAsync`; a service that cannot be handed the context injects `IMessageContextAccessor`, which the host registers with `services.AddMessageContextAccessor()`. The dispatcher publishes an ambient context only on a host that registered it — see [how `DispatchAsync` behaves by context](./handlers.md#how-dispatchasync-behaves-by-context) |

| `ISagaReminder` (now `internal`) | `ISagaBuilder` extensions — `.WithReminders()` |

| `ISagaOutboxMediator`, `SagaOutboxOptions`, `.WithOutbox()` | nothing — saga messages are dispatched after the state commit and are not part of it, so an outbox at that seam could not have made them durable |

| `ISagaStateMigrator<TFrom,TTo>`, `SagaVersionAttribute` | nothing — no migrator was ever implemented, and the interface was `internal` so a consumer could not write one |

| `WithOrchestration()` | `WithCoordination()` — the saga model is event-driven coordination, not step-based orchestration |

| Elastic/OpenSearch SDK types on index-management models | `JsonElement?` — serialize SDK objects first: `SettingsJson = JsonSerializer.SerializeToElement(new IndexSettings())` |

| `ITenantResolver`, `DefaultTenantResolver`, `TenantContextHolder.TenantIdItemKey` | the ambient tenant scope — `TenantContextHolder.BeginScope(tenantId)`, read back through `ITenantContext`. **The removed resolver never resolved a tenant**: the default read a message-context item nothing in the framework ever wrote, so it returned `TenantContextOptions.DefaultTenantId` for every message, and a resolver you registered yourself was never called at all. If you registered one, any tenant scoping you believed it was doing was not happening — check the code that depended on it. Authorize the tenant before scoping to it. See [multi-tenancy](./multi-tenancy.md) |

| `IPersistenceProviderFactory`, `PersistenceProviderFactory`, `IConfigurableProvider`, `PersistenceProviderOptions`, `PersistenceProviderType`, `IPersistenceConfiguration`, `PersistenceConfiguration`, `IPersistenceHealthCheck`, and the `AddPersistence(...)` overloads taking a configuration callback or an `IConfiguration` | keyed dependency injection — `GetRequiredKeyedService<IPersistenceProvider>(key)` or `[FromKeyedServices(key)]`, where `key` is the fixed key the provider's package registers (`"sqlserver"`, `"postgres"`, `"inmemory"`). The non-keyed `IPersistenceProvider` still resolves and still forwards to `"default"`, so a single-provider host needs no change. `AddPersistenceHealthCheck` now takes the keyed-DI key — the parameter is renamed to `providerKey`. **Also check your configuration** — see [configuration that stops being read](#configuration-that-stops-being-read) |

| `ISoDEvaluator.EvaluateHypotheticalAsync(userId, proposedScope, proposedGrantType, proposedTenantId, ct)` as an interface member | the interface member `EvaluateHypotheticalAsync(userId, IReadOnlyList<SoDProposedGrant> proposedGrants, string? replacedGrantType, ct)`, which evaluates a set of proposed grants together (a replacement snapshot holding both sides of a policy pair is a conflict). Callers keep the single-grant call unchanged: it is now the extension `SoDEvaluatorExtensions.EvaluateHypotheticalAsync`, a set of one. **A custom `ISoDEvaluator` must implement the new member**; pass `replacedGrantType` when the proposals replace the user's grants of that type, so those grants are left out of the evaluation. The default evaluator now also counts a user's existing activity-group grants toward Activity-scoped policies, as it already counted proposed ones, so detective scans and reports can show conflicts they previously missed |

| The null-accepting authorization grant tenant — `Grant.TenantId`, `IActivityGroupGrantStore.InsertActivityGroupGrantAsync`, `IActivityGroupStore.CreateActivityGroupAsync` | the same members taking a non-nullable `string`. Constructing a grant without a tenant is now a compile error; supply the tenant, or the explicit untenanted value if the grant genuinely spans tenants. A payload or provisioning request omitting the tenant is rejected rather than filed under a sentinel. **If you already stored grants with no tenant, they need backfilling before you upgrade** — see [Authorization grants require a tenant](./migration/authorization-tenant-required.md) |

| `IInboxStoreAdmin.CleanupAsync` | `CleanupAllTenantsProcessedEntriesAsync`. **Read the note below before you rename this one** — it deletes across every tenant and always did |

| `IInboxStoreAdmin.GetAllEntriesAsync` | `GetAllTenantsEntriesAsync` — returns full entries, payloads included, for every tenant |

| `IInboxStoreAdmin.GetStatisticsAsync` | `GetAllTenantsStatisticsAsync` |

| `IOutboxStoreAdmin.GetStatisticsAsync` | `GetAllTenantsStatisticsAsync` |

| `IOutboxStoreAdmin.GetFailedMessagesAsync` | `GetAllTenantsFailedMessagesAsync` |

| `IOutboxStoreAdmin.GetScheduledMessagesAsync` | `GetAllTenantsScheduledMessagesAsync` |

| The long-parameter-list constructors on `EventSourcedRepository<TAggregate>` and `EventSourcedRepository<TAggregate, TKey>` — the ones taking `IOptions<UpcastingOptions>`, `IOptions<SnapshotUpgradingOptions>` and `OutboxStagingStrategy` as separate parameters | the constructor taking a single `IOptions<EventSourcedRepositoryOptions>`, which carries all three settings (`EnableAutoUpcast`, `EnableAutoSnapshotUpgrade` / `TargetSnapshotVersion`, `OutboxStagingStrategy`). **Only affects hand-construction** — the registration extensions already used the options constructor, so resolving `IEventSourcedRepository<...>` from dependency injection needs no change |

| `.Inline()` on `IProjectionBuilder<T>` / `IImmutableProjectionBuilder<T>`, and `ProjectionMode.Inline` | `.Async()` plus `EnableProjectionProcessing()`, and `IProjectionSessionReader` for a read that must observe its own write. **Removed rather than obsoleted**, because the guarantee it advertised was not the one it delivered: an inline projection was a second uncoordinated writer of the projection row, so two concurrent saves keyed to one row both folded it and the last write won — both saves reported success while the losing fold's events stayed durable in the event store and permanently absent from the read model, with nothing downstream ever learning. A deprecation would have left that reachable while reading as supported. See [Projections are applied by the projection host](./migration/projections-are-applied-by-the-host.md) |

| `IVersionedProjectionStore<T>` and `VersionedProjection<T>` | nothing — no projection store ever implemented the interface, so the documented `store is IVersionedProjectionStore<T>` test never matched and the two versioned methods were unreachable. **If you wrote that test, the branch never ran** — delete it, and check whether code behind it was silently skipped. Optimistic concurrency on a projection read path is not offered in its place: projections are engine-owned, and the engine is the sole writer during event processing. If you edit a projection outside event processing and need a concurrency check, keep a version field on the projection itself and write conditionally through your provider's own client |

| `IDynamoDbRepositoryBaseQuery<TDocument>.ScanAsync` returning `IReadOnlyList<TDocument>` | the same method returning `CloudQueryResult<TDocument>` — `.Documents` holds the page, and `.ContinuationToken` is non-`null` when DynamoDB stopped before the end of the table. **A scan reads a bounded amount of the table, and the old return type had nowhere to say so**, so a caller processed whatever fell in the first response with no way to learn that more matched. To read everything, loop while the token is non-`null`, deserializing it into `ScanRequest.ExclusiveStartKey`; to keep the old single-page behaviour, use `.Documents` and ignore the token. The method still issues exactly one request — it reports the continuation rather than draining, because you supply the `ScanRequest` and therefore own `Limit` and `ExclusiveStartKey`. **If you discard the return value this still compiles**, so check every call site rather than trusting the build |

| `CosmosDbCdcOptions.PartitionKeyValues` | filter in your handler on `CosmosDbDataChangeEvent.PartitionKey`, which carries the partition-key value of each change (set `PartitionKeyPath` to the path you partition by, and read `PartitionKeyKind` alongside it to tell a numeric key from a string one). There is no framework option in its place: the Cosmos change feed distributes work over **feed ranges** and offers no server-side filter by partition-key value, so any option here would read the whole feed and discard — the same work your handler does, while implying a throughput saving it could not deliver |

| `IEventSourcedRepository.DeleteAsync` (always threw) and `EventSourcedRepository.DeleteAsync` | raise an event that ends the aggregate's life (see [soft delete](./event-sourcing/repositories.md#soft-delete)); use erasure for personal data. `IGrantRepository.DeleteAsync` is unchanged |

| `IAggregateRoot.ApplyEvent`; `AggregateRoot.ApplyEvent` is now `protected` | invoke the aggregate's behaviour, which raises an event. Replay through `LoadFromHistory` is unchanged |

| `EventSourcedRepositoryOptions.EnableAutoUpcast` | `AddUpcastingPipeline(u => u.EnableAutoUpcastOnReplay())`, the one switch every reader honours |

| `EventVersionManager`, `EventUpgrader<TFrom, TTo>`, `IEventUpgrader` (`Excalibur.EventSourcing`), `JsonEventTransformer`, `JsonTransformRule`, `JsonTransformRuleBuilder`, `JsonTransformOperation`, and `Excalibur.Dispatch.IEventUpgrader<TFrom, TTo>` | `IMessageUpcaster<TOld, TNew>` registered with `AddUpcastingPipeline`. The removed types were never applied when events were read |

| `ICloudNativeEventStore`, `ICloudNativeEventStoreInfo`, and the public `CloudEventLoadResult`, `CloudAppendResult` and `CloudAppendOutcome` (`Excalibur.Data.CloudNative`); the partition-key `LoadAsync`, `LoadFromVersionAsync`, `AppendAsync` and `GetCurrentVersionAsync` members of `CosmosDbEventStore`, `DynamoDbEventStore` and `FirestoreEventStore` | `IEventStore` — the one store contract every provider registers, which the telemetry, encryption, tenant-scoping and erasure decorators apply to. The change feed stays, as `ICloudNativeEventStoreChangeFeed` resolved through `IEventStore.GetService`; it does not drive projections, and enabling async projection processing over these stores is refused at startup |

| The `ISerializer internalSerializer` parameter of the `SqlServerEventStore`, `PostgresEventStore` and `MongoDbEventStore` constructors (and `SqlServerEventStore.CreateWithOwnedPrimaryConnectionFactory`), and the two constructors that took only it | the same constructor without it; pass `payloadSerializer` or `eventSerializer` as before. The parameter wrote events in a binary envelope that no reader decoded, so a store built with it wrote events it could not read back |
| `UseTraceSampling(...)`, `ITraceSampler`, `TraceSampler`, `TraceSamplerOptions`, `SamplingStrategy` (`Excalibur.Dispatch.Observability.Sampling`) | the OpenTelemetry SDK sampler: `.SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(0.1)))` on the tracer provider. **The removed sampler sampled nothing**: the decision it wrote was read by nothing, so every span was recorded. See [sampling](./observability/index.md#sampling) |
| `UseW3CTraceContext()` | `UseTracing()`, which now continues an inbound `traceparent` (and `tracestate`) itself. A consumed message produces one consumer span instead of two |
| `DispatchMetrics()` and `DispatchMetrics(IDispatchTelemetryProvider)`, and `DispatchMetrics.Dispose()` | `DispatchMetrics(IMeterFactory)`, registered by `AddDispatchMetricsInstrumentation()`. The meter belongs to the container's `IMeterFactory`. Resolving `DispatchMetrics` on a host that registered both metrics and telemetry used to throw on the ambiguous constructors |



**`.Inline()` is back, and the table row above is history rather than current state.** A later
pre-release restored `.Inline()` on both projection builders, with the ordered, durable behaviour it
had always advertised: events commit first, then the save waits within a configured bound for the
read model to reach the committed position. The reasons the row gives for removing the old path are
still the reasons that path was wrong — it was a second uncoordinated writer with no global position
— and they are exactly what the restored one fixes. **If you migrated to `.Async()` plus hand-written
drains because `.Inline()` was unavailable, you can undo that work.** See
[Inline projection migration](migration/projections-are-applied-by-the-host.md) for what it now
guarantees, the two registrations it refuses to start without, and why the host must be disposed
asynchronously.

**About those six renames.** Estate-wide operations here are reached by *name*, never by passing a wildcard tenant value — a name cannot be arrived at accidentally from a value that flowed in from somewhere else, and a wildcard can. These six did not follow that rule, so code holding one tenant's context could call them and reach every tenant with nothing at the call site to say so. **The scope did not change in this release; only the name did.** Renaming the call is the entire migration — no signature, argument, return type, or behaviour changed, and the compiler finds every site.



`CleanupAsync` is the one worth a second look. It is an unbounded delete of processed entries older than a cutoff, with no tenant term in any provider. If you call it per tenant believing it sweeps only that tenant, it has been sweeping the whole estate on every call — so check the schedule you run it on, not just the call site. If any renamed call turns out to be one you did *not* want estate-wide, the rename surfaced an existing defect rather than creating one.



### Configuration that stops being read

- **BREAKING: every pipeline extension is now declared in `Microsoft.Extensions.DependencyInjection`.** `UseOutbox`, `UseInbox`, `UseLogging`, `UseAuthorization`, `UseCircuitBreaker`, `UseRetry`, `UseTimeout`, `UseTransaction`, `UseValidation`, `UseBatching`, `UseCloudEvents` and the rest previously sat in eleven different namespaces, none of them the one `IDispatchBuilder` is declared in -- so calling one meant importing a namespace you could not derive from the call site, and the method did not appear in IntelliSense until you had. That became sharp when `UseOutbox()` was made **required** for a host with an outbox store: a mandatory call you cannot discover. They now live where `AddDispatch` itself lives, which the Web SDK imports implicitly, so `services.AddDispatch(d => d.UseOutbox())` compiles with no using directive at all. The transports and stores (`UseKafka`, `UseRabbitMQ`, `UseSqlServerOutboxStore`, ...) were already there and are unchanged. **What breaks:** code that names one of these classes by its full type name, and nothing else -- a plain `using` of the old namespace still compiles, it is simply no longer needed. The same rule now holds by construction: a test enumerates every extension on the builder and fails if one is declared anywhere else.



The removals above fail your build. This one does not — it lives in `appsettings.json`, where nothing checks it.



**Check your `appsettings.json` for a `Persistence:Providers` section.** If you have one, delete it — and first confirm the settings in it are also set through each provider's own `Add…` extension. Nothing in that section has ever reached a provider, including `ConnectionString`. Your providers have been running on their own configuration; removing the section changes no behaviour, but it may reveal a setting you believed was applied and never was.



### Changed defaults



Each of these changes behaviour without changing an API, so a build that still compiles can still behave differently.



- **SUPERSEDED, and the correction matters because the two statements are opposites.** An earlier release note here said outbox staging ran on the default pipeline and that “registering an outbox store is now sufficient; `UseOutbox()` is no longer required to get staging.” **That is no longer true.** The default pipeline profile is now EMPTY — `AddDispatch()` seats no behavioural middleware at all — so a host that registers an `IOutboxStore` and never calls `UseOutbox()` has no staging stage, and a handler writing through `IOutboxWriter` throws at dispatch. **If you registered an outbox store on the strength of the superseded note, add `UseOutbox()`.** See [the default pipeline is empty](./migration/default-pipeline-is-empty.md), which lists every affected shape. The superseded sentence is quoted here rather than deleted so anyone who acted on it recognises it.

- **An outbox under a leader election must now fence the completion path, not just the mark-sent transition.** Fencing previously required only that the store guard the mark-sent write. The transitions a *failed* delivery takes — recording the failure with its backoff, and dead-lettering — were guarded by store capability rather than by the tenure token, and fell through to an unfenced write when the capability was absent. No race was required: a store without it wrote unfenced every time. **A superseded leader could therefore dead-letter a message the live leader then delivered successfully, leaving it both delivered and sitting unreplayed in the dead-letter queue — so an operator draining that queue re-executes work that already succeeded.** Startup now refuses when a leader election is configured and the store cannot fence the completion path. **PostgreSQL, SQL Server and Oracle all fence it**; the cloud-native and search-backed stores have no atomic high-water primitive and cannot. If you run a leader election on one of those, either move the outbox to a store that fences it, or call `AsSingleWriter()` to state that exactly one process drains this outbox and take the single-active-writer guarantee yourself — the same explicit opt-out those stores have always required. **Hosts with no leader election, and hosts already calling `AsSingleWriter()`, are unaffected.**

- **Starting scheduled delivery on the in-memory schedule store is refused at startup.** The compositions that start the scheduler runtime — `AddTimeAwareScheduling`, `AddAdaptiveTimeAwareScheduling`, `AddLightweightTimeAwareScheduling`, `AddThroughputTimeAwareScheduling` — now install a durability gate, so a host backed by the volatile store fails at boot instead of silently forgetting pending schedules on restart. Register a durable store with `AddDurableScheduleStore<T>()`, or accept the volatile one for development and test hosts with `ScheduleDurabilityOptions.AllowVolatileScheduleStore = true`. **Composing scheduling alone with `AddDispatchScheduling` is unaffected and stays gate-free** — the refusal belongs where deliveries start being owed. See [scheduled delivery durability](./core-concepts/configuration-advanced.md#advertised-capabilities-are-wired-or-fail-loud).

- **A durable schedule store registration now wins regardless of composition order.** `AddDurableScheduleStore` registered with `TryAdd`, so composing scheduling first made it a silent no-op while the durability attestation was still emitted — a host that asked for a durable store passed the gate and ran on the volatile one. If you register both, confirm which store you are on.

- **Windows FIPS status is read from the host policy.** Detection previously read a runtime property that .NET Core and later pin to `false`, so every Windows host reported *not FIPS compliant* — including one genuinely running under FIPS policy, and this result feeds a SOC 2 encryption control validator. **Evidence generated on a Windows host you believe is FIPS-enabled should be re-generated.** An unreadable policy is now distinguished from a disabled one: it reports not-enabled with validation details stating compliance is *unconfirmed*. See [FIPS 140-2 compliance](./security/encryption-architecture.md#fips-140-2-compliance).

- **The OpenSearch projection store uses an `IOpenSearchClient` you registered.** `AddOpenSearchProjectionStore` built a client from `NodeUri` unconditionally, so a registered client was ignored and the store quietly addressed the default local node. It now prefers a registered client and falls back to `NodeUri` only when none exists. See [OpenSearch](./data-providers/opensearch.md#client-registration).

- **An audit query filtering on an encrypted field is refused instead of returning nothing.** If you enable `UseAuditLogEncryption()`, `ActorId` and `IpAddress` are encrypted by default, and the cipher is randomized — two records holding the same actor id hold different ciphertext, so no equality comparison can find either. `QueryAsync` and `CountAsync` now throw `NotSupportedException` naming the field and the option, rather than returning an empty list or a zero that reads as *"this actor did nothing"* while the records sit present and unmatchable. **This means that with encryption on, actor-scoped and address-scoped audit queries are gone, not degraded.** Set `AuditEncryptionOptions.EncryptActorId = false` (or `EncryptIpAddress = false`) to store that field in the clear and keep it searchable. `EncryptReason` and `EncryptUserAgent` cost you nothing — there is no query filter over either. See [audit logging → encryption and querying](./compliance/audit-logging.md#encryption-costs-you-the-ability-to-query-by-that-field).

- **Compliance stores verify their schema instead of creating it.** `AutoCreateSchema` now defaults to `false` for the erasure, legal-hold, and data-inventory stores on SQL Server and PostgreSQL — they fail fast when tables are missing, matching an application identity that holds no DDL rights. The setting is **per store**, so set it on each one you want to keep provisioning. See [GDPR erasure → database schema](./compliance/gdpr-erasure.md#database-schema).

- **A cached value is reconstructed as the response type your message declares.** The caching middleware used to resolve the type name carried on the cache entry against every loaded assembly and deserialize into whatever it found — an entry in a shared cache could name any type in the host and have the serializer construct it. It now reconstructs the value as the `IDispatchAction<TResponse>` type the requesting message declares, which needs no reflection and nothing trimming can remove. A stored type name that is **not** the declared response type is no longer resolved, so a **polymorphic** value stored as a concrete type under an interface or abstract response type is not served and the dispatch falls through to the handler. Restore the scan with `CacheOptions.AllowCachedTypeAssemblyScan = true`; it needs reflection, so it has no effect in a trimmed or Native AOT application. See [Discovery is declared, not ambient](./migration/cached-and-streaming-discovery-is-declared.md).

- **The streaming-handler health check reports registrations, not compiled-in types.** `AddStreamingHandlerHealthCheck` documented Healthy as "at least one streaming handler is registered and resolvable" and in fact scanned loaded assemblies for handler **types** — so a deployment that referenced the assembly and registered nothing reported Healthy, and a trimmed deployment that registered handlers correctly could report none. Healthy now means it resolved a registered `IStreamingDocumentHandler<TDocument, TOutput>` through the service provider, in any registration order. **A deployment that registers no streaming handler now reports Degraded**, which was previously unreachable whenever any handler type happened to be compiled in. `AddStreamingHandlerHealthCheck(allowAssemblyScan: true)` additionally reports present-but-unregistered types, as Degraded with a count.

- **Event-type assembly scanning is opt-in.** `JsonEventSerializer` no longer scans loaded assemblies to resolve an unregistered event type; an unknown name throws `UnknownEventTypeException` rather than being resolved by an unbounded reflection scan that could land on an attacker-chosen type. Types registered with `AddEventTypes<T>()` are unaffected. Restore the old behaviour with `new JsonEventSerializer(allowAssemblyScan: true)`.

- **Retry classifies failed *results*.** `RetryMiddleware` retries a failed `IMessageResult` only when its RFC 7807 status is transient (`408`, `429`, `5xx`). Previously it retried *every* non-success result, re-running non-idempotent handlers on permanent client errors. A failed result with no `ProblemDetails`/`Status` is treated as permanent. **Exception-based retry is unchanged.** See [retry middleware](./middleware/built-in.md#retry-middleware).

- **`AddDefaultDispatchPipelines()` builds clean out of the box** — it declares no security middleware as `Required`. For a host that refuses to start without authentication, authorization, and validation registered, call **`AddStrictDispatchPipelines()`**.

- **MessagePack deserializes untrusted input safely** — `MessagePackSecurity.UntrustedData` by default, and System.Text.Json enforces a bounded depth.

- **The HashiCorp Vault credential store is no longer registered by default.** `AddSecureCredentialManagement` registers `EnvironmentVariableCredentialStore`, and wires Vault only when `Vault:Url` is configured. Cloud stores move to `AddDispatchSecurityAzure(...)` / `AddDispatchSecurityAws(...)`. **Use `https` for any non-loopback Vault URL** — a plaintext endpoint transmits your token in the clear.

- **Serializers fail loud rather than returning null.** `DispatchJsonSerializer` throws `SerializationException` on an empty payload and on a `null` result for a non-nullable type; write-path failures are wrapped rather than escaping as raw provider exceptions. Claim-check payloads serialize with the framework camelCase policy by default — see [claim check](./patterns/claim-check.md#payload-serialization) and [MessagePack](./middleware/serialization-providers.md#messagepack).

- **The claim-check serializer reports its own media type, not the base serializer's.** `ClaimCheckMessageSerializer.ContentType` returned whatever the base serializer reported — `application/json` in a default host — while every payload it writes is prefixed with a one-byte frame tag. Those bytes are not JSON: a JSON reader fails at byte zero. **This only matters if you registered this serializer for ASP.NET content negotiation**, where it labelled framed bytes as JSON on the way out and read ordinary JSON as an unrecognised frame on the way in. It now reports `application/vnd.excalibur.claimcheck`. The content type recorded in the claim-check store's own metadata is unchanged and still describes the stored payload, which is genuinely the base format — the frame tag is added only to the bytes handed to the transport. If you match on this value, update the comparison; nothing else about the framing changed.

- **`AppendResult.FirstEventPosition` is `long?`** — `null` for stores with no global sequence, instead of an ambiguous sentinel.

- **A legal hold carries a concurrency token, and a compliance database provisioned before it fails closed at startup.** `LegalHold.Version` is a portable `int` the store owns, and `UpdateHoldAsync` applies a write only while the stored record still carries the version the caller read — closing a lost update in which a hold extended between a sweep's read and its write was released anyway, destroying records a court order says to keep. **`UpdateHoldAsync`'s signature has not changed**, so a custom `ILegalHoldStore` still compiles and keeps the lost update silently unless you implement the compare-and-set. There are now three outcomes: `true`, `false` (no such hold, or another tenant's), and `LegalHoldConcurrencyException` (it moved under you — re-read and re-decide, never re-apply with a refreshed version). **Both shipped create scripts carry the column, but no `ALTER` ships and `AutoCreateSchema` will not repair an existing table** — the store names the missing column at startup and refuses to run. See [a legal hold carries a concurrency token](./migration/legal-hold-concurrency-token.md).

- **Saving an aggregate whose events were erased now throws `ErasedStreamRepublicationException` instead of republishing them.** Where an append committed, its acknowledgement was lost, an erasure destroyed the events, and the caller retried the save holding the same in-memory aggregate, the repository used to stage those payloads to the outbox and hand them to the post-commit notification handlers — publishing an erased subject's own data after the erasure certificate had been issued. It now refuses. **Catching it means the append landed and the stream has been erased since**; nothing was staged and nothing was notified, so there is nothing to compensate — discard the in-memory instance and reload, because retrying the same one throws again. The exception carries no aggregate, subject or payload by design. **Cost on the ordinary path is zero**: the check runs only where an append was recognised rather than written, and returns immediately on a store chain that does not present `IEventStoreErasure`. See [GDPR erasure](./compliance/gdpr-erasure.md#saving-an-aggregate-whose-events-were-erased-erasedstreamrepublicationexception).

- **An append result states its outcome, and `NextExpectedVersion` is `long?`.** `AppendResult.Outcome` reports one of `Committed`, `AlreadyCommitted`, `ConcurrencyConflict` or `Failed`, so a recognised retry is no longer indistinguishable from a fresh write. **`Success` is unchanged** — true for `Committed` and `AlreadyCommitted` alike, so a host that only asks *did it work* needs no change. **What breaks is a `long` receiving `NextExpectedVersion`**, which is now nullable. A conflict still reports the **measured** actual version — including a genuine `-1`, meaning the stream measurably does not exist — and reports `null` only where no version read succeeded; a `Failed` result always reports `null`. Store implementors: `CreateConcurrencyConflict` now takes `long? actualVersion`. See [an append result states its outcome](./migration/append-result-outcome.md).

- **`DispatchAsync` propagates handler exceptions** instead of silently wrapping them in `MessageResult.Failed()`.

- **The four self-hosted transports refuse a plaintext broker by default.** gRPC, IBM MQ, MQTT and Pulsar all address brokers that can be reached in the clear, and none of them previously let you say that was unacceptable. Each now carries `RequireTls`, on by default, and raises `TransportSecurityException` when the transport is resolved — while the host is starting, not on the first message. To keep an unencrypted connection, opt out on that transport: `GrpcTransportOptions.RequireTls`, `IbmMqOptions.RequireTls`, `MqttOptions.RequireTls`, or `pulsar.RequireTls(false)`. To satisfy it, use an `https` gRPC address, an IBM MQ `SslCipherSpec`, `MqttOptions.UseTls`, or a `pulsar+ssl://` service URL. See [MQTT](./transports/mqtt.md#transport-security), [IBM MQ](./transports/ibm-mq.md#transport-security) and [Pulsar](./transports/pulsar.md#transport-security).

- **One event's handlers run one after another.** They previously all started before any was awaited, over one message context and one scope, so two handlers using the same scoped service (a `DbConnection`, a unit of work) used it concurrently. Handlers now run in registration order, each to completion; faults are still collected and rethrown after all have run. The total latency of an I/O-bound fan-out becomes the sum of its handlers. To restore overlap, and only if the shared scoped services are safe for concurrent use: `services.Configure<DispatchOptions>(o => o.Features.RunEventHandlersConcurrently = true);`. See [handler execution order](./getting-started/first-event.md#handler-execution-order).

- **A typed response of the wrong type throws.** `DispatchAsync<TMessage, TResponse>` against a handler or middleware that produced a value of another type returned `Succeeded` with `default(TResponse)` on the pipeline and direct paths. Every path now throws `InvalidOperationException` naming the produced and requested types.

- **An inbox redelivery of a message another consumer is still processing comes back failed.** It returned the succeeded duplicate result, which a receive handler naturally maps to *acknowledge*, so the broker deleted a message whose only processor could still crash. It now fails with `MessageDisposition.InFlightElsewhere`; **map that disposition to requeue**. A message already processed still returns `SuppressedAsDuplicate`. See [checking results](./core-concepts/results-and-errors.md#checking-results).

- **An inbox on a claim-only store (DynamoDB, Firestore, Elasticsearch, or your own) admits through its atomic claim.** The middleware used to decide on the local clock whether a `Processing` entry was abandoned, so two redeliveries after `ProcessingTimeout` both ran the handler. Now a processor that crashes mid-handler leaves its entry `Processing`, and redeliveries are refused as in flight until an operator clears it or the broker dead-letters the message. A store with no atomic claim is refused by `AddInbox`, or at its first deduplicated message.

- **A host whose handler writes to the outbox must seat the staging stage, or it does not start.** When an outbox store is registered and a registered type takes `IOutboxWriter` in its constructor, startup fails unless a pipeline seats `OutboxStagingMiddleware`. It used to throw on the handler's first write. Add `dispatch.UseOutbox();`. An outbox written only by event-sourcing repositories is unaffected. See [outbox middleware](./middleware/built-in.md#outbox-middleware).

- **The outbox records a send after the claim lapsed.** A publish that outlasted the claim lease left the row unsent, so it was published again (and a publish longer than the lease repeated forever). The send is now recorded whoever holds the claim, still subject to the fence when fencing is on.

- **An outbox leader whose token the fence refuses gives up its leadership.** It used to keep renewing while every drain was refused, so messages were staged and never sent. It now relinquishes and the next acquisition mints a new token.

- **The in-process outbox drain wakes when a message is staged.** It waited for `PollingInterval` between drains; polling remains as the recovery path. Messages staged inside your own transaction through `MessageOutbox` or `ITransactionalOutboxWriter` do not wake it.

- **Core authorization trusts only an authenticated principal, and refuses to start without its service.** `AuthorizationMiddleware` took the subject, roles and claims from context items (`UserId`, `Roles`, `claim:*`), which are filled from inbound message metadata, so a publisher chose the identity it was authorized as. Identity now comes only from an authenticated `ClaimsPrincipal` that an authentication step stored in the context; with none, the message is denied unless `AllowAnonymousAccess` is set. `UseAuthorization()` and `UseAuthentication()` refuse startup when no `IAuthorizationService` / `IAuthenticationService` is registered (the framework ships neither). See [Dispatch core authorization](./middleware/built-in.md#dispatch-core-authorization).

- **An unauthenticated A3 token no longer yields an authenticated principal.** `RequireAuthenticatedUser` and similar requirements passed for an anonymous caller; they now fail.

- **The message tenant comes from `ITenantAware`, and an authenticated tenant claim wins.** The tenant middleware read a `TenantId` property by reflection, which a trimmed or AOT publish (or an explicit interface implementation) lost. **Implement `ITenantAware` on messages that carry their tenant.** An authenticated principal's `tenant_id` or `tid` claim is the tenant; a header or message tenant that contradicts it is refused with `UnauthorizedAccessException`. With `RequireTenant = true` and no tenant resolved, the middleware throws `TenantRequiredException` instead of using the default tenant. See [tenant identity middleware](./middleware/built-in.md#tenant-identity-middleware).

- **Streaming dispatch refuses to run when it would bypass authentication or authorization.** The streaming entry points never run the middleware pipeline; with an authentication- or authorization-stage middleware registered, they now throw `InvalidOperationException` naming it. A handler that authorizes itself opts out with `services.Configure<DispatchOptions>(o => o.Features.AllowStreamingWithoutPipelineSecurity = true);`. See [streaming and the middleware pipeline](./patterns/streaming.md#streaming-and-the-middleware-pipeline).

- **The authentication result cache is bounded and expires with the token.** It honours `MaxCacheSize` (default 1000), keys entries by a digest of the token rather than the token, and expires an entry at the earlier of the principal's `exp` claim and `CacheDuration`.

- **Per-tenant throttling has one budget per tenant and message type.** A message takes one partition permit and one global permit, never the global one twice, and a tenant's limit no longer depends on which message type it sent first.

- **A durable saga store paired with the in-memory timeout store is refused at startup.** Pending timeouts were lost on restart while saga state still waited for them; `WithTimeouts().UseSqlServer(...)` reached this too. Register a durable timeout store, or accept the in-memory one explicitly with `WithTimeouts(options => options.AllowVolatileTimeoutStore = true)`. See [sagas](./sagas/index.md).

- **A declined saga event, and a continuation for a saga that does not exist, are unsuccessful dispatches.** Both returned success, so a transport acknowledged the message and the timeout delivery service retired the timeout. They now return a failed result: the retry middleware retries it and a transport does not acknowledge it. `ISagaNotFoundHandler<TSaga>` still runs first. See [handling events for missing sagas](./sagas/index.md#handling-events-for-missing-sagas).

- **Saga timeouts are renewed before each delivery and scheduled on `TimeProvider`.** A batch of claimed timeouts was delivered under one lease, so once the batch outlasted it another processor re-claimed and re-delivered the tail. The built-in stores renew each claim; a custom timeout store opts in by exposing `ISagaTimeoutClaimRenewal` through `GetService`, and without it keeps the batch-wide window.

- **`RecoveryStrategy` is applied by the DynamoDB, Cosmos DB and MongoDB CDC processors.** Only SQL Server read it; the others stopped on a lost position whatever you configured. The default, `FallbackToEarliest`, now takes effect on DynamoDB and Cosmos DB. MongoDB can honour only `FallbackToLatest`; `FallbackToEarliest` and `Throw` stop the processor. See [CDC](./patterns/cdc.md).

- **Cosmos DB CDC has one owner per processor name.** Two processors under one name overwrote each other's checkpoint, which could move backwards; the second now waits for the lease (`CosmosDbCdcStateStoreOptions.LeaseDuration`, default 60 seconds).

- **Result caching under Native AOT or trimming caches only actions with a declared key.** An action that does not implement `ICacheable` is not cached there, rather than keyed by reflection; on a JIT runtime nothing changes. Cache keys for untenanted and anonymous calls change once (a missing tenant or user is a reserved segment no real identifier can produce), and a host with `RequireTenant = true` never caches a message that resolved no tenant. See [caching](./performance/caching.md).

- **Under Native AOT an event-sourced host with no source-generated event serializer is refused at startup.** It used to fail at the first append. `UseSourceGeneration(context)` or `AddAotEventSerializer(context)` supplies the serializer and the type-info resolver the event encoder uses for every event store.
- **Under Native AOT an event store with no type-info resolver is refused at startup.** It used to fail at the first append. `UseSourceGeneration(context)` or `AddAotEventSerializer(context)` gives every event store whose resolver is unset the same context, SQLite included.

- **`AddPostgresMigrator` applies the package's own event-sourcing schema** when neither `MigrationAssembly` nor `MigrationNamespace` is set, so `AutoMigrateOnStartup` makes a fresh database usable without copied scripts. Setting only one of the two still throws; naming your own assembly runs only your scripts. See [migrations](./event-sourcing/migrations.md).

- **Snapshots are written when you configured a snapshot trigger.** No snapshot manager was registered, so a host with a snapshot store and `UseIntervalSnapshots` / `UseAutoSnapshots` wrote no snapshot and saw no error. A default manager is now registered by every trigger, so expect snapshot rows to appear.

- **`AddWorkflows()` is refused at startup on an event store that cannot replay a journal.** The first workflow used to throw from its history load. SQL Server, PostgreSQL, SQLite, in-memory, MongoDB, Cosmos DB and Firestore can host workflows.

- **Dispatch and transport spans follow the OpenTelemetry messaging conventions.** The dispatch span is `process {Type}` (was `dispatch.{Type}`) with `messaging.system.name` and `messaging.operation.type`, which replace `messaging.system` and `messaging.operation`; the producer span is `send {destination}` and a batch receive is `receive {source}` with a link per message. **Update dashboards and queries that filter on the old names.**

- **AWS Lambda no longer registers `DefaultLambdaJsonSerializer`.** The Lambda runtime never read it from the container. If your code resolved it from DI, register the serializer yourself. Serverless cold-start warmup now resolves the dispatcher and composes the pipeline.

- **The SQS, Pub/Sub, Service Bus and Kafka transport packages no longer reference packages they do not use** (`AWSSDK.CloudWatch`, `AWSSDK.DynamoDBv2`, `AWSSDK.S3`, `StackExchange.Redis`, `Polly`, `OpenTelemetry`, `OpenTelemetry.Api`, `Microsoft.Extensions.Options.DataAnnotations`). If your code used one through the transport, reference it directly.

- **A handler assembly loaded after startup registers instead of throwing.** A plugin or second host whose generated registrations ran after the invoker registry froze threw from its module initializer.

- **Transport defaults that changed are listed under [Transports](#transports):** every message bus except AWS SQS, SNS and EventBridge publishes a binary-mode CloudEvent by default (each transport's `PublishCloudEventAttributes = false` opts out), reject without requeue dead-letters on SQS and Pub/Sub instead of deleting or acknowledging, and a binary-mode CloudEvent with an unknown `specversion` is refused.



---



## Reliability



### Outbox



- **Messages keep their order.** Each message stores `PartitionKey`, `GroupKey`, and a monotonic `SequenceNumber`, and the claim query selects in `(PartitionKey, SequenceNumber)` order — messages sharing a partition key are delivered in ascending sequence.

- **Retry backoff is genuinely applied.** The computed backoff was previously calculated and never used, so a failed message was re-claimed as soon as its lease expired. The next-attempt time is now recorded and the claim predicate excludes the message until it elapses. A circuit-breaker short-circuit is excluded, since no delivery was attempted. Implemented on SQL Server and PostgreSQL through `IBackoffSchedulableOutboxStore`; other stores fall back to immediate retry. See [ordering and retry scheduling](./patterns/outbox.md#ordering-and-retry-scheduling).

- **A retry-exhausted message reaches a terminal state.** Exhausted messages previously stayed `Failed`, were re-claimed after lease expiry, and were re-delivered and re-dead-lettered indefinitely. They now transition to `OutboxStatus.DeadLettered`, which every store's claim predicate structurally excludes.

- **Fenced drain and mark-sent are atomic** on PostgreSQL and Oracle — a single-statement compare-and-swap, so a demoted leader whose token has been superseded cannot claim or delete between the check and the write. SQL Server records its fencing high-water mark in a durable control table advanced by a serializable `MERGE`, closing the split-brain window that existed when the mark was derived from `MAX(FencingToken)` over rows cleanup could purge. *(Outbox delivery is at-least-once; this removes one duplicate source rather than making it exactly-once.)*

- **Tenant and causation survive the transport hop.** `TenantId` and `CausationId` were dropped when the outbox handed a message to the transport, breaking multi-tenant routing and cause-effect tracing.

- **Elasticsearch cleanup no longer deletes the entire outbox** — the query is bounded to already-sent messages older than the cutoff, replacing a match-all delete that could wipe live unsent messages.

- **The PostgreSQL claim uses `FOR UPDATE SKIP LOCKED`** and the **Redis claim is a single atomic Lua lease-claim**, so concurrent processors cannot double-claim.

- **`SupportsSentTracking`** reports whether a store retains a sent message as a countable row, so statistics and cleanup stop assuming one uniform storage model.



### Inbox



- **Provider-native transactional inbox.** The duplicate check, your handler, and the processed-mark run inside one native transaction, closing the crash window that leaves the two-step claim protocol at at-least-once. **Always on** for SQL Server and PostgreSQL — enlist your own writes with `scope.AsSqlTransaction()`. Opt-in for MongoDB (`EnableTransactions`, replica set) and Cosmos DB (`SharedPartitionKey`), enlisting via `AsMongoSession()` / `AsCosmosBatch()`. Where not configured, the middleware falls back transparently to the idempotent claim path. See [inbox pattern](./patterns/inbox.md#provider-native-transactional-inbox-sql-server-postgresql-mongodb--cosmos-db).

- **The at-most-once guard is live.** The `Processing` status was previously set in memory only, so the concurrency guard and the stuck-processing timeout had no durable state to act on. It is now persisted before your handler runs.

- **Retry honours exponential backoff** instead of a hardcoded five-minute window.

- **Stores that cannot honour an atomic claim fail loud at startup** rather than silently degrading to check-then-act.

- **The administrative mark-failed takes the tenant explicitly and reports what it did.** `IInboxStoreAdmin.MarkFailedAsync` previously resolved the tenant from ambient context and returned nothing, so an administrative write could address a partition the caller never named, and a refusal and a successful write were the same observation. It now takes a `KeyedTenantPartition` as its first argument and returns `InboxMarkFailedOutcome` — `Applied`, `EntryNotFound`, `AlreadyProcessed`, or `Unknown`. **Test for `Applied` by name** rather than excluding the refusals, or every member added later starts life as a success. The refusals are reported and never thrown: the call runs inside a drain's own failure handling, where an exception would abandon every entry the caller still holds.

- **Elasticsearch cleanup respects the cutoff** — it previously deleted every inbox document regardless of age.

- **The in-memory deduplicator fails closed at capacity.** See [idempotency under load](./patterns/idempotent-consumer.md#idempotency-under-load). At capacity a claim that cannot be tracked is denied and the operation throws `DeduplicationCapacityExceededException`, so the message is redelivered rather than admitted without deduplication. Capacity is `InMemoryDeduplicatorOptions.MaxEntries` (default 100,000; `0` = unbounded).



> **The delivery contract, stated precisely:** **exactly-once for *concurrent* redelivery** (an atomic claim blocks the second caller) and **at-least-once across a *process crash*** where the store is not transactional. Handlers must be idempotent to be safe across a crash. See the [idempotent consumer guide](./patterns/idempotent-consumer.md).



### Sagas



- **Save-then-dispatch.** A saga's emitted commands and events are buffered during `HandleAsync` and dispatched only after state is durably persisted. Previously a command was dispatched first and a persistence failure followed by replay re-dispatched it, duplicating side effects. Per-emit FIFO order is preserved. See [sagas](./sagas/index.md#optimistic-concurrency).

- **Optimistic concurrency and a no-resurrect guard across all providers** — in-memory, SQL Server, PostgreSQL, MongoDB, Cosmos DB, DynamoDB, and Firestore, each using its native mechanism. A conflicting save throws `ConcurrencyException` so exactly one writer wins; a stale-version save against a completed or deleted saga is rejected rather than re-creating a zombie row. Handle it by reloading and replaying — the idempotent-replay guard makes that safe.

- **A completed saga is never re-run**, and **`ISagaNotFoundHandler<TSaga>` is invoked** when an event arrives for a saga that does not exist, so an orphaned continuation can be dead-lettered or compensated instead of dropped.

- **Retention purge works on every store**, document stores included. Configure `EnableAutomaticCleanup`, `SagaRetentionPeriod`, `CleanupInterval`, or drive `PurgeCompletedBeforeAsync` yourself.

- **`ISagaTimeout<TMessage>`** declares strongly-typed timeout handlers, routed directly to `HandleTimeoutAsync`. A saga may implement several for different timeout types.

- **A declared step that throws is compensated, and a saga that can neither resume nor undo says so.** A thrown step was previously treated as having done nothing, so an abandoned request that the server had already committed went un-undone; its own compensating action now runs unless the step declares `FailureEffect = SagaStepFailureEffect.None`. A run that stopped inside a step owing no undo previously latched as compensated and answered `Compensated` to every later event forever; it now returns the new `SagaStepsOutcome.Unresumable`, the coordinator declines deliveries to it so a handler cannot hide it, and an operator releases it with `RecordStepEffectEstablished`. **`MarkCompleted` now refuses** a saga that owes an undischarged obligation — ask `CanMarkCompleted` first. See [what `RunStepsAsync` does](./sagas/index.md#what-runstepsasync-does) and [declaring steps and compensation by attribute](./sagas/index.md#declaring-steps-and-compensation-by-attribute) for the migration details.



### Projections



- **BREAKING: `SaveAsync` no longer writes read models.** *(`.Inline()` was removed in this release
  and has since been restored with ordered, durable behaviour — see
  [Inline projection migration](./migration/projections-are-applied-by-the-host.md). Everything else
  in this entry still holds; what follows describes the `Async()` path, which remains the default.)*
  A stored projection is applied by `AsyncProjectionProcessingHost`, which reads the global stream in order using positioned conditional writes; `SaveAsync` returns a `SaveResult` carrying the global position of the last event it wrote, and `IProjectionSessionReader.ReadAsync(id, saveResult, ct)` waits — bounded by `ProjectionSessionOptions.Bound`, 5 seconds by default — until the projection has applied that position. It returns a `ProjectionRead<T>` whose `Freshness` is `Fresh`, `BoundExpired`, or `NotRequested` for a caller that supplied no token; it never throws for staleness and never returns a bare `bool`, because *"no consistency was asked for"* and *"consistency was asked for and could not be confirmed"* mean opposite things to a caller. **The write does not wait; the read does, and only if you ask it to** — the shape Azure Cosmos DB uses for session consistency, and for the same reason: a save that waited for every read model would put that latency on the saves nobody reads back. **What this gives up is synchronous visibility; what it closes is a silent lost fold.** Read [Projections are applied by the projection host](./migration/projections-are-applied-by-the-host.md) before upgrading — the step that fails silently is the host registration, not the compile error.

- **Manual and background projection processing cooperate.** API and Jobs share a stable subscription name, an explicit `SubscriptionScope`, a consumer `SubscriptionRevision` (default `"1"`), and an identical projection set. Definition binding refuses mismatches before effects. A fair local page gate lets manual drives progress alongside the worker; positioned row writes and checkpoint CAS reconcile different processes. Each page is checkpointed. External effects remain at-least-once. Pull outcomes distinguish `CaughtUp`, `Halted` and `Cancelled`; the built-in processor reconciles contention internally and does not inherit ambient leader election.

- **A rebuild or replay onto a projection store that records no positions is refused at construction.** There is no coordinate for a conditional write to advance from, so a rebuild replaying to `P` while the host applies `P+1` writes its older state over the newer one — the event at `P+1` committed, permanently absent from the read model, and both operations reporting success. `services.AllowUnpositionedProjectionRebuild()` opts in, and it attests **exclusivity, not safety**: that you have stopped the projection host *and* every other writer of those rows. Every persistent store shipped implements `IPositionedProjectionStore<T>`, so in production the answer is to use one.

- **A poison event is never silently skipped.** An event that fails to deserialize, deserializes to `null`, or throws from `ApplyAsync` halts the batch and **does not advance the checkpoint**, so it is reprocessed and transient failures self-heal. Previously such events were logged, skipped, and the checkpoint moved past them — silent read-model drift. The one-shot rebuild service fails the rebuild instead of skipping.

- **A projection's own timeout is retried, not treated as shutdown.** A `TaskCanceledException` or `OperationCanceledException` thrown by a projection's apply step while the host is not stopping (for example an `HttpClient` timeout) is handled as a failed apply: the checkpoint holds and the event is retried. The global-stream host previously stopped polling for good on it while the application still reported healthy.

- **An *apply* failure in the continuous host is recorded rather than halting**, because many projections share one checkpoint and halting would force the projections that succeeded to re-apply the event.

- **Cursor map is saved before the checkpoint advances**, so a crash cannot leave the checkpoint ahead of a durable cursor map.

- **DynamoDB and Firestore honour query filters.** Both previously ignored the `filters` argument entirely and returned over-broad result sets. An untranslatable filter now throws `NotSupportedException` rather than silently returning everything.

- **Aggregate rehydration fails loud** on an undeserializable event rather than reconstructing a silently-incomplete aggregate. See [projections](./event-sourcing/projections.md) and [global stream projection host](./event-sourcing/global-stream-projection-host.md#error-handling).

- **BREAKING: a projection's position has three states, not two.** A row carrying no position used to mean two incompatible things, and neither of them is a row a positioned write may advance from: **a positioned write now REFUSES every row that carries no position number**, because a caller that read none does not know which prefix the stored state covers, and stamping its own batch's position over it would make the row assert a prefix it does not hold — with every event below that position then absent from your read model while the row claims otherwise. The refusal is repairable: `RebuildAtPositionAsync` folds the whole stream and numbers the row from what it folded. **Both no-number states report the same outcome, `ProjectionAdvanceOutcome.Unplaceable`**, which says only that there was no number to advance from — a write result describes the write, and several stores must read the row *after* the engine rejects the write, so anything the outcome claimed about your stored state could be stale by the time you read it. To learn what the row holds, read its position: `ProjectionPositionKind` distinguishes a complete fold missing its coordinate from a state that is no fold at all, measured together with the value. **If you are moving from an earlier 10.x pre-release, this is a behaviour change** — such a row used to be adopted silently, and it is now refused with `Unplaceable` and an exception naming the projection to rebuild. `ProjectionPosition` is now `Positioned(P)` / `Unnumbered` / `Unplaceable`, one encoding so eight providers cannot quietly disagree, and `Value` throws rather than hand back a coordinate for a state that has none. `IProjectionStore.UpsertAsync` — which previously documented itself, in full, as "Creates or updates a projection" — now states that it leaves the row unplaceable and that a positioned client must not use it; `IPositionedProjectionStore.UpsertUnnumberedAsync` is how a caller holding a complete fold with no number says exactly that — that row is refused by a positioned write too, but it reads back as a complete answer awaiting a coordinate rather than as a state related to no prefix at all. `ProjectionAdvanceOutcome` gains `Unplaceable`, and the catch-all arm in `IsSettled` now **throws** instead of choosing a value, so an outcome nobody decided on fails loudly on first contact rather than falling through into retry-forever. Note what that is not: a runtime failure, not a compile error. **No migration on the relational stores** — the column is already `BIGINT`.

- **A rebuild or recovery folded nothing at all for any projection declaring its handlers through `WhenHandledBy`**, and a rebuild wrote one document under the projection *type name* — a key no reader queries. Both now derive the key the same way the live apply path does.

- **Every projection write failed on MongoDB.** The store handed the driver a `DateTimeOffset`, which BSON cannot represent and the driver refuses to guess at, so every upsert threw before the document was stored. It converts first now. The failure was loud rather than silent, so a host using this store successfully was never on the affected path.



### Change data capture



- **Single-active CDC with leadership fencing.** With an `ILeaderElection` provider registered, only the elected leader advances the change feed and every checkpoint write is guarded by a monotonic fencing token; a superseded instance is rejected with `CdcLeadershipSupersededException`. Without a provider, CDC runs single-instance exactly as before. See [change data capture](./patterns/cdc.md).

- **The checkpoint never advances past an unprocessed change** — every provider routes its per-iteration decision through one shared guard.

- **Fatal-error handling is uniform** across all six providers, and **idempotency filtering** is available in-memory or persisted — see [idempotency filtering](./patterns/cdc.md#idempotency-filtering) and [CDC troubleshooting](./operations/cdc-troubleshooting.md).

- **SQL Server CDC silently dropped up to `QueueSize` captured changes on a second poll**, and the producer

  could write the durable checkpoint on a zero-row fetch. A failed change also stopped barring its table as

  soon as the next batch was dequeued, so a later change for that table could move the checkpoint past the

  one that never succeeded.

- **PostgreSQL CDC leaked a replication slot in silence** when disposed inside a `using` block, and now

  refuses overlapping invocations. **DynamoDB** no longer skips a closed shard that has an ending sequence

  number but unread records.

- **An opt-in bound on consecutive transient failures** (`MaxConsecutiveTransientFailures`) stops a

  streaming processor that is making no progress; exhaustion stops **without** writing a position.



### Caching



- **`CacheResilienceOptions` is actually wired into the cache pipeline.** The circuit-breaker and fallback settings were advertised configuration that never engaged. Alongside it, negative-result cache poisoning and hit/miss recording are fixed.

- **Caching fails open on tag-store errors.** A tag-store failure during tag registration or poison-marker cleanup is logged and skipped — it never breaks core message dispatch. Tag-tracker registration is atomic. See [caching](./performance/caching.md).

- **`ICacheable.ShouldCache` is honoured**, so a handler result can opt out of caching per invocation instead of being cached unconditionally.



### Resilience



- **The transport circuit breaker registry is bounded at 1024 distinct circuits.** Past the cap, the registry evicts the least recently used idle circuit to make room, so a message-derived key cannot grow the registry without bound. Every key keeps its own circuit, but if no circuit is idle an open one can be evicted and its key starts again with a fresh, closed circuit. If you set `CircuitBreakerOptions.CircuitKeySelector`, return a bounded set of keys: bucket by route family or tenant tier rather than returning a raw tenant id. See [Polly resilience](./operations/resilience-polly.md#transport-circuit-breaker-registry).

- **A rate-limited Elasticsearch cluster is retried instead of failing on the first attempt.** A response the cluster returned unsuccessfully carrying 429, 502, 503 or 504 previously matched no retry rule, so it got no backoff at all — from the client whose job is resilience. It is now judged by the same status-code rule as a thrown transport failure reporting that status.

- **A timed-out Elasticsearch operation reports the timeout as its direct `InnerException`.** It was previously wrapped twice, so `catch (ElasticsearchSearchException ex) when (ex.InnerException is TimeoutException)` could not distinguish a timeout from a query failure. That pattern works now.

- **Retry jitter uses `Random.Shared`**, supplied by the backoff calculators rather than a separate source in the retry middleware. Backoff shape and range are unchanged.

- **Error-rate auto-degradation uses a sliding window.** It previously used process-lifetime totals, so an ever-growing denominator meant a recent burst of failures could no longer move the ratio — auto-degradation effectively stopped firing after warm-up.

- **The distributed circuit breaker recovers from Half-Open to Closed** after `SuccessThresholdToClose` consecutive successes, instead of getting stuck Half-Open.

- **`BulkheadPolicy.MaxQueueLength` is a hard atomic bound** — concurrent callers can no longer overshoot it through a stale check-then-act gate.

- **`BackoffStrategy` names three growth laws and jitter is a separate switch.** `Constant`, `Linear` and `Exponential` are the same three laws, with the same names, as Polly's `DelayBackoffType`, and `RetryOptions.UseJitter` applies to all of them. `Fixed` is renamed `Constant`; `ExponentialWithJitter`, `Fibonacci`, `FullJitter` and `DecorrelatedJitter` are removed — the first is `Exponential` with `UseJitter`, the jittered two are jitter itself, and a curve outside the three is an `IBackoffCalculator` you register. Jitter is now full jitter, uniform over `[0, nominal]`, which is what decorrelates clients that failed together.

- **Opt-in auto-dead-letter on retry exhaustion** via `AddDeadLetterOnExhaustion()`. An `IDeadLetterQueue` is required — a host without one throws on first resolve rather than silently discarding. Discarding stays available as an explicit choice. See [dead letter](./patterns/dead-letter.md#auto-dead-letter-on-retry-exhaustion) and [Polly resilience](./operations/resilience-polly.md).



---



## Multi-tenancy



- **An ambient tenant context** via `AddTenantContext()`, resolved from message items with a configurable fallback. `RequireTenant = true` makes a missing tenant fail fast with `TenantRequiredException`.

- **First-class persistence isolation** from one `AddMultiTenancy(o => o.Strategy = …)` call — either `RowDiscriminator` (tenant-scoped decorators over shared stores) or `Sharding` (per-tenant physical stores). **Fail-closed by construction:** selecting a strategy without the stores or routing it needs throws at composition time rather than leaving stores silently unscoped.

- **Tenant identity survives every hop** — first-class on the transport context and copied by every transport mapper independently of headers, and persisted across the outbox stage and scheduled paths.

- **Inbox reads and claims derive their tenant predicate from the ambient context and fail closed** when a tenant is active but unresolved.

- **Erasure requests and legal holds are tenant-scoped**, on SQL Server, PostgreSQL and in-memory alike. The tenant term comes from the ambient context through a single derivation point, and a caller-supplied tenant is **ANDed onto** it rather than replacing it — so the argument can only narrow a result, never widen it. Both contracts are in the set `AddMultiTenancy()` checks, so a multi-tenant host registering an unscoped implementation fails at startup rather than leaking at runtime.



  Reading and mutating a hold are deliberately asymmetric: a tenant **sees** an estate-wide hold, because it blocks that tenant's erasures, but cannot **modify** one — otherwise a tenant could re-home an estate-wide preservation order into its own partition and silently lift it for every other tenant. Background sweeps that expire holds and drain scheduled erasure requests stay estate-wide by design; scoping them would stall erasure for other tenants and make expired holds permanent.

- **Leader-election leases can be tenant-scoped** and fail closed via `CreateTenantScopedElection`.



See [multi-tenancy](./multi-tenancy.md), and the [known issues](./known-issues.md) for the isolation gaps that remain.



---



## Event sourcing and durable execution



### Durable execution (workflows)



Define a replayable workflow whose progress survives process restarts. Steps run through journaled activities, so a crashed workflow resumes without re-running completed steps — exactly-once per step, with single-writer optimistic concurrency.



```csharp

services.AddWorkflows();

services.AddActivity<ChargeCard, ChargeRequest, ChargeResult>("charge");

services.AddWorkflow("checkout", async (ctx, input, ct) =>

{

    var charge = await ctx.CallActivityAsync<ChargeResult>("charge", input, ct);

    return charge;

});

```



`IWorkflowContext` supplies the full determinism surface — journaled time (`UtcNowAsync`), identifiers (`NewGuidAsync`), durable timers (`CreateTimerAsync`), and external signals (`WaitForSignalAsync`) — so non-deterministic work replays deterministically. The opt-in analyzer package flags non-deterministic calls inside a workflow body at build time and rewrites them.



`Excalibur.Workflows.SqlServer` adds a **restart-durable signal inbox**: each `(instanceId, signalId)` persists with idempotent dedup, so a producer's post-restart redelivery is admitted exactly once. `RequireDurableSignalInbox()` fails host startup when only the in-memory inbox is wired, turning "signals silently lost on restart" into a startup error. See [durable execution](./event-sourcing/durable-execution.md).



### Event store



- **Every event declares its own name with `[MessageName]`.** `[MessageName("Contoso.Orders.OrderCreated")]` is now required on every event type you register — registration throws, naming the type, if it is missing. That one name is what the event store writes, what the outbox reports as `MessageType`, and what external subscribers see as the CloudEvents `type`; all three previously derived a name of their own from the CLR type. Your event types are now free to move between namespaces, assemblies and assembly versions without changing the identity of anything already stored or any filter your subscribers wrote. To retire a name, keep it as `[MessageNameAlias("...")]` — repeatable, read-side only, so data written under it stays readable while new events are written under the current name. For a name you cannot put in an attribute, such as the assembly-qualified name an earlier version wrote, register it with `RegisterEventTypeAlias(storedName, typeof(YourEvent))`. See [stable message names](./event-sourcing/domain-events.md#stable-message-names).

- **Transactional event + outbox staging is real.** `OutboxStagingStrategy.Transactional` atomically appends events and stages outbox messages in one transaction on stores that support it. The store owns the connection and transaction, runs the concurrency check, appends, invokes your staging on that *same* transaction, then commits — the transaction never escapes the store, so events and their outbox rows can never land on two different transactions. With SQL Server and an `ITransactionalOutboxWriter` registered, `Auto` resolves to `Transactional`. Selecting `Transactional` without the required infrastructure now fails at startup instead of degrading silently.

- **Aggregate handlers (Decider)** route a dispatched command straight to an event-sourced aggregate — resolve identity, load, decide, save with optimistic concurrency — with no handler class and no reflection. A handler can stage follow-up messages to the outbox by returning a result implementing `ICascade`, provided the pipeline includes `UseOutbox()`. See [aggregate handlers](./event-sourcing/aggregate-handlers.md).

- **Right-to-erasure is honoured through the whole decorator chain** — telemetry, metrics, encrypting, and tenant-scoping decorators all delegate the erase inward, so a decorator can no longer strip the capability by not re-implementing it. Under multi-tenancy the erase is fail-closed and refuses an unscoped erase.

- **`WithSearchText`** computes a denormalized search field automatically on update.

- **SQL Server range queries execute against the real schema** — `ReadRangeAsync` referenced a non-existent column and threw at runtime during parallel catch-up, masked by in-memory-only tests.

- **SQLite reports a concurrency conflict** in the same shape every other event store returns, rather than surfacing a lower-level connection exception.

- **Global positions are gapless, and global-stream reads stop at the first gap.** Positions come from a singleton counter row allocated inside the appending transaction rather than from `IDENTITY`/`SERIAL`, which hands the number out before commit. This needs a schema change and it changes subscriber behaviour — see [Before you upgrade](#global-stream-reads-stop-at-the-first-gap).

- **Every event store writes with the serializer your readers use.** The repository, projections and subscriptions decode stored events with the registered `IEventSerializer`; SQLite, in-memory, Redis, Cosmos DB, DynamoDB and Firestore previously encoded with their own JSON settings regardless, so a host that registered any other serializer (for example through `UseEventSerializer<T>()`) wrote events it could not read back. Those stores now encode through the registered serializer, as SQL Server, PostgreSQL, Oracle and MongoDB already did. Events already stored are unaffected: the readers already decoded them with that serializer. The public constructors of the SQLite, Redis, Cosmos DB, DynamoDB and Firestore stores gain an optional trailing `IEventSerializer? eventSerializer` parameter; the shipped registrations pass it for you.

- **An append that committed is no longer reported as a conflict.** Before classifying a failure, the SQL Server store re-reads the events table by the batch's client-generated event ids and reports success when the rows are durably there — the documented reload-and-retry response would otherwise have written those events a second time. **SQL Server only**; PostgreSQL and Oracle have no equivalent reconciliation.



---



## Providers



### Oracle Database



The reliable-persistence subsystems run on Oracle through four opt-in Dapper-based packages behind the existing abstractions — event store with snapshots, outbox, inbox, and saga. Application code is unchanged; only registration differs.



```csharp

services.AddOracleEventStore(() => new OracleConnection(connectionString));

```



Appends read their assigned positions back per row, the outbox round-trips every consumer-supplied field, and saga `Guid` identifiers round-trip as `RAW(16)`. See [Oracle provider](./data-providers/oracle.md).



### Google Cloud Spanner



`Excalibur.Data.Spanner` ships the connection foundation with retryable-transaction support. **Persistence stores on Spanner are not yet available.** See the [data providers index](./data-providers/index.md). See [Spanner](./data-providers/spanner.md).



### Every provider is held to one contract



Snapshot, event, outbox, and inbox stores are each held to a shared conformance suite for their family

— the same behavioural facts (round-trip fidelity, version and concurrency semantics, idempotent claims),

on real infrastructure, using each provider's **default** serializer and client (see

[event sourcing providers](./event-sourcing/providers.md)). This closes the gap where a provider could

compile and pass its own unit tests while diverging from the contract on a real server.



**Coverage is per family, not uniform, and the difference matters when you are choosing a provider.**

Snapshot stores are the broadest: nine providers — SQL Server, PostgreSQL, SQLite, Redis, MongoDB,

Cosmos DB, DynamoDB, Firestore and Oracle — run the snapshot suite. **Outbox stores run a different

suite with a different provider set**: SQL Server, PostgreSQL, Oracle, Redis, MongoDB, Marten and

Elasticsearch. **SQLite, Cosmos DB, DynamoDB and Firestore have no outbox conformance suite at all.**

If you are choosing one of those four for the outbox specifically, that behaviour is unverified by us

and you should verify it against your own deployment.



The suites are also not literally one shared base class across all four families — outbox providers

derive the conformance kit we ship, while snapshot providers derive an internal base that is not part

of the published surface. See [known issues](./known-issues.md) for what that means if you plan to

validate a custom provider against a shipped kit.



**The PostgreSQL dead-letter store can list its messages.** `IDeadLetterStore.GetMessagesAsync` built a

statement whose paging clause ran together with the preceding one, so **every** call failed with a syntax

error — including a call against an empty store, and regardless of what you filtered on. Listing,

filtering, and paging dead-lettered messages on PostgreSQL now work as described in

[dead letter queue](./patterns/dead-letter.md#supported-providers). The other operations on that store

were unaffected, and no other provider had the defect.



Related correctness work: **persisted Cosmos documents are serializer-agnostic** (dual-annotated for System.Text.Json and Newtonsoft, so a consumer-injected `CosmosClient` on the SDK-default serializer still produces correct wire keys); **Elasticsearch and OpenSearch materialized views default to read-your-write**; **the OpenSearch projection store applies query filters**; and **the Redis distributed job lock carries a per-acquisition owner token**, so one instance can no longer release or extend another's lock.



---



## Transports



- **MQTT and IBM MQ** join the family — `AddMqttTransport` (QoS-honoured, MQTT-5 shared subscriptions for competing consumers) and `AddIbmMqTransport` (unit-of-work per message). See [MQTT](./transports/mqtt.md) and [IBM MQ](./transports/ibm-mq.md).

- **Apache Pulsar** ships transport **primitives** — a keyed sender and receiver over DotPulsar via [`AddPulsarTransport`](./transports/pulsar.md).



  :::info First-wave scope

  This package provides the low-level sender and receiver only. Full dispatch-pipeline integration is **not** part of it. For pipeline-integrated messaging today use Kafka, RabbitMQ, Azure Service Bus, AWS SQS, or Google Pub/Sub.

  :::



### Message loss closed in this pre-release



- **Kafka: a routine rebalance committed past messages still in handlers, losing them.** A revoke now

  commits the *tracked* position, and committing past unsettled work is structurally inexpressible rather

  than merely avoided. A **poison record** — oversized or unconvertible — is dead-lettered or tombstoned

  instead of stalling the partition indefinitely, and a commit failure is no longer reported as a handler

  failure.

- **A transport could report settlement success for a settlement the broker refused.** Confirmed on IBM MQ;

  the settlement contract is now stated once and bound across transports. Both IBM MQ and gRPC also ignored

  `requeue`, and gRPC sent an empty body under a correct type label.

- **The outbox published every message twice, silently**, when a change-feed subscription and the claim

  drain were both registered.

- **MQTT sessions are durable**, and the Google Pub/Sub emulator endpoint is honoured on both paths rather

  than one.



- **Observed settlement failures must be reported.** `ITransportReceiver.AcknowledgeAsync` and `RejectAsync` require the supported requested operation to complete without an observed failure or refusal. Confirmation guarantees depend on the transport; normal return does not universally confirm durable broker acceptance or prevent redelivery. `TransportSettlementException` reports failure or an uncertain outcome. Its `RedeliveryExpectation` describes anticipated redelivery, so handlers must remain idempotent. **IBM MQ was corrected to report queue-manager errors** instead of logging them and returning success. The exception derives from `InvalidOperationException`, preserving handlers for that base type; unconverted receivers may still expose native SDK exceptions that the base handler does not catch. See [settlement behavior](./transports/index.md#settlement-acknowledge-and-reject).

- **A payload-size guard covers every transport.** A configurable maximum inbound payload is enforced at the receive ingress of all six transports **before the body is deserialized** — an over-limit message is rejected at the boundary and never deserialized, so one oversized message cannot exhaust memory, poison-loop, or strand a batch. Each transport ships a bounded default; `MaxPayloadBytes = null` opts out. See the [payload size contract](./operations/runtime-contract.md#payload-size-contract).

- **Two named registrations of one transport no longer overwrite each other's options.** Registering, say, two AWS SQS transports under different names wrote both configurations to the same unnamed options instance, so whichever registered last silently supplied the settings for both — different queues, regions, or KMS keys collapsed onto one. Each registration now writes a **named** options instance, and the per-name value is what that transport reads. See [transport names](./transports/multi-transport.md#transport-names) for what is per-name and what is still shared.

- **Kafka decodes Confluent Schema Registry framing on consume** — the 5-byte header is stripped before the canonical deserializer sees the payload. Previously the framed bytes were passed downstream and failed to deserialize.

- **gRPC** gains retries and hedging, keep-alive configuration, HTTP/2 connection pooling, and a configurable retryable status set.

- **AWS SQS** gains optional queue provisioning and a visibility-timeout heartbeat that extends in-flight visibility for long-running handlers.

- **Google Pub/Sub** can auto-apply a dead-letter policy at startup; **RabbitMQ** exposes automatic connection recovery and per-queue `MaxPayloadBytes`; **Kafka** exposes the consumer partition-assignment strategy and commits offsets on revocation; **AWS Lambda** adds a SnapStart warm-up hook.

- **`CatchUpPolicy` on the cron timer** controls what happens after a downtime window where scheduled occurrences were missed — `Skip` (default), `FireOnce`, or `FireAll` bounded by `MaxCatchUpOccurrences`.

- **Avro fails closed on schema skew.** Payloads are framed with the writer-schema fingerprint; a mismatch throws `SchemaMismatchException` rather than positionally mis-decoding. Avro still does not perform writer-schema resolution — version your types explicitly. See [serialization providers](./middleware/serialization-providers.md#avro).

- **An inbound CloudEvent is readable without a string key, on both receive paths.** `message.TryGetCloudEvent(out var cloudEvent)` returns the decoded event and `message.TryGetCloudEventDecodeError(out var error)` reports a malformed one. Push subscribers on Kafka, RabbitMQ, Azure Service Bus, AWS SQS, Google Pub/Sub and gRPC now decode before the handler runs; previously only pull receivers did, so a handler on the push path could not tell a CloudEvent from ordinary traffic. See [transports](./transports/index.md).

- **`WithCloudEvent` now encodes on every keyed broker sender.** On Kafka, RabbitMQ, Google Pub/Sub and AWS SQS, a message carrying `WithCloudEvent(...)` sent through the keyed `ITransportSender` was published with its original body and a property named `cloudevent` whose value was a .NET type name; no error was raised. On Azure Service Bus the event object itself was handed to the SDK as an application property. Those senders now publish the event in CloudEvents structured mode, as gRPC, IBM MQ and Pulsar already did. MQTT had the same defect when `AddCloudEventsForMqtt(...)` had not been called, and now falls back to structured mode. If you sent this way on one of those transports, the messages already published were not CloudEvents.

- **Binary-mode CloudEvents keep their extension attributes, and an unknown `specversion` is refused.** A binary-mode event decoded on receive carried only `id`, `type`, `source`, `datacontenttype`, `subject`, `dataschema` and `time`; extensions such as `partitionkey` or `traceparent` were dropped, unlike structured mode. Every attribute carried under the transport's binding is now kept, as a string-typed extension. A `specversion` the decoder does not recognise was read as 1.0; it is now a decode error, reported through `TryGetCloudEventDecodeError`.

- **Reject without requeue is the dead-letter outcome on every transport.** On AWS SQS a rejected message was deleted and on Google Pub/Sub it was acknowledged, so a consumer who had configured a redrive policy or a dead-letter policy lost it with no copy anywhere. SQS now leaves it for redrive when a dead-letter queue is configured, and Pub/Sub nacks it when a dead-letter policy is configured. Without a destination the message is discarded and the receiver logs a warning. The Pub/Sub streaming subscriber used to nack a `Reject` even without a dead-letter policy, which redelivered it forever; it now acknowledges it. See [settlement](./transports/index.md#settlement-acknowledge-and-reject).

- **Protobuf and MemoryPack under Native AOT.** `ProtobufSerializer` and `MemoryPackSerializer` were annotated `[RequiresUnreferencedCode]` at class level while their packages declared `IsAotCompatible`, and their registrations suppressed the warning, so a trimmed host was not told. `AddProtobufSerializer([...Descriptor])` is a new reflection-free registration; the descriptor-less overloads are now annotated. `MemoryPackSerializer` no longer needs the annotation. See [serialization providers](./middleware/serialization-providers.md#protobuf).

- **Kafka schema registry opt-in moved to extension methods.** `UseSchemaRegistry` and `UseConfluentSchemaRegistry` are now annotated extension methods on `IKafkaTransportBuilder` rather than interface members (call sites compile unchanged), so `AddKafkaTransport` and `UseKafka` no longer carry trimming and AOT annotations. `SchemaRegistrySchemaOptions.CustomSubjectNameStrategyType` is replaced by `CustomSubjectNameStrategyFactory`.

- **Kafka publishes a CloudEvent by default.** Without a CloudEvents registration, a Kafka record carried a key, the payload and an optional `traceparent` header: no id, no type, nothing another system could type or deduplicate. Every record from the Kafka message bus is now a binary-mode CloudEvent under the Kafka binding (`ce_specversion`, `ce_id`, `ce_type`, `ce_source`, `ce_time` headers). Set `KafkaOptions.PublishCloudEventAttributes = false` to publish the plain record. See [Kafka](./transports/kafka.md#cloudevents-by-default).

- **Every message bus publishes a CloudEvent by default, not only Kafka.** RabbitMQ, Azure Service Bus, Azure Event Hubs, Google Pub/Sub and Pulsar published a payload with a message-type header and nothing another system could type, unless CloudEvents had been registered for that transport. Each now publishes a binary-mode CloudEvent under its own protocol binding, with the message id as the event id, the message name as the type and the destination as the source; the Kafka buses use the same writer. A protected (encrypted) payload is described as `application/octet-stream` and carries its marker as the `dispatchencryption` extension, instead of claiming to be JSON. Set the transport's `PublishCloudEventAttributes = false` to publish the plain message. AWS SQS and SNS keep the plain message by default: neither has a CloudEvents binding, and both allow ten message attributes, which a traced publish already nearly fills. The Pulsar receiver now decodes binary mode as well as structured. See [CloudEvents on transports](./transports/index.md#transport-interfaces).

- **Event Grid publishes the CloudEvent you attach.** The Event Grid sender ignored `WithCloudEvent(...)` and published an event it built from the message, so the consumer's id, type, source and extensions were discarded without an error. It now publishes the attached event as given; an attached event on a topic in `EventGridSchema` mode throws. See [Event Grid](./transports/event-grid.md#publishing-your-own-cloudevent).

- **MQTT: a redelivery now reports the same `Id` as the original delivery.** The receiver generated a fresh `TransportReceivedMessage.Id` for every delivery and the sender never put `TransportMessage.Id` on the wire, so a consumer deduplicating on `Id` processed every QoS 1 redelivery as a new message. The sender now writes the id as the `message-id` user property and the receiver reports it. A message published without that property still gets an id generated per delivery. See [MQTT](./transports/mqtt.md#message-identity).



---



## Leader election



- **Fencing tokens on every backend.** Consul, Kubernetes, and MongoDB ship token providers, and every backend accepts an optional `IFencingTokenProvider`. Tokens are **strictly monotonic** — a wrapped or reused value could let a stale leader validate as current, so an exhausted token domain throws `FencingTokenExhaustedException` and **fails closed**: leadership cannot be granted or renewed, and a leader that hits exhaustion mid-tenure relinquishes.

- **Every built-in election assigns the fencing token in the same atomic step as the claim, so token order equals tenure order.** Previously SQL Server, PostgreSQL, Redis, Consul and MongoDB took the claim and then minted on a separate channel. A candidate that claimed and stalled could mint after its successor, push the high-water mark past the real holder's token, and so get the holder's fenced writes refused and its own admitted. Now SQL Server and PostgreSQL draw the sequence on the lock session in the claiming batch or statement, Redis claims and increments in one Lua script, Consul commits the lock and the counter in one KV transaction, and MongoDB increments a counter on the lock document in the claiming write. An `IFencingTokenIssuer` you register independently of the built-in provider would be minted after the claim and cannot carry this guarantee, so the SQL Server, PostgreSQL, Redis and Consul registrations refuse it when the election is resolved; on Redis Cluster the fencing key is derived to share the lock key's hash slot, so the claim and the mint stay one script without hash-tagging the lock key.

- **MongoDB: the fencing counter lives on the lock document, and the lock document is no longer deleted.** Release expires it in place and the election drops the `ttl_expiresAt` index on start, because either deletion would reset the counter. On start the counter is raised to the value earlier versions minted in the separate `<collection>_fencing` collection, so tokens never fall below a mark a protected resource already recorded. **Stop candidates running an earlier version before starting candidates on this one**: the two shapes mint from different counters. *(This replaces an earlier note here that MongoDB defaults to a separate counter collection because the lock document is deleted on release and by the TTL index. Both halves of that note are now false.)*

- **MongoDB relinquishes on its own.** A MongoDB leader whose renewals keep failing used to report `IsLeader` indefinitely while another candidate took the lease over. It now stops believing it leads at `RenewIntervalSeconds + GracePeriod` from the start of its last successful acquisition or renewal, like the other built-in providers, and the constructor rejects options where that deadline is not earlier than `LeaseDurationSeconds + TakeoverGraceSeconds`.

- **The relinquish decision was corrected** so clock-skew and grace-backstop conditions are OR-combined, closing a split-brain window; renewal timestamps are read and written lock-free to eliminate a torn multi-field read.

- **`AcquisitionFailed`** fires per failed acquisition attempt, surfacing contention and backend errors a `BecameLeader`-only view would miss — see [observing acquisition failures](./leader-election/index.md#observing-acquisition-failures).



See [leader election](./leader-election/index.md#fencing-tokens).



---



## Security and compliance



- **An erasure no longer reports `Completed` while your read models still hold the subject.** It reports **partial**, and the certificate carries a list of what the erasure did not reach — kept separate from data lawfully retained, and never mixed with it. Each entry names the kind of store still holding the data, says in one sentence why the erasure did not reach it, states explicitly that **no lawful basis is claimed** for that retention, and says that discharging it is yours to do and **takes the affected read model offline while it runs**. **The underlying gap is unchanged: erasure still does not reach read models automatically, and clearing them remains your step.** What changed is that the certificate stops implying otherwise. A certificate with nothing outstanding is unchanged byte for byte, so certificates already issued continue to verify.

- **`ReapplyAsync` can now clear a fully erased subject's own row.** It previously could not produce a row for an aggregate whose every event is a tombstone — which is exactly the case it existed to serve. It skips tombstones structurally and writes the empty state.

- **GDPR data-portability and subject-access requests no longer report success having done nothing.** The change is a deliberate breaking one rather than a silent repair: the built-in exporter **refuses**, with an error naming the remedy, instead of returning an empty export as though it had succeeded. See the removed `AutoFulfill` option above.

- **Per-subject crypto-shredding.** `AddCryptoShredding()` encrypts personal-data fields with a per-subject key; erasing that subject's key destroys **all** its versions, rendering every field under it unrecoverable. The guarantee is bounded by what was encrypted under that key — the inbox and outbox at-rest decorators are not subject-keyed, so message payloads are unaffected. The field cryptor is fail-closed: a type declared to carry personal data that resolves no such fields throws rather than silently persisting plaintext. See [crypto-shredding](./compliance/crypto-shredding.md).

- **Erasure reports `Completed` only when every discovered location is covered.** Coverage is three-state — *Covered*, *Exempt* (a declared, documented retention exemption), or *Uncovered* — and an uncovered location forces `PartiallyCompleted` **even when nothing threw**. The framework will not claim success over a store it never erased. The audit store is `Exempt` by default with its legal basis recorded on the certificate, never a silent skip. See [erasure coverage model](./compliance/gdpr-erasure.md#erasure-coverage-model).

- **Encryption survives key rotation.** The key version is stamped into the ciphertext envelope and decryption resolves by that stored version against a provider retaining prior versions, so a field encrypted before a rotation stays decryptable after it. Envelopes carry a format-version discriminator distinct from the key version; an unknown format version is a surfaced error, never a best-effort parse. Audit-trail integrity is consolidated onto one keyed MAC over a round-trip-stable canonical serialization. See [key lifecycle](./security/encryption-architecture.md#key-lifecycle).

- **Credential stores persist for real.** The Vault and AWS Secrets Manager stores were configuration-fallback placeholders that **silently discarded** every write while logging success. Both now round-trip against the real backend, and a backend failure surfaces as an error.

- **Vault key suspension is enforced.** `SuspendKeyAsync` was a silent no-op; suspension is now a durable provider-side marker and the crypto path refuses the key for both encrypt and decrypt, consistent with the other providers.

- **Audit persistence never silently discards.** `Security:Auditing:StoreType=SQL` fails fast at startup rather than accepting and discarding every event, and archival is cutoff-bound — deleting only documents confirmed written to a flushed archive.

- **Security auditing is PII-safe by default**, data-subject identifiers are pseudonymized with a keyed HMAC requiring a secret pepper (validated at startup, fails closed), and telemetry fingerprints can be upgraded to keyed HMAC-SHA-256 with an optional pepper. Fingerprinting never throws on the telemetry path — see [PII-safe telemetry](./observability/pii-safe-telemetry.md#keyed-fingerprints-pepper).

- **ASP.NET Core authorization faults return 500, not a leaky 403.** An exception during evaluation previously returned 403 carrying the raw exception message — masking a server error as a denial and leaking internal detail across the trust boundary. A genuine denial still returns 403.

- **Master-key backup and recovery** contracts support export and reconstruction with Shamir threshold shares.

- **A wildcard activity-group grant no longer authorizes you for every tenant's groups**, and activity-group

  permissions are no longer silently denied on a cache hit. Group lookup keys, existence checks and their

  cache key now carry the tenant, so one tenant's group name cannot resolve another tenant's activities.

  Authorization cache entries also gain an absolute expiry bound, so a revoked grant cannot authorize

  indefinitely. See [Before you upgrade](#before-you-upgrade) — the store contract changed with it.

- **A crypto-shredded field is no longer handed back as plaintext.** A field written before shredding was

  marked was returned unencrypted; our writes are now marked, and a corrupt envelope surfaces an error

  rather than being returned as plaintext. A retried append no longer re-encrypts an already-encrypted

  field, and multi-region key deletion destroys every region rather than only the active one.

- **`Excalibur.Outbox.Marten` declares Marten 9.12.0, which carries a CVSS 9.1 SQL-injection advisory.**

  Every published version of that package declares it. **Upgrade the Marten reference, or pin it

  yourself**, if you use that outbox provider.



---



## Operations and observability



### Operational dashboard



A free, open-source, read-only-by-default dashboard surfacing live state of the subsystems already instrumented — outbox, dead-letter queue, inbox, saga, projection and CDC lag, and leader election — across every configured provider.



```csharp

builder.Services.AddDashboard();

app.MapDashboard();   // read API at /dashboard/api, embedded SPA at /dashboard

```



Absent subsystems **fail open** (report "not configured") rather than erroring. The SPA is served as embedded assets under a strict Content-Security-Policy, and the serving path is trim- and AOT-safe.



**The read API is unauthenticated by default.** Some reads are sensitive — dead-letter exception messages and correlation ids, saga tenant ids — so gate the whole dashboard by mapping it inside a parent `RequireAuthorization` route group. **Mutating actions are opt-in** (`EnableMutatingActions`, default `false`, endpoints not mapped at all) and auth-gated when enabled. List endpoints clamp page size so a caller cannot request an unbounded result set. See [operational dashboard](./operations/dashboard.md).



### Telemetry



- **Circuit-breaker and dead-letter metrics come straight from the middleware** with no opt-in observability service required — subscribe via `AddDispatchInstrumentation()`.

- **A distinct `dispatch.inbox.deduplicated` counter** makes dedup rate independently observable from total throughput, and the **`poison.reason` tag is bounded to the `DeadLetterReason` enum**, eliminating an unbounded-cardinality risk from free-form strings. See the [metrics reference](./observability/metrics-reference.md).

- **W3C `tracestate` propagates symmetrically with `traceparent`** across the outbox, and **B3 propagation** is available via `UseB3TraceContextInjection()` for interop with B3-instrumented services.

- **Serverless hosts emit an honest telemetry signal.** AWS Lambda, Azure Functions, and Google Cloud Functions log that in-process exporters are in use, instead of a silent no-op behind an advertised-but-inert option.



---



## Startup and configuration



- **Startup gates run for host-less containers.** The durability gates and prerequisite checks fire from the host's startup validation, which requires `IHost.StartAsync` — so a consumer who builds an `IServiceProvider` manually left them inert. Such a host can now call **`IServiceProvider.ValidateStartupGates()`** to run every gate at once. Hosts that build an `IHost` and call `StartAsync`, including Azure Functions and AWS Lambda on the isolated-worker model, already run these and need nothing. See [startup prerequisite validation](./core-concepts/dependency-injection.md#host-less-containers-must-trigger-the-gates-explicitly).

- **The production authorization stack fails closed on a volatile grant store**, so a host wired with an in-memory grant store fails fast rather than booting into a state where lost grants silently deny every user. Accept one deliberately with `GrantDurabilityOptions.AllowVolatileGrantStore = true`; the audit-store, key-provider, and schedule-store gates follow the same contract.

- **Unregistered middleware is skipped gracefully with a debug log, and `UseProfile` on an unknown key throws at configuration time.** See [pipeline profiles](./pipeline/profiles.md). An earlier version of this bullet also said the default path *"previously resolved to an empty profile, so outbox staging silently never ran"* — **that is now backwards**; the correction is under **Changed defaults** above.

- **The startup check that refuses a mis-ordered tenant pipeline can now actually fire.** It read the capability off the pipeline entry rather than off the type that entry represents, so three layers of wrapping hid it and the refusal never triggered. One caveat, stated rather than left to be discovered: the rule refuses a mis-ordering, but it does not require that anything establish tenant context in the first place.

- **Keyed message handlers are wired correctly on every runtime.** Handlers registered via keyed DI were **silently never wired** on .NET 9 and .NET 10 — not discovered, not lifetime-promoted, and **no error raised**. Handler-lifetime analysis now reads the keyed service accessors, preserving the service key. See [keyed services](./core-concepts/dependency-injection.md#keyed-services).

- **Misconfigured options fail fast** — Kafka dead-letter options are validated at host start across every registration path, and Polly resilience options validate on the convenience overload that previously registered them without validators.

- **Startup prerequisite validators** across six subsystems give actionable errors when `Add*()` is called without a concrete provider, and **non-keyed convenience aliases** let you inject `IEventStore`, `IOutboxStore`, `ISagaStore` and the rest directly without `[FromKeyedServices("default")]`.



---



## Developer experience



- **Native AOT** — earlier documentation reported compatibility declarations for 148 of 194 packages. That undated historical inventory is not a current recount or application certification. Limitations depend on the selected framework paths and dependencies; see the [AOT Compatibility Matrix](./advanced/aot-compatibility.md). Publish the consumer-facing sample with `dotnet publish -p:PublishAot=true`, execute the resulting native binary, and retain the [verification evidence](./advanced/native-aot.md#verification-scope) for that configuration.

- **Historical performance measurements** — September WarmPath reports measured about 46 ns / 96 B for a command before the default correlation/causation correction, and about 72 ns / 240 B for the nominal three-middleware fixture; historical execution of equivalent stages was not established. These are separate historical cases; current-source measurements remain under verification. See the [performance overview](./performance/index.md) for provenance and limitations. The historical allocation totals are fixture-specific, not a universal floor or a fixed `ExecutionContext` cost. Ambient context and application `AsyncLocal` usage can affect allocations. `UseLightMode = true` disables correlation-id generation; its throughput effect requires matched measurements.

- **A canonical builder pattern** across every SQL Server, PostgreSQL, MongoDB, Cosmos DB, and Redis subsystem package — one `subsystem.UseProvider(Action<IBuilder>)` entry point, with consistent connection overloads per provider and `ValidateOnStart` on every builder.

- **Roslyn analyzers** for common mistakes, **source generators** for AOT-compatible registration, and **`dotnet new` templates** for dispatch, event-sourcing, and saga projects.

- **A container deployment guide** covering Dockerfile recipes for JIT, ReadyToRun and AOT, Kubernetes probes, GC tuning, graceful shutdown, and Azure Container Apps.

- **Interface segregation and options compliance** — public interfaces meet the five-method gate and options types the ten-property gate, split into focused roles. `IMessageChannelAdapter` composes from sender, receiver, acknowledger, and connection roles; the compliance audit store splits into `IAuditQuery` and `IAuditWriter`.



---



## Versioning



Each pre-release publish increments the suffix (`10.0.0-alpha.1`, `10.0.0-alpha.2`, …). The major version matches the targeted .NET major, so `net10.0` maps to `10.x`. See [versioning strategy](./migration/version-upgrades.md) for the full release-stage roadmap and the SemVer policy.



Before upgrading between pre-releases, review [Before you upgrade](#before-you-upgrade) above, compare `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` in the repository at the two tags, and run your

test suite. Those files are build inputs and are not shipped inside the packages, so they cannot be read

from an installed package.



---



## Earlier releases



The published `3.0.0-alpha` line predates this page's reorganisation. Its per-release notes remain on

[GitHub Releases](https://github.com/TrigintaFaces/Excalibur/releases) — and so do the `10.0.0-alpha`

notes. If you are moving between two pre-releases of the current line, the tagged release notes are

where the per-version detail lives; this page carries the cumulative picture rather than a per-alpha diff.



---



## See also



- [Known issues](./known-issues.md) — identified defects in this pre-release

- [Versioning strategy](./migration/version-upgrades.md) — SemVer policy, deprecation rules, upgrade practice

- [Getting started](./getting-started/index.md) — install and build your first handler

- [Package guide](./package-guide.md) — choose the right packages for your scenario

