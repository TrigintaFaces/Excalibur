// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// Executes a scheduled erasure request whose grace period has elapsed, destroying the subject's keys.
/// </summary>
/// <remarks>
/// <para>
/// This is the <b>manual trigger</b> for erasure, and it exists so a host that cannot run a background
/// service can still drive the schedule. A serverless function, a cron-invoked worker or an operator
/// endpoint resolves this and calls <see cref="ExecuteAsync"/> for a request that has come due. Hosts that
/// are happy to run a background service need not touch it: the shipped scheduler resolves this same
/// abstraction and calls it on every pass, so the two paths are the same code and cannot drift.
/// </para>
/// <para>
/// It is deliberately separate from <see cref="IErasureService"/>, which is the surface for submitting,
/// querying and cancelling requests. Submitting is a data-subject-facing act and is always available;
/// executing is an infrastructure act that happens once the grace period has passed, and the separation
/// keeps a host from reaching for one when it meant the other.
/// </para>
/// <para>
/// <b>Executing does not bypass anything.</b> A request that has not yet come due is not executed by
/// calling this: the store refuses the execution claim with <see cref="ErasureClaimOutcome.NotDue"/>, no
/// key is touched, and the request stays cancellable. Waiving the grace period is a per-request
/// decision made at submission through <c>ErasureRequest.GracePeriodOverride</c> (floored by
/// <c>ErasureOptions.MinimumGracePeriod</c>), which keeps the waiver attributable to the requester.
/// Likewise, destruction is still followed by verification: a completion certificate is issued only when
/// the key provider confirms every enumerated key destroyed.
/// </para>
/// </remarks>
public interface IErasureExecutor
{
	/// <summary>
	/// Executes a scheduled erasure request, destroying the data subject's encryption keys.
	/// </summary>
	/// <param name="requestId">The erasure request's tracking identifier.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// The outcome, carrying which keys were destroyed and, on failure, why. Destruction and
	/// <i>certification</i> are separate steps: a successful result means the keys are gone, not that a
	/// completion certificate has been issued.
	/// </returns>
	Task<ErasureExecutionResult> ExecuteAsync(
		Guid requestId,
		CancellationToken cancellationToken);
}
