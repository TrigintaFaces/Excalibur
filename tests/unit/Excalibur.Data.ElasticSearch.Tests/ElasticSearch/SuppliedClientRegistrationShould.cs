// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.Monitoring;
using Excalibur.Data.ElasticSearch.Resilience;

namespace Excalibur.Data.Tests.ElasticSearch;

/// <summary>
/// The resilience settings a host hands over, as an options object or as configuration, are the settings the
/// retry and circuit-breaker pipeline is built from, whichever registration the host used.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SuppliedClientRegistrationShould
{
	private static readonly ElasticsearchClient Client = new(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1")));

	[Fact]
	public void RunTheResilientClient_WithTheOptionsItWasHanded()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddResilientElasticsearchServices(Client, new ElasticsearchConfigurationOptions
		{
			Resilience = new ElasticsearchResilienceOptions { Retry = new ElasticSearchRetryPolicyOptions { MaxAttempts = 7 } },
		});
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IOptions<ElasticsearchConfigurationOptions>>().Value.Resilience.Retry.MaxAttempts.ShouldBe(7);
		PipelineSettings(provider).Retry.MaxAttempts.ShouldBe(7);
		provider.GetRequiredService<IResilientElasticsearchClient>().ShouldNotBeNull();
	}

	[Fact]
	public void BuildThePipeline_FromTheConfiguredResilienceSection()
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["ElasticSearch:Url"] = "http://127.0.0.1:1",
				["ElasticSearch:Resilience:Retry:MaxAttempts"] = "7",
				["ElasticSearch:Resilience:CircuitBreaker:MinimumThroughput"] = "42",
			})
			.Build();

		foreach (var register in new Action<IServiceCollection>[]
		{
			services => services.AddResilientElasticsearchServices(configuration),
			services => services.AddMonitoredResilientElasticsearchServices(configuration),
		})
		{
			var services = new ServiceCollection();
			_ = services.AddLogging();
			register(services);
			using var provider = services.BuildServiceProvider();

			PipelineSettings(provider).Retry.MaxAttempts.ShouldBe(7);
			PipelineSettings(provider).CircuitBreaker.MinimumThroughput.ShouldBe(42);
			provider.GetRequiredService<IResilientElasticsearchClient>().ShouldNotBeNull();
		}
	}

	[Fact]
	public void BuildThePipelineFromTheDefaults_WhenNothingIsConfigured()
	{
		// Liveness for the two arms above: an unset section still yields a working pipeline, on the defaults.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddResilientElasticsearchServices(
			new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ElasticSearch:Url"] = "http://127.0.0.1:1" }).Build());
		using var provider = services.BuildServiceProvider();

		PipelineSettings(provider).Retry.MaxAttempts.ShouldBe(3);
		provider.GetRequiredService<IResilientElasticsearchClient>().ShouldNotBeNull();
	}

	[Fact]
	public void RegisterTheMonitoredClient_FromAClientAndOptions_WithoutAnyConfiguration()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMonitoredResilientElasticsearchServices(Client, new ElasticsearchConfigurationOptions
		{
			Resilience = new ElasticsearchResilienceOptions { Retry = new ElasticSearchRetryPolicyOptions { MaxAttempts = 7 } },
			Monitoring = new ElasticsearchMonitoringOptions { Tracing = new TracingOptions { ActivitySourceName = "supplied-source" } },
		});
		using var provider = services.BuildServiceProvider();

		// Liveness: the monitored client is what a consumer gets, built on the client and settings handed over.
		provider.GetRequiredService<IResilientElasticsearchClient>().ShouldBeOfType<MonitoredResilientElasticsearchClient>();
		provider.GetRequiredService<ElasticsearchClient>().ShouldBeSameAs(Client);
		PipelineSettings(provider).Retry.MaxAttempts.ShouldBe(7);
		provider.GetRequiredService<IOptions<ElasticsearchMonitoringOptions>>().Value.Tracing.ActivitySourceName.ShouldBe("supplied-source");
		provider.GetRequiredService<ElasticsearchActivitySource>().Source.Name.ShouldBe("supplied-source");
	}

	[Fact]
	public void RefuseMonitoringSettingsThatAreNotValid_WhenTheServicesAreRegistered()
	{
		var failure = Should.Throw<OptionsValidationException>(() => new ServiceCollection().AddMonitoredResilientElasticsearchServices(
			Client,
			new ElasticsearchConfigurationOptions { Monitoring = new ElasticsearchMonitoringOptions { Level = (MonitoringLevel)99 } }));

		failure.Message.ShouldContain(nameof(ElasticsearchMonitoringOptions.Level));
	}

	[Fact]
	public void SayThatBindingDeliveredNoConnectionTarget_OnlyWhenTheSectionNamedOne()
	{
		var named = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Url"] = "http://localhost:9200" }).Build();
		var empty = new ConfigurationBuilder().Build();

		// Safety: a section that names a target the options do not carry is what a host without binding looks like.
		ElasticSearchServiceCollectionExtensions.ConnectionTargetWasNotBound(named, new ElasticsearchConfigurationOptions()).ShouldBeTrue();
		ElasticSearchServiceCollectionExtensions.ConnectionTargetNotBoundMessage.ShouldContain("AddMonitoredResilientElasticsearchServices(client, options)");

		// Liveness: a bound target, and a section that names none, are not reported this way.
		ElasticSearchServiceCollectionExtensions.ConnectionTargetWasNotBound(named, new ElasticsearchConfigurationOptions { Url = new Uri("http://localhost:9200") }).ShouldBeFalse();
		ElasticSearchServiceCollectionExtensions.ConnectionTargetWasNotBound(empty, new ElasticsearchConfigurationOptions()).ShouldBeFalse();
	}

	// The one options object the retry and circuit-breaker pipeline is constructed from.
	private static ElasticsearchResilienceOptions PipelineSettings(ServiceProvider provider) =>
		provider.GetRequiredService<IOptions<ElasticsearchResilienceOptions>>().Value;
}
