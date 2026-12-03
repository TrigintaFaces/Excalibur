// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Excalibur.EventSourcing.Diagnostics;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// Unit tests for ProjectionObservability (R27.47).
/// Validates metric instrument creation and recording.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ProjectionObservabilityShould : IDisposable
{
	private readonly TestMeterFactory _meterFactory;
	private readonly MeterListener _listener;
	// ConcurrentBag, not List: a MeterListener callback runs on WHATEVER THREAD RECORDS THE MEASUREMENT.
	// List<T>.Add resizes with a Count-then-Array.Copy that a concurrent append invalidates, surfacing as
	// "Destination array was not long enough". Because InstrumentPublished filters by meter NAME, which every
	// instance of a decorator shares, the corrupting thread is often a DIFFERENT test class in the same
	// assembly — so the failure gets reported against that sibling and reproduces only in a full shard run.
	private readonly ConcurrentBag<(string Name, object Value, KeyValuePair<string, object?>[] Tags)> _recordings = [];

	public ProjectionObservabilityShould()
	{
		_meterFactory = new TestMeterFactory();
		_listener = new MeterListener();
		_listener.InstrumentPublished = (instrument, listener) =>
		{
			// Keyed on this test's meter INSTANCE, not the shared name: every ProjectionObservability in the
			// assembly creates a meter with that name, and a sibling's measurement must not land here.
			if (_meterFactory.Owns(instrument.Meter))
			{
				listener.EnableMeasurementEvents(instrument);
			}
		};
		_listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
		{
			_recordings.Add((instrument.Name, measurement, tags.ToArray()));
		});
		_listener.Start();
	}

	public void Dispose()
	{
		_listener.Dispose();
		_meterFactory.Dispose();
	}

	/// <summary>
	/// R27.47: Projection error counter incremented.
	/// </summary>
	[Fact]
	public void EmitErrorCounter()
	{
		// Arrange
		var obs = new ProjectionObservability(_meterFactory);

		// A sibling test class records on a meter with the same NAME from its own factory, concurrently.
		// A listener keyed on the meter name would collect that measurement too, and which one FirstOrDefault
		// returns depends on thread scheduling. Recording it on this thread after the act makes the bag's LIFO
		// order hand back the foreign one, so the interference is deterministic instead of occasional.
		using var foreignFactory = new TestMeterFactory();
		var foreign = new ProjectionObservability(foreignFactory);

		// Act
		obs.RecordError("OrderSummary", "InvalidOperationException");
		foreign.RecordError("ForeignProjection", "TimeoutException");
		_listener.RecordObservableInstruments();

		// Assert
		var errorRecording = _recordings.FirstOrDefault(r => r.Name == "excalibur.projection.error.count");
		errorRecording.ShouldNotBe(default);
		((long)errorRecording.Value).ShouldBe(1);
		errorRecording.Tags.ShouldContain(t => t.Key == "projection.type" && (string)t.Value! == "OrderSummary");
		errorRecording.Tags.ShouldContain(t => t.Key == "error.type" && (string)t.Value! == "InvalidOperationException");
	}

	/// <summary>
	/// Validates null constructor argument.
	/// </summary>
	[Fact]
	public void ThrowOnNullMeterFactory()
	{
		Should.Throw<ArgumentNullException>(() =>
			new ProjectionObservability(null!));
	}

	/// <summary>
	/// Simple IMeterFactory for tests (creates real Meter instances).
	/// </summary>
	private sealed class TestMeterFactory : IMeterFactory
	{
		private readonly ConcurrentDictionary<Meter, byte> _meters = new();

		public Meter Create(MeterOptions options)
		{
			var meter = new Meter(options);
			_meters[meter] = 0;
			return meter;
		}

		public bool Owns(Meter meter) => _meters.ContainsKey(meter);

		public void Dispose()
		{
			foreach (var meter in _meters.Keys)
			{
				meter.Dispose();
			}
		}
	}
}
