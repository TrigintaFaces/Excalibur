using Company.DispatchWorker.Workers;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Observability.Metrics;
#if (UseKafka)
using Company.DispatchWorker;
using Company.DispatchWorker.Handlers;
using Confluent.Kafka;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Kafka;
#endif

public static class Program
{
    public static Task Main(string[] args) => CreateHostBuilder(args).Build().RunAsync();

    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args).ConfigureServices((hostContext, services) =>
        {
#if (UseKafka)
            var allowInsecureDevelopment = hostContext.Configuration.GetValue<bool>("Kafka:AllowInsecureDevelopment");
            if (allowInsecureDevelopment && !hostContext.HostingEnvironment.IsDevelopment())
            {
                throw new InvalidOperationException("Kafka:AllowInsecureDevelopment requires the Development environment.");
            }

            MessageTypeRegistry.RegisterType<OrderCreatedEvent>();
            services.AddInMemoryInboxStore();
#endif
            services.AddDispatch(dispatch =>
            {
                dispatch.AddDiscoveredHandlers();
#if (UseKafka)
                dispatch.WithSerialization(serialization => serialization
                    .Register(SystemTextJsonSerializer.Create(WorkerJsonContext.Default), SerializerIds.SystemTextJson)
                    .UseSystemTextJson());
                dispatch.UseInbox();
                dispatch.UseKafka(kafka =>
                {
                    kafka.BootstrapServers(hostContext.Configuration["Kafka:BootstrapServers"] ?? "localhost:9093")
                        .UseSecurityProtocol(allowInsecureDevelopment ? SecurityProtocol.Plaintext : SecurityProtocol.Ssl)
                        .RequireTls(!allowInsecureDevelopment)
                        .ConfigureConsumer(consumer => consumer
                            .GroupId(hostContext.Configuration["Kafka:GroupId"] ?? "dispatch-orders-worker")
                            .AutoOffsetReset(KafkaOffsetReset.Earliest)
                            .EnableAutoCommit(false))
                        .MapTopic<OrderCreatedEvent>(hostContext.Configuration["Kafka:Topic"] ?? "orders");
                });
#elif (UseRabbitMQ)
                dispatch.UseRabbitMQ(rmq =>
                {
                    rmq.ConnectionString(hostContext.Configuration["RabbitMQ:ConnectionString"]
                        ?? throw new InvalidOperationException("RabbitMQ:ConnectionString is required."));
                    // Declares the dead-letter exchange and reports it to the receiver. The pump below refuses
                    // to start without one, so removing this stops the worker consuming.
                    rmq.ConfigureDeadLetter(deadLetter => deadLetter
                        .Exchange(hostContext.Configuration["RabbitMQ:DeadLetterExchange"] ?? "orders.dlx")
                        .Queue(hostContext.Configuration["RabbitMQ:DeadLetterQueue"] ?? "orders-dead-letters")
                        .RoutingKey("#"));
                });
#elif (UseAzureServiceBus)
                dispatch.UseAzureServiceBus(asb =>
                {
                    asb.ConnectionString(hostContext.Configuration["AzureServiceBus:ConnectionString"]
                        ?? throw new InvalidOperationException("AzureServiceBus:ConnectionString is required."));
                    asb.ConfigureOptions(options => options.Sender.DefaultEntityName = hostContext.Configuration["AzureServiceBus:EntityName"] ?? "orders");
                });
#elif (UseAwsSqs)
                dispatch.UseAwsSqs(sqs =>
                {
                    sqs.UseRegion(hostContext.Configuration["AWS:Region"] ?? "us-east-1");
                    // ConfigureQueue must be called for the dead-letter setting to exist at all, and the pump
                    // below refuses to start unless the transport reports one. The queue itself is created by
                    // your infrastructure-as-code; this only names it.
                    sqs.ConfigureQueue(queue => queue.DeadLetterQueue(deadLetter => deadLetter
                        .QueueArn(hostContext.Configuration["AWS:DeadLetterQueueArn"]
                            ?? throw new InvalidOperationException("AWS:DeadLetterQueueArn is required to consume."))
                        .MaxReceiveCount(5)));
                });
#elif (UseGooglePubSub)
                dispatch.UseGooglePubSub(pubsub =>
                {
                    pubsub.ProjectId(hostContext.Configuration["GooglePubSub:ProjectId"] ?? "my-project");
                    // A receiver only exists for a subscription, and the pump below needs a dead-letter
                    // topic to settle messages that can never succeed.
                    pubsub.SubscriptionId(hostContext.Configuration["GooglePubSub:SubscriptionId"] ?? "orders-sub");
                    pubsub.EnableDeadLetter(hostContext.Configuration["GooglePubSub:DeadLetterTopicId"] ?? "orders-dead-letters");
                });
#endif
            });

            // Receiving is a separate registration from the transport. The transport above gives this worker
            // a sender and a receiver; the pump is what actually receives, runs each message through the
            // dispatch pipeline to your handlers, and settles it -- acknowledging a handled message,
            // dead-lettering one that can never succeed, and retrying the rest up to MaxDeliveryAttempts.
            // It refuses to start over a transport that reports no dead-letter destination, so each arm
            // below configures one. The in-memory default needs no pump: nothing leaves the process.
#if (UseKafka)
            // MapTopic routes orders; this matching named option selects the DLQ administrative source.
            services.Configure<KafkaOptions>("kafka", options =>
                options.Topic = hostContext.Configuration["Kafka:Topic"] ?? "orders");
            services.AddKafkaDeadLetterQueue("kafka");
            services.AddTransportInboundPump("kafka", consumer => consumer.MaxConcurrentMessages = 4);
#elif (UseRabbitMQ)
            services.AddTransportInboundPump("rabbitmq", consumer => consumer.MaxConcurrentMessages = 4);
#elif (UseAzureServiceBus)
            services.AddTransportInboundPump("azure-servicebus", consumer => consumer.MaxConcurrentMessages = 4);
#elif (UseAwsSqs)
            services.AddTransportInboundPump("aws-sqs", consumer => consumer.MaxConcurrentMessages = 4);
#elif (UseGooglePubSub)
            services.AddTransportInboundPump("google-pubsub", consumer => consumer.MaxConcurrentMessages = 4);
#endif

            // OpenTelemetry: one call registers all Dispatch meters + activity sources
            services.AddOpenTelemetry()
                .AddDispatchInstrumentation();

            services.AddHostedService<OrderProcessingWorker>();
        });
}
