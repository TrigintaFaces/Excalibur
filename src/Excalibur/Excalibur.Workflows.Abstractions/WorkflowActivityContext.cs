// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// Identifies one activity step of one workflow instance, for the activity to make its effect idempotent.
/// </summary>
/// <param name="TenantId">The tenant partition the instance belongs to.</param>
/// <param name="InstanceId">The workflow instance identifier.</param>
/// <param name="StepOrdinal">The zero-based step ordinal of this activity call within the instance.</param>
/// <param name="Attempt">The one-based attempt number. It changes between attempts; the idempotency key does not.</param>
/// <param name="IdempotencyKey">
/// A key for the step's effect: the tenant, the instance identifier and the step ordinal, composed as
/// escaped colon-separated segments. It is the same for every attempt of the step and differs between
/// tenants that use the same instance identifier. Pass it to the system the activity changes (as an
/// idempotency key, a conditional-write key or a unique constraint) so a repeated attempt is a no-op there.
/// </param>
public sealed record WorkflowActivityContext(
	string TenantId,
	string InstanceId,
	int StepOrdinal,
	int Attempt,
	string IdempotencyKey)
{
	/// <summary>
	/// Reports that the attempt is alive. When the activity's retry policy sets a heartbeat timeout, an attempt
	/// that goes that long without calling this is cancelled and counted as a failed attempt.
	/// </summary>
	public void Heartbeat() => HeartbeatSink?.Invoke();

	internal Action? HeartbeatSink { get; init; }
}
