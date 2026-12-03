// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;

using Excalibur.AuditLogging;
using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.MaterializedViews;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Security;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConsumerTypeJsonAotProbe;

/// <summary>
/// One mode per document family the ElasticSearch package stores for itself: dead letters, security audit events,
/// security monitoring, materialized views, projection errors and rebuild operations.
/// </summary>
/// <remarks>
/// Nothing here names a framework document type's property getter. A getter this probe referenced would be kept by
/// the trimmer, and a kept getter is exactly what makes an unfixed document come out whole. Everything is driven
/// through the public API and the stored document is read over plain HTTP.
/// </remarks>
internal static partial class Probe
{
	private static int _failures;

	private static async Task EsDeadLetterAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;

		// 1. A payload the consumer covered with generated metadata.
		var covered = DeadLetters(client, prefix + "-dlc", ProbeJson.Default);
		await StepAsync("dead letter with a covered payload", () =>
			covered.HandleDeadLetterAsync(new OrderFailed("o-9", 2, 3.5m), new InvalidOperationException("boom"), CancellationToken.None)).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		var coveredSource = await FirstSourceAsync(http, $"{prefix}-dlc-*").ConfigureAwait(false);
		Classify("dead-letter envelope (covered payload)", coveredSource, "originalDocument", "errorMessage", "errorType", "timestamp", "retryCount");
		Soft(
			coveredSource is { } c && c.TryGetProperty("originalDocument", out var original) && original.ValueKind == JsonValueKind.Object
				&& original.TryGetProperty("orderId", out var orderId) && orderId.GetString() == "o-9",
			"dead-letter covered payload stored with its fields: " + Raw(coveredSource));

		// 2. The framework's own read counts it.
		var month = $"{prefix}-dlc-{DateTimeOffset.UtcNow:yyyy-MM}";
		await StepAsync("dead letter retry read", async () =>
			Soft(await covered.RetryDeadLettersAsync(month, 10, CancellationToken.None).ConfigureAwait(false) == 1, "the framework's read finds the dead letter below the retry limit")).ConfigureAwait(false);

		// 3. A payload nothing covers is refused by name, or stored whole. Never stored empty.
		var uncovered = DeadLetters(client, prefix + "-dlu", null);
		string? refusal = null;
		try
		{
			await uncovered.HandleDeadLetterAsync(new UncoveredOrder { Reference = "u-1", Lines = 4 }, new InvalidOperationException("boom"), CancellationToken.None).ConfigureAwait(false);
		}
		catch (NotSupportedException ex)
		{
			refusal = ex.Message;
		}

		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		var uncoveredSource = await FirstSourceAsync(http, $"{prefix}-dlu-*").ConfigureAwait(false);
		if (refusal is not null)
		{
			Soft(refusal.Contains(nameof(UncoveredOrder), StringComparison.Ordinal) && uncoveredSource is null, "uncovered payload refused by name and nothing stored: " + refusal);
		}
		else
		{
			Classify("dead-letter envelope (uncovered payload)", uncoveredSource, "originalDocument", "errorMessage", "errorType", "timestamp", "retryCount");
			Soft(
				uncoveredSource is { } u && u.TryGetProperty("originalDocument", out var lost) && lost.ValueKind == JsonValueKind.Object
					&& lost.TryGetProperty("reference", out _),
				"dead-letter uncovered payload stored with its fields (not refused): " + Raw(uncoveredSource));
		}
	}

	private static async Task AuditAsync()
	{
		var (client, http, _) = Elastic();
		using var httpScope = http;

		var services = new ServiceCollection();
		_ = services.AddSingleton(client);
		_ = services.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
		var key = new byte[32];
		Array.Fill(key, (byte)7);
		_ = services.AddSingleton<IOptions<AuditIntegrityOptions>>(Options.Create(new AuditIntegrityOptions { SigningKey = key }));
		_ = services.AddSecurityAuditing();
		await using var provider = services.BuildServiceProvider();
		var auditor = provider.GetRequiredService<SecurityAuditor>();

		var eventId = "probe-" + Guid.NewGuid().ToString("N");
		var recorded = await auditor.RecordAuthenticationEventAsync(
			new AuthenticationEvent(eventId, DateTimeOffset.UtcNow, "probe-user", "password", AuthenticationResult.Success) { IpAddress = "10.0.0.1", UserAgent = "probe" },
			CancellationToken.None).ConfigureAwait(false);
		Soft(recorded, "authentication event accepted by the auditor");

		// The auditor writes on a timer; wait for the bulk write rather than for a fixed time.
		JsonElement? stored = null;
		for (var i = 0; i < 40 && stored is null; i++)
		{
			await Task.Delay(1000).ConfigureAwait(false);
			stored = await SourceOrNullAsync(http, $"/security-audit-{DateTimeOffset.UtcNow:yyyy-MM}/_source/{eventId}").ConfigureAwait(false);
		}

		Classify("security audit event", stored, "eventId", "timestamp", "eventType", "severity", "source", "userId", "sourceIpAddress", "userAgent", "details", "integrityHash");
		Soft(
			stored is { } s && s.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
				&& details.TryGetProperty("AuthenticationMethod", out _) && details.TryGetProperty("Success", out _),
			"security audit event details stored with their entries: " + Raw(stored));

		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);

		// The framework's reads. Integrity validation recomputes the tag from the event it read back, so an event
		// read with a field missing fails it.
		await StepAsync("audit search", async () =>
			Soft((await auditor.SearchAuditEventsAsync(new AuditSearchCriteria(), CancellationToken.None).ConfigureAwait(false)).Any(), "the framework's search returns the audit event")).ConfigureAwait(false);
		await StepAsync("audit integrity validation", async () =>
		{
			var integrity = await auditor.ValidateAuditIntegrityAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None).ConfigureAwait(false);
			Soft(integrity is { IsValid: true, TotalEvents: >= 1 }, $"the event read back verifies against its stored integrity tag: {integrity.Message} (total {integrity.TotalEvents})");
		}).ConfigureAwait(false);

		// Archival writes what the framework read to a file, which shows the read event's fields without this
		// probe touching them.
		var archive = Path.Combine(Path.GetTempPath(), "ctj-aot-archive-" + Guid.NewGuid().ToString("N"));
		_ = Directory.CreateDirectory(archive);
		await StepAsync("audit archive", async () =>
		{
			var result = await auditor.ArchiveAuditEventsAsync(DateTimeOffset.UtcNow.AddMinutes(5), archive, CancellationToken.None).ConfigureAwait(false);
			var text = new StringBuilder();
			foreach (var file in Directory.GetFiles(archive))
			{
				await using var gzip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
				using var reader = new StreamReader(gzip);
				_ = text.Append(await reader.ReadToEndAsync().ConfigureAwait(false));
			}

			var archived = text.ToString();
			Soft(
				result.Success && archived.Contains($"\"eventId\":\"{eventId}\"", StringComparison.Ordinal) && archived.Contains("\"AuthenticationMethod\"", StringComparison.Ordinal)
					&& archived.Contains("\"integrityHash\":\"", StringComparison.Ordinal) && !archived.Contains("\"integrityHash\":\"\"", StringComparison.Ordinal),
				"the archived copy of the event the framework read carries its fields: " + archived[..Math.Min(archived.Length, 260)]);
		}).ConfigureAwait(false);
		Directory.Delete(archive, recursive: true);
	}

	private static async Task MonitorAsync()
	{
		var uri = new Uri(Environment.GetEnvironmentVariable("PROBE_ELASTIC") ?? throw new InvalidOperationException("PROBE_ELASTIC required"));
		var prefix = "aotprobe" + Guid.NewGuid().ToString("N")[..8] + "-monitor";

		// The monitor's options name the index of every document it stores or reads. The client is given no default
		// index and no type mapping, so nothing here depends on what the client would resolve.
		var client = new ElasticsearchClient(new ElasticsearchClientSettings(uri));
		using var http = new HttpClient { BaseAddress = uri };

		var services = new ServiceCollection();
		_ = services.AddSingleton(client);
		_ = services.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
		_ = services.AddSingleton<IOptions<SecurityMonitoringOptions>>(Options.Create(new SecurityMonitoringOptions
		{
			AutomatedResponseEnabled = true,
			Indices = new SecurityMonitoringIndexOptions { Prefix = prefix },
		}));
		_ = services.AddSecurityMonitoring();
		await using var provider = services.BuildServiceProvider();
		var monitor = provider.GetRequiredService<IElasticsearchSecurityMonitor>();
		var responses = 0;
		provider.GetRequiredService<IElasticsearchSecurityMonitorEvents>().AutomatedResponseTriggered += (_, _) => responses++;

		// 1. The monitoring event the framework writes.
		await StepAsync("monitoring event write", () =>
			monitor.MonitorSecurityEventAsync(new SecurityMonitoringEvent { EventType = "probe-login", Timestamp = DateTimeOffset.UtcNow, Details = "from the probe" }, CancellationToken.None)).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Classify("security monitoring event", await FirstSourceAsync(http, prefix + "-monitoring").ConfigureAwait(false), "eventType", "timestamp", "details");

		// 2. The threat indicators the framework stores.
		var now = DateTimeOffset.UtcNow.ToString("O");
		await StepAsync("threat indicator write", async () =>
		{
			var update = await monitor.UpdateThreatIntelligenceAsync(
				new ThreatIntelligenceUpdateRequest
				{
					SourceName = "probe-feed",
					ThreatIndicators = [new ThreatIndicator { Type = "ip", Value = "203.0.113.9", ThreatLevel = "high", Description = "scanner" }],
				},
				CancellationToken.None).ConfigureAwait(false);
			Soft(update is { Success: true, IndicatorsUpdated: 1 }, "one threat indicator accepted: " + string.Join(";", update.Errors));
		}).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Classify("threat indicator", await FirstSourceAsync(http, prefix + "-indicators").ConfigureAwait(false), "type", "value", "threatLevel", "description");

		// 3. A security event the application stored is read with its severity.
		await PutAsync(http, $"/{prefix}-events/_doc/event-1?refresh=true", $$"""{"eventId":"{{Guid.NewGuid()}}","timestamp":"{{now}}","eventType":"probe","severity":"CRITICAL"}""").ConfigureAwait(false);
		await StepAsync("risk calculation", async () =>
		{
			var risk = await monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest { UserId = "probe" }, CancellationToken.None).ConfigureAwait(false);
			Soft(risk.Level == SecurityRiskLevel.Critical, "the stored security event is read with its severity, risk level " + risk.Level);
		}).ConfigureAwait(false);

		// 4. The failed sign-ins the monitor is handed are stored whole, read back and counted: the fifth is a threat.
		await StepAsync("authentication analysis", async () =>
		{
			var detectedAt = 0;
			for (var i = 1; i <= 5; i++)
			{
				var analysis = await monitor.AnalyzeAuthenticationEventAsync(
					new AuthenticationEvent("probe-signin-" + i, DateTimeOffset.UtcNow, "probe-victim", "password", AuthenticationResult.InvalidCredentials) { IpAddress = "10.0.0.1" },
					CancellationToken.None).ConfigureAwait(false);
				Soft(!analysis.HasError, $"failed sign-in {i} analyzed without error: {analysis.ErrorMessage}");
				if (analysis.ThreatDetected && detectedAt == 0)
				{
					detectedAt = i;
				}
			}

			Soft(detectedAt == 5, "the failed sign-ins the monitor stored are read and counted: threat detected at sign-in " + detectedAt);
		}).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Classify("failed sign-in", await FirstSourceAsync(http, prefix + "-signins").ConfigureAwait(false), "eventId", "timestamp", "userId", "authenticationMethod", "result", "ipAddress", "success");
		Soft(await CountOrZeroAsync(http, prefix + "-signins").ConfigureAwait(false) == 5, "five failed sign-ins are stored");

		// 5. The detected threat is stored whole, and an alert is generated from it and stored pending.
		Classify("detected threat", await FirstSourceAsync(http, prefix + "-threats").ConfigureAwait(false), "threatId", "threatType", "severity", "description", "source", "detectedAt", "confidence");
		await StepAsync("alerts from stored threats", async () =>
		{
			var outside = await monitor.GenerateSecurityAlertsAsync(
				new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddDays(-3), EndTime = DateTimeOffset.UtcNow.AddDays(-2) },
				CancellationToken.None).ConfigureAwait(false);
			Soft(outside.AlertCount == 0, "no alert for a window that excludes the threat, found " + outside.AlertCount);
			var alerts = await monitor.GenerateSecurityAlertsAsync(
				new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow.AddHours(1) },
				CancellationToken.None).ConfigureAwait(false);
			Soft(alerts.AlertCount == 1, "one alert is generated from the stored threat in the window, found " + alerts.AlertCount);
		}).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		var pending = await FirstSourceAsync(http, prefix + "-alerts").ConfigureAwait(false);
		Classify("security alert", pending, "alertId", "alertType", "severity", "description", "detectedAt", "status");
		Soft(StatusOf(pending) == "Pending", "the generated alert is stored pending: status " + StatusOf(pending));

		// 6. The stored alert is processed once, marked, and not processed again.
		await StepAsync("alert processing", async () =>
		{
			var first = await monitor.ProcessSecurityAlertsAsync(CancellationToken.None).ConfigureAwait(false);
			Soft(first == 1 && responses == 1, $"the stored alert is processed once: processed {first}, automated responses {responses}");
			_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
			var processed = await FirstSourceAsync(http, prefix + "-alerts").ConfigureAwait(false);
			Soft(StatusOf(processed) == "Processed", "the processed alert is stored with its new status: " + Raw(processed));
			var second = await monitor.ProcessSecurityAlertsAsync(CancellationToken.None).ConfigureAwait(false);
			Soft(second == 0 && responses == 1, $"the processed alert is not processed again: processed {second}, automated responses {responses}");
		}).ConfigureAwait(false);

		// 7. An alert a host claimed and never completed, its lease long run out, is processed by the next pass.
		var abandoned = Guid.NewGuid();
		await PutAsync(
			http,
			$"/{prefix}-alerts/_doc/{abandoned}?refresh=true",
			$$"""{"alertId":"{{abandoned}}","alertType":"Malware","severity":"High","title":"","description":"claimed and abandoned","detectedAt":"{{now}}","timestamp":"{{now}}","status":"Claimed","claimedBy":"a-host-that-stopped","claimedAt":"2020-01-01T00:00:00.000+00:00"}""").ConfigureAwait(false);
		await StepAsync("abandoned claim", async () =>
		{
			var before = responses;
			var taken = await monitor.ProcessSecurityAlertsAsync(CancellationToken.None).ConfigureAwait(false);
			Soft(taken == 1 && responses == before + 1, $"an alert left claimed past its lease is processed by the next pass: processed {taken}, automated responses {responses - before}");
			var finished = await SourceOrNullAsync(http, $"/{prefix}-alerts/_source/{abandoned}").ConfigureAwait(false);
			Soft(StatusOf(finished) == "Processed", "the abandoned alert is stored processed, with its new claimant: " + Raw(finished));
		}).ConfigureAwait(false);

		// 8. Generating again over the same window stores no second alert for the same threat.
		await StepAsync("alerts generated twice", async () =>
		{
			var again = await monitor.GenerateSecurityAlertsAsync(
				new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow.AddHours(1) },
				CancellationToken.None).ConfigureAwait(false);
			_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
			var stored = await CountOrZeroAsync(http, prefix + "-alerts").ConfigureAwait(false);
			Soft(again.AlertCount == 1 && stored == 2, $"a second generation reports the existing alert and stores none: reported {again.AlertCount}, stored {stored} (one generated, one planted)");
		}).ConfigureAwait(false);

		// 9. The labels a monitored operation carries.
		await MonitoredLabelsAsync(uri, http, prefix).ConfigureAwait(false);
	}

	// The monitored client has two public registrations. The one that binds configuration is annotated as needing
	// reflection; what it does on this host is measured first. The one that takes a built client and an options
	// object binds nothing, and through it the labels of one monitored operation are required.
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The configuration-bound registration is called to measure what it does on this host.")]
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The configuration-bound registration is called to measure what it does on this host.")]
	private static async Task MonitoredLabelsAsync(Uri uri, HttpClient http, string prefix)
	{
		try
		{
			var bound = new ServiceCollection();
			_ = bound.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
			_ = bound.AddMonitoredResilientElasticsearchServices(new ConfigurationBuilder()
				.AddInMemoryCollection(new Dictionary<string, string?> { ["ElasticSearch:Url"] = uri.ToString() })
				.Build());
			await using var boundProvider = bound.BuildServiceProvider();
			_ = boundProvider.GetRequiredService<Excalibur.Data.ElasticSearch.Resilience.IResilientElasticsearchClient>();
			Console.WriteLine("MEASURED configuration-bound monitored registration: binds and resolves on this host");
		}
		catch (Exception ex)
		{
			var message = ex.Message.ReplaceLineEndings(" ");
			Soft(
				message.Contains("AddMonitoredResilientElasticsearchServices(client, options)", StringComparison.Ordinal),
				"MEASURED configuration-bound monitored registration: refused on this host, naming the registration to use instead: " + message);
		}

		var index = prefix + "-labels";
		await PutAsync(http, $"/{index}/_doc/doc-1?refresh=true", """{"n":1}""").ConfigureAwait(false);

		var stopped = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
		using var listener = new System.Diagnostics.ActivityListener
		{
			ShouldListenTo = static source => source.Name == "Excalibur.Data.ElasticSearch",
			Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
			ActivityStopped = stopped.Enqueue,
		};
		System.Diagnostics.ActivitySource.AddActivityListener(listener);

		var services = new ServiceCollection();
		_ = services.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
		_ = services.AddMonitoredResilientElasticsearchServices(
			new ElasticsearchClient(new ElasticsearchClientSettings(uri)),
			new ElasticsearchConfigurationOptions());
		await using var provider = services.BuildServiceProvider();

		await StepAsync("monitored operation", async () =>
		{
			var monitored = provider.GetRequiredService<Excalibur.Data.ElasticSearch.Resilience.IResilientElasticsearchClient>();
			var deleted = await monitored.DeleteAsync(new DeleteRequest(index, "doc-1"), CancellationToken.None).ConfigureAwait(false);
			Soft(deleted.IsValidResponse, "the monitored client deletes the document");
		}).ConfigureAwait(false);

		var delete = stopped.FirstOrDefault(static a => a.OperationName == "elasticsearch.delete");
		var deleteIndex = delete?.GetTagItem("elasticsearch.index.name") as string;
		var deleteDocument = delete?.GetTagItem("elasticsearch.document.id") as string;
		Soft(
			deleteIndex == index && deleteDocument == "doc-1",
			$"MEASURED monitored delete labels: index '{deleteIndex}', document '{deleteDocument}' (the request names '{index}' and 'doc-1')");
	}

	private static string? StatusOf(JsonElement? alert) =>
		alert is { } a && a.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null;

	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The view type is covered by the generated metadata passed to the store.")]
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The view type is covered by the generated metadata passed to the store.")]
	private static async Task ViewsAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;

		await using var store = new ElasticSearchMaterializedViewStore(
			client,
			Options.Create(new ElasticSearchMaterializedViewStoreOptions
			{
				NodeUri = Environment.GetEnvironmentVariable("PROBE_ELASTIC")!,
				ViewsIndexName = prefix + "-views",
				PositionsIndexName = prefix + "-positions",
				RefreshPolicy = "true",
			}),
			new ConsoleLog<ElasticSearchMaterializedViewStore>(),
			UntenantedContext.Instance,
			new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = ProbeViewJson.Default });

		// 1. The view document.
		await StepAsync("view save", async () => await store.SaveAsync("orders", "v-1", new OrderSummaryView("v-1", 3), CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
		var view = await FirstSourceAsync(http, prefix + "-views").ConfigureAwait(false);
		Classify("materialized view document", view, "tenantId", "viewName", "viewId", "data", "createdAt", "updatedAt");
		await StepAsync("view read", async () =>
		{
			var read = await store.GetAsync<OrderSummaryView>("orders", "v-1", CancellationToken.None).ConfigureAwait(false);
			Soft(read is { Id: "v-1", Count: 3 }, "the framework's read returns the saved view");
		}).ConfigureAwait(false);

		// 2. The position document.
		await StepAsync("position save", async () =>
			Soft(await store.SavePositionAsync("orders", 5, CancellationToken.None).ConfigureAwait(false) == ViewPositionSaveOutcome.Advanced, "position 5 saved")).ConfigureAwait(false);
		var position = await FirstSourceAsync(http, prefix + "-positions").ConfigureAwait(false);
		Classify("materialized view position document", position, "tenantId", "viewName", "position", "createdAt", "updatedAt");
		Soft(position is { } p && p.TryGetProperty("position", out var stored) && stored.ValueKind == JsonValueKind.Number && stored.GetInt64() == 5, "stored position is 5: " + Raw(position));
		await StepAsync("position read", async () =>
			Soft(await store.GetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false) == 5, "the framework's read returns position 5")).ConfigureAwait(false);
		await StepAsync("stale position refused", async () =>
			Soft(await store.SavePositionAsync("orders", 3, CancellationToken.None).ConfigureAwait(false) == ViewPositionSaveOutcome.RefusedAsStale, "a lower position is refused as stale")).ConfigureAwait(false);
		await StepAsync("position reset", async () =>
		{
			await store.ResetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false);
			Soft(await store.GetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false) is null, "a reset position reads back as absent");
		}).ConfigureAwait(false);
	}

	private static async Task ProjectionErrorsAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;
		var index = prefix + "-projection-errors";

		await using var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();
		var handler = new ProjectionErrorHandler(
			client,
			Options.Create(new ElasticsearchConfigurationOptions
			{
				Projections = new ElasticSearchProjectionManagementOptions { ErrorHandling = new ProjectionErrorHandlingOptions { ErrorIndexName = index } },
			}),
			new ConsoleLog<ProjectionErrorHandler>(),
			metrics.GetRequiredService<IMeterFactory>());

		// 1. A single error record.
		await StepAsync("projection error write", () => handler.HandleProjectionErrorAsync(
			new ProjectionErrorContext
			{
				ProjectionType = "OrderSummary",
				OperationType = "index",
				Exception = new InvalidOperationException("mapping conflict"),
				DocumentId = "doc-1",
				IndexName = "orders",
				AttemptCount = 3,
				Metadata = new Dictionary<string, object> { ["shard"] = "s-1" },
			},
			CancellationToken.None)).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		var single = await FirstSourceAsync(http, index).ConfigureAwait(false);
		Classify("projection error record", single, "id", "timestamp", "projectionType", "operationType", "documentId", "indexName", "errorMessage", "exceptionDetails", "attemptCount", "isResolved", "metadata");

		// 2. Bulk failures are stored one record each.
		await StepAsync("projection bulk error write", () => handler.HandleBulkOperationErrorsAsync(
			new BulkOperationErrorContext
			{
				ProjectionType = "OrderSummary",
				OperationType = "bulk",
				IndexName = "orders",
				TotalDocuments = 2,
				SuccessfulDocuments = 0,
				Failures =
				[
					new BulkOperationFailure { DocumentId = "doc-2", ErrorMessage = "rejected", ErrorType = "mapper_parsing_exception" },
					new BulkOperationFailure { DocumentId = "doc-3", ErrorMessage = "rejected", ErrorType = "mapper_parsing_exception" },
				],
			},
			CancellationToken.None)).ConfigureAwait(false);
		_ = await client.Indices.RefreshAsync(Indices.All).ConfigureAwait(false);
		Soft(await CountOrZeroAsync(http, index).ConfigureAwait(false) == 3, "three error records are stored");
		Classify("projection error record (bulk)", await FirstSourceAsync(http, index, "documentId", "doc-2").ConfigureAwait(false), "id", "timestamp", "projectionType", "operationType", "documentId", "indexName", "errorMessage", "exceptionDetails", "attemptCount", "isResolved");

		// 3. The framework's read and its resolve.
		await StepAsync("projection error read", async () =>
		{
			var all = await handler.GetProjectionErrorsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), "OrderSummary", 10, CancellationToken.None).ConfigureAwait(false);
			Soft(all.Count() == 3, "the framework's read returns the three records by projection type, found " + all.Count());
			var none = await handler.GetProjectionErrorsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), "Other", 10, CancellationToken.None).ConfigureAwait(false);
			Soft(!none.Any(), "the framework's read returns nothing for another projection type");
		}).ConfigureAwait(false);
		await StepAsync("projection error resolve", async () =>
		{
			var id = single is { } s && s.TryGetProperty("id", out var value) ? value.GetString() : null;
			var resolved = id is null ? 0 : await handler.MarkErrorsAsResolvedAsync([id], CancellationToken.None).ConfigureAwait(false);
			Soft(resolved == 1, "one record marked resolved by its stored id, found " + resolved);
		}).ConfigureAwait(false);
	}

	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The only public registration of the rebuild manager binds configuration; the section bound here is empty.")]
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The only public registration of the rebuild manager binds configuration; the section bound here is empty.")]
	private static async Task RebuildAsync()
	{
		var (client, http, prefix) = Elastic();
		using var httpScope = http;

		var services = new ServiceCollection();
		_ = services.AddSingleton(client);
		_ = services.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
		_ = services.AddMetrics();
		_ = services.AddSingleton<IIndexAliasManager>(new IndexAliasManager(client, new ConsoleLog<IndexAliasManager>()));
		_ = services.AddElasticSearchProjectionManagement(new ConfigurationBuilder().Build());
		await using var provider = services.BuildServiceProvider();
		var manager = provider.GetRequiredService<IProjectionRebuildManager>();

		var source = prefix + "-rebuild-source";
		await PutAsync(http, $"/{source}/_doc/1?refresh=true", """{"n":1}""").ConfigureAwait(false);
		await PutAsync(http, $"/{source}/_doc/2?refresh=true", """{"n":2}""").ConfigureAwait(false);

		string? operationId = null;
		await StepAsync("rebuild start", async () =>
		{
			var started = await manager.StartRebuildAsync(new ProjectionRebuildRequest { ProjectionType = typeof(OrderSummaryView), SourceIndexName = source, TargetIndexName = prefix + "-rebuild-target", UseAliasing = false }, CancellationToken.None).ConfigureAwait(false);
			Soft(started.Started, "rebuild started: " + started.Message);
			operationId = started.OperationId;
		}).ConfigureAwait(false);
		if (operationId is null)
		{
			return;
		}

		// The operation document is rewritten when the copy finishes; wait for that over plain HTTP.
		JsonElement? operation = null;
		for (var i = 0; i < 40; i++)
		{
			operation = await FirstSourceAsync(http, "*-rebuild-operations", "_id", operationId).ConfigureAwait(false);
			if (operation is { } o && o.TryGetProperty("completedAt", out var completed) && completed.ValueKind == JsonValueKind.String)
			{
				break;
			}

			await Task.Delay(500).ConfigureAwait(false);
		}

		Classify("rebuild operation document", operation, "operationId", "projectionType", "targetIndexName", "sourceIndexName", "state", "startedAt", "completedAt", "totalDocuments", "processedDocuments", "percentComplete");

		await StepAsync("rebuild status read", async () =>
		{
			var status = await manager.GetRebuildStatusAsync(operationId, CancellationToken.None).ConfigureAwait(false);
			Soft(
				status.State == RebuildState.Completed && status.ProcessedDocuments == 2 && status.TotalDocuments == 2 && status.ProjectionType.EndsWith(nameof(OrderSummaryView), StringComparison.Ordinal),
				$"the framework's read returns the finished operation: state={status.State} processed={status.ProcessedDocuments} total={status.TotalDocuments} type={status.ProjectionType}");
		}).ConfigureAwait(false);
		await StepAsync("rebuild list read", async () =>
		{
			var listed = (await manager.ListRebuildOperationsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), null, CancellationToken.None).ConfigureAwait(false)).ToList();
			Soft(listed.Any(l => l.OperationId == operationId && l.State == RebuildState.Completed), "the framework's list returns the finished operation, found " + listed.Count);
		}).ConfigureAwait(false);

		// A move behind an alias that does not exist yet: the rebuild creates the alias on the index it filled.
		var alias = prefix + "-rebuild-alias";
		string? aliasedOperationId = null;
		await StepAsync("rebuild start with aliasing", async () =>
		{
			var started = await manager.StartRebuildAsync(ProjectionRebuildRequest.ForIndexMove(typeof(OrderSummaryView), source, alias), CancellationToken.None).ConfigureAwait(false);
			Soft(started.Started, "rebuild with aliasing started: " + started.Message);
			aliasedOperationId = started.OperationId;
		}).ConfigureAwait(false);
		if (aliasedOperationId is null)
		{
			return;
		}

		await StepAsync("rebuild with aliasing status read", async () =>
		{
			var status = await manager.GetRebuildStatusAsync(aliasedOperationId, CancellationToken.None).ConfigureAwait(false);
			for (var i = 0; i < 40 && status.State == RebuildState.InProgress; i++)
			{
				await Task.Delay(500).ConfigureAwait(false);
				status = await manager.GetRebuildStatusAsync(aliasedOperationId, CancellationToken.None).ConfigureAwait(false);
			}

			Soft(status.State == RebuildState.Completed, $"the rebuild behind an alias that did not exist yet completes: state={status.State} error={status.LastError}");
			Soft(await CountOrZeroAsync(http, alias).ConfigureAwait(false) == 2, "the alias reads the two moved documents");
		}).ConfigureAwait(false);
	}

	private static ElasticsearchDeadLetterHandler DeadLetters(ElasticsearchClient client, string prefix, IJsonTypeInfoResolver? resolver) => new(
		client,
		Options.Create(DeadLetterOptions(prefix, resolver)),
		new ConsoleLog<ElasticsearchDeadLetterHandler>());

	private static ElasticsearchDeadLetterOptions DeadLetterOptions(string prefix, IJsonTypeInfoResolver? resolver) =>
		new() { DeadLetterIndexPrefix = prefix, PayloadTypeInfoResolver = resolver };

	// Records the storage state of one document family in the words the report uses.
	private static void Classify(string family, JsonElement? source, params string[] fields)
	{
		if (source is not { } document)
		{
			Soft(false, $"MEASURED {family}: NOT STORED (no document found)");
			return;
		}

		var missing = fields
			.Where(field => !document.TryGetProperty(field, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
			.ToList();
		var state = missing.Count == 0 ? "stored whole" : missing.Count == fields.Length ? "STORED EMPTY" : "STORED PARTIAL, missing " + string.Join(",", missing);
		Soft(missing.Count == 0, $"MEASURED {family}: {state}: {Raw(source)}");
	}

	private static string Raw(JsonElement? source) => source is { } s ? s.GetRawText() : "(nothing)";

	private static void Soft(bool condition, string what)
	{
		if (condition)
		{
			_checks++;
			Console.WriteLine("ok: " + what);
		}
		else
		{
			_failures++;
			Console.WriteLine("NOT OK: " + what);
		}
	}

	private static async Task StepAsync(string name, Func<Task> step)
	{
		try
		{
			await step().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Soft(false, $"{name} threw {ex.GetType().FullName}: {ex.Message}");
		}
	}

	private static async Task PutAsync(HttpClient http, string path, string json)
	{
		using var content = new StringContent(json, Encoding.UTF8, "application/json");
		using var put = await http.PutAsync(new Uri(path, UriKind.Relative), content).ConfigureAwait(false);
		_ = put.EnsureSuccessStatusCode();
	}

	private static async Task<JsonElement?> SourceOrNullAsync(HttpClient http, string path)
	{
		using var response = await http.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			return null;
		}

		using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
		return document.RootElement.Clone();
	}

	// The _source of the first document in an index, optionally the first one that has a field (with a value).
	private static async Task<JsonElement?> FirstSourceAsync(HttpClient http, string index, string? field = null, string? value = null)
	{
		var query = field is null ? string.Empty
			: value is null ? "&q=" + Uri.EscapeDataString($"_exists_:{field}")
			: "&q=" + Uri.EscapeDataString($"{field}:\"{value}\"");
		var result = await SourceOrNullAsync(http, $"/{index}/_search?size=1&ignore_unavailable=true{query}").ConfigureAwait(false);
		if (result is { } r && r.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var hits) && hits.GetArrayLength() > 0)
		{
			return hits[0].GetProperty("_source").Clone();
		}

		return null;
	}

	private static async Task<int> CountOrZeroAsync(HttpClient http, string index) =>
		await SourceOrNullAsync(http, $"/{index}/_count").ConfigureAwait(false) is { } r && r.TryGetProperty("count", out var count) ? count.GetInt32() : 0;
}

/// <summary>Prints warnings and errors the framework logs, so a write it swallowed is visible in the run.</summary>
internal sealed class ConsoleLog<T> : ILogger<T>
{
	public IDisposable? BeginScope<TState>(TState state)
		where TState : notnull => null;

	public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		if (logLevel >= LogLevel.Warning)
		{
			var line = $"log {logLevel}: {formatter(state, exception)} {exception?.GetType().Name}: {exception?.Message}";
			line = line.ReplaceLineEndings(" ");
			Console.WriteLine(line[..Math.Min(line.Length, 600)]);
		}
	}
}

internal sealed record OrderSummaryView(string Id, int Count);

internal sealed class UncoveredOrder
{
	public string Reference { get; set; } = string.Empty;

	public int Lines { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderSummaryView))]
internal sealed partial class ProbeViewJson : JsonSerializerContext;
