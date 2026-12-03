// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Observability.Metrics;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Observability.Tests.Metrics;

/// <summary>
/// <see cref="DispatchMetrics"/> resolves from a real container that registers both dispatch telemetry
/// and metrics instrumentation, and its meter comes from that container's <see cref="IMeterFactory"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
public sealed class DispatchMetricsContainerResolutionShould
{
	[Fact]
	public void ResolveWithTelemetryAndMetricsBothRegistered_AndUseTheContainersMeterFactory()
	{
		var services = new ServiceCollection();
		_ = services.AddMetrics();
		_ = services.AddDispatchTelemetry();
		_ = services.AddDispatchMetricsInstrumentation();

		using var provider = services.BuildServiceProvider();

		var metrics = provider.GetRequiredService<DispatchMetrics>();

		metrics.Meter.Name.ShouldBe(DispatchMetrics.MeterName);
		metrics.Meter.Scope.ShouldBeSameAs(provider.GetRequiredService<IMeterFactory>());
		provider.GetRequiredService<IDispatchMetrics>().ShouldBeSameAs(metrics);
	}

	[Fact]
	public void ResolveThroughTheDispatchBuilderRegistration()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatchTelemetry();
		_ = services.AddDispatch(static b => b.UseMetricsInstrumentation());

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<DispatchMetrics>().Meter.Scope.ShouldBeSameAs(provider.GetRequiredService<IMeterFactory>());
	}

	[Fact]
	public void ExposeExactlyOnePublicConstructor_TakingTheMeterFactory()
	{
		var constructors = typeof(DispatchMetrics).GetConstructors();

		constructors.Length.ShouldBe(1);
		constructors[0].GetParameters().Select(static p => p.ParameterType).ShouldBe([typeof(IMeterFactory)]);
	}
}
