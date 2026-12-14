// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Kafka Transport Sample
// ======================
// This sample demonstrates how to use Excalibur.Dispatch.Transport.Kafka for
// publishing and consuming messages via Apache Kafka.
//
// Prerequisites:
// 1. Start Kafka: docker-compose up -d
// 2. Run the sample: dotnet run
//
// Kafka will be available at localhost:9092

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Kafka;
using Excalibur.Dispatch.ErrorHandling;

using KafkaSample.Messages;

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
// Configure Dispatch with Kafka routing
// ============================================================
// Serialization is the application's choice, so a transport package never registers one -- and every
// transport message bus needs it. AddPluggableSerialization seats the built-in System.Text.Json
// serializer; register your own IPayloadSerializer instead to choose a different wire format.
builder.Services.AddPluggableSerialization();

builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// CloudEvents serialization is chosen once, here. The AddCloudEventsForKafka() call further down
	// wires the Kafka CloudEvents binding but deliberately does not choose a serialization strategy on
	// your behalf; without this line it reports that at startup.
	// For a trimmed or ahead-of-time publish, pass a source-generated JsonSerializerContext instead:
	//   dispatch.AddCloudEvents(MyPayloadContext.Default);
	_ = dispatch.AddCloudEvents();

	// Configure JSON serialization

	// Route SensorReadingEvent to Kafka transport
	_ = dispatch.UseRouting(routing =>
		routing.Transport.Route<SensorReadingEvent>().To("kafka"));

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
// Configure Kafka transport (Single Entry Point)
// ============================================================
// Get bootstrap servers from configuration, with fallback for local Docker
var bootstrapServers = builder.Configuration["Kafka:BootstrapServers"]
					   ?? "localhost:9092";

builder.Services.AddKafkaTransport("kafka", kafka =>
{
	_ = kafka.BootstrapServers(bootstrapServers)
		// This sample talks to a local broker with no TLS listener, so it turns the requirement off
		// explicitly. Against a real cluster, delete this line and set the protocol instead:
		//     .UseSecurityProtocol(SecurityProtocol.SaslSsl)
		// Leaving it on is the default: the transport refuses to build a client that would carry
		// credentials and payloads in the clear.
		.RequireTls(false)
		.ConfigureProducer(producer =>
		{
			_ = producer.ClientId("dispatch-sensor-producer")
				.Acks(KafkaAckLevel.All)
				.CompressionType(KafkaCompressionType.Snappy);
		})
		.ConfigureConsumer(consumer =>
		{
			_ = consumer.GroupId("dispatch-sensor-consumer");
		})
		.MapTopic<SensorReadingEvent>("sensor-readings");
});

// Add CloudEvents support for Kafka (separate from transport builder)
builder.Services.AddCloudEventsForKafka();

// Deliver received records to the handlers. The pump refuses to start without a dead-letter destination,
// because a record that fails for good would otherwise be lost.
// MapTopic routes messages; the matching named Topic selects the DLQ's administrative source.
builder.Services.Configure<KafkaOptions>("kafka", options => options.Topic = "sensor-readings");
builder.Services.AddKafkaDeadLetterQueue("kafka", options => options.ConsumerGroupId = "dispatch-sensor-dlq");
builder.Services.AddTransportInboundPump("kafka", consumer => consumer.MaxConcurrentMessages = 4);

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Starting Kafka Sample...");
logger.LogInformation("Make sure Kafka is running: docker-compose up -d");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Publish sample messages
// ============================================================
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

logger.LogInformation("Publishing sample SensorReadingEvent messages...");

// Simulate sensor readings from multiple devices
var sensors = new[] { "SENSOR-001", "SENSOR-002", "SENSOR-003" };
var random = new Random(42);

for (var i = 0; i < 10; i++)
{
	var sensorId = sensors[i % sensors.Length];
	var reading = new SensorReadingEvent(
		SensorId: sensorId,
		Temperature: 20.0 + (random.NextDouble() * 10),
		Humidity: 40.0 + (random.NextDouble() * 30),
		Timestamp: DateTimeOffset.UtcNow);

	_ = await dispatcher.DispatchAsync(reading, context, cancellationToken: default).ConfigureAwait(false);
	logger.LogInformation(
		"Published: Sensor={SensorId}, Temp={Temperature:F1}°C",
		reading.SensorId,
		reading.Temperature);

	// Small delay between readings
	await Task.Delay(100).ConfigureAwait(false);
}

logger.LogInformation("Messages published to Kafka topic 'sensor-readings'");
logger.LogInformation("Press Ctrl+C to exit...");

// Wait for shutdown signal
await host.WaitForShutdownAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
