// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>Complete canonical records drive generated and manually replaced dispatch plans on every path.</summary>
[Collection("HandlerInvokerRegistry")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Invocation")]
public sealed class GeneratedTypedInvokerPlanShould
{
	[Fact]
	public async Task UseTheCompleteManualReplacementForATypedAction()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<SentinelQuery, SentinelQueryHandler, int>();
		HandlerInvokerRegistry.RegisterInvoker<SentinelQueryHandler, SentinelQuery, int>(static (_, _, _, _) => new ValueTask<int>(7));
		using var provider = Build(services => services.AddTransient<IActionHandler<SentinelQuery, int>, SentinelQueryHandler>());
		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<SentinelQuery, int>(new(), new MessageContext(), CancellationToken.None);
		result.ReturnValue.ShouldBe(7);
	}

	[Fact]
	public async Task UseTheCompleteManualReplacementInsideAScope()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ScopedSentinelQuery, ScopedSentinelQueryHandler, int>();
		HandlerInvokerRegistry.RegisterInvoker<ScopedSentinelQueryHandler, ScopedSentinelQuery, int>(static (_, _, _, _) => new ValueTask<int>(9));
		using var provider = Build(services =>
		{
			services.AddScoped<ScopedDependency>();
			services.AddScoped<IActionHandler<ScopedSentinelQuery, int>, ScopedSentinelQueryHandler>();
		});
		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<ScopedSentinelQuery, int>(new(), new MessageContext(), CancellationToken.None);
		result.ReturnValue.ShouldBe(9);
	}

	[Fact]
	public async Task UseTheCompleteManualCommandRecord()
	{
		var calls = 0;
		HandlerInvokerRegistry.RegisterInvoker<SentinelCommandHandler, SentinelCommand>((_, _, _, _) =>
		{
			Interlocked.Increment(ref calls);
			return ValueTask.CompletedTask;
		});
		using var provider = Build(services => services.AddTransient<IActionHandler<SentinelCommand>, SentinelCommandHandler>());
		(await provider.GetRequiredService<IDispatcher>().DispatchAsync(new SentinelCommand(), new MessageContext(), CancellationToken.None)).Succeeded.ShouldBeTrue();
		calls.ShouldBe(1);
		SentinelCommandHandler.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task UseTheCompleteManualEventRecord()
	{
		var calls = 0;
		HandlerInvokerRegistry.RegisterInvoker<SentinelEventHandler, SentinelEvent>((_, _, _, _) =>
		{
			Interlocked.Increment(ref calls);
			return ValueTask.CompletedTask;
		});
		using var provider = Build(services => services.AddTransient<IEventHandler<SentinelEvent>, SentinelEventHandler>());
		(await provider.GetRequiredService<IDispatcher>().DispatchAsync(new SentinelEvent(), new MessageContext(), CancellationToken.None)).Succeeded.ShouldBeTrue();
		calls.ShouldBe(1);
		SentinelEventHandler.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task SelectTheExplicitHandlerCompositionKey()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ReplacedQuery, GeneratedSeenHandler, int>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ReplacedQuery, ReplacementHandler, int>();
		using var provider = Build(services => services.AddTransient<IActionHandler<ReplacedQuery, int>, ReplacementHandler>());
		(await provider.GetRequiredService<IDispatcher>().DispatchAsync<ReplacedQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task DispatchThroughTheCompletePublicGeneratedRegistration()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<RegisteredQuery, RegisteredQueryHandler, int>();
		var record = HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(RegisteredQueryHandler), typeof(RegisteredQuery))).Read();
		record.TypedPlan.ShouldBeOfType<TypedActionInvoker<int>>();
		record.Results.ResponseType.ShouldBe(typeof(int));
		using var provider = Build(services => services.AddTransient<IActionHandler<RegisteredQuery, int>, RegisteredQueryHandler>());
		(await provider.GetRequiredService<IDispatcher>().DispatchAsync<RegisteredQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task RefreshARetainedDispatcherSlotAfterRegistryReset()
	{
		HandlerInvokerRegistry.RegisterInvoker<ResetHandler, ResetQuery, int>(static (_, _, _, _) => new ValueTask<int>(1));
		using var provider = Build(services => services.AddTransient<IActionHandler<ResetQuery, int>, ResetHandler>());
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		(await dispatcher.DispatchAsync<ResetQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(1);
		HandlerInvokerRegistry.ClearCache();
		HandlerInvokerRegistry.RegisterInvoker<ResetHandler, ResetQuery, int>(static (_, _, _, _) => new ValueTask<int>(2));
		(await dispatcher.DispatchAsync<ResetQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(2);
	}

	internal sealed class ResetQuery : IDispatchAction<int>;
	internal sealed class ResetHandler : IActionHandler<ResetQuery, int>
	{
		public ValueTask<int> HandleAsync(ResetQuery message, IMessageContext context, CancellationToken token) => new(-1);
	}

	private static ServiceProvider Build(Action<IServiceCollection> register)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		register(services);
		_ = services.AddDispatch(static _ => { });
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
