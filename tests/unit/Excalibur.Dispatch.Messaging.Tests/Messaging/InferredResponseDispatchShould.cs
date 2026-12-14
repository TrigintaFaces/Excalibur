// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// The inferred-response overloads dispatch with the action's interface as the message type, with no
/// closed generic built at run time. These arms run them through the real registration path, statically
/// typed as the interface exactly as a caller holding an action from another assembly would, and check that
/// the handler for the RUNTIME type is reached and its response comes back typed.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class InferredResponseDispatchShould
{
	[Fact]
	public async Task ReturnTheHandlersValueTypeResponseWithoutAContext()
	{
		using var provider = Build();
		IDispatchAction<int> action = new Answer();

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(action, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task ReturnTheHandlersReferenceResponseWithAnExplicitContext()
	{
		using var provider = Build();
		IDispatchAction<string> action = new Greeting();

		// Called by name: with a context argument, member lookup binds IDispatcher's own generic instance
		// method first, so this extension is reached only through the extension class.
		var result = await DispatcherContextExtensions.DispatchAsync(
			provider.GetRequiredService<IDispatcher>(), action, new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe("hello");
	}

	[Fact]
	public async Task DispatchTheRuntimeTypeWhenTwoActionsShareTheResponseInterface()
	{
		// Both actions are IDispatchAction<int>; only the runtime type can select the handler.
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var first = await dispatcher.DispatchAsync((IDispatchAction<int>)new Answer(), CancellationToken.None);
		var second = await dispatcher.DispatchAsync((IDispatchAction<int>)new OtherAnswer(), CancellationToken.None);

		first.ReturnValue.ShouldBe(42);
		second.ReturnValue.ShouldBe(7);
	}

	private static ServiceProvider Build()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Answer, AnswerHandler, int>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<OtherAnswer, OtherAnswerHandler, int>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Greeting, GreetingHandler, string>();
		_ = services.AddTransient<IActionHandler<Answer, int>, AnswerHandler>();
		_ = services.AddTransient<IActionHandler<OtherAnswer, int>, OtherAnswerHandler>();
		_ = services.AddTransient<IActionHandler<Greeting, string>, GreetingHandler>();
		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}

	internal sealed class Answer : IDispatchAction<int>;

	internal sealed class OtherAnswer : IDispatchAction<int>;

	internal sealed class Greeting : IDispatchAction<string>;

	internal sealed class AnswerHandler : IActionHandler<Answer, int>
	{
		public ValueTask<int> HandleAsync(Answer action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}

	internal sealed class OtherAnswerHandler : IActionHandler<OtherAnswer, int>
	{
		public ValueTask<int> HandleAsync(OtherAnswer action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(7);
	}

	internal sealed class GreetingHandler : IActionHandler<Greeting, string>
	{
		public ValueTask<string> HandleAsync(Greeting action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult("hello");
	}
}
