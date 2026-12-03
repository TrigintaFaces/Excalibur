// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.MaterializedViews;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Security;
using Excalibur.Dispatch;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Conformance;

/// <summary>
/// Pins the stored JSON of the other documents this package writes for itself (dead letters, security audit
/// events, security monitoring, materialized views, projection errors, rebuild operations) and the reads that
/// consume them, against a real Elasticsearch. The expected strings are what the components stored when they
/// handed their documents to the client's default source serializer; an index written by an earlier version must
/// stay readable, so a renamed field or a changed value format fails here.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed partial class DocumentFamilyStoredDocumentShould : IAsyncDisposable
{
	private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);

	private readonly Uri _uri;
	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "familyshape-" + Guid.NewGuid().ToString("N");

	public DocumentFamilyStoredDocumentShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_uri = new Uri(fixture.ConnectionString);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(_uri).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	public async ValueTask DisposeAsync() =>
		_ = await _client.Indices.DeleteAsync(_prefix + "-*", CancellationToken.None).ConfigureAwait(false);

	[Fact]
	public async Task StoreADeadLetter_WithTheSameFieldsAndFormats_AndCountItForRetry()
	{
		var handler = new ElasticsearchDeadLetterHandler(
			_client,
			Options.Create(new ElasticsearchDeadLetterOptions { DeadLetterIndexPrefix = _prefix + "-dl" }),
			NullLogger<ElasticsearchDeadLetterHandler>.Instance);

		await handler.HandleDeadLetterAsync(
			new FailedOrder { OrderId = "o-1", Note = "say \"hi\" caf\u00E9", Amount = 12.50m, Colour = OrderColour.Green },
			new InvalidOperationException("boom"),
			CancellationToken.None);

		var index = $"{_prefix}-dl-{DateTimeOffset.UtcNow:yyyy-MM}";
		await RefreshAsync(index);
		Normalize(await FirstSourceAsync(index)).ShouldBe(
			"""{"originalDocument":{"orderId":"o-1","note":"say \u0022hi\u0022 caf\u00E9","amount":12.50,"colour":"Green"},"errorMessage":"boom","errorType":"InvalidOperationException","timestamp":"<time>","retryCount":0}""");

		(await handler.RetryDeadLettersAsync(index, 10, CancellationToken.None)).ShouldBe(1);
	}

	[Fact]
	public async Task StoreASecurityAuditEvent_WithTheSameFieldsAndFormats_AndReadItBackWhole()
	{
		var id = "audit-" + Guid.NewGuid().ToString("N");
		var user = "user-" + Guid.NewGuid().ToString("N");
		var adapter = new SecurityAuditStoreAdapter(_client);
		_ = await adapter.EnsureAuditIndexTemplateAsync(CancellationToken.None);

		var result = await adapter.BulkAppendEventsAsync(
			[
				new SecurityAuditEvent
				{
					EventId = id,
					Timestamp = At,
					EventType = SecurityAuditEventType.Authentication,
					Severity = SecurityEventSeverity.Medium,
					Source = "probe",
					UserId = user,
					SourceIpAddress = "10.0.0.1",
					Details = new Dictionary<string, object>(StringComparer.Ordinal)
					{
						["Result"] = "Success",
						["Success"] = true,
						["When"] = At,
						["Context"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["k"] = "v" },
					},
					IntegrityHash = "tag",
				},
			],
			CancellationToken.None);
		result.Success.ShouldBeTrue(result.ErrorDetails);

		var index = $"security-audit-{DateTimeOffset.UtcNow:yyyy-MM}";
		(await SourceAsync(index, id)).ShouldBe(
			"{\"eventId\":\"" + id + "\",\"timestamp\":\"2026-01-02T03:04:05.678+00:00\",\"eventType\":\"Authentication\",\"severity\":\"Medium\",\"source\":\"probe\",\"userId\":\"" + user
			+ "\",\"sourceIpAddress\":\"10.0.0.1\",\"details\":{\"Result\":\"Success\",\"Success\":true,\"When\":\"2026-01-02T03:04:05.678+00:00\",\"Context\":{\"k\":\"v\"}},\"integrityHash\":\"tag\"}");

		await RefreshAsync(index);
		var query = new SecurityAuditQueryService(_client, new AuditOptions(), [], NullLogger.Instance);
		var read = (await query.SearchAuditEventsAsync(new AuditSearchCriteria { UserId = user }, CancellationToken.None)).ShouldHaveSingleItem();
		read.EventId.ShouldBe(id);
		read.Timestamp.ShouldBe(At);
		read.EventType.ShouldBe(SecurityAuditEventType.Authentication);
		read.Severity.ShouldBe(SecurityEventSeverity.Medium);
		read.Source.ShouldBe("probe");
		read.UserId.ShouldBe(user);
		read.SourceIpAddress.ShouldBe("10.0.0.1");
		read.UserAgent.ShouldBeNull();
		read.IntegrityHash.ShouldBe("tag");
		read.Details.Keys.Order(StringComparer.Ordinal).ShouldBe(["Context", "Result", "Success", "When"]);
		read.Details["Result"].ToString().ShouldBe("Success");
	}

	[Fact]
	public async Task StoreMonitoringDocuments_WithTheSameFieldsAndFormats_AndReadTheStoredOnes()
	{
		// The monitor's options name its indices; the client is given no default index and no type mapping.
		var prefix = _prefix + "-mon";
		var monitor = new SecurityMonitor(
			Options.Create(new SecurityMonitoringOptions { Indices = new SecurityMonitoringIndexOptions { Prefix = prefix } }),
			_client,
			NullLogger<SecurityMonitor>.Instance);

		await monitor.MonitorSecurityEventAsync(new SecurityMonitoringEvent { EventType = "login", Timestamp = At, Details = "d" }, CancellationToken.None);
		await RefreshAsync(prefix + "-monitoring");
		(await FirstSourceAsync(prefix + "-monitoring")).ShouldBe("""{"eventType":"login","timestamp":"2026-01-02T03:04:05.678+00:00","details":"d"}""");

		// The alert the monitor stores for a detected threat: pending until it is processed.
		var alerts = (await monitor.GenerateSecurityAlertsAsync(
			[new DetectedThreat { ThreatId = Guid.NewGuid(), ThreatType = "Malware", Severity = "HIGH", Description = "planted", DetectedAt = At, Confidence = 0.9 }],
			SecurityRiskLevel.Low,
			CancellationToken.None)).ToList();
		alerts.ShouldHaveSingleItem().AlertType.ShouldBe("Malware");
		await RefreshAsync(prefix + "-alerts");
		Normalize(await FirstSourceAsync(prefix + "-alerts")).ShouldBe(
			"""{"alertId":"<guid>","alertType":"Malware","severity":"High","title":"","description":"Security threat detected: Malware - planted","detectedAt":"<time>","timestamp":"<time>","status":"Pending","isAcknowledged":false,"isResolved":false,"context":{},"recommendedActions":[],"relatedAlerts":[]}""");

		// Processing changes the alert's status and records who claimed it and when, and nothing else. The alert
		// is stored under its alert identifier.
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		ClaimantPattern().Replace(Normalize(await SourceAsync(prefix + "-alerts", alerts[0].AlertId.ToString())), "\"claimedBy\":\"<claimant>\"").ShouldBe(
			"""{"alertId":"<guid>","alertType":"Malware","severity":"High","title":"","description":"Security threat detected: Malware - planted","detectedAt":"<time>","timestamp":"<time>","status":"Processed","isAcknowledged":false,"isResolved":false,"context":{},"recommendedActions":[],"relatedAlerts":[],"claimedBy":"<claimant>","claimedAt":"<time>"}""");

		// The threat indicators the monitor stores.
		var update = await monitor.UpdateThreatIntelligenceAsync(
			new ThreatIntelligenceUpdateRequest
			{
				SourceName = "feed",
				ThreatIndicators = [new ThreatIndicator { Type = "ip", Value = "203.0.113.9", ThreatLevel = "high", Description = "scanner" }],
			},
			CancellationToken.None);
		update.Success.ShouldBeTrue(string.Join(";", update.Errors));
		update.IndicatorsUpdated.ShouldBe(1);
		await RefreshAsync(prefix + "-indicators");
		(await FirstSourceAsync(prefix + "-indicators")).ShouldBe(
			"""{"type":"ip","value":"203.0.113.9","threatLevel":"high","description":"scanner"}""");

		// A failed sign-in the monitor is handed is stored under its event identifier. One dated outside the last
		// 30 days is stored and not counted.
		var victim = "victim-" + Guid.NewGuid().ToString("N");
		SecurityAnalysisResult? analysis = null;
		for (var i = 0; i < 5; i++)
		{
			analysis = await monitor.AnalyzeAuthenticationEventAsync(
				new AuthenticationEvent("signin-" + i, At, victim, "password", AuthenticationResult.InvalidCredentials) { IpAddress = "10.0.0.1" },
				CancellationToken.None);
			analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
		}

		analysis!.ThreatDetected.ShouldBeFalse();
		(await SourceAsync(prefix + "-signins", "signin-0")).ShouldBe(
			"{\"eventId\":\"signin-0\",\"timestamp\":\"2026-01-02T03:04:05.678+00:00\",\"userId\":\"" + victim
			+ "\",\"authenticationMethod\":\"password\",\"result\":\"InvalidCredentials\",\"ipAddress\":\"10.0.0.1\",\"id\":\"signin-0\",\"success\":false}");

		// Recent ones are read back and counted.
		for (var i = 0; i < 5; i++)
		{
			analysis = await monitor.AnalyzeAuthenticationEventAsync(
				new AuthenticationEvent("recent-" + i, DateTimeOffset.UtcNow, victim, "password", AuthenticationResult.InvalidCredentials),
				CancellationToken.None);
			analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
		}

		analysis.ThreatDetected.ShouldBeTrue();

		// The threat the monitor stores when it detects one.
		await RefreshAsync(prefix + "-threats");
		Normalize(await FirstSourceAsync(prefix + "-threats")).ShouldBe(
			"{\"threatId\":\"<guid>\",\"threatType\":\"UnauthorizedAccess\",\"severity\":\"High\",\"description\":\"Multiple failed login attempts detected for user " + victim
			+ "\",\"source\":\"ElasticsearchSecurityMonitor\",\"detectedAt\":\"<time>\",\"confidence\":1.0}");
		(await monitor.AnalyzeAuthenticationEventAsync(
			new AuthenticationEvent("b-new", DateTimeOffset.UtcNow, "nobody-" + victim, "password", AuthenticationResult.InvalidCredentials),
			CancellationToken.None)).ThreatDetected.ShouldBeFalse();
	}

	[Fact]
	public async Task StoreAViewAndItsPosition_WithTheSameFieldsAndFormats_AndReadThemBack()
	{
		var views = _prefix + "-views";
		var positions = _prefix + "-positions";
		await using var store = new ElasticSearchMaterializedViewStore(
			_client,
			Options.Create(new ElasticSearchMaterializedViewStoreOptions { NodeUri = _uri.ToString(), ViewsIndexName = views, PositionsIndexName = positions, RefreshPolicy = "true" }),
			NullLogger<ElasticSearchMaterializedViewStore>.Instance,
			UntenantedContext.Instance);

		await store.SaveAsync("orders", "v-1", new FailedOrder { OrderId = "o-1", Amount = 1m }, CancellationToken.None);
		Normalize(await FirstSourceAsync(views)).ShouldBe(
			"""{"tenantId":"<tenant>","viewName":"orders","viewId":"v-1","data":"{\u0022orderId\u0022:\u0022o-1\u0022,\u0022note\u0022:null,\u0022amount\u0022:1,\u0022colour\u0022:0}","createdAt":"<time>","updatedAt":"<time>"}"""
				.Replace("<tenant>", TenantOf(await FirstSourceAsync(views)), StringComparison.Ordinal));
		(await store.GetAsync<FailedOrder>("orders", "v-1", CancellationToken.None))!.OrderId.ShouldBe("o-1");

		(await store.SavePositionAsync("orders", 5, CancellationToken.None)).ShouldBe(Excalibur.EventSourcing.ViewPositionSaveOutcome.Advanced);
		// The position document is written by a server-side script, so its field order is the server's.
		using (var position = System.Text.Json.JsonDocument.Parse(await FirstSourceAsync(positions)))
		{
			position.RootElement.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal)
				.ShouldBe(["createdAt", "position", "tenantId", "updatedAt", "viewName"]);
			position.RootElement.GetProperty("position").GetRawText().ShouldBe("5");
			position.RootElement.GetProperty("viewName").GetString().ShouldBe("orders");
		}

		(await store.GetPositionAsync("orders", CancellationToken.None)).ShouldBe(5);
		(await store.SavePositionAsync("orders", 3, CancellationToken.None)).ShouldBe(Excalibur.EventSourcing.ViewPositionSaveOutcome.RefusedAsStale);
		(await store.SavePositionAsync("orders", 9, CancellationToken.None)).ShouldBe(Excalibur.EventSourcing.ViewPositionSaveOutcome.Advanced);
		(await store.GetPositionAsync("orders", CancellationToken.None)).ShouldBe(9);
		await store.ResetPositionAsync("orders", CancellationToken.None);
		(await store.GetPositionAsync("orders", CancellationToken.None)).ShouldBeNull();
	}

	[Fact]
	public async Task StoreProjectionErrors_WithTheSameFieldsAndFormats_AndReadAndResolveThem()
	{
		var index = _prefix + "-errors";
		await using var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();
		var handler = new ProjectionErrorHandler(
			_client,
			Options.Create(new ElasticsearchConfigurationOptions
			{
				Projections = new ElasticSearchProjectionManagementOptions { ErrorHandling = new ProjectionErrorHandlingOptions { ErrorIndexName = index } },
			}),
			NullLogger<ProjectionErrorHandler>.Instance,
			metrics.GetRequiredService<IMeterFactory>());

		await handler.HandleProjectionErrorAsync(
			new ProjectionErrorContext
			{
				ProjectionType = "OrderSummary",
				OperationType = "index",
				Exception = new InvalidOperationException("mapping conflict"),
				DocumentId = "doc-1",
				IndexName = "orders",
				AttemptCount = 3,
				Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["shard"] = "s-1", ["n"] = 2 },
			},
			CancellationToken.None);
		await RefreshAsync(index);
		var single = await FirstSourceAsync(index);
		Normalize(single).ShouldBe(
			"""{"id":"<guid>","timestamp":"<time>","projectionType":"OrderSummary","operationType":"index","documentId":"doc-1","indexName":"orders","errorMessage":"mapping conflict","exceptionDetails":"System.InvalidOperationException: mapping conflict","attemptCount":3,"isResolved":false,"metadata":{"shard":"s-1","n":2}}""");

		await handler.HandleBulkOperationErrorsAsync(
			new BulkOperationErrorContext
			{
				ProjectionType = "OrderSummary",
				OperationType = "bulk",
				IndexName = "orders",
				TotalDocuments = 1,
				SuccessfulDocuments = 0,
				Failures = [new BulkOperationFailure { DocumentId = "doc-2", ErrorMessage = "rejected", ErrorType = "mapper_parsing_exception" }],
			},
			CancellationToken.None);
		await RefreshAsync(index);
		Normalize(await FirstSourceAsync(index, "documentId:doc-2")).ShouldBe(
			"""{"id":"<guid>","timestamp":"<time>","projectionType":"OrderSummary","operationType":"bulk","documentId":"doc-2","indexName":"orders","errorMessage":"rejected","exceptionDetails":"mapper_parsing_exception","attemptCount":1,"isResolved":false}""");

		var read = (await handler.GetProjectionErrorsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), "OrderSummary", 10, CancellationToken.None)).ToList();
		read.Count.ShouldBe(2);
		var first = read.Single(static r => r.DocumentId == "doc-1");
		first.ProjectionType.ShouldBe("OrderSummary");
		first.OperationType.ShouldBe("index");
		first.IndexName.ShouldBe("orders");
		first.ErrorMessage.ShouldBe("mapping conflict");
		first.ExceptionDetails.ShouldBe("System.InvalidOperationException: mapping conflict");
		first.AttemptCount.ShouldBe(3);
		first.IsResolved.ShouldBeFalse();
		first.Metadata.ShouldNotBeNull().Keys.Order(StringComparer.Ordinal).ShouldBe(["n", "shard"]);
		(DateTimeOffset.UtcNow - first.Timestamp).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(5));
		(await handler.GetProjectionErrorsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), "Other", 10, CancellationToken.None)).ShouldBeEmpty();

		(await handler.MarkErrorsAsResolvedAsync([first.Id], CancellationToken.None)).ShouldBe(1);
		await RefreshAsync(index);
		var resolved = (await handler.GetProjectionErrorsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), null, 10, CancellationToken.None))
			.Single(r => r.Id == first.Id);
		resolved.IsResolved.ShouldBeTrue();
		resolved.ResolvedAt.ShouldNotBeNull();
	}

	[Fact]
	public async Task StoreARebuildOperation_WithTheSameFieldsAndFormats_AndReadItBack()
	{
		var manager = new ProjectionRebuildManager(
			_client,
			new IndexAliasManager(_client, NullLogger<IndexAliasManager>.Instance),
			Options.Create(new ElasticSearchProjectionManagementOptions { IndexPrefix = _prefix }),
			new ServiceCollection().AddOptions().BuildServiceProvider().GetRequiredService<IOptionsMonitor<Excalibur.Data.ElasticSearch.Projections.ElasticSearchProjectionStoreOptions>>(),
			NullLogger<ProjectionRebuildManager>.Instance);

		var source = _prefix + "-source";
		await PutAsync(source, "1", """{"n":1}""");
		await PutAsync(source, "2", """{"n":2}""");

		var request = new ProjectionRebuildRequest
		{
			ProjectionType = typeof(FailedOrder),
			SourceIndexName = source,
			TargetIndexName = _prefix + "-target",
			UseAliasing = false,
			Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["reason"] = "test" },
		};
		var started = await manager.StartRebuildAsync(request, CancellationToken.None);
		started.Started.ShouldBeTrue(started.Message);

		ProjectionRebuildStatus? status = null;
		for (var i = 0; i < 100; i++)
		{
			status = await manager.GetRebuildStatusAsync(started.OperationId, CancellationToken.None);
			if (status.State == RebuildState.Completed)
			{
				break;
			}

			await Task.Delay(100);
		}

		status.ShouldNotBeNull();
		status.State.ShouldBe(RebuildState.Completed, status.LastError);
		status.ProjectionType.ShouldBe(typeof(FailedOrder).FullName);
		status.TotalDocuments.ShouldBe(2);
		status.ProcessedDocuments.ShouldBe(2);
		status.PercentComplete.ShouldBe(100);
		status.CompletedAt.ShouldNotBeNull();
		status.StartedAt.ShouldBe(started.StartedAt, TimeSpan.FromMilliseconds(1));

		NumberPattern().Replace(Normalize(await SourceAsync(_prefix + "-rebuild-operations", started.OperationId)), "\"documentsPerSecond\":<n>").ShouldBe(
			"{\"operationId\":\"" + started.OperationId + "\",\"projectionType\":\"" + typeof(FailedOrder).FullName!.Replace("+", "\\u002B", StringComparison.Ordinal) + "\",\"targetIndexName\":\"" + _prefix + "-target\",\"sourceIndexName\":\"" + source
			+ "\",\"state\":\"Completed\",\"startedAt\":\"<time>\",\"completedAt\":\"<time>\",\"totalDocuments\":2,\"processedDocuments\":2,\"failedDocuments\":0,\"percentComplete\":100.0,\"documentsPerSecond\":<n>,\"estimatedTimeRemainingMs\":0.0,\"metadata\":{\"reason\":\"test\"}}");

		var listed = (await manager.ListRebuildOperationsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), typeof(FailedOrder).FullName, CancellationToken.None)).ToList();
		listed.ShouldHaveSingleItem().OperationId.ShouldBe(started.OperationId);
		listed[0].State.ShouldBe(RebuildState.Completed);
		listed[0].ProcessedDocuments.ShouldBe(2);

		(await manager.CancelRebuildAsync(started.OperationId, CancellationToken.None)).ShouldBeTrue();
	}

	private static string TenantOf(string source)
	{
		using var document = System.Text.Json.JsonDocument.Parse(source);
		return document.RootElement.GetProperty("tenantId").GetString()!;
	}

	// Timestamps and generated identifiers differ per run; their field, position and format are still pinned.
	private static string Normalize(string source) =>
		GuidPattern().Replace(TimePattern().Replace(source, "\"<time>\""), "\"<guid>\"");

	[GeneratedRegex("\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?\\+00:00\"")]
	private static partial Regex TimePattern();

	[GeneratedRegex("\"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\"")]
	private static partial Regex GuidPattern();

	[GeneratedRegex("\"documentsPerSecond\":[0-9.E+-]+")]
	private static partial Regex NumberPattern();

	[GeneratedRegex("\"claimedBy\":\"[^\"]+\"")]
	private static partial Regex ClaimantPattern();

	private async Task RefreshAsync(string indices) =>
		(await _client.Indices.RefreshAsync(indices, CancellationToken.None)).IsValidResponse.ShouldBeTrue();

	private async Task PutAsync(string index, string id, string json)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.PUT,
			$"/{index}/_doc/{Uri.EscapeDataString(id)}?refresh=true",
			PostData.String(json),
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
	}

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

	// The stored bytes of the first document a query matches. _source is returned verbatim inside a search hit.
	private async Task<string> FirstSourceAsync(string index, string? query = null)
	{
		var response = await _client.Transport.RequestAsync<StringResponse>(
			Elastic.Transport.HttpMethod.GET,
			$"/{index}/_search?size=1&filter_path=hits.hits._id" + (query is null ? string.Empty : "&q=" + Uri.EscapeDataString(query)),
			CancellationToken.None);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = System.Text.Json.JsonDocument.Parse(response.Body);
		document.RootElement.TryGetProperty("hits", out var hits).ShouldBeTrue("no document matched in " + index);
		return await SourceAsync(index, hits.GetProperty("hits")[0].GetProperty("_id").GetString()!);
	}

	private sealed class FailedOrder
	{
		public string OrderId { get; set; } = string.Empty;

		public string? Note { get; set; }

		public decimal Amount { get; set; }

		public OrderColour Colour { get; set; }
	}

	private enum OrderColour
	{
		Red,
		Green,
	}
}
