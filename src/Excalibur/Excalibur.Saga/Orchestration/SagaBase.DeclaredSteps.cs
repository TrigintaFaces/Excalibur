// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Diagnostics;
using Excalibur.Saga.Telemetry;

using Microsoft.Extensions.Logging;

namespace Excalibur.Saga.Orchestration;

/// <content>
/// Declared steps: what a saga declares by attribute or by overriding <see cref="DeclareSteps"/>, and the
/// runner that executes them on the same compensation path as <see cref="RegisterCompensation"/>.
/// </content>
public abstract partial class SagaBase<TSagaState>
{
	// Read once per instance, on first use rather than in the constructor: a virtual call from a base
	// constructor would run the override before the derived constructor has assigned its fields.
	private SagaStepDeclarations? _declaredSteps;

	// The step names whose compensation came from a declaration. RegisterCompensation refuses these.
	private HashSet<string>? _declaredCompensations;

	/// <summary>
	/// Declares this saga's steps, in the order they run.
	/// </summary>
	/// <param name="steps">The collection to add each step to.</param>
	/// <remarks>
	/// The source generator overrides this for a <see langword="partial"/> saga whose methods carry
	/// <c>[SagaStep]</c> and <c>[SagaCompensation]</c>, binding each method as a delegate, so nothing is
	/// looked up by name at run time. Override it by hand to declare steps without the attributes. The
	/// default declares nothing.
	/// </remarks>
	protected virtual void DeclareSteps(SagaStepDeclarations steps)
	{
	}

	/// <summary>
	/// Runs the declared steps that have not completed, in order, and compensates the completed steps in
	/// reverse when one fails.
	/// </summary>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>
	/// <see cref="SagaStepsOutcome.Completed"/> when every declared step has completed;
	/// <see cref="SagaStepsOutcome.Compensated"/> when a step failed and every owed compensating action
	/// has succeeded; <see cref="SagaStepsOutcome.Unresumable"/> when a step that may already have run
	/// cannot be resumed and owes nothing that could be undone, so the saga has stopped at that step.
	/// </returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the saga declares no steps, or when a step's compensation is both declared and
	/// registered with <see cref="RegisterCompensation"/>.
	/// </exception>
	/// <exception cref="NotSupportedException">
	/// Thrown when the saga runs under the atomic saga profile.
	/// </exception>
	/// <exception cref="AggregateException">
	/// Thrown when a step failed and one or more compensating actions failed too. The actions that did not
	/// succeed stay recorded as owed.
	/// </exception>
	/// <remarks>
	/// <para>
	/// A step that returns is recorded in the state's <c>DeclaredStepsCompleted</c>, and in
	/// <c>PendingCompensations</c> when it declares a compensating action. A step recorded as completed
	/// is not run again by a later call.
	/// </para>
	/// <para>
	/// When a step throws and at least one compensating action is owed, the owed actions run through
	/// <see cref="CompensateAsync"/>, most recent step first, and the failure is logged. From then on the
	/// state's <c>CompensationStarted</c> is set and <b>no call runs a forward step again</b>: a later
	/// call only continues the actions still owed. Everything the state owes is compensated, including an
	/// obligation recorded with <see cref="RecordPendingCompensation"/> on an earlier event.
	/// </para>
	/// <para>
	/// <b>A step that throws is treated as possibly completed.</b> Its exception says the step's code
	/// failed; it does not say the step committed nothing outside the saga, and nothing here can find out.
	/// So the step's own compensating action is owed with the rest. A step whose failure is observed before
	/// anything outside the saga is committed may declare
	/// <see cref="SagaStepFailureEffect.None"/> instead, and is then retried on the next delivery rather
	/// than undone. When a step throws and nothing at all is owed, its exception propagates unchanged and
	/// the failed step is not recorded as completed; steps that completed before it in the same call stay
	/// recorded in memory.
	/// </para>
	/// <para>
	/// A step declared with a time limit is cancelled when the limit passes and is then treated as
	/// failed. The limit is cooperative: a step that ignores its cancellation token is not interrupted.
	/// Cancellation of <paramref name="cancellationToken"/> itself is never treated as a step failure.
	/// </para>
	/// <para>
	/// <b>Each step is recorded before it runs.</b> The state is saved with the step named in
	/// <c>DeclaredStepStarted</c> before the step executes, saved again before the first compensating
	/// action, and saved when the handler ends: one save per step more than a handler that runs no steps.
	/// A run that stops with a step in flight leaves that record behind, and the next run does not execute
	/// the step again. It treats the step as possibly completed and compensates it with the steps before
	/// it. A compensating action therefore runs <b>at least once</b>, must be idempotent, and <b>must
	/// tolerate a step whose work never happened</b>. When that step declares no compensating action and
	/// nothing else is owed, there is nothing to undo and nothing safe to re-run: the saga stops at that
	/// step and returns <see cref="SagaStepsOutcome.Unresumable"/>.
	/// </para>
	/// <para>
	/// These saves are made when the saga runs through the saga coordinator on the state-only profile.
	/// Under the atomic profile this method throws <see cref="NotSupportedException"/>: that profile
	/// commits once per delivery and cannot record a step before it runs.
	/// </para>
	/// </remarks>
	protected async Task<SagaStepsOutcome> RunStepsAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var steps = EnsureStepsDeclared().Steps;
		if (steps.Count == 0)
		{
			throw new InvalidOperationException(
				$"Saga type '{GetType().Name}' declares no steps. Mark the step methods with [SagaStep] on a "
				+ "partial saga class, or override DeclareSteps.");
		}

		// The atomic profile commits a saga's state once per delivery, together with the messages that
		// delivery prepared, and offers no save while a handler runs. Declared steps need one before every
		// step, so there they are refused rather than run without the record that makes them safe.
		if (StateCheckpoint is null && AtomicEmissionPreparer is not null)
		{
			throw new NotSupportedException(
				$"Saga type '{GetType().Name}' runs declared steps under the atomic saga profile, which cannot "
				+ "store that a step is starting before it runs. Use the state-only profile for a saga that "
				+ "declares steps, or register and run its compensations with RegisterCompensation and "
				+ "CompensateAsync.");
		}

		// An earlier run found a step it could neither resume nor undo and stopped there. That is durable:
		// this run reports the same thing rather than reporting a compensation that never happened, and it
		// runs no forward step either way. An operator establishing the step's effect releases the saga to
		// be COMPLETED, which is the handler's move to make; it does not make the saga resumable, because
		// the steps after the one it stopped at never ran and nothing here can decide to skip them.
		if (State.UnresumableStep is not null)
		{
			return SagaStepsOutcome.Unresumable;
		}

		// Compensation began on an earlier run, possibly in another process. Only what is still owed
		// runs; a forward step never does.
		if (State.CompensationStarted)
		{
			await CompensateAsync(cancellationToken).ConfigureAwait(false);
			return SagaStepsOutcome.Compensated;
		}

		// AN EARLIER RUN STORED THAT THIS STEP WAS STARTING AND NEVER STORED THAT IT FINISHED. Its process
		// stopped, or its save was refused, with the step in flight. Whether the step did its work cannot
		// be known from here, so it is treated as possibly done: its undo is owed with the others, and
		// the step is not run again. This is why an undo must tolerate a step whose work never happened.
		if (State.DeclaredStepStarted is { } unconfirmed)
		{
			State.DeclaredStepStarted = null;

			foreach (var step in steps)
			{
				if (step.Compensate is not null && string.Equals(step.Name, unconfirmed, StringComparison.Ordinal))
				{
					State.RecordPendingCompensation(unconfirmed);
				}
			}

			// NOTHING CAN BE UNDONE AND THE SAGA MUST NOT GO FORWARD from a step that may already have
			// happened, so it stops here and SAYS SO. Recording this in CompensationStarted would assert
			// that a compensation pass began for this saga when none did, and an operation that refused to
			// act would then be indistinguishable from one that acted: the same outcome value, the same
			// state, and the compensated counter silent either way.
			if (State.PendingCompensations.Count == 0)
			{
				State.UnresumableStep = unconfirmed;
				LogStepUnresumable(Logger, State.SagaId, unconfirmed);
				SagaMetrics.RecordSagaUnresumable(GetType().Name);

				return SagaStepsOutcome.Unresumable;
			}

			LogUnconfirmedStepCompensating(Logger, State.SagaId, unconfirmed);
			await CompensateAsync(cancellationToken).ConfigureAwait(false);
			return SagaStepsOutcome.Compensated;
		}

		foreach (var step in steps)
		{
			if (State.DeclaredStepsCompleted.Contains(step.Name))
			{
				continue;
			}

			// WRITE-AHEAD. The store learns that the step is starting before the step can do anything. A
			// step that did its work in a run that then stopped is therefore never unrecorded: the next run
			// finds it here and compensates it. This save also stores the completion of the step before it.
			State.DeclaredStepStarted = step.Name;
			if (StateCheckpoint is { } beforeStep)
			{
				await beforeStep(cancellationToken).ConfigureAwait(false);
			}

			try
			{
				await ExecuteStepAsync(step, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// Cancelled mid-step: the step stays recorded as started, and the next run compensates it.
				throw;
			}
#pragma warning disable CA1031 // The failure is logged and answered by compensating, or rethrown below when nothing is owed.
			catch (Exception ex)
#pragma warning restore CA1031
			{
				// THE STEP'S TASK FAULTED. That says its CODE failed; it does NOT say the step's external
				// effect does not exist, and nothing reachable from here can find out: a request whose
				// local socket was abandoned after the server committed, and a step that threw after its
				// first write, both arrive exactly like this. So the effect is treated as possibly
				// existing and the step's own undo is owed with the rest -- which is why an undo must
				// tolerate a step whose work never happened.
				//
				// The one process entitled to say nothing happened is the one that declared the step, and
				// it says so on the declaration.
				if (step.FailureEffect != SagaStepFailureEffect.None && step.Compensate is not null)
				{
					State.RecordPendingCompensation(step.Name);
				}

				// Withdrawn either way: this run has answered for the step, by owing its undo above or by
				// the declaration that there is nothing to owe. Leaving it recorded would make the next
				// run compensate a step this one has already accounted for.
				State.DeclaredStepStarted = null;

				if (State.PendingCompensations.Count != 0)
				{
					LogStepFailedStartingCompensation(Logger, ex, State.SagaId, step.Name);
					await CompensateAsync(cancellationToken).ConfigureAwait(false);
					return SagaStepsOutcome.Compensated;
				}

				// Nothing is owed, so the failure propagates as a throwing handler's does and the delivery
				// is offered again. The stored record that the step was starting is withdrawn first, or
				// that redelivery would compensate instead of trying the step again. If the withdrawal
				// cannot be stored the record stays, which errs toward compensating.
				if (StateCheckpoint is { } afterFailure)
				{
					try
					{
						await afterFailure(CancellationToken.None).ConfigureAwait(false);
					}
#pragma warning disable CA1031 // The step's own failure is the one to report.
					catch (Exception)
#pragma warning restore CA1031
					{
					}
				}

				throw;
			}

			// Recorded only after the step returned.
			State.DeclaredStepStarted = null;
			State.DeclaredStepsCompleted.Add(step.Name);
			if (step.Compensate is not null)
			{
				State.RecordPendingCompensation(step.Name);
			}
		}

		return SagaStepsOutcome.Completed;
	}

	private async Task ExecuteStepAsync(SagaStepDeclarations.Step step, CancellationToken cancellationToken)
	{
		if (step.Timeout == TimeSpan.Zero)
		{
			await step.Execute(cancellationToken).ConfigureAwait(false);
			return;
		}

		using var limit = new CancellationTokenSource(step.Timeout, _clock);
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

		try
		{
			await step.Execute(linked.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException($"Saga step '{step.Name}' did not finish within {step.Timeout}.");
		}
	}

	/// <summary>
	/// Reads the declarations once and puts each declared compensating action where
	/// <see cref="CompensateAsync"/> looks actions up, so both ways of declaring run on one path.
	/// </summary>
	private SagaStepDeclarations EnsureStepsDeclared()
	{
		if (_declaredSteps is not null)
		{
			return _declaredSteps;
		}

		var declarations = new SagaStepDeclarations();
		DeclareSteps(declarations);

		HashSet<string>? declared = null;
		foreach (var step in declarations.Steps)
		{
			if (step.Compensate is null)
			{
				continue;
			}

			if (_compensations.ContainsKey(step.Name))
			{
				throw DeclaredBothWays(step.Name);
			}

			_ = (declared ??= new HashSet<string>(StringComparer.Ordinal)).Add(step.Name);
		}

		foreach (var step in declarations.Steps)
		{
			if (step.Compensate is not null)
			{
				_compensations.Add(step.Name, step.Compensate);
			}
		}

		_declaredCompensations = declared;
		return _declaredSteps = declarations;
	}

	private InvalidOperationException DeclaredBothWays(string stepName) =>
		new($"Saga type '{GetType().Name}' declares the compensating action for step '{stepName}' and also "
			+ "registers one with RegisterCompensation. Declare it one way: which of the two would run is "
			+ "otherwise decided by the order they were read in.");

	[LoggerMessage(SagaEventId.SagaStepCompensating, LogLevel.Warning,
		"Saga {SagaId} step {StepName} was recorded as starting by a run that never recorded it finishing; "
		+ "treating it as possibly completed and compensating")]
	private static partial void LogUnconfirmedStepCompensating(ILogger logger, Guid sagaId, string stepName);

	[LoggerMessage(SagaEventId.SagaStepFailedStartingCompensation, LogLevel.Warning,
		"Saga {SagaId} step {StepName} failed; compensating the completed steps in reverse order")]
	private static partial void LogStepFailedStartingCompensation(ILogger logger, Exception exception, Guid sagaId, string stepName);

	[LoggerMessage(SagaEventId.SagaStepUnresumable, LogLevel.Error,
		"Saga {SagaId} step {StepName} was recorded as starting by a run that never recorded it finishing, "
		+ "and declares no compensating action, so the step can be neither resumed nor undone. The saga has "
		+ "stopped at this step and will not advance; it needs an operator")]
	private static partial void LogStepUnresumable(ILogger logger, Guid sagaId, string stepName);
}
