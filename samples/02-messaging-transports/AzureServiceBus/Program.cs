// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Azure Service Bus Transport Sample
// ===================================
// This sample demonstrates how to use Excalibur.Dispatch.Transport.AzureServiceBus for
// publishing and consuming messages via Azure Service Bus.
//
// Prerequisites:
// 1. Create an Azure Service Bus namespace in Azure Portal
// 2. Create a queue named "dispatch-orders"
// 3. Update appsettings.json with your connection string
// 4. Run the sample: dotnet run
//
// For local development without Azure:
// - Use Azure Service Bus Emulator: https://docs.microsoft.com/azure/service-bus-messaging/overview-emulator
// - Or use Azurite for basic testing scenarios

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using AzureServiceBusSample.Messages;

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.ErrorHandling;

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
// Configure Dispatch with Azure Service Bus routing
// ============================================================
// Serialization is the application's choice, so a transport package never registers one, and the
// transport's message bus cannot be built without it. AddPluggableSerialization seats the built-in
// System.Text.Json serializer; register your own IPayloadSerializer to choose a different wire format.
builder.Services.AddPluggableSerialization();

builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// Configure JSON serialization

	// Route OrderPlacedEvent to Azure Service Bus transport
	_ = dispatch.UseRouting(routing =>
		routing.Transport.Route<OrderPlacedEvent>().To("azureservicebus"));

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
// Configure Azure Service Bus transport
// ============================================================
// Get configuration from appsettings.json
var connectionString = builder.Configuration["AzureServiceBus:ConnectionString"]
					   ?? throw new InvalidOperationException(
						   "Azure Service Bus connection string not configured. " +
						   "Set 'AzureServiceBus:ConnectionString' in appsettings.json or environment variable.");

var queueName = builder.Configuration["AzureServiceBus:QueueName"] ?? "dispatch-orders";

builder.Services.AddAzureServiceBusTransport("azureservicebus", sb =>
{
	_ = sb.ConnectionString(connectionString)
		// The transport requires a default entity to send to; a host without one is refused at start-up.
		.ConfigureSender(sender => sender.DefaultEntityName = queueName)
		.MapEntity<OrderPlacedEvent>(queueName)
		.ConfigureProcessor(processor =>
		{
			processor.DefaultEntityName = queueName;
			processor.MaxConcurrentCalls = int.TryParse(
				builder.Configuration["AzureServiceBus:MaxConcurrentCalls"],
				out var concurrent)
				? concurrent
				: 10;
			processor.PrefetchCount = int.TryParse(
				builder.Configuration["AzureServiceBus:PrefetchCount"],
				out var prefetch)
				? prefetch
				: 50;
		});
});

// ============================================================
// Receive: deliver queued messages to the handlers
// ============================================================
// The processor options above tune HOW messages are fetched; they do not start fetching. The pump
// does: it receives, runs each message through the normal pipeline (inbox, validation, authorization,
// tenancy), then settles it -- complete on success, dead-letter a message that can never succeed,
// abandon the rest for redelivery. Service Bus always has a dead-letter sub-queue, so unlike the other
// brokers this needs no extra dead-letter configuration to satisfy the pump.
builder.Services.AddTransportInboundPump("azureservicebus", consumer => consumer.MaxConcurrentMessages = 10);

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Starting Azure Service Bus Sample...");
logger.LogInformation("Ensure your Azure Service Bus namespace is configured in appsettings.json");
logger.LogInformation("Queue: {QueueName}", queueName);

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

logger.LogInformation("Messages published to Azure Service Bus queue: {QueueName}", queueName);
logger.LogInformation("Press Ctrl+C to exit...");

// Wait for shutdown signal
await host.WaitForShutdownAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
