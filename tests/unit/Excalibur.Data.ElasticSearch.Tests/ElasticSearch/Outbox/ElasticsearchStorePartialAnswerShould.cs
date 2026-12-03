// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Dispatch;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.ElasticSearch.Outbox;

/// <summary>
/// What the Elasticsearch stores make of an answer that is a success by its status and incomplete by its body: a
/// count some shards did not take part in, and a document read back without the tokens a conditional write needs.
/// These are the store's own reading of a response, so the response is canned; the requests it sends are pinned.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class ElasticsearchStorePartialAnswerShould
{
	private static readonly Uri Node = new("http://localhost:9200");

	[Theory]
	[InlineData("""{"count":3,"_shards":{"total":2,"successful":1,"skipped":0,"failed":1}}""")]
	[InlineData("""{"count":3,"timed_out":true,"_shards":{"total":2,"successful":2,"skipped":0,"failed":0}}""")]
	public async Task RefuseAnOutboxCountSomeShardsDidNotAnswer(string partial)
	{
		await using var store = Outbox(partial, []);

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => store.GetAllTenantsStatisticsAsync(CancellationToken.None).AsTask());

		failure.Message.ShouldContain("did not answer in full");
	}

	[Fact]
	public async Task AcceptAnOutboxCountEveryShardAnswered_AndAskSearchesForWholeAnswersOnly()
	{
		var paths = new List<string>();
		await using var store = Outbox(
			"""{"count":3,"timed_out":false,"_shards":{"total":2,"successful":2,"skipped":0,"failed":0},"hits":{"hits":[]}}""", paths);

		(await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).SentMessageCount.ShouldBe(3);
		(await store.GetUnsentMessagesAsync(5, CancellationToken.None)).ShouldBeEmpty();

		// A search asked this way is refused by Elasticsearch outright when a shard fails or times out, so the
		// claim cannot be handed part of a batch as though it were the whole of it.
		paths.Where(static path => path.Contains("/_search", StringComparison.Ordinal)).Distinct()
			.ShouldBe(["POST /outbox/_search?allow_partial_search_results=false"]);
	}

	[Fact]
	public async Task RefuseToReleaseAnInboxClaim_ReadWithoutTheTokensThatMakeItsDeleteConditional()
	{
		var paths = new List<string>();
		var store = Inbox("""{"_index":"inbox","_id":"x","found":true,"result":"deleted","_source":{"messageId":"m","handlerType":"h","messageType":"t","status":1,"retryCount":0}}""", paths);

		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.ReleaseAsync("m", "h", CancellationToken.None).AsTask());

		paths.ShouldNotContain(static path => path.StartsWith("DELETE", StringComparison.Ordinal), "a delete naming no version would remove an entry finished after the read");
	}

	[Fact]
	public async Task ReleaseAnInboxClaim_ReadWithItsTokens()
	{
		var paths = new List<string>();
		var store = Inbox("""{"_index":"inbox","_id":"x","_seq_no":4,"_primary_term":2,"found":true,"result":"deleted","_source":{"messageId":"m","handlerType":"h","messageType":"t","status":1,"retryCount":0}}""", paths);

		await store.ReleaseAsync("m", "h", CancellationToken.None);

		paths.Count(static path => path.StartsWith("DELETE", StringComparison.Ordinal) && path.Contains("if_seq_no=4", StringComparison.Ordinal)
			&& path.Contains("if_primary_term=2", StringComparison.Ordinal)).ShouldBe(1);
	}

	[Fact]
	public async Task ThrowWhenALeaseRequestLosesEveryAttempt_NotReportItAsALeaseHeldElsewhere()
	{
		// Every request is answered with a version conflict, so each operation spends its whole attempt bound.
		const string Conflict = """{"error":{"type":"version_conflict_engine_exception","reason":"version conflict"},"status":409}""";
		var paths = new List<string>();
		var store = Inbox(Conflict, paths, status: 409, maxConcurrencyRetries: 2);
		var lease = new LeaseToken("term");

		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.TryAcquireLeaseAsync("m", "h", TimeSpan.FromMinutes(1), CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.CompleteAsync("m", "h", lease, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.FailAsync("m", "h", lease, "boom", CancellationToken.None).AsTask());

		// Two attempts each, and no more: the bound is spent, not skipped and not exceeded.
		paths.Count(static path => path.StartsWith("POST /inbox/_update/", StringComparison.Ordinal)).ShouldBe(6);
	}

	[Fact]
	public async Task ReportALeaseHeldElsewhereAsNull_AndALapsedLeaseAsFalse_WhenElasticsearchAnswers()
	{
		// The script declined: the lease is held by another processor, or the caller's term is no longer current.
		var store = Inbox("""{"_index":"inbox","_id":"x","result":"noop"}""", []);

		(await store.TryAcquireLeaseAsync("m", "h", TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldBeNull();
		(await store.FailAsync("m", "h", new LeaseToken("term"), "boom", CancellationToken.None)).ShouldBeFalse();
	}

	private static ElasticsearchOutboxStore Outbox(string response, List<string> paths) =>
		new(Client(response, paths, "outbox"), Options.Create(new ElasticsearchOutboxOptions { IndexName = "outbox" }), NullLogger<ElasticsearchOutboxStore>.Instance);

	private static ElasticsearchInboxStore Inbox(string response, List<string> paths, int status = 200, int maxConcurrencyRetries = 5) =>
		new(
			Client(response, paths, "inbox", status, InboxIndex.CreateBody()),
			Options.Create(new ElasticsearchInboxOptions { IndexName = "inbox", MaxConcurrencyRetries = maxConcurrencyRetries }),
			NullLogger<ElasticsearchInboxStore>.Instance,
			UntenantedContext.Instance);

	private static ElasticsearchClient Client(string response, List<string> paths, string index, int status = 200, ReadOnlyMemory<byte>? mapping = null) =>
		new(new ElasticsearchClientSettings(
				new SingleNodePool(Node),
				new OutboxIndexAnsweringInvoker(
					new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(response), status, exception: null, contentType: "application/json",
						headers: new Dictionary<string, IEnumerable<string>> { ["x-elastic-product"] = ["Elasticsearch"] }),
					index,
					mapping))
			.OnRequestCompleted(details => paths.Add(details.HttpMethod + " " + details.Uri!.PathAndQuery)));
}
