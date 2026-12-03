#if (UseAws)
using Company.DispatchServerless.Messages;

using Excalibur.Dispatch.Configuration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Company.DispatchServerless;

/// <summary>
/// Configures services for AWS Lambda functions.
/// </summary>
public static class Startup
{
    private static readonly Lazy<IServiceProvider> ServiceProviderLazy = new(BuildServiceProvider);

    /// <summary>
    /// Gets the configured service provider.
    /// </summary>
    public static IServiceProvider ServiceProvider => ServiceProviderLazy.Value;

    private static IServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddConsole();
        });

        services.AddDispatch(dispatch =>
        {
            // Native AOT: handlers by name from the source generator, events through the generated context.
            dispatch.UseSourceGeneration(ServerlessJsonContext.Default);
#if (UseKafka)
            dispatch.UseKafka(kafka =>
            {
                kafka.BootstrapServers(Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS") ?? "localhost:9092");
            });
#elif (UseRabbitMQ)
            dispatch.UseRabbitMQ(rmq =>
            {
                rmq.ConnectionString(Environment.GetEnvironmentVariable("RABBITMQ_CONNECTION_STRING")
                    ?? throw new InvalidOperationException("RABBITMQ_CONNECTION_STRING is required."));
            });
#elif (UseAzureServiceBus)
            dispatch.UseAzureServiceBus(asb =>
            {
                asb.ConnectionString(Environment.GetEnvironmentVariable("AZURE_SERVICEBUS_CONNECTION_STRING")
                    ?? throw new InvalidOperationException("AZURE_SERVICEBUS_CONNECTION_STRING is required."));
                asb.ConfigureOptions(options => options.Sender.DefaultEntityName = Environment.GetEnvironmentVariable("AZURE_SERVICEBUS_ENTITY_NAME") ?? "orders");
            });
#elif (UseAwsSqs)
            dispatch.UseAwsSqs(sqs =>
            {
                sqs.UseRegion(Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1");
            });
#elif (UseGooglePubSub)
            dispatch.UseGooglePubSub(pubsub =>
            {
                pubsub.ProjectId(Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT") ?? "my-project");
            });
#endif
        });

        services.AddAwsLambdaServerless();

        // A container built without a host never starts hosted services, so the framework's
        // fail-fast startup checks (missing handlers, authorization wiring, invalid options) would
        // otherwise never run. ValidateStartupGates runs them now, during the cold start, so a
        // misconfiguration fails the init phase instead of the first invocation.
        return services.BuildServiceProvider().ValidateStartupGates();
    }
}
#elif (UseGcp)
using Excalibur.Dispatch.Configuration;

using Google.Cloud.Functions.Hosting;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: FunctionsStartup(typeof(Company.DispatchServerless.Startup))]

namespace Company.DispatchServerless;

/// <summary>
/// Configures services for Google Cloud Functions.
/// </summary>
public class Startup : FunctionsStartup
{
    /// <inheritdoc/>
    public override void ConfigureServices(WebHostBuilderContext context, IServiceCollection services)
    {
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddConsole();
        });

        services.AddDispatch(dispatch =>
        {
            dispatch.AddDiscoveredHandlers();
#if (UseKafka)
            dispatch.UseKafka(kafka =>
            {
                kafka.BootstrapServers(Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS") ?? "localhost:9092");
            });
#elif (UseRabbitMQ)
            dispatch.UseRabbitMQ(rmq =>
            {
                rmq.ConnectionString(Environment.GetEnvironmentVariable("RABBITMQ_CONNECTION_STRING")
                    ?? throw new InvalidOperationException("RABBITMQ_CONNECTION_STRING is required."));
            });
#elif (UseAzureServiceBus)
            dispatch.UseAzureServiceBus(asb =>
            {
                asb.ConnectionString(Environment.GetEnvironmentVariable("AZURE_SERVICEBUS_CONNECTION_STRING")
                    ?? throw new InvalidOperationException("AZURE_SERVICEBUS_CONNECTION_STRING is required."));
                asb.ConfigureOptions(options => options.Sender.DefaultEntityName = Environment.GetEnvironmentVariable("AZURE_SERVICEBUS_ENTITY_NAME") ?? "orders");
            });
#elif (UseAwsSqs)
            dispatch.UseAwsSqs(sqs =>
            {
                sqs.UseRegion(Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1");
            });
#elif (UseGooglePubSub)
            dispatch.UseGooglePubSub(pubsub =>
            {
                pubsub.ProjectId(Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT") ?? "my-project");
            });
#endif
        });

        services.AddGoogleCloudFunctionsServerless();
    }
}
#endif
