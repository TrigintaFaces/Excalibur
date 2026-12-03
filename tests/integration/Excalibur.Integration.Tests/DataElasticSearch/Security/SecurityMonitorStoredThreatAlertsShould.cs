// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Security;
using Excalibur.Integration.Tests.DataElasticSearch.Infrastructure.TestBaseClasses;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.DataElasticSearch.Security;

/// <summary>
/// Alert generation from the threats the monitor stored, against a real Elasticsearch: a threat the monitor
/// detects is stored and found again by the criteria of an alert request, a search Elasticsearch did not
/// answer is an exception and never "no threats", and no read of the monitor sees a document in an index that
/// is not the index its options name for the document it reads.
/// </summary>
[Collection(nameof(ElasticsearchHostTests))]
[Trait("Category", "Integration")]
[Trait("Component", "Elasticsearch")]
[Trait("Database", "Elasticsearch")]
public sealed class SecurityMonitorStoredThreatAlertsShould : IAsyncDisposable
{
	private const string DetectedType = "UnauthorizedAccess";
	private const string DetectedBy = "ElasticsearchSecurityMonitor";

	private readonly ElasticsearchClient _client;
	private readonly string _prefix = "monitorthreats-" + Guid.NewGuid().ToString("N");
	private readonly SecurityMonitor _monitor;

	public SecurityMonitorStoredThreatAlertsShould(ElasticsearchContainerFixture fixture)
	{
		ArgumentNullException.ThrowIfNull(fixture);

		// The monitor's options name the index of every document it stores or reads; the client names none.
		_client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.ConnectionString)).RequestTimeout(TimeSpan.FromMinutes(3)));
		_monitor = new SecurityMonitor(
			Options.Create(new SecurityMonitoringOptions { Indices = new SecurityMonitoringIndexOptions { Prefix = _prefix } }),
			_client,
			NullLogger<SecurityMonitor>.Instance);
	}

	private string Threats => _prefix + "-threats";

	private string Alerts => _prefix + "-alerts";

	private string Events => _prefix + "-events";

	private string Foreign => _prefix + "-foreign";

	public async ValueTask DisposeAsync() =>
		_ = await SendAsync(Elastic.Transport.HttpMethod.DELETE, $"/{_prefix}-*?expand_wildcards=all", null).ConfigureAwait(false);

	[Fact]
	public async Task GenerateAnAlert_FromAThreatTheMonitorDetected()
	{
		await DetectAThreatAsync();

		var result = await _monitor.GenerateSecurityAlertsAsync(Matching(), CancellationToken.None);

		result.AlertCount.ShouldBe(1);
		result.GeneratedAlerts.ShouldHaveSingleItem().AlertType.ShouldBe(DetectedType);

		// The generated alert is stored in the alert index.
		await RefreshAsync(Alerts);
		(await CountAsync(Alerts)).ShouldBe(1);
	}

	[Fact]
	public async Task ReturnOnlyTheThreatsTheCriteriaSelect()
	{
		await DetectAThreatAsync();

		// Safety: each criterion on its own excludes the threat.
		var wrongType = Matching();
		wrongType.Criteria.EventTypes = ["Malware"];
		(await _monitor.GenerateSecurityAlertsAsync(wrongType, CancellationToken.None)).AlertCount.ShouldBe(0);

		var wrongSystem = Matching();
		wrongSystem.Criteria.TargetSystems = ["another-system"];
		(await _monitor.GenerateSecurityAlertsAsync(wrongSystem, CancellationToken.None)).AlertCount.ShouldBe(0);

		// A window of the same length that ended before the threat was detected.
		var earlier = Matching();
		earlier.StartTime = DateTimeOffset.UtcNow.AddHours(-3);
		earlier.EndTime = earlier.StartTime.AddMinutes(20);
		(await _monitor.GenerateSecurityAlertsAsync(earlier, CancellationToken.None)).AlertCount.ShouldBe(0);

		// Liveness: the same threat is returned once the criteria select it, with and without criteria.
		(await _monitor.GenerateSecurityAlertsAsync(Matching(), CancellationToken.None)).AlertCount.ShouldBe(1);
		var window = Matching();
		window.Criteria = new SecurityAlertRequest.AlertCriteria();
		(await _monitor.GenerateSecurityAlertsAsync(window, CancellationToken.None)).AlertCount.ShouldBe(1);
	}

	[Fact]
	public async Task ReturnNoAlert_AndNotThrow_WhenNoThreatWasEverStored()
	{
		var result = await _monitor.GenerateSecurityAlertsAsync(Matching(), CancellationToken.None);

		result.AlertCount.ShouldBe(0);
		result.GeneratedAlerts.ShouldBeEmpty();
	}

	[Fact]
	public async Task Throw_WhenTheThreatSearchFails()
	{
		await DetectAThreatAsync();

		// A closed index cannot be searched. The index is created here when the monitor did not create it.
		_ = await SendAsync(Elastic.Transport.HttpMethod.PUT, "/" + Threats, null);
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{Threats}/_close", null)).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

		var failure = await Should.ThrowAsync<InvalidOperationException>(
			() => _monitor.GenerateSecurityAlertsAsync(Matching(), CancellationToken.None));
		failure.Message.ShouldContain("stored threats");
	}

	[Fact]
	public async Task NotReadADocumentOfAnotherKindInAnotherIndex()
	{
		// A document of another kind, in an index that belongs to none of the monitor's documents. It carries a
		// recent timestamp, an identifier that is not a GUID and every field one of the monitor's queries names.
		var outsider = "outsider-" + Guid.NewGuid().ToString("N");
		var now = DateTimeOffset.UtcNow.ToString("O");
		(await SendAsync(
			Elastic.Transport.HttpMethod.PUT,
			"/" + Foreign,
			"""{"mappings":{"properties":{"userId":{"type":"keyword"},"status":{"type":"keyword"},"threatType":{"type":"keyword"},"source":{"type":"keyword"}}}}""")).ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();
		for (var i = 0; i < 5; i++)
		{
			await PutAsync(
				Foreign,
				"foreign-" + i,
				$$"""{"eventId":"audit-not-a-guid-{{i}}","alertId":"not-a-guid","threatId":"not-a-guid","timestamp":"{{now}}","detectedAt":"{{now}}","eventType":"Authentication","severity":"Critical","status":"Pending","threatType":"{{DetectedType}}","source":"{{DetectedBy}}","userId":"{{outsider}}","authenticationMethod":"password","result":1,"success":false}""");
		}

		// One security event in the monitor's own event index, so the risk read is shown to read that index.
		await PutAsync(Events, "own", $$"""{"eventId":"{{Guid.NewGuid()}}","timestamp":"{{now}}","eventType":"Authentication","severity":"Critical"}""");

		var observed = new List<string>
		{
			await ObserveAsync("risk", async () => (await _monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest(), CancellationToken.None)).Level.ToString()),
			await ObserveAsync("pending alerts", async () => (await _monitor.ProcessSecurityAlertsAsync(CancellationToken.None)).ToString(System.Globalization.CultureInfo.InvariantCulture)),
			await ObserveAsync("failed sign-ins", async () =>
			{
				var analysis = await _monitor.AnalyzeAuthenticationEventAsync(
					new AuthenticationEvent("new", DateTimeOffset.UtcNow, outsider, "password", AuthenticationResult.InvalidCredentials),
					CancellationToken.None);
				return analysis.HasError ? "error: " + analysis.ErrorMessage : "threat detected: " + analysis.ThreatDetected;
			}),
			await ObserveAsync("stored threats", async () => (await _monitor.GenerateSecurityAlertsAsync(Matching(), CancellationToken.None)).AlertCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
		};

		observed.ShouldBe(["risk: Critical", "pending alerts: 0", "failed sign-ins: threat detected: False", "stored threats: 0"]);
	}

	private static async Task<string> ObserveAsync(string read, Func<Task<string>> run)
	{
		try
		{
			return read + ": " + await run();
		}
		catch (Exception ex)
		{
			return read + ": THREW " + ex.GetType().Name;
		}
	}

	private static SecurityAlertRequest Matching() => new()
	{
		StartTime = DateTimeOffset.UtcNow.AddMinutes(-10),
		EndTime = DateTimeOffset.UtcNow.AddMinutes(10),
		Criteria = new SecurityAlertRequest.AlertCriteria { EventTypes = [DetectedType], TargetSystems = [DetectedBy] },
	};

	// Drives the monitor's one detection through its public API: the failed sign-ins of one user, handed to the
	// analysis one at a time until the threshold of five is reached.
	private async Task DetectAThreatAsync()
	{
		var victim = "victim-" + Guid.NewGuid().ToString("N");
		var detected = false;
		for (var i = 0; i < 5; i++)
		{
			var analysis = await _monitor.AnalyzeAuthenticationEventAsync(
				new AuthenticationEvent("a-" + i, DateTimeOffset.UtcNow, victim, "password", AuthenticationResult.InvalidCredentials),
				CancellationToken.None);
			analysis.HasError.ShouldBeFalse(analysis.ErrorMessage);
			detected = analysis.ThreatDetected;
		}

		detected.ShouldBeTrue();
		await RefreshAsync(Threats);
	}

	private Task<StringResponse> SendAsync(Elastic.Transport.HttpMethod method, string path, string? body) =>
		body is null
			? _client.Transport.RequestAsync<StringResponse>(method, path, CancellationToken.None)
			: _client.Transport.RequestAsync<StringResponse>(method, path, PostData.String(body), CancellationToken.None);

	private async Task PutAsync(string index, string id, string json)
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.PUT, $"/{index}/_doc/{Uri.EscapeDataString(id)}?refresh=true", json);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
	}

	// An index nothing was stored in does not exist yet; refreshing it is not an error here.
	private async Task RefreshAsync(string index) =>
		(await SendAsync(Elastic.Transport.HttpMethod.POST, $"/{index}/_refresh?ignore_unavailable=true", null))
			.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue();

	private async Task<long> CountAsync(string index)
	{
		var response = await SendAsync(Elastic.Transport.HttpMethod.GET, $"/{index}/_count?ignore_unavailable=true", null);
		response.ApiCallDetails.HasSuccessfulStatusCode.ShouldBeTrue(response.ApiCallDetails.DebugInformation);
		using var document = System.Text.Json.JsonDocument.Parse(response.Body);
		return document.RootElement.GetProperty("count").GetInt64();
	}
}
