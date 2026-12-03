// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Resilience.Polly;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Polly;
using Polly.Registry;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for integrating Dispatch resilience with Microsoft.Extensions.Resilience.
/// </summary>
public static class DispatchResilienceServiceCollectionExtensions
{
	/// <summary>
	/// Registers a named <see cref="ResiliencePipeline"/> in Polly's pipeline registry.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="pipelineName">The pipeline key.</param>
	/// <param name="configurePipeline">Action to configure the resilience pipeline builder.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// <para>
	/// This is <c>AddResiliencePipeline</c> from Polly.Extensions with a string key. Resolve the pipeline
	/// with <c>ResiliencePipelineProvider&lt;string&gt;.GetPipeline(pipelineName)</c>.
	/// </para>
	/// <para>
	/// The registry builds the pipeline on first resolution, with the container's
	/// <see cref="TimeProvider"/> when one is registered, and with Polly's telemetry: strategy events,
	/// attempt and pipeline durations on the <c>Polly</c> meter, tagged with <c>pipeline.name</c>, and
	/// logs through the registered <see cref="ILoggerFactory"/>.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddDispatchResilience("my-pipeline", builder =>
	/// {
	///     builder.AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 3 });
	///     builder.AddTimeout(TimeSpan.FromSeconds(10));
	/// });
	///
	/// var pipeline = serviceProvider
	///     .GetRequiredService&lt;ResiliencePipelineProvider&lt;string&gt;&gt;()
	///     .GetPipeline("my-pipeline");
	/// </code>
	/// </example>
	public static IServiceCollection AddDispatchResilience(
		this IServiceCollection services,
		string pipelineName,
		Action<ResiliencePipelineBuilder> configurePipeline)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(pipelineName);
		ArgumentNullException.ThrowIfNull(configurePipeline);

		_ = services.AddResiliencePipeline(pipelineName, (builder, _) => configurePipeline(builder));

		return services;
	}

	/// <summary>
	/// Adds the hedging policy to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Action to configure hedging options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddHedgingPolicy(
		this IServiceCollection services,
		Action<HedgingOptions>? configureOptions = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		_ = services.AddOptions<HedgingOptions>()
			.Configure(options => configureOptions?.Invoke(options))
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<HedgingOptions>, HedgingOptionsValidator>());

		_ = services.AddResiliencePipelineRegistry<string>();
		services.TryAddSingleton(sp =>
		{
			var options = sp.GetRequiredService<IOptions<HedgingOptions>>().Value;
			var logger = sp.GetRequiredService<ILogger<HedgingPolicy>>();
			return new HedgingPolicy(options, logger, sp.GetRequiredService<ResiliencePipelineRegistry<string>>());
		});

		return services;
	}

	/// <summary>
	/// Adds the hedging policy to the service collection
	/// using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind hedging options from.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddHedgingPolicy(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<HedgingOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<HedgingOptions>, HedgingOptionsValidator>());

		_ = services.AddResiliencePipelineRegistry<string>();
		services.TryAddSingleton(sp =>
		{
			var options = sp.GetRequiredService<IOptions<HedgingOptions>>().Value;
			var logger = sp.GetRequiredService<ILogger<HedgingPolicy>>();
			return new HedgingPolicy(options, logger, sp.GetRequiredService<ResiliencePipelineRegistry<string>>());
		});

		return services;
	}
}
