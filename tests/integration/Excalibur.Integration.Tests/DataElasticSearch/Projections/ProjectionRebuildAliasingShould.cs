// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Projections;

/// <summary>
/// An index move with aliasing against a real Elasticsearch: the first rebuild, when the alias does not exist
/// yet, creates it on the new index; a later rebuild moves it and leaves it on the new index only. Reading the
/// aliases of a name nothing carries is an empty answer, and a read Elasticsearch did not answer is still an error.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class ProjectionRebuildAliasingShould : IAsyncDisposable
{
	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "rebuildalias-" + Guid.NewGuid().ToString("N");

	public ProjectionRebuildAliasingShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.ConnectionString)).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	private string Alias => _prefix + "-orders";

	public async ValueTask DisposeAsync() =>
		_ = await _client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.DELETE, $"/{_prefix}-*?expand_wildcards=all", CancellationToken.None).ConfigureAwait(false);

	[Fact]
	public async Task CreateTheAlias_WhenItDoesNotExistYet_AndMoveIt_WhenItDoes()
	{
		var manager = Manager();
		var source = _prefix + "-source";
		await PutAsync(source, "1", """{"n":1}""");
		await PutAsync(source, "2", """{"n":2}""");

		// The alias does not exist yet.
		var first = await RunAsync(manager, source);
		first.State.ShouldBe(RebuildState.Completed, first.LastError);
		var firstIndex = (await IndicesBehindAliasAsync()).ShouldHaveSingleItem();
		firstIndex.ShouldStartWith(Alias + "-");
		(await CountAsync(Alias)).ShouldBe(2);

		// The alias exists: it is moved, and the index it pointed at no longer carries it.
		await PutAsync(source, "3", """{"n":3}""");
		var second = await RunAsync(manager, source);
		second.State.ShouldBe(RebuildState.Completed, second.LastError);
		var secondIndex = (await IndicesBehindAliasAsync()).ShouldHaveSingleItem();
		secondIndex.ShouldNotBe(firstIndex);
		(await CountAsync(Alias)).ShouldBe(3);
	}

	[Fact]
	public async Task ReadNoAliases_ForANameNothingCarries_AndStillThrow_WhenTheReadIsNotAnswered()
	{
		var aliases = new IndexAliasManager(_client, NullLogger<IndexAliasManager>.Instance);

		// Liveness: an alias nothing carries is an empty answer.
		(await aliases.GetAliasesAsync(_prefix + "-absent", CancellationToken.None)).ShouldBeEmpty();

		// Liveness: an alias something carries is returned.
		await PutAsync(_prefix + "-carrier", "1", """{"n":1}""");
		(await aliases.CreateAliasAsync(_prefix + "-present", [_prefix + "-carrier"], null, CancellationToken.None)).ShouldBeTrue();
		(await aliases.GetAliasesAsync(_prefix + "-present", CancellationToken.None)).ShouldHaveSingleItem().Indices.ShouldBe([_prefix + "-carrier"]);

		// Safety: a read no node answered is not an empty answer.
		var unreachable = new IndexAliasManager(
			new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1")).RequestTimeout(TimeSpan.FromSeconds(5))),
			NullLogger<IndexAliasManager>.Instance);
		_ = await Should.ThrowAsync<InvalidOperationException>(() => unreachable.GetAliasesAsync(_prefix + "-absent", CancellationToken.None));
	}

	private async Task<ProjectionRebuildStatus> RunAsync(ProjectionRebuildManager manager, string source)
	{
		var started = await manager.StartRebuildAsync(
			ProjectionRebuildRequest.ForIndexMove(typeof(ProjectionRebuildAliasingShould), source, Alias),
			CancellationToken.None);
		started.Started.ShouldBeTrue(started.Message);

		var status = await manager.GetRebuildStatusAsync(started.OperationId, CancellationToken.None);
		for (var i = 0; i < 300 && status.State == RebuildState.InProgress; i++)
		{
			await Task.Delay(100);
			status = await manager.GetRebuildStatusAsync(started.OperationId, CancellationToken.None);
		}

		return status;
	}

	private ProjectionRebuildManager Manager() => new(
		_client,
		new IndexAliasManager(_client, NullLogger<IndexAliasManager>.Instance),
		Options.Create(new ElasticSearchProjectionManagementOptions { IndexPrefix = _prefix }),
		new ServiceCollection().AddOptions().BuildServiceProvider().GetRequiredService<IOptionsMonitor<ElasticSearchProjectionStoreOptions>>(),
		NullLogger<ProjectionRebuildManager>.Instance);

	private async Task<List<string>> IndicesBehindAliasAsync()
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.GET, "/_alias/" + Alias, CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.EnumerateObject().Select(static index => index.Name).ToList();
	}

	private async Task<long> CountAsync(string index)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.GET, $"/{index}/_count", CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("count").GetInt64();
	}

	private async Task PutAsync(string index, string id, string json)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.PUT,
			$"/{index}/_doc/{Uri.EscapeDataString(id)}?refresh=true",
			PostData.String(json),
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
	}
}
