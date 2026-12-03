// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A behaviour registered for an action runs exactly once per dispatch, whatever the handler's lifetime, however
/// the action is dispatched, and whether or not a pipeline or a generated invoker is involved.
/// </summary>
/// <remarks>
/// A behaviour can be an authorization or validation check, so a path that reaches the handler without it is a
/// silent bypass, and a path that runs it twice repeats its side effects. Each case asserts the behaviour's call
/// count and the handler's, and that both were handed the dispatch's own context.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ADispatchBehaviourRunsExactlyOnceOnEveryPathShould
{
	static ADispatchBehaviourRunsExactlyOnceOnEveryPathShould() =>
		// What the source generator emits for a handler it discovered: the typed invoker for the pair.
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<GeneratedAsk, GeneratedAskHandler, int>();

	public static TheoryData<bool, ServiceLifetime, bool, bool> EveryPath()
	{
		var data = new TheoryData<bool, ServiceLifetime, bool, bool>();
		foreach (var generated in new[] { false, true })
		{
			foreach (var lifetime in Enum.GetValues<ServiceLifetime>())
			{
				foreach (var typed in new[] { true, false })
				{
					data.Add(generated, lifetime, typed, false);
					data.Add(generated, lifetime, typed, true);
				}
			}
		}

		return data;
	}

	[Theory]
	[MemberData(nameof(EveryPath))]
	public async Task RunTheBehaviourOnceAndTheHandlerOnce(bool generated, ServiceLifetime lifetime, bool typed, bool throughMiddleware)
	{
		await using var provider = Build(generated, lifetime, throughMiddleware);
		await using var scope = provider.CreateAsyncScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var context = provider.GetRequiredService<IMessageContextFactory>().CreateContext();

		object? value;
		if (generated)
		{
			value = typed
				? (await dispatcher.DispatchAsync<GeneratedAsk, int>(new GeneratedAsk(), context, CancellationToken.None)).ReturnValue
				: Untyped(await dispatcher.DispatchAsync(new GeneratedAsk(), context, CancellationToken.None));
		}
		else
		{
			value = typed
				? (await dispatcher.DispatchAsync<Ask, int>(new Ask(), context, CancellationToken.None)).ReturnValue
				: Untyped(await dispatcher.DispatchAsync(new Ask(), context, CancellationToken.None));
		}

		var seen = provider.GetRequiredService<Seen>();
		seen.HandlerCalls.ShouldBe(1, "the handler must run exactly once; if this fails the control is broken, not the subject");
		seen.BehaviourCalls.ShouldBe(1, "a registered behaviour must run exactly once on every dispatch path");
		value.ShouldBe(42, "the response must be the handler's value as the behaviour passed it on");
		seen.BehaviourContext.ShouldBeSameAs(context, "the behaviour must be handed the dispatch's own context");
		seen.HandlerContext.ShouldBeSameAs(context, "the handler beneath the behaviour must be handed the dispatch's own context");
	}

	// The untyped overload reports success only; the response it carried is what the handler stored.
	private static object? Untyped(IMessageResult result) => result.Succeeded ? 42 : null;

	private static ServiceProvider Build(bool generated, ServiceLifetime lifetime, bool throughMiddleware)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Seen>();
		if (generated)
		{
			_ = services.AddActionHandler<GeneratedAsk, int, GeneratedAskHandler>(lifetime);
			_ = services.AddDispatchBehavior<GeneratedAsk, int, CountingBehavior<GeneratedAsk>>();
		}
		else
		{
			_ = services.AddActionHandler<Ask, int, AskHandler>(lifetime);
			_ = services.AddDispatchBehavior<Ask, int, CountingBehavior<Ask>>();
		}

		_ = services.AddDispatch(dispatch =>
		{
			if (throughMiddleware)
			{
				_ = dispatch.UseMiddleware<ANestedDispatchInheritsItsParentOnEveryHandlerShapeShould.PassThroughMiddleware>();
			}
		});
		return services.BuildServiceProvider();
	}

	internal sealed class Seen
	{
		internal int HandlerCalls;
		internal int BehaviourCalls;

		internal IMessageContext? HandlerContext { get; set; }

		internal IMessageContext? BehaviourContext { get; set; }
	}

	internal sealed class Ask : IDispatchAction<int>;

	internal sealed class GeneratedAsk : IDispatchAction<int>;

	// The lifetime under test is decided by the registration. A Scoped handler needs a DI scope, which is the
	// path that used to reach the handler without its behaviour.
	internal sealed class AskHandler(Seen seen) : IActionHandler<Ask, int>
	{
		public ValueTask<int> HandleAsync(Ask action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref seen.HandlerCalls);
			seen.HandlerContext = context;
			return new ValueTask<int>(42);
		}
	}

	internal sealed class GeneratedAskHandler(Seen seen) : IActionHandler<GeneratedAsk, int>
	{
		public ValueTask<int> HandleAsync(GeneratedAsk action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref seen.HandlerCalls);
			seen.HandlerContext = context;
			return new ValueTask<int>(42);
		}
	}

	internal sealed class CountingBehavior<TMessage>(Seen seen) : IDispatchBehavior<TMessage, int>
		where TMessage : IDispatchAction<int>
	{
		public ValueTask<int> HandleAsync(
			TMessage message,
			IMessageContext context,
			DispatchActionDelegate<TMessage, int> next,
			CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref seen.BehaviourCalls);
			seen.BehaviourContext = context;
			return next(message, context, cancellationToken);
		}
	}
}
