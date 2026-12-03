// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Configuration;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Excalibur.Dispatch.Aspire.Tests;

/// <summary>
/// Builds a real host through the production registration path and observes what the OpenTelemetry
/// providers listen to and what the health-check service reports.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class DispatchServiceDefaultsShould
{
	[Fact]
	public void CollectEveryExcaliburActivitySourceAndOnlyThose()
	{
		using var host = Build();
		_ = host.Services.GetRequiredService<TracerProvider>();

		using var ours = new ActivitySource($"Excalibur.Dispatch.Transport.probe{Guid.NewGuid():N}");
		using var foreign = new ActivitySource($"Contoso.Probe{Guid.NewGuid():N}");

		ours.HasListeners().ShouldBeTrue();
		foreign.HasListeners().ShouldBeFalse();
	}

	[Fact]
	public void CollectEveryExcaliburMeterAndOnlyThose()
	{
		using var host = Build();
		_ = host.Services.GetRequiredService<MeterProvider>();

		using var ours = new Meter($"Excalibur.Outbox.probe{Guid.NewGuid():N}");
		using var foreign = new Meter($"Contoso.Probe{Guid.NewGuid():N}");
		var ourCounter = ours.CreateCounter<long>("probe");
		var foreignCounter = foreign.CreateCounter<long>("probe");

		ourCounter.Enabled.ShouldBeTrue();
		foreignCounter.Enabled.ShouldBeFalse();
	}

	[Fact]
	public async Task ReportTransportHealthAsReadyOnAHostWithNoTransport()
	{
		using var host = Build();

		var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken.None);

		report.Entries.Keys.ShouldBe(["transports"]);
		report.Status.ShouldBe(HealthStatus.Healthy, string.Join("; ", report.Entries.Select(static e => $"{e.Key}={e.Value.Status} {e.Value.Description} {e.Value.Exception?.Message}")));
		report.Entries.Values.ShouldAllBe(static e => e.Tags.Contains("ready"));
	}

	[Fact]
	public async Task UseTheFrameworkTransportCheckOnceATransportRegistryExists()
	{
		var builder = Host.CreateApplicationBuilder();
		builder.Services.AddDispatch();
		_ = ServiceCollectionTransportExtensions.GetOrCreateTransportRegistry(builder.Services);
		builder.AddDispatchServiceDefaults();
		using var host = builder.Build();

		var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken.None);

		// The framework's own check answers (its wording), not the stand-in for a host with no registry.
		report.Entries["transports"].Description.ShouldNotBe("No transports registered.");
		report.Entries["transports"].Data.ShouldContainKey("TransportCount");
	}

	[Fact]
	public void HonourTheConfigurationSwitches()
	{
		using var host = Build(new Dictionary<string, string?>
		{
			["Aspire:Excalibur:Dispatch:DisableHealthChecks"] = "true",
			["Aspire:Excalibur:Dispatch:DisableTracing"] = "true",
			["Aspire:Excalibur:Dispatch:DisableMetrics"] = "true",
		});

		host.Services.GetService<TracerProvider>().ShouldBeNull();
		host.Services.GetService<MeterProvider>().ShouldBeNull();
		host.Services.GetService<HealthCheckService>().ShouldBeNull();
	}

	[Fact]
	public void LetTheCodeDelegateOverrideConfiguration()
	{
		using var host = Build(
			new Dictionary<string, string?> { ["Aspire:Excalibur:Dispatch:DisableTracing"] = "true" },
			static settings => settings.DisableTracing = false);
		_ = host.Services.GetRequiredService<TracerProvider>();

		using var ours = new ActivitySource($"Excalibur.Dispatch.probe{Guid.NewGuid():N}");
		ours.HasListeners().ShouldBeTrue();
	}

	private static IHost Build(
		Dictionary<string, string?>? configuration = null,
		Action<DispatchAspireSettings>? configure = null)
	{
		var builder = Host.CreateApplicationBuilder();
		if (configuration is not null)
		{
			builder.Configuration.AddInMemoryCollection(configuration);
		}

		builder.Services.AddDispatch();
		builder.AddDispatchServiceDefaults(configure);

		// Aspire's service defaults add the OTLP exporter; a metric reader is what turns instruments on,
		// so the test stands in one that discards what it reads.
		builder.Services.ConfigureOpenTelemetryMeterProvider(static metrics =>
			metrics.AddReader(new PeriodicExportingMetricReader(new DiscardingExporter())));
		return builder.Build();
	}

	private sealed class DiscardingExporter : BaseExporter<Metric>
	{
		public override ExportResult Export(in Batch<Metric> batch) => ExportResult.Success;
	}
}
