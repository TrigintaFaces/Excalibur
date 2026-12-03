// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering RabbitMQ dead letter queue services with the service collection.
/// </summary>
public static class RabbitMqDeadLetterServiceCollectionExtensions
{
	/// <summary>
	/// Adds RabbitMQ dead letter queue support with the specified configuration.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> An optional action to configure the dead letter queue options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>
	/// Registers the <see cref="IDeadLetterQueueManager"/> implementation backed by RabbitMQ
	/// dead letter exchanges (DLX). Requires RabbitMQ transport to be registered first
	/// via <c>AddRabbitMqTransport</c>.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddRabbitMqTransport("events", rmq => { ... });
	/// services.AddRabbitMqDeadLetterQueue(dlq =>
	/// {
	///     dlq.Exchange = "my-dead-letters";
	///     dlq.QueueName = "my-dlq";
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddRabbitMqDeadLetterQueue(
		this IServiceCollection services,
		Action<RabbitMqDeadLetterOptions>? configure = null)
		=> AddRabbitMqDeadLetterQueue(services, "default", configure);

	/// <summary>
	/// Adds RabbitMQ dead letter queue support using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RabbitMqDeadLetterOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddRabbitMqDeadLetterQueue(
		this IServiceCollection services,
		IConfiguration configuration)
		=> AddRabbitMqDeadLetterQueue(services, "default", configuration);

	/// <summary>
	/// Adds RabbitMQ dead letter queue support with the specified transport name and configuration.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="transportName"> The transport name used as the keyed service key. </param>
	/// <param name="configure"> An optional action to configure the dead letter queue options. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddRabbitMqDeadLetterQueue(
		this IServiceCollection services,
		string transportName,
		Action<RabbitMqDeadLetterOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var optionsBuilder = services.AddOptions<RabbitMqDeadLetterOptions>().ValidateOnStart();
		if (configure is not null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqDeadLetterOptions>, RabbitMqDeadLetterOptionsValidator>());

		services.AddKeyedSingleton<IDeadLetterQueueManager>(transportName,
			(sp, _) => sp.GetRequiredService<RabbitMqDeadLetterQueueManager>());
		services.TryAddSingleton<RabbitMqDeadLetterQueueManager>();

		return services;
	}

	/// <summary>
	/// Adds RabbitMQ dead letter queue support with the specified transport name using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="transportName">The transport name used as the keyed service key.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="RabbitMqDeadLetterOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddRabbitMqDeadLetterQueue(
		this IServiceCollection services,
		string transportName,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<RabbitMqDeadLetterOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RabbitMqDeadLetterOptions>, RabbitMqDeadLetterOptionsValidator>());

		services.AddKeyedSingleton<IDeadLetterQueueManager>(transportName,
			(sp, _) => sp.GetRequiredService<RabbitMqDeadLetterQueueManager>());
		services.TryAddSingleton<RabbitMqDeadLetterQueueManager>();

		return services;
	}
}
