// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Excalibur.Dispatch.Middleware.Tests.Resilience;

/// <summary>
/// Listens to Polly's meter and records each <c>resilience.polly.strategy.events</c> measurement against its
/// pipeline name and instance name.
/// </summary>
internal sealed class PollyEventRecorder : IDisposable
{
	private readonly MeterListener _listener = new();
	private readonly ConcurrentQueue<(string Pipeline, string? Instance, string Event)> _events = new();

	public PollyEventRecorder()
	{
		_listener.InstrumentPublished = (instrument, listener) =>
		{
			if (instrument.Meter.Name == "Polly" && instrument.Name == "resilience.polly.strategy.events")
			{
				listener.EnableMeasurementEvents(instrument);
			}
		};
		_listener.SetMeasurementEventCallback<int>((_, _, tags, _) => Record(tags));
		_listener.SetMeasurementEventCallback<long>((_, _, tags, _) => Record(tags));
		_listener.Start();
	}

	public IReadOnlyList<string> Events(string pipeline) =>
		_events.Where(e => e.Pipeline == pipeline).Select(e => e.Event).ToList();

	public IReadOnlyList<string> Events(string pipeline, string instance) =>
		_events.Where(e => e.Pipeline == pipeline && e.Instance == instance).Select(e => e.Event).ToList();

	public void Dispose() => _listener.Dispose();

	private void Record(ReadOnlySpan<KeyValuePair<string, object?>> tags)
	{
		string? pipeline = null;
		string? instance = null;
		string? eventName = null;
		foreach (var tag in tags)
		{
			switch (tag.Key)
			{
				case "pipeline.name":
					pipeline = tag.Value?.ToString();
					break;
				case "pipeline.instance":
					instance = tag.Value?.ToString();
					break;
				case "event.name":
					eventName = tag.Value?.ToString();
					break;
				default:
					break;
			}
		}

		if (pipeline is not null && eventName is not null)
		{
			_events.Enqueue((pipeline, instance, eventName));
		}
	}
}
