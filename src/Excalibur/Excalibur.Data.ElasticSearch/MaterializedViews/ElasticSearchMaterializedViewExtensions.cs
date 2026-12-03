// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.EventSourcing.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch;
using Excalibur.Data.ElasticSearch;
using Excalibur.Data;
using Excalibur.Data.ElasticSearch.MaterializedViews;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Elasticsearch materialized view store.
/// </summary>
public static class ElasticSearchMaterializedViewExtensions
{
	/// <summary>
	/// Configures the materialized view store to use Elasticsearch.
	/// </summary>
	/// <param name="builder">The materialized views builder.</param>
	/// <param name="configure">Action to configure Elasticsearch options.</param>
	/// <returns>The builder for fluent configuration.</returns>
	/// <example>
	/// <code>
	/// services.AddMaterializedViews(builder =>
	/// {
	///     builder.UseElasticSearch(options =>
	///     {
	///         options.NodeUri = "http://localhost:9200";
	///     });
	/// });
	/// </code>
	/// </example>
	public static IMaterializedViewsBuilder UseElasticSearch(
		this IMaterializedViewsBuilder builder,
		Action<ElasticSearchMaterializedViewStoreOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.AddOptions<ElasticSearchMaterializedViewStoreOptions>()
			.Configure(configure)
			.ValidateOnStart();

		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticSearchMaterializedViewStoreOptions>, ElasticSearchMaterializedViewStoreOptionsValidator>());

		// The store resolves its tenant partition from ITenantContext, so the container must be able to
		// supply one. Idempotent single-tenant default: a multi-tenant host registers its own first and
		// TryAdd leaves it alone.
		builder.Services.AddDefaultTenantContext();

		return builder.UseStore<ElasticSearchMaterializedViewStore>();
	}

	/// <summary>
	/// Configures the materialized view store to use Elasticsearch with a node URI.
	/// </summary>
	/// <param name="builder">The materialized views builder.</param>
	/// <param name="nodeUri">The Elasticsearch node URI.</param>
	/// <returns>The builder for fluent configuration.</returns>
	/// <example>
	/// <code>
	/// services.AddMaterializedViews(builder =>
	/// {
	///     builder.UseElasticSearch("http://localhost:9200");
	/// });
	/// </code>
	/// </example>
	public static IMaterializedViewsBuilder UseElasticSearch(
		this IMaterializedViewsBuilder builder,
		string nodeUri)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrWhiteSpace(nodeUri);

		return builder.UseElasticSearch(options =>
		{
			options.NodeUri = nodeUri;
		});
	}
}
