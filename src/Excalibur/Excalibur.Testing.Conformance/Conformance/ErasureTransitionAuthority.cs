// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// The single statement of which erasure status writes are legal, against which every provider's
/// hand-written predicate is checked.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS INTERNAL AND LIVES IN THE TEST KIT RATHER THAN BESIDE THE STORES. The rule it states is
/// enforced inside each provider's single conditional UPDATE, and it has to stay there: the comparison is
/// a pre-claim liveness device, so a caller that read the status, consulted a shared authority and then
/// wrote would have converted one atomic statement into check-then-act. That exact regression already
/// happened once in this subsystem and the postmortem is still in the tree, in
/// <c>ErasureSchedulerBackgroundService</c>: a claim landing between the read and the write is invisible
/// to the check. Shipping the authority in a production assembly makes that mistake available to
/// everyone who finds it. Here it is not reachable from production, so "consult the authority, then
/// write" does not compile.
/// </para>
/// <para>
/// WHY IT IS KEYED ON THE TARGET, not on the (source, target) pair. Every legality conjunct in all three
/// providers has the form "the write is not T, or else &lt;condition&gt;", so the target selects the rule
/// and the source is an input to it. A pair matrix would also have nowhere to put the third column: the
/// fence exemption is a property of the target alone, and it is the one fact whose loss destroys retained
/// data, because a dropped legal hold lets a run complete over records a controller asserted a legal
/// basis to keep.
/// </para>
/// <para>
/// WHY TERMINALITY IS NOT READ FROM THE STATUS. The status field is NOT monotone — <c>Completed</c> to
/// <c>Failed</c> is a legal write a supervisor may make, which is how a finished erasure was once
/// laundered back to <c>Scheduled</c> in two ordinary steps with no legal hold involved. Only the durable
/// instants are monotone: once a completion or cancellation instant is written it is never unset. So the
/// third input here is the instants, named explicitly rather than folded into a derived "is terminal"
/// helper, because folding them is precisely what loses the non-monotonicity.
/// </para>
/// <para>
/// WHAT THIS DOES NOT ESTABLISH. Every rule here is about ONE step. The two defects this subsystem had
/// were sequence-shaped, and no single step in either was illegal on its own, so a one-step authority
/// cannot see them however exhaustively it is enumerated. That property is carried by the model at
/// <c>spec/tla/ErasureStatusTransitions.tla</c>, whose invariant is that a request which has once been
/// terminal is never re-offered.
/// </para>
/// </remarks>
internal static class ErasureTransitionAuthority
{
	/// <summary>Every status a request can hold, so a caller can enumerate the relation exhaustively.</summary>
	internal static readonly ErasureRequestStatus[] AllStatuses =
	[
		ErasureRequestStatus.Pending,
		ErasureRequestStatus.Scheduled,
		ErasureRequestStatus.InProgress,
		ErasureRequestStatus.Completed,
		ErasureRequestStatus.BlockedByLegalHold,
		ErasureRequestStatus.Cancelled,
		ErasureRequestStatus.Failed,
		ErasureRequestStatus.PartiallyCompleted,
		ErasureRequestStatus.AwaitingKeyDestruction,
		ErasureRequestStatus.CompletedExceptConcurrentWrites,
		ErasureRequestStatus.AwaitingRetentionConvergence,
	];

	/// <summary>
	/// The sources from which <see cref="ErasureRequestStatus.Scheduled" /> is refused regardless of the
	/// durable instants.
	/// </summary>
	/// <remarks>
	/// <c>InProgress</c> and <c>AwaitingKeyDestruction</c> are owned by a live executor, so re-offering
	/// hands one request to two. <c>Completed</c> and <c>Cancelled</c> are outcomes. Note what is NOT
	/// here: <c>CompletedExceptConcurrentWrites</c> is deliberately absent so a legal hold can still land
	/// on a request in that state, which is why the instants below are load-bearing rather than
	/// belt-and-braces — for that one source they are the only thing refusing the write.
	/// </remarks>
	internal static readonly ErasureRequestStatus[] ScheduledRefusedSources =
	[
		ErasureRequestStatus.InProgress,
		ErasureRequestStatus.AwaitingKeyDestruction,
		ErasureRequestStatus.Completed,
		ErasureRequestStatus.Cancelled,
	];

	/// <summary>
	/// The only sources from which <see cref="ErasureRequestStatus.AwaitingKeyDestruction" /> is permitted.
	/// </summary>
	/// <remarks>
	/// Stated as a permitted set rather than a refused one because that is how the providers write it, and
	/// because the safe direction differs: a new status added to the enum must NOT silently become a legal
	/// source for key destruction, whereas it should be re-offerable unless someone says otherwise.
	/// </remarks>
	internal static readonly ErasureRequestStatus[] AwaitingKeyDestructionPermittedSources =
	[
		ErasureRequestStatus.InProgress,
		ErasureRequestStatus.AwaitingKeyDestruction,
	];

	/// <summary>
	/// The sources from which <see cref="ErasureRequestStatus.AwaitingRetentionConvergence" /> is
	/// permitted.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>An ALLOWLIST, deliberately, and not a refusal list.</b> The switch in <c>IsLegal</c> ends in a
	/// permissive default, so a new status with no explicit arm is legal from EVERY source — including
	/// from <see cref="ErasureRequestStatus.Completed" /> and
	/// <see cref="ErasureRequestStatus.Cancelled" />. Writing a pre-outcome deferral over a request that
	/// has already issued its completion certificate would tell an auditor a finished erasure is being
	/// withheld.
	/// </para>
	/// <para>
	/// The executing instance reaches this only while it is working the request, so the reachable
	/// sources are the ones an execution passes through plus itself, for a repeated poll that is still
	/// behind.
	/// </para>
	/// </remarks>
	internal static readonly ErasureRequestStatus[] AwaitingRetentionConvergencePermittedSources =
	[
		ErasureRequestStatus.Pending,
		ErasureRequestStatus.Scheduled,
		ErasureRequestStatus.InProgress,
		ErasureRequestStatus.AwaitingRetentionConvergence,
	];

	/// <summary>
	/// The sources from which <see cref="ErasureRequestStatus.BlockedByLegalHold" /> is refused.
	/// </summary>
	internal static readonly ErasureRequestStatus[] LegalHoldRefusedSources =
	[
		ErasureRequestStatus.Completed,
		ErasureRequestStatus.Cancelled,
	];

	/// <summary>
	/// Whether <paramref name="target" /> can be written through <c>UpdateStatusAsync</c> at all, or
	/// whether that member REFUSES IT BY THROWING because the status has its own dedicated door.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is not a transition rule and it is not a refusal outcome — it is an argument contract, and it
	/// is in the authority because all three providers implement it identically and a fourth that did not
	/// would be a divergence of exactly the kind this authority exists to catch.
	/// </para>
	/// <para>
	/// <c>InProgress</c> records CUSTODY, and custody has exactly one door: the claim member, which is
	/// the only thing that mints the identity a fenced write later presents. A second door would advance a
	/// request into the claimed status for a caller holding no identity, after which every fenced write
	/// that caller made would be comparing against nothing. So the write is rejected as a bad argument
	/// rather than reported as a refused transition, because the caller's REQUEST is malformed rather
	/// than merely currently impossible.
	/// </para>
	/// <para>
	/// This column was missing from the first version of this authority, and the enumeration arm found it
	/// immediately by throwing. It is recorded here rather than worked around in the arm, because a fact
	/// the arm knows and the authority does not is the under-specification this whole file is against.
	/// </para>
	/// </remarks>
	internal static bool IsWritableThroughUpdateStatus(ErasureRequestStatus target) =>
		target != ErasureRequestStatus.InProgress;

	/// <summary>
	/// Whether writing <paramref name="target" /> skips the claim fence, and therefore may be written by a
	/// caller presenting no claim identity while another holds a live claim.
	/// </summary>
	/// <remarks>
	/// <c>BlockedByLegalHold</c> is the only exemption and the asymmetry behind it is recorded here rather
	/// than in a commit message, because an exemption whose reason is not written beside it is the thing a
	/// later tidy-up removes. Refusing a legal hold and destroying held records are not symmetric
	/// outcomes: withholding an erasure is recoverable by releasing the hold, and destroying records a
	/// controller was obliged to retain is not.
	/// </remarks>
	internal static bool IsFenceExempt(ErasureRequestStatus target) =>
		target == ErasureRequestStatus.BlockedByLegalHold;

	/// <summary>
	/// Whether writing <paramref name="target" /> is refused by the durable-instant guard alone.
	/// </summary>
	/// <remarks>
	/// Only <c>Scheduled</c> consults the instants, because only re-offering re-executes. An outcome
	/// written over an outcome is a relabelling, which is permitted and is how a supervisor corrects a
	/// record.
	/// </remarks>
	internal static bool RequiresNoDurableOutcome(ErasureRequestStatus target) =>
		target == ErasureRequestStatus.Scheduled;

	/// <summary>
	/// Whether a write of <paramref name="target" /> from <paramref name="source" /> is legal, given
	/// whether the row carries a completion or cancellation instant.
	/// </summary>
	/// <remarks>
	/// This is the whole relation in one place. A provider's rendered predicate carries four more
	/// conjuncts — the tenant term, the expected-status comparison, the claim fence and, on SQL Server, a
	/// length term beside the identity comparison that T-SQL needs and Postgres does not. Those are NOT
	/// part of this authority and must not be folded into it: unifying a term a provider does not need is
	/// how a shipped outbox guarantee was broken here once already.
	/// </remarks>
	internal static bool IsLegal(
		ErasureRequestStatus target,
		ErasureRequestStatus source,
		bool hasCompletedAt,
		bool hasCancelledAt)
	{
		if (RequiresNoDurableOutcome(target) && (hasCompletedAt || hasCancelledAt))
		{
			return false;
		}

		return target switch
		{
			ErasureRequestStatus.Scheduled => !Contains(ScheduledRefusedSources, source),
			ErasureRequestStatus.AwaitingKeyDestruction =>
				Contains(AwaitingKeyDestructionPermittedSources, source),
			ErasureRequestStatus.AwaitingRetentionConvergence =>
				Contains(AwaitingRetentionConvergencePermittedSources, source),
			ErasureRequestStatus.BlockedByLegalHold => !Contains(LegalHoldRefusedSources, source),
			_ => true,
		};
	}

	private static bool Contains(ErasureRequestStatus[] set, ErasureRequestStatus value)
	{
		foreach (var candidate in set)
		{
			if (candidate == value)
			{
				return true;
			}
		}

		return false;
	}
}
