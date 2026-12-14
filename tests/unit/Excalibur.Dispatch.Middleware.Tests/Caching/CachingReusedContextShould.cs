// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Middleware.Tests.Caching;

/// <summary>
/// Through the real caching registration: a genuine cache hit is served without running the handler, and a
/// non-cacheable dispatch over a context that still holds an earlier response runs its handler.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class CachingReusedContextShould
{
	/// <summary>
	/// Registers the compiled invoker for each handler/message pair this fixture dispatches.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="Excalibur.Dispatch.Messaging.LocalMessageBus"/> validates its invocation metadata in its
	/// CONSTRUCTOR and throws when a registered handler has no compiled invoker — a deliberate fail-fast
	/// for the ahead-of-time path, since a reflective fallback is the deficiency this framework exists to
	/// remove. Production code satisfies it through the source generator; this test project does not
	/// reference the generator, so the pairs are registered by hand, exactly as
	/// <c>FrozenCachePatternShould</c> already does.
	/// </para>
	/// <para>
	/// Without this the two dispatching arms below throw before reaching their assertions, which is how
	/// they were failing: the error named the registry rather than the cache, so it read as unrelated.
	/// </para>
	/// </remarks>
	static CachingReusedContextShould()
	{
		HandlerInvokerRegistry.RegisterInvoker<CachedQueryHandler, CachedQuery, int>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		HandlerInvokerRegistry.RegisterInvoker<UncachedQueryHandler, UncachedQuery, int>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
	}

	[CacheResult]
	internal sealed class CachedQuery : IDispatchAction<int>, ICacheable<int>
	{
		public int Id { get; init; }

		public string GetCacheKey() => $"reuse-{Id}";

		public string[] GetCacheTags() => [];
	}

	internal sealed class UncachedQuery : IDispatchAction<int>;

	internal sealed class Calls
	{
		public int Cached;
		public int Uncached;
	}

	internal sealed class CachedQueryHandler(Calls calls) : IActionHandler<CachedQuery, int>
	{
		public ValueTask<int> HandleAsync(CachedQuery action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref calls.Cached);
			return ValueTask.FromResult(action.Id * 10);
		}
	}

	internal sealed class UncachedQueryHandler(Calls calls) : IActionHandler<UncachedQuery, int>
	{
		public ValueTask<int> HandleAsync(UncachedQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(Interlocked.Increment(ref calls.Uncached));
	}

	[Fact]
	public async Task ServeAGenuineCacheHitWithoutRunningTheHandler()
	{
		await using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var first = await dispatcher.DispatchAsync<CachedQuery, int>(new CachedQuery { Id = 4 }, new MessageContext(), CancellationToken.None);
		var second = await dispatcher.DispatchAsync<CachedQuery, int>(new CachedQuery { Id = 4 }, new MessageContext(), CancellationToken.None);

		first.ReturnValue.ShouldBe(40);
		second.ReturnValue.ShouldBe(40);
		second.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
		provider.GetRequiredService<Calls>().Cached.ShouldBe(1);
	}

	[Fact]
	public async Task RunTheHandlerForAnUncachedDispatchOverAReusedContext()
	{
		await using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();
		(await dispatcher.DispatchAsync<CachedQuery, int>(new CachedQuery { Id = 5 }, context, CancellationToken.None)).ReturnValue.ShouldBe(50);

		var first = await dispatcher.DispatchAsync<UncachedQuery, int>(new UncachedQuery(), context, CancellationToken.None);
		var second = await dispatcher.DispatchAsync<UncachedQuery, int>(new UncachedQuery(), context, CancellationToken.None);

		first.ReturnValue.ShouldBe(1);
		second.ReturnValue.ShouldBe(2);
		second.Disposition.ShouldBe(MessageDisposition.Handled);
		provider.GetRequiredService<Calls>().Uncached.ShouldBe(2);
	}

	private static ServiceProvider Build()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddMemoryCache();
		_ = services.AddSingleton<Calls>();
		_ = services.AddTransient<IActionHandler<CachedQuery, int>, CachedQueryHandler>();
		_ = services.AddTransient<IActionHandler<UncachedQuery, int>, UncachedQueryHandler>();
		_ = services.AddDispatch(dispatch =>
		{
			_ = dispatch.UseCaching()
				.WithCachingOptions(o =>
				{
					o.Enabled = true;
					o.CacheMode = CacheMode.Memory;
					o.Behavior.DefaultExpiration = TimeSpan.FromMinutes(1);
				});
		});
		return services.BuildServiceProvider();
	}
}
