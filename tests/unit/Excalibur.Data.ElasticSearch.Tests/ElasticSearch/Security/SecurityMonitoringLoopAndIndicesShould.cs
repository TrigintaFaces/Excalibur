// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Hosting;

namespace Excalibur.Data.Tests.ElasticSearch.Security;

/// <summary>
/// The hosted alert-processing loop survives a pass that throws, and the monitor's index names are owned by its
/// options: derived from one prefix, bound from configuration, and refused at start-up when they are not usable.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SecurityMonitoringLoopAndIndicesShould
{
	private const int AlertPassFailedEventId = 106703;

	[Fact]
	public async Task KeepProcessing_AfterAPassThatThrows_AndLogTheFailure()
	{
		var monitor = A.Fake<IElasticsearchSecurityMonitor>();
		var passes = 0;
		A.CallTo(() => monitor.ProcessSecurityAlertsAsync(A<CancellationToken>._)).ReturnsLazily(() =>
			Interlocked.Increment(ref passes) == 1
				? Task.FromException<int>(new InvalidOperationException("the read failed"))
				: Task.FromResult(0));
		var log = new RecordingLogger();
		using var service = new SecurityMonitoringBackgroundService(
			monitor,
			Options.Create(new SecurityMonitoringOptions { MonitoringInterval = TimeSpan.FromMilliseconds(20) }),
			log);

		await service.StartAsync(CancellationToken.None);
		var continued = await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Task.FromResult(Volatile.Read(ref passes) >= 3),
			TimeSpan.FromSeconds(30));
		await service.StopAsync(CancellationToken.None);

		// Liveness: the loop went on to later passes. Safety: the failed pass was not swallowed in silence.
		continued.ShouldBeTrue("the loop made no further pass after the one that threw");
		var failure = log.Entries.Where(static entry => entry.Id == AlertPassFailedEventId).ShouldHaveSingleItem();
		failure.Level.ShouldBe(LogLevel.Error);
		failure.Exception.ShouldBeOfType<InvalidOperationException>();
	}

	[Fact]
	public void DeriveEveryIndexNameFromThePrefix_UnlessItIsNamed()
	{
		var defaults = new SecurityMonitoringIndexOptions();
		Names(defaults).ShouldBe(
		[
			"excalibur-security-alerts", "excalibur-security-threats", "excalibur-security-signins",
			"excalibur-security-events", "excalibur-security-monitoring", "excalibur-security-indicators",
		]);

		var named = new SecurityMonitoringIndexOptions { Prefix = "tenant-a", Alerts = "soc-alerts" };
		Names(named).ShouldBe(["soc-alerts", "tenant-a-threats", "tenant-a-signins", "tenant-a-events", "tenant-a-monitoring", "tenant-a-indicators"]);
	}

	[Fact]
	public void BindTheIndexNamesFromConfiguration()
	{
		using var provider = Provider(new()
		{
			["Elasticsearch:Security:Monitoring:Indices:Prefix"] = "acme-sec",
			["Elasticsearch:Security:Monitoring:Indices:SignIns"] = "acme-failed-logins",
		});

		var indices = provider.GetRequiredService<IOptions<SecurityMonitoringOptions>>().Value.Indices;

		indices.AlertIndex.ShouldBe("acme-sec-alerts");
		indices.SignInIndex.ShouldBe("acme-failed-logins");
	}

	[Theory]
	[InlineData("Prefix", "")]
	[InlineData("Prefix", "Has-Upper")]
	[InlineData("Prefix", "_leading")]
	[InlineData("Alerts", "bad name")]
	[InlineData("Threats", "wild*card")]
	[InlineData("SignIns", "a,b")]
	public void RefuseToStart_WithAnIndexNameElasticsearchWouldReject(string setting, string value)
	{
		using var provider = Provider(new() { ["Elasticsearch:Security:Monitoring:Indices:" + setting] = value });

		var failure = Should.Throw<OptionsValidationException>(() => StartValidation(provider));
		failure.Message.ShouldContain(setting);
	}

	[Fact]
	public void RefuseToStart_WhenTwoKindsOfDocumentShareAnIndex()
	{
		using var provider = Provider(new()
		{
			["Elasticsearch:Security:Monitoring:Indices:Alerts"] = "shared",
			["Elasticsearch:Security:Monitoring:Indices:Threats"] = "shared",
		});

		var failure = Should.Throw<OptionsValidationException>(() => StartValidation(provider));
		failure.Message.ShouldContain("shared");
	}

	[Fact]
	public void Start_WithTheDefaultIndexNames_AndWithValidNamedOnes()
	{
		// Liveness for the two refusals above: usable names are accepted.
		using var defaults = Provider([]);
		StartValidation(defaults);

		using var named = Provider(new()
		{
			["Elasticsearch:Security:Monitoring:Indices:Prefix"] = "acme.sec_1",
			["Elasticsearch:Security:Monitoring:Indices:Alerts"] = "soc-alerts",
		});
		StartValidation(named);
	}

	private static string[] Names(SecurityMonitoringIndexOptions indices) =>
		[indices.AlertIndex, indices.ThreatIndex, indices.SignInIndex, indices.SecurityEventIndex, indices.MonitoringEventIndex, indices.ThreatIndicatorIndex];

	// What a host runs at start: the options validation ValidateOnStart registered.
	private static void StartValidation(ServiceProvider provider) =>
		provider.GetRequiredService<IStartupValidator>().Validate();

	private static ServiceProvider Provider(Dictionary<string, string?> settings)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(_ => new ElasticsearchClient());
		_ = services.AddSecurityMonitoring(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
		return services.BuildServiceProvider();
	}

	private sealed class RecordingLogger : ILogger<SecurityMonitoringBackgroundService>
	{
		private readonly List<(int Id, LogLevel Level, Exception? Exception)> _entries = [];

		public IReadOnlyList<(int Id, LogLevel Level, Exception? Exception)> Entries
		{
			get
			{
				lock (_entries)
				{
					return [.. _entries];
				}
			}
		}

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			lock (_entries)
			{
				_entries.Add((eventId.Id, logLevel, exception));
			}
		}
	}
}
