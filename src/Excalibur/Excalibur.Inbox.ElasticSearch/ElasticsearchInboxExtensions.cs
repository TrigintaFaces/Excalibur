// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Inbox.ElasticSearch;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Elasticsearch inbox store.
/// </summary>
public static class ElasticsearchInboxExtensions
{
	/// <summary>
	/// Adds Elasticsearch inbox store to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Action to configure the options.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddElasticsearchInboxStore(
		this IServiceCollection services,
		Action<ElasticsearchInboxOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<ElasticsearchInboxOptions>()
			.Configure(configure)
			.ValidateOnStart();
		_ = services.AddDefaultTenantContext();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticsearchInboxOptions>, ElasticsearchInboxOptionsValidator>());
		services.TryAddSingleton<ElasticsearchInboxStore>();
		services.AddKeyedSingleton<IInboxStore>("elasticsearch", (sp, _) => sp.GetRequiredService<ElasticsearchInboxStore>());
		services.TryAddKeyedSingleton<IInboxStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IInboxStore>("elasticsearch"));

		// The unkeyed contract, forwarding to keyed "default" so the two views cannot disagree. The retry drain and
		// the inbox service take IInboxStore unkeyed; without this a host that calls only this extension has a store
		// nothing can be given. TryAdd, so a registration the application made first still wins.
		services.TryAddSingleton<IInboxStore>(static sp => sp.GetRequiredKeyedService<IInboxStore>("default"));

		// Creates or checks the index when the host starts; the store makes the same check before first use.
		_ = services.AddHostedService<InboxIndexInitializer>();

		return services;
	}

	/// <summary>
	/// Configures the dispatch builder to use Elasticsearch inbox store.
	/// </summary>
	/// <param name="builder">The dispatch builder.</param>
	/// <param name="configure">Action to configure the options.</param>
	/// <returns>The dispatch builder for fluent configuration.</returns>
	public static IDispatchBuilder UseElasticsearchInboxStore(
		this IDispatchBuilder builder,
		Action<ElasticsearchInboxOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.AddElasticsearchInboxStore(configure);

		return builder;
	}
}
