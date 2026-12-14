// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Disposal;

/// <summary>
/// A dispatch whose handler is still suspended when the <see cref="ServiceProvider"/> that produced its
/// scope is disposed fails LOUDLY and never corrupts memory.
/// </summary>
/// <remarks>
/// <para>
/// The contract, stated so this arm has something falsifiable to hold: a dispatcher is NOT required to
/// outlive the provider that produced it. A host that disposes its provider with dispatches in flight has
/// made a mistake, and the framework is entitled to refuse the resumed work. What it is never entitled to
/// do is corrupt memory, because a corrupted heap surfaces somewhere else entirely, in an exception that
/// names a type nobody on this path mentions, and nothing downstream can attribute it.
/// </para>
/// <para>
/// So the acceptable outcomes are LOUD: the dispatch completes, it faults cleanly, it is cancelled, or it
/// throws <see cref="ObjectDisposedException"/>. Any other exception type is the finding, and the shape
/// this arm exists to detect is a cross-type cast failure between objects that share no relationship with
/// each other or with this path -- the signature of one object's memory being read as another's.
/// </para>
/// <para>
/// A consumer reaches this arrangement through graceful shutdown: a host stops, disposes its provider, and
/// whatever was mid-dispatch resumes afterwards. That is why the cycle is repeated rather than run once --
/// a single pass exercises one allocation layout, and the aliasing this guards against is only reachable
/// when a later cycle's objects land where an earlier cycle's did.
/// </para>
/// <para>
/// MEASURED SCOPE, so no later reader inherits a stronger claim than this arm earns. Mutant planted and
/// run: disabling BOTH loud catches below (the <see cref="ObjectDisposedException"/> arm and the
/// disposed-message <see cref="InvalidOperationException"/> arm, via a non-constant false filter, so any
/// such throw would fall through to the general catch and be reported UNSOUND) left both arms GREEN over
/// 400 dispatches. So those two catches are NEVER REACHED here: the resumed dispatch completes rather than
/// being refused, because the pipeline captured what it needed before parking. What this arm therefore
/// establishes is NARROW -- that no unexpected exception type, and in particular no cross-type cast
/// failure, arises across 50 x 8 disposals-under-flight. It does NOT establish that the resumed
/// continuation never READS disposed container state; disposing a ServiceProvider does not clear its
/// call-site cache, so a post-disposal resolution can succeed and would be invisible to this arm.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ADispatchStillInFlightWhenItsProviderIsDisposedShould
{
	private const int Cycles = 50;
	private const int InFlightPerCycle = 8;

	[Fact]
	public async Task FailLoudlyRatherThanCorruptMemoryWhenTheProviderIsDisposedUnderIt()
	{
		for (var cycle = 0; cycle < Cycles; cycle++)
		{
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var observations = new List<Task<string>>(InFlightPerCycle);

			var provider = BuildProvider();
			var scope = provider.CreateScope();
			var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

			for (var i = 0; i < InFlightPerCycle; i++)
			{
				// Started, not awaited: each one runs into its handler and parks on the shared gate.
				observations.Add(Observe(dispatcher, gate.Task, scope.ServiceProvider));
			}

			// The provider goes away while every continuation above is still parked.
			scope.Dispose();
			provider.Dispose();
			gate.SetResult();

			var outcomes = await Task.WhenAll(observations).ConfigureAwait(false);
			foreach (var outcome in outcomes)
			{
				outcome.ShouldNotStartWith(
					Unsound,
					Case.Sensitive,
					$"cycle {cycle}: a dispatch resuming after its provider was disposed must fail loudly, and this one did not -- {outcome}");
			}
		}
	}

	[Fact]
	public async Task StillCompleteTheSameArrangementWhenTheProviderIsNotDisposed()
	{
		// LIVENESS. The arm above is satisfied by every loud outcome, so a framework that refused this
		// arrangement unconditionally would also satisfy it. The identical interleaving, minus the
		// disposal, must run to completion -- otherwise the first arm is passing on a dead path.
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var observations = new List<Task<string>>(InFlightPerCycle);

		using var provider = BuildProvider();
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

		for (var i = 0; i < InFlightPerCycle; i++)
		{
			observations.Add(Observe(dispatcher, gate.Task, scope.ServiceProvider));
		}

		gate.SetResult();

		var outcomes = await Task.WhenAll(observations).ConfigureAwait(false);
		foreach (var outcome in outcomes)
		{
			outcome.ShouldBe(Completed, "an undisturbed dispatch must still complete");
		}
	}

	private const string Completed = "completed";
	private const string Unsound = "UNSOUND";

	private static ServiceProvider BuildProvider()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, string?, ParkingHandler>(ServiceLifetime.Transient);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, string?>));
		return services.BuildServiceProvider();
	}

	private static async Task<string> Observe(IDispatcher dispatcher, Task gate, IServiceProvider scoped)
	{
		try
		{
			var result = await dispatcher.DispatchAsync<Probe, string?>(
				new Probe(gate),
				new MessageContext { RequestServices = scoped },
				CancellationToken.None).ConfigureAwait(false);
			return result.Succeeded ? Completed : "faulted-cleanly";
		}
		catch (ObjectDisposedException)
		{
			// The contract's own remedy: refused, and the host can tell why.
			return "refused-loudly";
		}
		catch (OperationCanceledException)
		{
			return "cancelled";
		}
		catch (InvalidOperationException disposed) when (disposed.Message.Contains("disposed", StringComparison.OrdinalIgnoreCase))
		{
			// The DI container words some post-disposal resolution failures this way. Still loud.
			return "refused-loudly";
		}
		catch (Exception unexpected)
		{
			return $"{Unsound}: {unexpected.GetType().FullName}: {unexpected.Message}";
		}
	}

	internal sealed class Probe(Task gate) : IDispatchAction<string?>
	{
		internal Task Gate { get; } = gate;
	}

	internal sealed class ParkingHandler : IActionHandler<Probe, string?>
	{
		public async ValueTask<string?> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken)
		{
			await action.Gate.ConfigureAwait(false);
			return "parked";
		}
	}
}
