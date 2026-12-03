// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// The settings for one execution of a <see cref="MigrationPlan"/> by an <see cref="IEventBatchMigrator"/>.
/// </summary>
public sealed class MigrationOptions
{
	/// <summary>
	/// Gets or sets the number of events appended per batch. Each batch is one atomic append, so this must
	/// not exceed the event store provider's atomic append limit.
	/// </summary>
	/// <value>The batch size. Default is 500.</value>
	[Range(1, 100000)]
	public int BatchSize { get; set; } = 500;

	/// <summary>
	/// Gets or sets a value indicating whether to read, filter, transform and verify without writing.
	/// </summary>
	/// <value><see langword="true"/> to perform a dry run; otherwise, <see langword="false"/>. Default is <see langword="false"/>.</value>
	public bool DryRun { get; set; }

	/// <summary>
	/// Gets or sets the maximum number of events to append in one execution. Zero means no limit. An
	/// execution this limit cut short reports <see cref="MigrationPlanOutcome.Truncated"/>.
	/// </summary>
	/// <value>The maximum event count. Default is 0 (no limit).</value>
	[Range(0, int.MaxValue)]
	public int MaxEvents { get; set; }
}
