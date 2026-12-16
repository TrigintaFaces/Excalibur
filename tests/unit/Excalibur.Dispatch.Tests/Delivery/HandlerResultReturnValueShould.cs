// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A handler's response travels only through the dispatch result: the context carries no result
/// property, middleware reads the response from the result its next delegate returns, and the caller
/// receives the same response whether the dispatch took the direct path or the middleware pipeline.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class HandlerResultReturnValueShould
{
	internal sealed class Next : IDispatchAction<int>;

	internal sealed class Ping : IDispatchAction;

	internal sealed class NextHandler : IActionHandler<Next, int>
	{
		public ValueTask<int> HandleAsync(Next action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}

	internal sealed class PingHandler : IActionHandler<Ping>
	{
		public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal sealed class Observed
	{
		public List<object?> Values { get; } = [];
	}

	// Records the response it sees on the result its next delegate returns.
	internal sealed class Capture(Observed observed) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

		public async ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
		{
			var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
			observed.Values.Add(result.UntypedReturnValue);
			return result;
		}
	}

	[Fact]
	public void ExposeNoResultPropertyOnTheContextContract() =>
		typeof(IMessageContext).GetProperty("Result").ShouldBeNull(
			"the response travels through the dispatch result, not through the context");

	[Fact]
	public async Task GiveMiddlewareAndTheCallerTheSameTypedResponseOnBothPaths()
	{
		await using var direct = Build(withMiddleware: false);
		await using var pipeline = Build(withMiddleware: true);

		var directResult = await direct.GetRequiredService<IDispatcher>()
			.DispatchAsync<Next, int>(new Next(), new MessageContext(), CancellationToken.None);
		var pipelineResult = await pipeline.GetRequiredService<IDispatcher>()
			.DispatchAsync<Next, int>(new Next(), new MessageContext(), CancellationToken.None);

		directResult.ReturnValue.ShouldBe(42);
		pipelineResult.ReturnValue.ShouldBe(directResult.ReturnValue);
		pipeline.GetRequiredService<Observed>().Values.ShouldBe(
			[42],
			"middleware must observe the handler's response on the result it receives");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReturnTheResponseOnTheResultOfAnUntypedDispatch(bool withMiddleware)
	{
		await using var provider = Build(withMiddleware);
		IDispatchMessage message = new Next();

		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(message, new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.UntypedReturnValue.ShouldBe(42);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReturnNoResponseForAnActionWithoutOne(bool withMiddleware)
	{
		// Liveness partner: a void action still succeeds and carries no value.
		await using var provider = Build(withMiddleware);

		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.UntypedReturnValue.ShouldBeNull();
	}

	private static ServiceProvider Build(bool withMiddleware)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Observed>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Next, NextHandler, int>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Ping, PingHandler>();
		_ = services.AddTransient<IActionHandler<Next, int>, NextHandler>();
		_ = services.AddTransient<IActionHandler<Ping>, PingHandler>();
		if (withMiddleware)
		{
			_ = services.AddSingleton<IDispatchMiddleware, Capture>();
		}

		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}
}
