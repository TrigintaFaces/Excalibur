// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Testing.Conformance;

namespace Excalibur.Testing.Conformance.Tests;

/// <summary>
/// Binds the transition rule for <see cref="ErasureRequestStatus.AwaitingRetentionConvergence"/>, whose
/// absence would not have failed anything.
/// </summary>
/// <remarks>
/// <para>
/// <b>The switch this exercises ends in a permissive default.</b> Explicit arms exist for three target
/// statuses; every other target is legal from every source. So a new status added WITHOUT an arm is
/// writable over a request that has already reached <see cref="ErasureRequestStatus.Completed"/> and
/// issued its completion certificate — recording a pre-outcome deferral over a finished erasure, which
/// tells an auditor a completed erasure is being withheld.
/// </para>
/// <para>
/// <b>Nothing would have reported that.</b> The arm would simply have been absent, the default would have
/// applied, and the conformance kit would have stayed green: a missing arm is indistinguishable from a
/// deliberately permissive one, which is why this is asserted rather than assumed.
/// </para>
/// <para>
/// <b>The safety and liveness halves are both here by necessity.</b> A rule that refused the status from
/// every source would satisfy the safety arm alone while making the state unreachable — the status could
/// never be written, the bound could never fire, and a stale instance would re-poll forever in silence,
/// which is the defect the status exists to end.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ADeferralIsNotWritableOverAFinishedErasureShould
{
	/// <summary>
	/// A terminal, certificated outcome must not be overwritten by a deferral.
	/// </summary>
	/// <param name="source">The status the request already holds.</param>
	[Theory]
	[InlineData(ErasureRequestStatus.Completed)]
	[InlineData(ErasureRequestStatus.Cancelled)]
	[InlineData(ErasureRequestStatus.Failed)]
	[InlineData(ErasureRequestStatus.PartiallyCompleted)]
	[InlineData(ErasureRequestStatus.CompletedExceptConcurrentWrites)]
	public void RefuseConvergenceDeferralFromAnOutcome(ErasureRequestStatus source)
	{
		ErasureTransitionAuthority.IsLegal(
			ErasureRequestStatus.AwaitingRetentionConvergence,
			source,
			hasCompletedAt: source is ErasureRequestStatus.Completed,
			hasCancelledAt: source is ErasureRequestStatus.Cancelled)
			.ShouldBeFalse(
				$"a request already at {source} has reached an outcome, and a retention-convergence "
				+ "deferral is a PRE-outcome state. Writing one over it would report a finished erasure "
				+ "as withheld, and over a Completed request that erasure has a signed certificate.");
	}

	/// <summary>
	/// The state must still be reachable from the statuses an execution actually passes through.
	/// </summary>
	/// <param name="source">The status the request holds when the instance finds its view is behind.</param>
	/// <remarks>
	/// Without this, a rule refusing the status everywhere would pass the arm above while making the
	/// bound unfireable — and an unfireable bound returns the seam to the silent re-polling it was added
	/// to end. <c>AwaitingRetentionConvergence</c> appears as its own source because a later pass on a
	/// still-behind instance must be able to re-record it.
	/// </remarks>
	[Theory]
	[InlineData(ErasureRequestStatus.Pending)]
	[InlineData(ErasureRequestStatus.Scheduled)]
	[InlineData(ErasureRequestStatus.InProgress)]
	[InlineData(ErasureRequestStatus.AwaitingRetentionConvergence)]
	public void PermitConvergenceDeferralFromAnInFlightRequest(ErasureRequestStatus source)
	{
		ErasureTransitionAuthority.IsLegal(
			ErasureRequestStatus.AwaitingRetentionConvergence,
			source,
			hasCompletedAt: false,
			hasCancelledAt: false)
			.ShouldBeTrue(
				$"an instance that discovers its retention view is behind while the request is at {source} "
				+ "must be able to record that, or the bound can never fire and the request re-polls "
				+ "forever with nothing saying why");
	}

	/// <summary>
	/// The hand-maintained enumeration must include the new member, or it ships with no coverage.
	/// </summary>
	/// <remarks>
	/// <c>AllStatuses</c> is a list someone maintains by hand, and the conformance suites derive their
	/// per-provider coverage from it. A member missing from it is exercised by nothing across every
	/// provider while the kit reports success — so the count is asserted rather than trusted.
	/// </remarks>
	[Fact]
	public void IncludeEveryStatusInTheHandMaintainedEnumeration()
	{
		ErasureTransitionAuthority.AllStatuses.Length.ShouldBe(
			Enum.GetValues<ErasureRequestStatus>().Length,
			"AllStatuses is maintained by hand and drives per-provider conformance coverage. A member "
			+ "absent from it is covered by nothing, in every provider, while the kit stays green.");

		ErasureTransitionAuthority.AllStatuses.ShouldContain(
			ErasureRequestStatus.AwaitingRetentionConvergence,
			"the status this change adds must be among the enumerated ones");
	}
}
