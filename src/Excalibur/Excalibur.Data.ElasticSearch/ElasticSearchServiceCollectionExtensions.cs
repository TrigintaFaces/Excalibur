// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Monitoring;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Resilience;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides extension methods for configuring Elasticsearch-related services in the application's dependency injection container.
/// </summary>
public static class ElasticSearchServiceCollectionExtensions
{
	/// <summary>
	/// Adds Elasticsearch data provider to the service collection using the fluent builder.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Configuration action for the Elasticsearch data builder.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="services"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcaliburElasticSearch(es =&gt;
	/// {
	///     es.NodeUri(new Uri("http://localhost:9200"))
	///       .IndexPrefix("myapp");
	/// });
	/// </code>
	/// </example>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design.")]
	public static IServiceCollection AddExcaliburElasticSearch(
		this IServiceCollection services,
		Action<IElasticSearchDataBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var esBuilder = new ElasticSearchDataBuilder();
		configure(esBuilder);

		RegisterClientFromBuilder(services, esBuilder);

		// Register core services
		services.TryAddSingleton<IIndexInitializer, IndexInitializer>();
		services.TryAddSingleton<IElasticsearchHealthClient, ElasticsearchHealthClient>();

		return services;
	}

	/// <summary>
	/// Registers Elasticsearch services using a preconfigured <see cref="ElasticsearchClient" />.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="client"> The preconfigured <see cref="ElasticsearchClient" />. </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="client" /> is null. </exception>
	public static IServiceCollection AddElasticsearchServices(
		this IServiceCollection services,
		ElasticsearchClient client,
		Action<IServiceCollection>? registry)
	{
		ArgumentNullException.ThrowIfNull(client);

		services.TryAddSingleton(client);
		services.TryAddSingleton<IIndexInitializer, IndexInitializer>();
		services.TryAddSingleton<IElasticsearchHealthClient, ElasticsearchHealthClient>();

		registry?.Invoke(services);

		return services;
	}

	/// <summary>
	/// Registers the Elasticsearch client and related services with the dependency injection container.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration"> The application's <see cref="IConfiguration" /> containing the Elasticsearch configuration settings. </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <param name="configureSettings">
	/// An optional delegate to further configure the <see cref="ElasticsearchClientSettings" /> before creating the client.
	/// </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with Elasticsearch services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	[RequiresUnreferencedCode("Configuration binding may require unreferenced types for reflection-based operations")]
	[RequiresDynamicCode("Configuration binding uses reflection to dynamically access and populate configuration types")]
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddElasticsearchServices(
		this IServiceCollection services,
		IConfiguration configuration,
		Action<IServiceCollection>? registry,
		Action<ElasticsearchClientSettings>? configureSettings = null)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		var section = configuration.GetSection("ElasticSearch");
		_ = services.AddOptions<ElasticsearchConfigurationOptions>()
			.Bind(section)
			.Validate(options => !ConnectionTargetWasNotBound(section, options), ConnectionTargetNotBoundMessage)
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticsearchConfigurationOptions>, ElasticsearchConfigurationOptionsValidator>());

		services.TryAddSingleton<IElasticsearchHealthClient, ElasticsearchHealthClient>();

		services.TryAddSingleton(sp =>
		{
			var elasticConfig = sp.GetRequiredService<IOptions<ElasticsearchConfigurationOptions>>().Value;

			if (elasticConfig.Connection.DisableCertificateValidation)
			{
				var logger = sp.GetService<ILogger<ElasticsearchConnectionOptions>>();
				logger?.LogWarning(
					"Elasticsearch SSL certificate validation is disabled (DisableCertificateValidation=true). " +
					"This is a security risk and should only be used in development environments.");
			}

			var settings = CreateElasticsearchClientSettings(elasticConfig);

			configureSettings?.Invoke(settings);

			return new ElasticsearchClient(settings);
		});

		services.TryAddSingleton<IIndexInitializer, IndexInitializer>();

		registry?.Invoke(services);

		return services;
	}

	/// <summary>
	/// Registers resilient Elasticsearch services with retry policies, circuit breaker, and dead letter handling.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration"> The application's <see cref="IConfiguration" /> containing the Elasticsearch configuration settings. </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <param name="configureSettings">
	/// An optional delegate to further configure the <see cref="ElasticsearchClientSettings" /> before creating the client.
	/// </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with resilient Elasticsearch services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	/// <remarks>
	/// Binds the <c>ElasticSearch</c> configuration section by reflection. On a trimmed or Native AOT host the
	/// binder does not populate the settings, and start-up fails saying so: use the overload that takes a built
	/// client and an options object there.
	/// </remarks>
	[RequiresUnreferencedCode("Binds configuration by reflection, which does not populate the settings on a trimmed host. Use the overload that takes a client and an options object.")]
	[RequiresDynamicCode("Binds configuration by reflection, which does not populate the settings on a Native AOT host. Use the overload that takes a client and an options object.")]
	public static IServiceCollection AddResilientElasticsearchServices(
		this IServiceCollection services,
		IConfiguration configuration,
		Action<IServiceCollection>? registry = null,
		Action<ElasticsearchClientSettings>? configureSettings = null)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		// Register base Elasticsearch services
		_ = services.AddElasticsearchServices(configuration, registry, configureSettings);

		services.AddResilienceComponents();

		// Register resilient client as primary client interface
		services.TryAddSingleton<IResilientElasticsearchClient, ResilientElasticsearchClient>();

		return services;
	}

	/// <summary>
	/// Registers comprehensive monitoring and diagnostics services for Elasticsearch operations.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration"> The application's <see cref="IConfiguration" /> containing the monitoring configuration settings. </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with monitoring services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	[RequiresUnreferencedCode("Configuration binding may require unreferenced types for reflection-based operations")]
	[RequiresDynamicCode("Configuration binding uses reflection to dynamically access and populate configuration types")]
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddElasticsearchMonitoring(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		// Configure monitoring settings
		_ = services.AddOptions<ElasticsearchMonitoringOptions>()
			.Bind(configuration.GetSection("ElasticSearch:Monitoring"))
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticsearchMonitoringOptions>, ElasticsearchMonitoringOptionsValidator>());

		return services.AddElasticsearchMonitoringServices();
	}

	/// <summary>
	/// Registers Elasticsearch services with resilience, metrics, tracing and request logging around a client
	/// that is already built, taking every setting from an options object. Nothing is bound from configuration,
	/// so this is the registration a trimmed or Native AOT host uses.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="client"> The Elasticsearch client the monitored resilient client sends through. </param>
	/// <param name="options">
	/// The settings: <see cref="ElasticsearchConfigurationOptions.Resilience"/> and
	/// <see cref="ElasticsearchConfigurationOptions.Monitoring"/> are used. The connection settings are not: the
	/// client is already built.
	/// </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	/// <remarks>
	/// Inject <c>IResilientElasticsearchClient</c> to send requests. The health monitor is registered as a hosted
	/// service, as it is by the configuration-bound registration.
	/// </remarks>
	/// <exception cref="ArgumentNullException">
	/// Thrown if <paramref name="client" /> or <paramref name="options" /> is null.
	/// </exception>
	/// <exception cref="OptionsValidationException"> Thrown when the monitoring settings are not valid. </exception>
	public static IServiceCollection AddMonitoredResilientElasticsearchServices(
		this IServiceCollection services,
		ElasticsearchClient client,
		ElasticsearchConfigurationOptions options,
		Action<IServiceCollection>? registry = null)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);

		// There is no start-up binding to validate later, so the settings are validated now.
		var validation = new ElasticsearchMonitoringOptionsValidator().Validate(name: null, options.Monitoring);
		if (validation.Failed)
		{
			throw new OptionsValidationException(
				Microsoft.Extensions.Options.Options.DefaultName,
				typeof(ElasticsearchMonitoringOptions),
				validation.Failures);
		}

		_ = services.AddElasticsearchServices(client, registry);
		_ = services.AddSingleton<IOptions<ElasticsearchConfigurationOptions>>(Microsoft.Extensions.Options.Options.Create(options));
		_ = services.AddSingleton<IOptions<ElasticsearchMonitoringOptions>>(Microsoft.Extensions.Options.Options.Create(options.Monitoring));
		_ = services.AddElasticsearchMonitoringServices();
		services.AddResilienceComponents();
		services.TryAddSingleton<IResilientElasticsearchClient, MonitoredResilientElasticsearchClient>();

		return services;
	}

	// The message for a configuration section that names a connection target the binder did not deliver.
	internal const string ConnectionTargetNotBoundMessage =
		"The 'ElasticSearch' configuration section names a connection target (Url, Urls or CloudId), and none reached the options. "
		+ "Configuration binding works by reflection and does not populate these settings on a trimmed or Native AOT host. "
		+ "Register with a client you build instead: AddExcaliburElasticSearch, AddResilientElasticsearchServices(client, options) "
		+ "or AddMonitoredResilientElasticsearchServices(client, options).";

	// True when the section names a connection target and the bound options carry none: the binder ran and
	// delivered nothing, which is what a host without the reflection it needs looks like.
	internal static bool ConnectionTargetWasNotBound(IConfiguration section, ElasticsearchConfigurationOptions options) =>
		(!string.IsNullOrWhiteSpace(section["Url"]) || !string.IsNullOrWhiteSpace(section["CloudId"]) || section.GetSection("Urls").GetChildren().Any())
		&& options.Url is null
		&& string.IsNullOrWhiteSpace(options.CloudId)
		&& options.Urls?.Any() != true;

	// The retry and circuit-breaker pipeline is built from the resilience settings of the registered options,
	// whether they were bound from configuration or handed over.
	private static void AddResilienceComponents(this IServiceCollection services)
	{
		services.TryAddSingleton<IOptions<ElasticsearchResilienceOptions>>(static sp =>
			Microsoft.Extensions.Options.Options.Create(sp.GetRequiredService<IOptions<ElasticsearchConfigurationOptions>>().Value.Resilience));
		services.TryAddSingleton<ElasticsearchResiliencePipeline>();
		services.TryAddSingleton<IElasticsearchCircuitBreaker, PollyElasticsearchCircuitBreaker>();
	}

	private static IServiceCollection AddElasticsearchMonitoringServices(this IServiceCollection services)
	{
		// Register monitoring services
		_ = services.AddMetrics();
		services.TryAddSingleton(static sp =>
		{
			var options = sp.GetRequiredService<IOptions<ElasticsearchMonitoringOptions>>();
			var settings = options.Value;
			return new ElasticsearchMetrics(
				sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(),
				settings.Tracing.ActivitySourceName,
				version: null,
				settings.Metrics.DurationHistogramBuckets);
		});

		services.TryAddSingleton(static sp =>
		{
			var options = sp.GetRequiredService<IOptions<ElasticsearchMonitoringOptions>>();
			var settings = options.Value;
			return new ElasticsearchActivitySource(settings.Tracing.ActivitySourceName);
		});

		services.TryAddSingleton<ElasticsearchRequestLogger>();
		services.TryAddSingleton<ElasticsearchPerformanceDiagnostics>();
		services.TryAddSingleton<ElasticsearchMonitoringService>();

		// Register health monitor as hosted service
		services.TryAddSingleton<ElasticsearchHealthMonitor>();
		_ = services.AddHostedService(static sp => sp.GetRequiredService<ElasticsearchHealthMonitor>());

		return services;
	}

	/// <summary>
	/// Registers monitored resilient Elasticsearch services with comprehensive observability features.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration"> The application's <see cref="IConfiguration" /> containing the Elasticsearch configuration settings. </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <param name="configureSettings">
	/// An optional delegate to further configure the <see cref="ElasticsearchClientSettings" /> before creating the client.
	/// </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with monitored resilient Elasticsearch services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	/// <remarks>
	/// Binds the <c>ElasticSearch</c> configuration section by reflection. On a trimmed or Native AOT host the
	/// binder does not populate the settings, and start-up fails saying so: use the overload that takes a built
	/// client and an options object there.
	/// </remarks>
	[RequiresUnreferencedCode("Binds configuration by reflection, which does not populate the settings on a trimmed host. Use the overload that takes a client and an options object.")]
	[RequiresDynamicCode("Binds configuration by reflection, which does not populate the settings on a Native AOT host. Use the overload that takes a client and an options object.")]
	public static IServiceCollection AddMonitoredResilientElasticsearchServices(
		this IServiceCollection services,
		IConfiguration configuration,
		Action<IServiceCollection>? registry = null,
		Action<ElasticsearchClientSettings>? configureSettings = null)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		// Register base Elasticsearch services
		_ = services.AddElasticsearchServices(configuration, registry, configureSettings);

		// Register monitoring services
		_ = services.AddElasticsearchMonitoring(configuration);

		services.AddResilienceComponents();

		// Register monitored resilient client as primary client interface
		services.TryAddSingleton<IResilientElasticsearchClient, MonitoredResilientElasticsearchClient>();

		return services;
	}

	/// <summary>
	/// Registers resilient Elasticsearch services using a preconfigured <see cref="ElasticsearchClient" />.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="client"> The preconfigured <see cref="ElasticsearchClient" />. </param>
	/// <param name="resilienceOptions"> The resilience configuration options. </param>
	/// <param name="registry"> A delegate to register additional services related to Elasticsearch. </param>
	/// <returns> The updated <see cref="IServiceCollection" />. </returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown if <paramref name="client" /> or <paramref name="resilienceOptions" /> is null.
	/// </exception>
	public static IServiceCollection AddResilientElasticsearchServices(
		this IServiceCollection services,
		ElasticsearchClient client,
		ElasticsearchConfigurationOptions resilienceOptions,
		Action<IServiceCollection>? registry = null)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(resilienceOptions);

		// Register base Elasticsearch services
		_ = services.AddElasticsearchServices(client, registry);

		// The options handed over are the options every service here runs with. Registered as the options
		// instance itself, so nothing has to bind or copy them.
		_ = services.AddSingleton<IOptions<ElasticsearchConfigurationOptions>>(Microsoft.Extensions.Options.Options.Create(resilienceOptions));

		services.AddResilienceComponents();

		// Register resilient client as primary client interface
		services.TryAddSingleton<IResilientElasticsearchClient, ResilientElasticsearchClient>();

		return services;
	}

	/// <summary>
	/// Registers an Elasticsearch repository in the dependency injection container.
	/// </summary>
	/// <typeparam name="TRepositoryInterface"> The interface type of the repository. </typeparam>
	/// <typeparam name="TRepository"> The concrete implementation type of the repository, which also implements <see cref="IInitializeElasticIndex" />. </typeparam>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which the repository will be added. </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with the repository registered. </returns>
	public static IServiceCollection AddRepository<TRepositoryInterface,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(this IServiceCollection services)
		where TRepositoryInterface : class
		where TRepository : class, TRepositoryInterface, IInitializeElasticIndex
	{
		services.TryAddScoped<TRepositoryInterface, TRepository>();

		// TryAddEnumerable, not TryAddSingleton: the initializer set is consumed as
		// IEnumerable<IInitializeElasticIndex>, and TryAdd matches on the service type alone -- so the
		// second and every later repository was discarded, and its index was never created.
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IInitializeElasticIndex, TRepository>());

		return services;
	}

	/// <summary>
	/// Registers an Elasticsearch repository and every framework interface it implements against one shared instance.
	/// </summary>
	/// <typeparam name="TDocument"> The document type the repository manages. </typeparam>
	/// <typeparam name="TRepository"> The concrete repository type, typically derived from <see cref="ElasticRepositoryBase{TDocument}" />. </typeparam>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which the repository will be added. </param>
	/// <param name="lifetime"> The lifetime of the repository and the interfaces that forward to it. Defaults to singleton. </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with the repository registered. </returns>
	/// <remarks>
	/// <para>
	/// Use this when consumers inject the framework interfaces directly -- the structured-write surface, the
	/// search surface, and index initialization -- rather than a repository interface of their own. The
	/// alternative, <see cref="AddRepository{TRepositoryInterface, TRepository}(IServiceCollection)" />, registers a
	/// single consumer-declared interface instead.
	/// </para>
	/// <para>
	/// A singleton repository is the usual choice and matches <see cref="ElasticRepositoryBase{TDocument}" />, whose
	/// own dependency is the singleton client: everything resolves one instance, so the instance whose index was
	/// initialized is the instance that serves requests.
	/// </para>
	/// <para>
	/// A scoped or transient repository gets its index initialized through a separate singleton instance, because the
	/// initializer set is enumerated once from the root. The consequence is worth stating: index initialization runs
	/// on an instance that never serves a request, so a repository must not carry startup state from
	/// <see cref="IInitializeElasticIndex.InitializeAsync" /> into its query methods. It also means a repository with
	/// a scoped dependency cannot be registered here at all -- the container rejects the singleton initializer at
	/// start-up, naming the scoped dependency, rather than failing later.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddElasticRepository<TDocument,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
		this IServiceCollection services,
		ServiceLifetime lifetime = ServiceLifetime.Singleton)
		where TDocument : class
		where TRepository : class, IElasticRepositoryBase<TDocument>, IElasticRepositoryBaseQuery<TDocument>, IInitializeElasticIndex
	{
		ArgumentNullException.ThrowIfNull(services);

		services.TryAdd(new ServiceDescriptor(typeof(TRepository), typeof(TRepository), lifetime));
		services.TryAdd(new ServiceDescriptor(typeof(IElasticRepositoryBase<TDocument>),
			static sp => sp.GetRequiredService<TRepository>(), lifetime));
		services.TryAdd(new ServiceDescriptor(typeof(IElasticRepositoryBaseQuery<TDocument>),
			static sp => sp.GetRequiredService<TRepository>(), lifetime));

		// The initializer set is enumerated once from the root, so it can only hold singletons. A singleton
		// repository forwards to the instance that serves requests; a scoped or transient one cannot, and gets
		// its own singleton instance for initialization alone.
		services.TryAddEnumerable(lifetime == ServiceLifetime.Singleton
			? ServiceDescriptor.Singleton<IInitializeElasticIndex, TRepository>(static sp => sp.GetRequiredService<TRepository>())
			: ServiceDescriptor.Singleton<IInitializeElasticIndex, TRepository>());

		return services;
	}

	/// <summary>
	/// Registers comprehensive index management services including templates, lifecycle, and operations.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration">
	/// The application's <see cref="IConfiguration" /> containing the index management configuration settings.
	/// </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with index management services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	[RequiresUnreferencedCode("Configuration binding may require unreferenced types for reflection-based operations")]
	[RequiresDynamicCode("Configuration binding uses reflection to dynamically access and populate configuration types")]
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddElasticsearchIndexManagement(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		// Configure index management settings
		_ = services.AddOptions<IndexManagementOptions>()
			.Bind(configuration.GetSection("ElasticSearch:IndexManagement"))
			.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<IndexManagementOptions>, IndexManagementOptionsValidator>());

		// Register index management services
		services.TryAddSingleton<IIndexTemplateManager, IndexTemplateManager>();
		services.TryAddSingleton<IIndexLifecycleManager, IndexLifecycleManager>();
		services.TryAddSingleton<IIndexOperationsManager, IndexOperationsManager>();
		services.TryAddSingleton<IIndexAliasManager, IndexAliasManager>();

		return services;
	}

	/// <summary>
	/// Registers projection management services for ElasticSearch read models.
	/// </summary>
	/// <param name="services"> The <see cref="IServiceCollection" /> to which services will be added. </param>
	/// <param name="configuration"> The application's <see cref="IConfiguration" /> containing the projection configuration settings. </param>
	/// <returns> The updated <see cref="IServiceCollection" /> with projection services registered. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="configuration" /> is <c> null </c>. </exception>
	[RequiresUnreferencedCode("Configuration binding may require unreferenced types for reflection-based operations")]
	[RequiresDynamicCode("Configuration binding uses reflection to dynamically access and populate configuration types")]
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static IServiceCollection AddElasticSearchProjectionManagement(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		// Configure projection settings
		_ = services.AddOptions<ElasticSearchProjectionManagementOptions>()
			.Bind(configuration.GetSection("ElasticSearch:Projections"))
			.Bind(configuration.GetSection("ElasticSearch:ProjectionManagement"))
			.ValidateOnStart();

		// Register cross-property validator
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticSearchProjectionManagementOptions>, ElasticSearchProjectionManagementOptionsValidator>());

		// Register projection error handler
		services.TryAddSingleton<IProjectionErrorHandler>(sp => new ProjectionErrorHandler(
			sp.GetRequiredService<ElasticsearchClient>(),
			Microsoft.Extensions.Options.Options.Create(new ElasticsearchConfigurationOptions
			{
				Projections = sp.GetRequiredService<IOptions<ElasticSearchProjectionManagementOptions>>().Value,
			}),
			sp.GetRequiredService<ILogger<ProjectionErrorHandler>>(),
			sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));

		// The rebuild manager and the schema evolution handler below both move aliases, so the alias
		// manager is registered here and not left to a separate index-management call. Without it this
		// method registers two services that cannot be constructed.
		services.TryAddSingleton<IIndexAliasManager, IndexAliasManager>();

		// Register projection rebuild manager. Built by hand rather than by the container so the event
		// re-fold service stays OPTIONAL: it is registered separately, and a host that only moves indexes
		// never registers it. Container-selected construction would make every such host fail to resolve
		// the manager at all.
		services.TryAddSingleton<IProjectionRebuildManager>(sp => new ProjectionRebuildManager(
			sp.GetRequiredService<ElasticsearchClient>(),
			sp.GetRequiredService<IIndexAliasManager>(),
			sp.GetRequiredService<IOptions<ElasticSearchProjectionManagementOptions>>(),
			sp.GetRequiredService<IOptionsMonitor<ElasticSearchProjectionStoreOptions>>(),
			sp.GetRequiredService<ILogger<ProjectionRebuildManager>>(),
			sp.GetService<Excalibur.EventSourcing.Projections.IProjectionRebuildService>()));

		// Register eventual consistency tracker
		services.TryAddSingleton<IEventualConsistencyTracker, EventualConsistencyTracker>();

		// Register schema evolution handler
		services.TryAddSingleton<ISchemaEvolutionHandler, SchemaEvolutionHandler>();
		return services;
	}

	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design.")]
	private static void RegisterClientFromBuilder(
		IServiceCollection services,
		ElasticSearchDataBuilder esBuilder)
	{
		if (esBuilder.BindConfigurationPath is not null)
		{
			services.AddOptions<ElasticsearchConfigurationOptions>()
				.BindConfiguration(esBuilder.BindConfigurationPath)
				.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ElasticsearchConfigurationOptions>, ElasticsearchConfigurationOptionsValidator>());

			services.TryAddSingleton(sp =>
			{
				var config = sp.GetRequiredService<IOptions<ElasticsearchConfigurationOptions>>().Value;
				var settings = CreateElasticsearchClientSettings(config);
				return new ElasticsearchClient(settings);
			});
		}
		else if (esBuilder.ClientInstance is not null)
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
			// An Elastic Cloud identifier is not an address: the client decodes the deployment's address from
			// it, and a cloud deployment is always reached with credentials. Refused here, when the services
			// are registered, rather than at the first request.
			var cloudId = esBuilder.CloudIdValue;
			var credentials = esBuilder.CloudCredentials
				?? throw new InvalidOperationException(
					"An Elastic Cloud deployment needs credentials, and none were given with the cloud identifier. "
					+ $"Use {nameof(IElasticSearchDataBuilder.CloudId)}(cloudId, credentials).");
			services.TryAddSingleton(_ => new ElasticsearchClient(new ElasticsearchClientSettings(cloudId, credentials)));
		}
		else if (esBuilder.NodeUrisValue is not null)
		{
			var uris = esBuilder.NodeUrisValue;
			services.TryAddSingleton(_ =>
			{
				var pool = new StaticNodePool(uris);
				return new ElasticsearchClient(new ElasticsearchClientSettings(pool));
			});
		}
		else if (esBuilder.NodeUriValue is not null)
		{
			var uri = esBuilder.NodeUriValue;
			services.TryAddSingleton(_ => new ElasticsearchClient(new ElasticsearchClientSettings(uri)));
		}
	}

	/// <summary>
	/// Creates and configures an <see cref="ElasticsearchClientSettings" /> instance based on the provided configuration.
	/// </summary>
	/// <param name="config"> The Elasticsearch configuration settings. </param>
	/// <returns> A configured <see cref="ElasticsearchClientSettings" /> instance. </returns>
	/// <exception cref="InvalidOperationException"> Thrown when no valid connection configuration is provided. </exception>
	private static ElasticsearchClientSettings CreateElasticsearchClientSettings(ElasticsearchConfigurationOptions config)
	{
		ElasticsearchClientSettings settings;

		// Configure connection based on available options
		if (!string.IsNullOrWhiteSpace(config.CloudId))
		{
			// An Elastic Cloud identifier is not an address: the client decodes the deployment's address from
			// it, and a cloud deployment is always reached with credentials.
			var credentials = CreateAuthorizationHeader(config.Connection)
				?? throw new InvalidOperationException(
					$"An Elastic Cloud deployment needs credentials: with {nameof(ElasticsearchConfigurationOptions.CloudId)} set, "
					+ $"also set {nameof(ElasticsearchConfigurationOptions.Connection)}.{nameof(ElasticsearchConnectionOptions.ApiKey)}, "
					+ $"{nameof(ElasticsearchConnectionOptions.Base64ApiKey)}, or {nameof(ElasticsearchConnectionOptions.Username)} and "
					+ $"{nameof(ElasticsearchConnectionOptions.Password)}.");
			settings = new ElasticsearchClientSettings(config.CloudId, credentials);
		}
		else if (config.Urls?.Any() == true)
		{
			// Use cluster configuration with multiple nodes
			NodePool nodePool = config.ConnectionPoolType switch
			{
				ConnectionPoolType.Sniffing => new SniffingNodePool(config.Urls),
				ConnectionPoolType.Static => new StaticNodePool(config.Urls),
				_ => new StaticNodePool(config.Urls),
			};

			settings = new ElasticsearchClientSettings(nodePool);

			// Configure sniffing options if using sniffing pool
			if (config is { ConnectionPoolType: ConnectionPoolType.Sniffing, EnableSniffing: true })
			{
				// Sniffing configuration would be set here if needed
				// Note: v9 API may have different sniffing configuration method
			}
		}
		else if (config.Url is not null)
		{
			// Use single-node configuration
			settings = new ElasticsearchClientSettings(config.Url);
		}
		else
		{
			throw new InvalidOperationException(
				"Elasticsearch configuration must specify either CloudId, Urls (for cluster), or Url (for single node).");
		}

		// Configure authentication
		settings = ConfigureAuthentication(settings, config.Connection);

		// Configure SSL/TLS
		settings = ConfigureSslSettings(settings, config.Connection);

		// Configure timeouts and connection limits
		settings = ConfigureConnectionSettings(settings, config);

		return settings;
	}

	/// <summary>
	/// Configures authentication settings for the Elasticsearch client.
	/// </summary>
	/// <param name="settings"> The Elasticsearch client settings to configure. </param>
	/// <param name="connection"> The connection options containing authentication settings. </param>
	private static ElasticsearchClientSettings ConfigureAuthentication(
			ElasticsearchClientSettings settings,
			ElasticsearchConnectionOptions connection)
	{
		return CreateAuthorizationHeader(connection) is { } credentials ? settings.Authentication(credentials) : settings;
	}

	// The configured credentials, in the order they take precedence, or null when none are configured.
	private static AuthorizationHeader? CreateAuthorizationHeader(ElasticsearchConnectionOptions connection)
	{
		if (!string.IsNullOrWhiteSpace(connection.Base64ApiKey))
		{
			return new Base64ApiKey(connection.Base64ApiKey);
		}

		if (!string.IsNullOrWhiteSpace(connection.ApiKey))
		{
			return new ApiKey(connection.ApiKey);
		}

		if (!string.IsNullOrWhiteSpace(connection.Username) && !string.IsNullOrWhiteSpace(connection.Password))
		{
			return new BasicAuthentication(connection.Username, connection.Password);
		}

		return null;
	}

	/// <summary>
	/// Configures SSL/TLS settings for the Elasticsearch client.
	/// </summary>
	/// <param name="settings"> The Elasticsearch client settings to configure. </param>
	/// <param name="connection"> The connection options containing SSL/TLS settings. </param>
	private static ElasticsearchClientSettings ConfigureSslSettings(
			ElasticsearchClientSettings settings,
			ElasticsearchConnectionOptions connection)
	{
		if (!string.IsNullOrWhiteSpace(connection.CertificateFingerprint))
		{
			settings = settings.CertificateFingerprint(connection.CertificateFingerprint);
		}

		if (connection.DisableCertificateValidation)
		{
			settings = settings.ServerCertificateValidationCallback((_, _, _, _) => true);
		}

		return settings;
	}

	/// <summary>
	/// Configures connection settings such as timeouts and connection limits.
	/// </summary>
	/// <param name="settings"> The Elasticsearch client settings to configure. </param>
	/// <param name="config"> The configuration containing connection options. </param>
	private static ElasticsearchClientSettings ConfigureConnectionSettings(
			ElasticsearchClientSettings settings,
			ElasticsearchConfigurationOptions config)
	{
		settings = settings
				.RequestTimeout(config.Connection.RequestTimeout)
				.PingTimeout(config.Connection.PingTimeout)
				.ConnectionLimit(config.Connection.MaximumConnectionsPerNode);

		if (config.ConnectionPoolType == ConnectionPoolType.Sniffing && config.EnableSniffing)
		{
			settings = settings
					.SniffOnStartup(true)
					.SniffOnConnectionFault(true)
					.SniffLifeSpan(config.Connection.SniffingInterval);
		}

		return settings;
	}
}
