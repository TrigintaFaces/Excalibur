// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// Two dispatches that overlap inside one service scope never read each other's message context through a
/// handler the framework writes that context into.
/// </summary>
/// <remarks>
/// <para>
/// A handler with a settable <see cref="IMessageContext"/> property has the context written into the
/// instance before each call. Registered <c>Scoped</c>, one instance serves every dispatch in the scope, so
/// two dispatches that overlap — <c>Task.WhenAll</c> inside one request — share the cell the context is
/// written to.
/// </para>
/// <para>
/// The property under test is what the handler OBSERVES, not how the framework prevents the sharing. Either
/// outcome is acceptable: the registration is refused, or each dispatch reads its own context. What is not
/// acceptable is the first dispatch resuming and reading the second one's context.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class AScopedContextReceivingHandlerIsNotSharedAcrossDispatchesShould
{
	[Fact]
	public async Task NeverLetOneDispatchReadAnothersContext()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, string?, ContextReadingHandler>(ServiceLifetime.Scoped);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, string?>));

		string? firstObserved;
		try
		{
			using var provider = services.BuildServiceProvider();
			using var scope = provider.CreateScope();
			var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

			var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var firstContext = new MessageContext { CorrelationId = "first", RequestServices = scope.ServiceProvider };
			var secondContext = new MessageContext { CorrelationId = "second", RequestServices = scope.ServiceProvider };

			// The first dispatch enters its handler and parks. The second runs to completion in the same
			// scope while the first is parked. Then the first resumes and reads its context.
			var first = dispatcher.DispatchAsync<Probe, string?>(new Probe(firstGate.Task), firstContext, CancellationToken.None);
			var second = await dispatcher
				.DispatchAsync<Probe, string?>(new Probe(Task.CompletedTask), secondContext, CancellationToken.None)
				.ConfigureAwait(false);

			second.Succeeded.ShouldBeTrue();
			second.ReturnValue.ShouldBe("second", "liveness: an unobstructed dispatch reads its own context");

			firstGate.SetResult();
			var firstResult = await first.ConfigureAwait(false);
			firstResult.Succeeded.ShouldBeTrue();
			firstObserved = firstResult.ReturnValue;
		}
		catch (InvalidOperationException refusal) when (refusal.Message.Contains("context", StringComparison.OrdinalIgnoreCase))
		{
			// Refusing the registration is a sound way to keep the property; nothing was shared.
			return;
		}

		firstObserved.ShouldBe(
			"first",
			"the first dispatch resumed and read a context that is not its own");
	}

	[Fact]
	public async Task StillGiveATransientHandlerItsOwnContextInTheSameInterleaving()
	{
		// LIVENESS. Refusing every context-receiving handler would also keep the property above. The same
		// overlap, with the lifetime the refusal recommends, must run and each dispatch must read its own.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, string?, ContextReadingHandler>(ServiceLifetime.Transient);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, string?>));

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

		var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var firstContext = new MessageContext { CorrelationId = "first", RequestServices = scope.ServiceProvider };
		var secondContext = new MessageContext { CorrelationId = "second", RequestServices = scope.ServiceProvider };

		var first = dispatcher.DispatchAsync<Probe, string?>(new Probe(firstGate.Task), firstContext, CancellationToken.None);
		var second = await dispatcher
			.DispatchAsync<Probe, string?>(new Probe(Task.CompletedTask), secondContext, CancellationToken.None)
			.ConfigureAwait(false);

		firstGate.SetResult();
		var firstResult = await first.ConfigureAwait(false);

		second.ReturnValue.ShouldBe("second");
		firstResult.Succeeded.ShouldBeTrue();
		firstResult.ReturnValue.ShouldBe("first");
	}

	[Fact]
	public async Task RefuseTheScopedRegistrationWhenTheHandlerIndexIsBuilt()
	{
		// Pins WHICH of the two acceptable outcomes the framework chose, so a later change from refusing to
		// isolating (or back) is a deliberate edit to this arm rather than something the first arm absorbs.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, string?, ContextReadingHandler>(ServiceLifetime.Scoped);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, string?>));

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		// The refusal runs when the handler index is first built, which is at start-up or on the first use
		// of the dispatcher, whichever comes first. Both are inside the lambda so this arm does not pin
		// which.
		var refusal = await Should.ThrowAsync<InvalidOperationException>(async () =>
		{
			var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
			_ = await dispatcher.DispatchAsync<Probe, string?>(
				new Probe(Task.CompletedTask),
				new MessageContext { RequestServices = scope.ServiceProvider },
				CancellationToken.None).ConfigureAwait(false);
		}).ConfigureAwait(false);

		refusal.Message.ShouldContain(nameof(ContextReadingHandler));
		refusal.Message.ShouldContain("Transient");
	}

	internal sealed class Probe(Task gate) : IDispatchAction<string?>
	{
		internal Task Gate { get; } = gate;
	}

	internal sealed class ContextReadingHandler : IActionHandler<Probe, string?>
	{
		public IMessageContext? Context { get; set; }

		public async ValueTask<string?> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken)
		{
			await action.Gate.ConfigureAwait(false);
			return Context?.CorrelationId;
		}
	}
}
