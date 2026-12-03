// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Tests;

/// <summary>
/// The adapter-level transport meter follows the OpenTelemetry messaging metrics conventions
/// (https://opentelemetry.io/docs/specs/semconv/messaging/messaging-metrics/): the operation duration is
/// <c>messaging.client.operation.duration</c> in seconds, the meter comes from the container's
/// <see cref="IMeterFactory"/>, and the adapter does not count sends a second time beside the telemetry
/// decorators' <c>messaging.client.sent.messages</c>.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class TransportOperationDurationShould
{
	[Fact]
	public async Task RecordTheSendDurationInSecondsFromTheContainersMeterFactory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryTransport("duration-probe");
		await using var provider = services.BuildServiceProvider();
		var factory = provider.GetRequiredService<IMeterFactory>();

		var published = new List<Instrument>();
		var durations = new List<(double Value, Dictionary<string, object?> Tags)>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (instrument.Meter.Name == TransportMeter.MeterName && ReferenceEquals(instrument.Meter.Scope, factory))
			{
				lock (published) { published.Add(instrument); }
				l.EnableMeasurementEvents(instrument);
			}
		};
		listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
		{
			if (instrument.Name == "messaging.client.operation.duration")
			{
				lock (durations) { durations.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))); }
			}
		});
		listener.Start();

		var adapter = provider.GetRequiredService<InMemoryTransportAdapter>();
		await adapter.StartAsync(CancellationToken.None);
		await adapter.SendAsync(new ProbeMessage(), "orders", new MessageContext(), CancellationToken.None);
		await adapter.StopAsync(CancellationToken.None);

		var duration = published.SingleOrDefault(i => i.Name == "messaging.client.operation.duration");
		duration.ShouldNotBeNull("the operation duration must come from the container's meter factory");
		duration.Unit.ShouldBe("s");
		var send = durations.ShouldHaveSingleItem();
		send.Tags["messaging.operation.name"].ShouldBe("send");
		send.Tags["messaging.system.name"].ShouldBe("inmemory");
		send.Tags.ShouldNotContainKey("error.type");
		send.Value.ShouldBeLessThan(60, "seconds, not milliseconds");

		published.Select(i => i.Name).ShouldNotContain("dispatch.transport.messages_sent_total",
			"the telemetry decorators own the sent-message count");
		published.Select(i => i.Name).ShouldNotContain("dispatch.transport.send.duration");
	}

	[Fact]
	public async Task GiveEachContainerItsOwnConnectionState()
	{
		await using var first = BuildProvider();
		await using var second = BuildProvider();
		var adapter = first.GetRequiredService<InMemoryTransportAdapter>();
		await adapter.StartAsync(CancellationToken.None);
		await adapter.StopAsync(CancellationToken.None);

		Readings(first).ShouldNotBeEmpty("the container whose adapter ran reports its state");
		Readings(second).ShouldBeEmpty("a second host in the same process does not see the first host's transports");

		static ServiceProvider BuildProvider()
		{
			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddInMemoryTransport("isolation-probe");
			return services.BuildServiceProvider();
		}
	}

	private static List<int> Readings(IServiceProvider provider)
	{
		var factory = provider.GetRequiredService<IMeterFactory>();
		_ = provider.GetRequiredService<InMemoryTransportAdapter>();
		var readings = new List<int>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (instrument.Name == "dispatch.transport.connection_status" && ReferenceEquals(instrument.Meter.Scope, factory))
			{
				l.EnableMeasurementEvents(instrument);
			}
		};
		listener.SetMeasurementEventCallback<int>((_, value, _, _) => readings.Add(value));
		listener.Start();
		listener.RecordObservableInstruments();
		return readings;
	}

	private sealed class ProbeMessage : IDispatchMessage;
}
