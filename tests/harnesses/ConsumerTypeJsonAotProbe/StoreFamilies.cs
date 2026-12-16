// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Serialization;
using Elastic.Transport;

using Excalibur.Dispatch;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConsumerTypeJsonAotProbe;

/// <summary>
/// The Elasticsearch inbox and outbox stores: one mode for the inbox, and one per way an outbox client is built.
/// </summary>
/// <remarks>
/// As everywhere in this probe, no framework document type or property is named here. The stores are driven through
/// their public members and what they stored is read over plain HTTP.
/// </remarks>
internal static partial class Probe
{
	// A client built with default settings, whose source serializer reflects.
	private static Task InboxAsync()
	{
		var (client, http, prefix) = Elastic();
		return InboxFamilyAsync(client, http, prefix + "-inbox");
	}

	// A client built the way a Native AOT application builds its own: its source serializer knows the application's
	// types and nothing else, and refuses every other type. The inbox must not depend on it.
	private static Task InboxStrictAsync()
	{
		var (_, http, prefix) = Elastic();
		var client = new ElasticsearchClient(new ElasticsearchClientSettings(
			new SingleNodePool(http.BaseAddress!),
			sourceSerializer: (_, settings) => new DefaultSourceSerializer(settings, ProbeJson.Default)));
		return InboxFamilyAsync(client, http, prefix + "-inboxstrict");
	}

	private static async Task InboxFamilyAsync(ElasticsearchClient client, HttpClient http, string index)
	{
		using var httpScope = http;
		var options = Options.Create(new ElasticsearchInboxOptions { IndexName = index, RefreshPolicy = Excalibur.Data.ElasticSearch.Persistence.ElasticsearchRefreshPolicy.Immediate });
		var store = new ElasticsearchInboxStore(client, options, new ConsoleLog<ElasticsearchInboxStore>(), UntenantedContext.Instance);
		const string Handler = "ProbeHandler";
		byte[] payload = [0, 1, 2, 255];

		// 1. An entry with a payload and metadata.
		await StepAsync("inbox create", async () =>
			_ = await store.CreateEntryAsync("mone", Handler, "OrderPlaced", payload, new Dictionary<string, object>(StringComparer.Ordinal) { ["origin"] = "billing", ["attempt"] = 3 }, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
		var created = await ByIdTokenAsync(http, index, "mone").ConfigureAwait(false);
		Classify("inbox entry (create)", created, "messageId", "handlerType", "messageType", "payloadBase64", "metadata", "receivedAt", "status", "tenantId");
		Soft(created is { } staged && staged.GetProperty("tenantId").GetString() == KeyedTenantPartition.Untenanted.TenantId,
			"inbox staging stamps the canonical untenanted partition");
		Soft(
			created is { } c && c.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
				&& metadata.TryGetProperty("origin", out var origin) && origin.GetString() == "billing" && metadata.TryGetProperty("attempt", out var attempt) && attempt.GetInt32() == 3,
			"inbox entry metadata stored with its entries: " + Raw(created));
		await StepAsync("inbox entry read", async () =>
		{
			var entry = await store.GetEntryAsync("mone", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(
				entry is not null && entry.MessageId == "mone" && entry.MessageType == "OrderPlaced" && entry.Payload.AsSpan().SequenceEqual(payload)
					&& entry.Metadata.ContainsKey("origin") && entry.TenantId == KeyedTenantPartition.Untenanted.TenantId,
				$"the framework's read returns the entry with its fields: id={entry?.MessageId} type={entry?.MessageType} payload={entry?.Payload.Length} metadata={entry?.Metadata.Count}");
		}).ConfigureAwait(false);

		// 2. The processed mark, which is what deduplication reads.
		await StepAsync("inbox mark processed", async () =>
		{
			await store.MarkProcessedAsync("mone", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(await store.IsProcessedAsync("mone", Handler, CancellationToken.None).ConfigureAwait(false), "a processed entry reads back as processed");
		}).ConfigureAwait(false);
		Classify("inbox entry (after mark processed)", await ByIdTokenAsync(http, index, "mone").ConfigureAwait(false), "messageId", "handlerType", "payloadBase64", "status", "processedAt");

		// 3. First-writer-wins processed mark.
		await StepAsync("inbox try mark processed", async () =>
		{
			Soft(await store.TryMarkAsProcessedAsync("mtwo", Handler, CancellationToken.None).ConfigureAwait(false), "the first processed mark wins");
			Soft(!await store.TryMarkAsProcessedAsync("mtwo", Handler, CancellationToken.None).ConfigureAwait(false), "the second processed mark is a duplicate");
			Soft(await store.IsProcessedAsync("mtwo", Handler, CancellationToken.None).ConfigureAwait(false), "a first-writer processed mark reads back as processed");
		}).ConfigureAwait(false);
		Classify("inbox entry (try mark processed)", await ByIdTokenAsync(http, index, "mtwo").ConfigureAwait(false), "messageId", "handlerType", "messageType", "status", "processedAt", "receivedAt", "tenantId");
		Soft((await store.GetEntryAsync("mtwo", Handler, CancellationToken.None).ConfigureAwait(false))?.TenantId == KeyedTenantPartition.Untenanted.TenantId,
			"first-writer processed creation stamps the canonical untenanted partition");

		// 4. A claim, and its release.
		await StepAsync("inbox claim", async () =>
		{
			Soft(await store.TryClaimAsync("mthree", Handler, CancellationToken.None).ConfigureAwait(false), "the first claim wins");
			Soft(!await store.TryClaimAsync("mthree", Handler, CancellationToken.None).ConfigureAwait(false), "the second claim is refused");
		}).ConfigureAwait(false);
		Classify("inbox entry (claim)", await ByIdTokenAsync(http, index, "mthree").ConfigureAwait(false), "messageId", "handlerType", "messageType", "status", "receivedAt", "tenantId");
		Soft((await store.GetEntryAsync("mthree", Handler, CancellationToken.None).ConfigureAwait(false))?.TenantId == KeyedTenantPartition.Untenanted.TenantId,
			"claim creation stamps the canonical untenanted partition");
		await StepAsync("inbox release", async () =>
		{
			var before = await CountOrZeroAsync(http, index).ConfigureAwait(false);
			await store.ReleaseAsync("mthree", Handler, CancellationToken.None).ConfigureAwait(false);
			await RefreshIndexAsync(http, index).ConfigureAwait(false);
			Soft(await CountOrZeroAsync(http, index).ConfigureAwait(false) == before - 1, "releasing a claim removes its entry");
			Soft(await store.TryClaimAsync("mthree", Handler, CancellationToken.None).ConfigureAwait(false), "a released entry can be claimed again");
		}).ConfigureAwait(false);

		// 5. A lease, created by a scripted upsert, and its completion.
		LeaseToken? lease = null;
		await StepAsync("inbox lease", async () =>
		{
			lease = await store.TryAcquireLeaseAsync("mfour", Handler, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
			Soft(lease is not null, "a lease is acquired on a new entry");
			Soft(await store.TryAcquireLeaseAsync("mfour", Handler, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false) is null, "a live lease refuses a second holder");
		}).ConfigureAwait(false);
		Classify("inbox entry (lease upsert)", await ByIdTokenAsync(http, index, "mfour").ConfigureAwait(false), "messageId", "handlerType", "messageType", "status", "receivedAt", "leaseExpiresAt", "leaseToken", "tenantId");
		Soft((await store.GetEntryAsync("mfour", Handler, CancellationToken.None).ConfigureAwait(false))?.TenantId == KeyedTenantPartition.Untenanted.TenantId,
			"missing-entry lease creation stamps the canonical untenanted partition");
		await StepAsync("inbox lease complete", async () =>
		{
			Soft(lease is { } held && await store.CompleteAsync("mfour", Handler, held, CancellationToken.None).ConfigureAwait(false), "the lease holder completes the entry");
			Soft(await store.IsProcessedAsync("mfour", Handler, CancellationToken.None).ConfigureAwait(false), "a completed lease reads back as processed");
		}).ConfigureAwait(false);

		// 6. A failure, which rewrites the whole document from what was read.
		await StepAsync("inbox mark failed", async () =>
		{
			_ = await store.CreateEntryAsync("mfive", Handler, "OrderPlaced", payload, new Dictionary<string, object>(StringComparer.Ordinal) { ["origin"] = "billing" }, CancellationToken.None).ConfigureAwait(false);
			var outcome = await store.MarkFailedAsync("mfive", Handler, "boom", CancellationToken.None).ConfigureAwait(false);
			Soft(outcome == InboxMarkFailedOutcome.Applied, "the failure mark is applied: " + outcome);
		}).ConfigureAwait(false);
		Classify("inbox entry (after mark failed)", await ByIdTokenAsync(http, index, "mfive").ConfigureAwait(false), "messageId", "handlerType", "messageType", "payloadBase64", "metadata", "status", "lastError", "retryCount", "lastAttemptAt");

		// 7. The searches, counts and retention delete.
		await StepAsync("inbox failed read", async () =>
		{
			var failed = (await store.GetAllTenantsFailedEntriesAsync(5, null, 10, CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(failed.Count == 1 && failed[0].MessageId == "mfive" && failed[0].LastError == "boom"
				&& failed[0].Payload.AsSpan().SequenceEqual(payload) && failed[0].TenantId == KeyedTenantPartition.Untenanted.TenantId,
				"the failed-entry read returns the failed entry with its fields and partition, found " + failed.Count);
		}).ConfigureAwait(false);
		await StepAsync("inbox all read", async () =>
		{
			var all = (await store.GetAllTenantsEntriesAsync(CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(all.Count == 5 && all.All(static e => e.MessageId.StartsWith('m')), "the all-entries read returns every entry with its id, found " + all.Count);
		}).ConfigureAwait(false);
		await StepAsync("inbox statistics", async () =>
		{
			var stats = await store.GetAllTenantsStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
			Soft(stats is { TotalEntries: 5, ProcessedEntries: 3, FailedEntries: 1, PendingEntries: 1 }, $"statistics: total={stats.TotalEntries} processed={stats.ProcessedEntries} failed={stats.FailedEntries} pending={stats.PendingEntries}");
		}).ConfigureAwait(false);
		await StepAsync("inbox cleanup", async () =>
		{
			var deleted = await store.CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None).ConfigureAwait(false);
			await RefreshIndexAsync(http, index).ConfigureAwait(false);
			Soft(deleted == 3 && await CountOrZeroAsync(http, index).ConfigureAwait(false) == 2, "cleanup deletes the processed entries and nothing else, deleted " + deleted);
		}).ConfigureAwait(false);

		// 8. A metadata value nothing covers is refused by name, or stored whole. Never stored without it.
		string? refusal = null;
		try
		{
			_ = await store.CreateEntryAsync("msix", Handler, "OrderPlaced", payload, new Dictionary<string, object>(StringComparer.Ordinal) { ["order"] = new UncoveredOrder { Reference = "u-1", Lines = 4 } }, CancellationToken.None).ConfigureAwait(false);
		}
		catch (NotSupportedException ex)
		{
			refusal = ex.Message;
		}

		var uncovered = await ByIdTokenAsync(http, index, "msix").ConfigureAwait(false);
		Soft(
			refusal is not null
				? refusal.Contains(nameof(UncoveredOrder), StringComparison.Ordinal) && uncovered is null
				: uncovered is { } u && u.TryGetProperty("metadata", out var kept) && kept.TryGetProperty("order", out var order) && order.TryGetProperty("reference", out _),
			"an uncovered metadata value is refused by name and nothing is stored, or it is stored whole: " + (refusal ?? Raw(uncovered)));

		// 9. Two entries whose metadata gives one name two shapes. Both are stored, and both are read back whole.
		await StepAsync("inbox conflicting metadata shapes", async () =>
		{
			_ = await store.CreateEntryAsync("mseven", Handler, "OrderPlaced", payload, new Dictionary<string, object>(StringComparer.Ordinal) { ["shape"] = 7L }, CancellationToken.None).ConfigureAwait(false);
			_ = await store.CreateEntryAsync("meight", Handler, "OrderPlaced", payload, new Dictionary<string, object>(StringComparer.Ordinal) { ["shape"] = "seven" }, CancellationToken.None).ConfigureAwait(false);
			var number = await store.GetEntryAsync("mseven", Handler, CancellationToken.None).ConfigureAwait(false);
			var text = await store.GetEntryAsync("meight", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(
				number?.Metadata["shape"] is JsonElement { ValueKind: JsonValueKind.Number } n && n.GetInt64() == 7
					&& text?.Metadata["shape"] is JsonElement { ValueKind: JsonValueKind.String } t && t.GetString() == "seven",
				$"two entries giving one metadata name two shapes are both stored and read back: number={number?.Metadata.Count} text={text?.Metadata.Count}");
		}).ConfigureAwait(false);

		// 10. A processing mark reads the entry; another writer marks it processed; the mark's write is then sent.
		// The entry stays processed.
		await StepAsync("inbox processed is terminal", async () =>
		{
			var marker = new ElasticsearchInboxStore(
				BeforeFirstWrite(http.BaseAddress!, () => store.MarkProcessedAsync("mseven", Handler, CancellationToken.None).AsTask()),
				options,
				new ConsoleLog<ElasticsearchInboxStore>(),
				UntenantedContext.Instance);
			await marker.MarkProcessingAsync("mseven", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(
				await store.IsProcessedAsync("mseven", Handler, CancellationToken.None).ConfigureAwait(false),
				"an entry marked processed between a processing mark's read and its write stays processed");
		}).ConfigureAwait(false);

		// 11. A named tenant must survive staging and estate-wide inventory before any lease is acquired.
		await StepAsync("inbox staged tenant survives retry admission", async () =>
		{
			const string Tenant = "native-inbox-tenant";
			var tenantStore = new ElasticsearchInboxStore(client, options, new ConsoleLog<ElasticsearchInboxStore>(),
				new InboxProbeTenantContext(Tenant));
			var entry = await tenantStore.CreateEntryAsync("mtenant", Handler, "OrderPlaced", payload,
				new Dictionary<string, object>(StringComparer.Ordinal) { ["origin"] = "tenant-billing" }, CancellationToken.None).ConfigureAwait(false);
			Soft(entry.TenantId == Tenant, "the returned staged entry carries the named tenant");
			Soft(await tenantStore.MarkFailedAsync("mtenant", Handler, "before lease", CancellationToken.None).ConfigureAwait(false)
				== InboxMarkFailedOutcome.Applied, "the staged tenant entry can fail before leasing");
			var failed = (await store.GetAllTenantsFailedEntriesAsync(5, null, 100, CancellationToken.None).ConfigureAwait(false))
				.SingleOrDefault(candidate => candidate.MessageId == "mtenant");
			Soft(failed is not null && failed.TenantId == Tenant && failed.Payload.AsSpan().SequenceEqual(payload),
				"estate-wide retry inventory preserves the originating tenant and message");
			Soft(await store.GetEntryAsync("mtenant", Handler, CancellationToken.None).ConfigureAwait(false) is null,
				"the named tenant entry does not occupy the untenanted key");
			var term = await tenantStore.TryAcquireLeaseAsync("mtenant", Handler, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
			Soft(term is not null, "a failed named tenant entry is readmitted");
			var readmitted = await tenantStore.GetEntryAsync("mtenant", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(readmitted is not null && readmitted.TenantId == Tenant && readmitted.Payload.AsSpan().SequenceEqual(payload),
				"lease readmission preserves the staged tenant and payload");
			var absentTerm = await tenantStore.TryAcquireLeaseAsync("mtenantlease", Handler, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
			var absentEntry = await tenantStore.GetEntryAsync("mtenantlease", Handler, CancellationToken.None).ConfigureAwait(false);
			Soft(absentTerm is not null && absentEntry?.TenantId == Tenant, "missing-entry lease upsert stamps the named tenant");
		}).ConfigureAwait(false);

		// 12. Identity-only creations carry the same tenant identity as staged payload-bearing entries.
		await StepAsync("inbox identity-only creations retain tenant", async () =>
		{
			const string Tenant = "native-inbox-identity-tenant";
			var tenantStore = new ElasticsearchInboxStore(client, options, new ConsoleLog<ElasticsearchInboxStore>(),
				new InboxProbeTenantContext(Tenant));
			Soft(await tenantStore.TryClaimAsync("mtenantclaim", Handler, CancellationToken.None).ConfigureAwait(false),
				"the named tenant identity-only claim wins");
			Soft(!await tenantStore.TryClaimAsync("mtenantclaim", Handler, CancellationToken.None).ConfigureAwait(false),
				"the named tenant duplicate claim is refused");
			Soft((await tenantStore.GetEntryAsync("mtenantclaim", Handler, CancellationToken.None).ConfigureAwait(false))?.TenantId == Tenant,
				"identity-only claim creation stamps the named tenant");
			Soft(await tenantStore.MarkFailedAsync("mtenantclaim", Handler, "claim failed", CancellationToken.None).ConfigureAwait(false)
				== InboxMarkFailedOutcome.Applied, "the named tenant claim transitions to failed");
			var failed = (await store.GetAllTenantsFailedEntriesAsync(5, null, 100, CancellationToken.None).ConfigureAwait(false))
				.SingleOrDefault(candidate => candidate.MessageId == "mtenantclaim");
			Soft(failed?.TenantId == Tenant, "estate-wide failed-claim inventory preserves the originating tenant");
			Soft(await tenantStore.TryMarkAsProcessedAsync("mtenantprocessed", Handler, CancellationToken.None).ConfigureAwait(false),
				"the named tenant first-writer processed creation wins");
			Soft(!await tenantStore.TryMarkAsProcessedAsync("mtenantprocessed", Handler, CancellationToken.None).ConfigureAwait(false),
				"the named tenant duplicate processed creation is refused");
			var processed = (await store.GetAllTenantsEntriesAsync(CancellationToken.None).ConfigureAwait(false))
				.SingleOrDefault(candidate => candidate.MessageId == "mtenantprocessed");
			Soft(processed?.TenantId == Tenant && processed.Status == InboxStatus.Processed,
				"estate-wide processed inventory preserves the originating tenant");
		}).ConfigureAwait(false);
	}

	private sealed class InboxProbeTenantContext(string tenantId) : ITenantContext
	{
		public string TenantId => tenantId;
		public bool HasTenant => true;
	}

	// A client that runs the other writer to completion immediately before its first request that writes a document
	// is sent, and never again: what its owner read was read before the other writer acted, and its write arrives after.
	private static ElasticsearchClient BeforeFirstWrite(Uri node, Func<Task> other) =>
		new(new ElasticsearchClientSettings(new SingleNodePool(node), new HttpRequestInvoker((inner, _) => new BeforeFirstWriteHandler(inner, other))));

	private sealed class BeforeFirstWriteHandler(HttpMessageHandler inner, Func<Task> other) : DelegatingHandler(inner)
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

	// The owned-client outbox family lives in StoreFamilies.OutboxOwnedClient.cs and registers itself
	// here. The configuration that must not reference the package's own outbox registration excludes
	// that whole file from the compilation, so this stays null there and nothing in this file names the
	// registration -- the executable carries no reference for the trimmer to follow, which is the same
	// exclusion the conditional gave, one step earlier in the build.
#pragma warning disable CS0649 // Assigned only by the configuration that compiles the initializer file.
	private static Func<Task>? _ownedClientOutbox;
#pragma warning restore CS0649


	// The store is handed a client the consumer built, which knows nothing about the outbox document. This shape
	// discriminates only in an executable that never references the package's registration (published with
	// -p:ProbeWithoutOutboxRegistration=true, which Run-Local.sh does as its second publish): anything that names the
	// document's generated metadata keeps the document's members alive for every other path in the same executable, so
	// a store that still left its document to the client's reflection would pass here beside the registration.
	private static async Task OutboxSharedAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		var index = prefix + "-outboxshared";
		await using var store = new ElasticsearchOutboxStore(
			client,
			Options.Create(new ElasticsearchOutboxOptions { IndexName = index, RefreshPolicy = Excalibur.Data.ElasticSearch.Persistence.ElasticsearchRefreshPolicy.Immediate }),
			new ConsoleLog<ElasticsearchOutboxStore>());
		await OutboxFamilyAsync("consumer client", store, http, index).ConfigureAwait(false);
	}

	private static async Task OutboxFamilyAsync(string shape, ElasticsearchOutboxStore store, HttpClient http, string index)
	{
		byte[] payload = [0, 1, 2, 255];
		OutboundMessage Message(string id) => new("OrderPlaced", payload, "orders", new Dictionary<string, object>(StringComparer.Ordinal) { ["origin"] = "billing", ["attempt"] = 3 })
		{
			Id = id,
			TenantId = "tenant-a",
			CorrelationId = "corr-1",
			CausationId = "cause-1",
			PartitionKey = "p-1",
			GroupKey = "g-1",
			SequenceNumber = 7,
		};

		async Task RefreshAsync()
		{
			using var response = await http.PostAsync(new Uri($"/{index}/_refresh", UriKind.Relative), null).ConfigureAwait(false);
		}

		// 1. A staged message.
		await StepAsync($"outbox stage ({shape})", () => store.StageMessageAsync(Message("o-1"), CancellationToken.None).AsTask()).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		var staged = await SourceOrNullAsync(http, $"/{index}/_source/o-1").ConfigureAwait(false);
		Classify($"outbox message ({shape}, stage)", staged, "id", "messageType", "payloadBase64", "destination", "createdAt", "status", "tenantId", "correlationId", "causationId", "partitionKey", "groupKey", "sequenceNumber", "headers");
		Soft(
			staged is { } s && s.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object
				&& headers.TryGetProperty("origin", out var origin) && origin.GetString() == "billing" && headers.TryGetProperty("attempt", out var attempt) && attempt.GetInt32() == 3,
			$"outbox message headers stored with their entries ({shape}): " + Raw(staged));

		// 2. The claim read, which is a search followed by a conditional write per message.
		await StepAsync($"outbox claim read ({shape})", async () =>
		{
			var unsent = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(
				unsent.Count == 1 && unsent[0].Id == "o-1" && unsent[0].Payload.AsSpan().SequenceEqual(payload) && unsent[0].Destination == "orders" && unsent[0].TenantId == "tenant-a"
					&& unsent[0].SequenceNumber == 7 && unsent[0].Headers.ContainsKey("origin"),
				$"the claim read returns the staged message with its fields ({shape}), found " + unsent.Count);
		}).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		Classify($"outbox message ({shape}, after claim)", await SourceOrNullAsync(http, $"/{index}/_source/o-1").ConfigureAwait(false), "id", "messageType", "payloadBase64", "destination", "tenantId", "sequenceNumber", "headers", "leaseExpiresAt", "leasedBy");

		// 3. The sent mark, which rewrites the whole document from what was read.
		await StepAsync($"outbox mark sent ({shape})", () => store.MarkSentAsync("o-1", CancellationToken.None).AsTask()).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		Classify($"outbox message ({shape}, after mark sent)", await SourceOrNullAsync(http, $"/{index}/_source/o-1").ConfigureAwait(false), "id", "messageType", "payloadBase64", "destination", "tenantId", "sequenceNumber", "headers", "status", "sentAt");

		// 4. A failure.
		await StepAsync($"outbox mark failed ({shape})", async () =>
		{
			await store.StageMessageAsync(Message("o-2"), CancellationToken.None).ConfigureAwait(false);
			await store.MarkFailedAsync("o-2", "boom", 1, CancellationToken.None).ConfigureAwait(false);
		}).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		Classify($"outbox message ({shape}, after mark failed)", await SourceOrNullAsync(http, $"/{index}/_source/o-2").ConfigureAwait(false), "id", "messageType", "payloadBase64", "destination", "tenantId", "headers", "status", "lastError", "retryCount", "lastAttemptAt");

		// 5. The reads, counts and retention delete.
		await StepAsync($"outbox failed read ({shape})", async () =>
		{
			var failed = (await store.GetAllTenantsFailedMessagesAsync(5, null, 10, CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(failed.Count == 1 && failed[0].Id == "o-2" && failed[0].LastError == "boom" && failed[0].Payload.AsSpan().SequenceEqual(payload), $"the failed-message read returns the failed message with its fields ({shape}), found " + failed.Count);
		}).ConfigureAwait(false);
		await StepAsync($"outbox statistics ({shape})", async () =>
		{
			var stats = await store.GetAllTenantsStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
			Soft(stats is { SentMessageCount: 1, FailedMessageCount: 1 }, $"statistics ({shape}): sent={stats.SentMessageCount} failed={stats.FailedMessageCount} staged={stats.StagedMessageCount}");
		}).ConfigureAwait(false);
		await StepAsync($"outbox cleanup ({shape})", async () =>
		{
			var deleted = await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow.AddHours(1), 100, CancellationToken.None).ConfigureAwait(false);
			await RefreshAsync().ConfigureAwait(false);
			Soft(deleted == 1 && await CountOrZeroAsync(http, index).ConfigureAwait(false) == 1, $"cleanup deletes the sent message and nothing else ({shape}), deleted " + deleted);
		}).ConfigureAwait(false);

		Task<JsonElement?> StoredAsync(string id) => SourceOrNullAsync(http, $"/{index}/_source/{id}");

		// 6. A scheduled message, and the read that finds it. It is due in an hour, so the claim read below leaves it.
		await StepAsync($"outbox scheduled read ({shape})", async () =>
		{
			var later = Message("o-3");
			later.ScheduledAt = DateTimeOffset.UtcNow.AddHours(1);
			await store.StageMessageAsync(later, CancellationToken.None).ConfigureAwait(false);
			await RefreshAsync().ConfigureAwait(false);
			var scheduled = (await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.UtcNow.AddHours(2), 10, CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(
				scheduled.Count == 1 && scheduled[0].Id == "o-3" && scheduled[0].ScheduledAt is not null && scheduled[0].Payload.AsSpan().SequenceEqual(payload) && scheduled[0].Headers.ContainsKey("origin"),
				$"the scheduled-message read returns the scheduled message with its fields ({shape}), found " + scheduled.Count);
		}).ConfigureAwait(false);
		Classify($"outbox message ({shape}, scheduled)", await StoredAsync("o-3").ConfigureAwait(false), "id", "messageType", "payloadBase64", "destination", "tenantId", "headers", "status", "scheduledAt");

		// 7. The dead-letter transition on a message nobody claimed.
		await StepAsync($"outbox dead-letter ({shape})", async () =>
		{
			await store.StageMessageAsync(Message("o-4"), CancellationToken.None).ConfigureAwait(false);
			var outcome = await store.MarkDeadLetteredAsync("o-4", "poison", 3, CancellationToken.None).ConfigureAwait(false);
			Soft(outcome == OutboxCompletionOutcome.Applied, $"the dead-letter transition is applied ({shape}): " + outcome);
		}).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		var dead = await StoredAsync("o-4").ConfigureAwait(false);
		Classify($"outbox message ({shape}, after dead-letter)", dead, "id", "messageType", "payloadBase64", "destination", "tenantId", "headers", "status", "lastError", "retryCount", "lastAttemptAt");
		Soft(dead is { } d && d.TryGetProperty("status", out var deadStatus) && deadStatus.GetInt32() == (int)OutboxStatus.DeadLettered, $"a dead-lettered message is stored dead-lettered ({shape})");

		// 8. The four completions that name the claim they finish, each on a message this store claimed.
		var claims = new Dictionary<string, string>(StringComparer.Ordinal);
		await StepAsync($"outbox claim for completion ({shape})", async () =>
		{
			foreach (var id in (string[])["o-5", "o-6", "o-7", "o-8"])
			{
				await store.StageMessageAsync(Message(id), CancellationToken.None).ConfigureAwait(false);
			}

			await RefreshAsync().ConfigureAwait(false);
			foreach (var message in await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
			{
				claims[message.Id] = message.DispatcherId!;
			}

			Soft(claims.Count == 4 && !claims.ContainsKey("o-3"), $"the claim read returns the four staged messages and leaves the scheduled one ({shape}), found " + string.Join(",", claims.Keys.Order(StringComparer.Ordinal)));
		}).ConfigureAwait(false);
		await StepAsync($"outbox claim-scoped completions ({shape})", async () =>
		{
			var refused = await store.MarkSentAsync("o-5", "not-the-claim", CancellationToken.None).ConfigureAwait(false);
			Soft(refused == OutboxCompletionOutcome.ClaimLost, $"a completion naming another claim is refused ({shape}): " + refused);
			var sent = await store.MarkSentAsync("o-5", claims["o-5"], CancellationToken.None).ConfigureAwait(false);
			var failed = await store.MarkFailedAsync("o-6", "boom", 1, claims["o-6"], CancellationToken.None).ConfigureAwait(false);
			var backoff = await store.MarkFailedWithBackoffAsync("o-7", "boom", 2, DateTimeOffset.UtcNow.AddMinutes(10), claims["o-7"], CancellationToken.None).ConfigureAwait(false);
			var poisoned = await store.MarkDeadLetteredAsync("o-8", "poison", 3, claims["o-8"], CancellationToken.None).ConfigureAwait(false);
			Soft(
				sent == OutboxCompletionOutcome.Applied && failed == OutboxCompletionOutcome.Applied && backoff == OutboxCompletionOutcome.Applied && poisoned == OutboxCompletionOutcome.Applied,
				$"the claim-scoped completions are applied ({shape}): sent={sent} failed={failed} backoff={backoff} dead-letter={poisoned}");
		}).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		Classify($"outbox message ({shape}, claim-scoped sent)", await StoredAsync("o-5").ConfigureAwait(false), "id", "payloadBase64", "tenantId", "headers", "status", "sentAt");
		Classify($"outbox message ({shape}, claim-scoped failed)", await StoredAsync("o-6").ConfigureAwait(false), "id", "payloadBase64", "tenantId", "headers", "status", "lastError", "retryCount", "lastAttemptAt", "nextAttemptAt");
		Classify($"outbox message ({shape}, claim-scoped failed with backoff)", await StoredAsync("o-7").ConfigureAwait(false), "id", "payloadBase64", "tenantId", "headers", "status", "lastError", "retryCount", "lastAttemptAt", "nextAttemptAt");
		Classify($"outbox message ({shape}, claim-scoped dead-letter)", await StoredAsync("o-8").ConfigureAwait(false), "id", "payloadBase64", "tenantId", "headers", "status", "lastError", "retryCount", "lastAttemptAt");

		// 9. A header value nothing covers is refused by name and nothing is stored. This is a host without reflection,
		// so storing it is not an outcome: it could only have been stored without its fields.
		string? refusal = null;
		await StepAsync($"outbox uncovered header ({shape})", async () =>
		{
			try
			{
				await store.StageMessageAsync(
					new OutboundMessage("OrderPlaced", payload, "orders", new Dictionary<string, object>(StringComparer.Ordinal) { ["order"] = new UncoveredOrder { Reference = "u-1", Lines = 4 } }) { Id = "o-9" },
					CancellationToken.None).ConfigureAwait(false);
			}
			catch (NotSupportedException ex)
			{
				refusal = ex.Message;
			}
		}).ConfigureAwait(false);
		await RefreshAsync().ConfigureAwait(false);
		var uncovered = await StoredAsync("o-9").ConfigureAwait(false);
		Soft(
			refusal is not null && refusal.Contains(nameof(UncoveredOrder), StringComparison.Ordinal) && uncovered is null,
			$"an uncovered header value is refused by name and nothing is stored ({shape}): refusal={refusal ?? "(none)"} stored={Raw(uncovered)}");

		// 10. Two messages whose headers give one name two shapes. Both stage, and both are read back whole.
		await StepAsync($"outbox conflicting header shapes ({shape})", async () =>
		{
			await store.StageMessageAsync(
				new OutboundMessage("OrderPlaced", payload, "orders", new Dictionary<string, object>(StringComparer.Ordinal) { ["shape"] = 7L }) { Id = "o-10" },
				CancellationToken.None).ConfigureAwait(false);
			await store.StageMessageAsync(
				new OutboundMessage("OrderPlaced", payload, "orders", new Dictionary<string, object>(StringComparer.Ordinal) { ["shape"] = "seven" }) { Id = "o-11" },
				CancellationToken.None).ConfigureAwait(false);
			await RefreshAsync().ConfigureAwait(false);
			var read = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).ToDictionary(static m => m.Id, StringComparer.Ordinal);
			Soft(
				read.TryGetValue("o-10", out var number) && number.Headers["shape"] is JsonElement { ValueKind: JsonValueKind.Number } n && n.GetInt64() == 7
					&& read.TryGetValue("o-11", out var text) && text.Headers["shape"] is JsonElement { ValueKind: JsonValueKind.String } t && t.GetString() == "seven",
				$"two messages giving one header name two shapes both stage and are read back ({shape}), found " + string.Join(",", read.Keys.Order(StringComparer.Ordinal)));
		}).ConfigureAwait(false);
	}

	private static async Task RefreshIndexAsync(HttpClient http, string index)
	{
		using var response = await http.PostAsync(new Uri($"/{index}/_refresh", UriKind.Relative), null).ConfigureAwait(false);
	}

	// The stored document whose id carries a token, found without relying on any stored field: an empty document is
	// still found, and is then reported as empty rather than as missing.
	private static async Task<JsonElement?> ByIdTokenAsync(HttpClient http, string index, string token)
	{
		using var refresh = await http.PostAsync(new Uri($"/{index}/_refresh", UriKind.Relative), null).ConfigureAwait(false);
		var result = await SourceOrNullAsync(http, $"/{index}/_search?size=100&ignore_unavailable=true").ConfigureAwait(false);
		if (result is { } r && r.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var hits))
		{
			foreach (var hit in hits.EnumerateArray())
			{
				if (hit.GetProperty("_id").GetString()!.Contains(token, StringComparison.Ordinal))
				{
					return hit.GetProperty("_source").Clone();
				}
			}
		}

		return null;
	}
}
