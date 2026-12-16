// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Dispatch;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Conformance;

/// <summary>
/// Pins the stored JSON of the Elasticsearch inbox entry on every path that writes one, and the reads that consume
/// it, against a real Elasticsearch under a default client. The expected strings are what the store wrote when it
/// handed its document to the client's default source serializer; an index written by an earlier version must stay
/// readable and deduplicate the same messages, so a renamed field or a changed value format fails here.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed partial class InboxStoredDocumentShould : IAsyncDisposable
{
	private const string Handler = "OrderHandler";
	private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);
	private static readonly byte[] Payload = [0, 1, 2, 255];

	private readonly ElasticsearchClient _client;
	private readonly string _index = "inboxshape-" + Guid.NewGuid().ToString("N");
	private readonly ElasticsearchInboxStore _store;

	public InboxStoredDocumentShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.ConnectionString)).RequestTimeout(TimeSpan.FromMinutes(3)));
		_store = new ElasticsearchInboxStore(
			_client,
			Options.Create(new ElasticsearchInboxOptions { IndexName = _index, RefreshPolicy = ElasticsearchRefreshPolicy.Immediate }),
			NullLogger<ElasticsearchInboxStore>.Instance,
			UntenantedContext.Instance);
	}

	public async ValueTask DisposeAsync() =>
		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None).ConfigureAwait(false);

	[Fact]
	public async Task StoreACreatedEntry_WithTheSameFieldsAndFormats_AndReadItBackWhole()
	{
		_ = await _store.CreateEntryAsync("created", Handler, "OrderPlaced", Payload, Metadata(), CancellationToken.None);

		Normalize(await SourceAsync("created")).ShouldBe(
			"""{"messageId":"created","handlerType":"OrderHandler","messageType":"OrderPlaced","payloadBase64":"AAEC/w==","metadata":{"Origin":"billing","attempt":3,"ok":true,"ratio":100.0,"when":"2026-01-02T03:04:05.678+00:00","nested":{"k":"v"}},"receivedAt":"<time>","status":0,"retryCount":0,"recoveryDisposition":0,"tenantId":"__untenanted__"}""");

		var entry = await _store.GetEntryAsync("created", Handler, CancellationToken.None);
		_ = entry.ShouldNotBeNull();
		entry.MessageId.ShouldBe("created");
		entry.HandlerType.ShouldBe(Handler);
		entry.MessageType.ShouldBe("OrderPlaced");
		entry.Payload.ShouldBe(Payload);
		entry.Status.ShouldBe(InboxStatus.Received);
		string.Join(",", entry.Metadata.Select(static pair => $"{pair.Key}:{pair.Value.GetType().Name}:{pair.Value}")).ShouldBe(
			"""Origin:JsonElement:billing,attempt:JsonElement:3,ok:JsonElement:True,ratio:JsonElement:100.0,when:JsonElement:2026-01-02T03:04:05.678+00:00,nested:JsonElement:{"k":"v"}""");
	}

	[Fact]
	public async Task KeepEveryField_WhenAnEntryIsMarkedProcessed()
	{
		_ = await _store.CreateEntryAsync("processed", Handler, "OrderPlaced", Payload, Metadata(), CancellationToken.None);
		await _store.MarkProcessingAsync("processed", Handler, CancellationToken.None);

		Normalize(await SourceAsync("processed")).ShouldBe(
			"""{"messageId":"processed","handlerType":"OrderHandler","messageType":"OrderPlaced","payloadBase64":"AAEC/w==","metadata":{"Origin":"billing","attempt":3,"ok":true,"ratio":100.0,"when":"2026-01-02T03:04:05.678\u002B00:00","nested":{"k":"v"}},"receivedAt":"<time>","status":1,"retryCount":0,"recoveryDisposition":0,"lastAttemptAt":"<time>","tenantId":"__untenanted__"}""");

		await _store.MarkProcessedAsync("processed", Handler, CancellationToken.None);

		Normalize(await SourceAsync("processed")).ShouldBe(
			"""{"messageId":"processed","handlerType":"OrderHandler","messageType":"OrderPlaced","payloadBase64":"AAEC/w==","metadata":{"Origin":"billing","attempt":3,"ok":true,"ratio":100.0,"when":"2026-01-02T03:04:05.678\u002B00:00","nested":{"k":"v"}},"receivedAt":"<time>","processedAt":"<time>","status":2,"retryCount":0,"recoveryDisposition":0,"lastAttemptAt":"<time>","tenantId":"__untenanted__"}""");
		(await _store.IsProcessedAsync("processed", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task StoreAFirstWriterProcessedMark_WithTheSameFieldsAndFormats()
	{
		(await _store.TryMarkAsProcessedAsync("first", Handler, CancellationToken.None)).ShouldBeTrue();
		(await _store.TryMarkAsProcessedAsync("first", Handler, CancellationToken.None)).ShouldBeFalse();

		Normalize(await SourceAsync("first")).ShouldBe(
			"""{"messageId":"first","handlerType":"OrderHandler","messageType":"Unknown","receivedAt":"<time>","processedAt":"<time>","status":2,"retryCount":0,"recoveryDisposition":0,"tenantId":"__untenanted__"}""");
		(await _store.IsProcessedAsync("first", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task StoreAClaim_WithTheSameFieldsAndFormats_AndRemoveItOnRelease()
	{
		(await _store.TryClaimAsync("claimed", Handler, CancellationToken.None)).ShouldBeTrue();
		(await _store.TryClaimAsync("claimed", Handler, CancellationToken.None)).ShouldBeFalse();

		Normalize(await SourceAsync("claimed")).ShouldBe(
			"""{"messageId":"claimed","handlerType":"OrderHandler","messageType":"Unknown","receivedAt":"<time>","status":1,"retryCount":0,"recoveryDisposition":0,"tenantId":"__untenanted__"}""");

		await _store.ReleaseAsync("claimed", Handler, CancellationToken.None);
		(await _store.GetEntryAsync("claimed", Handler, CancellationToken.None)).ShouldBeNull();
		(await _store.TryClaimAsync("claimed", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task StoreALease_WithTheSameFieldsAndFormats_AndCompleteIt()
	{
		var lease = await _store.TryAcquireLeaseAsync("leased", Handler, TimeSpan.FromMinutes(5), CancellationToken.None);
		_ = lease.ShouldNotBeNull();
		(await _store.TryAcquireLeaseAsync("leased", Handler, TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldBeNull();

		// The script rewrites the document as a map, so the order of its fields is the node's; the set is pinned.
		SortedFields(Normalize(await SourceAsync("leased"))).ShouldBe(
			"""handlerType:"OrderHandler",leaseExpiresAt:<ms>,leaseToken:"<token>",messageId:"leased",messageType:"Unknown",receivedAt:"<time>",recoveryDisposition:0,retryCount:0,status:1,tenantId:"__untenanted__" """.TrimEnd());

		(await _store.CompleteAsync("leased", Handler, lease.Value, CancellationToken.None)).ShouldBeTrue();
		(await _store.IsProcessedAsync("leased", Handler, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task KeepEveryField_WhenAnEntryIsMarkedFailed_AndOfferItForRetry()
	{
		_ = await _store.CreateEntryAsync("failed", Handler, "OrderPlaced", Payload, Metadata(), CancellationToken.None);
		(await _store.MarkFailedAsync("failed", Handler, "boom", CancellationToken.None)).ShouldBe(InboxMarkFailedOutcome.Applied);

		Normalize(await SourceAsync("failed")).ShouldBe(
			"""{"messageId":"failed","handlerType":"OrderHandler","messageType":"OrderPlaced","payloadBase64":"AAEC/w==","metadata":{"Origin":"billing","attempt":3,"ok":true,"ratio":100.0,"when":"2026-01-02T03:04:05.678\u002B00:00","nested":{"k":"v"}},"receivedAt":"<time>","status":3,"lastError":"boom","retryCount":1,"recoveryDisposition":0,"lastAttemptAt":"<time>","tenantId":"__untenanted__"}""");

		var failed = (await _store.GetAllTenantsFailedEntriesAsync(5, DateTimeOffset.UtcNow.AddMinutes(1), 10, CancellationToken.None)).ToList();
		failed.Count.ShouldBe(1);
		failed[0].MessageId.ShouldBe("failed");
		failed[0].LastError.ShouldBe("boom");
		failed[0].RetryCount.ShouldBe(1);
		failed[0].Payload.ShouldBe(Payload);
		(await _store.GetAllTenantsFailedEntriesAsync(1, null, 10, CancellationToken.None)).ShouldBeEmpty("an entry at the retry limit is not offered");
		(await _store.GetAllTenantsFailedEntriesAsync(5, DateTimeOffset.UtcNow.AddHours(-1), 10, CancellationToken.None)).ShouldBeEmpty("an entry attempted after the cutoff is not offered");

		var all = (await _store.GetAllTenantsEntriesAsync(CancellationToken.None)).ToList();
		all.Count.ShouldBe(1);
		all[0].MessageId.ShouldBe("failed");
		all[0].Status.ShouldBe(InboxStatus.Failed);
	}

	private static Dictionary<string, object> Metadata() => new(StringComparer.Ordinal)
	{
		["Origin"] = "billing",
		["attempt"] = 3,
		["ok"] = true,
		["ratio"] = 100d,
		["when"] = At,
		["nested"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["k"] = "v" },
	};

	private static string Normalize(string json) =>
		MillisecondsPattern().Replace(TokenPattern().Replace(TimePattern().Replace(json, "\"<time>\""), "\"leaseToken\":\"<token>\""), "\"leaseExpiresAt\":<ms>")
			.Replace("\"when\":\"<time>\"", "\"when\":\"2026-01-02T03:04:05.678+00:00\"", StringComparison.Ordinal);

	private static string SortedFields(string normalized) =>
		string.Join(",", normalized.Trim('{', '}').Split(',').Select(static field => field.Replace("\":", ":", StringComparison.Ordinal).TrimStart('"')).Order(StringComparer.Ordinal));

	[GeneratedRegex("\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?\\+00:00\"")]
	private static partial Regex TimePattern();

	[GeneratedRegex("\"leaseToken\":\"[0-9a-f]{32}\"")]
	private static partial Regex TokenPattern();

	[GeneratedRegex("\"leaseExpiresAt\":\\d+")]
	private static partial Regex MillisecondsPattern();

	// The stored bytes of the entry for one message, read below the client's document serializer. The document is
	// found by its identifier, which carries the message id, so an entry stored without its fields is still found.
	private async Task<string> SourceAsync(string messageId)
	{
		var search = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.GET,
			$"/{_index}/_search?size=100&filter_path=hits.hits._id",
			CancellationToken.None);
		search.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(search.ApiCallDetails.DebugInformation);
		using var document = System.Text.Json.JsonDocument.Parse(search.Body);
		var id = document.RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.Select(static hit => hit.GetProperty("_id").GetString()!)
			.Single(candidate => candidate.Contains(messageId, StringComparison.Ordinal));
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.GET,
			$"/{_index}/_source/{Uri.EscapeDataString(id)}",
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		return response.Body;
	}
}
