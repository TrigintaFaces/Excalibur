// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Reflection;

namespace Excalibur.Saga.Telemetry;

internal static class SagaHandlerTelemetry
{
    internal static bool IsCallerCancellation(Exception error, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested) { return false; }
        while (error is TargetInvocationException { InnerException: { } inner }) { error = inner; }
        return error is OperationCanceledException;
    }

    internal static void RecordDispatchFailure(string sagaType)
    {
        try { SagaMetrics.RecordSagaFailed(sagaType); }
        catch (Exception error) when (error is not (AccessViolationException or StackOverflowException)) { }
    }

    internal static HandlerMeasurement MeasureHandler(string sagaType)
    {
        try
        {
            var measurement = new HandlerMeasurement(sagaType, SagaMetrics.HandlerDurationEnabled, SagaMetrics.ActiveHandlersEnabled);
            measurement.Enter();
            return measurement;
        }
        catch (Exception error) when (error is not (AccessViolationException or StackOverflowException))
        {
            // First-use instrument publication also invokes listeners synchronously. Keep this
            // boundary outside SagaMetrics so a failed type initializer cannot prevent handling.
            return default;
        }
    }

    internal readonly struct HandlerMeasurement(string sagaType, bool enabled, bool active) : IDisposable
    {
        private readonly long _started = enabled ? Stopwatch.GetTimestamp() : 0;

        internal void Enter()
        {
            if (active) { SagaMetrics.IncrementActive(sagaType); }
        }

        public void Dispose()
        {
            if (active)
            {
                try { SagaMetrics.DecrementActive(sagaType); }
                catch (Exception error) when (error is not (AccessViolationException or StackOverflowException)) { }
            }

            if (!enabled)
            {
                return;
            }

            try
            {
                SagaMetrics.RecordHandlerDuration(sagaType, Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
            }
            catch (Exception error) when (error is not (AccessViolationException or StackOverflowException))
            {
                // A listener must not change business outcomes or replace handler exceptions.
            }
        }
    }
}
