// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport.Azure;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Azure Service Bus request/reply pattern with the service collection.
/// </summary>
/// <remarks>
/// <para>
/// The request/reply pattern enables synchronous-style interactions over Azure Service Bus
/// using sessions for correlation. Requests are sent with a unique session ID, and replies
/// are received on a session-enabled queue filtered by that session ID.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddAzureServiceBusRequestReply&lt;MyRequestReplyClient&gt;(options =>
/// {
///     options.ReplyQueueName = "replies";
///     options.ReplyTimeout = TimeSpan.FromSeconds(30);
/// });
/// </code>
/// </example>
public static class RequestReplyServiceCollectionExtensions
{
	/// <summary>
	/// Adds the Azure Service Bus request/reply client with the specified configuration.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IRequestReplyClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure request/reply options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Registers <see cref="RequestReplyOptions"/> and <see cref="IRequestReplyClient"/>
	/// in the DI container. The reply queue must be session-enabled in Azure Service Bus.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddAzureServiceBusRequestReply<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		Action<RequestReplyOptions> configure)
		where TImplementation : class, IRequestReplyClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<RequestReplyOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RequestReplyOptions>, RequestReplyOptionsValidator>());

		services.AddSingleton<IRequestReplyClient, TImplementation>();

		return services;
	}

	/// <summary>
	/// Adds the Azure Service Bus request/reply client using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <typeparam name="TImplementation">
	/// The concrete type implementing <see cref="IRequestReplyClient"/>.
	/// </typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RequestReplyOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configuration"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddAzureServiceBusRequestReply<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
		this IServiceCollection services,
		IConfiguration configuration)
		where TImplementation : class, IRequestReplyClient
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<RequestReplyOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RequestReplyOptions>, RequestReplyOptionsValidator>());

		services.AddSingleton<IRequestReplyClient, TImplementation>();

		return services;
	}

	/// <summary>
	/// Adds the Azure Service Bus request/reply client using a factory delegate.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">The action to configure request/reply options.</param>
	/// <param name="factory">The factory delegate that creates the request/reply client instance.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/>, <paramref name="configure"/>, or <paramref name="factory"/> is null.
	/// </exception>
	public static IServiceCollection AddAzureServiceBusRequestReply(
		this IServiceCollection services,
		Action<RequestReplyOptions> configure,
		Func<IServiceProvider, IRequestReplyClient> factory)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);
		ArgumentNullException.ThrowIfNull(factory);

		_ = services.AddOptions<RequestReplyOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RequestReplyOptions>, RequestReplyOptionsValidator>());

		services.AddSingleton(factory);

		return services;
	}

	/// <summary>
	/// Adds the Azure Service Bus request/reply client using an <see cref="IConfiguration"/> section and a factory delegate.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RequestReplyOptions"/>.</param>
	/// <param name="factory">The factory delegate that creates the request/reply client instance.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/>, <paramref name="configuration"/>, or <paramref name="factory"/> is null.
	/// </exception>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddAzureServiceBusRequestReply(
		this IServiceCollection services,
		IConfiguration configuration,
		Func<IServiceProvider, IRequestReplyClient> factory)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);
		ArgumentNullException.ThrowIfNull(factory);

		_ = services.AddOptions<RequestReplyOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RequestReplyOptions>, RequestReplyOptionsValidator>());

		services.AddSingleton(factory);

		return services;
	}
}
