# Excalibur.Dispatch.Testing.Shouldly

Shouldly assertion extensions for Excalibur testing. Provides fluent, readable assertions for message dispatch verification.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Testing.Shouldly
```

**Requires:**
- `Excalibur.Dispatch.Testing` (core test infrastructure)
- `Shouldly` (assertion library)

## Features

- **12 extension methods** for IDispatchedMessageLog, InMemoryTransportSender,
  InMemoryTransportReceiver, IMessageResult and ISaga
- **Fluent assertions** aligned with Shouldly conventions
- **Clear failure messages** that describe what was expected vs. what actually happened
- **Same namespace as core Testing package** - no extra `using` needed

## Quick Start

```csharp
using Excalibur.Dispatch.Testing; // Extensions auto-discovered

// Arrange
var harness = new DispatchTestHarness();
harness.ConfigureDispatch(d => d.AddHandlersFromAssembly(typeof(MyHandler).Assembly));

// Act
await harness.Dispatcher.DispatchAsync(new OrderCreated { Id = 123 });

// Assert - fluent Shouldly extensions
harness.Dispatched.ShouldHaveDispatched<OrderCreated>();
harness.Dispatched.ShouldNotHaveDispatched<OrderCancelled>();
```

## IDispatchedMessageLog Extensions

Assert on messages captured during pipeline execution.

```csharp
// Verify message was dispatched
harness.Dispatched.ShouldHaveDispatched<OrderCreated>();

// Verify message was NOT dispatched
harness.Dispatched.ShouldNotHaveDispatched<OrderCancelled>();

// Verify exact count of a message type
harness.Dispatched.ShouldHaveDispatched<OrderCreated>(expectedCount: 2);

// Verify total dispatched count
harness.Dispatched.ShouldHaveDispatchedCount(3);
```

## InMemoryTransportSender Extensions

Assert on transport send operations.

```csharp
// The sender is constructed with the destination it stands in for.
var sender = new InMemoryTransportSender("orders");

// Send messages
await sender.SendAsync(new TransportMessage(...), CancellationToken.None);
await sender.SendAsync(new TransportMessage(...), CancellationToken.None);
await sender.SendAsync(new TransportMessage(...), CancellationToken.None);

// Verify send count
sender.ShouldHaveSent(3);

// Verify a matching message was sent
sender.ShouldHaveSentMessageMatching(m => m.Id == expectedId);

// Verify the destination
sender.ShouldHaveSentTo("orders");

// Verify nothing was sent
sender.ShouldHaveSent(0);
```

## InMemoryTransportReceiver Extensions

Assert on transport receive operations.

```csharp
// The receiver is constructed with the source it stands in for.
var receiver = new InMemoryTransportReceiver("orders");

// Queue and process messages. Enqueue takes a received message, and ReceiveAsync returns a
// batch bounded by maxMessages rather than a single message.
receiver.Enqueue(new TransportReceivedMessage(...));
var messages = await receiver.ReceiveAsync(maxMessages: 1, CancellationToken.None);
await receiver.AcknowledgeAsync(messages[0], CancellationToken.None);

// Verify acknowledgments
receiver.ShouldHaveAcknowledged(1);
receiver.ShouldHaveAcknowledged(message.MessageId);

// Verify rejections
receiver.ShouldHaveRejected(0);
```

## Complete Example

```csharp
public class OrderWorkflowTests : IAsyncDisposable
{
    private readonly DispatchTestHarness _harness = new();
    private readonly InMemoryTransportSender _sender = new("orders");

    public OrderWorkflowTests()
    {
        _harness.ConfigureServices(services =>
        {
            services.AddSingleton<ITransportSender>(_sender);
        });

        _harness.ConfigureDispatch(d =>
        {
            d.AddHandlersFromAssembly(typeof(OrderHandler).Assembly);
        });
    }

    [Fact]
    public async Task CreateOrder_ShouldPublishEvent()
    {
        // Arrange
        var command = new CreateOrderCommand { ProductId = 123, Quantity = 2 };

        // Act
        await _harness.Dispatcher.DispatchAsync(command, CancellationToken.None);

        // Assert - fluent Shouldly assertions
        _harness.Dispatched.ShouldHaveDispatched<OrderCreated>(
            evt => evt.ProductId == 123 && evt.Quantity == 2);

        _sender.ShouldHaveSent(1);
        _sender.ShouldHaveSent(msg =>
            msg.Body.Contains("OrderCreated") && msg.Body.Contains("123"));
    }

    [Fact]
    public async Task CancelOrder_ShouldNotPublishCreatedEvent()
    {
        // Arrange
        var command = new CancelOrderCommand { OrderId = 456 };

        // Act
        await _harness.Dispatcher.DispatchAsync(command, CancellationToken.None);

        // Assert
        _harness.Dispatched.ShouldNotHaveDispatched<OrderCreated>();
        _harness.Dispatched.ShouldHaveDispatched<OrderCancelled>();
    }

    public async ValueTask DisposeAsync()
    {
        await _harness.DisposeAsync();
    }
}
```

## Extension Methods Reference

| Method | Target | Description |
|--------|--------|-------------|
| `ShouldHaveDispatched<T>()` | IDispatchedMessageLog | Verify a message of type T was dispatched |
| `ShouldHaveDispatched<T>(count)` | IDispatchedMessageLog | Verify how many of type T were dispatched |
| `ShouldNotHaveDispatched<T>()` | IDispatchedMessageLog | Verify no message of type T was dispatched |
| `ShouldHaveDispatchedCount(total)` | IDispatchedMessageLog | Verify the total dispatched count |
| `ShouldHaveSent(count)` | InMemoryTransportSender | Verify exact send count (`0` asserts nothing sent) |
| `ShouldHaveSentMessageMatching(predicate)` | InMemoryTransportSender | Verify a sent message matches |
| `ShouldHaveSentTo(destination)` | InMemoryTransportSender | Verify the destination sent to |
| `ShouldHaveAcknowledged(count)` | InMemoryTransportReceiver | Verify acknowledgment count |
| `ShouldHaveRejected(count)` | InMemoryTransportReceiver | Verify rejection count |
| `ShouldHaveCompleted()` | IMessageResult | Verify the result completed |
| `ShouldHaveFailed()` | IMessageResult | Verify the result failed |
| `ShouldHaveFailedWithError(substring)` | IMessageResult | Verify the failure message |
| `SagaShouldBeActive()` | ISaga | Verify the saga is active |
| `SagaShouldBeCompleted()` | ISaga | Verify the saga completed |
| `SagaShouldBeInState(completed)` | ISaga | Verify the saga's completion state |

## Failure Messages

Shouldly extensions provide clear failure messages:

```csharp
// Assertion failure
harness.Dispatched.ShouldHaveDispatched<OrderCreated>();

// Output:
// harness.Dispatched
//     should have dispatched
// Excalibur.Dispatch.Messages.OrderCreated
//     but did not.
// Dispatched messages:
//   [0] Excalibur.Dispatch.Messages.OrderUpdated
//   [1] Excalibur.Dispatch.Messages.OrderCancelled
```

## Documentation

- [Shouldly Documentation](https://shouldly.readthedocs.io/)

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

