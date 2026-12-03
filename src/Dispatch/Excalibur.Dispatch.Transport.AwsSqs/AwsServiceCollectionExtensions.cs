// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Amazon;
using Amazon.Scheduler;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering AWS scheduler services.
/// </summary>
/// <remarks>
/// <para>
/// For AWS SQS transport configuration, use <see cref="AwsSqsTransportServiceCollectionExtensions.AddAwsSqsTransport(IServiceCollection, string, Action{IAwsSqsTransportBuilder})"/>
/// which provides the single entry point.
/// </para>
/// </remarks>
public static class AwsServiceCollectionExtensions
{
	/// <summary>
	/// Adds AWS EventBridge Scheduler services to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Optional action to configure scheduler options. </param>
	/// <returns> The service collection for chaining. </returns>
	[RequiresUnreferencedCode("The EventBridge scheduler serializes scheduled message payloads with reflection-based System.Text.Json, which trimming and Native AOT cannot analyze.")]
	[RequiresDynamicCode("The EventBridge scheduler serializes scheduled message payloads with reflection-based System.Text.Json, which trimming and Native AOT cannot analyze.")]
	public static IServiceCollection AddAwsEventBridgeScheduler(
			this IServiceCollection services,
			Action<AwsEventBridgeSchedulerOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		var optionsBuilder = services.AddOptions<AwsEventBridgeSchedulerOptions>();
		if (configure != null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		_ = optionsBuilder
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<AwsEventBridgeSchedulerOptions>>(new AwsEventBridgeSchedulerOptionsValidator()));

		services.TryAddSingleton<IAmazonScheduler>(sp =>
		{
			var schedulerOptions =
							sp.GetRequiredService<IOptions<AwsEventBridgeSchedulerOptions>>().Value;

			var config = new AmazonSchedulerConfig
			{
				RegionEndpoint = RegionEndpoint.GetBySystemName(
									schedulerOptions.Region),
			};

			return new AmazonSchedulerClient(config);
		});

		services.TryAddSingleton<AwsEventBridgeScheduler>();
		services.TryAddSingleton<IMessageScheduler>(sp =>
				sp.GetRequiredService<AwsEventBridgeScheduler>());

		return services;
	}

	/// <summary>
	/// Adds AWS EventBridge Scheduler services to the service collection using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="AwsEventBridgeSchedulerOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddAwsEventBridgeScheduler(
			this IServiceCollection services,
			IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<AwsEventBridgeSchedulerOptions>()
			.Bind(configuration)
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<AwsEventBridgeSchedulerOptions>>(new AwsEventBridgeSchedulerOptionsValidator()));

		services.TryAddSingleton<IAmazonScheduler>(sp =>
		{
			var schedulerOptions =
							sp.GetRequiredService<IOptions<AwsEventBridgeSchedulerOptions>>().Value;

			var config = new AmazonSchedulerConfig
			{
				RegionEndpoint = RegionEndpoint.GetBySystemName(
									schedulerOptions.Region),
			};

			return new AmazonSchedulerClient(config);
		});

		services.TryAddSingleton<AwsEventBridgeScheduler>();
		services.TryAddSingleton<IMessageScheduler>(sp =>
				sp.GetRequiredService<AwsEventBridgeScheduler>());

		return services;
	}
}
