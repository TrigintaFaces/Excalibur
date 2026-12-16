// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Multi-Bus Sample (RabbitMQ + Kafka)
// ====================================
// This sample demonstrates how to register both RabbitMQ and Kafka transports
// and route different message types to each broker using Dispatch routing rules.
//
// Prerequisites:
// 1. Start RabbitMQ and Kafka: docker-compose up -d
// 2. Run the sample: dotnet run
//
// RabbitMQ Management UI: http://localhost:15672 (dispatch/dispatch)

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;
using Excalibur.Dispatch.Transport.RabbitMQ;
using Excalibur.Dispatch.ErrorHandling;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using MultiBusSample;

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
// Configure Dispatch with multi-transport routing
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

	// Route each event type to its dedicated transport
	_ = dispatch.UseRouting(routing =>
	{
		routing.Transport.Route<RabbitPingEvent>().To("rabbitmq");
		routing.Transport.Route<KafkaPingEvent>().To("kafka");
	});

	// Registering an inbox store below deduplicates nothing on its own. This places the middleware
	// that suppresses a message this host has already handled, which is what makes the store and its
	// drain do anything. Delivery is at least once, so the handler must be idempotent either way.
	_ = dispatch.UseInbox();
});

// ============================================================
// Configure outbox/inbox for reliable messaging
// ============================================================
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
var rabbitConnectionString = builder.Configuration["RabbitMq:ConnectionString"]
							?? "amqp://dispatch:dispatch@localhost:5672/";

builder.Services.AddRabbitMQTransport("rabbitmq", rmq =>
{
	_ = rmq.ConnectionString(rabbitConnectionString)
		// This sample talks to the plaintext broker from its docker-compose file, so it opts out of
		// the transport's secure-by-default posture explicitly. A deployment against a real broker
		// uses an 'amqps://' connection string and leaves this off.
		.RequireTls(false)
		.ConfigureExchange(exchange =>
		{
			_ = exchange.Name("dispatch.multibus")
				.Type(RabbitMQExchangeType.Topic)
				.AutoDelete(true); // Auto-delete in development
		})
		.ConfigureCloudEvents(ce =>
		{
			ce.Exchange.Persistence = RabbitMqPersistence.Persistent;
		})
		// Declares the dead-letter exchange and reports it to the receiver, without which the
		// RabbitMQ pump registered below refuses to start.
		.ConfigureDeadLetter(deadLetter =>
		{
			_ = deadLetter.Exchange("dispatch.multibus.dlx")
				.Queue("dispatch-multibus-dead-letters")
				.RoutingKey("#");
		});
});

// ============================================================
// Configure Kafka transport (Single Entry Point)
// ============================================================
var kafkaBootstrapServers = builder.Configuration["Kafka:BootstrapServers"]
							?? "localhost:9092";

builder.Services.AddKafkaTransport("kafka", kafka =>
{
	_ = kafka.BootstrapServers(kafkaBootstrapServers)
		// This sample talks to a local broker with no TLS listener, so it turns the requirement off
		// explicitly. Against a real cluster, delete this line and set the protocol instead:
		//     .UseSecurityProtocol(SecurityProtocol.SaslSsl)
		// Leaving it on is the default: the transport refuses to build a client that would carry
		// credentials and payloads in the clear.
		.RequireTls(false)
		.ConfigureProducer(producer =>
		{
			_ = producer.ClientId("dispatch-multibus-producer")
				.Acks(KafkaAckLevel.All);
		})
		.ConfigureConsumer(consumer =>
		{
			_ = consumer.GroupId("dispatch-multibus-consumer");
		})
		.MapTopic<KafkaPingEvent>("multibus-ping");
});

// Add CloudEvents support for Kafka
builder.Services.AddCloudEventsForKafka();

// ============================================================
// Receive: one pump per transport
// ============================================================
// Registering a transport gives this host a sender and a receiver for it; neither delivers anything
// to a handler on its own. A pump is per transport, so a host consuming from two brokers registers
// two -- each receives, runs its messages through the normal pipeline, and settles them. The pump
// refuses to start over a transport that reports no dead-letter destination, which is why each
// registration above or below declares one.
// Match the manager's administrative source to the mapped Kafka topic.
builder.Services.Configure<KafkaOptions>("kafka", options => options.Topic = "multibus-ping");
builder.Services.AddKafkaDeadLetterQueue("kafka", options => options.ConsumerGroupId = "dispatch-multibus-dlq");
builder.Services.AddTransportInboundPump("kafka", consumer => consumer.MaxConcurrentMessages = 4);
builder.Services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 4);

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("Starting Multi-Bus Sample (RabbitMQ + Kafka)...");
logger.LogInformation("Make sure both brokers are running: docker-compose up -d");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Dispatch sample messages to both transports
// ============================================================
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

logger.LogInformation("Publishing messages to RabbitMQ and Kafka...");

// Send to RabbitMQ
var rabbitPing = new RabbitPingEvent("hello rabbit");
_ = await dispatcher.DispatchAsync(rabbitPing, context, cancellationToken: default).ConfigureAwait(false);
logger.LogInformation("Published to RabbitMQ: {Text}", rabbitPing.Text);

// Send to Kafka
var kafkaPing = new KafkaPingEvent("hello kafka");
_ = await dispatcher.DispatchAsync(kafkaPing, context, cancellationToken: default).ConfigureAwait(false);
logger.LogInformation("Published to Kafka: {Text}", kafkaPing.Text);

// ============================================================
// Per-transport keyed seam (advanced, opt-in)
// ============================================================
// For a bespoke publishing path outside the routing rules — a custom relay,
// a health probe, a one-off publish — resolve a specific transport's
// ITransportSender directly, keyed by the name you passed to AddXTransport(name, …).
// Every transport package registers a keyed ITransportSender and ITransportReceiver
// under that name, guaranteed family-wide by a cross-transport DI regression test.
// See docs: transports/keyed-transport-seam.md
var rabbitSender = host.Services.GetRequiredKeyedService<ITransportSender>("rabbitmq");

var healthPing = TransportMessage.FromString("health-ping");
healthPing.Subject = "multibus.health";

var sendResult = await rabbitSender.SendAsync(healthPing, cancellationToken: default).ConfigureAwait(false);
await rabbitSender.FlushAsync(cancellationToken: default).ConfigureAwait(false);
logger.LogInformation(
	"Keyed RabbitMQ sender health-ping: success={IsSuccess} messageId={MessageId}",
	sendResult.IsSuccess,
	sendResult.MessageId);

logger.LogInformation("Messages published to both transports. Press Ctrl+C to exit...");

// Wait for shutdown signal
await host.WaitForShutdownAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
