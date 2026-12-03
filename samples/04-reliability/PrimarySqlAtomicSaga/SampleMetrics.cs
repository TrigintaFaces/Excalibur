// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;
using Excalibur.Saga.Telemetry;

namespace PrimarySqlAtomicSaga;

internal sealed class SampleMetrics : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
    private long _handlers;
    private long _lifetimes;

    internal SampleMetrics()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == SagaMetrics.MeterName) { listener.EnableMeasurementEvents(instrument); }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!IsOrderSaga(tags)) { return; }
            if (instrument.Name == "dispatch.saga.active") { _counts[instrument.Name] = value; }
            else { _counts[instrument.Name] = _counts.GetValueOrDefault(instrument.Name) + value; }
        });
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (!IsOrderSaga(tags) || value < 0) { return; }
            if (instrument.Name == "dispatch.saga.handler_duration") { _handlers++; }
            if (instrument.Name == "dispatch.saga.duration") { _lifetimes++; }
        });
        _listener.Start();
    }

    internal void Verify()
    {
        _listener.RecordObservableInstruments();
        if (_counts.GetValueOrDefault("dispatch.saga.started_total") != 1
            || _counts.GetValueOrDefault("dispatch.saga.completed_total") != 1
            || _counts.GetValueOrDefault("dispatch.saga.failed_total") != 0
            || !_counts.TryGetValue("dispatch.saga.active", out var active) || active != 0
            || _handlers != 2 || _lifetimes != 1)
        {
            throw new InvalidOperationException("Saga telemetry did not match the acknowledged start, replay, and completion.");
        }

        Console.WriteLine("SAGA_METRICS_START_1_COMPLETE_1_HANDLERS_2_LIFETIME_1_ACTIVE_0");
    }

    public void Dispose() => _listener.Dispose();

    private static bool IsOrderSaga(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == "saga_type" && Equals(tag.Value, nameof(OrderSaga))) { return true; }
        }
        return false;
    }
}
