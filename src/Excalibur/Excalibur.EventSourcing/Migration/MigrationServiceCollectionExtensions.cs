// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring event sourcing migration services.
/// </summary>
public static class MigrationServiceCollectionExtensions
{
	/// <summary>
	/// Adds event-stream migration services to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Optional action to configure migration runner options, including its plans.</param>
	/// <returns>The service collection for method chaining.</returns>
	/// <remarks>
	/// <para>
	/// This registers:
	/// <list type="bullet">
	/// <item><see cref="IEventBatchMigrator"/> for executing one migration plan</item>
	/// <item><see cref="IMigrationRunner"/> for executing a set of plans</item>
	/// <item><see cref="MigrationRunnerOptions"/> via IOptions, validated at startup</item>
	/// </list>
	/// </para>
	/// <para>
	/// <b>Usage:</b>
	/// <code>
	/// services.AddEventSourcingMigration(opts =>
	/// {
	///     opts.Plans.Add(new MigrationPlan("Order", "order-1", "order-1-v2"));
	///     opts.DryRun = true;
	/// });
	/// </code>
	/// </para>
	/// </remarks>
	public static IServiceCollection AddEventSourcingMigration(
		this IServiceCollection services,
		Action<MigrationRunnerOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		var optionsBuilder = services.AddOptions<MigrationRunnerOptions>();
		if (configure is not null)
		{
			_ = optionsBuilder.Configure(configure);
		}

		_ = optionsBuilder
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<MigrationRunnerOptions>, MigrationRunnerOptionsValidator>());

		services.TryAddSingleton<IEventBatchMigrator, EventBatchMigrator>();
		services.TryAddSingleton<IMigrationRunner, MigrationRunner>();

		return services;
	}

	/// <summary>
	/// Adds event-stream migration services to the service collection
	/// using an <see cref="IConfiguration"/> section for the scalar migration runner options.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind migration runner options from.</param>
	/// <returns>The service collection for method chaining.</returns>
	/// <remarks>
	/// Supports <c>DryRun</c>, <c>ContinueOnError</c>, <c>ParallelStreams</c>, <c>BatchSize</c> and
	/// <c>MaxEvents</c>. Missing settings preserve earlier configuration; empty scalar values are rejected.
	/// Plans carry delegates and are not bound from configuration: add them to
	/// <see cref="MigrationRunnerOptions.Plans"/> in code.
	/// </remarks>
	public static IServiceCollection AddEventSourcingMigration(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		services.AddEventSourcingMigration(options =>
		{
			foreach (var key in new[] { nameof(options.DryRun), nameof(options.ContinueOnError), nameof(options.ParallelStreams), nameof(options.BatchSize), nameof(options.MaxEvents) })
			{
				if (configuration[key] is { Length: 0 })
				{
					throw new InvalidOperationException($"Configuration setting '{key}' must not be empty.");
				}
			}

			options.DryRun = configuration.GetValue(nameof(options.DryRun), options.DryRun);
			options.ContinueOnError = configuration.GetValue(nameof(options.ContinueOnError), options.ContinueOnError);
			options.ParallelStreams = configuration.GetValue(nameof(options.ParallelStreams), options.ParallelStreams);
			options.BatchSize = configuration.GetValue(nameof(options.BatchSize), options.BatchSize);
			options.MaxEvents = configuration.GetValue(nameof(options.MaxEvents), options.MaxEvents);
		});
		services.AddSingleton<IOptionsChangeTokenSource<MigrationRunnerOptions>>(
			new ConfigurationChangeTokenSource<MigrationRunnerOptions>(configuration));

		return services;
	}
}
