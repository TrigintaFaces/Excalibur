// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Kafka admin client support with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// Registers the <see cref="KafkaAdminOptions"/> and optionally a concrete
/// <see cref="IKafkaAdminClient"/> implementation for topic management operations.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddKafkaAdmin(options =>
/// {
///     options.BootstrapServers = "broker1:9092,broker2:9092";
///     options.OperationTimeout = TimeSpan.FromSeconds(30);
/// });
/// </code>
/// </example>
public static class KafkaAdminServiceCollectionExtensions
{
	/// <summary>
	/// Adds Kafka admin client support with the specified configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure admin client options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	public static IServiceCollection AddKafkaAdmin(
		this IServiceCollection services,
		Action<KafkaAdminOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<KafkaAdminOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaAdminOptions>, KafkaAdminOptionsValidator>());

		return services;
	}

	/// <summary>
	/// Adds Kafka admin client support using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="KafkaAdminOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configuration"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddKafkaAdmin(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<KafkaAdminOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaAdminOptions>, KafkaAdminOptionsValidator>());

		return services;
	}

	/// <summary>
	/// Adds a concrete Kafka admin client with the specified configuration.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IKafkaAdminClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure admin client options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	public static IServiceCollection AddKafkaAdmin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		Action<KafkaAdminOptions> configure)
		where TImplementation : class, IKafkaAdminClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<KafkaAdminOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaAdminOptions>, KafkaAdminOptionsValidator>());

		services.AddSingleton<IKafkaAdminClient, TImplementation>();

		return services;
	}

	/// <summary>
	/// Adds a concrete Kafka admin client using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IKafkaAdminClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="KafkaAdminOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configuration"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddKafkaAdmin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		IConfiguration configuration)
		where TImplementation : class, IKafkaAdminClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<KafkaAdminOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<KafkaAdminOptions>, KafkaAdminOptionsValidator>());

		services.AddSingleton<IKafkaAdminClient, TImplementation>();

		return services;
	}
}
