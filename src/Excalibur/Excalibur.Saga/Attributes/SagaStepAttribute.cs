// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Orchestration;

namespace Excalibur.Saga.Attributes;

/// <summary>
/// Marks a method as a saga step for source generator discovery.
/// </summary>
/// <remarks>
/// <para>
/// Apply this attribute to methods of a <see langword="partial"/> saga class deriving from
/// <c>SagaBase&lt;TSagaState&gt;</c> to declare them as forward steps. The attribute is read by the
/// source generator only: it emits the code that binds each method as a delegate, and the saga runs the
/// steps by calling <c>RunStepsAsync</c> from its handler. A step method is an instance method returning
/// <see cref="Task"/> and taking a single <see cref="CancellationToken"/>.
/// </para>
/// <para>
/// Steps run in ascending <see cref="Order"/>; steps with the same order run in the order they are
/// written. A step recorded as completed in the saga state is not run again. The saga state is saved
/// before each step runs, recording that the step is starting: one store round trip per step. A step left
/// in that state by a run that stopped is compensated by the next run, not run a second time.
/// </para>
/// <para>
/// <b>The framework compensates.</b> Declare the action that undoes a step with
/// <see cref="SagaCompensationAttribute"/>, or register it by calling <c>RegisterCompensation</c> in the
/// saga's constructor, one or the other for a given step. When a later step fails, the actions for the
/// completed steps run in reverse order. Do not hand-roll a rollback inside step logic.
/// </para>
/// <para>
/// On a type that is not such a saga the attribute only contributes to the generated saga metadata; no
/// code runs the method.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [SagaStep(StepName = "ReserveInventory", Order = 1, TimeoutSeconds = 30)]
/// private Task ReserveInventoryAsync(CancellationToken cancellationToken)
/// {
///     // step implementation; reads what it needs from State
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class SagaStepAttribute : Attribute
{
	/// <summary>
	/// Gets or sets the display name for this step.
	/// </summary>
	/// <value>
	/// The step name. If not specified, defaults to the method name
	/// with any "Async" suffix removed.
	/// </value>
	public string? StepName { get; set; }

	/// <summary>
	/// Gets or sets the execution order for this step (1-based).
	/// </summary>
	/// <value>The step order. Steps execute in ascending order.</value>
	public int Order { get; set; }

	/// <summary>
	/// Gets or sets the per-step timeout in seconds.
	/// </summary>
	/// <value>
	/// The timeout in seconds. When it passes, the step's cancellation token is cancelled and the step is
	/// treated as failed. A value of 0, the default, sets no per-step limit.
	/// </value>
	public int TimeoutSeconds { get; set; }

	/// <summary>
	/// Gets or sets what an exception thrown by this step says about work it performs outside the saga.
	/// </summary>
	/// <value>
	/// <see cref="SagaStepFailureEffect.Unknown"/>, the default, when a failure may leave work behind, so
	/// the step's compensating action is owed and the step is never run again;
	/// <see cref="SagaStepFailureEffect.None"/> when a failure is observed before anything outside the
	/// saga is committed, so the step is retried on the next delivery instead.
	/// </value>
	/// <remarks>
	/// Declaring <see cref="SagaStepFailureEffect.None"/> for a step that can fail after committing loses
	/// that step's undo, which nothing downstream can detect. Leave it at the default unless the step's
	/// work either happens entirely or not at all.
	/// </remarks>
	public SagaStepFailureEffect FailureEffect { get; set; }
}
