// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// How often, and how far apart, an activity that throws is attempted before its failure is terminal.
/// </summary>
/// <remarks>
/// A failed attempt below <see cref="MaxAttempts"/> journals <see cref="ActivityAttemptFailed"/> with the
/// instant the next attempt is due, and the episode ends; the instance is resumed when that instant is
/// reached by the store's clock. The delay before attempt n + 1 is
/// <c>min(InitialInterval × BackoffCoefficient^(n - 1), MaxInterval)</c>. The failure of the last attempt
/// journals <see cref="ActivityFailed"/> and surfaces in the body as <see cref="WorkflowActivityException"/>.
/// </remarks>
public sealed class ActivityRetryPolicy
{
    /// <summary>Gets the policy that attempts an activity once: its first failure is terminal.</summary>
    public static ActivityRetryPolicy None { get; } = new();

    /// <summary>Gets the number of attempts, including the first.</summary>
    /// <value>At least 1. Defaults to 1.</value>
    public int MaxAttempts { get; init; } = 1;

    /// <summary>Gets the delay before the second attempt.</summary>
    /// <value>Greater than zero. Defaults to one second.</value>
    public TimeSpan InitialInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the factor each further delay is multiplied by.</summary>
    /// <value>At least 1. Defaults to 2.</value>
    public double BackoffCoefficient { get; init; } = 2.0;

    /// <summary>Gets the largest delay between attempts.</summary>
    /// <value>At least <see cref="InitialInterval"/>. Defaults to five minutes.</value>
    public TimeSpan MaxInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets how long one attempt may run before it is cancelled and counted as a failed attempt.</summary>
    /// <remarks>
    /// The attempt's cancellation token is cancelled when the timeout elapses on the registered
    /// <see cref="TimeProvider"/>; an activity that observes it ends the attempt, which is then retried or, on
    /// the last attempt, fails the step. An activity that ignores its token is not stopped, and an attempt
    /// that timed out may still land its effect, so effects must stay idempotent.
    /// </remarks>
    /// <value>Greater than zero, or <see langword="null"/> (the default) for no timeout.</value>
    public TimeSpan? AttemptTimeout { get; init; }

    /// <summary>Gets how long an attempt may go without calling <see cref="WorkflowActivityContext.Heartbeat"/>.</summary>
    /// <remarks>
    /// When it elapses on the registered <see cref="TimeProvider"/> the attempt's token is cancelled and the
    /// attempt counts as failed, so a long activity that stops making progress is retried rather than holding
    /// its instance. Each heartbeat restarts the period.
    /// </remarks>
    /// <value>Greater than zero, or <see langword="null"/> (the default) for no heartbeat timeout.</value>
    public TimeSpan? HeartbeatTimeout { get; init; }

    /// <summary>Gets the delay after a failed attempt.</summary>
    /// <param name="failedAttempt">The one-based number of the attempt that failed.</param>
    /// <returns>The delay before the next attempt.</returns>
    internal TimeSpan DelayAfter(int failedAttempt)
    {
        var ticks = InitialInterval.Ticks * Math.Pow(BackoffCoefficient, failedAttempt - 1);
        return ticks >= MaxInterval.Ticks ? MaxInterval : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>Throws when the policy cannot be applied.</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1, nameof(MaxAttempts));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(InitialInterval, TimeSpan.Zero, nameof(InitialInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(BackoffCoefficient, 1.0, nameof(BackoffCoefficient));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInterval, InitialInterval, nameof(MaxInterval));
        if (AttemptTimeout is { } timeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, nameof(AttemptTimeout));
        }

        if (HeartbeatTimeout is { } heartbeat)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(heartbeat, TimeSpan.Zero, nameof(HeartbeatTimeout));
        }
    }
}
