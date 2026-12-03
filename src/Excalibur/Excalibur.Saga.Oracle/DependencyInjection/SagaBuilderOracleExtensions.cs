// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Oracle.ManagedDataAccess.Client;
using Excalibur.Saga.Oracle;
using Excalibur.Saga;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Oracle saga stores on <see cref="ISagaBuilder"/>.
/// </summary>
public static class SagaBuilderOracleExtensions
{
	/// <summary>
	/// Configures the saga builder to use Oracle for saga store and timeout store.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Action to configure the Oracle saga builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	public static ISagaBuilder UseOracle(
		this ISagaBuilder builder,
		Action<IOracleSagaBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new OracleSagaStoreOptions();
		var oracleBuilder = new OracleSagaBuilder(options);
		configure(oracleBuilder);

		var connectionFactory = ResolveConnectionFactory(oracleBuilder);
		var hasBuilderConnection = oracleBuilder.ConnectionFactoryFunc is not null
			|| oracleBuilder.ConnectionStringNameValue is not null;

		RegisterOptionsAndServices(builder, oracleBuilder, options, connectionFactory, hasBuilderConnection);

		return builder;
	}

	private static Func<IServiceProvider, Func<OracleConnection>> ResolveConnectionFactory(
		OracleSagaBuilder oracleBuilder)
	{
		if (oracleBuilder.ConnectionFactoryFunc is not null)
		{
			return oracleBuilder.ConnectionFactoryFunc;
		}

		if (oracleBuilder.ConnectionStringNameValue is not null)
		{
			var connStrName = oracleBuilder.ConnectionStringNameValue;
			return sp =>
			{
				var config = sp.GetRequiredService<IConfiguration>();
				var resolved = config.GetConnectionString(connStrName)
					?? throw new InvalidOperationException(
						$"Connection string '{connStrName}' not found in IConfiguration. " +
						$"Ensure it exists in the ConnectionStrings section of your configuration.");
				return () => new OracleConnection(resolved);
			};
		}

		return sp =>
		{
			var opts = sp.GetRequiredService<IOptions<OracleSagaStoreOptions>>();
			return () => new OracleConnection(opts.Value.ConnectionString);
		};
	}

	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	private static void RegisterOptionsAndServices(
		ISagaBuilder builder,
		OracleSagaBuilder oracleBuilder,
		OracleSagaStoreOptions options,
		Func<IServiceProvider, Func<OracleConnection>> connectionFactory,
		bool hasBuilderConnection)
	{
		// Self-sufficient rather than order-dependent: this method resolves ITenantContext as a REQUIRED
		// service, so it wires the default itself instead of relying on a sibling registration having run
		// first. TryAdd makes it idempotent, and a consumer's own context still wins.
		_ = builder.Services.AddDefaultTenantContext();

		_ = builder.Services.Configure<OracleSagaStoreOptions>(opt =>
		{
			opt.ConnectionString = options.ConnectionString;
			opt.SchemaName = options.SchemaName;
			opt.TableName = options.TableName;
		});

		if (oracleBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<OracleSagaStoreOptions>()
				.BindConfiguration(oracleBuilder.BindConfigurationPath)
				.ValidateOnStart();

			if (!string.IsNullOrWhiteSpace(options.ConnectionString))
			{
				var explicitConnectionString = options.ConnectionString;
				_ = builder.Services.PostConfigure<OracleSagaStoreOptions>(opt =>
				{
					opt.ConnectionString = explicitConnectionString;
				});
			}
		}

		builder.Services.AddSingleton<IValidateOptions<OracleSagaStoreOptions>>(
			new OracleSagaBuilderOptionsValidator { HasBuilderConnection = hasBuilderConnection });
		builder.Services.AddOptions<OracleSagaStoreOptions>().ValidateOnStart();

		// AddTenantAwareStore emits ITenantScopingCapability<ISagaStore> as part of THIS registration, so
		// the attestation cannot exist without the store it describes. This store's constructor declares an
		// ITenantContext, so the seam resolves it fail-closed before the factory runs and emits the ambient-
		// scoped marker. Without it, row-discriminator multi-tenancy refuses every host that reaches the
		// store through THIS path, while the sibling entry point in the same package looks done.
		_ = builder.Services.AddTenantAwareStore<ISagaStore, OracleSagaStore>(sp =>
		{
			var factory = connectionFactory(sp);
			var storeOptions = sp.GetRequiredService<IOptions<OracleSagaStoreOptions>>();
			var logger = sp.GetRequiredService<ILogger<OracleSagaStore>>();
			var serializer = sp.GetRequiredService<Excalibur.Dispatch.Serialization.DispatchJsonSerializer>();
			return new OracleSagaStore(factory, storeOptions, logger, serializer, sp.GetRequiredService<ITenantContext>());
		});
		builder.Services.AddKeyedSingleton<ISagaStore>(
			"oracle", (sp, _) => sp.GetRequiredService<OracleSagaStore>());
		builder.Services.TryAddKeyedSingleton<ISagaStore>(
			"default", (sp, _) => sp.GetRequiredKeyedService<ISagaStore>("oracle"));

		// Timeout store sharing the same connection.
		_ = builder.Services.Configure<OracleSagaTimeoutStoreOptions>(opt =>
		{
			opt.ConnectionString = options.ConnectionString;
		});
		// The timeout store takes a required ITenantContext and is registered here by type, so it must
		// resolve. This registers the single-tenant default only when no context exists yet, so a
		// multi-tenant host keeps its own.
		_ = builder.Services.AddDefaultTenantContext();
		builder.Services.TryAddSingleton(sp =>
		{
			var factory = connectionFactory(sp);
			var timeoutOptions = sp.GetRequiredService<IOptions<OracleSagaTimeoutStoreOptions>>();
			var logger = sp.GetRequiredService<ILogger<OracleSagaTimeoutStore>>();
			var tenantContext = sp.GetRequiredService<ITenantContext>();
			return new OracleSagaTimeoutStore(factory, timeoutOptions, logger, tenantContext);
		});
		builder.Services.TryAddSingleton<ISagaTimeoutStore>(
			sp => sp.GetRequiredService<OracleSagaTimeoutStore>());
	}
}
