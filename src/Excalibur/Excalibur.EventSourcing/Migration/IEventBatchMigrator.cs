// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Migrates one event stream into another.
/// </summary>
/// <remarks>
/// <para>
/// The target stream is the migration's only checkpoint. An implementation must keep the target a prefix of
/// the plan's output at all times, must never report more events than an append confirmed, and must be safe
/// to run again with the same plan after any interruption.
/// </para>
/// </remarks>
public interface IEventBatchMigrator
{
	/// <summary>
	/// Executes a migration plan: reads the source stream, applies the plan's filter and transform, verifies
	/// what the target already holds, and appends the remainder.
	/// </summary>
	/// <param name="plan">The migration plan to execute.</param>
	/// <param name="options">The batch size, event limit and dry-run setting for this execution.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The outcome of the plan and the counts the store confirmed.</returns>
	Task<MigrationPlanResult> MigrateAsync(
		MigrationPlan plan,
		MigrationOptions options,
		CancellationToken cancellationToken);
}
