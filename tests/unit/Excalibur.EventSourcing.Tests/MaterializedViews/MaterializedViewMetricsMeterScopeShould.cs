// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Diagnostics;

namespace Excalibur.EventSourcing.Tests.MaterializedViews;

/// <summary>
/// The materialized-view health-check registration builds its metrics' meter from the container's
/// <see cref="IMeterFactory"/>. Before, the container fell back to the parameterless constructor whenever
/// no factory was registered, and that constructor created a process-wide meter.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class MaterializedViewMetricsMeterScopeShould
{
	[Fact]
	public void Build_the_materialized_view_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddMaterializedViews(views => views.WithHealthChecks(_ => { }));
		using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == MaterializedViewMetrics.MeterName)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		_ = provider.GetRequiredService<MaterializedViewMetrics>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters) { meters.ShouldContain(m => ReferenceEquals(m.Scope, factory)); }
	}
}
