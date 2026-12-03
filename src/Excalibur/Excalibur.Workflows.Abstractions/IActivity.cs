// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// An at-least-once unit of side-effecting work invoked from a workflow through
/// <see cref="IWorkflowContext.CallActivityAsync{TResult}"/>.
/// </summary>
/// <remarks>
/// Activities carry the side effects a workflow body must not perform directly. An activity runs at least
/// once: a crash, a lost lease or a retry between its execution and the journaling of its completion runs
/// it again. Make its effect idempotent with <see cref="WorkflowActivityContext.IdempotencyKey"/>, which is the
/// same for every attempt of the step and is qualified by the tenant.
/// </remarks>
/// <typeparam name="TInput">The activity input type.</typeparam>
/// <typeparam name="TOutput">The activity output type.</typeparam>
public interface IActivity<TInput, TOutput>
{
	/// <summary>
	/// Executes the activity for the given input. Must be idempotent to tolerate at-least-once replay.
	/// </summary>
	/// <param name="input">The activity input.</param>
	/// <param name="context">The step's identity and idempotency key.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The activity result.</returns>
	ValueTask<TOutput> ExecuteAsync(TInput input, WorkflowActivityContext context, CancellationToken cancellationToken);
}
