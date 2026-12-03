// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.LeaderElection.Diagnostics;
using Excalibur.LeaderElection.InMemory;

namespace Excalibur.LeaderElection.Tests.Diagnostics;

/// <summary>
/// The leader-election telemetry wrappers get their meter from the container's <see cref="IMeterFactory"/>.
/// Before, every registration passed an optional factory and the instrumentation built a process-wide
/// meter whenever none was registered.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
[Trait("Feature", "LeaderElection")]
public sealed class LeaderElectionTelemetryMeterScopeShould
{
	[Fact]
	public async Task Build_the_telemetry_factory_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddLeaderElectionFactory<InMemoryLeaderElectionFactory>();
		_ = services.AddLeaderElectionTelemetry();
		await using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == LeaderElectionTelemetryConstants.MeterName)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		var elections = provider.GetRequiredService<TelemetryLeaderElectionFactory>();
		await using var election = (IAsyncDisposable)elections.CreateElection("meter-scope", "candidate");

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters) { meters.ShouldContain(m => ReferenceEquals(m.Scope, factory)); }
	}
}
