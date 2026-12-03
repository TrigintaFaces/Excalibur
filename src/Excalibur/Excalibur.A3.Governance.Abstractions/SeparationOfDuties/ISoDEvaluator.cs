// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.Governance.SeparationOfDuties;

/// <summary>
/// Evaluates a user's grants against Separation of Duties policies to detect conflicts.
/// </summary>
/// <remarks>
/// <para>
/// Supports two modes: current evaluation (check existing grants) and hypothetical
/// evaluation (check whether adding a proposed grant would create a conflict).
/// </para>
/// </remarks>
public interface ISoDEvaluator
{
	/// <summary>
	/// Evaluates a user's current grants against all SoD policies.
	/// </summary>
	/// <param name="userId">The user to evaluate.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A list of detected SoD conflicts. Empty if no conflicts found.</returns>
	Task<IReadOnlyList<SoDConflict>> EvaluateCurrentAsync(string userId, CancellationToken cancellationToken);

	/// <summary>
	/// Evaluates whether adding a set of proposed grants to a user, together, would create any SoD conflicts:
	/// conflicts between a proposal and an existing grant, and between two proposals of the same set.
	/// </summary>
	/// <param name="userId">The user to evaluate.</param>
	/// <param name="proposedGrants">
	/// The grants proposed for the user, evaluated together. A single grant is a set of one (see
	/// <see cref="SoDEvaluatorExtensions"/>).
	/// </param>
	/// <param name="replacedGrantType">
	/// The grant type the proposals REPLACE, or <see langword="null"/> when they are added. When it is set, the
	/// user's existing grants of that type are left out of the evaluation, because the write that follows removes
	/// them (an activity-group synchronisation replaces the user's activity-group grants).
	/// </param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A list of SoD conflicts that would result from the proposed grants. Empty if no conflicts.</returns>
	/// <remarks>
	/// <para>
	/// Each proposal carries the tenant it belongs to, or <see langword="null"/> when the caller genuinely has
	/// none.
	/// </para>
	/// <para>
	/// <b>Supply the tenant whenever you have it.</b> A role name identifies one role WITHIN a tenant, so without
	/// it an implementation cannot know which tenant's role definition to expand, and a Role grant's
	/// Activity-scoped conflicts are evaluated against an over-approximation instead of the real thing.
	/// </para>
	/// <para>
	/// <b>The documented fallback when it is null:</b> the proposal is expanded in every tenant the user
	/// already holds a grant in, and the results are unioned. That over-approximates ON PURPOSE.
	/// Separation of duties is a DETECTIVE control, so a conflict reported that a narrower reading would
	/// not raise costs a review, while a conflict missed is the failure the control exists to prevent.
	/// </para>
	/// <para>
	/// <b>When it is null AND the user holds no grants</b>, there is nothing to expand a proposed Role in,
	/// and the implementation DECLINES rather than answering -- see the exception below. An empty conflict
	/// list means "no conflicts" by this contract, so returning one would affirm safety on a control that
	/// never ran, and the first grant to a brand-new subject is the worst available moment to do that.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// Thrown when a proposal cannot be evaluated at all: a Role is proposed, no tenant was supplied, and
	/// the user holds no grants to derive one from, so there is no tenant in which to resolve the role's
	/// activities. Supply the proposal's tenant to resolve it. Declining is deliberate: the alternative is an
	/// empty list, which this contract defines as "no conflicts".
	/// </exception>
	Task<IReadOnlyList<SoDConflict>> EvaluateHypotheticalAsync(
		string userId,
		IReadOnlyList<SoDProposedGrant> proposedGrants,
		string? replacedGrantType,
		CancellationToken cancellationToken);

	/// <summary>
	/// Gets a sub-interface or service from this evaluator.
	/// </summary>
	/// <param name="serviceType">The type of service to retrieve.</param>
	/// <returns>The service instance, or <see langword="null"/> if not supported.</returns>
	object? GetService(Type serviceType);
}
