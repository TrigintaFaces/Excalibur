// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Runs a set of event-stream migration plans.
/// </summary>
/// <remarks>
/// <para>
/// Register via <c>services.AddEventSourcingMigration(...)</c> and supply the plans on
/// <see cref="MigrationRunnerOptions.Plans"/>. To check a set of plans without writing, run them with
/// <see cref="MigrationRunnerOptions.DryRun"/> set.
/// </para>
/// </remarks>
public interface IMigrationRunner
{
	/// <summary>
	/// Executes the plans on <see cref="MigrationRunnerOptions.Plans"/>.
	/// </summary>
	/// <param name="options">The plans and the settings to run them with.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>One result per plan, in the order the plans were supplied, and their sums.</returns>
	/// <exception cref="InvalidOperationException">
	/// No plan was supplied, two plans write the same target stream, or a plan's target stream is the source
	/// stream of a plan. Thrown before anything is read or written.
	/// </exception>
	Task<EventMigrationResult> RunAsync(MigrationRunnerOptions options, CancellationToken cancellationToken);
}
