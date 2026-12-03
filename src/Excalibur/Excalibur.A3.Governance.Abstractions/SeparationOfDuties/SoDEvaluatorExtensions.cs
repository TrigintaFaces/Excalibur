// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.Governance.SeparationOfDuties;

/// <summary>
/// Convenience members over <see cref="ISoDEvaluator"/>.
/// </summary>
public static class SoDEvaluatorExtensions
{
	/// <summary>
	/// Evaluates whether adding one proposed grant would create any SoD conflicts: the set of one.
	/// </summary>
	/// <param name="evaluator">The evaluator.</param>
	/// <param name="userId">The user to evaluate.</param>
	/// <param name="proposedScope">The proposed grant scope (role name or activity name).</param>
	/// <param name="proposedGrantType">The proposed grant type.</param>
	/// <param name="proposedTenantId">The tenant the proposed grant belongs to, or <see langword="null"/>.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A list of SoD conflicts that would result from the proposed grant. Empty if no conflicts.</returns>
	/// <exception cref="InvalidOperationException">The proposal cannot be evaluated; see <see cref="ISoDEvaluator.EvaluateHypotheticalAsync"/>.</exception>
	public static Task<IReadOnlyList<SoDConflict>> EvaluateHypotheticalAsync(
		this ISoDEvaluator evaluator,
		string userId,
		string proposedScope,
		string proposedGrantType,
		string? proposedTenantId,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evaluator);
		ArgumentException.ThrowIfNullOrEmpty(proposedScope);
		ArgumentException.ThrowIfNullOrEmpty(proposedGrantType);

		return evaluator.EvaluateHypotheticalAsync(
			userId, [new SoDProposedGrant(proposedScope, proposedGrantType, proposedTenantId)], replacedGrantType: null, cancellationToken);
	}
}
