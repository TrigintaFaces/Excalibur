# Excalibur.Dispatch.Testing

Test infrastructure for the Dispatch messaging pipeline. Provides a lightweight, framework-agnostic test harness with message tracking, fluent builders, and spy middleware.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Testing
```

## Features

- **DispatchTestHarness** - Lazy-build DI container for testing Dispatch pipelines
- **MessageContextBuilder** - Fluent API for creating test message contexts
- **IDispatchedMessageLog/DispatchedMessageLog** - In-memory message tracking
- **TestTrackingMiddleware** - Spy middleware for observing pipeline execution
- **Framework-agnostic** - Works with xUnit, NUnit, MSTest, or any test framework

## Quick Start

```csharp
using Excalibur.Dispatch;
using Excalibur.Dispatch.Testing;

// Create harness and configure pipeline
var harness = new DispatchTestHarness();
harness.ConfigureDispatch(d => d.AddDiscoveredHandlers());

// Dispatch messages
await harness.Dispatcher.DispatchAsync(new MyCommand(), CancellationToken.None);

// Verify dispatched messages
harness.Dispatched.Count.ShouldBe(1);
harness.Dispatched.All[0].Message.ShouldBeOfType<MyCommand>();

// Clean up
await harness.DisposeAsync();
```

`AddDiscoveredHandlers()` is generated at compile time by the source generator that ships in the
`Excalibur.Dispatch` package. It registers the handlers declared in the assembly that calls it, and it is
`internal` to that assembly. When your handlers live in the application assembly rather than the test
assembly, expose one public registration method from the application and call it from the test:

```csharp
// In the application assembly
public static class OrderingDispatchBuilderExtensions
{
    public static IDispatchBuilder AddOrderingHandlers(this IDispatchBuilder dispatch)
        => dispatch.AddDiscoveredHandlers();
}

// In the test
harness.ConfigureDispatch(d => d.AddOrderingHandlers());
```

The harness itself composes the reflection-based pipeline (its `Dispatcher` and `Services` members are
annotated `RequiresUnreferencedCode`), so it is intended for JIT-compiled test processes, not for a
trimmed or Native AOT build.

## DispatchTestHarness

Lazy-build service provider that accumulates DI registrations and builds the container on first access.

```csharp
var harness = new DispatchTestHarness();

// Configure services (accumulates until first access)
harness.ConfigureServices(services =>
{
    services.AddSingleton<IMyService, MyService>();
});

// Configure Dispatch pipeline
harness.ConfigureDispatch(d =>
{
    d.AddDiscoveredHandlers();
    d.UseMiddleware<MyAuditMiddleware>(); // any IDispatchMiddleware
});

// ServiceProvider built on first property access
var dispatcher = harness.Dispatcher;
var log = harness.Dispatched;
```

## MessageContextBuilder

Fluent API for creating test message contexts with custom properties, cancellation tokens, and metadata.

```csharp
var command = new MyCommand { Id = 123 };

var context = new MessageContextBuilder()
    .WithMessage(command)
    .WithUserId("user-123")
    .WithTenantId("tenant-42")
    .WithCorrelationId("corr-abc")
    .Build();

// Passing a context explicitly dispatches with that context instead of creating a new one.
await dispatcher.DispatchAsync(command, context, CancellationToken.None);
```

## IDispatchedMessageLog

In-memory log that captures all messages dispatched during tests.

```csharp
// Access via harness
var log = harness.Dispatched;

// Query dispatched messages
log.Count.ShouldBe(3);
log.Select<OrderCreated>().Count.ShouldBe(1);
log.Any<OrderCancelled>().ShouldBeFalse();
log.All.Count(m => m.Message is OrderUpdated).ShouldBe(2);

// Clear log between test phases
log.Clear();
```

## TestTrackingMiddleware

Spy middleware automatically registered by `DispatchTestHarness`. Captures all messages passing through the pipeline.

```csharp
// Automatically registered - no manual setup needed
var harness = new DispatchTestHarness();
harness.ConfigureDispatch(d => d.AddDiscoveredHandlers());

// Middleware captures messages as they flow through pipeline. A message is recorded when its
// pipeline completes, so a message a handler dispatches is recorded before the message that
// caused it: assert by type with Select<T>() rather than by position in All.
await harness.Dispatcher.DispatchAsync(new MyCommand(), CancellationToken.None);

// Verify via Dispatched log
harness.Dispatched.All.ShouldContain(m => m.Message is MyCommand);
```

## Integration with Testing.Shouldly

For fluent assertions, add the companion package:

```bash
dotnet add package Excalibur.Dispatch.Testing.Shouldly
```

```csharp
using Excalibur.Dispatch.Testing.Shouldly;

// Dispatched-message log
harness.Dispatched.ShouldHaveDispatched<OrderCreated>();
harness.Dispatched.ShouldNotHaveDispatched<OrderCancelled>();

// Transport doubles: sender is an InMemoryTransportSender, receiver an InMemoryTransportReceiver
sender.ShouldHaveSent(3);
receiver.ShouldHaveAcknowledged(2);
```

See [Excalibur.Dispatch.Testing.Shouldly](../Excalibur.Dispatch.Testing.Shouldly/README.md) for details.

## Complete Example

```csharp
public class OrderHandlerTests : IAsyncDisposable
{
    private readonly DispatchTestHarness _harness = new();

    public OrderHandlerTests()
    {
        _harness.ConfigureServices(services =>
        {
            services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
        });

        _harness.ConfigureDispatch(d =>
        {
            d.AddDiscoveredHandlers();
        });
    }

    [Fact]
    public async Task CreateOrder_ShouldDispatchOrderCreatedEvent()
    {
        // Arrange
        var command = new CreateOrderCommand { ProductId = 123, Quantity = 2 };

        // Act
        await _harness.Dispatcher.DispatchAsync(command, CancellationToken.None);

        // Assert: the log holds the command and the event its handler dispatched
        _harness.Dispatched.Any<CreateOrderCommand>().ShouldBeTrue();
        var evt = _harness.Dispatched.Select<OrderCreated>().ShouldHaveSingleItem()
            .Message.ShouldBeOfType<OrderCreated>();
        evt.ProductId.ShouldBe(123);
        evt.Quantity.ShouldBe(2);
    }

    public async ValueTask DisposeAsync()
    {
        await _harness.DisposeAsync();
    }
}
```

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

