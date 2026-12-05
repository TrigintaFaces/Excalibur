// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// RabbitMQ Transport Sample
// =========================
// This sample demonstrates how to use Excalibur.Dispatch.Transport.RabbitMQ for
// publishing and consuming messages via RabbitMQ.
//
// Prerequisites:
// 1. Start RabbitMQ: docker-compose up -d
// 2. Run the sample: dotnet run
//
// Management UI: http://localhost:15672 (dispatch/dispatch)

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.RabbitMQ;
using Excalibur.Dispatch.ErrorHandling;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using RabbitMQSample.Messages;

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
// Configure Dispatch with RabbitMQ routing
// ============================================================
// Serialization is the application's choice, so a transport package never registers one -- and every
// transport message bus needs it. AddPluggableSerialization seats the built-in System.Text.Json
// serializer; register your own IPayloadSerializer instead to choose a different wire format.
builder.Services.AddPluggableSerialization();

builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// Configure JSON serialization

	// Route OrderPlacedEvent to RabbitMQ transport
	_ = dispatch.UseRouting(routing =>
		routing.Transport.Route<OrderPlacedEvent>().To("rabbitmq"));

	// Registering an inbox store below deduplicates nothing on its own. This places the middleware
	// that suppresses a message this host has already handled, which is what makes the store and its
	// drain do anything. Delivery is at least once, so the handler must be idempotent either way.
	_ = dispatch.UseInbox();
});

// ============================================================
// Configure outbox/inbox for reliable messaging
// ============================================================
// The outbox pattern ensures messages are persisted before sending,
// providing at-least-once delivery guarantees.
builder.Services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
	outbox.UseInMemory().EnableBackgroundProcessing()));
builder.Services.AddInMemoryInboxStore();
// The inbox/outbox processors require an EXPLICIT dead-letter decision. There is no default, so
// that no deployment can ever silently discard a message it failed to deliver. This sample chooses
// discard because it has no durable store to dead-letter into; a real deployment should register a
// durable queue instead -- AddSqlServerDeadLetterQueue(o => o.ConnectionString = ...) -- so
// exhausted messages are kept for inspection and replay rather than dropped. SQL Server is the
// only durable IDeadLetterQueue the framework ships; on any other store, implement the interface.
builder.Services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);

builder.Services.AddInboxHostedService();

// ============================================================
// Configure RabbitMQ transport (Single Entry Point)
// ============================================================
// Get connection string from configuration, with fallback for local Docker
var connectionString = builder.Configuration["RabbitMq:ConnectionString"]
					   ?? "amqp://dispatch:dispatch@localhost:5672/";

builder.Services.AddRabbitMQTransport("rabbitmq", rmq =>
{
	_ = rmq.ConnectionString(connectionString)
		// This sample talks to the plaintext broker from its docker-compose file, so it opts out of
		// the transport's secure-by-default posture explicitly. A deployment against a real broker
		// uses an 'amqps://' connection string and leaves this off.
		.RequireTls(false)
		.ConfigureExchange(exchange =>
		{
			_ = exchange.Name("dispatch.events")
				.Type(RabbitMQExchangeType.Topic)
				.AutoDelete(true); // Auto-delete in development
		})
		.ConfigureCloudEvents(ce =>
		{
			ce.Exchange.Persistence = RabbitMqPersistence.Persistent;
		})
		// Declares the dead-letter exchange AND reports it to the receiver, which is what lets the
		// inbound pump below start: the pump refuses to run over a transport that cannot dead-letter,
		// because a message that fails for good would otherwise be dropped.
		.ConfigureDeadLetter(deadLetter =>
		{
			_ = deadLetter.Exchange("dispatch.dlx")
				.Queue("dispatch-dead-letters")
				.RoutingKey("#");
		});
});

// ============================================================
// Receive: deliver queued messages to the handlers
// ============================================================
// Registering the transport gives this host a sender and a receiver. Neither delivers anything to a
// handler on its own -- the pump does. It receives, runs each message through the normal pipeline
// (inbox, validation, authorization, tenancy), then settles it: acknowledge on success, dead-letter a
// message that can never succeed, retry the rest. Without this call the sample publishes to the
// broker and OrderPlacedHandler is never invoked.
builder.Services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 4);

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Starting RabbitMQ Sample...");
logger.LogInformation("Make sure RabbitMQ is running: docker-compose up -d");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Publish sample messages
// ============================================================
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

logger.LogInformation("Publishing sample OrderPlacedEvent messages...");

// Simulate multiple orders
var orders = new[]
{
	new OrderPlacedEvent("ORD-001", "CUST-100", 99.99m), new OrderPlacedEvent("ORD-002", "CUST-101", 249.50m),
	new OrderPlacedEvent("ORD-003", "CUST-100", 15.00m),
};

foreach (var order in orders)
{
	_ = await dispatcher.DispatchAsync(order, context, cancellationToken: default).ConfigureAwait(false);
	logger.LogInformation(
		"Published: OrderId={OrderId}, Amount={Amount:C}",
		order.OrderId,
		order.TotalAmount);
}

logger.LogInformation("Messages published. Check RabbitMQ Management UI at http://localhost:15672");
logger.LogInformation("Press Ctrl+C to exit...");

// Wait for shutdown signal
await host.WaitForShutdownAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
