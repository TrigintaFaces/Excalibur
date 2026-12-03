// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Observability;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using Npgsql;

using Excalibur.EventSourcing.Subscriptions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Postgres event sourcing services.
/// </summary>
/// <remarks>
/// <para>
/// <b>For event store and snapshot store registration, use the canonical builder pattern:</b>
/// <code>
/// services.AddExcalibur(x => x.AddEventSourcing(es =&gt;
/// {
///     es.UsePostgres(pg =&gt; pg.ConnectionString("Host=localhost;Database=MyApp;"))
///       .AddRepository&lt;OrderAggregate, Guid&gt;();
/// }));
/// </code>
/// </para>
/// <para>
/// This class retains materialized view store and migrator registration methods
/// that are not yet covered by the builder pattern.
/// </para>
/// </remarks>
public static class PostgresEventSourcingServiceCollectionExtensions
{
	/// <summary>
	/// Registers the PostgreSQL-backed durable subscription checkpoint store.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Register this whenever a catch-up subscription or a global-stream projection runs in a process
	/// that can restart.</b> Without it the core registers an IN-MEMORY checkpoint store, and an
	/// in-memory checkpoint means every subscription replays the stream from position zero on every
	/// process start — an append-only store makes that work grow without bound, and every projection is
	/// rebuilt on each restart and each deployment.
	/// </para>
	/// <para>
	/// The in-memory default is registered with <c>TryAdd</c>, so this registration wins whether it runs
	/// before or after the core's: before, and the core's <c>TryAdd</c> finds a registration already
	/// present and does nothing; after, and this one is resolved as the later registration of the same
	/// service type. Ordering relative to <c>AddEventSourcing</c> therefore does not matter.
	/// </para>
	/// <para>
	/// Requires the checkpoint table from the shipped schema script. The store fails loudly rather than
	/// creating it: a subscription silently starting from zero against a missing table is the failure
	/// this registration exists to prevent.
	/// </para>
	/// </remarks>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionFactory">Creates a connection to the checkpoint database.</param>
	/// <param name="schema">The schema holding the checkpoint table. Default: "public".</param>
	/// <param name="table">The checkpoint table name. Default: "subscription_checkpoints".</param>
	/// <returns>The service collection, for chaining.</returns>
	public static IServiceCollection AddPostgresSubscriptionCheckpointStore(
		this IServiceCollection services,
		Func<NpgsqlConnection> connectionFactory,
		string schema = "public",
		string table = "subscription_checkpoints")
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(connectionFactory);

		services.AddSingleton<ISubscriptionCheckpointStore>(
			_ => new PostgresSubscriptionCheckpointStore(connectionFactory, schema, table));

		// Emitted from the SAME call that wires the store, never separately registerable: a host
		// that did not wire a durable checkpoint cannot carry a truthful-looking durability marker.
		services.TryAddSingleton<ISubscriptionCheckpointDurability, SubscriptionCheckpointDurabilityMarker>();

		return services;
	}

	/// <summary>
	/// Adds Postgres materialized view store implementation with an NpgsqlDataSource.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="dataSource">The NpgsqlDataSource for creating connections.</param>
	/// <param name="viewTableName">Optional view table name. Defaults to "materialized_views".</param>
	/// <param name="positionTableName">Optional position table name. Defaults to "materialized_view_positions".</param>
	/// <param name="schemaName">
	/// The schema holding both tables. Defaults to <c>public</c>. Every statement the store runs names it
	/// explicitly, so the tables must be provisioned in this schema rather than wherever the connection's
	/// <c>search_path</c> happens to point.
	/// </param>
	/// <returns>The service collection for method chaining.</returns>
	public static IServiceCollection AddPostgresMaterializedViewStore(
		this IServiceCollection services,
		NpgsqlDataSource dataSource,
		string? viewTableName = null,
		string? positionTableName = null,
		string schemaName = "public")
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(dataSource);

		// Idempotent single-tenant default, so GetRequiredService<ITenantContext>() below always resolves
		// for a host that never registered multi-tenancy. A multi-tenant host registers its own first and
		// TryAdd leaves it alone.
		services.AddDefaultTenantContext();

		services.TryAddSingleton<IMaterializedViewStore>(sp =>
			new PostgresMaterializedViewStore(
				dataSource,
				sp.GetRequiredService<ILogger<PostgresMaterializedViewStore>>(),
				sp.GetRequiredService<ITenantContext>(),
				viewTableName,
				positionTableName,
				jsonOptions: null,
				schemaName));

		return services;
	}

	/// <summary>
	/// Adds Postgres schema migrator implementation with an NpgsqlDataSource.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="dataSource">The NpgsqlDataSource for creating connections.</param>
	/// <param name="migrationAssembly">The assembly containing migration scripts as embedded resources.</param>
	/// <param name="migrationNamespace">The namespace prefix for migration resources (e.g., "MyApp.Migrations").</param>
	/// <returns>The service collection for method chaining.</returns>
	public static IServiceCollection AddPostgresMigrator(
		this IServiceCollection services,
		NpgsqlDataSource dataSource,
		Assembly migrationAssembly,
		string migrationNamespace)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(dataSource);
		ArgumentNullException.ThrowIfNull(migrationAssembly);
		ArgumentNullException.ThrowIfNull(migrationNamespace);

		services.TryAddSingleton<IMigrator>(sp =>
			new PostgresMigrator(
				dataSource,
				migrationAssembly,
				migrationNamespace,
				sp.GetRequiredService<ILogger<PostgresMigrator>>()));

		return services;
	}

	/// <summary>
	/// Adds Postgres schema migrator with options configuration.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action for migrator options.</param>
	/// <returns>The service collection for method chaining.</returns>
	/// <remarks>
	/// <para>
	/// <b>Usage:</b>
	/// <code>
	/// services.AddPostgresMigrator(options =>
	/// {
	///     options.ConnectionString = configuration.GetConnectionString("EventStore");
	///     options.AutoMigrateOnStartup = true;
	/// });
	/// </code>
	/// </para>
	/// <para>
	/// With <see cref="PostgresMigratorOptions.MigrationAssembly"/> and
	/// <see cref="PostgresMigratorOptions.MigrationNamespace"/> left unset, the migrator applies this package's
	/// own schema scripts, which are embedded in the package, together with the embedded schema of every other
	/// Excalibur Postgres store registered in the same container (outbox, inbox, saga and saga timeouts), so a
	/// fresh database is usable without copying any script. The embedded scripts use the default schema and
	/// table names, and the inbox script is the single-tenant one. Name an assembly and namespace to run your
	/// own scripts instead; the two sets are not combined.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddPostgresMigrator(
		this IServiceCollection services,
		Action<PostgresMigratorOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new PostgresMigratorOptions();
		configure(options);

		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			throw new InvalidOperationException(
				"ConnectionString must be configured for Postgres migrator. " +
				"Set PostgresMigratorOptions.ConnectionString.");
		}

		// Neither named: apply the scripts this package embeds, plus those of the other Excalibur Postgres
		// stores registered in this container, so a fresh database gets the framework's tables without the
		// consumer copying DDL out of any package.
		var frameworkSchema = options.MigrationAssembly is null && options.MigrationNamespace is null;
		if (frameworkSchema)
		{
			options.MigrationAssembly = typeof(PostgresMigrator).Assembly;
			options.MigrationNamespace = FrameworkSchemaNamespace;
		}

		if (options.MigrationAssembly == null)
		{
			throw new InvalidOperationException(
				"MigrationAssembly must be configured for Postgres migrator. " +
				"Set PostgresMigratorOptions.MigrationAssembly to the assembly containing migration scripts.");
		}

		if (string.IsNullOrWhiteSpace(options.MigrationNamespace))
		{
			throw new InvalidOperationException(
				"MigrationNamespace must be configured for Postgres migrator. " +
				"Set PostgresMigratorOptions.MigrationNamespace to the namespace prefix for migration resources.");
		}

		_ = services.Configure(configure);
#pragma warning disable CA2000 // Dispose objects before losing scope -- managed by DI container
		var migratorDataSource = NpgsqlDataSource.Create(options.ConnectionString);
#pragma warning restore CA2000
		services.TryAddSingleton(migratorDataSource);
		if (frameworkSchema)
		{
			// Each Excalibur Postgres store registration contributes its assembly under this key; its scripts
			// are embedded as "<assembly name>.Schema.<file>.sql".
			services.TryAddSingleton<IMigrator>(sp =>
				new PostgresMigrator(
					migratorDataSource,
					[
						(typeof(PostgresMigrator).Assembly, FrameworkSchemaNamespace),
						.. sp.GetKeyedServices<Assembly>(PostgresFrameworkSchemaKey)
							.Distinct()
							.Select(static assembly => (assembly, assembly.GetName().Name + ".Schema")),
					],
					sp.GetRequiredService<ILogger<PostgresMigrator>>()));
		}
		else
		{
			_ = services.AddPostgresMigrator(
				migratorDataSource,
				options.MigrationAssembly,
				options.MigrationNamespace);
		}

		if (options.AutoMigrateOnStartup)
		{
			_ = services.AddHostedService<PostgresMigrationHostedService>();
		}

		return services;
	}

	private const string FrameworkSchemaNamespace = "Excalibur.EventSourcing.Postgres.Schema";

	// The key the outbox, inbox and saga Postgres packages register their assembly under; it is a string
	// shared by convention because those packages do not reference this one.
	private const string PostgresFrameworkSchemaKey = "Excalibur.Postgres.Schema";

	internal static void RegisterEventStoreTelemetryWrapper(IServiceCollection services)
	{
		_ = services.AddMetrics();
		// NOTE: the ITenantScopingCapability<IEventStore> marker is emitted by AddTenantAwareStore at the
		// concrete store registration (RegisterEventStore), inseparably from the store wiring —
		// not here, where it was decoupled from the store that must honor the tenant.
		services.AddKeyedSingleton<IEventStore>("postgres", (sp, _) =>
		{
			var meter = sp.GetRequiredService<IMeterFactory>().Create(EventSourcingMeters.EventStore);
			return new TelemetryEventStore(
				sp.GetRequiredService<PostgresEventStore>(),
				meter,
				new ActivitySource(EventSourcingActivitySources.EventStore),
				"Postgres");
		});
		services.TryAddKeyedSingleton<IEventStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IEventStore>("postgres"));

		// Attest the transactional-append capability (PostgresEventStore : ITransactionalEventStore) at
		// wire time so the outbox-staging validator can probe registration without resolving the store —
		// it is wrapped in a TelemetryEventStore here, which would defeat an instance check.
		services.TryAddSingleton<TransactionalEventStoreMarker>();
	}

	internal static void RegisterSnapshotStoreTelemetryWrapper(IServiceCollection services)
	{
		_ = services.AddMetrics();
		services.AddKeyedSingleton<ISnapshotStore>("postgres", (sp, _) =>
		{
			var meter = sp.GetRequiredService<IMeterFactory>().Create(EventSourcingMeters.SnapshotStore);
			return new TelemetrySnapshotStore(
				sp.GetRequiredService<PostgresSnapshotStore>(),
				meter,
				new ActivitySource(EventSourcingActivitySources.SnapshotStore),
				"Postgres");
		});
		services.TryAddKeyedSingleton<ISnapshotStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ISnapshotStore>("postgres"));
	}
}
