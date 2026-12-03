// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Observability.Metrics;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Observability.Tests;

/// <summary>
/// Unit tests for <see cref="DispatchBuilderObservabilityExtensions"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
[Trait("Feature", "DependencyInjection")]
public sealed class DispatchBuilderObservabilityExtensionsShould
{
	[Fact]
	public void UseObservability_ThrowOnNullBuilder()
	{
		IDispatchBuilder builder = null!;
		Should.Throw<ArgumentNullException>(() => builder.UseObservability());
	}

	[Fact]
	public void UseTracing_ThrowOnNullBuilder()
	{
		IDispatchBuilder builder = null!;
		Should.Throw<ArgumentNullException>(() => builder.UseTracing());
	}

	[Fact]
	public void UseMetrics_ThrowOnNullBuilder()
	{
		IDispatchBuilder builder = null!;
		Should.Throw<ArgumentNullException>(() => builder.UseMetrics());
	}

	[Fact]
	public void UseOpenTelemetry_ThrowOnNullBuilder()
	{
		IDispatchBuilder builder = null!;
		Should.Throw<ArgumentNullException>(() => builder.UseOpenTelemetry());
	}

	[Fact]
	public void UseTracing_RegistersTracingMiddleware()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateFakeBuilder(services);

		// Act
		builder.UseTracing();

		// Assert — TracingMiddleware is registered
		services.ShouldContain(sd => sd.ServiceType == typeof(TracingMiddleware));
	}

	[Fact]
	public void UseMetrics_RegistersMetricsMiddleware()
	{
		// Arrange
		var services = new ServiceCollection();
		var builder = CreateFakeBuilder(services);

		// Act
		builder.UseMetrics();

		// Assert — MetricsMiddleware and IDispatchMetrics are registered
		services.ShouldContain(sd => sd.ServiceType == typeof(MetricsMiddleware));
		services.ShouldContain(sd => sd.ServiceType == typeof(IDispatchMetrics));
	}

	private static IDispatchBuilder CreateFakeBuilder(IServiceCollection services)
	{
		var builder = A.Fake<IDispatchBuilder>();
		A.CallTo(() => builder.Services).Returns(services);
		A.CallTo(() => builder.UseMiddleware<TracingMiddleware>()).Returns(builder);
		A.CallTo(() => builder.UseMiddleware<MetricsMiddleware>()).Returns(builder);
		return builder;
	}
}
