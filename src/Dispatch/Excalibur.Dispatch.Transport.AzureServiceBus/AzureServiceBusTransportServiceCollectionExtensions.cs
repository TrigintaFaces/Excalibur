// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Azure.Identity;
using Azure.Messaging.ServiceBus;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.AzureServiceBus;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport.Builders;
using Excalibur.Dispatch.Transport.Diagnostics;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Azure Service Bus transport with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// This class provides the single entry point for Azure Service Bus transport configuration.
/// </para>
/// <para>
/// Use <see cref="AddAzureServiceBusTransport(IServiceCollection, string, Action{IAzureServiceBusTransportBuilder})"/>
/// to register a named Azure Service Bus transport with full fluent configuration support.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddAzureServiceBusTransport("orders", sb =>
/// {
///     sb.ConnectionString("Endpoint=sb://...")
///       .ConfigureProcessor(processor => processor.MaxConcurrentCalls = 20)
///       .MapEntity&lt;OrderCreated&gt;("orders-topic");
/// });
/// </code>
/// </example>
public static class AzureServiceBusTransportServiceCollectionExtensions
{
	/// <summary>
	/// The default transport name when none is specified.
	/// </summary>
	public const string DefaultTransportName = "azure-servicebus";

	/// <summary>
	/// Adds an Azure Service Bus transport with the specified name and configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="name">The transport name for multi-transport routing.</param>
	/// <param name="configure">The transport configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="name"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This is the primary entry point for Azure Service Bus transport configuration.
	/// It provides access to all fluent builder APIs for sender, processor, and CloudEvents configuration.
	/// </para>
	/// <para>
	/// Named transports support multi-transport routing scenarios where different message
	/// types are routed to different Service Bus transports.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Named transport for multi-transport scenarios
	/// services.AddAzureServiceBusTransport("orders", sb =>
	/// {
	///     sb.ConnectionString("Endpoint=sb://orders.servicebus.windows.net/;...")
	///       .ConfigureProcessor(processor => processor.MaxConcurrentCalls = 20)
	///       .MapEntity&lt;OrderCreated&gt;("orders-topic");
	/// });
	///
	/// services.AddAzureServiceBusTransport("payments", sb =>
	/// {
	///     sb.ConnectionString("Endpoint=sb://payments.servicebus.windows.net/;...")
	///       .MapEntity&lt;PaymentReceived&gt;("payments-queue");
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddAzureServiceBusTransport(
		this IServiceCollection services,
		string name,
		Action<IAzureServiceBusTransportBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(configure);

		// Several registrations branch on configuration (which client credential, which receiver, whether
		// CloudEvents options are registered at all), so the values are needed eagerly, before the
		// container is built. The consumer's delegate is therefore applied twice, to two instances of the
		// SAME model: once here to decide the registrations, and once inside Configure below against the
		// instance the options system owns, which is what every resolved component reads. Applying one
		// delegate twice is not a copy — there is no field list to fall out of date. Options-configuration
		// delegates are already required to be re-runnable.
		var transportOptions = new AzureServiceBusOptions { Name = name };
		var builder = new AzureServiceBusTransportBuilder(transportOptions);
		configure(builder);

		// Fail fast on an invalid payload-size limit. MaxPayloadBytes lives on the builder-time
		// Processor options and is read directly at receiver construction, so its [Range] attribute is
		// never exercised by the ValidateOnStart pipeline. A zero/negative limit would silently reject
		// (dead-letter) every message; catch it here at registration instead of at runtime.
		if (transportOptions.Processor.MaxPayloadBytes is < 1)
		{
			throw new ArgumentException(
				"AzureServiceBusProcessorOptions.MaxPayloadBytes must be at least 1 byte when specified. " +
				"Set it to null to opt out of the payload-size limit.",
				nameof(configure));
		}

		// Register core Azure Service Bus services
		// Serialization is the application's choice, so no transport registers a serializer -- but every
		// transport message bus requires one. State the requirement here so a host missing it stops at
		// start-up naming the call that fixes it, rather than failing to activate the bus.
		// Serialization is the application's choice, so no transport registers a serializer -- but every
		// transport message bus requires one. State the requirement here so a host missing it stops at
		// start-up naming the call that fixes it, rather than failing to activate the bus.
		_ = services.RequirePayloadSerializer();

		RegisterAzureServiceBusServices(services, name, transportOptions);

		// Register Azure Service Bus options
		RegisterOptions(services, name, configure, builder.CloudEventsConfigure);

		// Register the transport adapter
		RegisterTransportAdapter(services, name);

		// Register ITransportSubscriber with telemetry decorator
		RegisterSubscriber(services, name, transportOptions);

		// Route the rich ITransportSender/ITransportReceiver classes through DI so they are
		// reachable on the AddAzureServiceBusTransport path instead of orphaned (shared-seam
		// wiring). Session-ordered consumption is layered by the child on this wired seam.
		RegisterTransportSenderReceiver(services, name, transportOptions);

		return services;
	}

	/// <summary>
	/// Adds an Azure Service Bus transport with the default name and configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The transport configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This overload uses the default transport name "azure-servicebus".
	/// Use the named overload for multi-transport scenarios.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Single transport scenario with default name
	/// services.AddAzureServiceBusTransport(sb =>
	/// {
	///     sb.ConnectionString("Endpoint=sb://...")
	///       .ConfigureProcessor(processor => processor.MaxConcurrentCalls = 20);
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddAzureServiceBusTransport(
		this IServiceCollection services,
		Action<IAzureServiceBusTransportBuilder> configure)
	{
		return services.AddAzureServiceBusTransport(DefaultTransportName, configure);
	}

	/// <summary>
	/// Registers the core Azure Service Bus services with the service collection.
	/// </summary>
	private static void RegisterAzureServiceBusServices(
		IServiceCollection services,
		string name,
		AzureServiceBusOptions transportOptions)
	{
		// Keyed by transport name: TryAddSingleton-by-type de-duplicates, so a second named Service
		// Bus transport contributed no registration and both names resolved the first transport's
		// client/bus, silently sending every named transport to the first transport's namespace.
		services.TryAddKeyedSingleton<ServiceBusClient>(name, (_, _) =>
		{
			if (!string.IsNullOrEmpty(transportOptions.ConnectionString))
			{
				var clientOptions = new ServiceBusClientOptions
				{
					TransportType = transportOptions.TransportType
				};
				return new ServiceBusClient(transportOptions.ConnectionString, clientOptions);
			}

			if (!string.IsNullOrEmpty(transportOptions.Namespace) && transportOptions.UseManagedIdentity)
			{
				var clientOptions = new ServiceBusClientOptions
				{
					TransportType = transportOptions.TransportType
				};
				return new ServiceBusClient(transportOptions.Namespace, new DefaultAzureCredential(), clientOptions);
			}

			throw new InvalidOperationException(
				"Azure Service Bus requires either a connection string or a fully-qualified namespace with managed identity.");
		});

		services.TryAddKeyedSingleton<AzureServiceBusMessageBus>(name, (sp, key) =>
		{
			var client = sp.GetRequiredKeyedService<ServiceBusClient>(key);
			var serializer = sp.GetRequiredService<IPayloadSerializer>();
			var options = sp.GetRequiredService<IOptionsMonitor<AzureServiceBusOptions>>().Get(transportOptions.Name);
			var logger = sp.GetRequiredService<ILogger<AzureServiceBusMessageBus>>();

			// The SDK sender stays behind ServiceBusSenderAdapter, the one place in the sender path that
			// touches the live SDK type, so the bus itself is substitutable at the seam.
			var sender = new ServiceBusSenderAdapter(
				client.CreateSender(options.Sender.DefaultEntityName ?? string.Empty));

			// Both are present only when CloudEvents was registered for this transport; the bus then publishes
			// the encoder's CloudEvent in place of its default envelope.
			return new AzureServiceBusMessageBus(
				sender, serializer, options, logger,
				sp.GetService<IEnvelopeCloudEventBridge>(),
				sp.GetService<ICloudEventEncoder<ServiceBusMessage>>());
		});
		_ = services.AddRemoteMessageBus(name, sp => sp.GetRequiredKeyedService<AzureServiceBusMessageBus>(name));

		// Unkeyed convenience registrations for the single-transport host. TryAdd*, so the
		// first-registered named transport wins -- a multi-transport host must resolve the keyed
		// client/bus by name instead.
		services.TryAddSingleton(sp => sp.GetRequiredKeyedService<ServiceBusClient>(name));
		services.TryAddSingleton(sp => sp.GetRequiredKeyedService<AzureServiceBusMessageBus>(name));
	}

	/// <summary>
	/// Registers options with the service collection.
	/// </summary>
	private static void RegisterOptions(
		IServiceCollection services,
		string name,
		Action<IAzureServiceBusTransportBuilder> configure,
		Action<AzureServiceBusCloudEventOptions>? configureCloudEvents)
	{
		// NAMED, so two transports of the same type no longer overwrite one another's configuration.
		// The builder is a view over the instance the options system owns: the consumer's own delegate
		// IS the configure delegate, so there is no second model and nothing to carry between them.
		_ = services.AddOptions<AzureServiceBusOptions>(name)
			.Configure(options =>
			{
				options.Name = name;
				configure(new AzureServiceBusTransportBuilder(options));
			})
			// PostConfigure, not Configure: Configure delegates run in registration order, so a consumer who
			// set ConnectionStringName in their own Configure after this call would have it read before it
			// was written. PostConfigure runs after every Configure for these options, whoever registered
			// them. IConfiguration arrives as a dependency rather than being resolved inside, which keeps
			// this off any reflective binding path.
			.PostConfigure<IServiceProvider>(ResolveConnectionStringFromConnectionName)
			.ValidateOnStart();

		static void ResolveConnectionStringFromConnectionName(
			AzureServiceBusOptions options, IServiceProvider serviceProvider)
		{
			if (string.IsNullOrWhiteSpace(options.ConnectionStringName))
			{
				return;
			}

			// IServiceProvider rather than IConfiguration: PostConfigure<TDep> resolves with
			// GetRequiredService, so depending on IConfiguration would make it mandatory for every consumer
			// of this transport, bare ServiceCollection included. It is only needed when a name was set.
			var configuration = serviceProvider.GetService<IConfiguration>()
				?? throw new InvalidOperationException(
					"The Azure Service Bus transport sets ConnectionStringName to "
					+ $"'{options.ConnectionStringName}', but no IConfiguration is registered to resolve it "
					+ "from. Register configuration, or set ConnectionString directly.");

			options.ConnectionString = TransportConnectionString.Require(
				configuration, options.ConnectionStringName, "Azure Service Bus");
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<AzureServiceBusOptions>, AzureServiceBusOptionsValidator>());

		// CloudEvents options are a separate registration with their own entry point, so the consumer's
		// delegate is handed straight to it rather than its values being copied through a nested duplicate.
		if (configureCloudEvents is not null)
		{
			_ = services.AddOptions<AzureServiceBusCloudEventOptions>(name)
				.Configure(configureCloudEvents)
				.ValidateOnStart();
		}
	}

	/// <summary>
	/// Registers the transport adapter with the service collection.
	/// </summary>
	private static void RegisterTransportAdapter(
		IServiceCollection services,
		string name)
	{
		// Create adapter options from transport options
		var adapterOptions = new AzureServiceBusTransportAdapterOptions { Name = name };

		_ = services.AddMetrics();
		TransportMeter.TryAddTo(services);

		// Register the transport adapter in DI for direct injection
		_ = services.AddSingleton(sp =>
		{
			var logger = sp.GetRequiredService<ILogger<AzureServiceBusTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<AzureServiceBusMessageBus>(name);
			return new AzureServiceBusTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register as a keyed service for multi-transport scenarios
		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var logger = sp.GetRequiredService<ILogger<AzureServiceBusTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<AzureServiceBusMessageBus>(name);
			return new AzureServiceBusTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register factory in TransportRegistry for lifecycle management
		// Uses keyed service resolution to support multi-transport scenarios
		var registry = ServiceCollectionTransportExtensions.GetOrCreateTransportRegistry(services);
		registry.RegisterTransportFactory(
			name,
			AzureServiceBusTransportAdapter.TransportTypeName,
			Excalibur.Dispatch.Transport.TransportLocality.Remote,
			sp => sp.GetRequiredKeyedService<AzureServiceBusTransportAdapter>(name));

		// Ensure hosted service lifecycle manager is registered (idempotent)
		_ = services.AddTransportAdapterLifecycle();
	}

	/// <summary>
	/// Registers the rich <see cref="ITransportSender"/> and <see cref="ITransportReceiver"/>
	/// implementations keyed by transport name so they are instantiated and reachable on the
	/// <c>AddAzureServiceBusTransport</c> path instead of orphaned. <c>TryAdd*</c> lets a
	/// consumer override the registration (Microsoft-first).
	/// </summary>
	/// <remarks>
	/// Unconditional registration is intentional: capabilities are
	/// lazy factory lambdas that construct no infrastructure at registration time, so the
	/// registered-iff-configured guard is scoped to eager-construct transports (GooglePubSub) only.
	/// See the authoritative contract on <c>AwsSqsTransportServiceCollectionExtensions.RegisterTransportSenderReceiver</c>.
	/// </remarks>
	private static void RegisterTransportSenderReceiver(
		IServiceCollection services,
		string name,
		AzureServiceBusOptions transportOptions)
	{
		// The sender publishes to its own entity; the receiver/session consume the PROCESSOR's entity
		// when one is configured, so a send/receive entity split is honored. Falling back to the
		// sender entity (then the transport name) preserves the symmetric single-entity convention.
		var senderEntityName = transportOptions.Sender.DefaultEntityName ?? name;
		var receiveEntityName = transportOptions.Processor.DefaultEntityName
			?? transportOptions.Sender.DefaultEntityName
			?? name;

		services.TryAddKeyedProtectedSender(name, (sp, _) =>
		{
			var client = sp.GetRequiredKeyedService<ServiceBusClient>(name);
			var sender = client.CreateSender(senderEntityName);
			var logger = sp.GetRequiredService<ILogger<ServiceBusTransportSender>>();
			return new ServiceBusTransportSender(sender, senderEntityName, logger).WithCloudEventEncoding();
		});

		services.TryAddKeyedProtectedReceiver(name, (sp, _) =>
		{
			var logger = sp.GetRequiredService<ILogger<ServiceBusTransportReceiver>>();

			if (transportOptions.Processor.RequiresSession)
			{
				var client = sp.GetRequiredKeyedService<ServiceBusClient>(name);

				//: consume session-enabled entities with per-session FIFO ordering. The
				// session-aware seam accepts one session at a time (AcceptNextSessionAsync) so messages
				// sharing a SessionId are delivered in order; the base receiver/ack/reject path is
				// unchanged (seam). Non-session consumers keep the plain receiver below.
				var sessionOptions = new ServiceBusSessionReceiverOptions
				{
					PrefetchCount = transportOptions.Processor.PrefetchCount,
					ReceiveMode = transportOptions.Processor.ReceiveMode,
				};
				return new ServiceBusTransportReceiver(
					new ServiceBusSessionReceiverSeam(client, receiveEntityName, sessionOptions, logger),
					receiveEntityName,
					logger,
					transportOptions.Processor.MaxPayloadBytes).WithCloudEventDecoding(CloudEventBinding.Amqp10);
			}

			// THE DEFAULT PATH DECODES TOO, and it did not. RequiresSession has no initialiser, so it is
			// false unless a consumer sets it -- making this branch the DEFAULT configuration, and it was
			// the only receive path with no decoding decorator at all. This transport DOES emit
			// CloudEvents, so a consumer publishing and consuming over Service Bus with default options got
			// them delivered as ordinary traffic, indistinguishable from a message that never carried the
			// markers.
			//
			// The binding is not a fresh choice: it is Amqp10 because the SESSION path above already
			// decodes this transport's own emission with Amqp10, and both paths read the same wire format
			// from the same sender. A receiver's session-ness does not change how the producer laid the
			// attributes out, so two bindings on one transport could only ever mean one of them is wrong.
			// The seam the session branch above already routes through, consulted here too. Constructing
			// the vendor receiver inline made this path the one branch of the transport with no
			// substitution point at all -- the session branch takes an IServiceBusReceiverSeam and this
			// one did not, so the DEFAULT configuration was the less testable of the two.
			// Resolved BEFORE the vendor client, so a consumer or a conformance suite that supplies a seam
			// never causes a client to be built for a connection it will not use.
			var seam = sp.GetKeyedService<IServiceBusReceiverSeam>(name)
				?? new ServiceBusReceiverAdapter(
					sp.GetRequiredKeyedService<ServiceBusClient>(name).CreateReceiver(receiveEntityName));

			return new ServiceBusTransportReceiver(seam, receiveEntityName, logger, transportOptions.Processor.MaxPayloadBytes)
				.WithCloudEventDecoding(CloudEventBinding.Amqp10);
		});
	}

	/// <summary>
	/// Registers a keyed <see cref="ITransportSubscriber"/> composed with telemetry.
	/// </summary>
	private static void RegisterSubscriber(
		IServiceCollection services,
		string name,
		AzureServiceBusOptions transportOptions)
	{
		_ = services.AddMetrics();
		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var client = sp.GetRequiredKeyedService<ServiceBusClient>(name);
			// Subscriber consumes the processor's entity when configured (send/receive split),
			// falling back to the sender entity then the transport name.
			var entityName = transportOptions.Processor.DefaultEntityName
				?? transportOptions.Sender.DefaultEntityName
				?? name;
			var processor = client.CreateProcessor(entityName, BuildProcessorOptions(transportOptions.Processor));
			var logger = sp.GetRequiredService<ILogger<ServiceBusTransportSubscriber>>();
			var nativeSubscriber = new ServiceBusTransportSubscriber(processor, entityName, logger, transportOptions.Processor.MaxPayloadBytes);

			var meter = sp.GetRequiredService<IMeterFactory>().Create(TransportTelemetryConstants.MeterName(name));
			var activitySource = new ActivitySource(TransportTelemetryConstants.ActivitySourceName(name));

			return new TransportSubscriberBuilder(nativeSubscriber.WithCloudEventDecoding(CloudEventBinding.Amqp10))
				.UseTelemetry(name, meter, activitySource)
				.Build();
		});
	}

	/// <summary>
	/// Projects the collected <see cref="AzureServiceBusProcessorOptions"/> onto the SDK
	/// <see cref="ServiceBusProcessorOptions"/> so the configured prefetch, concurrency, lock-renewal,
	/// receive mode, and auto-complete behavior are actually applied to the processor. Without this
	/// projection the processor is created with SDK defaults and every collected option is inert.
	/// </summary>
	/// <param name="processorOptions">The collected processor configuration.</param>
	/// <returns>A populated SDK <see cref="ServiceBusProcessorOptions"/>.</returns>
	internal static ServiceBusProcessorOptions BuildProcessorOptions(AzureServiceBusProcessorOptions processorOptions)
	{
		var options = new ServiceBusProcessorOptions
		{
			PrefetchCount = processorOptions.PrefetchCount,
			MaxConcurrentCalls = processorOptions.MaxConcurrentCalls,
			AutoCompleteMessages = processorOptions.AutoCompleteMessages,
			ReceiveMode = processorOptions.ReceiveMode,
		};

		// MaxAutoLockRenewalDuration is non-nullable on the SDK type (defaults to 5 minutes); only
		// override it when the consumer has supplied an explicit value, otherwise keep the SDK default.
		if (processorOptions.MaxAutoLockRenewalDuration is { } renewal)
		{
			options.MaxAutoLockRenewalDuration = renewal;
		}

		return options;
	}
}
