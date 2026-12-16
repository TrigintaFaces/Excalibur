// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// What a run of a saga's declared steps ended in.
/// </summary>
public enum SagaStepsOutcome
{
	/// <summary>
	/// Every declared step has completed. No compensating action ran.
	/// </summary>
	Completed = 0,

	/// <summary>
	/// A declared step failed, and every compensating action owed for the steps that had completed has
	/// succeeded. The saga state records it in <c>CompensationStarted</c>.
	/// </summary>
	Compensated = 1,

	/// <summary>
	/// A step that may already have done its work cannot be resumed, and nothing was owed that could be
	/// undone. No compensating action ran, no forward step ran, and none ever will: the saga has stopped at
	/// that step. The saga state names it in <c>UnresumableStep</c>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Reached when a run stopped with a step in flight — its process ended, or its save was refused — and
	/// that step declares no compensating action while no earlier step owes one. The step may have
	/// committed its work, so running it again is unsafe; there is no undo to run instead; so the only
	/// correct action is none, and this value reports that none was taken.
	/// </para>
	/// <para>
	/// <b>It is not a success and must not be treated as one.</b> A saga in this state needs an operator:
	/// the step's effect has to be established by hand, after which the saga can be completed or
	/// discarded. Do not mark the saga completed — doing so throws, because an outstanding obligation
	/// would be silently discarded.
	/// </para>
	/// </remarks>
	Unresumable = 2,
}
