// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;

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
	public async Task NeverCompensateAStepThatDidNotComplete()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "Two");

		_ = await saga.RunAsync(CancellationToken.None);

		log.ShouldBe(["One", "Two!", "undo One"],
			"step two failed and step three never ran, so neither owes an undo");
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
		log.ShouldBe(["One", "Two…", "undo One"]);
	}

	[Fact]
	public async Task LetTheStepFailurePropagate_WhenNoCompensationIsOwed()
	{
		var log = new List<string>();
		var saga = NewSaga(new StepState(), log, failStep: "One");

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => saga.RunAsync(CancellationToken.None));

		failure.Message.ShouldBe("One failed");
		saga.State.CompensationStarted.ShouldBeFalse();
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
	public async Task TryAFailedStepAgainOnRedelivery_WhenNothingWasOwed()
	{
		await using var host = new CoordinatedHost();
		host.Script.FailStep = "One";

		_ = await Should.ThrowAsync<InvalidOperationException>(() => host.DeliverAsync());
		(await host.LoadAsync()).DeclaredStepStarted.ShouldBeNull(
			"the step threw, so it is known not to have completed and must not be left recorded as in flight");

		host.Script.Log.Clear();
		host.Script.FailStep = null;
		await host.DeliverAsync();

		host.Script.Log.ShouldBe(["One", "Two", "Three"]);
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
		TimeProvider? clock = null)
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
			steps.Add("One", ct => StepAsync("One", ct), ct => _script.UndoAsync("One", ct), TimeSpan.Zero);
			steps.Add("Two", ct => StepAsync("Two", ct), ct => _script.UndoAsync("Two", ct), TimeSpan.FromSeconds(30));
			steps.Add("Three", ct => StepAsync("Three", ct), null, TimeSpan.Zero);
		}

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

	private sealed class UndeclaredSaga(StepState state) : SagaBase<StepState>(state, A.Fake<IDispatcher>(), NullLogger.Instance)
	{
		public Task<SagaStepsOutcome> RunAsync(CancellationToken cancellationToken) => RunStepsAsync(cancellationToken);

		public override bool HandlesEvent(object eventMessage) => true;

		public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken) =>
			Task.FromResult(SagaEventOutcome.Handled);
	}
}
