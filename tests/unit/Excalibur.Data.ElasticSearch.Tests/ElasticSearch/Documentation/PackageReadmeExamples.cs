// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// The C# examples of the package README, compiled against the package source. Each block between an
// "// <example>" line and an "// </example>" line is, character for character, one C# block of
// src/Excalibur/Excalibur.Data.ElasticSearch/README.md; PackageReadmeShould holds the two together. Change an
// example here and in the README at once. Nothing in this file runs.
#pragma warning disable CA1812, CA1822, CA1852, IDE0051, IDE0052, IDE0060, CS0169, CS0649, CS8618, IL2026, IL3050

using System.Text.Json.Serialization;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Monitoring;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Data.Tests.ElasticSearch.Documentation.Readme
{
	internal static class Registration
	{
		internal static void Client(IServiceCollection services)
		{
			// <example>
			services.AddExcaliburElasticSearch(es => es.NodeUri(new Uri("https://localhost:9200")));
			// </example>
		}

		internal static void Nodes(IServiceCollection services)
		{
			// <example>
			services.AddExcaliburElasticSearch(es => es.NodeUris(
			[
			    new Uri("https://node1:9200"),
			    new Uri("https://node2:9200"),
			    new Uri("https://node3:9200"),
			]));
			// </example>
		}

		internal static void FromConfiguration(IServiceCollection services, IConfiguration configuration)
		{
			// <example>
			// Binds the "ElasticSearch" section, validates it at start-up and registers the client.
			services.AddElasticsearchServices(configuration, registry: null);
			// </example>
		}

		internal static void OwnClient(IServiceCollection services)
		{
			// <example>
			var settings = new ElasticsearchClientSettings(new Uri("https://localhost:9200"))
			    .Authentication(new ApiKey("your-api-key"))
			    .RequestTimeout(TimeSpan.FromSeconds(30));

			services.AddExcaliburElasticSearch(es => es.Client(new ElasticsearchClient(settings)));
			// </example>
		}

		internal static void Resilient(IServiceCollection services, IConfiguration configuration)
		{
			// <example>
			// The client plus retry, circuit breaker and timeouts, read from "ElasticSearch:Resilience".
			services.AddResilientElasticsearchServices(configuration);

			// The same, with metrics, tracing and request logging, read from "ElasticSearch:Monitoring".
			services.AddMonitoredResilientElasticsearchServices(configuration);
			// </example>
		}

		internal static void MonitoredWithoutBinding(IServiceCollection services)
		{
			// <example>
			// No configuration binding: the form for a trimmed or Native AOT host.
			var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("https://localhost:9200")));

			services.AddMonitoredResilientElasticsearchServices(client, new ElasticsearchConfigurationOptions
			{
			    Resilience = new ElasticsearchResilienceOptions
			    {
			        Retry = new ElasticSearchRetryPolicyOptions { MaxAttempts = 3 },
			    },
			    Monitoring = new ElasticsearchMonitoringOptions
			    {
			        Tracing = new TracingOptions { Enabled = true },
			    },
			});
			// </example>
		}

		internal static void Cloud(IServiceCollection services)
		{
			// <example>
			services.AddExcaliburElasticSearch(es => es.CloudId(
			    "my-deployment:dXMtY2VudHJhbDE...",
			    new ApiKey("your-api-key")));
			// </example>
		}

		internal static void Telemetry(IServiceCollection services)
		{
			// <example>
			services.AddOpenTelemetry()
			    .WithMetrics(metrics => metrics.AddMeter("Excalibur.Data.ElasticSearch"))
			    .WithTracing(tracing => tracing.AddSource("Excalibur.Data.ElasticSearch"));
			// </example>
		}

		internal static void Health(IServiceCollection services)
		{
			// <example>
			services.AddHealthChecks()
			    .AddElasticHealthCheck("elasticsearch", timeout: TimeSpan.FromSeconds(10));
			// </example>
		}

		internal static void SecurityMonitoring(IServiceCollection services, IConfiguration configuration)
		{
			// <example>
			// Binds "Elasticsearch:Security:Monitoring" and starts the alert-processing loop with the host.
			services.AddSecurityMonitoring(configuration);
			// </example>
		}

		internal static void Projections(IServiceCollection services)
		{
			// <example>
			services.AddElasticSearchProjectionStore<OrderProjection>(
			    "https://localhost:9200",
			    options => options.Index.IndexPrefix = "orders");
			// </example>
		}

		internal static void DeadLetters(IServiceCollection services)
		{
			// <example>
			services.Configure<ElasticsearchDeadLetterOptions>(options =>
			{
			    options.DeadLetterIndexPrefix = "dead-letters";
			    options.MaxRetryCount = 3;
			    options.RetentionPeriod = TimeSpan.FromDays(30);

			    // Needed on a trimmed or Native AOT host only: source-generated metadata for the document types
			    // you dead-letter. A type it does not cover is refused there with a NotSupportedException.
			    options.PayloadTypeInfoResolver = MyAppJsonContext.Default;
			});

			// The handler is not registered for you: register it, then inject it.
			services.AddSingleton<ElasticsearchDeadLetterHandler>();
			// </example>
		}

		internal static void Repositories(IServiceCollection services)
		{
			// <example>
			services.AddScoped<OrderRepository>();
			// </example>
		}
	}

	// <example>
	public class OrderProjection
	{
	    public string OrderId { get; set; } = string.Empty;
	    public string CustomerId { get; set; } = string.Empty;
	    public decimal Total { get; set; }
	    public DateTime LastModified { get; set; }
	}
	// </example>

	// <example>
	public class Order
	{
	    public string Id { get; set; } = string.Empty;
	    public string CustomerId { get; set; } = string.Empty;
	}

	public class OrderRepository : ElasticRepositoryBase<Order>
	{
	    public OrderRepository(ElasticsearchClient client)
	        : base(client, "orders")
	    {
	    }

	    public async Task<IReadOnlyCollection<Order>> FindByCustomerAsync(string customerId, CancellationToken ct)
	    {
	        var response = await SearchAsync(
	            new SearchRequestDescriptor<Order>().Query(q => q.Term(t => t.Field("customerId").Value(customerId))),
	            ct);
	        return response.Documents;
	    }
	}
	// </example>

	// <example>
	public class OrderService
	{
	    private readonly OrderRepository _orders;

	    public OrderService(OrderRepository orders) => _orders = orders;

	    public Task<Order?> GetAsync(string id, CancellationToken ct) => _orders.GetByIdAsync(id, ct);
	}
	// </example>

	// <example>
	public class IndexSetup
	{
	    private readonly IIndexLifecycleManager _lifecycleManager;

	    public IndexSetup(IIndexLifecycleManager lifecycleManager) => _lifecycleManager = lifecycleManager;

	    public async Task ConfigureIndexAsync(CancellationToken ct)
	    {
	        var policy = new IndexLifecyclePolicy
	        {
	            Hot = new HotPhaseConfiguration
	            {
	                Rollover = new RolloverConditions
	                {
	                    MaxAge = TimeSpan.FromDays(7),
	                    MaxSize = "50gb",
	                },
	            },
	            Warm = new WarmPhaseConfiguration { MinAge = TimeSpan.FromDays(30) },
	            Delete = new DeletePhaseConfiguration { MinAge = TimeSpan.FromDays(90) },
	        };

	        await _lifecycleManager.CreateLifecyclePolicyAsync("my-policy", policy, ct);
	    }
	}
	// </example>

	[JsonSerializable(typeof(Order))]
	internal sealed partial class MyAppJsonContext : JsonSerializerContext;

	internal sealed class Usage
	{
		private readonly IIndexTemplateManager _templateManager;
		private readonly IProjectionRebuildManager _rebuildManager;
		private readonly IEventualConsistencyTracker _tracker;
		private readonly ISchemaEvolutionHandler _schemaHandler;
		private readonly ElasticsearchDeadLetterHandler _deadLetters;
		private readonly IElasticsearchSecurityMonitor _monitor;
		private readonly ILogger _logger;

		internal async Task TemplatesAsync(CancellationToken ct)
		{
			// <example>
			// Inject IIndexTemplateManager
			var template = new IndexTemplateConfiguration
			{
			    IndexPatterns = ["logs-*"],
			    Priority = 100,
			};

			await _templateManager.CreateOrUpdateTemplateAsync("my-template", template, ct);
			// </example>
		}

		internal async Task RebuildAsync(CancellationToken ct)
		{
			// <example>
			// Inject IProjectionRebuildManager, then state the CHANGE you are making. The mechanism follows
			// from it, so you cannot pick one that cannot serve your change.

			// A LIKE-FOR-LIKE MOVE -- same document shape, new index. Copies the documents, which is much
			// cheaper than a replay. The target name becomes an alias on a new, dated index; the alias is
			// created if it does not exist yet and moved if it does, so readers query the alias.
			var move = ProjectionRebuildRequest.ForIndexMove(
			    typeof(OrderProjection),
			    sourceIndexName: "orders-v1",
			    targetIndexName: "orders");

			// A SHAPE CHANGE -- a new or renamed field. Re-folds from the event stream, which is the only
			// mechanism that can populate a field no stored document carries. A copy would complete and leave
			// the new field absent from every document.
			var shapeChange = ProjectionRebuildRequest.ForEventRefold<OrderProjection>();

			var result = await _rebuildManager.StartRebuildAsync(shapeChange, ct);

			// A re-fold replays the whole stream and can run for a long time. The state stays in progress for
			// its whole duration and reaches completed only once the replay has finished.
			var status = await _rebuildManager.GetRebuildStatusAsync(result.OperationId, ct);
			// </example>
			_ = move;
			_ = status;
		}

		internal async Task TrackingAsync(CancellationToken ct)
		{
			// <example>
			// Inject IEventualConsistencyTracker
			var eventId = Guid.NewGuid().ToString();
			await _tracker.TrackWriteModelEventAsync(eventId, "order-1", "OrderCreated", DateTime.UtcNow, ct);
			await _tracker.TrackReadModelProjectionAsync(eventId, nameof(OrderProjection), DateTime.UtcNow, ct);

			// Check lag
			var lag = await _tracker.GetConsistencyLagAsync(nameof(OrderProjection), ct);
			if (!lag.IsWithinSLA)
			{
			    _logger.LogWarning("Projection lagging by {Events} events", lag.PendingEvents);
			}
			// </example>
		}

		internal async Task SchemaAsync(CancellationToken ct)
		{
			// <example>
			// Inject ISchemaEvolutionHandler
			var comparison = await _schemaHandler.CompareSchemaAsync("orders-v1", "orders-v2", ct);

			if (!comparison.IsBackwardsCompatible)
			{
			    var migrationRequest = new SchemaMigrationRequest
			    {
			        ProjectionType = nameof(OrderProjection),
			        SourceIndex = "orders-v1",
			        TargetIndex = "orders-v2",
			        Strategy = MigrationStrategy.AliasSwitch,
			        NewSchema = new Elastic.Clients.Elasticsearch.Mapping.Properties
			        {
			            { "orderId", new Elastic.Clients.Elasticsearch.Mapping.KeywordProperty() },
			            { "status", new Elastic.Clients.Elasticsearch.Mapping.KeywordProperty() },
			            { "total", new Elastic.Clients.Elasticsearch.Mapping.DoubleNumberProperty() },
			        },
			    };

			    var plan = await _schemaHandler.PlanMigrationAsync(migrationRequest, ct);
			    await _schemaHandler.ExecuteMigrationAsync(plan, ct);
			}
			// </example>
		}

		internal async Task DeadLetterAsync(Order order, Exception exception, CancellationToken ct)
		{
			// <example>
			await _deadLetters.HandleDeadLetterAsync(order, exception, ct);
			// </example>
		}

		internal async Task SecurityAsync(AuthenticationEvent signIn, CancellationToken ct)
		{
			// <example>
			// Inject IElasticsearchSecurityMonitor. Hand it every sign-in: a failed one is stored, and the one
			// that reaches FailedLoginThreshold for its user within 30 days is detected and stored as a threat.
			var analysis = await _monitor.AnalyzeAuthenticationEventAsync(signIn, ct);
			if (analysis.HasError)
			{
			    _logger.LogError("Sign-in analysis failed: {Error}", analysis.ErrorMessage);
			}

			// Turn the threats detected in a window into stored, pending alerts. Throws if the threats cannot
			// be read or an alert cannot be stored.
			var alerts = await _monitor.GenerateSecurityAlertsAsync(
			    new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow },
			    ct);

			// The hosted loop calls this every MonitoringInterval; each pending alert is processed once.
			var processed = await _monitor.ProcessSecurityAlertsAsync(ct);
			// </example>
			_ = alerts;
			_ = processed;
		}
	}
}
