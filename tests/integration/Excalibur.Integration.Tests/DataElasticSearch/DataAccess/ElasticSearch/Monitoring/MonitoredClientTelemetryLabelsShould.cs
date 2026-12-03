// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Bulk;

using Excalibur.Data.ElasticSearch.Resilience;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

namespace Excalibur.Integration.Tests.DataElasticSearch.DataAccess.ElasticSearch.Monitoring;

/// <summary>
/// The labels a monitored operation carries, against a real Elasticsearch: the trace of each operation names the
/// index and the document the request addresses, read from the request itself, and an operation whose request
/// names neither carries neither label rather than a guessed one.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
[Collection(nameof(ElasticsearchHostTests))]
public sealed class MonitoredClientTelemetryLabelsShould : IDisposable
{
	private const string IndexTag = "elasticsearch.index.name";
	private const string DocumentTag = "elasticsearch.document.id";

	private readonly string _index = "labels-" + Guid.NewGuid().ToString("N");
	private readonly ConcurrentQueue<Activity> _activities = new();
	private readonly ActivityListener _listener;
	private readonly ServiceProvider _provider;
	private readonly IResilientElasticsearchClient _client;

	public MonitoredClientTelemetryLabelsShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		fixture.DockerAvailable.ShouldBeTrue("these arms need a real Elasticsearch and are never skipped: " + fixture.InitializationError);

		_listener = new ActivityListener
		{
			ShouldListenTo = static source => source.Name == "Excalibur.Data.ElasticSearch",
			Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
			ActivityStopped = _activities.Enqueue,
		};
		ActivitySource.AddActivityListener(_listener);

		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["ElasticSearch:Url"] = fixture.ConnectionString,
				["ElasticSearch:Resilience:Enabled"] = "true",
				["ElasticSearch:Resilience:Retry:MaxAttempts"] = "1",
				["ElasticSearch:Monitoring:Enabled"] = "true",
				["ElasticSearch:Monitoring:Tracing:Enabled"] = "true",
			})
			.Build();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMonitoredResilientElasticsearchServices(configuration);
		_provider = services.BuildServiceProvider();
		_client = _provider.GetRequiredService<IResilientElasticsearchClient>();
	}

	public void Dispose()
	{
		_listener.Dispose();
		_provider.Dispose();
	}

	[Fact]
	public async Task LabelEachOperation_WithTheIndexAndDocumentItsRequestNames()
	{
		var document = new Labelled { Name = "one" };

		(await _client.IndexAsync(new IndexRequest<Labelled>(document) { Index = _index, Id = "doc-1", Refresh = Refresh.True }, CancellationToken.None)).IsValidResponse.ShouldBeTrue();
		(await _client.GetAsync<Labelled>(new GetRequest(_index, "doc-1"), CancellationToken.None)).Found.ShouldBeTrue();
		(await _client.UpdateAsync(new UpdateRequest<Labelled, object>(_index, "doc-1") { Doc = new { name = "two" } }, CancellationToken.None)).IsValidResponse.ShouldBeTrue();
		(await _client.SearchAsync<Labelled>(new SearchRequest(_index), CancellationToken.None)).IsValidResponse.ShouldBeTrue();
		(await _client.BulkAsync(
			new BulkRequest(_index) { Operations = [new BulkIndexOperation<Labelled>(new Labelled { Name = "three" })] },
			CancellationToken.None)).IsValidResponse.ShouldBeTrue();
		(await _client.DeleteAsync(new DeleteRequest(_index, "doc-1"), CancellationToken.None)).IsValidResponse.ShouldBeTrue();

		// Liveness: every operation names its index, and the single-document ones name their document.
		Labels("index").ShouldBe((_index, "doc-1"));
		Labels("get").ShouldBe((_index, "doc-1"));
		Labels("update").ShouldBe((_index, "doc-1"));
		Labels("delete").ShouldBe((_index, "doc-1"));
		Labels("search").ShouldBe((_index, null));
		Labels("bulk").ShouldBe((_index, null));
	}

	[Fact]
	public async Task CarryNoLabel_WhenTheRequestNamesNoIndexOrDocument()
	{
		// A bulk request that names its index per operation, not on the request, and a health check.
		(await _client.BulkAsync(
			new BulkRequest { Operations = [new BulkIndexOperation<Labelled>(new Labelled { Name = "four" }) { Index = _index }] },
			CancellationToken.None)).IsValidResponse.ShouldBeTrue();
		(await _client.IsHealthyAsync(CancellationToken.None)).ShouldBeTrue();

		// Safety: nothing is guessed.
		Labels("bulk").ShouldBe((null, null));
		Labels("health_check").ShouldBe((null, null));
	}

	private (string? Index, string? Document) Labels(string operation)
	{
		var activity = _activities.Single(a => a.OperationName == "elasticsearch." + operation);
		return (activity.GetTagItem(IndexTag) as string, activity.GetTagItem(DocumentTag) as string);
	}

	private sealed class Labelled
	{
		public string Name { get; set; } = string.Empty;
	}
}
