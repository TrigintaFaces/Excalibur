// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Configuration.Transport;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

using IBindingConfigBuilder = Excalibur.Dispatch.Configuration.ITransportBindingBuilder;
using Transport = Excalibur.Dispatch.Configuration.Transport;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring transport bindings with IServiceCollection.
/// </summary>
public static class ServiceCollectionTransportExtensions
{
	/// <summary>
	/// Adds event binding configuration to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Configuration action for bindings. </param>
	/// <returns> The service collection for fluent configuration. </returns>
	public static IServiceCollection AddEventBindings(
		this IServiceCollection services,
		Action<IBindingConfigBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		// Ensure single registry instances across all calls
		var transportRegistry = GetOrCreateTransportRegistry(services);
#pragma warning disable CA2000 // Dispose objects before losing scope - ownership transferred to DI container
		var bindingRegistry = GetOrCreateBindingRegistry(services);
#pragma warning restore CA2000

		// Create and configure binding builder. FromTransport() now accepts pending
		// factories as well as materialized adapters; the binding registry records
		// any truly-unknown references and the BindingRegistrationValidator reports
		// them at host start via ValidateOnStart.
		var bindingBuilder = new Transport.BindingConfigurationBuilder(transportRegistry, bindingRegistry);
		configure(bindingBuilder);

		// Wire a ValidateOnStart hook so missing-transport references fail fast at
		// host start with a clear, named error rather than at first dispatch.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<BindingRegistrationValidationOptions>, BindingRegistrationValidator>());
		_ = services.AddOptions<BindingRegistrationValidationOptions>().ValidateOnStart();

		return services;
	}

	/// <summary>
	/// Gets the existing <see cref="ITransportRegistry"/> from DI or creates and registers a new one.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The singleton <see cref="ITransportRegistry"/> instance. </returns>
	/// <remarks>
	/// <para>
	/// This method is public to allow transport-specific packages to register their adapters
	/// with the shared <see cref="ITransportRegistry"/>. Using this method ensures that all
	/// transport adapters are managed by the same registry instance, enabling unified lifecycle
	/// management via <see cref="TransportAdapterHostedService"/>.
	/// </para>
	/// </remarks>
	public static ITransportRegistry GetOrCreateTransportRegistry(IServiceCollection services)
	{
		// Check if already registered
		var existingDescriptor =
			services.FirstOrDefault(d => d.ServiceType == typeof(ITransportRegistry) && d.GetImplementationInstance() is not null);

		if (existingDescriptor?.GetImplementationInstance() is TransportRegistry existing)
		{
			return existing;
		}

		// Create new instance and register as both ITransportRegistry (public contract)
		// and TransportRegistry (internal, for lifecycle/admin operations within this assembly)
		var registry = new TransportRegistry();
		services.TryAddSingleton<ITransportRegistry>(registry);
		services.TryAddSingleton(registry);
		return registry;
	}

	/// <summary>
	/// Adds transport adapter lifecycle management as a hosted service.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Optional configuration action for hosted service options. </param>
	/// <returns> The service collection for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// This registers a hosted service that manages the lifecycle of transport adapters.
	/// Adapters are started when the application starts and gracefully stopped when
	/// the application shuts down, with a configurable drain timeout for pending messages.
	/// </para>
	/// <para>
	/// Usage example:
	/// <code>
	/// services.AddTransportAdapterLifecycle(opts =>
	/// {
	///     opts.DrainTimeoutSeconds = 60;
	///     opts.ThrowOnStartupFailure = true;
	/// });
	/// </code>
	/// </para>
	/// </remarks>
	public static IServiceCollection AddTransportAdapterLifecycle(
		this IServiceCollection services,
		Action<TransportAdapterHostedServiceOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Ensure registry exists
		_ = GetOrCreateTransportRegistry(services);

		// Configure options
		if (configure is not null)
		{
			_ = services.Configure(configure);
		}
		else
		{
			_ = services.Configure<TransportAdapterHostedServiceOptions>(static _ => { });
		}

		// Register hosted service
		_ = services.AddHostedService<TransportAdapterHostedService>();

		return services;
	}

	/// <summary>
	/// Adds transport startup validation to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Optional configuration action for validation options. </param>
	/// <returns> The service collection for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// This registers a hosted service that validates transport configuration at startup.
	/// Validation includes checking that a default transport is configured when multiple
	/// transports are registered.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddTransportValidation(
		this IServiceCollection services,
		Action<TransportValidationOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		var options = new TransportValidationOptions();
		configure?.Invoke(options);

		services.TryAddSingleton(options);

		// The validator reads the registry, so make sure there is one, as the sibling registrations do.
		_ = GetOrCreateTransportRegistry(services);
		_ = services.AddHostedService<TransportStartupValidator>();

		return services;
	}

	/// <summary>
	/// Requires at least one transport to be registered, failing fast at startup otherwise. A discoverable
	/// fluent shorthand for <c>AddTransportValidation(o =&gt; o.RequireAtLeastOneTransport = true)</c>.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for fluent configuration. </returns>
	/// <remarks>
	/// Named <c>RequireAtLeastOneTransport</c> (not <c>RequireRemoteTransport</c>) because the guarantee is
	/// "one or more transports registered" — it does not distinguish local (in-memory) from remote transports.
	/// Idempotent and order-independent: if transport validation was already added, this sets the flag on the
	/// existing options; otherwise it registers validation with the flag enabled.
	/// </remarks>
	public static IServiceCollection RequireAtLeastOneTransport(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var existing = services
			.FirstOrDefault(static d => d.ServiceType == typeof(TransportValidationOptions))?
			.GetImplementationInstance() as TransportValidationOptions;

		if (existing is not null)
		{
			existing.RequireAtLeastOneTransport = true;
			return services;
		}

		return services.AddTransportValidation(static o => o.RequireAtLeastOneTransport = true);
	}

	/// <summary>
	/// Adds multi-transport health checks to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Optional configuration action for health check options. </param>
	/// <param name="name"> The health check name. Default is "transports". </param>
	/// <param name="failureStatus"> The failure status to report. Default is Unhealthy. </param>
	/// <param name="tags"> Optional tags for the health check. Default includes "transport" and "ready". </param>
	/// <param name="timeout"> Optional timeout for the health check. </param>
	/// <returns> The service collection for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// This health check monitors all transports registered in the <see cref="ITransportRegistry"/>.
	/// It reports the aggregate health status of all transports and provides detailed status
	/// for each individual transport in the health check data.
	/// </para>
	/// <para>
	/// Usage example:
	/// <code>
	/// services.AddMultiTransportHealthChecks(opts =>
	/// {
	///     opts.RequireAtLeastOneTransport = true;
	///     opts.RequireDefaultTransportHealthy = true;
	/// });
	/// </code>
	/// </para>
	/// </remarks>
	public static IServiceCollection AddMultiTransportHealthChecks(
		this IServiceCollection services,
		Action<MultiTransportHealthCheckOptions>? configure = null,
		string name = "transports",
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null,
		TimeSpan? timeout = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		var options = new MultiTransportHealthCheckOptions();
		configure?.Invoke(options);

		services.TryAddSingleton(options);

		// Ensure registry exists
		_ = GetOrCreateTransportRegistry(services);

		_ = services.AddHealthChecks().Add(new HealthCheckRegistration(
			name,
			sp =>
			{
				var registry = sp.GetRequiredService<ITransportRegistry>();
				var healthCheckOptions = sp.GetService<MultiTransportHealthCheckOptions>()
										 ?? new MultiTransportHealthCheckOptions();
				return new MultiTransportHealthCheck(registry, healthCheckOptions);
			},
			failureStatus ?? HealthStatus.Unhealthy,
			tags ?? ["transport", "messaging", "ready"],
			timeout));

		return services;
	}

	/// <summary>
	/// Gets the existing <see cref="TransportBindingRegistry"/> from DI or creates and registers a new one.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The singleton <see cref="TransportBindingRegistry"/> instance. </returns>
	private static TransportBindingRegistry GetOrCreateBindingRegistry(IServiceCollection services)
	{
		// Check if already registered
		var existingDescriptor =
			services.FirstOrDefault(d => d.ServiceType == typeof(TransportBindingRegistry) && d.GetImplementationInstance() is not null);

		if (existingDescriptor?.GetImplementationInstance() is TransportBindingRegistry existing)
		{
			return existing;
		}

		// Create new instance and register
		// Note: CA2000 suppressed - ownership transferred to DI container as singleton
#pragma warning disable CA2000
		var registry = new TransportBindingRegistry();
#pragma warning restore CA2000
		services.TryAddSingleton(registry);
		return registry;
	}
}
