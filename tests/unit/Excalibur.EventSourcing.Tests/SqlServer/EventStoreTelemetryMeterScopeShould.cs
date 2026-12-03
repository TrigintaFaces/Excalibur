// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.EventSourcing.Observability;

namespace Excalibur.EventSourcing.Tests.SqlServer;

/// <summary>
/// The telemetry meters the event-sourcing registrations wrap around a store come from the container's
/// <see cref="IMeterFactory"/>. A registration that fell back to a process-wide <c>new Meter</c> when no
/// factory was registered shared its instruments with every listener and every other host in the process.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class EventStoreTelemetryMeterScopeShould
{
	private const string Connection = "Server=localhost;Database=MeterScope;Integrated Security=true;TrustServerCertificate=true";

	[Fact]
	public async Task Build_the_SqlServer_store_meters_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSqlServerEventSourcing(o => { o.ConnectionString = Connection; o.HealthChecks.RegisterHealthChecks = false; });

		await using var provider = services.BuildServiceProvider();
		var meters = Capture(EventSourcingMeters.EventStore, EventSourcingMeters.SnapshotStore);
		using (meters.Listener)
		{
			_ = provider.GetRequiredKeyedService<IEventStore>("default");
			_ = provider.GetRequiredKeyedService<ISnapshotStore>("default");

			var factory = provider.GetService<IMeterFactory>();
			factory.ShouldNotBeNull("the registration must register the container's meter factory");
			meters.Scoped(EventSourcingMeters.EventStore, factory).ShouldBeTrue();
			meters.Scoped(EventSourcingMeters.SnapshotStore, factory).ShouldBeTrue();
		}
	}

	[Fact]
	public async Task Build_the_throughput_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(A.Fake<IEventStore>());
		_ = services.AddEventStoreThroughputMetrics();

		await using var provider = services.BuildServiceProvider();
		var meters = Capture(EventSourcingMeters.EventStore);
		using (meters.Listener)
		{
			_ = provider.GetRequiredService<IEventStore>();

			var factory = provider.GetService<IMeterFactory>();
			factory.ShouldNotBeNull("the registration must register the container's meter factory");
			meters.Scoped(EventSourcingMeters.EventStore, factory).ShouldBeTrue();
		}
	}

	private static Captured Capture(params string[] names)
	{
		var captured = new Captured(new MeterListener(), []);
		captured.Listener.InstrumentPublished = (instrument, _) =>
		{
			if (names.Contains(instrument.Meter.Name))
			{
				lock (captured.Meters) { captured.Meters.Add(instrument.Meter); }
			}
		};
		captured.Listener.Start();
		return captured;
	}

	private sealed record Captured(MeterListener Listener, List<Meter> Meters)
	{
		// Other tests in this assembly build meters of the same name from their own containers, so the
		// property is that THIS container's factory produced one, not that every meter of the name is ours.
		public bool Scoped(string name, IMeterFactory factory)
		{
			lock (Meters) { return Meters.Exists(m => m.Name == name && ReferenceEquals(m.Scope, factory)); }
		}
	}
}
