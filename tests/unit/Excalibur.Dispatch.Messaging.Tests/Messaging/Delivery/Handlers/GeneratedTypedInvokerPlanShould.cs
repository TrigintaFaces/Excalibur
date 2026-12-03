// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>
/// The local bus builds a handler's dispatch plan from the source-generated typed invoker whenever one is
/// registered for that exact (message, handler) pair. That lookup precedes the runtime-code-generation
/// decision, so it is the same code path under JIT and under Native AOT, where the alternative is the
/// untyped invoker. Each arm registers a SENTINEL invoker for its pair: the sentinel runs only if the bus
/// consumed the generated table instead of building its own plan.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class GeneratedTypedInvokerPlanShould
{
	[Fact]
	public async Task UseTheGeneratedInvokerForAnActionWithAResponse()
	{
		PrecompiledDirectDispatchRegistry.RegisterTypedInvoker(
			typeof(SentinelQuery),
			typeof(SentinelQueryHandler),
			new SentinelTemplate(7));
		using var provider = Build(services => services.AddTransient<IActionHandler<SentinelQuery, int>, SentinelQueryHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<SentinelQuery, int>(
			new SentinelQuery(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(7, "the bus built its own plan instead of using the generated invoker");
	}

	[Fact]
	public async Task UseTheGeneratedInvokerForAScopedActionWithAResponse()
	{
		// A handler resolved from a DI scope takes a different path through the bus; it must use the generated
		// typed invoker too, not fall back to the untyped invoker.
		PrecompiledDirectDispatchRegistry.RegisterTypedInvoker(
			typeof(ScopedSentinelQuery),
			typeof(ScopedSentinelQueryHandler),
			new SentinelTemplate(9));
		using var provider = Build(services =>
		{
			_ = services.AddScoped<ScopedDependency>();
			_ = services.AddScoped<IActionHandler<ScopedSentinelQuery, int>, ScopedSentinelQueryHandler>();
		});
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<ScopedSentinelQuery, int>(
			new ScopedSentinelQuery(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(9, "the scoped path did not use the generated invoker");
	}

	[Fact]
	public async Task UseTheGeneratedInvokerForAnActionWithoutAResponse()
	{
		var ran = 0;
		PrecompiledDirectDispatchRegistry.RegisterTypedInvoker(
			typeof(SentinelCommand),
			typeof(SentinelCommandHandler),
			new LocalMessageBus.DirectActionNoResponseAsyncInvoker((_, _, _, _, _) =>
			{
				_ = Interlocked.Increment(ref ran);
				return ValueTask.CompletedTask;
			}));
		using var provider = Build(services => services.AddTransient<IActionHandler<SentinelCommand>, SentinelCommandHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync(new SentinelCommand(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		ran.ShouldBe(1, "the bus built its own plan instead of using the generated invoker");
		SentinelCommandHandler.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task UseTheGeneratedInvokerForAnEventHandler()
	{
		var ran = 0;
		PrecompiledDirectDispatchRegistry.RegisterTypedInvoker(
			typeof(SentinelEvent),
			typeof(SentinelEventHandler),
			new LocalMessageBus.EventHandlerAsyncInvoker((_, _, _, _, _) =>
			{
				_ = Interlocked.Increment(ref ran);
				return ValueTask.CompletedTask;
			}));
		using var provider = Build(services => services.AddTransient<IEventHandler<SentinelEvent>, SentinelEventHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync(new SentinelEvent(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		ran.ShouldBe(1, "the bus built its own plan instead of using the generated invoker");
		SentinelEventHandler.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task IgnoreAGeneratedInvokerRegisteredForADifferentHandlerOfTheSameMessage()
	{
		// Liveness partner: the table is keyed on the PAIR. A consumer who replaces the handler the generator
		// saw keeps their own handler; the generated entry for the original handler must not hijack dispatch.
		PrecompiledDirectDispatchRegistry.RegisterTypedInvoker(
			typeof(ReplacedQuery),
			typeof(GeneratedSeenHandler),
			new SentinelTemplate(-1));
		using var provider = Build(services => services.AddTransient<IActionHandler<ReplacedQuery, int>, ReplacementHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<ReplacedQuery, int>(
			new ReplacedQuery(), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task DispatchThroughTheInvokerThePublicGeneratedRegistrationBuilds()
	{
		// What the generator emits is the public generic call; it must build an invoker that reaches the handler.
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<RegisteredQuery, RegisteredQueryHandler, int>();
		PrecompiledDirectDispatchRegistry.TryGetTypedInvoker<TypedActionTemplate>(
			typeof(RegisteredQuery), typeof(RegisteredQueryHandler), out _).ShouldBeTrue();
		using var provider = Build(services => services.AddTransient<IActionHandler<RegisteredQuery, int>, RegisteredQueryHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<RegisteredQuery, int>(
			new RegisteredQuery(), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(42);
	}

	// A registered typed invoker whose untyped and typed halves both answer a fixed value without running a handler.
	private sealed class SentinelTemplate(int value) : TypedActionTemplate
	{
		internal override LocalMessageBus.DirectActionWithResponseAsyncInvoker UntypedInvoker =>
			(_, _, _, _, _) => new ValueTask<object?>(value);

		internal override HandlerSlot CreateSlot(
			IReadOnlyList<DispatchBehaviorRegistration> behaviors,
			LocalMessageBus bus,
			IServiceProvider services) => new HandlerSlot<int>((_, _, _, _, _) => new ValueTask<int>(value));
	}

	private static ServiceProvider Build(Action<IServiceCollection> register)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		register(services);
		_ = services.AddDispatch();
		return services.BuildServiceProvider();
	}

	internal sealed class SentinelQuery : IDispatchAction<int>;

	internal sealed class SentinelQueryHandler : IActionHandler<SentinelQuery, int>
	{
		public ValueTask<int> HandleAsync(SentinelQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}

	internal sealed class ScopedSentinelQuery : IDispatchAction<int>;

	internal sealed class ScopedDependency;

	internal sealed class ScopedSentinelQueryHandler(ScopedDependency dependency) : IActionHandler<ScopedSentinelQuery, int>
	{
		public ValueTask<int> HandleAsync(ScopedSentinelQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(dependency is null ? -1 : 42);
	}

	internal sealed class SentinelCommand : IDispatchAction;

	internal sealed class SentinelCommandHandler : IActionHandler<SentinelCommand>
	{
		public static int Calls;

		public ValueTask HandleAsync(SentinelCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Calls);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class SentinelEvent : IDispatchEvent;

	internal sealed class SentinelEventHandler : IEventHandler<SentinelEvent>
	{
		public static int Calls;

		public ValueTask HandleAsync(SentinelEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Calls);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class ReplacedQuery : IDispatchAction<int>;

	internal sealed class GeneratedSeenHandler : IActionHandler<ReplacedQuery, int>
	{
		public ValueTask<int> HandleAsync(ReplacedQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(-1);
	}

	internal sealed class ReplacementHandler : IActionHandler<ReplacedQuery, int>
	{
		public ValueTask<int> HandleAsync(ReplacedQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}

	internal sealed class RegisteredQuery : IDispatchAction<int>;

	internal sealed class RegisteredQueryHandler : IActionHandler<RegisteredQuery, int>
	{
		public ValueTask<int> HandleAsync(RegisteredQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}
}
