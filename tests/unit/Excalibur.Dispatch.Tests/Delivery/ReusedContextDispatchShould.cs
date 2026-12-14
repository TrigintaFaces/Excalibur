// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A context passed to a second dispatch still holds the first dispatch's response. That response is not a
/// cache hit: only the explicit cache-hit marker may stop the handler from running. Each path (direct and
/// pipeline) is exercised with two dispatches over one context, and a staged cache hit is the liveness
/// partner proving the marker is still honoured.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ReusedContextDispatchShould
{
	public ReusedContextDispatchShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Next, NextHandler, int>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Name, NullNameHandler, string?>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Ping, PingHandler>();
	}

	internal sealed class Next : IDispatchAction<int>;

	internal sealed class Name : IDispatchAction<string?>;

	internal sealed class Ping : IDispatchAction;

	internal sealed class Counter
	{
		public int Calls;
	}

	internal sealed class NextHandler(Counter counter) : IActionHandler<Next, int>
	{
		public ValueTask<int> HandleAsync(Next action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(Interlocked.Increment(ref counter.Calls));
	}

	internal sealed class NullNameHandler : IActionHandler<Name, string?>
	{
		public ValueTask<string?> HandleAsync(Name action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
	}

	internal sealed class PingHandler(Counter counter) : IActionHandler<Ping>
	{
		public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref counter.Calls);
			return ValueTask.CompletedTask;
		}
	}

	// Forces the middleware pipeline path.
	internal sealed class PassThrough : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
			=> nextDelegate(message, context, cancellationToken);
	}

	// Stages a cache hit the way a caching middleware that calls on does: the typed cache-hit feature.
	internal sealed class StagedCacheHit : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
		{
			context.SetCacheHit(99);
			return nextDelegate(message, context, cancellationToken);
		}
	}

	// The string items a cache hit was once staged under. They are ordinary items now and stage nothing.
	internal sealed class RetiredStringItems : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
		{
			context.Items["Dispatch:Result"] = 99;
			context.Items["Dispatch:CacheHit"] = true;
			return nextDelegate(message, context, cancellationToken);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RunTheHandlerAgainForASecondDispatchOverTheSameContext(bool pipeline)
	{
		await using var provider = Build(pipeline ? typeof(PassThrough) : null);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var first = await dispatcher.DispatchAsync<Next, int>(new Next(), context, CancellationToken.None);
		var second = await dispatcher.DispatchAsync<Next, int>(new Next(), context, CancellationToken.None);

		first.ReturnValue.ShouldBe(1);
		second.ReturnValue.ShouldBe(2, "the second dispatch must run its handler, not return the first dispatch's response");
		second.Disposition.ShouldBe(MessageDisposition.Handled);
		provider.GetRequiredService<Counter>().Calls.ShouldBe(2);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReturnTheSecondHandlersNullResponseRatherThanTheFirstDispatchsResult(bool pipeline)
	{
		await using var provider = Build(pipeline ? typeof(PassThrough) : null);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();
		(await dispatcher.DispatchAsync<Next, int>(new Next(), context, CancellationToken.None)).ReturnValue.ShouldBe(1);

		var result = await dispatcher.DispatchAsync<Name, string?>(new Name(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBeNull();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RunAVoidActionHandlerAfterATypedDispatchOverTheSameContext(bool pipeline)
	{
		await using var provider = Build(pipeline ? typeof(PassThrough) : null);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();
		_ = await dispatcher.DispatchAsync<Next, int>(new Next(), context, CancellationToken.None);

		var result = await dispatcher.DispatchAsync(new Ping(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		provider.GetRequiredService<Counter>().Calls.ShouldBe(2, "the void handler must run even though the context holds a response");
	}

	[Fact]
	public async Task StillServeAStagedCacheHitWithoutRunningTheHandler()
	{
		// Liveness: the explicit marker still short-circuits the handler.
		await using var provider = Build(typeof(StagedCacheHit));
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<Next, int>(new Next(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(99);
		result.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
		provider.GetRequiredService<Counter>().Calls.ShouldBe(0);
	}

	[Fact]
	public async Task RunTheHandlerWhenOnlyTheRetiredStringItemsAreSet()
	{
		await using var provider = Build(typeof(RetiredStringItems));
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync<Next, int>(new Next(), new MessageContext(), CancellationToken.None);

		result.ReturnValue.ShouldBe(1, "a string item is not a cache hit; only the typed feature is");
		result.Disposition.ShouldBe(MessageDisposition.Handled);
		provider.GetRequiredService<Counter>().Calls.ShouldBe(1);
	}

	[Fact]
	public void ReportTheStagedResponseThroughTheTypedFeature()
	{
		var context = new MessageContext();
		context.TryGetCacheHit(out _).ShouldBeFalse();

		context.SetCacheHit("cached");

		context.TryGetCacheHit(out var response).ShouldBeTrue();
		response.ShouldBe("cached");
		context.Items.ShouldBeEmpty("the cache hit is a typed feature, not a string item");
	}

	private static ServiceProvider Build(Type? withMiddleware)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<Counter>();
		_ = services.AddTransient<IActionHandler<Next, int>, NextHandler>();
		_ = services.AddTransient<IActionHandler<Name, string?>, NullNameHandler>();
		_ = services.AddTransient<IActionHandler<Ping>, PingHandler>();
		if (withMiddleware is not null)
		{
			_ = services.AddSingleton(typeof(IDispatchMiddleware), withMiddleware);
		}

		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}
}
