// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Cdc.Processing;
using Excalibur.Data.SqlServer;
using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Excalibur.Cdc;
using Excalibur.Cdc.SqlServer;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring SQL Server CDC provider on <see cref="ICdcBuilder"/>.
/// </summary>
/// <remarks>
/// <para>
/// These extensions provide fluent provider selection by adding
/// provider-specific configuration to the core <see cref="ICdcBuilder"/> interface.
/// </para>
/// </remarks>
public static class CdcBuilderSqlServerExtensions
{
	/// <summary>
	/// Configures the CDC processor to use SQL Server.
	/// </summary>
	/// <param name="builder">The CDC builder.</param>
	/// <param name="configure">Action to configure SQL Server-specific options including connection.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This is the primary method for configuring SQL Server as the CDC provider.
	/// It registers the <see cref="CdcProcessor"/>, <see cref="CdcStateStore"/>,
	/// and related services. Connection can be provided via the builder using
	/// <see cref="ISqlServerCdcConnectionBuilder.ConnectionString(string)"/>,
	/// <see cref="ISqlServerCdcConnectionBuilder.ConnectionStringName(string)"/>,
	/// <see cref="ISqlServerCdcConnectionBuilder.ConnectionFactory(Func{IServiceProvider, Func{SqlConnection}})"/>, or
	/// <see cref="ISqlServerCdcConnectionBuilder.BindConfiguration(string)"/>.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Connection string
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseSqlServer(sql =&gt;
	///     {
	///         sql.ConnectionString(connectionString)
	///            .SchemaName("cdc")
	///            .DatabaseName("MyDb")
	///            .PollingInterval(TimeSpan.FromSeconds(5))
	///            .BatchSize(100);
	///     })
	///     .TrackTable("dbo.Orders", table =&gt;
	///     {
	///         table.MapInsert&lt;OrderCreatedEvent&gt;()
	///              .MapUpdate&lt;OrderUpdatedEvent&gt;()
	///              .MapDelete&lt;OrderDeletedEvent&gt;();
	///     })
	///     .EnableBackgroundProcessing();
	/// });
	///
	/// // From appsettings.json
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseSqlServer(sql =&gt;
	///     {
	///         sql.BindConfiguration("Cdc:SqlServer")
	///            .DatabaseName("MyDb");
	///     });
	/// });
	///
	/// // Named connection string
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseSqlServer(sql =&gt;
	///     {
	///         sql.ConnectionStringName("CdcDatabase")
	///            .DatabaseName("MyDb");
	///     });
	/// });
	///
	/// // Connection factory
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseSqlServer(sql =&gt;
	///     {
	///         sql.ConnectionFactory(sp =&gt;
	///         {
	///             var config = sp.GetRequiredService&lt;IConfiguration&gt;();
	///             var connStr = config.GetConnectionString("CdcDatabase")!;
	///             return () =&gt; new SqlConnection(connStr);
	///         })
	///         .DatabaseName("MyDb");
	///     });
	/// });
	/// </code>
	/// </example>
	public static ICdcBuilder UseSqlServer(
		this ICdcBuilder builder,
		Action<ISqlServerCdcBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		// Create and configure SQL Server options
		var sqlOptions = new SqlServerCdcOptions();
		var sqlBuilder = new SqlServerCdcBuilder(sqlOptions);
		configure(sqlBuilder);

		// Determine source connection factory
		var sourceFactory = ResolveSourceFactory(sqlBuilder);

		// Validate options (connection string not required when using factory or ConnectionStringName)
		var hasExplicitFactory = sqlBuilder.SourceConnectionFactory is not null
			|| sqlBuilder.SourceConnectionStringName is not null;

		if (!hasExplicitFactory)
		{
			sqlOptions.Validate();
		}
		else
		{
			// Still validate non-connection-string options
			if (string.IsNullOrWhiteSpace(sqlOptions.SchemaName))
			{
				throw new InvalidOperationException("SchemaName is required.");
			}

			if (string.IsNullOrWhiteSpace(sqlOptions.StateTableName))
			{
				throw new InvalidOperationException("StateTableName is required.");
			}
		}

		RegisterOptionsAndServices(builder, sqlBuilder, sqlOptions, sourceFactory);

		return builder;
	}

	/// <summary>
	/// Resolves the source connection factory from the builder configuration.
	/// </summary>
	/// <remarks>
	/// Priority order:
	/// 1. Explicit <see cref="SqlServerCdcBuilder.SourceConnectionFactory"/> (set via <c>ConnectionFactory()</c>)
	/// 2. <see cref="SqlServerCdcBuilder.SourceConnectionStringName"/> (resolved from IConfiguration at DI resolution)
	/// 3. <see cref="SqlServerCdcConnectionOptions.ConnectionString"/> (set via <c>ConnectionString()</c> or <c>BindConfiguration()</c>)
	/// </remarks>
	private static Func<IServiceProvider, Func<SqlConnection>> ResolveSourceFactory(
		SqlServerCdcBuilder sqlBuilder)
	{
		// 1. Explicit factory takes highest precedence
		if (sqlBuilder.SourceConnectionFactory is not null)
		{
			return sqlBuilder.SourceConnectionFactory;
		}

		// 2. Named connection string resolved from IConfiguration
		if (sqlBuilder.SourceConnectionStringName is not null)
		{
			var connStrName = sqlBuilder.SourceConnectionStringName;
			return sp =>
			{
				var config = sp.GetRequiredService<IConfiguration>();
				var resolved = config.GetConnectionString(connStrName)
					?? throw new InvalidOperationException(
						$"Connection string '{connStrName}' not found in IConfiguration. " +
						$"Ensure it is defined in the ConnectionStrings section of your configuration.");
				return () => new SqlConnection(resolved);
			};
		}

		// 3. Connection string from options (direct or via BindConfiguration)
		return sp =>
		{
			var opts = sp.GetRequiredService<IOptions<SqlServerCdcOptions>>();
			return () => new SqlConnection(opts.Value.Connection.ConnectionString);
		};
	}

	/// <summary>
	/// Resolves the state connection factory from the builder configuration.
	/// Returns <see langword="null"/> when no separate state store is configured (falls back to source).
	/// </summary>
	/// <remarks>
	/// Priority order:
	/// 1. Explicit <see cref="SqlServerCdcBuilder.StateConnectionFactoryFunc"/> (set via <c>StateConnectionFactory()</c>)
	/// 2. <see cref="SqlServerCdcStateStoreBuilder.StateConnectionString"/> (set via <c>state.ConnectionString()</c>)
	/// 3. <see cref="SqlServerCdcStateStoreBuilder.StateConnectionStringName"/> (resolved from IConfiguration at DI resolution)
	/// 4. <see langword="null"/> -- fall back to source connection
	/// </remarks>
	private static Func<IServiceProvider, Func<SqlConnection>>? ResolveStateFactory(
		SqlServerCdcBuilder sqlBuilder,
		SqlServerCdcStateStoreBuilder? stateBuilder)
	{
		// 1. Explicit factory takes highest precedence
		if (sqlBuilder.StateConnectionFactoryFunc is not null)
		{
			return sqlBuilder.StateConnectionFactoryFunc;
		}

		if (stateBuilder is null)
		{
			return null;
		}

		// 2. Connection string set directly on state store builder
		if (stateBuilder.StateConnectionString is not null)
		{
			var connStr = stateBuilder.StateConnectionString;
			return _ => () => new SqlConnection(connStr);
		}

		// 3. Named connection string resolved from IConfiguration
		if (stateBuilder.StateConnectionStringName is not null)
		{
			var connStrName = stateBuilder.StateConnectionStringName;
			return sp =>
			{
				var config = sp.GetRequiredService<IConfiguration>();
				var resolved = config.GetConnectionString(connStrName)
					?? throw new InvalidOperationException(
						$"State store connection string '{connStrName}' not found in IConfiguration. " +
						$"Ensure it is defined in the ConnectionStrings section of your configuration.");
				return () => new SqlConnection(resolved);
			};
		}

		// 4. No separate state connection -- fall back to source
		return null;
	}

	/// <summary>
	/// Registers options, services, and auto-mapping callbacks.
	/// </summary>
	private static void RegisterOptionsAndServices(
		ICdcBuilder builder,
		SqlServerCdcBuilder sqlBuilder,
		SqlServerCdcOptions sqlOptions,
		Func<IServiceProvider, Func<SqlConnection>> sourceFactory)
	{
		// Apply state store configure callback if present
		var stateStoreOptions = new SqlServerCdcStateStoreOptions
		{
			SchemaName = sqlOptions.SchemaName,
			TableName = sqlOptions.StateTableName
		};

		string? stateStoreBindConfigPath = null;
		SqlServerCdcStateStoreBuilder? stateBuilder = null;
		if (sqlBuilder.StateStoreConfigure is not null)
		{
			stateBuilder = new SqlServerCdcStateStoreBuilder(stateStoreOptions);
			sqlBuilder.StateStoreConfigure(stateBuilder);
			stateStoreBindConfigPath = stateBuilder.BindConfigurationPath;
		}

		// Register SQL Server CDC options
		_ = builder.Services.Configure<SqlServerCdcOptions>(opt =>
		{
			opt.SchemaName = sqlOptions.SchemaName;
			opt.StateTableName = sqlOptions.StateTableName;
			opt.PollingInterval = sqlOptions.PollingInterval;
			opt.BatchSize = sqlOptions.BatchSize;
			opt.CommandTimeout = sqlOptions.CommandTimeout;
			opt.Connection.ConnectionString = sqlOptions.Connection.ConnectionString;
		});
		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SqlServerCdcOptions>, SqlServerCdcOptionsValidator>());

		// Register source BindConfiguration if set
		if (sqlBuilder.SourceBindConfigurationPath is not null)
		{
			builder.Services.AddOptions<SqlServerCdcOptions>()
				.BindConfiguration(sqlBuilder.SourceBindConfigurationPath)
				.ValidateOnStart();

			// When ConnectionString() was explicitly called alongside BindConfiguration,
			// re-apply via PostConfigure so the explicit value takes precedence over config.
			if (!string.IsNullOrWhiteSpace(sqlOptions.Connection.ConnectionString))
			{
				var explicitConnectionString = sqlOptions.Connection.ConnectionString;
				_ = builder.Services.PostConfigure<SqlServerCdcOptions>(opt =>
				{
					opt.Connection.ConnectionString = explicitConnectionString;
				});
			}
		}

		// Register CDC state store options
		_ = builder.Services.Configure<SqlServerCdcStateStoreOptions>(opt =>
		{
			opt.SchemaName = stateStoreOptions.SchemaName;
			opt.TableName = stateStoreOptions.TableName;
		});
		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SqlServerCdcStateStoreOptions>, SqlServerCdcStateStoreOptionsValidator>());

		// Register state store BindConfiguration if set
		if (stateStoreBindConfigPath is not null)
		{
			builder.Services.AddOptions<SqlServerCdcStateStoreOptions>()
				.BindConfiguration(stateStoreBindConfigPath)
				.ValidateOnStart();
		}

		// State factory: resolve from state store builder, explicit factory, or fall back to source
		var stateFactory = ResolveStateFactory(sqlBuilder, stateBuilder);

		RegisterCdcServices(builder, sqlOptions, sourceFactory, stateFactory);

		// Register post-configure callback for auto-mapping handler registration
		RegisterAutoMappingCallback(builder);
	}

	private static void RegisterAutoMappingCallback(ICdcBuilder builder)
	{
		if (builder is CdcBuilder cdcBuilder)
		{
			cdcBuilder.PostConfigureCallbacks.Add(static (services, options) =>
			{
				foreach (var table in options.TrackedTables)
				{
					if (!table.HasEventMappers)
					{
						continue;
					}

					// Capture table reference for the closure.
					// Use AddSingleton (not TryAddEnumerable) because factory-delegate
					// registrations have implType=interface, which TryAddEnumerable
					// treats as indistinguishable -- only one handler would register.
					// Each table gets its own unique handler instance.
					var capturedTable = table;
					services.AddSingleton<IDataChangeHandler>(sp =>
						new AutoMappingDataChangeHandler(
							sp,
							sp.GetRequiredService<Excalibur.Dispatch.IDispatcher>(),
							capturedTable,
							sp.GetRequiredService<ILogger<AutoMappingDataChangeHandler>>()));
				}
			});
		}
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
		Justification = "CDC DI registration method requires coordination across many types; this is the single composition root for SQL Server CDC.")]
	private static void RegisterCdcServices(
		ICdcBuilder builder,
		SqlServerCdcOptions sqlOptions,
		Func<IServiceProvider, Func<SqlConnection>> sourceConnectionFactory,
		Func<IServiceProvider, Func<SqlConnection>>? stateConnectionFactory)
	{
		// Route recovery options through the options pipeline so a consumer's Configure<CdcRecoveryOptions>
		// is honored and the validator below actually runs. Options.Create() bakes a fixed instance that
		// bypasses both.
		//
		// The Configure below SEEDS the instance from CdcOptions, which is what makes the two
		// configuration surfaces coexist rather than one silently losing. CdcOptions remains the bridge
		// for consumers who never touch CdcRecoveryOptions; a consumer delegate registered after the CDC
		// registration runs after this one and therefore wins, which is the ordinary options ordering.
		// Previously the pipeline was registered and then not consumed -- IDatabaseOptions was built from
		// FromCdcOptions directly -- so a consumer's delegate was validated at startup and then discarded.
		_ = builder.Services.AddOptions<CdcRecoveryOptions>()
			.Configure<IOptions<CdcOptions>>(static (recovery, cdc) => recovery.SeedFrom(cdc.Value))
			.ValidateOnStart();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<CdcRecoveryOptions>, CdcRecoveryOptionsValidator>());

		// TryAdd the SQL Server IDataAccessPolicyFactory. The CdcProcessor and
		// DataChangeEventProcessor both require it for Polly-wrapped SQL calls.
		// Consumers who register their own policy factory retain precedence via
		// TryAdd semantics.
		builder.Services.TryAddSingleton<IDataAccessPolicyFactory, SqlDataAccessPolicyFactory>();

		// Register the change-event processor factory used by the Quartz CdcJob. Registering it
		// here means any SQL Server CDC setup via AddCdcProcessor(cdc => cdc.UseSqlServer(...))
		// makes CdcJob resolvable, in addition to the focused AddSqlServerCdcJob(...) entry point.
		builder.Services.TryAddSingleton<IDataChangeEventProcessorFactory, DataChangeEventProcessorFactory>();

		// Auto-register IDatabaseOptions from SqlServerCdcOptions at resolution time.
		// Uses a factory so CaptureInstances derives from CdcOptions.TrackedTables
		// at resolution time — after IPostConfigureOptions (BindTrackedTables, etc.)
		// have merged config-driven tables. This makes TrackedTables the single source
		// of truth for which capture instances are polled.
		//
		// DatabaseName may come from either the fluent builder (.DatabaseName("X"))
		// or from BindConfiguration — both populate SqlServerCdcOptions.DatabaseName.
		// We resolve it at DI resolution time so config-bound values are available.
		// TryAdd ensures manual registration still takes precedence.
		{
			// Capture builder-time overrides (may be null if using BindConfiguration).
			var capturedBuilderDbName = sqlOptions.Connection.DatabaseName;
			var capturedBuilderDbConnId = sqlOptions.Connection.DatabaseConnectionIdentifier;
			var capturedBuilderStateConnId = sqlOptions.Connection.StateConnectionIdentifier;
			var capturedStopOnMissing = sqlOptions.StopOnMissingTableHandler;
			var capturedBuilderInstances = sqlOptions.CaptureInstances;
			var capturedBatchSize = sqlOptions.BatchSize;

			builder.Services.TryAddSingleton<IDatabaseOptions>(sp =>
			{
				var resolvedOptions = sp.GetRequiredService<IOptions<SqlServerCdcOptions>>().Value;

				// Prefer builder-set value, fall back to config-bound value.
				var dbName = capturedBuilderDbName ?? resolvedOptions.Connection.DatabaseName
					?? throw new InvalidOperationException(
						"DatabaseName is required for IDatabaseOptions. Set it via .DatabaseName() on the builder " +
						"or include it in the configuration section bound via .BindConfiguration().");

				var dbConnId = capturedBuilderDbConnId ?? $"cdc-{dbName}";
				var stateConnId = capturedBuilderStateConnId ?? $"state-{dbName}";

				var cdcOptions = sp.GetRequiredService<IOptions<CdcOptions>>().Value;

				// TrackedTables are the source of truth; fold in any legacy fluent
				// capture instances (.CaptureInstances("x")) as identity-mapped entries.
				var tables = new List<CdcTableConfig>(cdcOptions.TrackedTables);
				if (capturedBuilderInstances is { Length: > 0 })
				{
					foreach (var instance in capturedBuilderInstances)
					{
						if (!string.IsNullOrEmpty(instance))
						{
							tables.Add(new CdcTableConfig { TableName = instance });
						}
					}
				}

				// From the options pipeline, not FromCdcOptions: the pipeline is seeded from CdcOptions at
				// registration, so this carries the derived values AND any consumer Configure delegate.
				var recoveryOptions = sp.GetRequiredService<IOptions<CdcRecoveryOptions>>().Value;

				return new DatabaseOptions(dbName, dbConnId, stateConnId)
				{
					Tables = [.. tables],
					StopOnMissingTableHandler = capturedStopOnMissing,
					ProducerBatchSize = capturedBatchSize,
					RecoveryOptions = recoveryOptions,
				};
			});
		}

		// Bridge SqlServerCdcOptions.PollingInterval → CdcProcessingOptions.PollingInterval
		// so the hosted service uses the interval configured via .PollingInterval() on the builder.
		var capturedCommandTimeoutSeconds = (int)sqlOptions.CommandTimeout.TotalSeconds;
		var capturedPollingInterval = sqlOptions.PollingInterval;
		_ = builder.Services.PostConfigure<Excalibur.Cdc.Processing.CdcProcessingOptions>(opt =>
		{
			opt.PollingInterval = capturedPollingInterval;
		});

		// Register SQL Server CDC state store with factory
		// Uses state factory when WithStateStore was called, source factory otherwise (backward compat)
		builder.Services.TryAddSingleton<ISqlServerCdcStateStore>(sp =>
		{
			var effectiveFactory = stateConnectionFactory ?? sourceConnectionFactory;
			var factory = effectiveFactory(sp);
			var stateStoreOptions = sp.GetRequiredService<IOptions<SqlServerCdcStateStoreOptions>>();
			return new CdcStateStore(factory, stateStoreOptions);
		});

		// Register a single CdcRepository instance shared by both ICdcRepository and ICdcRepositoryLsnMapping.
		// Previously each interface got its own instance, wasting a SQL connection.
		builder.Services.TryAddSingleton(sp =>
		{
			var factory = sourceConnectionFactory(sp);
			return new CdcRepository(factory(), capturedCommandTimeoutSeconds);
		});

		builder.Services.TryAddSingleton<ICdcRepository>(sp => sp.GetRequiredService<CdcRepository>());
		builder.Services.TryAddSingleton<ICdcRepositoryLsnMapping>(sp => sp.GetRequiredService<CdcRepository>());

		// Register SQL Server CDC processor with dual factories
		builder.Services.TryAddSingleton<ISqlServerCdcProcessor>(sp =>
		{
			var effectiveStateFactory = stateConnectionFactory ?? sourceConnectionFactory;
			var stateFactory = effectiveStateFactory(sp);

			var cdcRepository = sp.GetRequiredService<CdcRepository>();
			var stateStoreOptions = sp.GetRequiredService<IOptions<SqlServerCdcStateStoreOptions>>();
			var appLifetime = sp.GetRequiredService<IHostApplicationLifetime>();
			var policyFactory = sp.GetRequiredService<IDataAccessPolicyFactory>();
			var timeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;
			var logger = sp.GetRequiredService<ILogger<CdcProcessor>>();

			var databaseConfig = sp.GetService<IDatabaseOptions>()
								 ?? throw new InvalidOperationException(
									 "IDatabaseOptions is required for CdcProcessor. Register an implementation or use the " +
									 "overload that provides database configuration.");


			var fatalErrorOptions = sp.GetService<IOptions<CdcFatalErrorOptions<DataChangeEvent>>>();
			var idempotencyFilter = sp.GetService<ICdcIdempotencyFilter>();

			// Opt-in single-active consumer: when the consumer has registered leader election, resolve it so
			// only the leader processes and the checkpoint write is fenced. Absent (single-instance) → null,
			// and the processor runs unconditionally exactly as before.
			var leaderElection = sp.GetService<ILeaderElection>();

			// Shared failure classifier (present when Dispatch is wired) so the checkpoint-write fatal decision
			// routes through the same CdcFatalGuard the other providers use.
			var failureClassifier = sp.GetService<IMessageFailureClassifier>();

			return new CdcProcessor(
				appLifetime,
				databaseConfig,
				cdcRepository,
				stateFactory,
				stateStoreOptions,
				policyFactory,
				timeProvider,
				logger,
				fatalErrorOptions,
				idempotencyFilter,
				leaderElection,
				failureClassifier);
		});

		// Forward to base interface so consumers can depend on the abstraction level they need
		builder.Services.TryAddSingleton<ICdcProcessor<DataChangeEvent>>(
			sp => sp.GetRequiredService<ISqlServerCdcProcessor>());

		// Register DataChangeEventProcessor for background processing adapter
		builder.Services.TryAddSingleton<IDataChangeEventProcessor>(sp =>
		{
			var effectiveStateFactory = stateConnectionFactory ?? sourceConnectionFactory;
			var stateFactory = effectiveStateFactory(sp);

			var cdcRepository = sp.GetRequiredService<CdcRepository>();
			var stateStoreOptions = sp.GetRequiredService<IOptions<SqlServerCdcStateStoreOptions>>();
			var appLifetime = sp.GetRequiredService<IHostApplicationLifetime>();
			var policyFactory = sp.GetRequiredService<IDataAccessPolicyFactory>();
			var timeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;
			var logger = sp.GetRequiredService<ILogger<DataChangeEventProcessor>>();

			var databaseConfig = sp.GetService<IDatabaseOptions>()
								 ?? throw new InvalidOperationException(
									 "IDatabaseOptions is required for DataChangeEventProcessor. Register an implementation or use the " +
									 "overload that provides database configuration.");


			var fatalErrorOptions = sp.GetService<IOptions<CdcFatalErrorOptions<DataChangeEvent>>>();
			var idempotencyFilter = sp.GetService<ICdcIdempotencyFilter>();

			// Resolved and forwarded for the same reason the direct processor above resolves them. Omitting
			// them here does not disable fencing visibly -- it makes the hosted processor take the
			// null-election unconditional path and checkpoint with a null token, so an application that
			// registered a leader-election provider still gets replicas processing the same feed with no
			// fence between them. Both remain optional: a single-instance host registers neither and is
			// unaffected.
			var leaderElection = sp.GetService<ILeaderElection>();
			var failureClassifier = sp.GetService<IMessageFailureClassifier>();

			return new DataChangeEventProcessor(
				appLifetime,
				databaseConfig,
				cdcRepository,
				stateFactory,
				stateStoreOptions,
				sp,
				policyFactory,
				timeProvider,
				logger,
				fatalErrorOptions,
				idempotencyFilter,
				leaderElection,
				failureClassifier);
		});

		// Register ICdcBackgroundProcessor adapter for the hosted service
		builder.Services.TryAddSingleton<ICdcBackgroundProcessor>(sp =>
			new SqlServerCdcBackgroundProcessorAdapter(
				sp.GetRequiredService<IDataChangeEventProcessor>()));
	}

}
