// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using System.Diagnostics.CodeAnalysis;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Sqlite;
using Excalibur.EventSourcing.Subscriptions;
using Excalibur.EventSourcing.Sqlite.DependencyInjection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring SQLite event sourcing services.
/// </summary>
public static class SqliteEventSourcingServiceCollectionExtensions
{
	/// <summary>The service key this provider publishes its stores under.</summary>
	private const string SqliteProviderKey = "sqlite";

	/// <summary>The service key the core's non-keyed store aliases forward to.</summary>
	private const string DefaultProviderKey = "default";

	/// <summary>
	/// Registers the SQLite-backed durable subscription checkpoint store.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Register this whenever a catch-up subscription or a global-stream projection runs in a process
	/// that can restart.</b> SQLite is embedded, so it is tempting to treat the checkpoint as process
	/// state — but the process is exactly what restarts. Without this the core registers an IN-MEMORY
	/// store and every subscription replays the whole stream on each start.
	/// </para>
	/// <para>
	/// The in-memory default is registered with <c>TryAdd</c>, so this registration wins whether it runs
	/// before or after the core's. Requires the checkpoint table from the shipped schema script.
	/// </para>
	/// </remarks>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionString">The connection string for the checkpoint database.</param>
	/// <param name="table">The checkpoint table name. Default: "SubscriptionCheckpoints".</param>
	/// <returns>The service collection, for chaining.</returns>
	public static IServiceCollection AddSqliteSubscriptionCheckpointStore(
		this IServiceCollection services,
		string connectionString,
		string table = "SubscriptionCheckpoints")
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

		services.AddSingleton<ISubscriptionCheckpointStore>(
			_ => new SqliteSubscriptionCheckpointStore(connectionString, table));

		// Emitted from the SAME call that wires the store, never separately registerable: a host
		// that did not wire a durable checkpoint cannot carry a truthful-looking durability marker.
		services.TryAddSingleton<ISubscriptionCheckpointDurability, SubscriptionCheckpointDurabilityMarker>();

		return services;
	}

	/// <summary>
	/// Configures SQLite as the event sourcing provider.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">Configuration action for SQLite options.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when <see cref="SqliteEventSourcingOptions.ConnectionString"/> is not configured.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(es =&gt;
	/// {
	///     es.UseSqlite(options =&gt;
	///     {
	///         options.ConnectionString = "Data Source=events.db";
	///     });
	/// }));
	/// </code>
	/// </example>
	public static IEventSourcingBuilder UseSqlite(
		this IEventSourcingBuilder builder,
		Action<SqliteEventSourcingOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new SqliteEventSourcingOptions();
		configure(options);

		return builder.UseSqliteCore(options);
	}

	/// <summary>
	/// Configures SQLite as the event sourcing provider using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="SqliteEventSourcingOptions"/>.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when <see cref="SqliteEventSourcingOptions.ConnectionString"/> is not configured.
	/// </exception>
	[RequiresUnreferencedCode("Binding configuration to the options type reflects over its members, which trimming may remove. Configure the options in code instead of binding IConfiguration.")]
	[RequiresDynamicCode("Binding configuration to the options type can require runtime code generation, which native AOT does not support. Configure the options in code instead of binding IConfiguration.")]
	public static IEventSourcingBuilder UseSqlite(
		this IEventSourcingBuilder builder,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configuration);

		var options = new SqliteEventSourcingOptions();
		configuration.Bind(options);

		return builder.UseSqliteCore(options);
	}

	private static IEventSourcingBuilder UseSqliteCore(
		this IEventSourcingBuilder builder,
		SqliteEventSourcingOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			throw new InvalidOperationException(
				"ConnectionString must be configured for SQLite event sourcing. " +
				"Set SqliteEventSourcingOptions.ConnectionString (e.g., \"Data Source=events.db\").");
		}

		// Published through IOptions so the store and any consumer Configure<> read one options instance.
		_ = builder.Services.AddOptions<SqliteEventSourcingOptions>()
			.Configure(opt =>
			{
				opt.ConnectionString = options.ConnectionString;
				opt.EventStoreTable = options.EventStoreTable;
				opt.SnapshotStoreTable = options.SnapshotStoreTable;
			})
			.Validate(static o => !string.IsNullOrWhiteSpace(o.ConnectionString), "SqliteEventSourcingOptions.ConnectionString must be configured.")
			.ValidateOnStart();

		_ = builder.Services.AddDefaultTenantContext();

		// AddTenantAwareStore builds the store (injecting ITenantContext for the row-level tenant
		// predicate, since this store's constructor declares one) AND emits the
		// ITenantScopingCapability<IEventStore> marker inseparably (matching the seam every other provider
		// registers IEventStore through) -- the marker cannot exist without the store that must honor the
		// tenant, and AddMultiTenancy(RowDiscriminator)'s fail-closed capability check now finds a
		// truthful marker for SQLite instead of refusing to start.
		builder.Services.AddTenantAwareStore<IEventStore, SqliteEventStore>(sp =>
		{
			var resolved = sp.GetRequiredService<IOptions<SqliteEventSourcingOptions>>().Value;
			return new SqliteEventStore(
				resolved.ConnectionString,
				sp.GetRequiredService<ILogger<SqliteEventStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				table: resolved.EventStoreTable,
				tenantContextOptions: sp.GetRequiredService<IOptions<TenantContextOptions>>());
		});

		// Mirror the event store registration immediately above: AddTenantAwareStore injects ITenantContext
		// AND emits the ITenantScopingCapability<ISnapshotStore> marker inseparably, matching how Postgres
		// registers its snapshot store. ISnapshotStore is not in the RowDiscriminator gate's required-contract
		// list, so this does not change what AddMultiTenancy accepts or rejects -- it removes the one
		// remaining path (a bare TryAddSingleton) through which this store could have been built without the
		// tenant context it requires.
		builder.Services.AddTenantAwareStore<ISnapshotStore, SqliteSnapshotStore>(sp =>
			new SqliteSnapshotStore(
				options.ConnectionString,
				sp.GetRequiredService<ILogger<SqliteSnapshotStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				table: options.SnapshotStoreTable,
				tenantContextOptions: sp.GetRequiredService<IOptions<TenantContextOptions>>()));

		// AddTenantAwareStore registers the CONCRETE store -- it names the contract only to decide which
		// tenancy capability to attest. Publishing the contract is the provider's job, and it is keyed: the
		// core registers a non-keyed IEventStore/ISnapshotStore alias that forwards to the "default" key, so
		// a provider that registers neither key leaves both the keyed and the non-keyed resolution with
		// nothing behind them. Every sibling provider closes this the same way, and SQLite alone did not --
		// which made the startup prerequisite validator report a correctly-configured host as having no
		// event store at all, and made anything resolving the contract (a repository, erasure, notification)
		// fail at the point of use.
		builder.Services.TryAddKeyedSingleton<IEventStore>(
			SqliteProviderKey, (sp, _) => sp.GetRequiredService<SqliteEventStore>());
		builder.Services.TryAddKeyedSingleton<IEventStore>(
			DefaultProviderKey, (sp, _) => sp.GetRequiredKeyedService<IEventStore>(SqliteProviderKey));

		builder.Services.TryAddKeyedSingleton<ISnapshotStore>(
			SqliteProviderKey, (sp, _) => sp.GetRequiredService<SqliteSnapshotStore>());
		builder.Services.TryAddKeyedSingleton<ISnapshotStore>(
			DefaultProviderKey, (sp, _) => sp.GetRequiredKeyedService<ISnapshotStore>(SqliteProviderKey));

		// The global stream query is what lets projections, materialized views, projection rebuilds and
		// the lag read-model run on this provider. Without it those features resolve nothing and the
		// provider is an event store that silently cannot project.
		// The counter rolls back with an aborted append, so waiting on the next position is sound.
		builder.Services.TryAddSingleton<IGlobalStreamQuery>(sp => new ContiguousGlobalStreamQuery(
			new SqliteGlobalStreamQuery(
				options.ConnectionString,
				options.EventStoreTable,
				sp.GetRequiredService<IOptions<TenantContextOptions>>().Value.RequireTenant),
			sp.GetRequiredService<ILogger<ContiguousGlobalStreamQuery>>(), sp.GetService<ProjectionHealthState>()));
		// Declared at the SAME seam that registers the reader, so it cannot drift from what it attests.
		// The reader above is TryAdd -- correct, since a consumer may override it -- which means a SECOND
		// provider's registration is a silent no-op and the host then reads the wrong store with every
		// signal reporting healthy. This is AddSingleton so duplicates accumulate and can be counted.
		_ = builder.Services.DeclareGlobalStreamReader("UseSqlite");

		return builder;
	}
}
