// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Security;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Security;

/// <summary>
/// The life of a security alert against a real Elasticsearch: a generated alert is stored pending, is processed
/// once and never again, by one host only; a store or a read Elasticsearch did not accept is an exception; every
/// stored threat in a window is read, however many; and the monitor's documents live in the indices its options
/// name, whatever the client is configured to resolve.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class SecurityMonitorAlertLifecycleShould : IAsyncDisposable
{
	private readonly Uri _uri;
	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "alertlife-" + Guid.NewGuid().ToString("N");

	public SecurityMonitorAlertLifecycleShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);
		_uri = new Uri(fixture.ConnectionString);

		// No default index and no per-type mapping: the monitor is given nothing to infer an index from.
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(_uri).RequestTimeout(TimeSpan.FromMinutes(3)));
	}

	private string Alerts => _prefix + "-alerts";

	private string Threats => _prefix + "-threats";

	private string SignIns => _prefix + "-signins";

	public async ValueTask DisposeAsync() =>
		_ = await SendAsync(Elastic.Transport.HttpMethod.DELETE, $"/{_prefix}-*,{_prefix}decoy-*?expand_wildcards=all", null).ConfigureAwait(false);

	[Fact]
	public async Task ProcessAGeneratedAlertOnce_AndNotAgain()
	{
		var monitor = Monitor();
		var responses = 0;
		monitor.AutomatedResponseTriggered += (_, _) => responses++;

		(await monitor.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None)).ShouldHaveSingleItem();
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Pending"]);

		// Liveness: the generated alert is processed, and its automated response is raised.
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		responses.ShouldBe(1);
		await RefreshAsync(Alerts);
		(await StatusesAsync()).ShouldBe(["Processed"]);

		// Safety: a processed alert is not processed again.
		(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		responses.ShouldBe(1);
	}

	[Fact]
	public async Task LetOnlyOneOfTwoHostsProcessAnAlert()
	{
		// The alert index never refreshes on its own, so the second host's read below is certain to still see
		// the alert as pending after the first host has claimed it: the interleaving is forced, not raced.
		(await SendAsync(Elastic.Transport.HttpMethod.PUT, "/" + Alerts, """{"settings":{"refresh_interval":"-1"}}""")).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

		var first = Monitor();
		var second = Monitor();
		var responses = 0;
		first.AutomatedResponseTriggered += (_, _) => Interlocked.Increment(ref responses);
		second.AutomatedResponseTriggered += (_, _) => Interlocked.Increment(ref responses);

		_ = await first.GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None);
		await RefreshAsync(Alerts);

		(await first.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
		(await second.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);
		responses.ShouldBe(1);
	}

	[Fact]
	public async Task Throw_WhenAGeneratedAlertIsNotStored()
	{
		// A closed index accepts no write.
		(await SendAsync(Elastic.Transport.HttpMethod.PUT, "/" + Alerts, null)).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Alerts}/_close", null)).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

		var failure = await Should.ThrowAsync<InvalidOperationException>(
			() => Monitor().GenerateSecurityAlertsAsync([Threat()], SecurityRiskLevel.Low, CancellationToken.None));
		failure.Message.ShouldContain("not stored");
	}

	[Fact]
	public async Task Throw_WhenThePendingAlertReadFails_AndReturnZero_WhenNoAlertWasEverStored()
	{
		// Liveness: nothing stored yet is zero alerts, not a failure.
		(await Monitor().ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(0);

		// Safety: a read Elasticsearch did not answer is not zero alerts.
		_ = await SendAsync(Elastic.Transport.HttpMethod.PUT, "/" + Alerts, null);
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Alerts}/_close", null)).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
		var failure = await Should.ThrowAsync<InvalidOperationException>(() => Monitor().ProcessSecurityAlertsAsync(CancellationToken.None));
		failure.Message.ShouldContain("pending security alerts");
	}

	[Fact]
	public async Task ReadEveryStoredThreatInTheWindow_BeyondOnePage()
	{
		(await SendAsync(
			Elastic.Transport.HttpMethod.PUT,
			"/" + Threats,
			"""{"mappings":{"properties":{"threatId":{"type":"keyword"},"threatType":{"type":"keyword"},"source":{"type":"keyword"},"detectedAt":{"type":"date"}}}}""")).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

		// 250 threats inside the window, several of them at the same instant, and 5 outside it.
		var now = DateTimeOffset.UtcNow;
		var bulk = new StringBuilder();
		for (var i = 0; i < 255; i++)
		{
			var detectedAt = i < 250 ? now.AddSeconds(-(i / 10)) : now.AddDays(-2);
			_ = bulk.Append("{\"index\":{}}\n")
				.Append(JsonSerializer.Serialize(new { threatId = Guid.NewGuid(), threatType = "Malware", severity = "High", description = "planted " + i, source = "feed", detectedAt, confidence = 0.5 }))
				.Append('\n');
		}

		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Threats}/_bulk?refresh=true", bulk.ToString())).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

		var result = await Monitor().GenerateSecurityAlertsAsync(
			new SecurityAlertRequest { StartTime = now.AddHours(-1), EndTime = now.AddHours(1) },
			CancellationToken.None);

		result.AlertCount.ShouldBe(250);
		result.GeneratedAlerts.Select(static alert => alert.Description).Distinct(StringComparer.Ordinal).Count().ShouldBe(250);
	}

	[Fact]
	public async Task StoreAndReadInTheIndicesItsOptionsName_WhateverTheClientResolves()
	{
		// A client that resolves every monitor document to an index of its own choosing.
		var decoy = _prefix + "decoy";
		var mapped = new ElasticsearchClient(new ElasticsearchClientSettings(_uri)
			.RequestTimeout(TimeSpan.FromMinutes(3))
			.DefaultIndex(decoy + "-default")
			.DefaultMappingFor<SecurityAlert>(m => m.IndexName(decoy + "-alerts"))
			.DefaultMappingFor<DetectedThreat>(m => m.IndexName(decoy + "-threats"))
			.DefaultMappingFor<AuthenticationEvent>(m => m.IndexName(decoy + "-signins")));

		foreach (var monitor in new[] { Monitor(), Monitor(mapped) })
		{
			var user = "user-" + Guid.NewGuid().ToString("N");
			await monitor.MonitorSecurityEventAsync(new SecurityMonitoringEvent { EventType = "login", Timestamp = DateTimeOffset.UtcNow }, CancellationToken.None);
			(await monitor.UpdateThreatIntelligenceAsync(
				new ThreatIntelligenceUpdateRequest { SourceName = "feed", ThreatIndicators = [new ThreatIndicator { Type = "ip", Value = "203.0.113.9" }] },
				CancellationToken.None)).Success.ShouldBeTrue();
			for (var i = 0; i < 5; i++)
			{
				var analysis = await monitor.AnalyzeAuthenticationEventAsync(
					new AuthenticationEvent(user + "-" + i, DateTimeOffset.UtcNow, user, "password", AuthenticationResult.InvalidCredentials),
					CancellationToken.None);
				analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
			}

			await RefreshAsync(Threats);
			var generated = await monitor.GenerateSecurityAlertsAsync(
				new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow.AddHours(1) },
				CancellationToken.None);
			// Every threat in the window is reported; the one this pass detected is the one alert still pending.
			generated.AlertCount.ShouldBeGreaterThan(0);
			await RefreshAsync(Alerts);
			(await monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ShouldBe(1);
			_ = await monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest(), CancellationToken.None);
		}

		// Liveness: each kind of document is in the index the options name for it.
		await RefreshAsync(_prefix + "-*");
		(await CountAsync(_prefix + "-monitoring")).ShouldBe(2);
		(await CountAsync(_prefix + "-indicators")).ShouldBe(2);
		(await CountAsync(SignIns)).ShouldBe(10);
		(await CountAsync(Threats)).ShouldBe(2);
		(await CountAsync(Alerts)).ShouldBe(2);

		// Safety: nothing was stored where the client would have put it.
		(await CountAsync(decoy + "-*")).ShouldBe(0);
	}

	[Fact]
	public async Task DetectAThreat_FromTheFailedSignInsItWasHanded_AndFromNothingElse()
	{
		var monitor = Monitor();
		var victim = "victim-" + Guid.NewGuid().ToString("N");

		// Safety: below the threshold nothing is detected, and a successful sign-in is not a failed one.
		for (var i = 0; i < 4; i++)
		{
			(await AnalyzeAsync(monitor, victim, AuthenticationResult.InvalidCredentials)).ThreatDetected.ShouldBeFalse();
		}

		(await AnalyzeAsync(monitor, victim, AuthenticationResult.Success)).ThreatDetected.ShouldBeFalse();
		(await AnalyzeAsync(monitor, "someone-else-" + victim, AuthenticationResult.InvalidCredentials)).ThreatDetected.ShouldBeFalse();

		// Liveness: the fifth failed sign-in of the same user reaches the threshold of five.
		(await AnalyzeAsync(monitor, victim, AuthenticationResult.InvalidCredentials)).ThreatDetected.ShouldBeTrue();
		await RefreshAsync(Threats);
		(await CountAsync(Threats)).ShouldBe(1);
	}

	private static async Task<SecurityAnalysisResult> AnalyzeAsync(SecurityMonitor monitor, string user, AuthenticationResult result)
	{
		var analysis = await monitor.AnalyzeAuthenticationEventAsync(
			new AuthenticationEvent("signin-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, user, "password", result),
			CancellationToken.None);
		analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
		return analysis;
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

	private SecurityMonitor Monitor(ElasticsearchClient? client = null) => new(
		Options.Create(new SecurityMonitoringOptions
		{
			AutomatedResponseEnabled = true,
			Indices = new SecurityMonitoringIndexOptions { Prefix = _prefix },
		}),
		client ?? _client,
		NullLogger<SecurityMonitor>.Instance);

	private async Task<List<string?>> StatusesAsync()
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.GET, $"/{Alerts}/_search?size=100", null);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.Select(static hit => hit.GetProperty("_source").TryGetProperty("status", out var status) ? status.GetString() : null)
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
}
