// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring AWS SQS channel-based components.
/// </summary>
public static class SqsChannelServiceCollectionExtensions
{
	/// <summary>
	/// Adds high-throughput SQS channel adapter to the service collection.
	/// </summary>
	public static IServiceCollection AddSqsChannelAdapter(
		this IServiceCollection services,
		Action<SqsChannelOptions> configureOptions)
	{
		_ = services.Configure(configureOptions);

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<SqsChannelOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<SqsChannelAdapter>>();

			return new SqsChannelAdapter(sqsClient, options, logger);
		});

		return services;
	}

	/// <summary>
	/// Adds high-throughput SQS channel adapter to the service collection using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="SqsChannelOptions"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	public static IServiceCollection AddSqsChannelAdapter(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<SqsChannelOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SqsChannelOptions>>(new SqsChannelOptionsValidator()));

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<SqsChannelOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<SqsChannelAdapter>>();

			return new SqsChannelAdapter(sqsClient, options, logger);
		});

		return services;
	}

	/// <summary>
	/// Adds SQS batch processor to the service collection.
	/// </summary>
	internal static IServiceCollection AddSqsBatchProcessor(
		this IServiceCollection services,
		Action<SqsBatchOptions> configureOptions)
	{
		_ = services.Configure(configureOptions);

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<SqsBatchOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<SqsBatchProcessor>>();

			return new SqsBatchProcessor(sqsClient, options, logger);
		});

		return services;
	}

	/// <summary>
	/// Adds SQS batch processor to the service collection using an <see cref="IConfiguration"/> section.
	/// </summary>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	internal static IServiceCollection AddSqsBatchProcessor(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<SqsBatchOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<SqsBatchOptions>>(new SqsBatchOptionsValidator()));

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<SqsBatchOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<SqsBatchProcessor>>();

			return new SqsBatchProcessor(sqsClient, options, logger);
		});

		return services;
	}

	/// <summary>
	/// Adds SQS long polling receiver to the service collection.
	/// </summary>
	internal static IServiceCollection AddSqsLongPollingReceiver(
		this IServiceCollection services,
		Action<ChannelLongPollingOptions> configureOptions)
	{
		_ = services.Configure(configureOptions);

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<ChannelLongPollingOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<ChannelLongPollingReceiver>>();

			return new ChannelLongPollingReceiver(sqsClient, options, logger);
		});

		return services;
	}

	/// <summary>
	/// Adds SQS long polling receiver to the service collection using an <see cref="IConfiguration"/> section.
	/// </summary>
	[RequiresUnreferencedCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	[RequiresDynamicCode("Binds options from IConfiguration with the reflection-based configuration binder, which trimming and Native AOT cannot analyze. Configure the options with a delegate instead in a trimmed or ahead-of-time published host.")]
	internal static IServiceCollection AddSqsLongPollingReceiver(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<ChannelLongPollingOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ChannelLongPollingOptions>>(new ChannelLongPollingOptionsValidator()));

		_ = services.AddSingleton(static provider =>
		{
			var sqsClient = provider.GetRequiredService<IAmazonSQS>();
			var options = provider.GetRequiredService<IOptions<ChannelLongPollingOptions>>().Value;
			var logger = provider.GetRequiredService<ILogger<ChannelLongPollingReceiver>>();

			return new ChannelLongPollingReceiver(sqsClient, options, logger);
		});

		return services;
	}
}
