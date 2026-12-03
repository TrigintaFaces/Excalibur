// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// Operator controls over a running workflow instance: suspend, resume, and read-only queries.
/// </summary>
/// <remarks>
/// Kept apart from <see cref="IWorkflowExecutor"/>, which starts and signals instances, so that interface
/// stays the small surface every caller needs.
/// </remarks>
public interface IWorkflowInstanceControl
{
	/// <summary>
	/// Suspends an instance: journals <see cref="WorkflowSuspended"/>, after which no episode runs its body.
	/// </summary>
	/// <remarks>
	/// An episode already running is not interrupted; its next journal write conflicts with the suspension
	/// and it releases the instance. Signals sent while it is suspended are admitted and wait in the inbox,
	/// and do not make the instance due. The pump claims a suspended instance at most once more, to park it.
	/// </remarks>
	/// <param name="instanceId">The workflow instance identifier.</param>
	/// <param name="reason">The reason, journaled with the suspension.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns><see langword="true"/> if this call suspended the instance; <see langword="false"/> if it does not
	/// exist, has ended, or is already suspended.</returns>
	ValueTask<bool> SuspendAsync(string instanceId, string reason, CancellationToken cancellationToken);

	/// <summary>
	/// Resumes a suspended instance: journals <see cref="WorkflowResumed"/> and makes the instance due.
	/// </summary>
	/// <param name="instanceId">The workflow instance identifier.</param>
	/// <param name="reason">The reason, journaled with the resumption.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns><see langword="true"/> if this call resumed the instance; <see langword="false"/> if it was not
	/// suspended.</returns>
	ValueTask<bool> ResumeAsync(string instanceId, string reason, CancellationToken cancellationToken);

	/// <summary>
	/// Answers a named query from the instance's replayed state, appending nothing.
	/// </summary>
	/// <remarks>
	/// The journal is replayed through the body in read-only mode: recorded outcomes are returned as in any
	/// replay, and the replay stops at the first operation that would journal anything or run an activity.
	/// The handler the body registered with <see cref="IWorkflowContext.SetQueryHandler{TResult}"/> by then
	/// answers. Nothing is journaled, no activity runs and no signal is consumed.
	/// </remarks>
	/// <typeparam name="TResult">The query result type the handler was registered with.</typeparam>
	/// <param name="instanceId">The workflow instance identifier.</param>
	/// <param name="queryName">The query name.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The handler's answer.</returns>
	/// <exception cref="KeyNotFoundException">The instance does not exist, or its replay registered no handler
	/// named <paramref name="queryName"/>.</exception>
	ValueTask<TResult> QueryAsync<TResult>(string instanceId, string queryName, CancellationToken cancellationToken);
}
