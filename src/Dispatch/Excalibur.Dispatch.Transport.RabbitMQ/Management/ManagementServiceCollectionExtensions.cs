// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering RabbitMQ Management API client with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// The RabbitMQ Management plugin exposes an HTTP API for monitoring and managing
/// the broker. These extensions register the <see cref="RabbitMqManagementOptions"/>
/// and optionally the <see cref="IRabbitMqManagementClient"/> implementation.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddRabbitMqManagement(options =>
/// {
///     options.BaseUrl = "http://rabbitmq:15672";
///     options.Username = "admin";
///     options.Password = "secret";
/// });
/// </code>
/// </example>
public static class ManagementServiceCollectionExtensions
{
	/// <summary>
	/// Adds RabbitMQ Management API client support with the specified configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure management options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Registers <see cref="RabbitMqManagementOptions"/> in the DI container with
	/// <see cref="IValidateOptions{TOptions}"/> validation and startup validation.
	/// The management client implementation should be registered separately as <see cref="IRabbitMqManagementClient"/>.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddRabbitMqManagement(
		this IServiceCollection services,
		Action<RabbitMqManagementOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<RabbitMqManagementOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqManagementOptions>, RabbitMqManagementOptionsValidator>());

		return services;
	}

	/// <summary>
	/// Adds RabbitMQ Management API client support using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RabbitMqManagementOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configuration"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddRabbitMqManagement(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<RabbitMqManagementOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqManagementOptions>, RabbitMqManagementOptionsValidator>());

		return services;
	}

	/// <summary>
	/// Adds a concrete RabbitMQ Management API client with the specified configuration.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IRabbitMqManagementClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure management options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	public static IServiceCollection AddRabbitMqManagement<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		Action<RabbitMqManagementOptions> configure)
		where TImplementation : class, IRabbitMqManagementClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<RabbitMqManagementOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqManagementOptions>, RabbitMqManagementOptionsValidator>());

		services.AddSingleton<IRabbitMqManagementClient, TImplementation>();

		return services;
	}

	/// <summary>
	/// Adds a concrete RabbitMQ Management API client using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IRabbitMqManagementClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RabbitMqManagementOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configuration"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddRabbitMqManagement<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		IConfiguration configuration)
		where TImplementation : class, IRabbitMqManagementClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<RabbitMqManagementOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqManagementOptions>, RabbitMqManagementOptionsValidator>());

		services.AddSingleton<IRabbitMqManagementClient, TImplementation>();

		return services;
	}
}
