// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Dispatch;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Conformance;

/// <summary>
/// Pins the stored JSON of every document shape the Elasticsearch outbox store writes, and the failed-message
/// read's retry-count bound, against a real Elasticsearch. Each shape is pinned twice: through a client the
/// application built with default settings, and through the client the package's own registration builds. The
/// two must store the same bytes.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed partial class OutboxStoredDocumentShould : IAsyncDisposable
{
	private const string Common =
		"""{"id":"<id>","messageType":"OrderPlaced","payloadBase64":"AAEC/w==","destination":"orders","createdAt":"<time>","status":0,"priority":0,"retryCount":0,"correlationId":"corr-1","causationId":"cause-1","tenantId":"tenant-a","partitionKey":"p-1","groupKey":"g-1","sequenceNumber":7,"isMultiTransport":false,"headers":{"Origin":"billing","attempt":3,"ok":true,"ratio":100.0,"ref":"0f8fad5b-d9cb-469f-a165-70867728950e","nested":{"k":"v"},"list":["a","b"]}}""";

	private static readonly byte[] Payload = [0, 1, 2, 255];

	private readonly Uri _node;
	private readonly ElasticsearchClient _client;
	private readonly string _index = "outboxshape-" + Guid.NewGuid().ToString("N");
	private ServiceProvider? _provider;

	public OutboxStoredDocumentShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_node = new Uri(fixture.ConnectionString);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(_node).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	public async ValueTask DisposeAsync()
	{
		if (_provider is not null)
		{
			await _provider.DisposeAsync().ConfigureAwait(false);
		}

		_ = await _client.Indices.DeleteAsync(_index, CancellationToken.None).ConfigureAwait(false);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreAStagedMessage_WithTheSameFieldsAndFormats(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("staged"), CancellationToken.None);

		(await SourceAsync("staged")).ShouldBe(Expected("staged"));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreAScheduledMessage_WithItsScheduleInPlace(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		var message = Message("scheduled");
		message.ScheduledAt = DateTimeOffset.UtcNow.AddHours(1);
		await store.StageMessageAsync(message, CancellationToken.None);

		(await SourceAsync("scheduled")).ShouldBe(
			Expected("scheduled").Replace(""","headers":""", ""","scheduledAt":"<time>","headers":""", StringComparison.Ordinal));

		var read = (await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.UtcNow.AddHours(2), 10, CancellationToken.None)).ToList();
		read.Count.ShouldBe(1);
		read[0].Id.ShouldBe("scheduled");
		read[0].Payload.ShouldBe(Payload);
		(await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.UtcNow, 10, CancellationToken.None)).ShouldBeEmpty("it is not due yet");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreAClaimedMessage_WithItsLeaseAppended(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("claimed"), CancellationToken.None);
		var claimed = (await store.GetUnsentMessagesAsync(10, CancellationToken.None)).ToList();
		claimed.Count.ShouldBe(1);
		claimed[0].Payload.ShouldBe(Payload);
		string.Join(",", claimed[0].Headers.Select(static pair => $"{pair.Key}:{pair.Value.GetType().Name}:{pair.Value}")).ShouldBe(
			"""Origin:JsonElement:billing,attempt:JsonElement:3,ok:JsonElement:True,ratio:JsonElement:100.0,ref:JsonElement:0f8fad5b-d9cb-469f-a165-70867728950e,nested:JsonElement:{"k":"v"},list:JsonElement:["a","b"]""");

		(await SourceAsync("claimed")).ShouldBe(Appended("claimed", ""","leaseExpiresAt":"<instant>","leasedBy":"<claim>"}"""));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreASentMessage_RewrittenWhole(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("sent"), CancellationToken.None);
		await store.MarkSentAsync("sent", CancellationToken.None);

		(await SourceAsync("sent")).ShouldBe(
			Expected("sent")
				.Replace("\"status\":0", "\"status\":2", StringComparison.Ordinal)
				.Replace(""","headers":""", ""","sentAt":"<time>","headers":""", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreAFailedMessage_WithTheFailureAppended(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("failed"), CancellationToken.None);
		await store.MarkFailedAsync("failed", "boom", 2, CancellationToken.None);

		(await SourceAsync("failed")).ShouldBe(
			Appended("failed", ""","lastError":"boom","lastAttemptAt":"<instant>","nextAttemptAt":"<instant>"}""")
				.Replace("\"status\":0", "\"status\":3", StringComparison.Ordinal)
				.Replace("\"retryCount\":0", "\"retryCount\":2", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreADeadLetteredMessage_WithTheReasonAppended(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("dead"), CancellationToken.None);
		(await store.MarkDeadLetteredAsync("dead", "poison", 4, CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.Applied);

		(await SourceAsync("dead")).ShouldBe(
			Appended("dead", ""","lastError":"poison","lastAttemptAt":"<instant>"}""")
				.Replace("\"status\":0", "\"status\":5", StringComparison.Ordinal)
				.Replace("\"retryCount\":0", "\"retryCount\":4", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StoreClaimScopedCompletions_WithTheirFieldsAppended(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		foreach (var id in (string[])["c-sent", "c-failed", "c-backoff", "c-dead"])
		{
			await store.StageMessageAsync(Message(id), CancellationToken.None);
		}

		var claims = (await store.GetUnsentMessagesAsync(10, CancellationToken.None)).ToDictionary(static m => m.Id, static m => m.DispatcherId!, StringComparer.Ordinal);
		claims.Count.ShouldBe(4);

		(await store.MarkSentAsync("c-sent", "another-claim", CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.ClaimLost);
		(await store.MarkSentAsync("c-sent", claims["c-sent"], CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.Applied);
		(await store.MarkFailedAsync("c-failed", "boom", 1, claims["c-failed"], CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.Applied);
		(await store.MarkFailedWithBackoffAsync("c-backoff", "boom", 2, DateTimeOffset.UtcNow.AddMinutes(10), claims["c-backoff"], CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.Applied);
		(await store.MarkDeadLetteredAsync("c-dead", "poison", 3, claims["c-dead"], CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.Applied);

		(await SourceAsync("c-sent")).ShouldBe(
			Appended("c-sent", ""","sentAt":"<time>"}""").Replace("\"status\":0", "\"status\":2", StringComparison.Ordinal));
		(await SourceAsync("c-failed")).ShouldBe(
			Appended("c-failed", ""","lastError":"boom","lastAttemptAt":"<instant>","nextAttemptAt":"<instant>"}""")
				.Replace("\"status\":0", "\"status\":3", StringComparison.Ordinal)
				.Replace("\"retryCount\":0", "\"retryCount\":1", StringComparison.Ordinal));
		(await SourceAsync("c-backoff")).ShouldBe(
			Appended("c-backoff", ""","lastError":"boom","lastAttemptAt":"<instant>","nextAttemptAt":"<instant>"}""")
				.Replace("\"status\":0", "\"status\":3", StringComparison.Ordinal)
				.Replace("\"retryCount\":0", "\"retryCount\":2", StringComparison.Ordinal));
		(await SourceAsync("c-dead")).ShouldBe(
			Appended("c-dead", ""","lastError":"poison","lastAttemptAt":"<instant>"}""")
				.Replace("\"status\":0", "\"status\":5", StringComparison.Ordinal)
				.Replace("\"retryCount\":0", "\"retryCount\":3", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task OfferAFailedMessage_OnlyBelowTheRetryLimit(bool packageBuiltClient)
	{
		var store = Store(packageBuiltClient);
		await store.StageMessageAsync(Message("failed"), CancellationToken.None);
		await store.MarkFailedAsync("failed", "boom", 2, CancellationToken.None);

		var offered = (await store.GetAllTenantsFailedMessagesAsync(3, null, 10, CancellationToken.None)).ToList();
		offered.Count.ShouldBe(1, "a message that failed twice is below a limit of three");
		offered[0].Id.ShouldBe("failed");
		offered[0].LastError.ShouldBe("boom");
		offered[0].RetryCount.ShouldBe(2);
		offered[0].Payload.ShouldBe(Payload);

		(await store.GetAllTenantsFailedMessagesAsync(2, null, 10, CancellationToken.None)).ShouldBeEmpty("the bound is exclusive: two is not below two");
		(await store.GetAllTenantsFailedMessagesAsync(10, null, 10, CancellationToken.None)).Count().ShouldBe(1, "the bound is compared as a number: two is below ten");
		(await store.GetAllTenantsFailedMessagesAsync(10, DateTimeOffset.UtcNow.AddHours(1), 10, CancellationToken.None)).Count().ShouldBe(1, "it was last attempted before the cutoff");
		(await store.GetAllTenantsFailedMessagesAsync(10, DateTimeOffset.UtcNow.AddHours(-1), 10, CancellationToken.None)).ShouldBeEmpty("it was last attempted after the cutoff");
	}

	// The default client is the one an application builds without knowing about this package. The other is what
	// the package's own registration builds for a node address.
	private ElasticsearchOutboxStore Store(bool packageBuiltClient)
	{
		if (!packageBuiltClient)
		{
			return new ElasticsearchOutboxStore(
				_client,
				Options.Create(new ElasticsearchOutboxOptions { IndexName = _index, RefreshPolicy = ElasticsearchRefreshPolicy.Immediate }),
				NullLogger<ElasticsearchOutboxStore>.Instance);
		}

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(builder => builder.AddOutbox(outbox => outbox.UseElasticSearch(elastic => elastic.NodeUri(_node).IndexName(_index))));
		_ = services.Configure<ElasticsearchOutboxOptions>(static options => options.RefreshPolicy = ElasticsearchRefreshPolicy.Immediate);
		_provider = services.BuildServiceProvider();
		return _provider.GetRequiredService<ElasticsearchOutboxStore>();
	}

	private async Task<string> SourceAsync(string id)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.GET,
			$"/{_index}/_source/{id}",
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		var masked = InstantPattern().Replace(TimePattern().Replace(response.Body, "\"<time>\""), "\"<instant>\"");
		return ClaimPattern().Replace(masked, "\"leasedBy\":\"<claim>\"");
	}

	private static string Expected(string id) => Common.Replace("<id>", id, StringComparison.Ordinal);

	// What a scripted update leaves: the staged document with the fields the script set added at the end.
	private static string Appended(string id, string tail) => Expected(id)[..^1] + tail;

	private static OutboundMessage Message(string id) => new("OrderPlaced", Payload, "orders", new Dictionary<string, object>(StringComparer.Ordinal)
	{
		["Origin"] = "billing",
		["attempt"] = 3,
		["ok"] = true,
		["ratio"] = 100d,
		["ref"] = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
		["nested"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["k"] = "v" },
		["list"] = new List<object> { "a", "b" },
	})
	{
		Id = id,
		TenantId = "tenant-a",
		CorrelationId = "corr-1",
		CausationId = "cause-1",
		PartitionKey = "p-1",
		GroupKey = "g-1",
		SequenceNumber = 7,
	};

	// An instant this process wrote into the document, which the serializer renders with an offset.
	[GeneratedRegex("\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?\\+00:00\"")]
	private static partial Regex TimePattern();

	// An instant a script stamped from the node's clock, which the node renders in its own form.
	[GeneratedRegex("\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,9})?Z\"")]
	private static partial Regex InstantPattern();

	[GeneratedRegex("\"leasedBy\":\"[^\"]+\"")]
	private static partial Regex ClaimPattern();
}
