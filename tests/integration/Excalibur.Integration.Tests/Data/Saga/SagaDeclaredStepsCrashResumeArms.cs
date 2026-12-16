// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Declared saga steps across a process boundary, with a real saga store in between: what one host
/// leaves in the store is what the next host acts on.
/// </summary>
/// <remarks>
/// <para>
/// Each "host" is its own service provider resolving the store through the provider's shipped
/// registration, so nothing is shared between them except the database row. A store that dropped the
/// completed-step list or the compensation-started flag on the way through its serializer would resume
/// by running forward steps again, and <see cref="ResumeOnlyTheUndoStillOwed_OnASecondHost"/> is the arm
/// that goes red.
/// </para>
/// <para>
/// <see cref="StoreEveryCompletedStep_AndOweNoRun_WhenAllStepsSucceed"/> is the liveness partner: a
/// runner that did nothing would satisfy every "does not run" assertion in the other arms.
/// </para>
/// </remarks>
public abstract class SagaDeclaredStepsCrashResumeArms
{
	/// <summary>Registers the provider's saga store the way a consumer does.</summary>
	protected abstract void ConfigureProvider(IServiceCollection services);

	protected async Task ResumeOnlyTheUndoStillOwed_OnASecondHost_Core()
	{
		var sagaId = Guid.NewGuid();

		// Host one: the third step fails, the undo of step two succeeds, the undo of step one does not.
		var first = new List<string>();
		await using (var host = NewHost())
		{
			var saga = new DeclaredStepsSaga(new DeclaredStepsState { SagaId = sagaId }, first) { FailStep = "Three", FailUndo = "One" };

			_ = await Should.ThrowAsync<AggregateException>(() => saga.RunAsync());

			// What the coordinator does before that failure propagates.
			await Store(host).SaveAsync(saga.State, CancellationToken.None);
		}

		first.ShouldBe(["One", "Two", "Three!", "undo Two"]);

		// Host two: nothing in memory survives; only the row does.
		var second = new List<string>();
		await using (var host = NewHost())
		{
			var stored = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
			stored.DeclaredStepsCompleted.ShouldBe(["One", "Two"]);
			stored.PendingCompensations.ShouldBe(["One"]);
			stored.CompensationStarted.ShouldBeTrue();

			var saga = new DeclaredStepsSaga(stored, second);
			(await saga.RunAsync()).ShouldBe(SagaStepsOutcome.Compensated);
			await Store(host).SaveAsync(saga.State, CancellationToken.None);
		}

		second.ShouldBe(["undo One"],
			"the second host must run only the undo still owed: not the undo that succeeded, and no forward step");

		await using (var host = NewHost())
		{
			var settled = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
			settled.PendingCompensations.ShouldBeEmpty();
			settled.CompensationStarted.ShouldBeTrue();
		}
	}

	protected async Task UndoInReverseOrder_OnASecondHost_FromTheOrderTheStoreHolds_Core()
	{
		var sagaId = Guid.NewGuid();

		// Host one completes steps one and two and stores them; nothing has failed yet.
		await using (var host = NewHost())
		{
			var saga = new DeclaredStepsSaga(new DeclaredStepsState { SagaId = sagaId }, []) { StopAfterTwo = true };
			(await saga.RunAsync()).ShouldBe(SagaStepsOutcome.Completed);
			await Store(host).SaveAsync(saga.State, CancellationToken.None);
		}

		// Host two runs the third step from what the store holds, and it fails.
		var second = new List<string>();
		await using (var host = NewHost())
		{
			var stored = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
			stored.PendingCompensations.ShouldBe(["One", "Two"]);

			var saga = new DeclaredStepsSaga(stored, second) { FailStep = "Three" };
			(await saga.RunAsync()).ShouldBe(SagaStepsOutcome.Compensated);
		}

		second.ShouldBe(["Three!", "undo Two", "undo One"],
			"the order the steps completed in must survive the store, so that the undos run in its reverse");
	}

	protected async Task StoreEveryCompletedStep_AndOweNoRun_WhenAllStepsSucceed_Core()
	{
		var sagaId = Guid.NewGuid();

		var first = new List<string>();
		await using (var host = NewHost())
		{
			var saga = new DeclaredStepsSaga(new DeclaredStepsState { SagaId = sagaId }, first);
			(await saga.RunAsync()).ShouldBe(SagaStepsOutcome.Completed);
			await Store(host).SaveAsync(saga.State, CancellationToken.None);
		}

		first.ShouldBe(["One", "Two", "Three"]);

		var second = new List<string>();
		await using (var host = NewHost())
		{
			var stored = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
			stored.DeclaredStepsCompleted.ShouldBe(["One", "Two", "Three"]);
			stored.CompensationStarted.ShouldBeFalse();

			(await new DeclaredStepsSaga(stored, second).RunAsync()).ShouldBe(SagaStepsOutcome.Completed);
		}

		second.ShouldBeEmpty("a step the store records as completed is not run again");
	}

	protected async Task RefuseTheSecondHostsSave_WhenTwoHostsResumeOneSaga_Core()
	{
		var sagaId = Guid.NewGuid();

		// Stored: steps one and two completed, the third failed, both undos failed and are owed.
		await using (var host = NewHost())
		{
			var saga = new DeclaredStepsSaga(new DeclaredStepsState { SagaId = sagaId }, []) { FailStep = "Three", FailUndo = "*" };
			_ = await Should.ThrowAsync<AggregateException>(() => saga.RunAsync());
			await Store(host).SaveAsync(saga.State, CancellationToken.None);
		}

		var logA = new List<string>();
		var logB = new List<string>();
		await using var hostA = NewHost();
		await using var hostB = NewHost();

		// Both hosts load the same version before either saves.
		var sagaA = new DeclaredStepsSaga(
			(await Store(hostA).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull(), logA);
		var sagaB = new DeclaredStepsSaga(
			(await Store(hostB).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull(), logB);

		_ = await sagaA.RunAsync();
		_ = await sagaB.RunAsync();

		logA.ShouldBe(["undo Two", "undo One"]);
		logB.ShouldBe(["undo Two", "undo One"], "each host runs the undos in reverse order; running them twice is the at-least-once obligation");

		await Store(hostA).SaveAsync(sagaA.State, CancellationToken.None);
		_ = await Should.ThrowAsync<ConcurrencyException>(
			() => Store(hostB).SaveAsync(sagaB.State, CancellationToken.None));

		// The refused host reloads, as the coordinator's retry does, and finds nothing left to run.
		var retry = new List<string>();
		var reloaded = (await Store(hostB).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
		(await new DeclaredStepsSaga(reloaded, retry).RunAsync()).ShouldBe(SagaStepsOutcome.Compensated);
		retry.ShouldBeEmpty();
	}

	protected async Task CompensateAStepThatRanAndWasNeverRecorded_AfterARestart_Core(bool stoppedBeforeItsEffect)
	{
		var sagaId = Guid.NewGuid();

		// Host one stops for good inside step two. Nothing after step two's start was saved.
		var first = new CoordinatedScript { StopInStep = "Two", StopBeforeEffect = stoppedBeforeItsEffect };
		var firstHost = NewCoordinatedHost(first);
		_ = DeliverAsync(firstHost, sagaId);
		await first.Stopped.Task;
		first.Log.ShouldBe(stoppedBeforeItsEffect ? ["One"] : ["One", "Two"]);

		var left = (await Store(firstHost).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
		left.DeclaredStepStarted.ShouldBe("Two", "the store must already know step two was starting");
		left.DeclaredStepsCompleted.ShouldBe(["One"]);

		// Host two is a different process: the same message is delivered again.
		var second = new CoordinatedScript();
		await using (var host = NewCoordinatedHost(second))
		{
			await DeliverAsync(host, sagaId);
		}

		second.Log.ShouldBe(["undo Two", "undo One"],
			"step two may have done its work, so the restart undoes it with step one and runs no step again");

		await using (var host = NewHost())
		{
			var settled = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
			settled.PendingCompensations.ShouldBeEmpty();
			settled.DeclaredStepStarted.ShouldBeNull();
			settled.CompensationStarted.ShouldBeTrue();
		}
	}

	protected async Task SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation_Core()
	{
		var script = new CoordinatedScript();
		await using var host = NewCoordinatedHost(script);
		var sagaId = Guid.NewGuid();

		await DeliverAsync(host, sagaId);

		script.Log.ShouldBe(["One", "Two", "Three"]);
		var stored = (await Store(host).LoadAsync<DeclaredStepsState>(sagaId, CancellationToken.None)).ShouldNotBeNull();
		stored.Version.ShouldBe(4, "one save before each of the three steps, and the handler's own save");
		stored.CompensationStarted.ShouldBeFalse();
		stored.DeclaredStepStarted.ShouldBeNull();

		// What the saves before the steps cost on this store. Reported, not asserted.
		const int Sagas = 40;
		var withSteps = System.Diagnostics.Stopwatch.StartNew();
		for (var i = 0; i < Sagas; i++)
		{
			await DeliverAsync(host, Guid.NewGuid());
		}

		withSteps.Stop();
		script.RunNoSteps = true;
		var withoutSteps = System.Diagnostics.Stopwatch.StartNew();
		for (var i = 0; i < Sagas; i++)
		{
			await DeliverAsync(host, Guid.NewGuid());
		}

		withoutSteps.Stop();
		var perStep = (withSteps.Elapsed - withoutSteps.Elapsed).TotalMilliseconds / (Sagas * 3);
		TestContext.Current.TestOutputHelper?.WriteLine(
			$"STEP-SAVE-COST {GetType().Name}: {Sagas} sagas of 3 steps {withSteps.Elapsed.TotalMilliseconds:F0} ms "
			+ $"({withSteps.Elapsed.TotalMilliseconds / Sagas:F2} ms each, 4 saves); {Sagas} sagas of 0 steps "
			+ $"{withoutSteps.Elapsed.TotalMilliseconds:F0} ms ({withoutSteps.Elapsed.TotalMilliseconds / Sagas:F2} ms each, 1 save); "
			+ $"{perStep:F2} ms per step");
	}

	private static Task DeliverAsync(ServiceProvider host, Guid sagaId)
	{
		var coordinator = (SagaCoordinator)host.GetRequiredService<ISagaCoordinator>();
		var info = new SagaInfo(typeof(CoordinatedDeclaredStepsSaga), typeof(DeclaredStepsState));
		_ = info.StartsWith<RunDeclaredSteps>();
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.MessageId).Returns("delivery-of-" + sagaId);
		return coordinator.HandleEventInternalAsync<CoordinatedDeclaredStepsSaga, DeclaredStepsState>(
			context, new RunDeclaredSteps { SagaId = sagaId.ToString() }, info, CancellationToken.None);
	}

	// The provider's store behind the real saga coordinator, as a consumer's host composes it.
	private ServiceProvider NewCoordinatedHost(CoordinatedScript script)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(A.Fake<IDispatcher>());
		_ = services.AddSingleton(script);
		ConfigureProvider(services);
		_ = services.AddExcaliburOrchestration();
		return services.BuildServiceProvider();
	}

	private static ISagaStore Store(ServiceProvider host) => host.GetRequiredService<ISagaStore>();

	private ServiceProvider NewHost()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		ConfigureProvider(services);
		return services.BuildServiceProvider();
	}
}

/// <summary>Starts <see cref="CoordinatedDeclaredStepsSaga"/>.</summary>
public sealed class RunDeclaredSteps : ISagaEvent
{
	public required string SagaId { get; init; }

	public string? StepId => null;
}

/// <summary>What one host's saga instances do and what they did.</summary>
public sealed class CoordinatedScript
{
	public List<string> Log { get; } = [];

	/// <summary>The step in which the run stops for good, as a process that died there would.</summary>
	public string? StopInStep { get; init; }

	public bool StopBeforeEffect { get; init; }

	public bool RunNoSteps { get; set; }

	public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// The same three steps, activated and driven by the saga coordinator. Its undos tolerate a step whose
/// work never happened: they take no input from the step.
/// </summary>
internal sealed class CoordinatedDeclaredStepsSaga(DeclaredStepsState state, IDispatcher dispatcher, CoordinatedScript script)
	: SagaBase<DeclaredStepsState>(state, dispatcher, NullLogger.Instance)
{
	public override bool HandlesEvent(object eventMessage) => eventMessage is RunDeclaredSteps;

	public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
	{
		if (!script.RunNoSteps)
		{
			_ = await RunStepsAsync(cancellationToken).ConfigureAwait(false);
		}

		return SagaEventOutcome.Handled;
	}

	protected override void DeclareSteps(SagaStepDeclarations steps)
	{
		steps.Add("One", _ => StepAsync("One"), _ => UndoAsync("One"), TimeSpan.Zero, SagaStepFailureEffect.Unknown);
		steps.Add("Two", _ => StepAsync("Two"), _ => UndoAsync("Two"), TimeSpan.Zero, SagaStepFailureEffect.Unknown);
		steps.Add("Three", _ => StepAsync("Three"), null, TimeSpan.Zero, SagaStepFailureEffect.Unknown);
	}

	private async Task StepAsync(string name)
	{
		if (name == script.StopInStep)
		{
			if (!script.StopBeforeEffect)
			{
				script.Log.Add(name);
			}

			script.Stopped.SetResult();
			await new TaskCompletionSource().Task.ConfigureAwait(false);
		}

		script.Log.Add(name);
	}

	private Task UndoAsync(string name)
	{
		script.Log.Add("undo " + name);
		return Task.CompletedTask;
	}
}

/// <summary>The stored state of <see cref="DeclaredStepsSaga"/>.</summary>
public sealed class DeclaredStepsState : SagaState
{
}

/// <summary>
/// Three steps, the first two with an undo, declared the way the source generator emits them.
/// </summary>
internal sealed class DeclaredStepsSaga(DeclaredStepsState state, List<string> log)
	: SagaBase<DeclaredStepsState>(state, A.Fake<IDispatcher>(), NullLogger.Instance)
{
	public string? FailStep { get; init; }

	/// <summary>The undo that fails, or <c>*</c> for every undo.</summary>
	public string? FailUndo { get; init; }

	/// <summary>Declares only the first two steps, as an earlier event that got that far would leave them.</summary>
	public bool StopAfterTwo { get; init; }

	public Task<SagaStepsOutcome> RunAsync() => RunStepsAsync(CancellationToken.None);

	public override bool HandlesEvent(object eventMessage) => true;

	public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
	{
		_ = await RunStepsAsync(cancellationToken).ConfigureAwait(false);
		return SagaEventOutcome.Handled;
	}

	protected override void DeclareSteps(SagaStepDeclarations steps)
	{
		steps.Add("One", _ => StepAsync("One"), _ => UndoAsync("One"), TimeSpan.Zero, SagaStepFailureEffect.Unknown);
		steps.Add("Two", _ => StepAsync("Two"), _ => UndoAsync("Two"), TimeSpan.Zero, SagaStepFailureEffect.Unknown);
		if (!StopAfterTwo)
		{
			steps.Add("Three", _ => StepAsync("Three"), null, TimeSpan.Zero, SagaStepFailureEffect.Unknown);
		}
	}

	private Task StepAsync(string name)
	{
		if (name == FailStep)
		{
			log.Add(name + "!");
			throw new InvalidOperationException(name + " failed");
		}

		log.Add(name);
		return Task.CompletedTask;
	}

	private Task UndoAsync(string name)
	{
		if (FailUndo == "*" || FailUndo == name)
		{
			throw new InvalidOperationException("undo " + name + " failed");
		}

		log.Add("undo " + name);
		return Task.CompletedTask;
	}
}
