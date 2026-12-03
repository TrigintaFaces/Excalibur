// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// Thrown when a signal is sent to a workflow instance whose journal is terminal: it completed, failed,
/// was terminated or continued as new. The signal is not admitted.
/// </summary>
public sealed class WorkflowNotRunningException : Exception
{
	/// <summary>
	/// Initializes a new instance of the <see cref="WorkflowNotRunningException"/> class.
	/// </summary>
	/// <param name="instanceId">The workflow instance identifier.</param>
	/// <param name="status">The instance's terminal status.</param>
	public WorkflowNotRunningException(string instanceId, WorkflowStatus status)
		: base($"Workflow instance '{instanceId}' is {status} and accepts no signals.")
	{
		InstanceId = instanceId;
		Status = status;
	}

	/// <summary>Gets the workflow instance identifier.</summary>
	public string InstanceId { get; }

	/// <summary>Gets the instance's terminal status.</summary>
	public WorkflowStatus Status { get; }
}
