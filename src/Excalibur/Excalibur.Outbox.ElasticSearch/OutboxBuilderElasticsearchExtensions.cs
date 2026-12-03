// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Elastic.Clients.Elasticsearch;

using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Elasticsearch provider on <see cref="IOutboxBuilder"/>.
/// </summary>
public static class OutboxBuilderElasticsearchExtensions
{
	/// <summary>
	/// Configures the outbox to use Elasticsearch storage via the fluent builder.
	/// </summary>
	/// <param name="builder">The outbox builder.</param>
	/// <param name="configure">Configuration action for the Elasticsearch outbox builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddOutbox(outbox =&gt;
	/// {
	///     outbox.UseElasticSearch(es =&gt;
	///     {
	///         es.NodeUri(new Uri("http://localhost:9200"))
	///           .IndexName("my-outbox");
	///     });
	/// }));
	/// </code>
	/// </example>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design.")]
	public static IOutboxBuilder UseElasticSearch(
		this IOutboxBuilder builder,
		Action<IElasticSearchOutboxBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var esBuilder = new ElasticSearchOutboxBuilder(new ElasticsearchOutboxOptions());
		configure(esBuilder);

		RegisterOptionsAndServices(builder, esBuilder);

		return builder;
	}

	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design.")]
	private static void RegisterOptionsAndServices(
		IOutboxBuilder builder,
		ElasticSearchOutboxBuilder esBuilder)
	{
		// Apply only what was set through the builder. Writing the builder's defaults here would overwrite
		// configuration the application registered before this call, with nothing to say it had happened.
		_ = builder.Services.Configure<ElasticsearchOutboxOptions>(opt =>
		{
			if (esBuilder.IndexNameValue is { } indexName)
			{
				opt.IndexName = indexName;
			}

			// The store serializes its own document, so header metadata goes to the store and not to a client:
			// it then applies to a client the application supplied as much as to one built here.
			if (esBuilder.SourceTypeInfoResolver is { } headerTypes)
			{
				opt.HeaderTypeInfoResolver = headerTypes;
			}
		});

		// Register BindConfiguration if set
		if (esBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<ElasticsearchOutboxOptions>()
				.BindConfiguration(esBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		// Register ValidateOnStart
		builder.Services.AddOptions<ElasticsearchOutboxOptions>().ValidateOnStart();

		// Register validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticsearchOutboxOptions>, ElasticsearchOutboxOptionsValidator>());

		// Register ElasticsearchClient based on connection path
		RegisterClientFromBuilder(builder.Services, esBuilder);

		// Creates or checks the index when the host starts; the store makes the same check before first use.
		_ = builder.Services.AddHostedService<OutboxIndexInitializer>();

		// Register store services
		// AddTenantAwareStore emits ITenantPartitionedCapability<IOutboxStore> as part of THIS registration,
		// so the attestation cannot exist without the store it describes. It is the partitioned seam rather
		// than the scoped one because this store reads no ambient tenant on any path: it records the tenant
		// on each document and returns it on drain, so the owning tenant is re-established from the document.
		// That seam takes no ITenantContext, so there is no dependency here to be handed over and silently
		// discarded. Without it, row-discriminator multi-tenancy refuses every host that selects this provider.
		_ = builder.Services.AddTenantAwareStore<IOutboxStore, ElasticsearchOutboxStore>();
		builder.Services.AddKeyedSingleton<IOutboxStore>("elasticsearch", (sp, _) => sp.GetRequiredService<ElasticsearchOutboxStore>());
		builder.Services.TryAddKeyedSingleton<IOutboxStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IOutboxStore>("elasticsearch"));
		builder.Services.AddKeyedSingleton<IOutboxStoreAdmin>("elasticsearch", (sp, _) => sp.GetRequiredService<ElasticsearchOutboxStore>());
		builder.Services.TryAddKeyedSingleton<IOutboxStoreAdmin>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IOutboxStoreAdmin>("elasticsearch"));
	}

	private static void RegisterClientFromBuilder(
		IServiceCollection services,
		ElasticSearchOutboxBuilder esBuilder)
	{
		if (esBuilder.ClientInstance is not null)
		{
			var client = esBuilder.ClientInstance;
			services.TryAddSingleton(client);
		}
		else if (esBuilder.ClientFactoryFunc is not null)
		{
			var factory = esBuilder.ClientFactoryFunc;
			services.TryAddSingleton(factory);
		}
		else if (esBuilder.CloudIdValue is not null)
		{
			var cloudId = esBuilder.CloudIdValue;
			services.TryAddSingleton(_ => new ElasticsearchClient(new ElasticsearchClientSettings(
				new Elastic.Transport.CloudNodePool(cloudId, credentials: null!))));
		}
		else if (esBuilder.NodeUrisValue is not null)
		{
			var uris = esBuilder.NodeUrisValue;
			services.TryAddSingleton(_ => new ElasticsearchClient(new ElasticsearchClientSettings(
				new Elastic.Transport.StaticNodePool(uris))));
		}
		else if (esBuilder.NodeUriValue is not null)
		{
			var uri = esBuilder.NodeUriValue;
			services.TryAddSingleton(_ => new ElasticsearchClient(new ElasticsearchClientSettings(
				new Elastic.Transport.SingleNodePool(uri))));
		}
		// If no connection configured, the store will use whatever ElasticsearchClient
		// is already registered in DI (e.g., from the Data package).
	}
}
