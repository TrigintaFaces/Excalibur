// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class InvocationStartupContractShould
{
	[Fact]
	public void RefuseMissingPlanAtOrdinaryBusResolutionBeforeHandlerConstruction()
	{
		var calls = new Calls();
		var services = Services(calls);
		using var provider = services.BuildServiceProvider();
		var exception = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<LocalMessageBus>());
		exception.Message.ShouldContain(nameof(UncompiledHandler));
		exception.Message.ShouldContain(nameof(UncompiledAction));
		calls.Constructions.ShouldBe(0);
		calls.Handles.ShouldBe(0);
	}

	[Fact]
	public void InspectRegistryWithoutResolvingOpaqueInvokerOrHandlerFactory()
	{
		var calls = new Calls();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		services.Replace(ServiceDescriptor.Singleton<IHandlerInvoker>(_ =>
		{
			calls.InvokerFactories++;
			return new CustomInvoker();
		}));
		_ = services.AddTransient<IActionHandler<UncompiledAction>>(_ =>
		{
			calls.HandlerFactories++;
			return new UncompiledHandler(calls);
		});
		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IHandlerRegistry>().GetAll().ShouldNotBeEmpty();
		calls.InvokerFactories.ShouldBe(0);
		calls.HandlerFactories.ShouldBe(0);
		_ = provider.GetRequiredService<LocalMessageBus>();
		calls.InvokerFactories.ShouldBe(1); // Ordinary dependency resolution, never classification probing.
		calls.HandlerFactories.ShouldBe(0);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ClassifyTheActualProviderInvokerAfterCollectionReuse(bool frameworkFirst)
	{
		var calls = new Calls();
		var services = Services(calls);
		SelectInvoker(services, frameworkFirst);
		using var first = services.BuildServiceProvider();
		SelectInvoker(services, !frameworkFirst);
		using var second = services.BuildServiceProvider();
		var framework = frameworkFirst ? first : second;
		var custom = frameworkFirst ? second : first;
		_ = Should.Throw<InvalidOperationException>(() => framework.GetRequiredService<LocalMessageBus>());
		calls.Constructions.ShouldBe(0);
		var dispatcher = custom.GetRequiredService<IDispatcher>();
		calls.Constructions.ShouldBe(0);
		var result = await dispatcher.DispatchAsync(new UncompiledAction(), new MessageContext(), CancellationToken.None);
		result.Succeeded.ShouldBeTrue();
		calls.Handles.ShouldBe(1);
		calls.Constructions.ShouldBe(1);
	}

	[Fact]
	public async Task TypedRegistrationPublishesCompiledPlanAndPreservesManualReplacement()
	{
		HandlerInvokerRegistry.RegisterInvoker<TypedHandler, TypedAction, int>(
			static (_, _, _, _) => Task.FromResult(73));
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<TypedAction, int, TypedHandler>();
		using var provider = services.BuildServiceProvider();
		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync<TypedAction, int>(new TypedAction(), new MessageContext(), CancellationToken.None);
		result.ReturnValue.ShouldBe(73);
	}

	private static ServiceCollection Services(Calls calls)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddSingleton(calls);
		// Interface-only registration keeps this ownership test independent of the existing concrete
		// singleton probe, which resolves a transient handler twice before its first real invocation.
		_ = services.AddTransient<IActionHandler<UncompiledAction>, UncompiledHandler>();
		return services;
	}

	private static void SelectInvoker(IServiceCollection services, bool framework) =>
		services.Replace(framework
			? ServiceDescriptor.Singleton<IHandlerInvoker, HandlerInvokerAot>()
			: ServiceDescriptor.Singleton<IHandlerInvoker, CustomInvoker>());

	private sealed class Calls
	{
		internal int Constructions;
		internal int Handles;
		internal int HandlerFactories;
		internal int InvokerFactories;
	}

	private sealed class UncompiledAction : IDispatchAction;
	private sealed class UncompiledHandler : IActionHandler<UncompiledAction>
	{
		private readonly Calls _calls;
		public UncompiledHandler(Calls calls)
		{
			_calls = calls;
			calls.Constructions++;
		}
		public ValueTask HandleAsync(UncompiledAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			_calls.Handles++;
			return ValueTask.CompletedTask;
		}
	}

	private sealed class CustomInvoker : IHandlerInvoker
	{
		public CustomInvoker() { }
		public async Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		{
			await ((UncompiledHandler)handler).HandleAsync((UncompiledAction)message, context, cancellationToken);
			return null;
		}
	}

	private sealed class TypedAction : IDispatchAction<int>;
	private sealed class TypedHandler : IActionHandler<TypedAction, int>
	{
		public TypedHandler() { }
		public ValueTask<int> HandleAsync(TypedAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(-1);
	}
}
