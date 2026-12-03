// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// A failed result is never cached. <see cref="MessageResult.Failed{T}(string?, IMessageProblemDetails?)"/>
/// carries <c>default(T)</c>, which for a value type is a real, non-null value (<c>0</c> for an
/// <see cref="int"/>). Cached, it is served on every later call as a SUCCESS carrying that zero for the whole
/// time-to-live, and nothing tells the caller the value was never computed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachingMiddlewareFailedResultShould : IDisposable
{
	private readonly ServiceProvider _services;
	private readonly HybridCache _cache;
	private readonly IMeterFactory _meterFactory;
	private readonly DispatchJsonSerializer _serializer = new();

	public CachingMiddlewareFailedResultShould()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddHybridCache().AddSerializer<CachedValue, CachedValueHybridCacheSerializer>();
		_services = services.BuildServiceProvider();
		_cache = _services.GetRequiredService<HybridCache>();
		_meterFactory = _services.GetRequiredService<IMeterFactory>();
	}

	public void Dispose()
	{
		(_meterFactory as IDisposable)?.Dispose();
		_serializer.Dispose();
		_services.Dispose();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Run_the_handler_again_after_a_failed_value_type_result(bool attributePath)
	{
		var message = NewMessage(attributePath);
		var middleware = CreateMiddleware();
		var executions = 0;

		DispatchRequestDelegate handler = (_, _, _) =>
		{
			executions++;
			return new ValueTask<IMessageResult>(executions == 1
				? MessageResult.Failed<int>("the price service is unavailable")
				: MessageResult.Success(7));
		};

		var failed = await middleware.InvokeAsync(message, NewContext(), handler, CancellationToken.None);
		failed.Succeeded.ShouldBeFalse("the failure itself must reach the first caller unchanged");

		var second = await middleware.InvokeAsync(message, NewContext(), handler, CancellationToken.None);

		executions.ShouldBe(
			2,
			"the failed result was cached: the second call was served from the cache instead of running the handler");
		second.Succeeded.ShouldBeTrue();
		second.UntypedReturnValue.ShouldBe(7, "the second caller received the zero a failed result carries, as a success");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Still_cache_a_successful_result(bool attributePath)
	{
		var message = NewMessage(attributePath);
		// LIVENESS. Refusing everything satisfies the arm above and disables the cache.
		var middleware = CreateMiddleware();
		var executions = 0;

		DispatchRequestDelegate handler = (_, _, _) =>
		{
			executions++;
			return new ValueTask<IMessageResult>(MessageResult.Success(7));
		};

		_ = await middleware.InvokeAsync(message, NewContext(), handler, CancellationToken.None);
		var second = await middleware.InvokeAsync(message, NewContext(), handler, CancellationToken.None);

		executions.ShouldBe(1, "a successful result must still be served from the cache on the second call");
		second.UntypedReturnValue.ShouldBe(7);
	}

	private static IDispatchAction NewMessage(bool attributePath) =>
		attributePath ? new AttributeCacheableQuery(42) : new InterfaceCacheableQuery();

	private CachingMiddleware CreateMiddleware()
		=> new(
			_meterFactory,
			_cache,
			new DefaultCacheKeyBuilder(_serializer),
			_services,
			MsOptions.Create(new CacheOptions { Enabled = true }),
			NullLogger<CachingMiddleware>.Instance);

	private static IMessageContext NewContext()
	{
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());
		return context;
	}

	private sealed class InterfaceCacheableQuery : ICacheable<int>
	{
		public int ExpirationSeconds => 120;

		public string GetCacheKey() => "price:42";

		public bool ShouldCache(object? result) => true;
	}

	[CacheResult(ExpirationSeconds = 120)]
	private sealed record AttributeCacheableQuery(int Sku) : IDispatchAction<int>;
}
