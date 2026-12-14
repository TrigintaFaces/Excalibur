// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A private nested handler is an ordinary thing to declare for a handler used in one place, and the
/// framework cannot generate an invoker for one: generated code is a separate file in the same assembly,
/// and C# gives it no way to name a type that is private to another type. So the question is not whether
/// the generator can be made to emit it — emitting it is the CS0122 the registration emitters used to
/// produce — but whether the consumer has a working route. These arms prove the route the runtime
/// diagnostic names, and that the diagnostic is accurate.
/// </summary>
/// <remarks>
/// <para>
/// The missing-invoker exception text names three remedies: make the handler type accessible, call
/// <c>HandlerInvokerRegistry.RegisterInvoker</c> from a scope where both types are visible, or implement
/// <see cref="IInvocableHandler" />. It is consumer-facing and unusually specific, so it is worth
/// something that fails when one of those stops being true.
/// </para>
/// <para>
/// The third is the interesting one, because it is the only remedy that keeps the handler private AND
/// needs no per-handler wiring: <see cref="IInvocableHandler" /> is public and has a single method taking
/// <see cref="IDispatchMessage" />, so a private nested type can implement it and the bus invokes it
/// through the interface without ever naming the concrete type.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class PrivateNestedHandlerShould
{
	[Fact]
	public async Task BeDispatchableWhenItImplementsIInvocableHandler()
	{
		// SAFETY, and the property that matters to a consumer: the host STARTS and the message is
		// handled. Building the provider and resolving the bus is where a missing invoker throws --
		// validation runs in LocalMessageBus's constructor -- so resolving it at all is half the arm.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static dispatch =>
			dispatch.Services.AddTransient<IActionHandler<ProbeCommand>, InvocableProbeHandler>());

		await using var provider = services.BuildServiceProvider();

		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var result = await dispatcher.DispatchAsync(new ProbeCommand(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue(
			$"a private nested handler implementing IInvocableHandler must be dispatchable: {result.ErrorMessage}");
		InvocableProbeHandler.Handled.ShouldBe(
			1,
			"the handler must actually run, not merely be accepted by validation");
	}

	[Fact]
	public void RefuseAPrivateNestedHandlerThatImplementsNeitherRouteAndNameEveryRemedyThatWorks()
	{
		// LIVENESS for the arm above, and the arm that keeps the diagnostic honest. Without it, making
		// everything pass would satisfy the first arm while leaving a consumer no way to learn why their
		// handler was never invoked.
		//
		// This refusal is CORRECT rather than a defect: there is no mechanism by which generated code can
		// name a type that is private to another type, so loud at startup is the best available outcome.
		// The sibling defect -- the registration emitters NAMING such a type and failing the consumer's
		// build with CS0122 -- is what was fixed; this is the other direction, and it is working as
		// intended.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static dispatch =>
			dispatch.Services.AddTransient<IActionHandler<UnreachableCommand>, UnreachableProbeHandler>());

		using var provider = services.BuildServiceProvider();

		var refused = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IDispatcher>());

		// Each remedy is asserted by name, and each is verified elsewhere to work: "accessible" is the
		// ordinary path, RegisterInvoker is reachable from inside the containing type, and
		// IInvocableHandler is proven by the arm above. A message naming a remedy that does not work is
		// worse than a vague one.
		refused.Message.ShouldContain("No compiled invoker registered");
		refused.Message.ShouldContain("private nested class");
		refused.Message.ShouldContain("making the handler type accessible");
		refused.Message.ShouldContain("RegisterInvoker");
		refused.Message.ShouldContain("IInvocableHandler");
	}

	private sealed record ProbeCommand : IDispatchAction;

	private sealed record UnreachableCommand : IDispatchAction;

	/// <summary>
	///     Private and nested, so the generator cannot name it, and invocable, so it does not need to be
	///     named. This is the shape a consumer is told to write.
	/// </summary>
	private sealed class InvocableProbeHandler : IActionHandler<ProbeCommand>, IInvocableHandler
	{
		public static int Handled { get; private set; }

		public ValueTask HandleAsync(ProbeCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			Handled++;
			return ValueTask.CompletedTask;
		}

		public async ValueTask<object?> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			CancellationToken cancellationToken)
		{
			if (message is not ProbeCommand action)
			{
				throw new InvalidOperationException($"'{message.GetType()}' is not handled by this handler.");
			}

			await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
			return null;
		}
	}

	/// <summary>
	///     Private, nested, and implementing neither escape route — the shape that must be refused loudly.
	/// </summary>
	private sealed class UnreachableProbeHandler : IActionHandler<UnreachableCommand>
	{
		public ValueTask HandleAsync(
			UnreachableCommand action,
			IMessageContext context,
			CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}
}
