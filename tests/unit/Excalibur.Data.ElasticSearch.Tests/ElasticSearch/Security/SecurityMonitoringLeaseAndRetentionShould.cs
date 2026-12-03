// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Hosting;

namespace Excalibur.Data.Tests.ElasticSearch.Security;

/// <summary>
/// The alert claim lease and the sign-in retention period are validated at start-up, and the hosted loop applies
/// the sign-in retention on every pass and survives a pass in which it fails.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SecurityMonitoringLeaseAndRetentionShould
{
	private const int SignInRetentionFailedEventId = 106704;

	[Theory]
	[InlineData("AlertClaimLeaseDuration", "00:00:00")]
	[InlineData("AlertClaimLeaseDuration", "-00:01:00")]
	[InlineData("AlertClaimLeaseDuration", "00:00:00.500")]
	[InlineData("AlertClaimLeaseDuration", "00:00:01.500")]
	[InlineData("SignInRetentionPeriod", "00:00:00")]
	[InlineData("SignInRetentionPeriod", "-1.00:00:00")]
	[InlineData("SignInRetentionPeriod", "00:00:00.250")]
	public void RefuseToStart_WithADurationTheStoreCannotApply(string setting, string value)
	{
		using var provider = Provider(new() { ["Elasticsearch:Security:Monitoring:" + setting] = value });

		var failure = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
		failure.Message.ShouldContain(setting);
	}

	[Fact]
	public void Start_WithTheDefaults_AndWithWholeSecondDurations()
	{
		using var defaults = Provider([]);
		defaults.GetRequiredService<IStartupValidator>().Validate();
		var options = defaults.GetRequiredService<IOptions<SecurityMonitoringOptions>>().Value;
		options.AlertClaimLeaseDuration.ShouldBe(TimeSpan.FromMinutes(5));
		options.SignInRetentionPeriod.ShouldBe(TimeSpan.FromDays(30));

		using var chosen = Provider(new()
		{
			["Elasticsearch:Security:Monitoring:AlertClaimLeaseDuration"] = "00:00:01",
			["Elasticsearch:Security:Monitoring:SignInRetentionPeriod"] = "7.00:00:00",
		});
		chosen.GetRequiredService<IStartupValidator>().Validate();
		chosen.GetRequiredService<IOptions<SecurityMonitoringOptions>>().Value.SignInRetentionPeriod.ShouldBe(TimeSpan.FromDays(7));
	}

	[Fact]
	public async Task ApplySignInRetentionOnEveryPass_AndKeepGoingWhenItFails()
	{
		var monitor = A.Fake<IElasticsearchSecurityMonitor>(static options => options.Implements<ISecuritySignInRetention>());
		var alertPasses = 0;
		var retentionPasses = 0;
		A.CallTo(() => monitor.ProcessSecurityAlertsAsync(A<CancellationToken>._)).ReturnsLazily(() =>
		{
			_ = Interlocked.Increment(ref alertPasses);
			return Task.FromResult(0);
		});
		A.CallTo(() => ((ISecuritySignInRetention)monitor).DeleteExpiredSignInsAsync(A<CancellationToken>._)).ReturnsLazily(() =>
			Interlocked.Increment(ref retentionPasses) == 1
				? Task.FromException<long>(new InvalidOperationException("the delete failed"))
				: Task.FromResult(0L));
		var log = new RecordingLogger();
		using var service = new SecurityMonitoringBackgroundService(
			monitor,
			Options.Create(new SecurityMonitoringOptions { MonitoringInterval = TimeSpan.FromMilliseconds(20) }),
			log);

		await service.StartAsync(CancellationToken.None);
		var continued = await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
			() => Task.FromResult(Volatile.Read(ref retentionPasses) >= 3 && Volatile.Read(ref alertPasses) >= 3),
			TimeSpan.FromSeconds(30));
		await service.StopAsync(CancellationToken.None);

		// Liveness: retention ran on later passes, and alert processing went on. Safety: its failure was reported.
		continued.ShouldBeTrue($"retention passes {retentionPasses}, alert passes {alertPasses}");
		var failure = log.Entries.Where(static entry => entry.Id == SignInRetentionFailedEventId).ShouldHaveSingleItem();
		failure.Level.ShouldBe(LogLevel.Error);
		failure.Exception.ShouldBeOfType<InvalidOperationException>();
	}

	[Fact]
	public async Task RunWithAMonitorThatKeepsNoSignIns()
	{
		// A monitor the application registered itself owns its own storage: the loop asks nothing more of it.
		var monitor = A.Fake<IElasticsearchSecurityMonitor>();
		var passes = 0;
		A.CallTo(() => monitor.ProcessSecurityAlertsAsync(A<CancellationToken>._)).ReturnsLazily(() =>
		{
			_ = Interlocked.Increment(ref passes);
			return Task.FromResult(0);
		});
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

		continued.ShouldBeTrue();
		log.Entries.ShouldNotContain(static entry => entry.Level >= LogLevel.Warning);
	}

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
