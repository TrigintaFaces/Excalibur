// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.SqlServer.Sharding;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering SQL Server tenant shard providers.
/// </summary>
public static class SqlServerTenantShardingExtensions
{
	/// <summary>
	/// Registers the SQL Server <see cref="ITenantStoreResolver{TStore}"/> for
	/// <see cref="IEventStore"/>, enabling tenant-aware event store routing
	/// to SQL Server databases.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// Must be called after <c>EnableTenantSharding</c>. Each shard's connection string
	/// from <see cref="ShardInfo"/> is used to create a dedicated
	/// <see cref="Excalibur.EventSourcing.SqlServer.SqlServerEventStore"/> instance.
	/// ADO.NET manages per-connection-string pooling automatically.
	/// </para>
	/// <para>
	/// Each shard must explicitly declare <see cref="ShardInfo.SchemaName"/>, including <c>dbo</c>.
	/// Its connection string must target the same authoritative primary for writes and reads.
	/// The resolver creates fresh owned connections and exposes authoritative and bounded stream reads
	/// on its shard stores. Resolve capabilities through the outer routed store so tenant mediation applies.
	/// A writable endpoint check cannot distinguish the primary from an unrelated writable copy.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(builder =&gt;
	/// {
	///     builder.EnableTenantSharding(options =&gt;
	///     {
	///         options.DefaultShardId = "shard-default";
	///     });
	///     builder.UseSqlServerTenantEventStore();
	/// }));
	/// </code>
	/// </example>
	public static IEventSourcingBuilder UseSqlServerTenantEventStore(
		this IEventSourcingBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.AddDefaultTenantContext();
		builder.Services.TryAddSingleton<ITenantStoreResolver<IEventStore>>(sp =>
			new SqlServerTenantEventStoreResolver(
				sp.GetRequiredService<ITenantShardMap>(),
				sp.GetRequiredService<ILoggerFactory>(),
				sp.GetRequiredService<ITenantContext>()));

		return builder;
	}
}
