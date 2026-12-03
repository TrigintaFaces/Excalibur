// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>Bounded health observations for one singleton global-stream query.</summary>
internal sealed class GlobalStreamGapTracker
{
    internal const int Capacity = 1024;
    private readonly Lock _sync = new();
    private readonly Dictionary<long, Observation> _gaps = [];
    private readonly Queue<Recovery> _recoveries = new();
    private long _generation;
    private long _recoveryFloor;
    private DateTimeOffset? _overflowSince;

    private sealed record Observation(long Generation, DateTimeOffset Since);
    private readonly record struct Recovery(long After, long Through, long CapturedGeneration, long CompletedGeneration);

    internal long CaptureGeneration()
    {
        lock (_sync) { return _generation; }
    }

    internal (DateTimeOffset? GapSince, DateTimeOffset? OverflowSince, int Count) Snapshot
    {
        get
        {
            lock (_sync)
            {
                DateTimeOffset? oldest = null;
                foreach (var gap in _gaps.Values)
                {
                    if (oldest is null || gap.Since < oldest) { oldest = gap.Since; }
                }
                return (oldest, _overflowSince, _gaps.Count);
            }
        }
    }

    // I/O happens before this method. Only the validated contiguous prefix supplies recovery evidence.
    internal void Observe(long capturedGeneration, long after, long through, long? missing)
    {
        lock (_sync)
        {
            if (_gaps.Count > 0)
            {
                foreach (var position in _gaps.Keys.Where(p => p > after && p <= through).ToArray())
                {
                    if (_gaps[position].Generation <= capturedGeneration)
                    {
                        _gaps.Remove(position);
                        _generation++;
                    }
                }
            }

            // Retain position-specific evidence even before a pending read reports its hole.
            // An unrelated recovery must not suppress that delayed observation.
            if (through > after)
            {
                if (_recoveries.Count == Capacity)
                {
                    _recoveryFloor = _recoveries.Dequeue().CompletedGeneration;
                }
                _recoveries.Enqueue(new Recovery(after, through, capturedGeneration, ++_generation));
            }

            if (missing is not { } next || _gaps.ContainsKey(next)) { return; }
            foreach (var recovery in _recoveries)
            {
                if (recovery.After < next && next <= recovery.Through
                    && recovery.CompletedGeneration > capturedGeneration
                    && recovery.CapturedGeneration >= capturedGeneration)
                {
                    return;
                }
            }

            // Evicted evidence cannot decide whether an ancient result describes a recovered hole.
            // Fail visibly rather than inventing either recovery or a complete gap inventory.
            if (capturedGeneration < _recoveryFloor)
            {
                _overflowSince ??= DateTimeOffset.UtcNow;
                return;
            }
            if (_gaps.Count == Capacity)
            {
                if (_overflowSince is null)
                {
                    _overflowSince = DateTimeOffset.UtcNow;
                    _generation++;
                }
                return;
            }

            _gaps.Add(next, new Observation(++_generation, DateTimeOffset.UtcNow));
        }
    }
}
