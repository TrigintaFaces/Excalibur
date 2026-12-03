// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Multi-Provider Queue Processor Sample
// Demonstrates consuming from transport providers with MSSQL event store and ElasticSearch projections
//
// All transport providers use single entry points:
// - Azure Service Bus (AddAzureServiceBusTransport)
// - Kafka (AddKafkaTransport)
// - RabbitMQ (AddRabbitMQTransport)
// - AWS SQS (AddAwsSqsTransport)
// - Google Pub/Sub (AddGooglePubSubTransport)

#pragma warning disable CA1506 // Avoid excessive class coupling - acceptable for sample Program.cs

using Excalibur.Dispatch.Configuration;
using Excalibur.EventSourcing.SqlServer;

using MultiProviderQueueProcessor.Domain;
using MultiProviderQueueProcessor.Infrastructure;
using MultiProviderQueueProcessor.Projections;

var builder = Host.CreateApplicationBuilder(args);

// =============================================================================
// 1. Configure Event Store (SQL Server)
// =============================================================================
var eventStoreConnectionString = builder.Configuration.GetConnectionString("EventStore")
	?? throw new InvalidOperationException("EventStore connection string is required");

builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
	es.UseSqlServer(sql =>
	{
		sql.ConnectionString(eventStoreConnectionString)
		   .EventStoreTable("EventStoreEvents")
		   .SnapshotStoreTable("EventStoreSnapshots");
	});

	// IEventSourcedRepository<Order> exists only once the aggregate is registered here.
	es.AddRepository<Order>(_ => new Order());
}));

// Register aggregate repositories
builder.Services.AddScoped<OrderRepository>();

// =============================================================================
// 2. Configure ElasticSearch Projections
// =============================================================================
// Note: ElasticSearch services require configuration section "ElasticSearch" with:
// - Url, Urls[], or CloudId for connection
// - Optional: Username/Password, ApiKey, or Base64ApiKey for auth (required with CloudId)
// See Excalibur.Data.ElasticSearch for full configuration options.
builder.Services.AddElasticsearchServices(
	builder.Configuration,
	registry: null);

// Add projection services if needed
builder.Services.AddElasticSearchProjectionManagement(builder.Configuration);

// The event handlers write the order read model through this updater.
builder.Services.AddSingleton<IOrderProjectionUpdater, ElasticOrderProjectionUpdater>();

// =============================================================================
// 3. Configure Dispatch Pipeline with Transport Providers
// =============================================================================

var messagingConfig = builder.Configuration.GetSection("CloudMessaging");

// Register Dispatch with assembly scanning - discovers all handlers implementing
// IActionHandler<>, IEventHandler<>, IDocumentHandler<>
// Serialization is the application's choice, so a transport package never registers one -- and every
// transport message bus needs it. AddPluggableSerialization seats the built-in System.Text.Json
// serializer; register your own IPayloadSerializer instead to choose a different wire format.
builder.Services.AddPluggableSerialization();

builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});

// Register event types so the serializer resolves them without an assembly scan.
builder.Services.AddEventTypesFromAssembly(typeof(Program).Assembly);

// =============================================================================
// 3b. Configure Transport Providers (Single Entry Points)
// =============================================================================

// Azure Service Bus
var azureConfig = messagingConfig.GetSection("Providers:azure-servicebus");
var azureConnectionString = azureConfig["ConnectionString"];
if (!string.IsNullOrEmpty(azureConnectionString))
{
	_ = builder.Services.AddAzureServiceBusTransport("azure-servicebus", asb =>
	{
		_ = asb.ConnectionString(azureConnectionString)
			.ConfigureProcessor(processor =>
			{
				processor.MaxConcurrentCalls = azureConfig.GetValue("MaxConcurrentCalls", 10);
				processor.PrefetchCount = azureConfig.GetValue("PrefetchCount", 20);
			})
			.MapEntity<object>(azureConfig["QueueName"] ?? "dispatch-events");
	});
}

// Kafka
var kafkaConfig = messagingConfig.GetSection("Providers:kafka");
var kafkaServers = kafkaConfig["BootstrapServers"];
if (!string.IsNullOrEmpty(kafkaServers))
{
	_ = builder.Services.AddKafkaTransport("kafka", kafka =>
	{
		_ = kafka.BootstrapServers(kafkaServers)
			// Local broker with no TLS listener. Against a real cluster, delete this line and set
			// the protocol instead: .UseSecurityProtocol(SecurityProtocol.SaslSsl)
			.RequireTls(false)
			.ConfigureConsumer(consumer =>
			{
				_ = consumer.GroupId(kafkaConfig["GroupId"] ?? "processor-group");
			})
			.MapTopic<object>(kafkaConfig["Topic"] ?? "events");
	});
}

// RabbitMQ
var rabbitConfig = messagingConfig.GetSection("Providers:rabbitmq");
var rabbitConnectionString = rabbitConfig["ConnectionString"];
if (!string.IsNullOrEmpty(rabbitConnectionString))
{
	_ = builder.Services.AddRabbitMQTransport("rabbitmq", rmq =>
	{
		_ = rmq.ConnectionString(rabbitConnectionString)
			// The sample's configured broker is plaintext, so it opts out of the transport's
			// secure-by-default posture explicitly. A real broker uses an 'amqps://' string.
			.RequireTls(false)
			.ConfigureQueue(queue =>
			{
				_ = queue.Name(rabbitConfig["QueueName"] ?? "dispatch-events")
					.PrefetchCount((ushort)rabbitConfig.GetValue("PrefetchCount", 10));
			});
	});
}

// =============================================================================
// 4. Additional Transports (Single Entry Points)
// =============================================================================

// AWS SQS
// Note: AWS region is configured via AWS SDK defaults (environment, credentials file, or IAM role)
var awsConfig = messagingConfig.GetSection("Providers:aws-sqs");
var awsQueueUrl = awsConfig["QueueUrl"];
if (!string.IsNullOrEmpty(awsQueueUrl))
{
	_ = builder.Services.AddAwsSqsTransport("aws-sqs", sqs =>
	{
		_ = sqs.ConfigureQueue(queue =>
			{
				_ = queue.ReceiveWaitTimeSeconds(awsConfig.GetValue("WaitTimeSeconds", 20))
					.VisibilityTimeout(TimeSpan.FromSeconds(awsConfig.GetValue("VisibilityTimeout", 30)));
			})
			.MapQueue<object>(awsQueueUrl);
	});
}

// Google Pub/Sub
var pubsubConfig = messagingConfig.GetSection("Providers:google-pubsub");
if (!string.IsNullOrEmpty(pubsubConfig["ProjectId"]))
{
	_ = builder.Services.AddGooglePubSubTransport("google-pubsub", pubsub =>
	{
		_ = pubsub.ProjectId(pubsubConfig["ProjectId"])
			.TopicId(pubsubConfig["TopicId"] ?? "dispatch-events")
			.SubscriptionId(pubsubConfig["SubscriptionId"] ?? "dispatch-processor");
	});
}

// =============================================================================
// 5. Build and Run
// =============================================================================
var host = builder.Build();

// Report required SQL provisioning and initialize Elasticsearch indices (development only)
if (builder.Environment.IsDevelopment())
{
	await host.Services.InitializeDatabaseAsync();
}

await host.RunAsync();

// =============================================================================
// Supporting Types
// =============================================================================

namespace MultiProviderQueueProcessor
{
	/// <summary>
	/// Transport configuration options.
	/// </summary>
	public class TransportOptions
	{
		public string DefaultTransport { get; set; } = "azure-servicebus";
	}
}
