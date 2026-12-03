// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Projections;

using Tests.Shared.Helpers;

namespace Excalibur.EventSourcing.Tests.Core.Diagnostics;

/// <summary>
/// Event-sourcing meters come from the container's <see cref="System.Diagnostics.Metrics.IMeterFactory"/>, and a
/// component never disposes a meter the factory owns.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventSourcingMeterScopeShould
{
	private const string CapacityMeterName = "Excalibur.EventSourcing.ProjectionCapacity";

	[Fact]
	public void Create_projection_capacity_instruments_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddExcaliburEventSourcing();
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<ProjectionCapacity>();

		provider.ShouldBeCreatedByTheContainersFactory(CapacityMeterName);
	}

	[Fact]
	public void Leave_the_factory_owned_materialized_view_meter_alive_when_the_metrics_are_disposed()
	{
		// A factory whose meters are ordinary Meter instances, so a component disposing one really tears it down.
		using var factory = new TestMeterFactory();
		var services = new ServiceCollection();
		_ = services.AddSingleton<System.Diagnostics.Metrics.IMeterFactory>(factory);
		_ = services.AddMaterializedViews(static builder => builder.WithMetrics());
		using var provider = services.BuildServiceProvider();
		var metrics = provider.GetRequiredService<MaterializedViewMetrics>();

		// Liveness first: the factory's meter publishes the instruments.
		PublishedByFactory(factory).ShouldBeGreaterThan(0);

		metrics.Dispose();

		// Safety: disposing the component must not tear down a meter the container's factory owns.
		PublishedByFactory(factory).ShouldBeGreaterThan(0);
	}

	private static int PublishedByFactory(TestMeterFactory factory)
	{
		var count = 0;
		using var listener = new System.Diagnostics.Metrics.MeterListener
		{
			InstrumentPublished = (instrument, _) =>
			{
				if (instrument.Meter.Name == MaterializedViewMetrics.MeterName && factory.Owns(instrument.Meter))
				{
					count++;
				}
			},
		};
		listener.Start();
		return count;
	}
}
