// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

namespace Excalibur.Data.IdentityMap.Tests.IdentityMap;

/// <summary>
/// The identity-map telemetry decorator gets its meter from the container's <see cref="IMeterFactory"/>.
/// Before, the registration passed a null factory whenever none was registered and the decorator built a
/// process-wide meter instead.
/// </summary>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "Data.IdentityMap")]
public sealed class IdentityMapTelemetryMeterScopeShould
{
	[Fact]
	public void Build_the_decorators_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		services.AddInMemoryIdentityMap();
		using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == Diagnostics.TelemetryIdentityMapStoreDecorator.MeterName)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		_ = provider.GetRequiredService<IIdentityMapStore>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters) { meters.ShouldContain(m => ReferenceEquals(m.Scope, factory)); }
	}
}
