// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Compliance;
using Excalibur.Compliance.Monitoring;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Compliance.Tests.Monitoring;

/// <summary>
/// <see cref="ComplianceMetrics"/> takes its meter from the container's <see cref="IMeterFactory"/>.
/// A meter built with <c>new Meter</c> is process-wide, so two hosts in one process, or two test
/// containers, shared the same instruments.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ComplianceMetricsMeterScopeShould
{
	[Fact]
	public void Create_its_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddComplianceMetrics();
		using var provider = services.BuildServiceProvider();

		var metrics = provider.GetRequiredService<ComplianceMetrics>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		metrics.Meter.Scope.ShouldBeSameAs(factory);
	}
}
