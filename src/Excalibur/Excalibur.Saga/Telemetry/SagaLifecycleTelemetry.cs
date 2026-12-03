// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Telemetry;

internal static class SagaLifecycleTelemetry
{
    internal static void Acknowledged(string sagaType, bool started, bool completed,
        DateTimeOffset? startedAt = null, DateTimeOffset? completedAt = null)
    {
        if (started)
        {
            try { SagaMetrics.RecordSagaStarted(sagaType); }
            catch (Exception error) when (error is not (AccessViolationException or StackOverflowException)) { }
        }

        if (completed)
        {
            try { SagaMetrics.RecordSagaCompleted(sagaType); }
            catch (Exception error) when (error is not (AccessViolationException or StackOverflowException)) { }
            if (startedAt is { } beginning && completedAt is { } end && end >= beginning)
            {
                try { SagaMetrics.RecordSagaDuration(sagaType, (end - beginning).TotalMilliseconds); }
                catch (Exception error) when (error is not (AccessViolationException or StackOverflowException)) { }
            }
        }
        // Metrics are best effort. Neither publication nor measurement callbacks may turn an
        // acknowledged persistence result into a business failure. Each instrument is independent.
    }
}
