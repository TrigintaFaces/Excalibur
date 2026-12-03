// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// The determinism boundary for a durable workflow body: the only legal surface for non-deterministic
/// operations inside a workflow.
/// </summary>
/// <remarks>
/// Non-deterministic operations MUST flow through this context. The replay executor records each call to
/// the workflow journal and, on replay, returns the previously recorded result deterministically rather
/// than re-performing the operation. A workflow body that performs non-deterministic work directly instead
/// of through this context is non-deterministic and will diverge on replay.
/// <para>
/// A workflow body invokes this context <b>sequentially</b> on a single logical thread: await each context
/// call before starting the next. Concurrent or re-entrant calls (for example awaiting several
/// <see cref="CallActivityAsync{TResult}"/> in parallel) are rejected, because interleaved calls would make
/// journal replay non-deterministic.
/// </para>
/// </remarks>
public interface IWorkflowContext
{
	/// <summary>
	/// Schedules an activity for at-least-once execution and awaits its result. The scheduling and completion
	/// are journaled, so on replay the recorded result is returned without re-invoking the activity.
	/// </summary>
	/// <typeparam name="TResult">The activity result type.</typeparam>
	/// <param name="activityName">The registered activity name.</param>
	/// <param name="input">The activity input.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The activity result, replayed deterministically from the journal.</returns>
	ValueTask<TResult> CallActivityAsync<TResult>(string activityName, object input, CancellationToken cancellationToken);

	/// <summary>
	/// Creates a durable timer that completes after the specified delay, surviving process restarts and
	/// firing exactly once.
	/// </summary>
	/// <remarks>
	/// The timer's creation is journaled, so its due time is anchored to the recorded creation instant. When
	/// the timer is not yet due by the store's clock, the episode records the due time in the instance index
	/// and ends; the returned task never completes in that episode, and a <c>finally</c> block in the body
	/// does not run. A worker resumes the instance when it is due, the replay reaches this call again, and the
	/// firing is journaled as a conditional append, so the timer fires exactly once. Use this instead of
	/// <c>Task.Delay</c> or a wall-clock deadline inside a workflow body.
	/// </remarks>
	/// <param name="delay">The duration to wait before the timer fires. A non-positive delay fires immediately.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that completes when the durable timer fires.</returns>
	ValueTask CreateTimerAsync(TimeSpan delay, CancellationToken cancellationToken);

	/// <summary>
	/// Returns a deterministic UTC timestamp for use inside a workflow body, journaled so replay reproduces
	/// the original instant rather than reading wall-clock again.
	/// </summary>
	/// <remarks>
	/// Use this instead of <see cref="DateTimeOffset.UtcNow"/> or <see cref="DateTime.UtcNow"/> inside a
	/// workflow body: reading the ambient clock directly is non-deterministic and diverges on replay. The read
	/// is recorded to the journal on first execution and, on replay, the recorded instant is returned without
	/// re-reading the clock — so a value derived from "now" (a deadline, an audit stamp) survives a restart
	/// unchanged.
	/// </remarks>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The deterministic UTC instant, replayed from the journal on resume.</returns>
	ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Returns a deterministic new <see cref="Guid"/> for use inside a workflow body, journaled so replay
	/// reproduces the original identifier rather than generating a new one.
	/// </summary>
	/// <remarks>
	/// Use this instead of <see cref="Guid.NewGuid"/> inside a workflow body: generating an identifier directly
	/// is non-deterministic and diverges on replay. The generated value is recorded to the journal on first
	/// execution and, on replay, the recorded identifier is returned — so an id assigned to a business record
	/// stays stable across a restart. This is a workflow business identifier, not cryptographic key material.
	/// </remarks>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The deterministic identifier, replayed from the journal on resume.</returns>
	ValueTask<Guid> NewGuidAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Suspends the workflow until an external signal of the given name is delivered, then returns its
	/// payload. Signals are delivered via <see cref="IWorkflowExecutor.SignalAsync"/>.
	/// </summary>
	/// <remarks>
	/// The first delivered, not-yet-consumed signal with a matching <paramref name="signalName"/> is
	/// consumed in inbox-arrival order. Consumption is journaled at this call's deterministic step position,
	/// so on replay the recorded signal payload is returned without re-consuming from the inbox. Delivery is
	/// exactly-once into the journal (dedup on the producer-supplied signal id); a workflow that awaits the
	/// same signal name more than once consumes successive matching signals in arrival order. When no
	/// matching signal has been admitted, the wait is journaled and the episode ends; the returned task never
	/// completes in that episode, and delivery of the signal resumes the instance.
	/// </remarks>
	/// <typeparam name="TResult">The signal payload type.</typeparam>
	/// <param name="signalName">The signal name to await.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The signal payload, replayed deterministically from the journal on resume.</returns>
	ValueTask<TResult> WaitForSignalAsync<TResult>(string signalName, CancellationToken cancellationToken);

	/// <summary>
	/// Ends this instance and starts a successor with a fresh journal and the given input, so a long-running
	/// workflow does not grow its journal without bound.
	/// </summary>
	/// <remarks>
	/// The successor's identifier is derived from this instance's, so a replay always names the same
	/// successor. The returned task never completes; the episode journals the continuation, starts the
	/// successor and ends. This instance's status becomes <see cref="WorkflowStatus.ContinuedAsNew"/>, and
	/// <see cref="WorkflowContinuedAsNew.NewInstanceId"/> names the successor.
	/// </remarks>
	/// <param name="input">The successor's input, of the workflow's registered input type.</param>
	/// <param name="useLatestDefinition">
	/// <see langword="true"/> to start the successor on the latest registered definition version;
	/// <see langword="false"/> to keep this instance's version. The choice is journaled.
	/// </param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>A task that does not complete.</returns>
	ValueTask ContinueAsNewAsync(object input, bool useLatestDefinition, CancellationToken cancellationToken);

	/// <summary>
	/// Starts a child workflow instance at this step and returns its result when it ends.
	/// </summary>
	/// <remarks>
	/// The call is journaled (<see cref="ChildWorkflowScheduled"/>) before the child exists, the child's
	/// identifier is derived from this instance's and the step ordinal, and the episode ends; the child's end
	/// wakes this instance, which journals the outcome (<see cref="ChildWorkflowCompleted"/>). A child that
	/// failed or was terminated surfaces here as <c>WorkflowActivityException</c>. If this instance ends
	/// first, <paramref name="parentClosePolicy"/> decides whether the child is terminated.
	/// </remarks>
	/// <typeparam name="TResult">The child's registered result type.</typeparam>
	/// <param name="workflowName">The registered workflow name the child runs.</param>
	/// <param name="input">The child's input, of its registered input type.</param>
	/// <param name="parentClosePolicy">What happens to the child if this instance ends first.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The child's result, replayed from the journal on resume.</returns>
	ValueTask<TResult> CallChildWorkflowAsync<TResult>(
		string workflowName,
		object input,
		ParentClosePolicy parentClosePolicy,
		CancellationToken cancellationToken);

	/// <summary>
	/// Registers the handler that answers <see cref="IWorkflowInstanceControl.QueryAsync{TResult}"/> for
	/// <paramref name="queryName"/>. Registration is not journaled; the handler reads the body's state as the
	/// replay has reconstructed it.
	/// </summary>
	/// <typeparam name="TResult">The answer type.</typeparam>
	/// <param name="queryName">The query name.</param>
	/// <param name="handler">Computes the answer. It must not change state.</param>
	void SetQueryHandler<TResult>(string queryName, Func<TResult> handler);
}
