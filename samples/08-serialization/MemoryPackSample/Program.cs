// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// MemoryPack Serialization Sample
// ================================
// This sample demonstrates MemoryPack serialization with Excalibur.Dispatch.Serialization.MemoryPack:
// - Source-generated binary serialization
// - Source-generated serializers for maximum performance
// - Immutable type support with [MemoryPackConstructor]
// - NativeAOT/trimming compatibility
//
// Prerequisites:
// 1. Run the sample: dotnet run

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.ErrorHandling;

using MemoryPack;

using MemoryPackSample.Messages;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Build configuration
var builder = new HostApplicationBuilder(args);

// Add appsettings.json configuration
builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);

// Configure logging for visibility
builder.Services.AddLogging(logging =>
{
	_ = logging.AddConsole();
	_ = logging.SetMinimumLevel(LogLevel.Information);
});

// ============================================================
// Configure Dispatch with MemoryPack serialization (default)
// ============================================================
builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// The inbox store and hosted drain registered below do nothing without this call: UseInbox is what
	// places the middleware that suppresses an already-handled message.
	_ = dispatch.UseInbox();
});

// Register MemoryPack as the active serializer (replaces default JSON).
builder.Services.AddMemoryPackSerializer();

// ============================================================
// Configure outbox/inbox for reliable messaging
// ============================================================
// AddInMemoryOutboxStore() is the in-memory provider's own entry point. The generic
// AddOutbox<TStore>() cannot be used with it: the store's constructor is internal, so container
// activation has nothing public to call and the host fails to start.
builder.Services.AddInMemoryOutboxStore();
builder.Services.AddInMemoryInboxStore();
// The inbox/outbox processors require an EXPLICIT dead-letter decision. There is no default, so
// that no deployment can ever silently discard a message it failed to deliver. This sample chooses
// discard because it has no durable store to dead-letter into; a real deployment should register a
// durable queue instead -- AddSqlServerDeadLetterQueue(o => o.ConnectionString = ...) -- so
// exhausted messages are kept for inspection and replay rather than dropped. SQL Server is the
// only durable IDeadLetterQueue the framework ships; on any other store, implement the interface.
builder.Services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);

builder.Services.AddInboxHostedService();

// AddOutboxHostedService() is deliberately NOT called here.
//
// The outbox background service drains staged messages through an IOutboxPublisher, and a
// publisher needs a transport (Kafka, RabbitMQ, Azure Service Bus, ...). This sample registers the
// in-memory outbox store to show the composition shape, but nothing is staged into it: staging takes
// dispatch.UseOutbox() on the pipeline or an event-sourced repository that writes the store, and this
// sample wires neither. It registers no transport either, so starting the drain would abort startup:
//   Unable to resolve service for type 'Excalibur.Dispatch.IOutboxPublisher'
// Register the transport and AddOutboxHostedService() together -- see
// samples/04-reliability/OutboxPattern for the full stage-and-drain path.

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

logger.LogInformation("Starting MemoryPack Serialization Sample...");
logger.LogInformation("");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Demonstrate MemoryPack serialization with event dispatch
// ============================================================
logger.LogInformation("=== MemoryPack Event Serialization Demo ===");
logger.LogInformation("");

// Create an order placed event with multiple items
var orderPlaced = new OrderPlacedEvent
{
	EventId = Guid.NewGuid(),
	OrderId = "ORD-2026-001",
	CustomerId = "CUST-12345",
	Items =
	[
		new OrderItem
		{
			ProductSku = "WIDGET-001", ProductName = "Premium Widget", Quantity = 2, UnitPrice = 49.99m,
		},
		new OrderItem
		{
			ProductSku = "GADGET-002", ProductName = "Smart Gadget", Quantity = 1, UnitPrice = 199.99m,
		}
	],
	TotalAmount = 299.97m,
	OccurredAt = DateTimeOffset.UtcNow,
};

logger.LogInformation("Dispatching OrderPlacedEvent...");
await dispatcher.DispatchAsync(orderPlaced, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(300).ConfigureAwait(false);

// ============================================================
// Demonstrate binary serialization performance
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== MemoryPack Binary Format Performance ===");
logger.LogInformation("");

// Serialize with MemoryPack
var memoryPackBytes = MemoryPackSerializer.Serialize(orderPlaced);

// Compare with JSON
var jsonString = System.Text.Json.JsonSerializer.Serialize(new
{
	orderPlaced.EventId,
	orderPlaced.OrderId,
	orderPlaced.CustomerId,
	orderPlaced.TotalAmount,
	Items = orderPlaced.Items.Select(i => new { i.ProductSku, i.ProductName, i.Quantity, i.UnitPrice }),
});
var jsonBytes = System.Text.Encoding.UTF8.GetBytes(jsonString);

logger.LogInformation("Serialization Size Comparison:");
logger.LogInformation("  JSON text:        {JsonSize} bytes", jsonBytes.Length);
logger.LogInformation("  MemoryPack:       {MemPackSize} bytes ({Reduction:P1} smaller)", memoryPackBytes.Length,
	1.0 - ((double)memoryPackBytes.Length / jsonBytes.Length));

// ============================================================
// Demonstrate span-based deserialization
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Span-Based Deserialization Demo ===");
logger.LogInformation("");

// MemoryPack supports ReadOnlySpan-based deserialization
ReadOnlySpan<byte> span = memoryPackBytes;
var deserializedEvent = MemoryPackSerializer.Deserialize<OrderPlacedEvent>(span);

logger.LogInformation("Deserialized event from binary data:");
logger.LogInformation("  OrderId: {OrderId}", deserializedEvent.OrderId);
logger.LogInformation("  CustomerId: {CustomerId}", deserializedEvent.CustomerId);
logger.LogInformation("  TotalAmount: {Amount:C}", deserializedEvent.TotalAmount);
logger.LogInformation("  Items count: {Count}", deserializedEvent.Items.Count);

// ============================================================
// Demonstrate immutable type with constructor
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Immutable Type Serialization ===");
logger.LogInformation("");

var orderCompleted = new OrderCompletedEvent(
	Guid.NewGuid(),
	"ORD-2026-001",
	DateTimeOffset.UtcNow,
	299.97m);

var completedBytes = MemoryPackSerializer.Serialize(orderCompleted);
var deserializedCompleted = MemoryPackSerializer.Deserialize<OrderCompletedEvent>(completedBytes);

logger.LogInformation("Immutable event with [MemoryPackConstructor]:");
logger.LogInformation("  Original OrderId: {OrderId}", orderCompleted.OrderId);
logger.LogInformation("  Deserialized OrderId: {OrderId}", deserializedCompleted.OrderId);
logger.LogInformation("  Values match: {Match}", orderCompleted.OrderId == deserializedCompleted.OrderId);

logger.LogInformation("Dispatching OrderCompletedEvent...");
await dispatcher.DispatchAsync(orderCompleted, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(300).ConfigureAwait(false);

// ============================================================
// Dispatch additional events
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Additional Event Types Demo ===");
logger.LogInformation("");

// Ship the order
var orderShipped = new OrderShippedEvent
{
	EventId = Guid.NewGuid(),
	OrderId = "ORD-2026-001",
	TrackingNumber = "1Z999AA10123456784",
	Carrier = "UPS",
	EstimatedDelivery = DateTimeOffset.UtcNow.AddDays(3),
	OccurredAt = DateTimeOffset.UtcNow,
};

logger.LogInformation("Dispatching OrderShippedEvent...");
await dispatcher.DispatchAsync(orderShipped, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(300).ConfigureAwait(false);

// Cancel another order
var orderCancelled = new OrderCancelledEvent
{
	EventId = Guid.NewGuid(),
	OrderId = "ORD-2026-002",
	Reason = "Customer requested cancellation - found better price elsewhere",
	CancelledBy = "customer@example.com",
	OccurredAt = DateTimeOffset.UtcNow,
};

logger.LogInformation("Dispatching OrderCancelledEvent...");
await dispatcher.DispatchAsync(orderCancelled, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(300).ConfigureAwait(false);

// ============================================================
// Source generation and AOT notes
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Source Generation & AOT Support ===");
logger.LogInformation("");
logger.LogInformation("MemoryPack uses source generation for:");
logger.LogInformation("  - Generated serialization code; total allocation depends on the API and payload");
logger.LogInformation("  - Publish and execute the complete NativeAOT/trimmed sample to verify compatibility");
logger.LogInformation("  - Generated serializers for annotated types; verify remaining paths and dependencies");
logger.LogInformation("");
logger.LogInformation("Requirements:");
logger.LogInformation("  - [MemoryPackable] attribute on types");
logger.LogInformation("  - 'partial' keyword on classes");
logger.LogInformation("  - [MemoryPackConstructor] for immutable types");

// ============================================================
// Performance notes
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Performance Notes ===");
logger.LogInformation("");
logger.LogInformation("Legacy illustrative constants only: these are not measured results from this sample.");
logger.LogInformation("");
logger.LogInformation("  | Serializer      | Serialize (ns/1KB) | Deserialize (ns/1KB) | Size (bytes) |");
logger.LogInformation("  |-----------------|--------------------|--------------------- |--------------|");
logger.LogInformation("  | JSON            | 15,200             | 18,700               | 245          |");
logger.LogInformation("  | Protobuf        | 5,100              | 4,800                | 98           |");
logger.LogInformation("  | MessagePack     | 3,800              | 3,200                | 112          |");
logger.LogInformation("  | MessagePack+LZ4 | 4,500              | 4,000                | 85           |");
logger.LogInformation("  | MemoryPack      | 150                | 120                  | 86           |");
logger.LogInformation("Do not use these constants for rankings or capacity planning. Measure your actual payload and API.");
logger.LogInformation("");
logger.LogInformation("MemoryPack excels when:");
logger.LogInformation("  - .NET-to-.NET source-generated binary serialization suits the measured workload");
logger.LogInformation("  - Memory pressure must be minimized");
logger.LogInformation("  - .NET-to-.NET communication only");
logger.LogInformation("  - NativeAOT deployment is needed");

// ============================================================
// When to use MemoryPack
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== When to Use MemoryPack ===");
logger.LogInformation("");
logger.LogInformation("Best for:");
logger.LogInformation("  - Internal .NET-to-.NET communication");
logger.LogInformation("  - Event sourcing and Outbox persistence");
logger.LogInformation("  - Maximum performance requirements");
logger.LogInformation("  - AOT/NativeAOT deployments");
logger.LogInformation("");
logger.LogInformation("Consider alternatives when:");
logger.LogInformation("  - Cross-language consumers (use MessagePack or Protobuf)");
logger.LogInformation("  - Human-readable debugging (use JSON)");
logger.LogInformation("  - Schema-based contracts (use Protobuf)");

logger.LogInformation("");
logger.LogInformation("Sample completed.");

// Wait for shutdown signal
// The demo is a fixed script, not a service: everything above has run, so stop the host and
// exit. Waiting for shutdown here would leave a finished sample sitting idle until killed.
await host.StopAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
