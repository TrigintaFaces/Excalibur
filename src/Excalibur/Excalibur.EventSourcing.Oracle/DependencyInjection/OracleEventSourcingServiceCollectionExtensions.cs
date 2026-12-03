// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Projections;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Oracle;
using Excalibur.EventSourcing.Oracle.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using global::Oracle.ManagedDataAccess.Client;

using Excalibur.EventSourcing.Subscriptions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Oracle event sourcing services.
/// </summary>
public static class OracleEventSourcingServiceCollectionExtensions
{
	/// <summary>
	/// Adds the Oracle event store with a connection factory (advanced scenarios: multi-database, custom pooling).
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionFactory">Factory for creating Oracle connections.</param>
	/// <param name="schema">The schema name for the event store table. Default: "EXCALIBUR".</param>
	/// <param name="table">The event store table name. Default: "EVENTSTOREEVENTS".</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOracleEventStore(
		this IServiceCollection services,
		Func<OracleConnection> connectionFactory,
		string schema = "EXCALIBUR",
		string table = "EVENTSTOREEVENTS")
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(connectionFactory);

		services.AddDefaultTenantContext();
		// AddTenantAwareStore builds the store (injecting ITenantContext, since this store's constructor
		// declares one) AND emits the ITenantScopingCapability<IEventStore> marker inseparably, so the
		// attestation cannot exist without the wiring it describes. A bare keyed registration here wired a
		// store that honors the ambient tenant while attesting nothing, so RowDiscriminator refused every
		// Oracle host — a gate rejecting a correct host, not a leak.
		_ = services.AddTenantAwareStore<IEventStore, OracleEventStore>(sp =>
			new OracleEventStore(
				connectionFactory,
				sp.GetRequiredService<ILogger<OracleEventStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				schema: schema,
				table: table));
		services.TryAddKeyedSingleton<IEventStore>("oracle", (sp, _) =>
			sp.GetRequiredService<OracleEventStore>());
		services.TryAddKeyedSingleton<IEventStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IEventStore>("oracle"));

		// Attest the transactional-append capability (OracleEventStore : ITransactionalEventStore) at wire
		// time so the outbox-staging validator can probe registration without resolving the store.
		services.TryAddSingleton<TransactionalEventStoreMarker>();

		// The global stream query is what lets projections, materialized views, projection rebuilds and
		// the lag read-model run on this provider. Without it those features resolve nothing and the
		// provider is an event store that silently cannot project.
		// The append transaction owns position allocation, so a missing next position must stop a scan.
		services.TryAddSingleton<IGlobalStreamQuery>(sp => new ContiguousGlobalStreamQuery(
			new OracleGlobalStreamQuery(connectionFactory, schema, table),
			sp.GetRequiredService<ILogger<ContiguousGlobalStreamQuery>>(), sp.GetService<ProjectionHealthState>()));
		// Declared at the SAME seam that registers the reader, so it cannot drift from what it
		// attests. The reader above is TryAdd -- correct, since a consumer may override it -- which
		// means a SECOND provider's registration is a silent no-op and the host then reads the wrong
		// store with every signal reporting healthy. This declaration is AddSingleton so duplicates
		// accumulate and a startup validator can count them.
		_ = services.DeclareGlobalStreamReader("UseOracle");

		return services;
	}

	/// <summary>
	/// Adds the Oracle event store configured via <see cref="OracleEventStoreOptions"/>, validated at startup.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action for event store options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOracleEventStore(
		this IServiceCollection services,
		Action<OracleEventStoreOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.Configure(configure);
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<OracleEventStoreOptions>, OracleEventStoreOptionsValidator>());
		_ = services.AddOptions<OracleEventStoreOptions>()
			.ValidateOnStart();

		services.AddDefaultTenantContext();
		// AddTenantAwareStore builds the store (injecting ITenantContext, since this store's constructor
		// declares one) AND emits the ITenantScopingCapability<IEventStore> marker inseparably, so the
		// attestation cannot exist without the wiring it describes. A bare keyed registration here wired a
		// store that honors the ambient tenant while attesting nothing, so RowDiscriminator refused every
		// Oracle host — a gate rejecting a correct host, not a leak.
		_ = services.AddTenantAwareStore<IEventStore, OracleEventStore>(sp =>
		{
			var options = sp.GetRequiredService<IOptions<OracleEventStoreOptions>>().Value;
			var connectionString = options.ConnectionString
				?? throw new InvalidOperationException("Oracle event store ConnectionString is not configured.");

			return new OracleEventStore(
				() => new OracleConnection(connectionString),
				sp.GetRequiredService<ILogger<OracleEventStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				schema: options.Schema,
				table: options.Table);
		});
		services.TryAddKeyedSingleton<IEventStore>("oracle", (sp, _) =>
			sp.GetRequiredService<OracleEventStore>());
		services.TryAddKeyedSingleton<IEventStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IEventStore>("oracle"));

		// Attest the transactional-append capability (OracleEventStore : ITransactionalEventStore) at wire
		// time so the outbox-staging validator can probe registration without resolving the store.
		services.TryAddSingleton<TransactionalEventStoreMarker>();

		// The global stream query is what lets projections, materialized views, projection rebuilds and
		// the lag read-model run on this provider. Without it those features resolve nothing and the
		// provider is an event store that silently cannot project.
		services.TryAddSingleton<IGlobalStreamQuery>(sp =>
		{
			var o = sp.GetRequiredService<IOptions<OracleEventStoreOptions>>().Value;
		// Declared at the SAME seam that registers the reader, so it cannot drift from what it
		// attests. The reader above is TryAdd -- correct, since a consumer may override it -- which
		// means a SECOND provider's registration is a silent no-op and the host then reads the wrong
		// store with every signal reporting healthy. This declaration is AddSingleton so duplicates
		// accumulate and a startup validator can count them.
		_ = services.DeclareGlobalStreamReader("UseOracle");
			var cs = o.ConnectionString
				?? throw new InvalidOperationException("Oracle event store ConnectionString is not configured.");

			return new ContiguousGlobalStreamQuery(
				new OracleGlobalStreamQuery(() => new OracleConnection(cs), o.Schema, o.Table),
				sp.GetRequiredService<ILogger<ContiguousGlobalStreamQuery>>(), sp.GetService<ProjectionHealthState>());
		});

		return services;
	}

	/// <summary>
	/// Registers the Oracle-backed durable subscription checkpoint store.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Register this whenever a catch-up subscription or a global-stream projection runs in a process
	/// that can restart.</b> Without it the core registers an IN-MEMORY checkpoint store, so every
	/// subscription replays the stream from position zero on each process start — work that grows
	/// without bound on an append-only store.
	/// </para>
	/// <para>
	/// The in-memory default is registered with <c>TryAdd</c>, so this registration wins whether it runs
	/// before or after the core's. Requires the checkpoint table from the shipped schema script.
	/// </para>
	/// </remarks>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionFactory">Creates a connection to the checkpoint database.</param>
	/// <param name="schema">The schema holding the checkpoint table. Default: "EXCALIBUR".</param>
	/// <param name="table">The checkpoint table name. Default: "SUBSCRIPTIONCHECKPOINTS".</param>
	/// <returns>The service collection, for chaining.</returns>
	public static IServiceCollection AddOracleSubscriptionCheckpointStore(
		this IServiceCollection services,
		Func<OracleConnection> connectionFactory,
		string schema = "EXCALIBUR",
		string table = "SUBSCRIPTIONCHECKPOINTS")
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(connectionFactory);

		services.AddSingleton<ISubscriptionCheckpointStore>(
			_ => new OracleSubscriptionCheckpointStore(connectionFactory, schema, table));

		// Emitted from the SAME call that wires the store, never separately registerable: a host
		// that did not wire a durable checkpoint cannot carry a truthful-looking durability marker.
		services.TryAddSingleton<ISubscriptionCheckpointDurability, SubscriptionCheckpointDurabilityMarker>();

		return services;
	}

	/// <summary>
	/// Adds the Oracle snapshot store with a connection factory.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="connectionFactory">Factory for creating Oracle connections.</param>
	/// <param name="schema">The schema name for the snapshot store table. Default: "EXCALIBUR".</param>
	/// <param name="table">The snapshot store table name. Default: "EVENTSTORESNAPSHOTS".</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOracleSnapshotStore(
		this IServiceCollection services,
		Func<OracleConnection> connectionFactory,
		string schema = "EXCALIBUR",
		string table = "EVENTSTORESNAPSHOTS")
	{
		// Self-sufficient rather than order-dependent: this method resolves ITenantContext as a REQUIRED
		// service, so it wires the default itself instead of relying on a sibling registration having run
		// first. TryAdd makes it idempotent, and a consumer's own context still wins.
		_ = services.AddDefaultTenantContext();

		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(connectionFactory);

		// Keyed registration mirroring the sibling IEventStore so the core's keyed-"default" consumers
		// (GDPR snapshot erasure resolves ISnapshotStore via GetKeyedService("default")) participate on Oracle.
		// AddTenantAwareStore builds the store (injecting ITenantContext, since this store's constructor
		// declares one) AND emits the ITenantScopingCapability<ISnapshotStore> marker inseparably, so the
		// attestation cannot exist without the wiring it describes. A bare keyed registration here wired a
		// store that honors the ambient tenant while attesting nothing, so RowDiscriminator refused every
		// Oracle host — a gate rejecting a correct host, not a leak.
		_ = services.AddTenantAwareStore<ISnapshotStore, OracleSnapshotStore>(sp =>
			new OracleSnapshotStore(
				connectionFactory,
				sp.GetRequiredService<ILogger<OracleSnapshotStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				schema: schema,
				table: table));
		services.TryAddKeyedSingleton<ISnapshotStore>("oracle", (sp, _) =>
			sp.GetRequiredService<OracleSnapshotStore>());
		services.TryAddKeyedSingleton<ISnapshotStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ISnapshotStore>("oracle"));

		return services;
	}

	/// <summary>
	/// Adds the Oracle snapshot store configured via <see cref="OracleSnapshotStoreOptions"/>, validated at startup.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action for snapshot store options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddOracleSnapshotStore(
		this IServiceCollection services,
		Action<OracleSnapshotStoreOptions> configure)
	{
		// Self-sufficient rather than order-dependent: this method resolves ITenantContext as a REQUIRED
		// service, so it wires the default itself instead of relying on a sibling registration having run
		// first. TryAdd makes it idempotent, and a consumer's own context still wins.
		_ = services.AddDefaultTenantContext();

		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.Configure(configure);
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<OracleSnapshotStoreOptions>, OracleSnapshotStoreOptionsValidator>());
		_ = services.AddOptions<OracleSnapshotStoreOptions>().ValidateOnStart();

		// Keyed registration mirroring the sibling IEventStore so the core's keyed-"default" consumers
		// (GDPR snapshot erasure resolves ISnapshotStore via GetKeyedService("default")) participate on Oracle.
		// AddTenantAwareStore builds the store (injecting ITenantContext, since this store's constructor
		// declares one) AND emits the ITenantScopingCapability<ISnapshotStore> marker inseparably, so the
		// attestation cannot exist without the wiring it describes. A bare keyed registration here wired a
		// store that honors the ambient tenant while attesting nothing, so RowDiscriminator refused every
		// Oracle host — a gate rejecting a correct host, not a leak.
		_ = services.AddTenantAwareStore<ISnapshotStore, OracleSnapshotStore>(sp =>
		{
			var options = sp.GetRequiredService<IOptions<OracleSnapshotStoreOptions>>().Value;
			var connectionString = options.ConnectionString
				?? throw new InvalidOperationException("Oracle snapshot store ConnectionString is not configured.");

			return new OracleSnapshotStore(
				() => new OracleConnection(connectionString),
				sp.GetRequiredService<ILogger<OracleSnapshotStore>>(),
				tenantContext: sp.GetRequiredService<ITenantContext>(),
				schema: options.Schema,
				table: options.Table);
		});
		services.TryAddKeyedSingleton<ISnapshotStore>("oracle", (sp, _) =>
			sp.GetRequiredService<OracleSnapshotStore>());
		services.TryAddKeyedSingleton<ISnapshotStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ISnapshotStore>("oracle"));

		return services;
	}
}
