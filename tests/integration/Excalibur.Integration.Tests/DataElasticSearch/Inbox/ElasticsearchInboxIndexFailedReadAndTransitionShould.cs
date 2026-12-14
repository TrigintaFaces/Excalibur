// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Integration.Tests.DataElasticSearch.Inbox;

/// <summary>
/// Properties of the Elasticsearch inbox store against a real Elasticsearch: one entry's metadata never decides
/// whether another can be stored; a read Elasticsearch refused is an error and never "not processed"; a release
/// that did not happen surfaces and the claim it leaves is released by the next attempt; a processed entry stays
/// processed whatever a processing mark read before it was processed; and every registration shape gives the
/// retry drain the store it needs. Refusals come from Elasticsearch's own index blocks, and the two-writer
/// interleavings are driven in order through the client's HTTP handler, with no waiting.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class ElasticsearchInboxIndexFailedReadAndTransitionShould : IAsyncDisposable
{
	private const string Handler = "OrderHandler";

	private static readonly string[] MappedFields =
		["lastAttemptAt", "leaseExpiresAt", "metadata", "processedAt", "recoveryDisposition", "retryCount", "status"];

	private readonly Uri _node;
	private readonly ElasticsearchClient _client;
	private readonly string _index = "inboxindex-" + Guid.NewGuid().ToString("N");

	public ElasticsearchInboxIndexFailedReadAndTransitionShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_node = new Uri(fixture.ConnectionString);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(_node).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	public async ValueTask DisposeAsync()
	{
		await SetBlockAsync("read", false, mustSucceed: false);
		await SetBlockAsync("write", false, mustSucceed: false);
		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task CreateEntriesWhoseMetadataShapesConflict_AndReadEachBackWhole()
	{
		var store = Store();

		_ = await store.CreateEntryAsync("number", Handler, "OrderPlaced", [1], Metadata(7L), CancellationToken.None);
		_ = await store.CreateEntryAsync("text", Handler, "OrderPlaced", [1], Metadata("seven"), CancellationToken.None);
		_ = await store.CreateEntryAsync(
			"object", Handler, "OrderPlaced", [1], Metadata(new Dictionary<string, object>(StringComparer.Ordinal) { ["nested"] = true }), CancellationToken.None);

		((JsonElement)(await store.GetEntryAsync("number", Handler, CancellationToken.None))!.Metadata["shape"]).GetInt64().ShouldBe(7L);
		((JsonElement)(await store.GetEntryAsync("text", Handler, CancellationToken.None))!.Metadata["shape"]).GetString().ShouldBe("seven");
		((JsonElement)(await store.GetEntryAsync("object", Handler, CancellationToken.None))!.Metadata["shape"])
			.GetProperty("nested").GetBoolean().ShouldBeTrue();
	}

	[Fact]
	public async Task CreateItsIndex_WithMetadataUnindexed_AndOnlyTheFieldsItQueriesMapped()
	{
		_ = await Store().CreateEntryAsync("mapped", Handler, "OrderPlaced", [1], Metadata("billing"), CancellationToken.None);

		var response = await _client.Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"/{_index}/_mapping", CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var mapping = JsonDocument.Parse(response.Body);
		var mappings = mapping.RootElement.GetProperty(_index).GetProperty("mappings");

		mappings.GetProperty("dynamic").ToString().ShouldBe("false", "a field the store does not query is stored and never indexed");
		var properties = mappings.GetProperty("properties");
		properties.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal).ShouldBe(MappedFields);
		properties.GetProperty("metadata").GetProperty("enabled").GetBoolean().ShouldBeFalse();
		properties.GetProperty("leaseExpiresAt").GetProperty("type").GetString().ShouldBe("long");
		properties.GetProperty("recoveryDisposition").GetProperty("type").GetString().ShouldBe("integer");
	}

	[Fact]
	public async Task RefuseAnIndexItDidNotCreate_NamingTheIndexAndTheRemedy_AndUseItOnceRecreated()
	{
		var seeded = await _client.Transport.RequestAsync<StringResponse>(
			HttpMethod.PUT,
			$"/{_index}/_doc/seed?refresh=true",
			PostData.String("""{"messageId":"seed","status":0,"metadata":{"shape":7}}"""),
			CancellationToken.None);
		seeded.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(seeded.ApiCallDetails.DebugInformation);

		var refusal = await Should.ThrowAsync<InvalidOperationException>(
			() => Store().TryClaimAsync("refused", Handler, CancellationToken.None).AsTask());
		refusal.Message.ShouldContain(_index);
		refusal.Message.ShouldContain("recreate", Case.Insensitive);
		refusal.Message.ShouldContain("processed again", Case.Insensitive, "the refusal says what deleting the index costs");

		// The operations that address one entry are refused the same way, on a fresh store each, so that none of
		// them is let through by a check another call already made. "Not processed" from an index the store has
		// not accepted would be an answer about somebody else's documents.
		var lease = new LeaseToken("term");
		Func<ElasticsearchInboxStore, Task>[] byIdentifier =
		[
			store => store.IsProcessedAsync("seed", Handler, CancellationToken.None).AsTask(),
			store => store.GetEntryAsync("seed", Handler, CancellationToken.None).AsTask(),
			store => store.MarkProcessingAsync("seed", Handler, CancellationToken.None).AsTask(),
			store => store.MarkProcessedAsync("seed", Handler, CancellationToken.None).AsTask(),
			store => store.MarkFailedAsync("seed", Handler, "boom", CancellationToken.None).AsTask(),
			store => store.ReleaseAsync("seed", Handler, CancellationToken.None).AsTask(),
			store => store.CompleteAsync("seed", Handler, lease, CancellationToken.None).AsTask(),
			store => store.FailAsync("seed", Handler, lease, "boom", CancellationToken.None).AsTask(),
		];
		foreach (var operation in byIdentifier)
		{
			(await Should.ThrowAsync<InvalidOperationException>(() => operation(Store()))).Message.ShouldContain("recreate", Case.Insensitive);
		}

		// Liveness: the same call succeeds once the index is the store's own.
		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None);
		(await Store().TryClaimAsync("accepted", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task ThrowFromTheProcessedCheck_WhenElasticsearchRefusesTheRead_AndAnswerOnceItCan()
	{
		var store = Store();
		(await store.TryMarkAsProcessedAsync("done", Handler, CancellationToken.None)).ShouldBeTrue();

		// "Not processed" for an entry whose read was refused would run its handler a second time.
		await SetBlockAsync("read", true);
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.IsProcessedAsync("done", Handler, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.GetEntryAsync("done", Handler, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.GetAllTenantsFailedEntriesAsync(5, null, 10, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.GetAllTenantsEntriesAsync(CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.GetAllTenantsStatisticsAsync(CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None).AsTask());

		// Liveness: each read answers once Elasticsearch does, and an entry that never existed still reads as absent.
		await SetBlockAsync("read", false);
		(await store.IsProcessedAsync("done", Handler, CancellationToken.None)).ShouldBeTrue();
		(await store.IsProcessedAsync("never", Handler, CancellationToken.None)).ShouldBeFalse();
		(await store.GetEntryAsync("never", Handler, CancellationToken.None)).ShouldBeNull();
		(await store.GetAllTenantsEntriesAsync(CancellationToken.None)).Select(static e => e.MessageId).ShouldBe(["done"]);
		(await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).ProcessedEntries.ShouldBe(1);
		(await store.CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)).ShouldBe(1);
	}

	[Fact]
	public async Task SurfaceAReleaseElasticsearchRefused_KeepTheClaim_AndReleaseItOnTheNextAttempt()
	{
		var store = Store();
		(await store.TryClaimAsync("held", Handler, CancellationToken.None)).ShouldBeTrue();

		// A write block refuses the delete and still answers the read before it.
		await SetBlockAsync("write", true);
		_ = await Should.ThrowAsync<InvalidOperationException>(() => store.ReleaseAsync("held", Handler, CancellationToken.None).AsTask());
		await SetBlockAsync("write", false);

		// The claim the failed release left is still held: nothing readmits it, by claim or by lease.
		(await store.GetEntryAsync("held", Handler, CancellationToken.None))!.Status.ShouldBe(InboxStatus.Processing);
		(await store.TryClaimAsync("held", Handler, CancellationToken.None)).ShouldBeFalse();
		(await store.TryAcquireLeaseAsync("held", Handler, TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldBeNull();

		// Recovery: the release is safe to repeat, and the next one that reaches Elasticsearch frees the message.
		await store.ReleaseAsync("held", Handler, CancellationToken.None);
		(await store.GetEntryAsync("held", Handler, CancellationToken.None)).ShouldBeNull();
		(await store.TryClaimAsync("held", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task SurfaceAReleaseThatLostEveryAttempt_AndReleaseOnceUncontended()
	{
		var contended = Store(maxConcurrencyRetries: 1);
		var other = Store();
		(await contended.TryClaimAsync("raced", Handler, CancellationToken.None)).ShouldBeTrue();

		// Another writer changes the entry between the release's read and its conditional delete, without finishing it.
		contended.ReleaseRaceHookForTests = _ => other.MarkProcessingAsync("raced", Handler, CancellationToken.None).AsTask();
		_ = await Should.ThrowAsync<InvalidOperationException>(() => contended.ReleaseAsync("raced", Handler, CancellationToken.None).AsTask());
		(await other.GetEntryAsync("raced", Handler, CancellationToken.None))!.Status.ShouldBe(InboxStatus.Processing);

		// Liveness: the same release, uncontended, removes the claim; and a release of an entry that was finished
		// in the window stays a silent no-op, because there is nothing left to release.
		contended.ReleaseRaceHookForTests = null;
		await contended.ReleaseAsync("raced", Handler, CancellationToken.None);
		(await other.GetEntryAsync("raced", Handler, CancellationToken.None)).ShouldBeNull();

		(await contended.TryClaimAsync("finished", Handler, CancellationToken.None)).ShouldBeTrue();
		contended.ReleaseRaceHookForTests = _ => other.MarkProcessedAsync("finished", Handler, CancellationToken.None).AsTask();
		await contended.ReleaseAsync("finished", Handler, CancellationToken.None);
		(await other.IsProcessedAsync("finished", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task KeepAnEntryProcessed_WhenAProcessingMarkReadItBeforeItWasProcessed()
	{
		var finisher = Store();
		_ = await finisher.CreateEntryAsync("demoted", Handler, "OrderPlaced", [1], Metadata("billing"), CancellationToken.None);

		// Writer one reads the entry as received; writer two marks it processed; writer one's write is then sent.
		var marker = Store(InterleaveBeforeFirstWrite(() => finisher.MarkProcessedAsync("demoted", Handler, CancellationToken.None).AsTask()));
		await marker.MarkProcessingAsync("demoted", Handler, CancellationToken.None);

		(await finisher.GetEntryAsync("demoted", Handler, CancellationToken.None))!.Status.ShouldBe(InboxStatus.Processed);
		(await finisher.IsProcessedAsync("demoted", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task MarkAnEntryProcessing_WhenAnotherWriterChangedItWithoutFinishingIt()
	{
		var other = Store();
		_ = await other.CreateEntryAsync("retried", Handler, "OrderPlaced", [1], Metadata("billing"), CancellationToken.None);

		// Liveness for the arm above: a write refused because the entry moved is decided again, not abandoned.
		var marker = Store(InterleaveBeforeFirstWrite(
			async () => (await other.MarkFailedAsync("retried", Handler, "boom", CancellationToken.None)).ShouldBe(InboxMarkFailedOutcome.Applied)));
		await marker.MarkProcessingAsync("retried", Handler, CancellationToken.None);

		var entry = await other.GetEntryAsync("retried", Handler, CancellationToken.None);
		entry!.Status.ShouldBe(InboxStatus.Processing);
		entry.RetryCount.ShouldBe(1, "the other writer's change is kept, not overwritten by what the mark read before it");
	}

	[Fact]
	public async Task ReportAlreadyProcessed_ToTheSecondOfTwoInterleavedProcessedMarks()
	{
		var first = Store();
		_ = await first.CreateEntryAsync("twice", Handler, "OrderPlaced", [1], Metadata("billing"), CancellationToken.None);

		var second = Store(InterleaveBeforeFirstWrite(() => first.MarkProcessedAsync("twice", Handler, CancellationToken.None).AsTask()));
		var refusal = await Should.ThrowAsync<InvalidOperationException>(
			() => second.MarkProcessedAsync("twice", Handler, CancellationToken.None).AsTask());

		refusal.Message.ShouldContain("already processed");
		(await first.IsProcessedAsync("twice", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Theory]
	[InlineData("AddElasticsearchInboxStore")]
	[InlineData("UseElasticsearchInboxStore")]
	[InlineData("UseElasticSearch")]
	public async Task GiveTheRetryDrainItsStore_AndStart_ForEveryRegistrationShape(string shape)
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddLogging();
		switch (shape)
		{
			case "AddElasticsearchInboxStore":
				_ = builder.Services.AddSingleton(_client).AddElasticsearchInboxStore(o => o.IndexName = _index);
				break;
			case "UseElasticsearchInboxStore":
				_ = builder.Services.AddSingleton(_client);
				_ = builder.Services.AddDispatch().UseElasticsearchInboxStore(o => o.IndexName = _index);
				break;
			default:
				_ = builder.Services.AddExcaliburInbox(inbox => inbox.UseElasticSearch(es => es.Client(_client).IndexName(_index)));
				break;
		}

		// The drain refuses to start without a stated choice of dead-letter queue; discarding is this arm's choice.
		_ = builder.Services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
		_ = builder.Services.AddInboxHostedService();
		using var host = builder.Build();

		// The drain takes the store unkeyed; resolving it is what a keyed-only registration cannot do.
		_ = host.Services.GetRequiredService<IInboxStore>();
		_ = host.Services.GetRequiredService<IInboxProcessor>();

		await host.StartAsync(CancellationToken.None);
		try
		{
			// Start-up is when the store's index is created, so a wrong one is refused before a message arrives.
			var mapping = await _client.Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"/{_index}/_mapping", CancellationToken.None);
			mapping.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue("the store's index exists once the host has started");

			// And the store the drain was given is this one: what it writes is read back through the package's own type.
			var store = host.Services.GetRequiredService<IInboxStore>();
			(await store.TryMarkAsProcessedAsync("via-" + shape, Handler, CancellationToken.None)).ShouldBeTrue();
			(await host.Services.GetRequiredService<ElasticsearchInboxStore>().IsProcessedAsync("via-" + shape, Handler, CancellationToken.None))
				.ShouldBeTrue();
		}
		finally
		{
			await host.StopAsync(CancellationToken.None);
		}
	}

	[Fact]
	public async Task RefuseToStartAHost_WhoseIndexTheStoreDidNotCreate()
	{
		var seeded = await _client.Transport.RequestAsync<StringResponse>(
			HttpMethod.PUT,
			$"/{_index}/_doc/seed?refresh=true",
			PostData.String("""{"messageId":"seed","status":0,"metadata":{"shape":7}}"""),
			CancellationToken.None);
		seeded.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(seeded.ApiCallDetails.DebugInformation);

		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddExcaliburInbox(inbox => inbox.UseElasticSearch(es => es.Client(_client).IndexName(_index)));
		using var host = builder.Build();

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync(CancellationToken.None));
		refusal.Message.ShouldContain(_index);
		refusal.Message.ShouldContain("recreate", Case.Insensitive);
	}

	private static Dictionary<string, object> Metadata(object shape) => new(StringComparer.Ordinal) { ["shape"] = shape };

	private ElasticsearchInboxStore Store(ElasticsearchClient? client = null, int maxConcurrencyRetries = 5) =>
		new(
			client ?? _client,
			Options.Create(new ElasticsearchInboxOptions
			{
				IndexName = _index,
				RefreshPolicy = ElasticsearchRefreshPolicy.Immediate,
				MaxConcurrencyRetries = maxConcurrencyRetries,
			}),
			NullLogger<ElasticsearchInboxStore>.Instance,
			UntenantedContext.Instance);

	// A client that runs <paramref name="other"/> to completion immediately before the first request that writes a
	// document is sent, and never again. Whatever its owner read before that request was read before the other
	// writer acted; the request itself arrives after. That is the interleaving, in order, with nothing timed.
	private ElasticsearchClient InterleaveBeforeFirstWrite(Func<Task> other)
	{
		var invoker = new HttpRequestInvoker((inner, _) => new BeforeFirstWrite(inner, other));
		return new ElasticsearchClient(new ElasticsearchClientSettings(new SingleNodePool(_node), invoker).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	private async Task SetBlockAsync(string kind, bool blocked, bool mustSucceed = true)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			HttpMethod.PUT,
			$"/{_index}/_settings",
			PostData.String($$"""{"index.blocks.{{kind}}":{{(blocked ? "true" : "false")}}}"""),
			CancellationToken.None);
		if (mustSucceed)
		{
			response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		}
	}

	private sealed class BeforeFirstWrite(HttpMessageHandler inner, Func<Task> other) : DelegatingHandler(inner)
	{
		private int _fired;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var path = request.RequestUri!.AbsolutePath;
			var writesADocument = (request.Method == System.Net.Http.HttpMethod.Put && path.Contains("/_doc/", StringComparison.Ordinal))
				|| (request.Method == System.Net.Http.HttpMethod.Post && path.Contains("/_update/", StringComparison.Ordinal));
			if (writesADocument && Interlocked.Exchange(ref _fired, 1) == 0)
			{
				await other().ConfigureAwait(false);
			}

			return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
		}
	}
}
