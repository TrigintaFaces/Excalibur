// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// The result of executing one <see cref="MigrationPlan"/>.
/// </summary>
/// <param name="Plan">The plan this result describes.</param>
/// <param name="Outcome">How the plan ended.</param>
/// <param name="EventsAppended">
/// The number of events this run appended to the target and the store confirmed. Zero in a dry run. When
/// <paramref name="Outcome"/> is <see cref="MigrationPlanOutcome.Unknown"/> this is a lower bound.
/// </param>
/// <param name="EventsAlreadyInTarget">
/// The number of events found in the target before this run wrote anything and verified to be the plan's own
/// output.
/// </param>
/// <param name="EventsSkipped">The number of source events the plan's filter excluded.</param>
/// <param name="LastSourceVersionRead">
/// The version of the last source event read, or <c>-1</c> when the source was empty or was not read. Events
/// appended to the source after this version are not part of this run.
/// </param>
/// <param name="TargetVersion">
/// The version of the last event confirmed in the target, or <c>-1</c> when the target is empty or was not read.
/// </param>
/// <param name="Error">Why the plan did not complete, or <see langword="null"/> when it did.</param>
public sealed record MigrationPlanResult(
	MigrationPlan Plan,
	MigrationPlanOutcome Outcome,
	long EventsAppended,
	long EventsAlreadyInTarget,
	long EventsSkipped,
	long LastSourceVersionRead,
	long TargetVersion,
	string? Error)
{
	/// <summary>
	/// Gets the number of events the plan produces that the target did not hold when the run ended, or
	/// <see langword="null"/> when the run stopped before that could be established.
	/// </summary>
	/// <value>
	/// Zero for a completed plan; what a real run would append for a dry run; what is left for a truncated
	/// one. When <see cref="Outcome"/> is <see cref="MigrationPlanOutcome.Unknown"/> it is an upper bound.
	/// </value>
	public long? EventsRemaining { get; init; }
}
