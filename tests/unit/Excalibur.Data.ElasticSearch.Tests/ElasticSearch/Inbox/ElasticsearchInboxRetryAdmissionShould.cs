// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Elastic.Transport;

using Excalibur.Data.Tests.ElasticSearch.Outbox;
using Excalibur.Inbox.ElasticSearch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.ElasticSearch.Inbox;

/// <summary>Locks the update-response receipt boundary; real-provider conformance exercises the scripts.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Unit")]
public sealed class ElasticsearchInboxRetryAdmissionShould
{
	[Fact]
	public async Task ReturnTheCountFromTheGrantResponseWithoutReadingAgain()
	{
		var requests = new List<(string Path, string? Body)>();
		var store = CreateStore("""{"result":"updated","get":{"found":true,"_source":{"retryCount":7}}}""", requests);
		var receipt = (await store.TryAcquireRetryLeaseAsync("m", "h", TimeSpan.FromMinutes(1), 8,
			DateTimeOffset.UtcNow, CancellationToken.None)).ShouldNotBeNull();

		receipt.RetryCount.ShouldBe(7);
		var update = requests.Single(r => r.Path.Contains("/_update/", StringComparison.Ordinal));
		update.Path.ShouldContain("_source_includes=retryCount");
		requests.Count.ShouldBe(2, "only the index check and the atomic update may be sent");
		using var body = JsonDocument.Parse(update.Body!);
		body.RootElement.TryGetProperty("upsert", out _).ShouldBeFalse("retry admission cannot create a deleted entry");
		var parameters = body.RootElement.GetProperty("script").GetProperty("params");
		parameters.GetProperty("token").GetString().ShouldBe(receipt.Token.Value);
	}

	[Theory]
	[InlineData("""{"result":"updated"}""")]
	[InlineData("""{"result":"updated","get":{"_source":{"retryCount":null}}}""")]
	[InlineData("""{"result":"updated","get":{"_source":{"retryCount":"7"}}}""")]
	public async Task RefuseToInventAReceiptWhenTheGrantOmitsTheCount(string response)
	{
		var requests = new List<(string Path, string? Body)>();
		var store = CreateStore(response, requests);
		await Should.ThrowAsync<InvalidOperationException>(() => store.TryAcquireRetryLeaseAsync("m", "h",
			TimeSpan.FromMinutes(1), 8, DateTimeOffset.UtcNow, CancellationToken.None).AsTask());
		requests.Count.ShouldBe(2, "a later read cannot repair an incomplete atomic receipt");
	}

	[Fact]
	public async Task KeepOrdinaryLeaseAcquisitionCompatibleWithAnUpdateResponseWithoutSource()
	{
		var requests = new List<(string Path, string? Body)>();
		var store = CreateStore("""{"result":"updated"}""", requests);
		(await store.TryAcquireLeaseAsync("m", "h", TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldNotBeNull();
		requests.Single(r => r.Path.Contains("/_update/", StringComparison.Ordinal)).Path.ShouldNotContain("_source_includes");
	}

	[Fact]
	public async Task RefuseUnsupportedScheduleBeforeAnyRequest()
	{
		var requests = new List<(string Path, string? Body)>();
		var store = CreateStore("""{"result":"updated"}""", requests);
		await Should.ThrowAsync<NotSupportedException>(() => store.FailRetryAsync("m", "h",
			new InboxRetryLease(new LeaseToken("term"), 2), "failure", DateTimeOffset.UtcNow,
			CancellationToken.None).AsTask());
		requests.ShouldBeEmpty();
	}

	private static ElasticsearchInboxStore CreateStore(string response, List<(string Path, string? Body)> requests)
	{
		var client = new ElasticsearchClient(new ElasticsearchClientSettings(
			new SingleNodePool(new Uri("http://localhost:19200")),
			new OutboxIndexAnsweringInvoker(new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(response), 200,
				exception: null, contentType: "application/json",
				headers: new Dictionary<string, IEnumerable<string>> { ["x-elastic-product"] = ["Elasticsearch"] }),
				"inbox", InboxIndex.CreateBody()))
			.DisableDirectStreaming()
			.OnRequestCompleted(details => requests.Add((details.Uri!.PathAndQuery,
				details.RequestBodyInBytes is { } bytes ? Encoding.UTF8.GetString(bytes) : null))));
		return new ElasticsearchInboxStore(client, Options.Create(new ElasticsearchInboxOptions { IndexName = "inbox" }),
			NullLogger<ElasticsearchInboxStore>.Instance, UntenantedContext.Instance);
	}
}
