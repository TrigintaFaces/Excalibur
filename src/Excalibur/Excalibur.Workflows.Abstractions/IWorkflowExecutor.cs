// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// The replay-engine seam that drives durable workflow instances: starting them, delivering external
/// signals, and reporting status.
/// </summary>
/// <remarks>
/// The engine records every non-deterministic decision to the workflow journal and reconstructs instance
/// state by replaying it. An instance runs in episodes: each replays the journal, runs the body until it
/// completes or must wait for a timer, a signal or a retry, journals what it waits for, and ends. A worker
/// resumes the instance when the instance index says it is due (<see cref="IWorkflowResumer"/>).
/// </remarks>
public interface IWorkflowExecutor
{
	/// <summary>
	/// Starts a new durable workflow instance and runs its first episode.
	/// </summary>
	/// <remarks>
	/// The instance is created in the instance index and claimed by this call before anything is journaled,
	/// so no worker runs it concurrently with its starter. The returned task completes when the first
	/// episode ends: the workflow completed or failed, or it is waiting for a timer, a signal or a retry and
	/// will be resumed when due. When the instance already exists this call does nothing; the existing
	/// instance is resumed when it is due. An engine condition during the first episode (a journal conflict,
	/// a store fault) is rethrown after the instance is released for retry; the instance is not failed.
	/// </remarks>
	/// <param name="workflowName">The registered workflow name to start.</param>
	/// <param name="instanceId">The caller-assigned workflow instance identifier.</param>
	/// <param name="input">The workflow input, of the input type the workflow was registered with.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that completes when the first episode has ended.</returns>
	ValueTask StartAsync(string workflowName, string instanceId, object input, CancellationToken cancellationToken);

	/// <summary>
	/// Delivers an external signal to a running workflow instance, idempotently.
	/// </summary>
	/// <remarks>
	/// Delivery is exactly-once into the workflow journal: the signal is admitted to a dedup-keyed signal
	/// inbox on <paramref name="signalId"/>, so re-delivering the same <paramref name="signalId"/> is a
	/// no-op. The producer supplies a stable <paramref name="signalId"/> (a server-generated one would
	/// defeat deduplication). After admitting the signal this call wakes the instance in the instance index,
	/// so a worker on any node resumes it, and the instance drains the inbox into its journal at a
	/// deterministic step. A producer that does not see this call complete must retry it with the same
	/// signal id. A signal to an instance that has completed, failed, been terminated or continued as new is
	/// refused.
	/// </remarks>
	/// <exception cref="WorkflowNotRunningException">The instance's journal is terminal.</exception>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="signalName">The signal name a workflow body awaits via <c>WaitForSignalAsync</c>.</param>
	/// <param name="signalId">A stable, producer-supplied identifier used to deduplicate redelivery.</param>
	/// <param name="payload">The signal payload.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that completes when the signal has been durably admitted.</returns>
	ValueTask SignalAsync(
		string instanceId,
		string signalName,
		string signalId,
		object payload,
		CancellationToken cancellationToken);

	/// <summary>
	/// Gets the current status of a workflow instance, or <see langword="null"/> when no instance exists.
	/// </summary>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>
	/// The current <see cref="WorkflowStatus"/> of the instance, or <see langword="null"/> when no instance with
	/// the given identifier exists. A caller must distinguish the two: an unknown instance is not a running one.
	/// </returns>
	/// <remarks>
	/// The absent case is reported as <see langword="null"/> rather than a status value so that a never-started,
	/// expired, or mistyped identifier can never be mistaken for a live instance. This mirrors
	/// <see cref="GetStateAsync"/>, which returns <see langword="null"/> for the same condition.
	/// </remarks>
	ValueTask<WorkflowStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken);

	/// <summary>
	/// Gets a read-only projection of a workflow instance's current state, or <see langword="null"/> when no
	/// instance with the given identifier exists.
	/// </summary>
	/// <remarks>
	/// The projection is reconstructed from the journal without mutating the instance. An unknown instance
	/// identifier returns <see langword="null"/> rather than throwing, so callers use the nullable result to
	/// distinguish a missing instance from an existing one.
	/// </remarks>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The projected <see cref="WorkflowState"/>, or <see langword="null"/> when the instance does not exist.</returns>
	ValueTask<WorkflowState?> GetStateAsync(string instanceId, CancellationToken cancellationToken);

	/// <summary>
	/// Terminates a workflow instance: journals <see cref="WorkflowTerminated"/> against a history read as
	/// non-terminal, retrying on a conflict, then wakes the instance so its index entry is released as
	/// terminal. An instance whose journal cannot be replayed can still be terminated.
	/// </summary>
	/// <param name="instanceId">The target workflow instance identifier.</param>
	/// <param name="reason">The reason recorded with the termination.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>
	/// <see langword="true"/> when this call terminated the instance; <see langword="false"/> when no such
	/// instance exists or its journal was already terminal.
	/// </returns>
	ValueTask<bool> TerminateAsync(string instanceId, string reason, CancellationToken cancellationToken);
}
