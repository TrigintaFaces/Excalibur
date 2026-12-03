// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Sharding;
using Excalibur.Data.Sharding;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Elasticsearch tenant shard providers.
/// </summary>
public static class ElasticSearchTenantShardingExtensions
{
	/// <summary>
	/// Registers the Elasticsearch <see cref="ITenantStoreResolver{TStore}"/> for
	/// <see cref="IProjectionStore{TProjection}"/>, which builds an index-per-tenant projection store for a
	/// shard. No routing projection store consumes this resolver yet, so registering it alone routes nothing.
	/// </summary>
	/// <typeparam name="TProjection">The projection type.</typeparam>
	public static IEventSourcingBuilder UseElasticSearchTenantProjectionStore<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.Interfaces)] TProjection>(
		this IEventSourcingBuilder builder)
		where TProjection : class
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.TryAddSingleton<ITenantStoreResolver<IProjectionStore<TProjection>>>(sp =>
			new ElasticSearchTenantProjectionStoreResolver<TProjection>(
				sp.GetRequiredService<ITenantShardMap>(),
				sp.GetRequiredService<ILoggerFactory>(),
				sp.GetRequiredService<IOptionsMonitor<ElasticSearchProjectionStoreOptions>>()));

		return builder;
	}
}
