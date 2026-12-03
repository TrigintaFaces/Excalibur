// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.Security;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Security;

/// <summary>
/// The claim on a security alert, against a real Elasticsearch, with every interleaving forced by driving the
/// monitor's own store steps in order: an alert whose claimant stopped before responding is processed once its
/// lease has run out and not before; one of two hosts claims an alert; a host whose claim was taken over cannot
/// complete it; a response that throws leaves the alert claimed. Also: one alert per threat however often alerts
/// are generated, a risk read that says when it was cut, and the retention of stored failed sign-ins.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class SecurityMonitorAlertClaimShould : IAsyncDisposable
{
	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "alertclaim-" + Guid.NewGuid().ToString("N");

	public SecurityMonitorAlertClaimShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.ConnectionString)).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	private string Alerts => _prefix + "-alerts";

	private string Threats => _prefix + "-threats";

	private string SignIns => _prefix + "-signins";

	private string Events => _prefix + "-events";

	public async ValueTask DisposeAsync() =>
		_ = await SendAsync(Elastic.Transport.HttpMethod.DELETE, $"/{_prefix}-*?expand_wildcards=all", null).ConfigureAwait(false);

	[Fact]
	public async Task ProcessAnAlertWhoseClaimantStoppedBeforeResponding_OnceItsLeaseHasRunOut_AndNotBefore()
	{
		var stopped = Monitor();
		var survivor = Monitor();
		var responses = 0;
		survivor.AutomatedResponseTriggered += (_, _) => responses++;

		// The first host claims the alert and stops: no response, no completion.
		_ = await stopped.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None);
		await RefreshAsync(Alerts);
		(await stopped.TryClaimAlertAsync(await OnlyClaimableAsync(stopped), CancellationToken.None)).ShouldNotBeNull();
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Claimed"]);

		// Safety: inside the lease the claim is honoured.
		(await survivor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		responses.ShouldBe(0);

		// Liveness: once the lease has run out, the next pass processes the alert. It was not lost.
		await LetTheLeaseRunOutAsync();
		(await survivor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		responses.ShouldBe(1);
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Processed"]);
		(await survivor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		responses.ShouldBe(1);
	}

	[Fact]
	public async Task LetOneOfTwoHostsClaimAnAlertTheyBothRead()
	{
		var first = Monitor();
		var second = Monitor();
		_ = await first.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None);
		await RefreshAsync(Alerts);

		// Both hosts read the alert pending before either claims it.
		var readByFirst = await OnlyClaimableAsync(first);
		var readBySecond = await OnlyClaimableAsync(second);

		(await first.TryClaimAlertAsync(readByFirst, CancellationToken.None)).ShouldNotBeNull();
		(await second.TryClaimAlertAsync(readBySecond, CancellationToken.None)).ShouldBeNull();

		// And a read taken after the claim offers the alert to nobody while the lease runs.
		await RefreshAsync(Alerts);
		(await ClaimableAsync(second)).ShouldBeEmpty();
	}

	[Fact]
	public async Task RefuseTheCompletionOfAHostWhoseClaimWasTakenOver_AndReportIt()
	{
		var log = new RecordingLogger();
		var slow = Monitor(log);
		var successor = Monitor();
		_ = await slow.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None);
		await RefreshAsync(Alerts);

		// The slow host claims; its lease runs out; the successor claims the same alert.
		var slowClaim = (await slow.TryClaimAlertAsync(await OnlyClaimableAsync(slow), CancellationToken.None)).ShouldNotBeNull();
		await LetTheLeaseRunOutAsync();
		var successorClaim = (await successor.TryClaimAlertAsync(await OnlyClaimableAsync(successor), CancellationToken.None)).ShouldNotBeNull();

		// Safety: the slow host's completion is refused, and it is told so.
		(await slow.TryCompleteAlertAsync(slowClaim, CancellationToken.None)).ShouldBeFalse();
		log.Warnings.ShouldContain(message => message.Contains(slowClaim.AlertDocumentId, StringComparison.Ordinal) && message.Contains("taken over", StringComparison.Ordinal));
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Claimed"]);

		// Liveness: the host that holds the claim completes it.
		(await successor.TryCompleteAlertAsync(successorClaim, CancellationToken.None)).ShouldBeTrue();
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Processed"]);
	}

	[Fact]
	public async Task LeaveAnAlertClaimed_WhenItsResponseThrows_SoALaterPassRunsItAgain()
	{
		var monitor = Monitor();
		var attempts = 0;
		monitor.AutomatedResponseTriggered += (_, _) =>
		{
			if (++attempts == 1)
			{
				throw new InvalidOperationException("the responder failed");
			}
		};

		_ = await monitor.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None);
		await RefreshAsync(Alerts);

		// Safety: a response that threw is not recorded as done.
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Claimed"]);

		// Liveness: after the lease it is run again, and this time recorded.
		await LetTheLeaseRunOutAsync();
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		attempts.ShouldBe(2);
	}

	[Fact]
	public async Task StoreOneAlertPerThreat_HoweverOftenAlertsAreGeneratedOverOneWindow()
	{
		await PlantThreatsAsync(1);
		var monitor = Monitor();
		var announced = 0;
		var responses = 0;
		monitor.SecurityAlertGenerated += (_, _) => announced++;
		monitor.AutomatedResponseTriggered += (_, _) => responses++;
		var window = new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow.AddHours(1) };

		var first = (await monitor.GenerateSecurityAlertsAsync(window, CancellationToken.None)).GeneratedAlerts.ShouldHaveSingleItem();
		await RefreshAsync(Alerts);
		var second = (await monitor.GenerateSecurityAlertsAsync(window, CancellationToken.None)).GeneratedAlerts.ShouldHaveSingleItem();
		await RefreshAsync(Alerts);

		// Safety: one stored alert, announced once; the second call reports the alert that exists.
		second.AlertId.ShouldBe(first.AlertId);
		(await CountAsync(Alerts)).ShouldBe(1);
		announced.ShouldBe(1);

		// And one processing: a third generation after it reports the alert as processed and creates nothing.
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		await RefreshAsync(Alerts);
		var third = (await monitor.GenerateSecurityAlertsAsync(window, CancellationToken.None)).GeneratedAlerts.ShouldHaveSingleItem();
		third.Status.ShouldBe(SecurityAlertStatus.Processed);
		await RefreshAsync(Alerts);
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		responses.ShouldBe(1);
		(await CountAsync(Alerts)).ShouldBe(1);
	}

	[Fact]
	public async Task StoreAnAlertForEachOfTwoThreats()
	{
		// Liveness for the arm above: different threats are different alerts.
		await PlantThreatsAsync(2);
		var result = await Monitor().GenerateSecurityAlertsAsync(
			new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow.AddHours(1) },
			CancellationToken.None);

		result.GeneratedAlerts.Select(static alert => alert.AlertId).Distinct().Count().ShouldBe(2);
		await RefreshAsync(Alerts);
		(await CountAsync(Alerts)).ShouldBe(2);
	}

	[Fact]
	public async Task SayThatTheRiskReadWasCut_WhenMoreEventsMatchThanItReads_AndOnlyThen()
	{
		var log = new RecordingLogger();
		var monitor = Monitor(log);

		// Liveness: a read that returned everything says nothing.
		await PlantEventsAsync(10);
		_ = await monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest(), CancellationToken.None);
		log.Warnings.ShouldNotContain(static message => message.Contains("1000", StringComparison.Ordinal));

		// Safety: 1005 events match and 1000 are read; the cut is reported.
		await PlantEventsAsync(995);
		_ = await monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest(), CancellationToken.None);
		log.Warnings.ShouldContain(static message => message.Contains("1000", StringComparison.Ordinal) && message.Contains("more", StringComparison.Ordinal));
	}

	[Fact]
	public async Task DeleteFailedSignInsOlderThanTheRetentionPeriod_AndKeepTheRest()
	{
		var monitor = Monitor(retention: TimeSpan.FromDays(10));

		// Liveness for the absent index: nothing stored yet is nothing to delete.
		(await monitor.DeleteExpiredSignInsAsync(CancellationToken.None)).ShouldBe(0);

		foreach (var (id, age) in new[] { ("old-1", 20), ("old-2", 11), ("kept-1", 9), ("kept-2", 0) })
		{
			var analysis = await monitor.AnalyzeAuthenticationEventAsync(
				new AuthenticationEvent(id, DateTimeOffset.UtcNow.AddDays(-age), "user-" + _prefix, "password", AuthenticationResult.InvalidCredentials),
				CancellationToken.None);
			analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
		}

		(await monitor.DeleteExpiredSignInsAsync(CancellationToken.None)).ShouldBe(2);
		await RefreshAsync(SignIns);
		(await IdsAsync(SignIns)).ShouldBe(["kept-1", "kept-2"]);

		// Safety: a deletion Elasticsearch did not carry out is not reported as zero deleted.
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{SignIns}/_close", null)).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
		_ = await Should.ThrowAsync<InvalidOperationException>(() => monitor.DeleteExpiredSignInsAsync(CancellationToken.None));
	}

	private static DetectedThreat Threat() => new()
	{
		ThreatId = Guid.NewGuid(),
		ThreatType = "Malware",
		Severity = "HIGH",
		Description = "planted",
		DetectedAt = DateTimeOffset.UtcNow,
		Confidence = 0.9,
	};

	private static async Task<List<DocumentHit<SecurityAlert>>> ClaimableAsync(SecurityMonitor monitor)
	{
		var hits = new List<DocumentHit<SecurityAlert>>();
		await foreach (var page in monitor.ReadClaimableAlertsAsync(CancellationToken.None))
		{
			hits.AddRange(page);
		}

		return hits;
	}

	private static async Task<DocumentHit<SecurityAlert>> OnlyClaimableAsync(SecurityMonitor monitor) =>
		(await ClaimableAsync(monitor)).ShouldHaveSingleItem();

	private SecurityMonitor Monitor(ILogger<SecurityMonitor>? logger = null, TimeSpan? retention = null) => new(
		Options.Create(new SecurityMonitoringOptions
		{
			AutomatedResponseEnabled = true,
			AlertClaimLeaseDuration = TimeSpan.FromHours(1),
			SignInRetentionPeriod = retention ?? TimeSpan.FromDays(30),
			Indices = new SecurityMonitoringIndexOptions { Prefix = _prefix },
		}),
		_client,
		logger ?? new RecordingLogger());

	// Moves the stored claim instant of every claimed alert two hours into the past, past the one-hour lease the
	// monitors here are configured with, and makes that searchable. The store is driven directly; nothing waits.
	private async Task LetTheLeaseRunOutAsync()
	{
		await RefreshAsync(Alerts);
		var response = await SendAsync(
			Elastic.Transport.HttpMethod.POST,
			$"/{Alerts}/_update_by_query?refresh=true&conflicts=abort",
			"{\"query\":{\"match_all\":{}},\"script\":{\"source\":\"ctx._source.claimedAt = params.at\",\"params\":{\"at\":\""
			+ DateTimeOffset.UtcNow.AddHours(-2).ToString("O") + "\"}}}");
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
	}

	private async Task PlantThreatsAsync(int count)
	{
		(await SendAsync(
			Elastic.Transport.HttpMethod.PUT,
			"/" + Threats,
			"""{"mappings":{"properties":{"threatId":{"type":"keyword"},"threatType":{"type":"keyword"},"source":{"type":"keyword"},"detectedAt":{"type":"date"}}}}""")).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
		var bulk = new StringBuilder();
		for (var i = 0; i < count; i++)
		{
			_ = bulk.Append("{\"index\":{}}\n")
				.Append(JsonSerializer.Serialize(new { threatId = Guid.NewGuid(), threatType = "Malware", severity = "High", description = "planted " + i, source = "feed", detectedAt = DateTimeOffset.UtcNow, confidence = 0.5 }))
				.Append('\n');
		}

		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Threats}/_bulk?refresh=true", bulk.ToString())).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
	}

	private async Task PlantEventsAsync(int count)
	{
		var bulk = new StringBuilder();
		for (var i = 0; i < count; i++)
		{
			_ = bulk.Append("{\"index\":{}}\n")
				.Append(JsonSerializer.Serialize(new { eventId = Guid.NewGuid(), timestamp = DateTimeOffset.UtcNow, eventType = "probe", severity = "Informational" }))
				.Append('\n');
		}

		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Events}/_bulk?refresh=true", bulk.ToString())).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
	}

	private async Task<List<string?>> StatusesAsync()
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.GET, $"/{Alerts}/_search?size=100", null);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.Select(static hit => hit.GetProperty("_source").TryGetProperty("status", out var status) ? status.GetString() : null)
			.ToList();
	}

	private async Task<List<string?>> IdsAsync(string index)
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.GET, $"/{index}/_search?size=100", null);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.Select(static hit => hit.GetProperty("_id").GetString())
			.Order(StringComparer.Ordinal)
			.ToList();
	}

	private Task<StringResponse> SendAsync(Elastic.Transport.HttpMethod method, string path, string? body) =>
		body is null
			? _client.Transport.RequestAsync<StringResponse>(method, path, CancellationToken.None)
			: _client.Transport.RequestAsync<StringResponse>(method, path, PostData.String(body), CancellationToken.None);

	private async Task RefreshAsync(string index) =>
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{index}/_refresh?ignore_unavailable=true", null))
			.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

	private async Task<long> CountAsync(string index)
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.GET, $"/{index}/_count?ignore_unavailable=true", null);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("count").GetInt64();
	}

	private sealed class RecordingLogger : ILogger<SecurityMonitor>
	{
		private readonly List<string> _warnings = [];

		public IReadOnlyList<string> Warnings
		{
			get
			{
				lock (_warnings)
				{
					return [.. _warnings];
				}
			}
		}

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (logLevel == LogLevel.Warning)
			{
				lock (_warnings)
				{
					_warnings.Add(formatter(state, exception));
				}
			}
		}
	}
}
