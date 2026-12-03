// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Dispatch;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

using HttpMethod = Elastic.Transport.HttpMethod;

namespace Excalibur.Integration.Tests.DataElasticSearch.Outbox;

/// <summary>
/// Two properties of the Elasticsearch outbox store, against a real Elasticsearch. One message's header values
/// never decide whether another message can be staged, because the store creates its index with headers
/// unindexed. And a read Elasticsearch refused is an error, never an empty answer: an outbox whose search fails
/// must not look idle. Each refusal is produced by Elasticsearch itself, with an index read block.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class ElasticsearchOutboxIndexAndFailedReadShould : IAsyncDisposable
{
	private static readonly string[] MappedFields =
	[
		"createdAt", "headers", "lastAttemptAt", "leaseExpiresAt", "nextAttemptAt", "priority", "retryCount", "scheduledAt",
		"sentAt", "status",
	];

	private readonly ElasticsearchClient _client;
	private readonly string _index = "outboxindex-" + Guid.NewGuid().ToString("N");

	public ElasticsearchOutboxIndexAndFailedReadShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_client = new ElasticsearchClient(
			new ElasticsearchClientSettings(new Uri(fixture.ConnectionString)).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	public async ValueTask DisposeAsync()
	{
		await SetReadBlockAsync(false, mustSucceed: false);
		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None).ConfigureAwait(false);
	}

	[Fact]
	public async Task StageMessagesWhoseHeaderShapesConflict_AndReadEachBackWhole()
	{
		var store = Store();

		// The same header name carrying a number, then text, then an object. Under a dynamic mapping the first
		// message fixes the field's type and every later message with another shape is refused.
		await store.StageMessageAsync(Message("number", 7L), CancellationToken.None);
		await store.StageMessageAsync(Message("text", "seven"), CancellationToken.None);
		await store.StageMessageAsync(
			Message("object", new Dictionary<string, object>(StringComparer.Ordinal) { ["nested"] = true }),
			CancellationToken.None);

		var claimed = (await store.GetUnsentMessagesAsync(10, CancellationToken.None)).ToDictionary(static m => m.Id, StringComparer.Ordinal);

		claimed.Keys.Order(StringComparer.Ordinal).ShouldBe(["number", "object", "text"]);
		((JsonElement)claimed["number"].Headers["shape"]).GetInt64().ShouldBe(7L);
		((JsonElement)claimed["text"].Headers["shape"]).GetString().ShouldBe("seven");
		((JsonElement)claimed["object"].Headers["shape"]).GetProperty("nested").GetBoolean().ShouldBeTrue();
	}

	[Fact]
	public async Task CreateItsIndex_WithHeadersUnindexed_AndOnlyTheFieldsItQueriesMapped()
	{
		await Store().StageMessageAsync(Message("mapped", "billing"), CancellationToken.None);

		using var mapping = await MappingAsync();
		var mappings = mapping.RootElement.GetProperty(_index).GetProperty("mappings");

		mappings.GetProperty("dynamic").ToString().ShouldBe("false", "a field the store does not query is stored and never indexed");
		var properties = mappings.GetProperty("properties");
		properties.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal).ShouldBe(MappedFields);
		properties.GetProperty("headers").GetProperty("enabled").GetBoolean().ShouldBeFalse();
		properties.GetProperty("status").GetProperty("type").GetString().ShouldBe("integer");
		properties.GetProperty("createdAt").GetProperty("type").GetString().ShouldBe("date");
	}

	[Fact]
	public async Task RefuseAnIndexItDidNotCreate_NamingTheIndexAndTheRemedy_AndUseItOnceRecreated()
	{
		// An index Elasticsearch mapped dynamically from the first document it was given.
		var seeded = await _client.Transport.RequestAsync<StringResponse>(
			HttpMethod.PUT,
			$"/{_index}/_doc/seed?refresh=true",
			PostData.String("""{"id":"seed","status":0,"headers":{"shape":7}}"""),
			CancellationToken.None);
		seeded.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(seeded.ApiCallDetails.DebugInformation);

		var refusal = await Should.ThrowAsync<InvalidOperationException>(
			() => Store().StageMessageAsync(Message("refused", "seven"), CancellationToken.None).AsTask());
		refusal.Message.ShouldContain(_index);
		refusal.Message.ShouldContain("recreate", Case.Insensitive);
		refusal.Message.ShouldContain("every message in it", Case.Insensitive, "the refusal says what deleting the index costs");

		// The operations that address one message are refused the same way, on a fresh store each, so that none
		// of them is let through by a check another call already made.
		(await Should.ThrowAsync<InvalidOperationException>(() => Store().MarkSentAsync("seed", CancellationToken.None).AsTask()))
			.Message.ShouldContain("recreate", Case.Insensitive);
		(await Should.ThrowAsync<InvalidOperationException>(() => Store().MarkFailedAsync("seed", "boom", 1, CancellationToken.None).AsTask()))
			.Message.ShouldContain("recreate", Case.Insensitive);
		(await Should.ThrowAsync<InvalidOperationException>(() => Store().MarkDeadLetteredAsync("seed", "poison", 1, CancellationToken.None).AsTask()))
			.Message.ShouldContain("recreate", Case.Insensitive);
		(await Should.ThrowAsync<InvalidOperationException>(() => Store().MarkSentAsync("seed", "a-claim", CancellationToken.None).AsTask()))
			.Message.ShouldContain("recreate", Case.Insensitive);
		(await CountAsync()).ShouldBe(1, "nothing is written to an index the store refused");

		// Liveness: the same call succeeds once the index is the store's own.
		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None);
		var store = Store();
		await store.StageMessageAsync(Message("accepted", "seven"), CancellationToken.None);
		(await store.GetUnsentMessagesAsync(10, CancellationToken.None)).Select(static m => m.Id).ShouldBe(["accepted"]);
	}

	[Fact]
	public async Task ThrowFromTheClaim_WhenElasticsearchRefusesTheSearch_AndClaimOnceItAnswers()
	{
		var store = Store();
		await store.StageMessageAsync(Message("waiting", "billing"), CancellationToken.None);

		await SetReadBlockAsync(true);
		var failure = await Should.ThrowAsync<InvalidOperationException>(
			() => store.GetUnsentMessagesAsync(10, CancellationToken.None).AsTask());
		failure.Message.ShouldContain("403", Case.Insensitive, "the failure carries what Elasticsearch answered");

		// Liveness: the message the failed search could not see is claimed by the next one that is answered.
		await SetReadBlockAsync(false);
		(await store.GetUnsentMessagesAsync(10, CancellationToken.None)).Select(static m => m.Id).ShouldBe(["waiting"]);
	}

	[Fact]
	public async Task ThrowFromEveryOtherRead_WhenElasticsearchRefusesIt_AndAnswerOnceItCan()
	{
		var store = Store();
		await store.StageMessageAsync(Message("failed", "billing"), CancellationToken.None);
		await store.MarkFailedAsync("failed", "boom", 1, CancellationToken.None);
		await store.StageMessageAsync(Message("staged", "billing"), CancellationToken.None);

		await SetReadBlockAsync(true);
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.GetAllTenantsFailedMessagesAsync(5, null, 10, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.UtcNow.AddHours(1), 10, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.GetAllTenantsStatisticsAsync(CancellationToken.None).AsTask());

		// A message that exists is not reported missing because its read was refused.
		var sent = await Should.ThrowAsync<InvalidOperationException>(
			() => store.MarkSentAsync("staged", CancellationToken.None).AsTask());
		sent.Message.ShouldNotContain("not found");
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.MarkFailedAsync("staged", "boom", 1, CancellationToken.None).AsTask());
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.MarkDeadLetteredAsync("staged", "poison", 3, CancellationToken.None).AsTask());

		// Liveness: each read answers once Elasticsearch does, and nothing above changed a message.
		await SetReadBlockAsync(false);
		(await store.GetAllTenantsFailedMessagesAsync(5, null, 10, CancellationToken.None)).Select(static m => m.Id).ShouldBe(["failed"]);
		var statistics = await store.GetAllTenantsStatisticsAsync(CancellationToken.None);
		statistics.FailedMessageCount.ShouldBe(1);
		statistics.StagedMessageCount.ShouldBe(1);
		await store.MarkSentAsync("staged", CancellationToken.None);
		(await store.GetAllTenantsStatisticsAsync(CancellationToken.None)).SentMessageCount.ShouldBe(1);
	}

	private static OutboundMessage Message(string id, object shape) =>
		new("OrderPlaced", [1, 2, 3], "orders", new Dictionary<string, object>(StringComparer.Ordinal) { ["shape"] = shape }) { Id = id };

	private ElasticsearchOutboxStore Store() =>
		new(
			_client,
			Options.Create(new ElasticsearchOutboxOptions { IndexName = _index, RefreshPolicy = ElasticsearchRefreshPolicy.Immediate }),
			NullLogger<ElasticsearchOutboxStore>.Instance);

	// Elasticsearch's own switch for refusing reads on one index. Changing a setting is not a read, so it can be lifted.
	private async Task SetReadBlockAsync(bool blocked, bool mustSucceed = true)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			HttpMethod.PUT,
			$"/{_index}/_settings",
			PostData.String(blocked ? """{"index.blocks.read":true}""" : """{"index.blocks.read":false}"""),
			CancellationToken.None);
		if (mustSucceed)
		{
			response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		}
	}

	private async Task<JsonDocument> MappingAsync()
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"/{_index}/_mapping", CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		return JsonDocument.Parse(response.Body);
	}

	private async Task<long> CountAsync()
	{
		_ = await _client.Transport.RequestAsync<StringResponse>(HttpMethod.POST, $"/{_index}/_refresh", CancellationToken.None);
		var response = await _client.Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"/{_index}/_count", CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("count").GetInt64();
	}
}
