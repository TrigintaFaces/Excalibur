// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// MessagePack Serialization Sample
// =================================
// This sample demonstrates MessagePack serialization with Excalibur.Dispatch.Serialization.MessagePack:
// - Binary serialization
// - Optional LZ4 compression; compare payload size and processing cost
// - Union types for polymorphic serialization
// - Source generation; verify native publishing and execution
//
// Prerequisites:
// 1. Run the sample: dotnet run

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using MessagePackSerializer = MessagePack.MessagePackSerializer;

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.ErrorHandling;

using MessagePack;

using MessagePackSample.Messages;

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
// Configure Dispatch with MessagePack serialization
// ============================================================
builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// The inbox store and hosted drain registered below do nothing without this call: UseInbox is what
	// places the middleware that suppresses an already-handled message.
	_ = dispatch.UseInbox();
});

// Register MessagePack as the pluggable serializer and set it as active.
// The AddMessagePackSerializer overload accepts MessagePackSerializerOptions
// so LZ4 compression can be configured inline.
var lz4Options = MessagePackSerializerOptions.Standard
	.WithSecurity(MessagePackSecurity.UntrustedData)
	.WithCompression(MessagePackCompression.Lz4BlockArray);
builder.Services.AddMessagePackSerializer(lz4Options);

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

logger.LogInformation("Starting MessagePack Serialization Sample...");
logger.LogInformation("");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Demonstrate MessagePack serialization with event dispatch
// ============================================================
logger.LogInformation("=== MessagePack Event Serialization Demo ===");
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
// Demonstrate binary serialization with compression
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== MessagePack Binary Format with LZ4 Compression ===");
logger.LogInformation("");

// Serialize without compression
var uncompressedOptions = MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);
var uncompressedBytes = MessagePackSerializer.Serialize(orderPlaced, uncompressedOptions);

// Serialize with LZ4 compression
var compressedBytes = MessagePackSerializer.Serialize(orderPlaced, lz4Options);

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
logger.LogInformation("  JSON text:             {JsonSize} bytes", jsonBytes.Length);
logger.LogInformation("  MessagePack binary:    {MsgPackSize} bytes ({Reduction:P1} smaller)", uncompressedBytes.Length,
	1.0 - ((double)uncompressedBytes.Length / jsonBytes.Length));
logger.LogInformation("  MessagePack + LZ4:     {LZ4Size} bytes ({Reduction:P1} smaller)", compressedBytes.Length,
	1.0 - ((double)compressedBytes.Length / jsonBytes.Length));

// ============================================================
// Demonstrate deserialization
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== MessagePack Deserialization Demo ===");
logger.LogInformation("");

var deserializedEvent = MessagePackSerializer.Deserialize<OrderPlacedEvent>(compressedBytes, lz4Options);

logger.LogInformation("Deserialized event from LZ4 compressed data:");
logger.LogInformation("  OrderId: {OrderId}", deserializedEvent.OrderId);
logger.LogInformation("  CustomerId: {CustomerId}", deserializedEvent.CustomerId);
logger.LogInformation("  TotalAmount: {Amount:C}", deserializedEvent.TotalAmount);
logger.LogInformation("  Items count: {Count}", deserializedEvent.Items.Count);

// ============================================================
// Demonstrate Union types for polymorphism
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Union Types for Polymorphism ===");
logger.LogInformation("");

logger.LogInformation("MessagePack Union allows polymorphic serialization:");
logger.LogInformation("");
logger.LogInformation("  [Union(0, typeof(OrderPlacedEvent))]");
logger.LogInformation("  [Union(1, typeof(OrderCancelledEvent))]");
logger.LogInformation("  [Union(2, typeof(OrderShippedEvent))]");
logger.LogInformation("  public interface IOrderEvent {{ }}");
logger.LogInformation("");

// Serialize different event types as base interface
IOrderEvent[] events =
[
	orderPlaced,
	new OrderCancelledEvent { OrderId = "ORD-2026-002", Reason = "Customer request", CancelledBy = "customer@example.com", },
	new OrderShippedEvent
	{
		OrderId = "ORD-2026-001",
		TrackingNumber = "1Z999AA10123456784",
		Carrier = "UPS",
		EstimatedDelivery = DateTimeOffset.UtcNow.AddDays(3),
	},
];

foreach (var evt in events)
{
	var bytes = MessagePackSerializer.Serialize(evt, uncompressedOptions);
	var deserialized = MessagePackSerializer.Deserialize<IOrderEvent>(bytes, uncompressedOptions);
	logger.LogInformation("  Serialized {Type} ({Bytes} bytes) -> Deserialized as {DeserializedType}",
		evt.GetType().Name,
		bytes.Length,
		deserialized.GetType().Name);
}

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
// Cross-language interoperability notes
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Cross-Language Support ===");
logger.LogInformation("");
logger.LogInformation("MessagePack supports multiple languages:");
logger.LogInformation("  - Python: msgpack-python");
logger.LogInformation("  - Java: msgpack-java");
logger.LogInformation("  - Go: msgpack (github.com/vmihailenco/msgpack)");
logger.LogInformation("  - Node.js: @msgpack/msgpack");
logger.LogInformation("  - Ruby: msgpack-ruby");
logger.LogInformation("");
logger.LogInformation("Note: Union types are C# MessagePack-specific.");
logger.LogInformation("For cross-language polymorphism, use a type discriminator field.");

// ============================================================
// Performance notes
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Performance Notes ===");
logger.LogInformation("");
logger.LogInformation("Legacy illustrative constants only: these are not measured results from this sample.");
logger.LogInformation("");
logger.LogInformation("  | Serializer      | Serialize (us) | Deserialize (us) | Size (bytes) |");
logger.LogInformation("  |-----------------|----------------|------------------|--------------|");
logger.LogInformation("  | JSON            | 15.2           | 18.7             | 245          |");
logger.LogInformation("  | Protobuf        | 5.1            | 4.8              | 98           |");
logger.LogInformation("  | MessagePack     | 3.8            | 3.2              | 112          |");
logger.LogInformation("  | MessagePack+LZ4 | 4.5            | 4.0              | 85           |");
logger.LogInformation("  | MemoryPack      | 1.2            | 0.8              | 86           |");
logger.LogInformation("Do not use these constants for rankings or capacity planning. Measure your actual payload and API.");
logger.LogInformation("");
logger.LogInformation("MessagePack excels when:");
logger.LogInformation("  - Binary serialization with optional compression suits the measured workload");
logger.LogInformation("  - Bandwidth matters (LZ4 compression available)");
logger.LogInformation("  - Cross-language support is needed");
logger.LogInformation("  - Polymorphic messages are common (Union types)");

logger.LogInformation("");
logger.LogInformation("Sample completed.");

// Wait for shutdown signal
// The demo is a fixed script, not a service: everything above has run, so stop the host and
// exit. Waiting for shutdown here would leave a finished sample sitting idle until killed.
await host.StopAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
