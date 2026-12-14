// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// Collects the steps a saga declares, in the order they run.
/// </summary>
/// <remarks>
/// The source generator fills this from <c>[SagaStep]</c> and <c>[SagaCompensation]</c> methods by
/// overriding <c>DeclareSteps</c> on the saga. A saga may override that method by hand instead; the two
/// produce the same declarations and run on the same engine.
/// </remarks>
public sealed class SagaStepDeclarations
{
	private readonly List<Step> _steps = [];

	internal SagaStepDeclarations()
	{
	}

	internal IReadOnlyList<Step> Steps => _steps;

	/// <summary>
	/// Declares the next step.
	/// </summary>
	/// <param name="stepName">The step name, unique within the saga.</param>
	/// <param name="execute">The step's work.</param>
	/// <param name="compensate">
	/// The action that undoes the step's work, or <see langword="null"/> when the step commits nothing a
	/// later failure must undo.
	/// </param>
	/// <param name="timeout">
	/// How long the step may run before it is cancelled and treated as failed, or
	/// <see cref="TimeSpan.Zero"/> for no per-step limit.
	/// </param>
	/// <param name="failureEffect">
	/// What an exception from this step says about work it performs outside the saga. Pass
	/// <see cref="SagaStepFailureEffect.Unknown"/> unless the step's failure is observed before anything
	/// outside the saga is committed.
	/// </param>
	/// <exception cref="ArgumentException">A step with this name was already declared.</exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="timeout"/> is negative, or <paramref name="failureEffect"/> is not a declared value.
	/// </exception>
	public void Add(
		string stepName,
		Func<CancellationToken, Task> execute,
		Func<CancellationToken, Task>? compensate,
		TimeSpan timeout,
		SagaStepFailureEffect failureEffect)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
		ArgumentNullException.ThrowIfNull(execute);
		ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);

		if (failureEffect is not (SagaStepFailureEffect.Unknown or SagaStepFailureEffect.None))
		{
			throw new ArgumentOutOfRangeException(nameof(failureEffect), failureEffect,
				"The step's failure effect must be a declared SagaStepFailureEffect value.");
		}

		foreach (var step in _steps)
		{
			if (string.Equals(step.Name, stepName, StringComparison.Ordinal))
			{
				throw new ArgumentException($"The step '{stepName}' is declared more than once.", nameof(stepName));
			}
		}

		_steps.Add(new Step(stepName, execute, compensate, timeout, failureEffect));
	}

	internal readonly record struct Step(
		string Name,
		Func<CancellationToken, Task> Execute,
		Func<CancellationToken, Task>? Compensate,
		TimeSpan Timeout,
		SagaStepFailureEffect FailureEffect);
}
