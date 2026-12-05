// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ConsumerTypeJsonAotProbe;

/// <summary>
/// Runs as a published Native AOT executable against a real SQL Server and a real Elasticsearch. Proves that a
/// consumer's message type is dead-lettered and replayed, and that every document the ElasticSearch
/// projection-management components store (schema history, migration history, consistency tracking) is stored
/// with its fields and read back, on a host where reflection-based JSON serialization does not exist.
/// </summary>
internal static partial class Probe
{
	private static int _checks;

	public static async Task<int> Main(string[] args)
	{
		// A managed run would take the reflection branch and prove nothing.
		if (RuntimeFeature.IsDynamicCodeSupported || JsonSerializer.IsReflectionEnabledByDefault)
		{
			Console.WriteLine("FAIL: reflection-based serialization is available; run the published native executable");
			return 2;
		}

		try
		{
			var mode = args.Length > 0 ? args[0] : "all";
			if (mode is "all" or "deadletter")
			{
				await DeadLetterAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "schema")
			{
				await SchemaAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "migration")
			{
				await MigrationAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "inspection")
			{
				await InspectionAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "tracking")
			{
				await TrackingAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "esdeadletter")
			{
				await EsDeadLetterAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "audit")
			{
				await AuditAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "monitor")
			{
				await MonitorAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "views")
			{
				await ViewsAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "projerrors")
			{
				await ProjectionErrorsAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "rebuild")
			{
				await RebuildAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "inbox")
			{
				await InboxAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "inboxstrict")
			{
				await InboxStrictAsync().ConfigureAwait(false);
			}

			if (mode is "all" or "outbox")
			{
				if (_ownedClientOutbox is { } ownedClientOutbox)
				{
					await ownedClientOutbox().ConfigureAwait(false);
				}
				else if (mode is "outbox")
				{
					// The executable published without the outbox registration excludes this family on
					// purpose. Say so instead of falling through to a pass over zero checks, which is
					// the shape of a check that cannot fail.
					Console.WriteLine("FAIL: this executable excludes the owned-client outbox family; mode outbox cannot run here");
					return 1;
				}
			}

			if (mode is "all" or "outboxshared")
			{
				await OutboxSharedAsync().ConfigureAwait(false);
			}

			if (_failures > 0)
			{
				Console.WriteLine($"FAIL: {_failures} failed, {_checks} passed ({mode})");
				return 1;
			}

			Console.WriteLine($"PASS: {_checks} checks ({mode})");
			return 0;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL after {_checks} checks: {ex.GetType().FullName}: {ex.Message}");
			Console.WriteLine(ex.StackTrace);
			return 1;
		}
	}

	private static async Task DeadLetterAsync()
	{
		var sql = Environment.GetEnvironmentVariable("PROBE_SQL") ?? throw new InvalidOperationException("PROBE_SQL required");
		var table = "DeadLetterAotProbe_" + Guid.NewGuid().ToString("N");
		await ExecuteAsync(sql, $"""
			CREATE TABLE [dbo].[{table}] (
			    Id UNIQUEIDENTIFIER NOT NULL,
			    TenantId NVARCHAR(255) NOT NULL,
			    MessageType NVARCHAR(500) NOT NULL,
			    Payload VARBINARY(MAX) NOT NULL,
			    Reason INT NOT NULL,
			    ExceptionMessage NVARCHAR(MAX) NULL,
			    ExceptionStackTrace NVARCHAR(MAX) NULL,
			    EnqueuedAt DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
			    OriginalAttempts INT NOT NULL DEFAULT 0,
			    Metadata NVARCHAR(MAX) NULL,
			    CorrelationId NVARCHAR(255) NULL,
			    CausationId NVARCHAR(255) NULL,
			    SourceQueue NVARCHAR(255) NULL,
			    IsReplayed BIT NOT NULL DEFAULT 0,
			    ReplayedAt DATETIMEOFFSET NULL,
			    PRIMARY KEY (Id, TenantId)
			);
			""").ConfigureAwait(false);

		object? replayed = null;
		SqlServerDeadLetterQueue Queue(bool withMetadata) => new(
			() => new SqlConnection(sql),
			new SqlServerDeadLetterQueueOptions { TableName = table, PayloadTypeInfoResolver = withMetadata ? ProbeJson.Default : null },
			NullLogger<SqlServerDeadLetterQueue>.Instance,
			UntenantedContext.Instance,
			message =>
			{
				replayed = message;
				return Task.CompletedTask;
			});

		// 1. A covered consumer type is stored, in camel case, with its metadata.
		var id = await Queue(withMetadata: true).EnqueueAsync(
			new OrderFailed("o-1", 3, 12.50m),
			DeadLetterReason.MaxRetriesExceeded,
			CancellationToken.None,
			metadata: new Dictionary<string, string> { ["Source"] = "billing", ["note"] = "café" }).ConfigureAwait(false);
		var entry = await Queue(withMetadata: true).GetEntryAsync(id, CancellationToken.None).ConfigureAwait(false)
			?? throw new InvalidOperationException("the dead-lettered entry was not found");
		Check(Encoding.UTF8.GetString(entry.Payload) == """{"orderId":"o-1","attempt":3,"amount":12.50}""", "stored payload: " + Encoding.UTF8.GetString(entry.Payload));
		Check(entry.Metadata is { Count: 2 } && entry.Metadata["Source"] == "billing" && entry.Metadata["note"] == "café", "stored metadata round trip");

		// 2. Replay hands the handler the stored JSON.
		Check(await Queue(withMetadata: true).ReplayAsync(id, CancellationToken.None).ConfigureAwait(false), "replay reported delivered");
		Check(replayed is JsonElement element && element.GetProperty("orderId").GetString() == "o-1", "replay handler received the stored JSON");

		// 3. A message declared as object is written by its runtime type.
		object boxed = new OrderFailed("o-2", 1, 1m);
		var boxedId = await Queue(withMetadata: true).EnqueueAsync(boxed, DeadLetterReason.MaxRetriesExceeded, CancellationToken.None).ConfigureAwait(false);
		var boxedEntry = await Queue(withMetadata: true).GetEntryAsync(boxedId, CancellationToken.None).ConfigureAwait(false);
		Check(boxedEntry is not null && Encoding.UTF8.GetString(boxedEntry.Payload).Contains("\"orderId\":\"o-2\"", StringComparison.Ordinal), "object-typed message stored by runtime type");

		// 4. A type nothing covers is refused by name and nothing is stored.
		var before = await CountAsync(sql, table).ConfigureAwait(false);
		try
		{
			_ = await Queue(withMetadata: false).EnqueueAsync(new OrderFailed("o-3", 1, 1m), DeadLetterReason.MaxRetriesExceeded, CancellationToken.None).ConfigureAwait(false);
			Check(false, "an uncovered type was stored");
		}
		catch (NotSupportedException ex)
		{
			Check(ex.Message.Contains(nameof(OrderFailed), StringComparison.Ordinal), "uncovered type refused by name: " + ex.Message);
		}

		Check(await CountAsync(sql, table).ConfigureAwait(false) == before, "nothing stored for the refused message");
		await ExecuteAsync(sql, $"DROP TABLE [dbo].[{table}]").ConfigureAwait(false);
	}

	private static async Task SchemaAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		using var handler = Handler(client, prefix);

		using var document = JsonDocument.Parse("""{"properties":{"name":{"type":"keyword"}}}""");

		// 1. A JSON schema is registered.
		await handler.RegisterSchemaVersionAsync(Registration("1.0.0", document.RootElement.Clone()), CancellationToken.None).ConfigureAwait(false);
		Check(true, "JsonElement schema registered");

		// 2. A string schema is registered.
		await handler.RegisterSchemaVersionAsync(Registration("1.1.0", "keyword-only"), CancellationToken.None).ConfigureAwait(false);
		Check(true, "string schema registered");

		// 3. Any other object is refused by name.
		try
		{
			await handler.RegisterSchemaVersionAsync(Registration("2.0.0", new Uri("https://example.test/")), CancellationToken.None).ConfigureAwait(false);
			Check(false, "an arbitrary object schema was registered");
		}
		catch (NotSupportedException ex)
		{
			Check(ex.Message.Contains("System.Uri", StringComparison.Ordinal), "arbitrary object schema refused by name: " + ex.Message);
		}

		// 4. What was registered is in the index, with its fields. Read over plain HTTP, without the client's
		// document serializer, so a failed write and a failed read are told apart.
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Check(await CountAsync(http, $"{prefix}-schema-history").ConfigureAwait(false) == 2, "two schema versions are stored");
		await CheckStoredAsync(http, $"{prefix}-schema-history", "AotProbeProjection:1.0.0", "projectionType", "version", "schemaJson", "registeredAt").ConfigureAwait(false);

		// 5. The framework's own read returns it.
		var history = await handler.GetSchemaHistoryAsync("AotProbeProjection", CancellationToken.None).ConfigureAwait(false);
		Check(history.Versions.Count == 2, "two versions read back, found " + history.Versions.Count);
		Check(
			history.Versions.Any(static v => v.Schema is JsonElement e && e.ValueKind == JsonValueKind.Object && e.GetProperty("properties").GetProperty("name").GetProperty("type").GetString() == "keyword"),
			"the JSON schema read back as stored");
		Check(history.Versions[0].Version == "1.0.0" && history.Versions[1].Version == "1.1.0", "versions read back in registration order");
	}

	private static async Task MigrationAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		using var handler = Handler(client, prefix);

		await handler.RegisterSchemaVersionAsync(Registration("1.0.0", "keyword-only"), CancellationToken.None).ConfigureAwait(false);
		var result = await handler.ExecuteMigrationAsync(
			new SchemaMigrationPlan { PlanId = "plan-1", ProjectionType = "AotProbeProjection", Strategy = MigrationStrategy.Reindex, Steps = [] },
			CancellationToken.None).ConfigureAwait(false);
		Check(result.Success, "a migration with no steps completed");

		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Check(await CountAsync(http, $"{prefix}-schema-migrations").ConfigureAwait(false) == 1, "one migration result is stored");
		await CheckStoredAsync(http, $"{prefix}-schema-migrations", "AotProbeProjection:plan-1", "projectionType", "planId", "recordedAt", "resultJson").ConfigureAwait(false);

		var history = await handler.GetSchemaHistoryAsync("AotProbeProjection", CancellationToken.None).ConfigureAwait(false);
		Check(
			history.MigrationHistory is { Count: 1 } migrations && migrations[0].PlanId == "plan-1" && migrations[0].Success,
			"the migration result read back, found " + (history.MigrationHistory?.Count ?? 0));
	}

	private static async Task InspectionAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		using var handler = Handler(client, prefix);

		var index = $"{prefix}-sample";
		for (var i = 0; i < 3; i++)
		{
			using var content = new StringContent($$"""{"n":{{i}}}""", Encoding.UTF8, "application/json");
			using var put = await http.PutAsync(new Uri($"/{index}/_doc/d{i}?refresh=true", UriKind.Relative), content).ConfigureAwait(false);
			Check(put.IsSuccessStatusCode, $"sample document {i} stored over plain HTTP");
		}

		SchemaMigrationPlan Plan() => new()
		{
			PlanId = "plan-dry",
			ProjectionType = "AotProbeProjection",
			Strategy = MigrationStrategy.Reindex,
			Steps =
			[
				new MigrationStep
				{
					StepNumber = 1,
					Name = "reindex",
					Description = "reindex",
					OperationType = StepOperationType.Reindex,
					Parameters = new Dictionary<string, object> { ["SourceIndex"] = index },
				},
			],
		};

		var all = await handler.DryRunMigrationAsync(Plan(), 10, CancellationToken.None).ConfigureAwait(false);
		Check(all.DocumentsTested == 3, "a dry run sampled every document, found " + all.DocumentsTested);
		var bounded = await handler.DryRunMigrationAsync(Plan(), 2, CancellationToken.None).ConfigureAwait(false);
		Check(bounded.DocumentsTested == 2, "a dry run honoured its sample size, found " + bounded.DocumentsTested);
	}

	private static async Task TrackingAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		using var tracker = new EventualConsistencyTracker(
			client,
			Options.Create(new ElasticSearchProjectionManagementOptions { IndexPrefix = prefix }),
			NullLogger<EventualConsistencyTracker>.Instance);

		var now = DateTime.UtcNow;
		var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc).AddHours(-1);
		await tracker.TrackWriteModelEventAsync("e-1", "agg-1", "OrderPlaced", start, CancellationToken.None).ConfigureAwait(false);
		await tracker.TrackWriteModelEventAsync("e-2", "agg-2", "OrderPlaced", start.AddMinutes(1), CancellationToken.None).ConfigureAwait(false);
		await tracker.TrackReadModelProjectionAsync("e-1", "Orders", start.AddSeconds(2), CancellationToken.None).ConfigureAwait(false);

		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Check(await CountAsync(http, $"{prefix}-consistency-writes").ConfigureAwait(false) == 2, "two write events are stored");
		await CheckStoredAsync(http, $"{prefix}-consistency-writes", "e-1", "eventId", "aggregateId", "eventType", "writeTimestamp").ConfigureAwait(false);
		await CheckStoredAsync(http, $"{prefix}-consistency-reads", "e-1:Orders", "eventId", "projectionType", "readTimestamp").ConfigureAwait(false);
		await CheckStoredAsync(http, $"{prefix}-consistency-checkpoints", "Orders", "projectionType", "lastEventId", "lastProcessedAt", "updatedAt").ConfigureAwait(false);

		Check(await tracker.IsEventFullyProcessedAsync("e-1", CancellationToken.None).ConfigureAwait(false), "the projected event reads back as fully processed");
		Check(!await tracker.IsEventFullyProcessedAsync("e-2", CancellationToken.None).ConfigureAwait(false), "the unprojected event reads back as not processed");

		var lagging = (await tracker.GetLaggingEventsAsync(TimeSpan.FromMinutes(1), 10, CancellationToken.None).ConfigureAwait(false)).ToList();
		Check(
			lagging.Count == 1 && lagging[0].EventId == "e-2" && lagging[0].AggregateId == "agg-2" && lagging[0].EventType == "OrderPlaced"
				&& lagging[0].WriteModelTimestamp == start.AddMinutes(1) && lagging[0].PendingProjections.SequenceEqual(["Orders"]),
			"the lagging event read back with its fields, found " + string.Join(",", lagging.Select(static l => l.EventId)));

		var lag = await tracker.GetConsistencyLagAsync("Orders", CancellationToken.None).ConfigureAwait(false);
		Check(
			lag.LastProcessedEventTime == start.AddSeconds(2) && lag.PendingEvents == 1 && lag.CurrentLagMs == 58_000,
			$"consistency lag read back: last={lag.LastProcessedEventTime:O} pending={lag.PendingEvents} lagMs={lag.CurrentLagMs}");

		var metrics = (await tracker.GetConsistencyMetricsAsync(start.AddMinutes(-1), now, CancellationToken.None).ConfigureAwait(false)).ToList();
		Check(
			metrics.Count == 1 && metrics[0].ProjectionType == "Orders" && metrics[0].TotalEventsProcessed == 1,
			"consistency metrics read back over a time range, found " + metrics.Count);
	}

	private static (ElasticsearchClient Client, HttpClient Http, string Prefix) Elastic()
	{
		var uri = new Uri(Environment.GetEnvironmentVariable("PROBE_ELASTIC") ?? throw new InvalidOperationException("PROBE_ELASTIC required"));

		// Built the way a consumer who knows nothing about the framework's documents builds one: default settings,
		// no source serializer, no type metadata supplied.
		return (new ElasticsearchClient(new ElasticsearchClientSettings(uri)), new HttpClient { BaseAddress = uri }, "aotprobe" + Guid.NewGuid().ToString("N")[..8]);
	}

	private static SchemaEvolutionHandler Handler(ElasticsearchClient client, string prefix) => new(
		client,
		new IndexAliasManager(client, NullLogger<IndexAliasManager>.Instance),
		Options.Create(new ElasticSearchProjectionManagementOptions { IndexPrefix = prefix }),
		NullLogger<SchemaEvolutionHandler>.Instance);

	private static async Task<int> CountAsync(HttpClient http, string index)
	{
		var body = await http.GetStringAsync(new Uri($"/{index}/_count", UriKind.Relative)).ConfigureAwait(false);
		using var document = JsonDocument.Parse(body);
		return document.RootElement.GetProperty("count").GetInt32();
	}

	// The stored document, read over plain HTTP, has every expected field with a value. An empty object fails here.
	private static async Task CheckStoredAsync(HttpClient http, string index, string id, params string[] fields)
	{
		var body = await http.GetStringAsync(new Uri($"/{index}/_source/{Uri.EscapeDataString(id)}", UriKind.Relative)).ConfigureAwait(false);
		using var document = JsonDocument.Parse(body);
		var missing = fields
			.Where(field => !document.RootElement.TryGetProperty(field, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
			.ToList();
		Check(missing.Count == 0, $"stored {index}/{id} has {string.Join(",", fields)}: {body}");
	}

	private static SchemaVersionRegistration Registration(string version, object schema) => new()
	{
		ProjectionType = "AotProbeProjection",
		Version = version,
		Schema = schema,
	};

	private static void Check(bool condition, string what)
	{
		if (!condition)
		{
			throw new InvalidOperationException("check failed: " + what);
		}

		_checks++;
		Console.WriteLine("ok: " + what);
	}

#pragma warning disable CA2100 // The only variable part of these statements is a table name this probe generates from a GUID.
	private static async Task ExecuteAsync(string sql, string statement)
	{
		await using var connection = new SqlConnection(sql);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand(statement, connection);
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	private static async Task<int> CountAsync(string sql, string table)
	{
		await using var connection = new SqlConnection(sql);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand($"SELECT COUNT(*) FROM [dbo].[{table}]", connection);
		return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
	}
#pragma warning restore CA2100
}

internal sealed record OrderFailed(string OrderId, int Attempt, decimal Amount);

[JsonSerializable(typeof(OrderFailed))]
internal sealed partial class ProbeJson : JsonSerializerContext;
