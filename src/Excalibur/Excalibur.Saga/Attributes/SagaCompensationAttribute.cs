// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Attributes;

/// <summary>
/// Marks a method as the compensating action that undoes a step declared with <see cref="SagaStepAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// The attribute is read by the source generator only; nothing looks it up at run time. For a
/// <see langword="partial"/> saga class deriving from <c>SagaBase&lt;TSagaState&gt;</c> the generator emits
/// the registration that binds the step to this method as a delegate, so the declaration works trimmed
/// and under Native AOT.
/// </para>
/// <para>
/// The method must be an instance method returning <see cref="Task"/> and taking a single
/// <see cref="CancellationToken"/>. It runs when a later declared step fails, after every step that
/// completed after the one it undoes has been compensated. It runs <b>at least once</b> and must be
/// idempotent: an action that succeeded is run again when the process stops before the saga state
/// recording its success is stored.
/// </para>
/// <para>
/// <b>It must also tolerate a step whose work never happened.</b> A step is recorded as starting before
/// it runs. When a run stops with the step in flight, the next run cannot tell whether the step did its
/// work, so it calls this method either way. Undoing something that was never done must succeed.
/// </para>
/// <para>
/// A step's compensation is declared one way: by this attribute or by calling
/// <c>RegisterCompensation</c>, never both for the same step.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [SagaStep(Order = 1)]
/// private Task ReserveInventoryAsync(CancellationToken cancellationToken) { /* ... */ }
///
/// [SagaCompensation("ReserveInventory")]
/// private Task ReleaseInventoryAsync(CancellationToken cancellationToken) { /* ... */ }
/// </code>
/// </example>
/// <param name="forStep">The name of the step this method undoes.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class SagaCompensationAttribute(string forStep) : Attribute
{
	/// <summary>
	/// Gets the name of the step this method undoes.
	/// </summary>
	/// <value>
	/// The step name: the <see cref="SagaStepAttribute.StepName"/> of the step, or its method name with any
	/// "Async" suffix removed when no name was given.
	/// </value>
	public string ForStep { get; } = forStep;
}
