// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Configuration options for the migration runner.
/// </summary>
public sealed class MigrationRunnerOptions
{
	/// <summary>
	/// Gets the plans the runner executes, in order. A run with no plan is refused.
	/// </summary>
	/// <value>The migration plans. Empty by default.</value>
	public IList<MigrationPlan> Plans { get; } = [];

	/// <summary>
	/// Gets or sets a value indicating whether to read, filter, transform and verify without writing.
	/// </summary>
	/// <value><see langword="true"/> to perform a dry run; otherwise, <see langword="false"/>. Default is <see langword="false"/>.</value>
	public bool DryRun { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to start the remaining plans after a plan did not complete.
	/// It never applies within a plan: a plan always stops at its first append that is not confirmed.
	/// </summary>
	/// <value><see langword="true"/> to continue with the remaining plans; otherwise, <see langword="false"/>. Default is <see langword="false"/>.</value>
	public bool ContinueOnError { get; set; }

	/// <summary>
	/// Gets or sets the number of plans to execute in parallel.
	/// </summary>
	/// <value>The parallelism degree. Default is 1 (sequential).</value>
	[Range(1, 32)]
	public int ParallelStreams { get; set; } = 1;

	/// <summary>
	/// Gets or sets the number of events appended per batch. Each batch is one atomic append, so this must
	/// not exceed the event store provider's atomic append limit.
	/// </summary>
	/// <value>The batch size. Default is 500.</value>
	[Range(1, 100000)]
	public int BatchSize { get; set; } = 500;

	/// <summary>
	/// Gets or sets the maximum number of events each plan appends in one run. Zero means no limit. A plan
	/// this limit cut short reports <see cref="MigrationPlanOutcome.Truncated"/>.
	/// </summary>
	/// <value>The maximum event count per plan. Default is 0 (no limit).</value>
	[Range(0, int.MaxValue)]
	public int MaxEvents { get; set; }
}
