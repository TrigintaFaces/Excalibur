// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Saga;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Services;
using Excalibur.Saga.Storage;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring saga timeout services.
/// </summary>
public static class SagaTimeoutServiceCollectionExtensions
{
	/// <summary>
	/// Adds the saga timeout delivery background service with in-memory storage.
	/// Use this for testing and development scenarios.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// <para>
	/// This method registers:
	/// <list type="bullet">
	/// <item><description><see cref="InMemorySagaTimeoutStore"/> as <see cref="ISagaTimeoutStore"/></description></item>
	/// <item><description><see cref="SagaTimeoutDeliveryService"/> as a hosted service</description></item>
	/// <item><description>Default <see cref="SagaTimeoutOptions"/> configuration</description></item>
	/// </list>
	/// </para>
	/// <para>
	/// <b>Warning:</b> In-memory storage does not persist timeouts across process restarts.
	/// Use <c>AddSqlServerSagaTimeoutStore</c> for production deployments.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddSagaTimeoutDelivery(this IServiceCollection services)
	{
		return services.AddSagaTimeoutDelivery(_ => { });
	}

	/// <summary>
	/// Adds the saga timeout delivery background service with in-memory storage and custom options.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">An action to configure timeout options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSagaTimeoutDelivery(
		this IServiceCollection services,
		Action<SagaTimeoutOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		// Register options with validation
		_ = services.AddOptions<SagaTimeoutOptions>()
			.Configure(configure)
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SagaTimeoutOptions>, SagaTimeoutOptionsValidator>());

		// The in-memory store takes a required ITenantContext and is registered here by type, so it must
		// resolve. This registers the single-tenant default only when no context exists yet, so a
		// multi-tenant host keeps its own.
		_ = services.AddDefaultTenantContext();

		// Register in-memory store as default (can be overridden)
		services.TryAddSingleton<InMemorySagaTimeoutStore>();
		services.TryAddSingleton<ISagaTimeoutStore>(sp => sp.GetRequiredService<InMemorySagaTimeoutStore>());

		// The delivery service resolves every timeout message type through this registry, so the
		// entry point that registers the service must guarantee it. TryAdd yields to AddSagas(),
		// which registers the same instance the AddSaga<T>() calls populate.
		services.TryAddSingleton<ISagaTypeRegistry, SagaTypeRegistry>();

		AddTimeoutStorePrerequisite(services);

		// Register hosted service
		_ = services.AddHostedService<SagaTimeoutDeliveryService>();

		return services;
	}

	/// <summary>
	/// Adds the saga timeout delivery background service with in-memory storage
	/// using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind options from.</param>
	/// <returns>The service collection for chaining.</returns>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddSagaTimeoutDelivery(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		// Register options with validation
		_ = services.AddOptions<SagaTimeoutOptions>()
			.Bind(configuration)
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SagaTimeoutOptions>, SagaTimeoutOptionsValidator>());

		// The in-memory store takes a required ITenantContext and is registered here by type, so it must
		// resolve. This registers the single-tenant default only when no context exists yet, so a
		// multi-tenant host keeps its own.
		_ = services.AddDefaultTenantContext();

		// Register in-memory store as default (can be overridden)
		services.TryAddSingleton<InMemorySagaTimeoutStore>();
		services.TryAddSingleton<ISagaTimeoutStore>(sp => sp.GetRequiredService<InMemorySagaTimeoutStore>());

		// The delivery service resolves every timeout message type through this registry, so the
		// entry point that registers the service must guarantee it. TryAdd yields to AddSagas(),
		// which registers the same instance the AddSaga<T>() calls populate.
		services.TryAddSingleton<ISagaTypeRegistry, SagaTypeRegistry>();

		AddTimeoutStorePrerequisite(services);

		// Register hosted service
		_ = services.AddHostedService<SagaTimeoutDeliveryService>();

		return services;
	}

	/// <summary>
	/// Adds the saga timeout delivery background service without registering a timeout store.
	/// Use this when you register a custom <see cref="ISagaTimeoutStore"/> implementation separately.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">An action to configure timeout options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSagaTimeoutDeliveryService(
		this IServiceCollection services,
		Action<SagaTimeoutOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Register options with validation
		var optionsBuilder = services.AddOptions<SagaTimeoutOptions>();
		if (configure is not null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		_ = optionsBuilder.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SagaTimeoutOptions>, SagaTimeoutOptionsValidator>());

		// The delivery service resolves every timeout message type through this registry, so the
		// entry point that registers the service must guarantee it. TryAdd yields to AddSagas(),
		// which registers the same instance the AddSaga<T>() calls populate.
		services.TryAddSingleton<ISagaTypeRegistry, SagaTypeRegistry>();

		AddTimeoutStorePrerequisite(services);

		// Register hosted service only (store must be registered separately)
		AddDeliveryServiceRequiringAStore(services);

		return services;
	}

	/// <summary>
	/// Adds the saga timeout delivery background service without registering a timeout store,
	/// using an <see cref="IConfiguration"/> section.
	/// Use this when you register a custom <see cref="ISagaTimeoutStore"/> implementation separately.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind options from.</param>
	/// <returns>The service collection for chaining.</returns>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddSagaTimeoutDeliveryService(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<SagaTimeoutOptions>()
			.Bind(configuration)
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SagaTimeoutOptions>, SagaTimeoutOptionsValidator>());

		// The delivery service resolves every timeout message type through this registry, so the
		// entry point that registers the service must guarantee it. TryAdd yields to AddSagas(),
		// which registers the same instance the AddSaga<T>() calls populate.
		services.TryAddSingleton<ISagaTypeRegistry, SagaTypeRegistry>();

		AddTimeoutStorePrerequisite(services);

		// Register hosted service only (store must be registered separately)
		AddDeliveryServiceRequiringAStore(services);

		return services;
	}

	// Registered BEFORE the delivery service: hosted services start in registration order, and a host
	// pairing a durable saga store with the in-memory timeout store must be refused before the pump runs.
	private static void AddTimeoutStorePrerequisite(IServiceCollection services)
	{
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, Excalibur.Saga.DependencyInjection.SagaTimeoutStorePrerequisiteValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, Excalibur.Saga.DependencyInjection.SagaTimeoutStorePrerequisiteValidator>());
	}

	// Through a factory, so that a host which registered no timeout store is told so by name when it
	// starts. Registered by type, the same host fails as an unresolvable service, and only where the
	// container validates its registrations; elsewhere it fails the same way on start with no remedy named.
	private static void AddDeliveryServiceRequiringAStore(IServiceCollection services) =>
		_ = services.AddHostedService(static provider => new SagaTimeoutDeliveryService(
			provider.GetService<ISagaTimeoutStore>() ?? throw new InvalidOperationException(
				"Saga timeout delivery is registered but no ISagaTimeoutStore is. AddSagaTimeoutDeliveryService() "
				+ "registers the delivery service alone: register a timeout store before the host starts, or call "
				+ "AddSagaTimeoutDelivery() instead, which registers the in-memory store with it."),
			provider,
			provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SagaTimeoutDeliveryService>>(),
			provider.GetRequiredService<IOptions<SagaTimeoutOptions>>(),
			provider.GetRequiredService<ISagaTypeRegistry>()));
}
