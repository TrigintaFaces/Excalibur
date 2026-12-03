// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Outbox.ElasticSearch;

namespace Excalibur.Data.Tests.ElasticSearch.EntryPoints;

/// <summary>
/// The fluent Elasticsearch builders apply what was set through them and nothing else, resolved through a real
/// service provider: configuration the application registered before calling <c>UseElasticSearch</c> is still in
/// force afterwards, and a value set through the builder still wins.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Database", "ElasticSearch")]
public sealed class ElasticsearchStoreBuilderConfigurationShould
{
	private static readonly Uri Node = new("http://localhost:9200");

	[Fact]
	public void KeepOutboxConfigurationRegisteredBeforeTheBuilder()
	{
		var services = new ServiceCollection();
		_ = services.Configure<ElasticsearchOutboxOptions>(options =>
		{
			options.IndexName = "application-outbox";
			options.RefreshPolicy = ElasticsearchRefreshPolicy.Immediate;
			options.ProcessorId = "worker-7";
			options.LeaseTimeoutSeconds = 11;
		});
		_ = services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox => outbox.UseElasticSearch(es => es.NodeUri(Node))));

		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<ElasticsearchOutboxOptions>>().Value;

		options.RefreshPolicy.ShouldBe(ElasticsearchRefreshPolicy.Immediate);
		options.ProcessorId.ShouldBe("worker-7");
		options.IndexName.ShouldBe("application-outbox");
		options.LeaseTimeoutSeconds.ShouldBe(11);
	}

	[Fact]
	public void ApplyWhatTheOutboxBuilderWasGiven()
	{
		var services = new ServiceCollection();
		_ = services.Configure<ElasticsearchOutboxOptions>(options => options.IndexName = "application-outbox");
		_ = services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox => outbox.UseElasticSearch(es => es.NodeUri(Node).IndexName("builder-outbox"))));

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IOptions<ElasticsearchOutboxOptions>>().Value.IndexName.ShouldBe("builder-outbox");
	}

	[Fact]
	public void KeepInboxConfigurationRegisteredBeforeTheBuilder()
	{
		var services = new ServiceCollection();
		_ = services.Configure<ElasticsearchInboxOptions>(options =>
		{
			options.IndexName = "application-inbox";
			options.RefreshPolicy = ElasticsearchRefreshPolicy.Immediate;
			options.MaxConcurrencyRetries = 2;
		});
		_ = services.AddExcaliburInbox(inbox => inbox.UseElasticSearch(es => es.NodeUri(Node)));

		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<ElasticsearchInboxOptions>>().Value;

		options.RefreshPolicy.ShouldBe(ElasticsearchRefreshPolicy.Immediate);
		options.IndexName.ShouldBe("application-inbox");
		options.MaxConcurrencyRetries.ShouldBe(2);
	}

	[Fact]
	public void ApplyWhatTheInboxBuilderWasGiven()
	{
		var services = new ServiceCollection();
		_ = services.Configure<ElasticsearchInboxOptions>(options => options.IndexName = "application-inbox");
		_ = services.AddExcaliburInbox(inbox => inbox.UseElasticSearch(es => es.NodeUri(Node).IndexName("builder-inbox")));

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IOptions<ElasticsearchInboxOptions>>().Value.IndexName.ShouldBe("builder-inbox");
	}
}
