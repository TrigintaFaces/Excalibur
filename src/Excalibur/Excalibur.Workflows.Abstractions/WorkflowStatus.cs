// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// The lifecycle status of a durable workflow instance.
/// </summary>
public enum WorkflowStatus
{
	/// <summary>
	/// The workflow instance is executing, or is waiting for a timer, a signal or an activity retry.
	/// </summary>
	Running,

	/// <summary>
	/// The workflow instance has completed successfully.
	/// </summary>
	Completed,

	/// <summary>
	/// The workflow body failed with a business outcome: it threw, or an activity failed after its last
	/// attempt and the body did not handle it. Engine conditions never produce this status.
	/// </summary>
	Faulted,

	/// <summary>
	/// The workflow instance was terminated by <c>IWorkflowExecutor.TerminateAsync</c>.
	/// </summary>
	Terminated,

	/// <summary>
	/// The workflow instance continued as a new instance; its journal ends here.
	/// </summary>
	ContinuedAsNew,

	/// <summary>
	/// The journal cannot be replayed (an entry was erased, is of an unknown type, or the journal exceeds the
	/// replay limit). The instance does not run; it can be terminated.
	/// </summary>
	Unreplayable,

	/// <summary>
	/// The instance is suspended: no episode runs its body until it is resumed.
	/// </summary>
	Suspended,
}
