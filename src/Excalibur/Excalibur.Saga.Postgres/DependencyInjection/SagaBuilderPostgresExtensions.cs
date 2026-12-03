// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;
using Excalibur.Saga.Postgres;
using Excalibur.Saga;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Postgres saga stores on <see cref="ISagaBuilder"/>.
/// </summary>
public static class SagaBuilderPostgresExtensions
{
	/// <summary>
	/// Configures the saga builder to use Postgres for saga store persistence.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Configuration action for the Postgres saga builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x =&gt; x.AddSagas(saga =&gt;
	/// {
	///     saga.UsePostgres(pg =&gt;
	///     {
	///         pg.ConnectionString("Host=localhost;Database=MyApp;")
	///           .SchemaName("dispatch")
	///           .TableName("sagas");
	///     });
	/// }));
	/// </code>
	/// </example>
	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	public static ISagaBuilder UsePostgres(
		this ISagaBuilder builder,
		Action<IPostgresSagaBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new PostgresSagaOptions();
		var pgBuilder = new PostgresSagaBuilder(options);
		configure(pgBuilder);

		var hasBuilderConnection = pgBuilder.DataSourceFactoryFunc is not null
			|| pgBuilder.DataSourceInstance is not null
			|| pgBuilder.ConnectionStringNameValue is not null;

		RegisterOptionsAndServices(builder, pgBuilder, options, hasBuilderConnection);
		// Offers this package's embedded schema to AddPostgresMigrator (see its framework-schema mode).
		builder.Services.AddKeyedSingleton("Excalibur.Postgres.Schema", typeof(PostgresSagaStore).Assembly);

		return builder;
	}

	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	private static void RegisterOptionsAndServices(
		ISagaBuilder builder,
		PostgresSagaBuilder pgBuilder,
		PostgresSagaOptions options,
		bool hasBuilderConnection)
	{
		// Register options from builder state
		_ = builder.Services.Configure<PostgresSagaOptions>(opt =>
		{
			opt.ConnectionString = options.ConnectionString;
			opt.Schema = options.Schema;
			opt.TableName = options.TableName;
			opt.CommandTimeoutSeconds = options.CommandTimeoutSeconds;
		});

		// Register BindConfiguration if set
		if (pgBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<PostgresSagaOptions>()
				.BindConfiguration(pgBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		// Register ValidateOnStart with connection awareness
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<PostgresSagaOptions>>(
				new PostgresSagaOptionsValidator { HasBuilderConnection = hasBuilderConnection }));
		builder.Services.AddOptions<PostgresSagaOptions>().ValidateOnStart();

		// Register connection factory that resolves from builder state
		if (pgBuilder.DataSourceInstance is not null)
		{
			var ds = pgBuilder.DataSourceInstance;
			builder.Services.TryAddSingleton<Func<NpgsqlConnection>>(() =>
				ds.CreateConnection());
		}
		else if (pgBuilder.DataSourceFactoryFunc is not null)
		{
			var factory = pgBuilder.DataSourceFactoryFunc;
			builder.Services.TryAddSingleton<Func<NpgsqlConnection>>(sp =>
			{
				var ds = factory(sp);
				return () => ds.CreateConnection();
			});
		}
		else if (pgBuilder.ConnectionStringNameValue is not null)
		{
			var connStrName = pgBuilder.ConnectionStringNameValue;
			builder.Services.TryAddSingleton<Func<NpgsqlConnection>>(sp =>
			{
				var config = sp.GetRequiredService<IConfiguration>();
				var resolved = config.GetConnectionString(connStrName)
					?? throw new InvalidOperationException(
						$"Connection string '{connStrName}' not found in IConfiguration.");
				return () => new NpgsqlConnection(resolved);
			});
		}
		else
		{
			// ConnectionString or BindConfiguration: read the resolved options rather than the builder's
			// snapshot, so a value bound from configuration after this call still reaches the connection.
			// Registered here rather than left to the store's IOptions constructor so the store is built
			// through one connection seam on every branch.
			builder.Services.TryAddSingleton<Func<NpgsqlConnection>>(sp =>
			{
				var opts = sp.GetRequiredService<IOptions<PostgresSagaOptions>>();
				return () => new NpgsqlConnection(opts.Value.ConnectionString);
			});
		}

		// AddTenantAwareStore emits ITenantScopingCapability<ISagaStore> as part of THIS registration, so
		// the attestation cannot exist without the store it describes. This store's constructor declares an
		// ITenantContext, so the seam resolves it fail-closed before the factory runs and emits the ambient-
		// scoped marker. Without it, row-discriminator multi-tenancy refuses every host that reaches the
		// store through THIS path, while the sibling entry point in the same package looks done.
		_ = builder.Services.AddDefaultTenantContext();
		_ = builder.Services.AddTenantAwareStore<ISagaStore, PostgresSagaStore>(sp =>
			new PostgresSagaStore(
				sp.GetRequiredService<Func<NpgsqlConnection>>(),
				sp.GetRequiredService<IOptions<PostgresSagaOptions>>().Value,
				sp.GetRequiredService<ILogger<PostgresSagaStore>>(),
				sp.GetRequiredService<DispatchJsonSerializer>(),
				sp.GetRequiredService<ITenantContext>()));
		builder.Services.AddKeyedSingleton<ISagaStore>(
			"postgres", (sp, _) => sp.GetRequiredService<PostgresSagaStore>());
		builder.Services.TryAddKeyedSingleton<ISagaStore>(
			"default", (sp, _) => sp.GetRequiredKeyedService<ISagaStore>("postgres"));

		// The durable timeout store shares the saga store's connection seam. Registered here, before
		// WithTimeouts() can add the in-memory default, so timeouts survive a restart alongside the saga state
		// waiting for them. TryAdd keeps a timeout store the host registered itself.
		builder.Services.TryAddSingleton(sp => Excalibur.Saga.Storage.Durable.DurableSagaTimeoutStore.WithHostServices(new PostgresSagaTimeoutStore(
			sp.GetRequiredService<Func<NpgsqlConnection>>(),
			sp.GetRequiredService<IOptions<PostgresSagaOptions>>().Value,
			sp.GetRequiredService<ITenantContext>()), sp));
		builder.Services.TryAddSingleton<ISagaTimeoutStore>(sp => sp.GetRequiredService<PostgresSagaTimeoutStore>());
	}
}
