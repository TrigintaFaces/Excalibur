// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;

namespace Excalibur.Dispatch.Tests.Diagnostics;

/// <summary>
/// The core components that own a meter get it from the container's <see cref="IMeterFactory"/>. A
/// component that built a process-wide <c>new Meter</c> when no factory was registered shared its
/// instruments with every listener and every other host in the process.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class CoreMeterFactoryScopeShould
{
	[Fact]
	public void Create_the_telemetry_providers_meters_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatchTelemetry(_ => { });
		using var provider = services.BuildServiceProvider();

		var meter = provider.GetRequiredService<IDispatchTelemetryProvider>().GetMeter("scope-probe");

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		meter.Scope.ShouldBeSameAs(factory);
	}

	[Fact]
	public void Create_the_in_memory_deduplicators_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(d => d.UseInbox());
		using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == DispatchTelemetryConstants.Meters.ExactlyOnce)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		_ = provider.GetRequiredService<IInMemoryDeduplicator>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters) { meters.ShouldContain(m => ReferenceEquals(m.Scope, factory)); }
	}
}
