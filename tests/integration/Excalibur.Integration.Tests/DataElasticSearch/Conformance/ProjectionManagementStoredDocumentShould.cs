// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Conformance;

/// <summary>
/// Pins the stored JSON of every document the projection-management adapters write, and the queries that read
/// them, against a real Elasticsearch. The expected strings are what the adapters stored when they handed their
/// documents to the client's default source serializer; an index written by an earlier version must stay
/// readable, so a renamed field or a changed value format fails here.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class ProjectionManagementStoredDocumentShould : IAsyncDisposable
{
	private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);

	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "storedshape-" + Guid.NewGuid().ToString("N");

	public ProjectionManagementStoredDocumentShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.ConnectionString))
			.RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	public async ValueTask DisposeAsync() =>
		_ = await _client.Indices.DeleteAsync(_prefix + "-*", CancellationToken.None).ConfigureAwait(false);

	[Fact]
	public async Task StoreASchemaVersion_WithTheSameFieldsAndFormats_AndReadItBackInRegistrationOrder()
	{
		var index = _prefix + "-schema";
		var adapter = new SchemaHistoryStoreAdapter(_client);
		(await adapter.EnsureHistoryIndexAsync(index, CancellationToken.None)).ShouldBeTrue();

		(await adapter.WriteSchemaVersionAsync(index, "Orders:2.0.0", Schema("2.0.0", At.AddHours(1), "second", "notes"), CancellationToken.None)).ShouldBeTrue();
		(await adapter.WriteSchemaVersionAsync(index, "Orders:1.0.0", Schema("1.0.0", At, null, null), CancellationToken.None)).ShouldBeTrue();
		(await adapter.WriteSchemaVersionAsync(index, "Other:1.0.0", Schema("1.0.0", At, null, null) with { ProjectionType = "Other" }, CancellationToken.None)).ShouldBeTrue();

		(await SourceAsync(index, "Orders:1.0.0")).ShouldBe(
			"""{"projectionType":"Orders","version":"1.0.0","schemaJson":"{\u0022a\u0022:1}","registeredAt":"2026-01-02T03:04:05.678+00:00"}""");
		(await SourceAsync(index, "Orders:2.0.0")).ShouldBe(
			"""{"projectionType":"Orders","version":"2.0.0","schemaJson":"{\u0022a\u0022:1}","registeredAt":"2026-01-02T04:04:05.678+00:00","description":"second","migrationNotes":"notes"}""");

		await RefreshAsync(index);
		var history = await adapter.QueryHistoryAsync(index, "Orders", CancellationToken.None);
		history.Select(static r => r.Version).ShouldBe(["1.0.0", "2.0.0"]);
		history[0].SchemaJson.ShouldBe("""{"a":1}""");
		history[0].RegisteredAt.ShouldBe(At);
		history[0].Description.ShouldBeNull();
		history[1].Description.ShouldBe("second");
		history[1].MigrationNotes.ShouldBe("notes");
	}

	[Fact]
	public async Task StoreAMigrationResult_WithTheSameFieldsAndFormats_AndReadItBackNewestFirst()
	{
		var index = _prefix + "-migrations";
		var adapter = new MigrationHistoryStoreAdapter(_client);
		(await adapter.EnsureHistoryIndexAsync(index, CancellationToken.None)).ShouldBeTrue();

		(await adapter.WriteMigrationResultAsync(index, "Orders:p1", Migration("p1", At), CancellationToken.None)).ShouldBeTrue();
		(await adapter.WriteMigrationResultAsync(index, "Orders:p2", Migration("p2", At.AddHours(1)), CancellationToken.None)).ShouldBeTrue();
		(await adapter.WriteMigrationResultAsync(index, "Other:p3", Migration("p3", At) with { ProjectionType = "Other" }, CancellationToken.None)).ShouldBeTrue();

		(await SourceAsync(index, "Orders:p1")).ShouldBe(
			"""{"projectionType":"Orders","planId":"p1","recordedAt":"2026-01-02T03:04:05.678+00:00","resultJson":"{\u0022Success\u0022:true}"}""");

		await RefreshAsync(index);
		var history = await adapter.QueryHistoryAsync(index, "Orders", CancellationToken.None);
		history.Select(static r => r.PlanId).ShouldBe(["p2", "p1"]);
		history[1].RecordedAt.ShouldBe(At);
		history[1].ResultJson.ShouldBe("""{"Success":true}""");
	}

	[Fact]
	public async Task StoreTheConsistencyDocuments_WithTheSameFieldsAndFormats_AndAnswerEveryQueryFromThem()
	{
		var writes = _prefix + "-writes";
		var reads = _prefix + "-reads";
		var checkpoints = _prefix + "-checkpoints";
		var provisioning = new ProjectionIndexProvisioningAdapter(_client);
		(await provisioning.CreateIndexAsync(writes, ConsistencyIndexKind.WriteEvents, CancellationToken.None)).ShouldBeTrue();
		(await provisioning.CreateIndexAsync(reads, ConsistencyIndexKind.ReadEvents, CancellationToken.None)).ShouldBeTrue();
		(await provisioning.CreateIndexAsync(checkpoints, ConsistencyIndexKind.Checkpoints, CancellationToken.None)).ShouldBeTrue();
		var ingest = new ProjectionEventIngestAdapter(_client, writes, reads, checkpoints);
		var lookup = new ProjectionEventLookupAdapter(_client, writes, reads, checkpoints);
		var scan = new ProjectionEventScanAdapter(_client, writes, reads);

		(await ingest.IndexWriteEventAsync(Write("e:1", At), "e:1", CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexWriteEventAsync(Write("e:2", At.AddHours(2)), "e:2", CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexReadEventAsync(Read("e:1", "Orders", At.AddMinutes(1)), "e:1:Orders", CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexReadEventAsync(Read("e:2", "Orders", At.AddHours(3)), "e:2:Orders", CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexReadEventAsync(Read("e:1", "Billing", At.AddMinutes(2)), "e:1:Billing", CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexCheckpointAsync(
			new ProjectionCheckpointDocument { ProjectionType = "Orders", LastEventId = "e:2", LastProcessedAt = At.AddHours(3), UpdatedAt = At.AddHours(4) },
			"Orders",
			CancellationToken.None)).ShouldBeTrue();
		(await ingest.IndexCheckpointAsync(
			new ProjectionCheckpointDocument { ProjectionType = "Billing", UpdatedAt = At },
			"Billing",
			CancellationToken.None)).ShouldBeTrue();

		(await SourceAsync(writes, "e:1")).ShouldBe(
			"""{"eventId":"e:1","aggregateId":"agg-1","eventType":"OrderPlaced","writeTimestamp":"2026-01-02T03:04:05.678+00:00"}""");
		(await SourceAsync(reads, "e:1:Orders")).ShouldBe(
			"""{"eventId":"e:1","projectionType":"Orders","readTimestamp":"2026-01-02T03:05:05.678+00:00"}""");
		(await SourceAsync(checkpoints, "Orders")).ShouldBe(
			"""{"projectionType":"Orders","lastEventId":"e:2","lastProcessedAt":"2026-01-02T06:04:05.678+00:00","updatedAt":"2026-01-02T07:04:05.678+00:00"}""");
		(await SourceAsync(checkpoints, "Billing")).ShouldBe(
			"""{"projectionType":"Billing","updatedAt":"2026-01-02T03:04:05.678+00:00"}""");

		await RefreshAsync(_prefix + "-*");

		var write = await lookup.GetWriteEventByIdAsync("e:1", CancellationToken.None);
		write.ShouldNotBeNull();
		write.AggregateId.ShouldBe("agg-1");
		write.EventType.ShouldBe("OrderPlaced");
		write.WriteTimestamp.ShouldBe(At);
		(await lookup.GetWriteEventByIdAsync("absent", CancellationToken.None)).ShouldBeNull();

		var latestRead = await lookup.GetLatestReadForProjectionAsync("Orders", CancellationToken.None);
		latestRead.ShouldNotBeNull();
		latestRead.EventId.ShouldBe("e:2");
		latestRead.ReadTimestamp.ShouldBe(At.AddHours(3));
		(await lookup.GetProjectionTypesAsync(CancellationToken.None)).Order().ShouldBe(["Billing", "Orders"]);

		(await scan.GetLatestWriteTimestampAsync(CancellationToken.None)).ShouldBe(At.AddHours(2));
		(await scan.SearchWritesOlderThanAsync(At.AddHours(1).UtcDateTime, 10, CancellationToken.None))
			.Select(static w => w.EventId).ShouldBe(["e:1"]);
		(await scan.SearchWritesOlderThanAsync(At.AddHours(5).UtcDateTime, 10, CancellationToken.None))
			.Select(static w => w.EventId).ShouldBe(["e:1", "e:2"]);

		(await scan.SearchReadsAsync(new ReadEventSearch(EventId: "e:1"), CancellationToken.None))
			.Select(static r => r.ProjectionType).Order().ShouldBe(["Billing", "Orders"]);
		(await scan.SearchReadsAsync(new ReadEventSearch(EventIds: ["e:2", "absent"]), CancellationToken.None))
			.Select(static r => r.EventId).ShouldBe(["e:2"]);
		(await scan.SearchReadsAsync(new ReadEventSearch(ProjectionType: "Orders", SortByReadTimestampDesc: true), CancellationToken.None))
			.Select(static r => r.EventId).ShouldBe(["e:2", "e:1"]);
		(await scan.SearchReadsAsync(
				new ReadEventSearch(FromTimestamp: At.UtcDateTime, ToTimestamp: At.AddMinutes(1).UtcDateTime),
				CancellationToken.None))
			.Select(static r => r.ProjectionType).ShouldBe(["Orders"]);
		(await scan.SearchReadsAsync(new ReadEventSearch(MaxResults: 2), CancellationToken.None)).Count.ShouldBe(2);
		(await scan.SearchReadsAsync(new ReadEventSearch(), CancellationToken.None)).Count.ShouldBe(3);

		var inspection = new IndexInspectionAdapter(_client);
		(await inspection.SampleDocumentIdsAsync(reads, 10, CancellationToken.None)).Order(StringComparer.Ordinal)
			.ShouldBe(["e:1:Billing", "e:1:Orders", "e:2:Orders"]);
		(await inspection.SampleDocumentIdsAsync(reads, 1, CancellationToken.None)).Count.ShouldBe(1);
	}

	private static SchemaHistoryRecord Schema(string version, DateTimeOffset at, string? description, string? notes) => new()
	{
		ProjectionType = "Orders",
		Version = version,
		SchemaJson = """{"a":1}""",
		RegisteredAt = at,
		Description = description,
		MigrationNotes = notes,
	};

	private static MigrationHistoryRecord Migration(string planId, DateTimeOffset at) => new()
	{
		ProjectionType = "Orders",
		PlanId = planId,
		RecordedAt = at,
		ResultJson = """{"Success":true}""",
	};

	private static WriteEventDocument Write(string id, DateTimeOffset at) =>
		new() { EventId = id, AggregateId = "agg-1", EventType = "OrderPlaced", WriteTimestamp = at };

	private static ReadEventDocument Read(string id, string projection, DateTimeOffset at) =>
		new() { EventId = id, ProjectionType = projection, ReadTimestamp = at };

	private async Task RefreshAsync(string indices) =>
		(await _client.Indices.RefreshAsync(indices, CancellationToken.None)).IsValidResponse.ShouldBeTrue();

	// Read below the client's document serializer, so the assertion is on the stored bytes.
	private async Task<string> SourceAsync(string index, string id)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.GET,
			$"/{index}/_source/{Uri.EscapeDataString(id)}",
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		return response.Body;
	}
}
