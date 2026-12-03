// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.Governance.SeparationOfDuties;

/// <summary>
/// One grant proposed for a user, evaluated by <see cref="ISoDEvaluator.EvaluateHypotheticalAsync"/>.
/// </summary>
/// <param name="Scope">The proposed grant scope (role name or activity name).</param>
/// <param name="GrantType">
/// The proposed grant type (for example Activity, ActivityGroup, Role), which decides the policy scope the proposal
/// is checked against.
/// </param>
/// <param name="TenantId">The tenant the proposed grant belongs to, or <see langword="null"/> when there is none.</param>
public sealed record SoDProposedGrant(string Scope, string GrantType, string? TenantId);
