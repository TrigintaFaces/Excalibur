# Excalibur.EventSourcing.Handlers

Opt-in integration that routes a dispatched message to an event-sourced aggregate using the
Decider pattern. It bridges Excalibur event sourcing (`IEventSourcedRepository`) and Dispatch
messaging (`IActionHandler`) without pulling messaging concerns into the event-sourcing core.

## Usage

```csharp
services.AddAggregateHandler<OrderAggregate, Guid, PlaceOrder>(
    resolveId: msg => msg.OrderId,
    decide: (order, msg, ct) =>
    {
        order.Place(msg.Items);   // raises domain events via the aggregate
        return Task.CompletedTask;
    });
```

On dispatch the handler:

1. resolves the aggregate id from the message,
2. loads the aggregate (`GetByIdAsync`) — a missing aggregate throws `ResourceNotFoundException`
   (no state is fabricated),
3. invokes `decide`, which raises the aggregate's own events,
4. saves with the load-time ETag as the expected version — a concurrent write throws
   `ConcurrencyException`.

The identity resolver and decision are supplied at registration (not reflected), so registration
is AOT-safe.

## Returning commit evidence

Declare a command implementing `IDispatchAction<SaveResult>` and register the result-returning
handler when the caller needs the committed version or a read-your-writes session token:

```csharp
public sealed record RenameOrder(Guid OrderId, string Name) : IDispatchAction<SaveResult>;

services.AddAggregateHandlerWithResult<OrderAggregate, Guid, RenameOrder>(
    message => message.OrderId,
    (order, message, cancellationToken) =>
    {
        order.Rename(message.Name);
        return Task.CompletedTask;
    });

var response = await dispatcher.DispatchAsync<RenameOrder, SaveResult>(
    new RenameOrder(orderId, "New name"), context, cancellationToken);
var commit = response.ReturnValue;
```

The response preserves the repository's `CommittedVersion`, optional `SessionToken`, projection
freshness and attestation. A decision that raises no events returns the repository's no-write
result; it does not manufacture a session token. Projection freshness can be pending even after
events commit. Use the existing projection session reader and its timeout policy when a read
must observe the commit.

Register one handler shape per command. Aggregate-handler registration rejects an already registered
closed handler with the opposite void/result shape, including ordinary handlers. It cannot validate
descriptors added afterward or open-generic applicability. This API persists aggregate events; it does not independently
stage outgoing messages or promise an atomic transaction with an outbox.

Invocation uses a compiled handler capability rather than runtime-generated generic invokers.
Native consumers still need generated event serialization metadata and the Dispatch source
generator for typed result wrapping. The runnable `tests/harnesses/InlineProjectionAotProbe`
exercises public typed dispatch, no-write results and independently configured service providers
in a published native executable. This probe uses the in-memory provider and does not certify
external persistence providers.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
