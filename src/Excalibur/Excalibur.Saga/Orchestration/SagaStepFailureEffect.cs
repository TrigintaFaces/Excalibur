// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// What an exception thrown by a declared step says about the work that step performs outside the saga.
/// </summary>
/// <remarks>
/// <para>
/// A faulted step says its <b>code</b> failed. It does not say the step's <b>external effect</b> does not
/// exist, and the saga runner cannot find out: a request whose local socket was abandoned after the server
/// committed, and a step that threw after its first write, both arrive as an ordinary exception. Only the
/// author of the step knows which, so the answer is declared per step rather than assumed.
/// </para>
/// <para>
/// The default, <see cref="Unknown"/>, is the value that cannot lose an undo.
/// </para>
/// </remarks>
public enum SagaStepFailureEffect
{
	/// <summary>
	/// Nothing is known about the step's external work: it may have committed some or all of it before it
	/// threw. The runner owes the step's compensating action and never runs the step again.
	/// </summary>
	/// <remarks>
	/// The default, and the safe direction. A step whose exception may leave work behind must be undone,
	/// because an un-undone effect is unrecoverable and nothing downstream can detect it.
	/// </remarks>
	Unknown = 0,

	/// <summary>
	/// The step's author declares that an exception from this step leaves nothing behind, so the runner
	/// owes no undo for it and withdraws the record that the step started.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Whether the step is then retried depends on what else the saga owes.</b> With nothing owed, the
	/// failure propagates, the delivery is offered again and the step runs again. If an earlier step owes
	/// an undo, that failure still compensates the saga — so the declaration spares this step's own undo
	/// and does not make the saga resumable. The declaration's effect therefore depends on its position:
	/// it buys a retry for a step that fails before anything is owed, which in practice is the first step.
	/// </para>
	/// <para>
	/// Declare this only for a step whose work either happens entirely or not at all, and whose failure is
	/// observed before anything outside the saga is committed. A transient fault on such a first step is
	/// then retried instead of ending the saga, which is what a validation step or a single transactional
	/// write wants. Declaring it for a step that can fail after committing loses that step's undo.
	/// </para>
	/// </remarks>
	None = 1,
}
