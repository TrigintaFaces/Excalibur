// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Azure;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;
using Excalibur.Dispatch.Transport;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Azure Event Hubs transport with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// This class provides the single entry point for Azure Event Hubs transport configuration.
/// </para>
/// <para>
/// Use <see cref="AddAzureEventHubsTransport(IServiceCollection, string, Action{IAzureEventHubsTransportBuilder})"/>
/// to register a named Azure Event Hubs transport with full fluent configuration support.
/// </para>
/// <para>
/// Azure Event Hubs is publish-only in this framework today: it produces conformant CloudEvents and has no
/// receive path. The registration contributes no receiver and no subscriber.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddAzureEventHubsTransport("telemetry", eh =>
/// {
///     eh.ConnectionString("Endpoint=sb://...")
///       .EventHubName("telemetry-hub");
/// });
/// </code>
/// </example>
public static class AzureEventHubsTransportServiceCollectionExtensions
{
	/// <summary>
	/// The default transport name when none is specified.
	/// </summary>
	public const string DefaultTransportName = "azure-eventhubs";

	/// <summary>
	/// Adds an Azure Event Hubs transport with the specified name and configuration.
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
	/// This is the primary entry point for Azure Event Hubs transport configuration.
	/// It provides access to all fluent builder APIs for Event Hub configuration.
	/// </para>
	/// <para>
	/// Named transports support multi-transport routing scenarios where different message
	/// types are routed to different Event Hubs.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Named transport for multi-transport scenarios
	/// services.AddAzureEventHubsTransport("telemetry", eh =>
	/// {
	///     eh.ConnectionString("Endpoint=sb://...")
	///       .EventHubName("telemetry-hub");
	/// });
	///
	/// services.AddAzureEventHubsTransport("analytics", eh =>
	/// {
	///     eh.FullyQualifiedNamespace("myns.servicebus.windows.net")
	///       .UseManagedIdentity()
	///       .EventHubName("analytics-hub");
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddAzureEventHubsTransport(
		this IServiceCollection services,
		string name,
		Action<IAzureEventHubsTransportBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(configure);

		// Create and configure options via builder
		var transportOptions = new AzureEventHubsTransportOptions { Name = name };
		var builder = new AzureEventHubsTransportBuilder(transportOptions);
		configure(builder);

		// Register core Azure Event Hubs services
		RegisterAzureEventHubsServices(services, name, transportOptions);

		// Register the transport adapter
		RegisterTransportAdapter(services, name);

		return services;
	}

	/// <summary>
	/// Adds an Azure Event Hubs transport with the default name and configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The transport configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This overload uses the default transport name "azure-eventhubs".
	/// Use the named overload for multi-transport scenarios.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Single transport scenario with default name
	/// services.AddAzureEventHubsTransport(eh =>
	/// {
	///     eh.ConnectionString("Endpoint=sb://...")
	///       .EventHubName("my-hub");
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddAzureEventHubsTransport(
		this IServiceCollection services,
		Action<IAzureEventHubsTransportBuilder> configure)
	{
		return services.AddAzureEventHubsTransport(DefaultTransportName, configure);
	}

	/// <summary>
	/// Resolves the Event Hubs connection string, preferring a connection NAME when one is configured.
	/// </summary>
	/// <remarks>
	/// The name wins over an explicitly set connection string: setting both is contradictory, and the name is
	/// the more specific instruction. A name that resolves to nothing is refused here rather than falling
	/// through to the managed-identity branch, which would turn a missing connection name into a confusing
	/// credential failure far from its cause.
	/// </remarks>
	private static string? ResolveEventHubsConnectionString(
		IServiceProvider serviceProvider,
		AzureEventHubsTransportOptions transportOptions)
	{
		if (string.IsNullOrWhiteSpace(transportOptions.ConnectionStringName))
		{
			return transportOptions.ConnectionString;
		}

		var configuration = serviceProvider.GetRequiredService<IConfiguration>();
		return TransportConnectionString.Require(
			configuration, transportOptions.ConnectionStringName, "Azure Event Hubs");
	}

	/// <summary>
	/// Registers the core Azure Event Hubs services with the service collection.
	/// </summary>
	private static void RegisterAzureEventHubsServices(
		IServiceCollection services,
		string name,
		AzureEventHubsTransportOptions transportOptions)
	{
		// Keyed by transport name: TryAddSingleton-by-type de-duplicates, so a second named Event
		// Hubs transport contributed no registration and both names resolved the first transport's
		// producer/bus, silently sending every named transport to the first transport's Event Hub.
		// Takes the provider rather than discarding it, because a connection NAME can only be resolved once
		// IConfiguration exists. The resolved value is a LOCAL: transportOptions is captured and shared by
		// every factory below, so writing the resolved string back into it would be a shared mutation.
		services.TryAddKeyedSingleton<EventHubProducerClient>(name, (serviceProvider, _) =>
		{
			var connectionString = ResolveEventHubsConnectionString(serviceProvider, transportOptions);

			if (!string.IsNullOrEmpty(connectionString))
			{
				return new EventHubProducerClient(connectionString, transportOptions.EventHubName);
			}

			if (!string.IsNullOrEmpty(transportOptions.FullyQualifiedNamespace) && transportOptions.UseManagedIdentity)
			{
				return new EventHubProducerClient(
					transportOptions.FullyQualifiedNamespace,
					transportOptions.EventHubName,
					new DefaultAzureCredential());
			}

			throw new InvalidOperationException(
				"Azure Event Hubs requires a ConnectionString, a ConnectionStringName naming one in configuration, "
				+ "or a FullyQualifiedNamespace with managed identity, and an EventHubName.");
		});

		// The bus depends on the framework-owned send seam, never on the SDK class. The adapter is a
		// keyed singleton beside the client so both share the client's lifetime, and a host that
		// substitutes the seam replaces one registration rather than intercepting a vendor type.
		services.TryAddKeyedSingleton<IEventHubProducer>(
			name,
			(sp, key) => new EventHubProducerAdapter(sp.GetRequiredKeyedService<EventHubProducerClient>(key)));

		services.TryAddKeyedSingleton<AzureEventHubMessageBus>(name, (sp, key) =>
		{
			var producer = sp.GetRequiredKeyedService<IEventHubProducer>(key);
			var serializer = sp.GetRequiredService<IPayloadSerializer>();
			var logger = sp.GetRequiredService<ILogger<AzureEventHubMessageBus>>();

			// Both are present only when CloudEvents was registered for Event Hubs; the bus then publishes
			// the encoder's CloudEvent in place of its default envelope.
			return new AzureEventHubMessageBus(
				producer, serializer, logger, transportOptions.EventHubName ?? string.Empty, transportOptions.PublishCloudEventAttributes,
				sp.GetService<IEnvelopeCloudEventBridge>(),
				sp.GetService<ICloudEventEncoder<EventData>>());
		});

		// Unkeyed convenience registrations for the single-transport host. TryAdd*, so the
		// first-registered named transport wins -- a multi-transport host must resolve the keyed
		// client/bus by name instead.
		services.TryAddSingleton(sp => sp.GetRequiredKeyedService<EventHubProducerClient>(name));
		services.TryAddSingleton(sp => sp.GetRequiredKeyedService<IEventHubProducer>(name));
		services.TryAddSingleton(sp => sp.GetRequiredKeyedService<AzureEventHubMessageBus>(name));
	}


	/// <summary>
	/// Registers the transport adapter with the service collection.
	/// </summary>
	private static void RegisterTransportAdapter(
		IServiceCollection services,
		string name)
	{
		// Create adapter options
		var adapterOptions = new AzureEventHubsTransportAdapterOptions { Name = name };

		_ = services.AddMetrics();
		TransportMeter.TryAddTo(services);

		// Register the transport adapter in DI for direct injection
		_ = services.AddSingleton(sp =>
		{
			var logger = sp.GetRequiredService<ILogger<AzureEventHubsTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<AzureEventHubMessageBus>(name);
			return new AzureEventHubsTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register as a keyed service for multi-transport scenarios
		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var logger = sp.GetRequiredService<ILogger<AzureEventHubsTransportAdapter>>();
			var messageBus = sp.GetRequiredKeyedService<AzureEventHubMessageBus>(name);
			return new AzureEventHubsTransportAdapter(logger, messageBus, sp, adapterOptions);
		});

		// Register factory in TransportRegistry for lifecycle management
		// Uses keyed service resolution to support multi-transport scenarios
		var registry = ServiceCollectionTransportExtensions.GetOrCreateTransportRegistry(services);
		registry.RegisterTransportFactory(
			name,
			AzureEventHubsTransportAdapter.TransportTypeName,
			Excalibur.Dispatch.Transport.TransportLocality.Remote,
			sp => sp.GetRequiredKeyedService<AzureEventHubsTransportAdapter>(name));

		// Ensure hosted service lifecycle manager is registered (idempotent)
		_ = services.AddTransportAdapterLifecycle();
	}
}

/// <summary>
/// Builder interface for fluent Azure Event Hubs transport configuration.
/// </summary>
public interface IAzureEventHubsTransportBuilder
{
	/// <summary>
	/// Sets the Event Hub connection string.
	/// </summary>
	/// <param name="connectionString">The connection string.</param>
	/// <returns>The builder for chaining.</returns>
	IAzureEventHubsTransportBuilder ConnectionString(string connectionString);

	/// <summary>
	/// Sets the fully qualified namespace for managed identity authentication.
	/// </summary>
	/// <param name="fullyQualifiedNamespace">The namespace (e.g., myns.servicebus.windows.net).</param>
	/// <returns>The builder for chaining.</returns>
	IAzureEventHubsTransportBuilder FullyQualifiedNamespace(string fullyQualifiedNamespace);

	/// <summary>
	/// Enables managed identity authentication.
	/// </summary>
	/// <returns>The builder for chaining.</returns>
	IAzureEventHubsTransportBuilder UseManagedIdentity();

	/// <summary>
	/// Sets the Event Hub name.
	/// </summary>
	/// <param name="eventHubName">The Event Hub name.</param>
	/// <returns>The builder for chaining.</returns>
	IAzureEventHubsTransportBuilder EventHubName(string eventHubName);

	/// <summary>
	/// Configures the Azure Event Hubs options.
	/// </summary>
	/// <param name="configure">The configuration action.</param>
	/// <returns>The builder for chaining.</returns>
	IAzureEventHubsTransportBuilder ConfigureOptions(Action<AzureEventHubsTransportOptions> configure);
}

/// <summary>
/// Implementation of the Azure Event Hubs transport builder.
/// </summary>
internal sealed class AzureEventHubsTransportBuilder : IAzureEventHubsTransportBuilder
{
	private readonly AzureEventHubsTransportOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="AzureEventHubsTransportBuilder"/> class.
	/// </summary>
	/// <param name="options">The transport options to configure.</param>
	public AzureEventHubsTransportBuilder(AzureEventHubsTransportOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <inheritdoc/>
	public IAzureEventHubsTransportBuilder ConnectionString(string connectionString)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		_options.ConnectionString = connectionString;
		return this;
	}

	/// <inheritdoc/>
	public IAzureEventHubsTransportBuilder FullyQualifiedNamespace(string fullyQualifiedNamespace)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);
		_options.FullyQualifiedNamespace = fullyQualifiedNamespace;
		return this;
	}

	/// <inheritdoc/>
	public IAzureEventHubsTransportBuilder UseManagedIdentity()
	{
		_options.UseManagedIdentity = true;
		return this;
	}

	/// <inheritdoc/>
	public IAzureEventHubsTransportBuilder EventHubName(string eventHubName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventHubName);
		_options.EventHubName = eventHubName;
		return this;
	}

	/// <inheritdoc/>
	public IAzureEventHubsTransportBuilder ConfigureOptions(Action<AzureEventHubsTransportOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(configure);
		configure(_options);
		return this;
	}
}

/// <summary>
/// Configuration options for Azure Event Hubs transport.
/// </summary>
public sealed class AzureEventHubsTransportOptions
{
	/// <summary>
	/// Gets or sets the transport name for multi-transport routing.
	/// </summary>
	public string? Name { get; set; }

	/// <summary>
	/// Gets or sets the Event Hub connection string.
	/// </summary>
	[Required]
	public string? ConnectionString { get; set; }

	/// <summary>
	/// Gets or sets the name of a connection string to take <see cref="ConnectionString"/> from, instead of
	/// setting that property directly.
	/// </summary>
	/// <value>
	/// The connection name to resolve from the <c>ConnectionStrings</c> configuration section, or
	/// <see langword="null"/> to use <see cref="ConnectionString"/> as given.
	/// </value>
	/// <remarks>
	/// Set this when the namespace is provisioned by a host that injects its connection string under a
	/// name -- a .NET Aspire app host that adds an Azure Event Hubs resource and references this project
	/// writes <c>ConnectionStrings__{name}</c> into it. Without this, that injected value is never read.
	/// The name wins over <see cref="ConnectionString"/>, and a name that resolves to nothing is refused
	/// rather than falling through to managed identity.
	/// </remarks>
	public string? ConnectionStringName { get; set; }

	/// <summary>
	/// Gets or sets the fully qualified namespace for managed identity authentication.
	/// </summary>
	public string? FullyQualifiedNamespace { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to use managed identity.
	/// </summary>
	public bool UseManagedIdentity { get; set; }

	/// <summary>
	/// Gets or sets the Event Hub name.
	/// </summary>
	public string? EventHubName { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether a published message is also a binary-mode CloudEvent.
	/// </summary>
	/// <value>
	/// <see langword="true"/> by default. Set <see langword="false"/> to publish the plain message, which carries
	/// no CloudEvents attributes.
	/// </value>
	/// <remarks>
	/// By default every message is a CloudEvent under the AMQP 1.0 binding (cloudEvents_ properties): <c>specversion</c> (<c>1.0</c>), <c>id</c> (the
	/// message id), <c>type</c> (the declared <c>[MessageName]</c>, or the CLR type's full name when none is
	/// declared), <c>source</c> (the destination) and <c>time</c>, with the serialized payload as the body and
	/// its media type as the data content type. Any consumer of that binding can type and deduplicate it.
	/// </remarks>
	public bool PublishCloudEventAttributes { get; set; } = true;
}
