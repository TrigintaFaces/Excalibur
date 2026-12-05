// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Remote Bus Sample (RabbitMQ)
// ============================
// This sample demonstrates how to configure Dispatch with a RabbitMQ transport
// and the Excalibur outbox/inbox processors for reliable remote messaging.
//
// Prerequisites:
// 1. Start RabbitMQ: docker run -p 5672:5672 -p 15672:15672 -e RABBITMQ_DEFAULT_USER=dispatch -e RABBITMQ_DEFAULT_PASS=dispatch rabbitmq:4-management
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

using RemoteBusSample;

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

	// Route PingEvent to RabbitMQ transport
	_ = dispatch.UseRouting(routing =>
		routing.Transport.Route<PingEvent>().To("rabbitmq"));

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
			_ = exchange.Name("dispatch.remote")
				.Type(RabbitMQExchangeType.Topic)
				.AutoDelete(true); // Auto-delete in development
		})
		.ConfigureCloudEvents(ce =>
		{
			ce.Exchange.Persistence = RabbitMqPersistence.Persistent;
		})
		// Declares the dead-letter exchange and reports it to the receiver, which is the pump's
		// precondition below.
		.ConfigureDeadLetter(deadLetter =>
		{
			_ = deadLetter.Exchange("dispatch.remote.dlx")
				.Queue("dispatch-remote-dead-letters")
				.RoutingKey("#");
		});
});

// Receiving is a separate registration: the transport above publishes, and the pump is what receives,
// runs each message through the dispatch pipeline to the handlers, and settles it.
builder.Services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 4);

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Starting Remote Bus Sample (RabbitMQ)...");
logger.LogInformation("Make sure RabbitMQ is running: docker run -p 5672:5672 -p 15672:15672 -e RABBITMQ_DEFAULT_USER=dispatch -e RABBITMQ_DEFAULT_PASS=dispatch rabbitmq:4-management");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Dispatch sample messages
// ============================================================
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

logger.LogInformation("Publishing sample PingEvent...");

var ping = new PingEvent("hello remote");
_ = await dispatcher.DispatchAsync(ping, context, cancellationToken: default).ConfigureAwait(false);
logger.LogInformation("Published: PingEvent Message={Message}", ping.Message);

// Also demonstrate the command handler (in-process, not routed to transport)
var command = new PingCommand { Text = "hello command" };
var result = await dispatcher.DispatchAsync(command, context, cancellationToken: default).ConfigureAwait(false);
logger.LogInformation("Command result: {Result}", result);

logger.LogInformation("Messages published. Press Ctrl+C to exit...");

// Wait for shutdown signal
await host.WaitForShutdownAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
