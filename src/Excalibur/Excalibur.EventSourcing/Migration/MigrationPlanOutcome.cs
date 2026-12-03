// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// The outcome of executing one <see cref="MigrationPlan"/>.
/// </summary>
public enum MigrationPlanOutcome
{
	/// <summary>
	/// The plan was not started, because an earlier plan in the same run did not complete and the run was
	/// not configured to continue.
	/// </summary>
	NotRun = 0,

	/// <summary>
	/// Every event the plan produces is in the target stream. In a dry run: the plan verified against the
	/// target and nothing was written.
	/// </summary>
	Completed = 1,

	/// <summary>
	/// The run stopped at the configured maximum event count with events still to append. Run the same plan
	/// again to continue from what the target already holds.
	/// </summary>
	Truncated = 2,

	/// <summary>
	/// The plan stopped without completing. The reported count is exact: this run wrote nothing beyond it.
	/// </summary>
	Failed = 3,

	/// <summary>
	/// An append neither confirmed nor refused its batch, so the plan stopped. The reported count is a lower
	/// bound: the last batch may or may not be in the target. Run the same plan again to find out and continue.
	/// </summary>
	Unknown = 4,
}
