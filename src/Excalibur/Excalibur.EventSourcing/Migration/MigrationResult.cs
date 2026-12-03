// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// The result of a migration run: one <see cref="MigrationPlanResult"/> per plan, in the order the plans
/// were supplied, and their sums.
/// </summary>
/// <param name="Plans">The per-plan results, in the order the plans were supplied.</param>
/// <param name="IsDryRun">Whether the run was a dry run, which writes nothing.</param>
public sealed record EventMigrationResult(
	IReadOnlyList<MigrationPlanResult> Plans,
	bool IsDryRun)
{
	/// <summary>
	/// Gets the number of events appended and confirmed across all plans.
	/// </summary>
	/// <value>The sum of <see cref="MigrationPlanResult.EventsAppended"/>. A lower bound when any plan ended
	/// <see cref="MigrationPlanOutcome.Unknown"/>.</value>
	public long EventsAppended => Plans.Sum(static p => p.EventsAppended);

	/// <summary>
	/// Gets the number of events that were already in their target streams across all plans.
	/// </summary>
	/// <value>The sum of <see cref="MigrationPlanResult.EventsAlreadyInTarget"/>.</value>
	public long EventsAlreadyInTarget => Plans.Sum(static p => p.EventsAlreadyInTarget);

	/// <summary>
	/// Gets the number of source events excluded by plan filters across all plans.
	/// </summary>
	/// <value>The sum of <see cref="MigrationPlanResult.EventsSkipped"/>.</value>
	public long EventsSkipped => Plans.Sum(static p => p.EventsSkipped);

	/// <summary>Gets the events still to be appended across the plans whose remainder was established.</summary>
	/// <value>The sum of <see cref="MigrationPlanResult.EventsRemaining"/> over the plans that report one.</value>
	public long EventsRemaining => Plans.Sum(static p => p.EventsRemaining ?? 0);
}
