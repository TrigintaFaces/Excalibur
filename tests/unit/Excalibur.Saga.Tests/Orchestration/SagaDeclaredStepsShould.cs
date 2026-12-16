// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Telemetry;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Saga.Tests.Orchestration;

/// <summary>
/// The declared-step runner: steps run in order, a failure compensates the completed steps in reverse,
/// and what is stored decides what a later run does.
/// </summary>
/// <remarks>
/// <para>
/// Every "later run" here is a NEW saga instance over a state that went through System.Text.Json, which
/// is what a store hands back. Asserting on the instance that ran the pass would let the properties hold
/// in memory while the stored state said otherwise.
/// </para>
/// <para>
/// Each safety arm has a liveness partner in this file: an engine that ran nothing at all would satisfy
/// "no compensation for an incomplete step" and "no forward step after compensation began".
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga.Orchestration")]
public sealed class SagaDeclaredStepsShould
{
	[Fact]
	public async Task CompensateCompletedStepsInReverse_WhenTheThirdStepFails()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "Three");

		var outcome = await saga.RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Compensated);
		log.ShouldBe(["One", "Two", "Three!", "undo Two", "undo One"],
			"the undo of step two must run before the undo of step one");
		saga.State.PendingCompensations.ShouldBeEmpty();
		saga.State.CompensationStarted.ShouldBeTrue();
	}

	[Fact]
	public async Task RunNoCompensation_WhenEveryStepSucceeds()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log);

		var outcome = await saga.RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Completed);
		log.ShouldBe(["One", "Two", "Three"]);
		saga.State.DeclaredStepsCompleted.ShouldBe(["One", "Two", "Three"]);
		saga.State.CompensationStarted.ShouldBeFalse();
	}

	[Fact]
	public async Task NeverCompensateAStepWhoseAuthorDeclaredThatAThrowLeavesNothingBehind()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "Two", effectFree: "Two");

		_ = await saga.RunAsync(CancellationToken.None);

		log.ShouldBe(["One", "Two!", "undo One"],
			"the declaration says step two left nothing behind, and step three never ran, so only step "
			+ "one's undo is owed");
	}

	[Fact]
	public async Task NotRunACompletedStepAgain_OnALaterRun()
	{
		var log = new List<string>();
		var first = NewSaga(new StepState(), log);
		_ = await first.RunAsync(CancellationToken.None);
		log.Clear();

		var outcome = await NewSaga(Stored(first.State), log).RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Completed);
		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task ResumeOnlyTheUndoStillOwed_AndRunNoForwardStep_AfterAPassThatFailed()
	{
		var log = new List<string>();
		var first = NewSaga(new StepState(), log, failStep: "Three", failUndo: "One");

		_ = await Should.ThrowAsync<AggregateException>(() => first.RunAsync(CancellationToken.None));
		first.State.PendingCompensations.ShouldBe(["One"]);
		log.Clear();

		// A different process loads what was stored. The downstream service is back.
		var outcome = await NewSaga(Stored(first.State), log).RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Compensated);
		log.ShouldBe(["undo One"],
			"the undo of step two already succeeded and was recorded, and step three must not be attempted again");
	}

	[Fact]
	public async Task RepeatTheUndosInReverseOrder_WhenTheProcessStoppedBeforeTheirSuccessWasStored()
	{
		var log = new List<string>();

		// What the store holds: steps one and two committed on an earlier event.
		var stored = new StepState();
		stored.DeclaredStepsCompleted.Add("One");
		stored.DeclaredStepsCompleted.Add("Two");
		stored.RecordPendingCompensation("One");
		stored.RecordPendingCompensation("Two");

		// The first process runs the whole pass and stops before saving: its state is discarded.
		_ = await NewSaga(Stored(stored), log, failStep: "Three").RunAsync(CancellationToken.None);
		log.ShouldBe(["Three!", "undo Two", "undo One"]);
		log.Clear();

		// The redelivery starts from the stored state again.
		_ = await NewSaga(Stored(stored), log, failStep: "Three").RunAsync(CancellationToken.None);

		log.ShouldBe(["Three!", "undo Two", "undo One"],
			"both undos repeat, which is the at-least-once obligation, and they repeat in reverse order");
	}

	[Fact]
	public async Task RunTheUndosInReverseOrderOnEachHost_WhenTwoHostsResumeTheSameStoredState()
	{
		var stored = new StepState { CompensationStarted = true };
		stored.DeclaredStepsCompleted.Add("One");
		stored.DeclaredStepsCompleted.Add("Two");
		stored.RecordPendingCompensation("One");
		stored.RecordPendingCompensation("Two");

		var hostA = new List<string>();
		var hostB = new List<string>();
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var sagaA = NewSaga(Stored(stored), hostA, gateUndo: gate.Task);
		var sagaB = NewSaga(Stored(stored), hostB);

		// Host A is parked inside its first undo while host B runs its whole pass.
		var runA = sagaA.RunAsync(CancellationToken.None);
		_ = await sagaB.RunAsync(CancellationToken.None);
		gate.SetResult();
		_ = await runA;

		hostA.ShouldBe(["undo Two", "undo One"]);
		hostB.ShouldBe(["undo Two", "undo One"]);
	}

	[Fact]
	public async Task KeepEveryUnfinishedUndoOwed_WhenCancelledDuringCompensation()
	{
		var log = new List<string>();
		using var cancellation = new CancellationTokenSource();
		var first = NewSaga(new StepState(), log, failStep: "Three", cancelDuringUndo: cancellation);

		_ = await Should.ThrowAsync<OperationCanceledException>(() => first.RunAsync(cancellation.Token));

		first.State.PendingCompensations.ShouldBe(["One", "Two"]);
		first.State.CompensationStarted.ShouldBeTrue();
		log.Clear();

		_ = await NewSaga(Stored(first.State), log).RunAsync(CancellationToken.None);

		log.ShouldBe(["undo Two", "undo One"]);
	}

	[Fact]
	public async Task TreatAStepThatOutlivesItsTimeoutAsFailed_AndCompensate()
	{
		var log = new List<string>();
		var clock = new FakeTimeProvider();
		var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var saga = NewSaga(new StepState(), log, hangStep: "Two", hung: hung, clock: clock);

		var run = saga.RunAsync(CancellationToken.None);
		await hung.Task;
		clock.Advance(TimeSpan.FromSeconds(30));

		(await run).ShouldBe(SagaStepsOutcome.Compensated);
		log.ShouldBe(["One", "Two…", "undo Two", "undo One"],
			"the step was cancelled, not proven not to have run, so its own undo is owed with step one's");
	}

	[Fact]
	public async Task CompensateAStepThatThrewPartWayThroughItsOwnWork()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "Two");

		var outcome = await saga.RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Compensated);
		log.ShouldBe(["One", "Two!", "undo Two", "undo One"],
			"step two threw, which says its code failed and not that its external work never happened, "
			+ "so its own undo runs with the steps before it");
	}

	[Fact]
	public async Task RetryAFailedFirstStep_WhenItsAuthorDeclaredThatAThrowLeavesNothingBehind()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "One", effectFree: "One");

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => saga.RunAsync(CancellationToken.None));

		failure.Message.ShouldBe("One failed");
		log.ShouldBe(["One!"], "the declaration says the step left nothing behind, so its undo does not run");
		saga.State.PendingCompensations.ShouldBeEmpty();
		saga.State.CompensationStarted.ShouldBeFalse(
			"a transient fault on such a step must be retried, not turned into a terminal compensation");
	}

	[Fact]
	public async Task LetTheStepFailurePropagate_WhenNoCompensationIsOwed()
	{
		var script = new Script { FailStep = "One" };
		var saga = new NoUndoFirstSaga(new StepState(), script);

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => saga.RunAsync(CancellationToken.None));

		failure.Message.ShouldBe("One failed");
		saga.State.CompensationStarted.ShouldBeFalse();
		saga.State.UnresumableStep.ShouldBeNull("the step threw in this process; it was never left in flight");
	}

	[Fact]
	public async Task ReportUnresumable_WhenTheStepLeftInFlightOwesNothingThatCouldBeUndone()
	{
		var script = new Script();
		var stopped = new StepState { DeclaredStepStarted = "One" };
		var saga = new NoUndoFirstSaga(Stored(stopped), script);

		var outcome = await saga.RunAsync(CancellationToken.None);

		outcome.ShouldBe(SagaStepsOutcome.Unresumable,
			"nothing was compensated, so reporting Compensated would assert a pass that never ran");
		saga.State.UnresumableStep.ShouldBe("One", "the stored state must name the step the saga stopped at");
		saga.State.CompensationStarted.ShouldBeFalse(
			"no compensation pass began, and recording one here would make a refusal to act "
			+ "indistinguishable from a clean compensation");
		script.Log.ShouldBeEmpty("neither a forward step nor an undo may run");
	}

	[Fact]
	public async Task ReportUnresumableOnEveryLaterDelivery_WithoutRunningAnything()
	{
		var script = new Script();
		var saga = new NoUndoFirstSaga(Stored(new StepState { UnresumableStep = "One" }), script);

		(await saga.RunAsync(CancellationToken.None)).ShouldBe(SagaStepsOutcome.Unresumable);

		script.Log.ShouldBeEmpty();
		saga.State.CompensationStarted.ShouldBeFalse();
	}

	/// <remarks>
	/// A frozen saga that nothing counts is invisible: it reports an outcome to one handler, once, and then
	/// answers every later delivery the same way. The counter is what an operator can alert on.
	/// It FILTERS ON THE saga_type TAG because this assembly runs collections in parallel, so an assertion
	/// on the bare total would pass or fail depending on what a sibling class was doing.
	/// RED-detecting mutant: remove the <c>SagaMetrics.RecordSagaUnresumable</c> call from the runner.
	/// </remarks>
	[Fact]
	public async Task IncrementTheUnresumableCounter_WhenTheSagaStopsAtAStepItCannotResumeOrUndo()
	{
		var recorded = new ConcurrentBag<long>();
		using var listener = ListenForUnresumable(recorded);

		var saga = new NoUndoFirstSaga(Stored(new StepState { DeclaredStepStarted = "One" }), new Script());

		(await saga.RunAsync(CancellationToken.None)).ShouldBe(SagaStepsOutcome.Unresumable);

		recorded.Sum().ShouldBe(1, "an operator cannot act on a saga that stopped silently");
	}

	/// <remarks>
	/// THE OVER-COUNT SIDE. Recording on every delivery that finds the saga already stopped would inflate
	/// the counter for the life of the deployment, turning one stuck saga into an unbounded alert rate.
	/// RED-detecting mutant: move the recorder into the early-return branch that reads
	/// <c>State.UnresumableStep</c>.
	/// </remarks>
	[Fact]
	public async Task LeaveTheUnresumableCounterUntouched_OnALaterDeliveryToAnAlreadyStoppedSaga()
	{
		var recorded = new ConcurrentBag<long>();
		using var listener = ListenForUnresumable(recorded);

		var saga = new NoUndoFirstSaga(Stored(new StepState { UnresumableStep = "One" }), new Script());

		(await saga.RunAsync(CancellationToken.None)).ShouldBe(SagaStepsOutcome.Unresumable);

		recorded.ShouldBeEmpty("the saga stopped on an earlier delivery; this one changed nothing");
	}

	// Observes ONLY this suite's own saga type, for the parallel-collection reason given above.
	private static MeterListener ListenForUnresumable(ConcurrentBag<long> sink)
	{
		var listener = new MeterListener();

		listener.InstrumentPublished = (instrument, l) =>
		{
			if (instrument.Meter.Name == SagaMetrics.MeterName
				&& instrument.Name == "dispatch.saga.unresumable_total")
			{
				l.EnableMeasurementEvents(instrument);
			}
		};

		listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
		{
			foreach (var tag in tags)
			{
				if (tag.Key == "saga_type" && (tag.Value as string) == nameof(NoUndoFirstSaga))
				{
					sink.Add(measurement);
					return;
				}
			}
		});

		listener.Start();

		return listener;
	}

	[Fact]
	public async Task RefuseToMarkCompleted_WhenTheSagaStoppedAtAnUnresumableStep()
	{
		var script = new Script();
		var saga = new NoUndoFirstSaga(Stored(new StepState { DeclaredStepStarted = "One" }), script);
		_ = await saga.RunAsync(CancellationToken.None);

		var refusal = Should.Throw<InvalidOperationException>(saga.Complete);

		refusal.Message.ShouldContain("'One'");
		saga.State.Completed.ShouldBeFalse(
			"a completed saga is never loaded again, so completing this one would retire it as finished");
	}

	/// <remarks>
	/// The framework cannot rely on a consumer noticing a NEW outcome: a switch written before
	/// <see cref="SagaStepsOutcome.Unresumable"/> existed falls through to its default, which is the
	/// expected consequence of widening the set rather than a consumer mistake. So the coordinator refuses
	/// the delivery itself, before any handler runs. Declining is loud and bounded by the consumer's retry
	/// policy; the alternative — a handler reporting the event handled, the identity retired, the saga
	/// stuck forever — is unbounded and invisible.
	/// RED-detecting mutant: delete the unresumable branch from `SagaCoordinator.HandleEventInternalAsync`.
	/// </remarks>
	[Fact]
	public async Task DeclineTheDeliveryInTheCoordinator_WhenTheSagaIsStoppedAtAnUnresumableStep()
	{
		await using var host = new CoordinatedHost();
		await host.SeedAsync(state => state.UnresumableStep = "One");

		await host.DeliverAsync();

		host.Script.Log.ShouldBeEmpty("no handler may run: there is nothing a handler could do");
		var stored = await host.LoadAsync();
		stored.Completed.ShouldBeFalse();
		stored.ProcessedEventIds.ShouldBeEmpty(
			"the message identity must NOT be retired -- retiring it is what makes a stuck saga permanent "
			+ "and invisible, because no redelivery can revisit it");
	}

	/// <remarks>
	/// THE LIVENESS PARTNER, and without it a coordinator that declined every delivery would satisfy the
	/// safety arm above. Releasing the stop grants COMPLETION, not resumption — the steps after the one
	/// the saga stopped at never ran and nothing here may decide to skip them — so the property is that
	/// the delivery is HANDLED rather than declined, which is what lets the handler finish the saga. A
	/// declined delivery records nothing; a handled one retires its message identity.
	/// </remarks>
	[Fact]
	public async Task HandTheDeliveryToTheHandler_OnceTheStopHasBeenReleased()
	{
		await using var host = new CoordinatedHost();
		await host.SeedAsync(state =>
		{
			state.UnresumableStep = "One";
			state.UnresumableStepEffectEstablishedBy = "ops@example";
		});

		await host.DeliverAsync();

		var stored = await host.LoadAsync();
		stored.ProcessedEventIds.ShouldNotBeEmpty(
			"the handler ran and reported the event handled, so its identity is retired -- the saga is no "
			+ "longer refused at the door");
		host.Script.Log.ShouldBeEmpty(
			"and still no forward step: release grants completion, not resumption, because the steps after "
			+ "the stopped one never ran");
	}

	[Fact]
	public async Task LetTheSagaBeCompleted_OnceAnOperatorHasEstablishedWhatTheStoppedStepDid()
	{
		var saga = new NoUndoFirstSaga(Stored(new StepState { DeclaredStepStarted = "One" }), new Script());
		(await saga.RunAsync(CancellationToken.None)).ShouldBe(SagaStepsOutcome.Unresumable);
		saga.CanComplete.ShouldBeFalse("nobody has looked at what step one did yet");

		saga.Establish("One", "ops@example");

		saga.CanComplete.ShouldBeTrue();
		saga.Complete();
		saga.State.Completed.ShouldBeTrue();
		saga.State.UnresumableStep.ShouldBe("One",
			"which step the saga stopped at is the fact an auditor asks about, so it is kept, not cleared");
		saga.State.UnresumableStepEffectEstablishedBy.ShouldBe("ops@example",
			"an operator override of a guard protecting external effects must be durable, not only logged");
		saga.State.UnresumableStepEffectEstablishedAt.ShouldNotBeNull();
	}

	[Fact]
	public async Task RefuseToEstablishAStepTheSagaDidNotStopAt()
	{
		var saga = new NoUndoFirstSaga(Stored(new StepState { DeclaredStepStarted = "One" }), new Script());
		_ = await saga.RunAsync(CancellationToken.None);

		var refusal = Should.Throw<InvalidOperationException>(() => saga.Establish("Two", "ops@example"));

		refusal.Message.ShouldContain("'One'");
		saga.State.UnresumableStepEffectEstablishedBy.ShouldBeNull(
			"naming the step is what stops this being used as a blind reset by a caller who established nothing");
	}

	[Fact]
	public void RefuseToEstablishAnythingOnASagaThatHasNotStopped()
	{
		var saga = new NoUndoFirstSaga(new StepState(), new Script());

		_ = Should.Throw<InvalidOperationException>(() => saga.Establish("One", "ops@example"));
	}

	[Fact]
	public async Task StillRefuseCompletionOfADeclaredStepsSagaInItsUndoPhase()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failUndo: "One", failStep: "Three");

		_ = await Should.ThrowAsync<AggregateException>(() => saga.RunAsync(CancellationToken.None));

		saga.CanComplete.ShouldBeFalse();
		_ = Should.Throw<InvalidOperationException>(saga.Complete);
	}

	[Fact]
	public async Task LetADirectApiSagaCompleteAfterAPass_WhenItTookAnAlternativeRouteAndCommittedNewWork()
	{
		// No declared steps: this saga is driven through RegisterCompensation and CompensateAsync, so
		// CompensationStarted never stops it going forward and is not evidence of a terminal undo phase.
		var saga = new DirectApiSaga(new StepState());
		saga.Owe("Leg1");

		await saga.CompensateAsync(CancellationToken.None);
		saga.State.CompensationStarted.ShouldBeTrue("a pass ran, and the latch is never cleared");
		saga.State.PendingCompensations.ShouldBeEmpty();

		// A later event takes a different route and commits work of its own.
		saga.Owe("Leg2");

		saga.CanComplete.ShouldBeTrue(
			"Leg2's undo is an AVAILABLE undo, not one an unfinished pass failed to discharge");
		saga.Complete();
		saga.State.Completed.ShouldBeTrue(
			"reading the lifetime latch here would refuse this saga forever, and the only escape would be "
			+ "writing to the state to defeat the guard");
	}

	/// <summary>
	/// THE MIRROR CASE. A direct-API saga whose compensation pass FAILED still owes those undos, and
	/// completing it discards them.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the state the declares-steps conjunct lets through. For a direct-API saga the conjunct is
	/// false, so the guard is skipped — and here `CompensationStarted` is true and the obligation is owed
	/// for the same reason it would be on a declared-steps saga: the pass ran and the undo threw. The
	/// obligation is undischarged, not available, and the saga is completed anyway.
	/// </para>
	/// <para>
	/// So neither the two-term predicate nor the three-term one is right. The two-term predicate refuses
	/// the legitimate direct-API completion in
	/// <c>LetADirectApiSagaCompleteAfterAPass_WhenItTookAnAlternativeRouteAndCommittedNewWork</c>; the
	/// three-term predicate admits this. What distinguishes them is neither a lifetime latch nor which API
	/// is in use — it is whether the LAST pass left obligations undischarged, which is a per-pass fact
	/// nothing persists.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task RefuseToMarkCompleted_WhenADirectApiSagasCompensationPassLeftAnUndoOwed()
	{
		var saga = new DirectApiSaga(new StepState(), failUndoOf: "Leg1");
		saga.Owe("Leg1");

		_ = await Should.ThrowAsync<AggregateException>(() => saga.CompensateAsync(CancellationToken.None));

		saga.State.CompensationStarted.ShouldBeTrue("the pass began");
		saga.State.PendingCompensations.ShouldBe(["Leg1"], "and its undo did not succeed, so it stays owed");

		_ = Should.Throw<InvalidOperationException>(saga.Complete);

		saga.State.Completed.ShouldBeFalse(
			"the undo is owed, not available: completing retires the saga and it never runs");
	}

	/// <summary>
	/// THE SUBSTRATE CASE. A saga that DOES declare steps, whose obligation came from an earlier event
	/// rather than from a step, must still be refused completion while that obligation is owed.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every state here is reachable through supported API. An earlier event records an obligation with
	/// <c>RecordPendingCompensation</c>, which the contract explicitly supports for work that did not come
	/// from a step. A later event runs a compensation pass directly through <c>CompensateAsync</c>; the
	/// action fails, so the obligation stays owed and <c>CompensationStarted</c> is latched. A third
	/// delivery loads that state and its handler decides the workflow is over.
	/// </para>
	/// <para>
	/// At that moment nothing available to the completion guard can tell this saga from a direct-API one:
	/// <c>DeclaredStepsCompleted</c> is empty because no step ever ran, and the declarations have not been
	/// read on this instance because the handler called neither <c>RunStepsAsync</c> nor
	/// <c>CompensateAsync</c>. So the guard's declares-steps test reads FALSE for a saga that declares
	/// three steps, the conjunct is skipped, and an owed obligation is discarded in silence — which is the
	/// exact outcome the guard exists to prevent.
	/// </para>
	/// <para>
	/// The predicate cannot be computed from the state it is given. "This saga declares steps" is a
	/// property of the TYPE, fixed at compile time and known to the source generator; inferring it from a
	/// lazily-read instance field OR'd with a stored step record is what fails here.
	/// </para>
	/// </remarks>
	[Fact]
	public void RefuseToMarkCompleted_WhenADeclaredStepsSagaOwesAnObligationFromAnEarlierEvent()
	{
		var stopped = new StepState { CompensationStarted = true };
		stopped.RecordPendingCompensation("Earlier");

		// A fresh instance over that stored state, as a later delivery gets. Its handler completes the
		// saga without running steps and without attempting compensation.
		var saga = NewSaga(Stored(stopped), [], alsoRegister: "Earlier");

		saga.State.DeclaredStepsCompleted.ShouldBeEmpty("no step ever ran, so nothing recorded one");
		saga.State.PendingCompensations.ShouldBe(["Earlier"], "the obligation is owed and undischarged");

		_ = Should.Throw<InvalidOperationException>(saga.Complete);

		saga.State.Completed.ShouldBeFalse(
			"a completed saga is never loaded again, so completing it here discards the obligation in "
			+ "silence: the committed work stays and no undo ever runs");
	}

	/// <summary>
	/// THE CROSS-PROCESS CASE, which is why the pass's outcome is persisted rather than held on the
	/// instance that ran it.
	/// </summary>
	/// <remarks>
	/// A saga runs for hours or days across any number of processes, so the delivery that attempts
	/// completion is routinely not the one whose compensation pass failed. An outcome recorded only in
	/// memory answers the first case and is gone for this one, which is the case a consumer actually hits.
	/// </remarks>
	[Fact]
	public async Task RefuseToMarkCompleted_WhenAReloadedDirectApiSagaCarriesAFailedPassesObligation()
	{
		var original = new DirectApiSaga(new StepState(), failUndoOf: "Leg1");
		original.Owe("Leg1");
		_ = await Should.ThrowAsync<AggregateException>(() => original.CompensateAsync(CancellationToken.None));

		// A fresh instance over the stored state, as a later delivery in another process gets it.
		var reloaded = new DirectApiSaga(Stored(original.State));

		reloaded.State.UndischargedCompensations.ShouldBe(["Leg1"],
			"the pass's outcome has to survive the serializer, or the next process cannot tell an owed "
			+ "obligation from an available undo");

		_ = Should.Throw<InvalidOperationException>(reloaded.Complete);
		reloaded.State.Completed.ShouldBeFalse();
	}

	/// <summary>
	/// THE EXISTS-BUT-NEVER-WRITTEN CASE. A stored row whose blob predates the owed set must be read
	/// conservatively, never as a pass that discharged everything.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Every store persists the whole state as one serialized blob, so a row written before the owed set
	/// existed carries no value for it and deserializes with none. An empty collection and an absent one
	/// are the same count, so reading absent as empty asserts that a pass discharged every obligation when
	/// it may have failed all of them — the same silent read-and-miss the guard exists to prevent,
	/// arriving through the serializer instead of the predicate.
	/// </para>
	/// <para>
	/// <b>A round trip through current code cannot construct this state and so cannot detect the defect:</b>
	/// it writes a value for the property, which is exactly what the row in question lacks. The blob is
	/// therefore built by hand, as a store that has held the row since before the field would hand it back.
	/// </para>
	/// </remarks>
	[Fact]
	public void RefuseToMarkCompleted_WhenARowStoredBeforeTheOwedSetExistedStillListsObligations()
	{
		// SAFETY. A latched pass with obligations still listed, and no record of any pass's outcome.
		var saga = new DirectApiSaga(StoredBeforeTheOwedSetExisted(compensationStarted: true, pending: ["Leg1"]));

		saga.State.UndischargedCompensations.ShouldBeNull(
			"the fixture is not the state under test unless the property is genuinely absent from the blob");

		_ = Should.Throw<InvalidOperationException>(saga.Complete);
		saga.State.Completed.ShouldBeFalse(
			"an unrecorded outcome must be read as possibly-owed: refusing a saga whose pass in fact "
			+ "succeeded is recoverable, retiring committed work whose undo never runs is not");
	}

	[Fact]
	public void LetASagaCompleteWhenARowStoredBeforeTheOwedSetExistedOwesNothing()
	{
		// LIVENESS, and the arm that stops the conservative reading above from refusing everything. A
		// latched pass that discharged all of its obligations leaves the log empty, and that saga must
		// still be allowed to finish -- otherwise its row never leaves the store.
		var saga = new DirectApiSaga(StoredBeforeTheOwedSetExisted(compensationStarted: true, pending: []));

		saga.CanComplete.ShouldBeTrue();
		saga.Complete();
		saga.State.Completed.ShouldBeTrue();
	}

	[Fact]
	public void LetASagaCompleteWhenARowStoredBeforeTheOwedSetExistedNeverCompensated()
	{
		// LIVENESS. Obligations listed with no pass ever begun are AVAILABLE undos -- a saga that ran every
		// step still carries them -- so their presence alone must not refuse completion.
		var saga = new DirectApiSaga(StoredBeforeTheOwedSetExisted(compensationStarted: false, pending: ["Leg1"]));

		saga.CanComplete.ShouldBeTrue();
		saga.Complete();
		saga.State.Completed.ShouldBeTrue();
	}

	[Fact]
	public async Task RefuseToMarkCompleted_WhileACompensatingActionIsStillOwed()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failUndo: "One", failStep: "Three");

		_ = await Should.ThrowAsync<AggregateException>(() => saga.RunAsync(CancellationToken.None));
		saga.State.PendingCompensations.ShouldBe(["One"]);

		var refusal = Should.Throw<InvalidOperationException>(saga.Complete);

		refusal.Message.ShouldContain("compensating action");
		saga.State.Completed.ShouldBeFalse("the owed undo would otherwise be discarded in silence");
	}

	[Fact]
	public async Task MarkCompleted_WhenNothingIsOwedAndNoStepIsUnresumable()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log);

		(await saga.RunAsync(CancellationToken.None)).ShouldBe(SagaStepsOutcome.Completed);
		saga.Complete();

		saga.State.Completed.ShouldBeTrue("the guard must not refuse a saga that genuinely finished");
	}

	[Fact]
	public async Task RefuseAStepWhoseCompensationIsDeclaredAndAlsoRegistered()
	{
		var saga = NewSaga(new StepState(), [], alsoRegister: "Two");

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => saga.RunAsync(CancellationToken.None));

		refusal.Message.ShouldContain("'Two'");
		refusal.Message.ShouldContain("RegisterCompensation");
	}

	[Fact]
	public async Task RefuseRegisteringACompensationForADeclaredStep_AfterTheStepsWereRead()
	{
		var saga = NewSaga(new StepState(), []);
		_ = await saga.RunAsync(CancellationToken.None);

		_ = Should.Throw<InvalidOperationException>(() => saga.Register("One"));
	}

	[Fact]
	public async Task RunARegisteredCompensationForAnUndeclaredStepOnTheSameEngine()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "Three", alsoRegister: "Earlier");
		saga.State.RecordPendingCompensation("Earlier");

		_ = await saga.RunAsync(CancellationToken.None);

		log.ShouldBe(["One", "Two", "Three!", "undo Two", "undo One", "registered undo Earlier"]);
	}

	[Fact]
	public async Task RefuseToRun_WhenNoStepIsDeclared()
	{
		var saga = new UndeclaredSaga(new StepState());

		_ = await Should.ThrowAsync<InvalidOperationException>(() => saga.RunAsync(CancellationToken.None));
	}

	[Fact]
	public async Task StoreWhatCompleted_ThroughTheCoordinator_AndResumeFromTheStore()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "Three";
		host.Script.FailUndo = "One";

		_ = await Should.ThrowAsync<AggregateException>(() => host.DeliverAsync());

		var stored = await host.LoadAsync();
		stored.PendingCompensations.ShouldBe(["One"]);
		stored.DeclaredStepsCompleted.ShouldBe(["One", "Two"]);
		stored.CompensationStarted.ShouldBeTrue();

		host.Script.Log.Clear();
		host.Script.FailUndo = null;
		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["undo One"]);
		stored = await host.LoadAsync();
		stored.PendingCompensations.ShouldBeEmpty();
		stored.Completed.ShouldBeTrue();
	}

	[Fact]
	public async Task StoreThatCompensationStarted_BeforeTheFirstUndoRuns()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "Three";
		StepState? seenByTheFirstUndo = null;
		host.Script.OnUndo = async (_, _) => seenByTheFirstUndo ??= await host.LoadAsync();

		await host.DeliverAsync();

		var seen = seenByTheFirstUndo.ShouldNotBeNull("the store must already hold the saga when the first undo runs");
		seen.CompensationStarted.ShouldBeTrue(
			"an undo that runs before the store records that compensation started can be followed, after "
			+ "a restart, by the forward steps it just undid");
		seen.PendingCompensations.ShouldBe(["One", "Two"], "every obligation is still owed in what was stored");
		seen.DeclaredStepsCompleted.ShouldBe(["One", "Two"]);
	}

	[Fact]
	public async Task RunNoForwardStepOnRedelivery_WhenTheHandlerFailedAfterEveryUndoSucceeded()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "Three";
		host.Script.ThrowAfterRun = true;

		// Both undos succeed, then the handler itself throws: nothing is saved after the pass.
		_ = await Should.ThrowAsync<TimeoutException>(() => host.DeliverAsync());
		host.Script.Log.ShouldBe(["One", "Two", "Three!", "undo Two", "undo One"]);

		host.Script.Log.Clear();
		host.Script.ThrowAfterRun = false;
		host.Script.FailStep = null;
		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["undo Two", "undo One"],
			"the redelivery repeats the undos, which is the at-least-once obligation, and must not run "
			+ "steps one, two or three again on top of work that was undone");
	}

	[Fact]
	public async Task StoreTheUndoThatSucceeded_WhenTheHandlerIsCancelledDuringALaterUndo()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "Three";
		using var cancellation = new CancellationTokenSource();
		host.Script.OnUndo = async (name, token) =>
		{
			if (name == "One")
			{
				await cancellation.CancelAsync();
				token.ThrowIfCancellationRequested();
			}
		};

		_ = await Should.ThrowAsync<OperationCanceledException>(() => host.DeliverAsync(cancellation.Token));

		(await host.LoadAsync()).PendingCompensations.ShouldBe(["One"],
			"the undo of step two succeeded before the cancellation, so the stored state must not still owe it");
	}

	[Fact]
	public async Task SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation_WhenEveryStepSucceeds()
	{
		await using var host = new CoordinatedHost();

		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["One", "Two", "Three"]);
		var stored = await host.LoadAsync();
		stored.Version.ShouldBe(4, "three steps are each recorded before they run, and the handler's own save follows");
		stored.DeclaredStepStarted.ShouldBeNull();
		stored.CompensationStarted.ShouldBeFalse();
	}

	[Fact]
	public async Task StoreThatAStepIsStarting_BeforeTheStepRuns()
	{
		await using var host = new CoordinatedHost();
		var seen = new List<string?>();
		host.Script.OnStep = async name => seen.Add((await host.FindAsync())?.DeclaredStepStarted);

		await host.DeliverAsync();

		seen.ShouldBe(["One", "Two", "Three"], "each step must find itself already recorded as starting in the store");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task CompensateAStepWhoseRunStoppedBeforeAnyLaterSave(bool stoppedBeforeItsEffect)
	{
		await using var host = new CoordinatedHost();
		host.Script.StopInStep = "Two";
		host.Script.StopBeforeEffect = stoppedBeforeItsEffect;

		// The run never returns: its process is gone. Nothing after step two's start was saved.
		_ = host.DeliverAsync();
		await host.Script.Stopped.Task;
		host.Script.Log.ShouldBe(stoppedBeforeItsEffect ? ["One"] : ["One", "Two"]);

		host.Script.Log.Clear();
		host.Script.StopInStep = null;
		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["undo Two", "undo One"],
			"step two may have done its work, so it is undone with step one and is not run again");
		var stored = await host.LoadAsync();
		stored.PendingCompensations.ShouldBeEmpty();
		stored.DeclaredStepStarted.ShouldBeNull();
		stored.CompensationStarted.ShouldBeTrue();
	}

	[Fact]
	public async Task TryAFailedStepAgainOnRedelivery_WhenItsAuthorDeclaredTheThrowLeavesNothingBehind()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "One";
		_ = host.Script.EffectFreeSteps.Add("One");

		_ = await Should.ThrowAsync<InvalidOperationException>(() => host.DeliverAsync());
		var afterFailure = await host.LoadAsync();
		afterFailure.DeclaredStepStarted.ShouldBeNull(
			"its author declared the throw leaves nothing behind, so it must not stay recorded as in flight");
		afterFailure.PendingCompensations.ShouldBeEmpty("there is nothing to undo");
		afterFailure.CompensationStarted.ShouldBeFalse();

		host.Script.Log.Clear();
		host.Script.FailStep = null;
		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["One", "Two", "Three"], "the saga must still be able to go forward");
	}

	[Fact]
	public async Task CompensateAFailedStepOnTheSameDelivery_WhenNothingDeclaresTheThrowEffectFree()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "One";

		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["One!", "undo One"],
			"step one may have committed before it threw, so its own undo runs");
		var stored = await host.LoadAsync();
		stored.CompensationStarted.ShouldBeTrue();
		stored.DeclaredStepStarted.ShouldBeNull();
		stored.PendingCompensations.ShouldBeEmpty();
	}

	[Fact]
	public async Task ApplyTimersRequestedByTwoSteps_AcrossTheSavesBetweenThem()
	{
		await using var host = new CoordinatedHost(withTimeouts: true);
		host.Script.TimeoutInSteps = true;

		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["One", "Two", "Three"]);
		(await host.LoadAsync()).PendingTimerRecovery.ShouldBeNull("every timer journal the saves wrote was applied");
		(await host.PendingTimeoutsAsync()).ShouldBe(3);
	}

	[Fact]
	public async Task RefuseDeclaredSteps_UnderTheAtomicProfile()
	{
		var saga = NewSaga(new StepState(), []);
		saga.AtomicEmissionPreparer = (_, _, _) => throw new InvalidOperationException("not reached");

		_ = await Should.ThrowAsync<NotSupportedException>(() => saga.RunAsync(CancellationToken.None));
	}

	[Fact]
	public async Task RunNoForwardStepOnRedelivery_ThroughTheSagaManager()
	{
		await using var host = new CoordinatedHost();
		var manager = host.NewManager();
		host.Script.FailStep = "Three";
		host.Script.ThrowAfterRun = true;

		_ = await Should.ThrowAsync<TimeoutException>(() => host.DeliverThroughAsync(manager));
		host.Script.Log.ShouldBe(["One", "Two", "Three!", "undo Two", "undo One"]);

		host.Script.Log.Clear();
		host.Script.ThrowAfterRun = false;
		host.Script.FailStep = null;
		await host.DeliverThroughAsync(manager);

		host.Script.Log.ShouldBe(["undo Two", "undo One"]);
	}

	private static StepSaga NewSaga(
		StepState state,
		List<string> log,
		string? failStep = null,
		string? failUndo = null,
		string? alsoRegister = null,
		Task? gateUndo = null,
		CancellationTokenSource? cancelDuringUndo = null,
		string? hangStep = null,
		TaskCompletionSource? hung = null,
		TimeProvider? clock = null,
		string? effectFree = null)
	{
		var script = new Script(log)
		{
			FailStep = failStep,
			FailUndo = failUndo,
			GateUndo = gateUndo,
			CancelDuringUndo = cancelDuringUndo,
			HangStep = hangStep,
			Hung = hung,
		};
		if (effectFree is not null)
		{
			_ = script.EffectFreeSteps.Add(effectFree);
		}

		var saga = new StepSaga(state, script, alsoRegister);
		if (clock is not null)
		{
			var services = new ServiceCollection().AddSingleton(clock).BuildServiceProvider();
			saga.AttachTimerServices(services);
		}

		return saga;
	}

	// What a store hands back: a copy that went through the serializer.
	private static StepState Stored(StepState state) =>
		JsonSerializer.Deserialize<StepState>(JsonSerializer.Serialize(state)).ShouldNotBeNull();

	// What a store that has held a row since before the owed set existed hands back. The blob is written by
	// hand rather than round-tripped BECAUSE current code always writes a value for that property, so a
	// round trip cannot produce the row this models -- the absence is the whole point of the fixture.
	private static StepState StoredBeforeTheOwedSetExisted(bool compensationStarted, string[] pending)
	{
		var legacyBlob = JsonSerializer.Serialize(new Dictionary<string, object>
		{
			["SagaId"] = Guid.NewGuid(),
			["CompensationStarted"] = compensationStarted,
			["PendingCompensations"] = pending,
		});

		legacyBlob.Contains("Undischarged", StringComparison.Ordinal).ShouldBeFalse(
			"the fixture must carry no value for the owed set, or it is not modelling an older row");

		return JsonSerializer.Deserialize<StepState>(legacyBlob).ShouldNotBeNull();
	}

	// A real coordinator over the in-memory saga store; every delivery is the same message redelivered.
	private sealed class CoordinatedHost : IAsyncDisposable
	{
		private readonly ServiceProvider _provider;
		private readonly SagaCoordinator _coordinator;
		private readonly SagaInfo _info = new(typeof(CoordinatedSaga), typeof(StepState));
		private readonly Guid _sagaId = Guid.NewGuid();

		public CoordinatedHost(bool withTimeouts = false)
		{
			var services = new ServiceCollection();
			if (withTimeouts)
			{
				services.AddSagaTimeoutDelivery();
			}

			services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
			services.AddSingleton(A.Fake<IDispatcher>());
			services.AddSingleton(Script);
			services.AddExcaliburSaga();
			services.AddExcaliburOrchestration();
			services.AddInMemorySagaStore();
			_provider = services.BuildServiceProvider();
			_coordinator = (SagaCoordinator)_provider.GetRequiredService<ISagaCoordinator>();
			_info.StartsWith<Go>();
		}

		public Script Script { get; } = new();

		public Task DeliverAsync(CancellationToken cancellationToken = default)
		{
			var context = A.Fake<IMessageContext>();
			A.CallTo(() => context.MessageId).Returns("msg-1");
			return _coordinator.HandleEventInternalAsync<CoordinatedSaga, StepState>(
				context, new Go { SagaId = _sagaId.ToString() }, _info, cancellationToken);
		}

		public async Task<StepState> LoadAsync() => (await FindAsync()).ShouldNotBeNull();

		public Task<StepState?> FindAsync() =>
			_provider.GetRequiredService<ISagaStore>().LoadAsync<StepState>(_sagaId, CancellationToken.None);

		// Puts a state in the store as a previous run would have left it.
		public Task SeedAsync(Action<StepState> arrange)
		{
			var state = new StepState { SagaId = _sagaId };
			arrange(state);

			return _provider.GetRequiredService<ISagaStore>().SaveAsync(state, CancellationToken.None);
		}

		public SagaManager NewManager() => new(
			_provider.GetRequiredService<ISagaStore>(), _provider, NullLoggerFactory.Instance);

		public Task DeliverThroughAsync(SagaManager manager) =>
			manager.HandleEventAsync<CoordinatedSaga, StepState>(_sagaId, new Go { SagaId = _sagaId.ToString() }, CancellationToken.None);

		public async Task<int> PendingTimeoutsAsync()
		{
			var timeouts = _provider.GetRequiredService<Excalibur.Saga.Abstractions.ISagaTimeoutStore>();
			var due = await timeouts.GetDueTimeoutsAsync(DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
			return due.Count;
		}

		public ValueTask DisposeAsync() => _provider.DisposeAsync();
	}

	private sealed class StepState : SagaState
	{
	}

	private sealed class Tick
	{
	}

	private sealed class Go : ISagaEvent
	{
		public required string SagaId { get; init; }

		public string? StepId => null;
	}

	private sealed class Script(List<string>? log = null)
	{
		public List<string> Log { get; } = log ?? [];

		public string? FailStep { get; set; }

		public string? FailUndo { get; set; }

		public Task? GateUndo { get; init; }

		public CancellationTokenSource? CancelDuringUndo { get; init; }

		public string? HangStep { get; init; }

		public TaskCompletionSource? Hung { get; init; }

		public Func<string, CancellationToken, Task>? OnUndo { get; set; }

		public Func<string, Task>? OnStep { get; set; }

		// The step in which the run stops for good, as a process that died there would.
		public string? StopInStep { get; set; }

		public bool StopBeforeEffect { get; set; }

		public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool TimeoutInSteps { get; set; }

		public bool ThrowAfterRun { get; set; }

		// Steps whose author declares that a throw from them leaves nothing behind, so they are retried
		// rather than compensated.
		public HashSet<string> EffectFreeSteps { get; } = new(StringComparer.Ordinal);

		public async Task StepAsync(string name, CancellationToken cancellationToken)
		{
			if (OnStep is { } onStep)
			{
				await onStep(name);
			}

			if (name == StopInStep)
			{
				if (!StopBeforeEffect)
				{
					Log.Add(name);
				}

				Stopped.SetResult();
				await new TaskCompletionSource().Task;
			}

			if (name == HangStep)
			{
				Log.Add(name + "…");
				var cancelled = new TaskCompletionSource();
				await using var registration = cancellationToken.Register(() => cancelled.SetResult());
				Hung!.SetResult();
				await cancelled.Task;
				cancellationToken.ThrowIfCancellationRequested();
			}

			if (name == FailStep)
			{
				Log.Add(name + "!");
				throw new InvalidOperationException(name + " failed");
			}

			Log.Add(name);
		}

		public async Task UndoAsync(string name, CancellationToken cancellationToken)
		{
			if (OnUndo is { } onUndo)
			{
				await onUndo(name, cancellationToken);
			}

			if (CancelDuringUndo is { } cancellation)
			{
				await cancellation.CancelAsync();
				cancellationToken.ThrowIfCancellationRequested();
			}

			if (GateUndo is { } gate)
			{
				await gate;
			}

			if (name == FailUndo)
			{
				throw new InvalidOperationException("undo " + name + " failed");
			}

			Log.Add("undo " + name);
		}
	}

	// Declares its steps the way the source generator does: by overriding DeclareSteps.
	private class StepSaga : SagaBase<StepState>
	{
		private readonly Script _script;

		public StepSaga(StepState state, Script script, string? alsoRegister = null)
			: base(state, A.Fake<IDispatcher>(), NullLogger.Instance)
		{
			_script = script;
			if (alsoRegister is not null)
			{
				Register(alsoRegister);
			}
		}

		public void Register(string stepName) => RegisterCompensation(stepName, _ =>
		{
			_script.Log.Add("registered undo " + stepName);
			return Task.CompletedTask;
		});

		public Task<SagaStepsOutcome> RunAsync(CancellationToken cancellationToken) => RunStepsAsync(cancellationToken);

		public void Complete() => MarkCompleted();

		public bool CanComplete => CanMarkCompleted;

		public override bool HandlesEvent(object eventMessage) => true;

		public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
		{
			var outcome = await RunStepsAsync(cancellationToken);
			if (_script.ThrowAfterRun)
			{
				throw new TimeoutException("the handler failed after its steps were run");
			}

			if (outcome == SagaStepsOutcome.Compensated)
			{
				MarkCompleted();
			}

			return SagaEventOutcome.Handled;
		}

		protected override void DeclareSteps(SagaStepDeclarations steps)
		{
			steps.Add("One", ct => StepAsync("One", ct), ct => _script.UndoAsync("One", ct), TimeSpan.Zero, Effect("One"));
			steps.Add("Two", ct => StepAsync("Two", ct), ct => _script.UndoAsync("Two", ct), TimeSpan.FromSeconds(30), Effect("Two"));
			steps.Add("Three", ct => StepAsync("Three", ct), null, TimeSpan.Zero, Effect("Three"));
		}

		private SagaStepFailureEffect Effect(string stepName) => _script.EffectFreeSteps.Contains(stepName)
			? SagaStepFailureEffect.None
			: SagaStepFailureEffect.Unknown;

		private async Task StepAsync(string name, CancellationToken cancellationToken)
		{
			if (_script.TimeoutInSteps)
			{
				_ = await RequestTimeoutAsync<Tick>(TimeSpan.FromHours(1), cancellationToken);
			}

			await _script.StepAsync(name, cancellationToken);
		}
	}

	private sealed class CoordinatedSaga(StepState state, Script script) : StepSaga(state, script);

	// The only shape that can reach the nothing-owed branch: the FIRST step declares no undo, so a run
	// that stops inside it leaves a saga with a step it cannot resume and nothing it could compensate.
	private sealed class NoUndoFirstSaga : SagaBase<StepState>
	{
		private readonly Script _script;

		public NoUndoFirstSaga(StepState state, Script script)
			: base(state, A.Fake<IDispatcher>(), NullLogger.Instance) => _script = script;

		public Task<SagaStepsOutcome> RunAsync(CancellationToken cancellationToken) => RunStepsAsync(cancellationToken);

		public void Complete() => MarkCompleted();

		public bool CanComplete => CanMarkCompleted;

		public void Establish(string stepName, string by) => RecordStepEffectEstablished(stepName, by);

		public override bool HandlesEvent(object eventMessage) => true;

		public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken) =>
			Task.FromResult(SagaEventOutcome.Handled);

		protected override void DeclareSteps(SagaStepDeclarations steps)
		{
			steps.Add("One", ct => _script.StepAsync("One", ct), null, TimeSpan.Zero, SagaStepFailureEffect.Unknown);
			steps.Add("Two", ct => _script.StepAsync("Two", ct), ct => _script.UndoAsync("Two", ct), TimeSpan.Zero,
				SagaStepFailureEffect.Unknown);
		}
	}

	// Declares NO steps: driven only through RegisterCompensation and CompensateAsync, which is the other
	// shipped way to use a saga and the one the completion guard must not read the step latch for.
	private sealed class DirectApiSaga : SagaBase<StepState>
	{
		public DirectApiSaga(StepState state, string? failUndoOf = null)
			: base(state, A.Fake<IDispatcher>(), NullLogger.Instance)
		{
			RegisterCompensation("Leg1", _ => Undo("Leg1", failUndoOf));
			RegisterCompensation("Leg2", _ => Undo("Leg2", failUndoOf));
		}

		private static Task Undo(string stepName, string? failUndoOf) =>
			string.Equals(stepName, failUndoOf, StringComparison.Ordinal)
				? Task.FromException(new InvalidOperationException($"the undo of '{stepName}' failed"))
				: Task.CompletedTask;

		public bool CanComplete => CanMarkCompleted;

		public void Owe(string stepName) => RecordPendingCompensation(stepName);

		public void Complete() => MarkCompleted();

		public new Task CompensateAsync(CancellationToken cancellationToken) => base.CompensateAsync(cancellationToken);

		public override bool HandlesEvent(object eventMessage) => true;

		public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken) =>
			Task.FromResult(SagaEventOutcome.Handled);
	}

	private sealed class UndeclaredSaga(StepState state) : SagaBase<StepState>(state, A.Fake<IDispatcher>(), NullLogger.Instance)
	{
		public Task<SagaStepsOutcome> RunAsync(CancellationToken cancellationToken) => RunStepsAsync(cancellationToken);

		public override bool HandlesEvent(object eventMessage) => true;

		public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken) =>
			Task.FromResult(SagaEventOutcome.Handled);
	}
}
