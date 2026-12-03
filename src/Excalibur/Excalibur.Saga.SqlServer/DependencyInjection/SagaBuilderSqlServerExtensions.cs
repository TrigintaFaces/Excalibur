// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Excalibur.Saga.SqlServer;
using Excalibur.Saga;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring SQL Server saga stores on <see cref="ISagaBuilder"/>.
/// </summary>
public static class SagaBuilderSqlServerExtensions
{
	/// <summary>
	/// Configures the saga builder to use SQL Server for saga store, timeout store,
	/// and monitoring service.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Action to configure the SQL Server saga builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddSagas(saga =&gt;
	/// {
	///     saga.UseSqlServer(sql =&gt;
	///     {
	///         sql.ConnectionString(connectionString)
	///            .SchemaName("dispatch")
	///            .TableName("sagas");
	///     })
	///     .WithCoordination()
	///     .WithTimeouts();
	/// }));
	/// </code>
	/// </example>
	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	public static ISagaBuilder UseSqlServer(
		this ISagaBuilder builder,
		Action<ISqlServerSagaBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new SqlServerSagaStoreOptions();
		var sqlBuilder = new SqlServerSagaBuilder(options);
		configure(sqlBuilder);

		var connectionFactory = ResolveConnectionFactory(sqlBuilder);
		var usesAdvancedFactory = sqlBuilder.ConnectionFactoryFunc is not null;
		var connectionStringName = sqlBuilder.ConnectionStringNameValue;
		var hasBuilderConnection = sqlBuilder.ConnectionFactoryFunc is not null
			|| sqlBuilder.ConnectionStringNameValue is not null;

		RegisterOptionsAndServices(builder, sqlBuilder, options, connectionFactory, hasBuilderConnection, usesAdvancedFactory, connectionStringName);

		return builder;
	}

	private static Func<IServiceProvider, Func<SqlConnection>> ResolveConnectionFactory(
		SqlServerSagaBuilder sqlBuilder)
	{
		if (sqlBuilder.ConnectionFactoryFunc is not null)
		{
			return sqlBuilder.ConnectionFactoryFunc;
		}

		if (sqlBuilder.ConnectionStringNameValue is not null)
		{
			var connStrName = sqlBuilder.ConnectionStringNameValue;
			return sp =>
			{
				var config = sp.GetRequiredService<IConfiguration>();
				var resolved = config.GetConnectionString(connStrName)
					?? throw new InvalidOperationException(
						$"Connection string '{connStrName}' not found in IConfiguration. " +
						$"Ensure it exists in the ConnectionStrings section of your configuration.");
				return () => new SqlConnection(resolved);
			};
		}

		return sp =>
		{
			var opts = sp.GetRequiredService<IOptions<SqlServerSagaStoreOptions>>();
			return () => new SqlConnection(opts.Value.ConnectionString);
		};
	}

	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	private static void RegisterOptionsAndServices(
		ISagaBuilder builder,
		SqlServerSagaBuilder sqlBuilder,
		SqlServerSagaStoreOptions options,
		Func<IServiceProvider, Func<SqlConnection>> connectionFactory,
		bool hasBuilderConnection,
		bool usesAdvancedFactory,
		string? connectionStringName)
	{
		var configuredConnectionString = options.ConnectionString;
		var configuredSchemaName = options.SchemaName;
		var configuredTableName = options.TableName;
		// Register saga store options
		_ = builder.Services.Configure<SqlServerSagaStoreOptions>(opt =>
		{
			opt.ConnectionString = configuredConnectionString;
			opt.SchemaName = configuredSchemaName;
			opt.TableName = configuredTableName;
		});

		if (sqlBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<SqlServerSagaStoreOptions>()
				.BindConfiguration(sqlBuilder.BindConfigurationPath)
				.ValidateOnStart();

			if (!string.IsNullOrWhiteSpace(options.ConnectionString))
			{
				var explicitConnectionString = options.ConnectionString;
				_ = builder.Services.PostConfigure<SqlServerSagaStoreOptions>(opt =>
				{
					opt.ConnectionString = explicitConnectionString;
				});
			}
		}

		// Register ValidateOnStart
		_ = builder.Services.AddDefaultTenantContext();
		builder.Services.AddSingleton<IValidateOptions<SqlServerSagaStoreOptions>>(
			new SqlServerSagaBuilderOptionsValidator { HasBuilderConnection = hasBuilderConnection });
		builder.Services.AddOptions<SqlServerSagaStoreOptions>().ValidateOnStart();

		// Register saga store with connection factory
		// AddTenantAwareStore emits ITenantScopingCapability<ISagaStore> as part of THIS registration, so
		// the attestation cannot exist without the store it describes. This store's constructor declares an
		// ITenantContext, so the seam resolves it fail-closed before the factory runs and emits the ambient-
		// scoped marker. Without it, row-discriminator multi-tenancy refuses every host that reaches the
		// store through THIS path, while the sibling entry point in the same package looks done.
		_ = builder.Services.AddTenantAwareStore<ISagaStore, SqlServerSagaStore>(sp =>
		{
			var storeOptions = sp.GetRequiredService<IOptions<SqlServerSagaStoreOptions>>();
			var logger = sp.GetRequiredService<ILogger<SqlServerSagaStore>>();
			var serializer = sp.GetRequiredService<Excalibur.Dispatch.Serialization.DispatchJsonSerializer>();
			var tenantContext = sp.GetRequiredService<ITenantContext>();
			if (!usesAdvancedFactory)
			{
				// Preserve known connection-string ownership; never clone a factory connection's credentials.
				var ownedConnectionString = connectionStringName is { } name
					? sp.GetRequiredService<IConfiguration>().GetConnectionString(name)
					: storeOptions.Value.ConnectionString;
				if (string.IsNullOrWhiteSpace(ownedConnectionString))
				{
					throw new InvalidOperationException("An owned SQL connection string is required.");
				}

				return new SqlServerSagaStore(ownedConnectionString, storeOptions, logger, serializer, tenantContext);
			}

			var factory = connectionFactory(sp);
			return new SqlServerSagaStore(factory, storeOptions, logger, serializer, tenantContext);
		});
		_ = builder.Services.AddDefaultTenantContext();
		builder.Services.AddKeyedSingleton<ISagaStore>(
			"sqlserver", (sp, _) => sp.GetRequiredService<SqlServerSagaStore>());
		builder.Services.TryAddKeyedSingleton<ISagaStore>(
			"default", (sp, _) => sp.GetRequiredKeyedService<ISagaStore>("sqlserver"));

		// Register timeout store sharing the same connection
		_ = builder.Services.Configure<SqlServerSagaTimeoutStoreOptions>(opt =>
		{
			opt.ConnectionString = configuredConnectionString;
		});
		// The timeout store takes a required ITenantContext and is registered here by type, so it must
		// resolve. This registers the single-tenant default only when no context exists yet, so a
		// multi-tenant host keeps its own.
		_ = builder.Services.AddDefaultTenantContext();
		builder.Services.TryAddSingleton(sp =>
		{
			var factory = connectionFactory(sp);
			var timeoutOptions = sp.GetRequiredService<IOptions<SqlServerSagaTimeoutStoreOptions>>();
			var logger = sp.GetRequiredService<ILogger<SqlServerSagaTimeoutStore>>();
			var tenantContext = sp.GetRequiredService<ITenantContext>();
			return new SqlServerSagaTimeoutStore(factory, timeoutOptions, logger, tenantContext);
		});
		builder.Services.TryAddSingleton<ISagaTimeoutStore>(
			sp => sp.GetRequiredService<SqlServerSagaTimeoutStore>());

	}
}
