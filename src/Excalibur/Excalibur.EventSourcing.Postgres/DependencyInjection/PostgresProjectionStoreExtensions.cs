// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;
using Excalibur.EventSourcing.Projections;

#pragma warning disable IL2091 // DI registration methods create stores with DynamicallyAccessedMembers-annotated TProjection

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Postgres projection store services.
/// </summary>
public static class PostgresProjectionStoreExtensions
{
	/// <summary>
	/// Adds the Postgres projection store to the service collection.
	/// </summary>
	/// <typeparam name="TProjection">The projection type to store.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Action to configure projection store options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddPostgresProjectionStore<TProjection>(
		this IServiceCollection services,
		Action<PostgresProjectionStoreOptions> configureOptions)
		where TProjection : class
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configureOptions);

		var optionsName = typeof(TProjection).AssemblyQualifiedName!;
		_ = services.Configure(optionsName, configureOptions);
		services.AddSingleton<IValidateOptions<PostgresProjectionStoreOptions>>(new NamedProjectionOptionsValidator(optionsName));

		// Dep-gated seam: threads the ambient ITenantContext into the store (fixing the DOA where a null
		// context threw on every operation) AND emits the projection-family capability marker inseparably
		// from the tenant wiring it attests.
		_ = services.AddDefaultTenantContext();
		_ = services.AddProjectionSchemaValidation<TProjection>();
		services.AddTenantScopedProjectionStore<IProjectionStore<TProjection>, PostgresProjectionStore<TProjection>, IProjectionStore<object>>(sp =>
		{
			var options = sp.GetRequiredService<IOptionsMonitor<PostgresProjectionStoreOptions>>().Get(optionsName);
			var logger = sp.GetRequiredService<ILogger<PostgresProjectionStore<TProjection>>>();

			options.Validate();

			return new PostgresProjectionStore<TProjection>(
				options.ConnectionString ?? throw new InvalidOperationException("PostgresProjectionStoreOptions.ConnectionString is required."),
				logger,
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				tableName: options.TableName,
				jsonOptions: options.JsonSerializerOptions,
				schemaName: options.SchemaName,
				// STATED wins; otherwise derived from the projection's registered mode; otherwise the
				// narrower claim.
				destinationKind: options.DestinationKind
					?? ProjectionDestinationKindResolver.Resolve(sp, typeof(TProjection))
					?? ProjectionDestinationKind.Positioned);
		});

		return services;
	}

	/// <summary>
	/// Adds the Postgres projection store to the service collection with an NpgsqlDataSource factory.
	/// </summary>
	/// <typeparam name="TProjection">The projection type to store.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <param name="dataSourceFactory">A factory function that creates an <see cref="NpgsqlDataSource"/>.</param>
	/// <param name="configureOptions">Optional action to further configure projection store options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// Use this overload when you want to provide a pre-configured <see cref="NpgsqlDataSource"/>
	/// with custom connection pooling or multi-host support.
	/// </remarks>
	public static IServiceCollection AddPostgresProjectionStore<TProjection>(
		this IServiceCollection services,
		Func<IServiceProvider, NpgsqlDataSource> dataSourceFactory,
		Action<PostgresProjectionStoreOptions>? configureOptions = null)
		where TProjection : class
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(dataSourceFactory);

		var optionsName = configureOptions is null ? Microsoft.Extensions.Options.Options.DefaultName : typeof(TProjection).AssemblyQualifiedName!;
		if (configureOptions is not null)
		{
			_ = services.Configure(optionsName, configureOptions);
		}

		// Dep-gated seam: threads the ambient ITenantContext into the store (fixing the DOA) AND emits the
		// projection-family capability marker inseparably.
		_ = services.AddDefaultTenantContext();
		_ = services.AddProjectionSchemaValidation<TProjection>();
		services.AddTenantScopedProjectionStore<IProjectionStore<TProjection>, PostgresProjectionStore<TProjection>, IProjectionStore<object>>(sp =>
		{
			var dataSource = dataSourceFactory(sp);
			var logger = sp.GetRequiredService<ILogger<PostgresProjectionStore<TProjection>>>();
			var options = configureOptions is null
                ? sp.GetService<IOptions<PostgresProjectionStoreOptions>>()?.Value
                : sp.GetRequiredService<IOptionsMonitor<PostgresProjectionStoreOptions>>().Get(optionsName);

			return new PostgresProjectionStore<TProjection>(
				dataSource,
				logger,
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				tableName: options?.TableName,
				jsonOptions: options?.JsonSerializerOptions,
				schemaName: options?.SchemaName ?? "public");
		});

		return services;
	}

	/// <summary>
	/// Registers multiple Postgres projection stores that share a common connection string,
	/// reducing boilerplate when multiple projections target the same database.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionString">The shared Postgres connection string.</param>
	/// <param name="configure">Action to register individual projection stores.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddPostgresProjections("Host=localhost;Database=mydb", projections =>
	/// {
	///     projections.Add&lt;OrderSummary&gt;();
	///     projections.Add&lt;CustomerProfile&gt;(options => options.TableName = "customers");
	///     projections.Add&lt;ProductCatalog&gt;();
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddPostgresProjections(
		this IServiceCollection services,
		string connectionString,
		Action<PostgresProjectionRegistrar> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		ArgumentNullException.ThrowIfNull(configure);

		var registrar = new PostgresProjectionRegistrar(services, connectionString);
		configure(registrar);

		return services;
	}

	/// <summary>
	/// Registers multiple Postgres projection stores with shared options configuration,
	/// allowing advanced settings like custom table names, JSON serialization, and timeouts.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureShared">Shared options applied to all projections before per-projection overrides.</param>
	/// <param name="configure">Action to register individual projection stores.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddPostgresProjections(
	///     shared => { shared.ConnectionString = connStr; shared.SchemaName = "projections"; },
	///     projections =>
	///     {
	///         projections.Add&lt;OrderSummary&gt;();
	///         projections.Add&lt;CustomerProfile&gt;(options => options.TableName = "customers");
	///     });
	/// </code>
	/// </example>
	public static IServiceCollection AddPostgresProjections(
		this IServiceCollection services,
		Action<PostgresProjectionStoreOptions> configureShared,
		Action<PostgresProjectionRegistrar> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configureShared);
		ArgumentNullException.ThrowIfNull(configure);

		var registrar = new PostgresProjectionRegistrar(services, configureShared);
		configure(registrar);

		return services;
	}
    // Connection-string requirements belong only to registrations that obtain their connection
    // from options. Factory/IDb registrations supply it separately and must not inherit this check.
    private sealed class NamedProjectionOptionsValidator(string optionsName) : IValidateOptions<PostgresProjectionStoreOptions>
    {
        private readonly PostgresProjectionStoreOptionsValidator _validator = new();
        public ValidateOptionsResult Validate(string? name, PostgresProjectionStoreOptions options) =>
            string.Equals(name, optionsName, StringComparison.Ordinal)
                ? _validator.Validate(name, options)
                : ValidateOptionsResult.Skip;
    }

}
