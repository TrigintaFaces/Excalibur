// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Resilience.Polly;

using Excalibur.Application.Requests.Queries;
using Microsoft.Extensions.Caching.Distributed;

namespace Excalibur.Integration.Tests.Caching;

// Public test types for distributed cache concurrency tests (private nested types prevent HybridCache from working)
[CacheResult(Tags = ["test-tag"])]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class ConcurrencyTestQuery : QueryBase<ConcurrencyTestResult>, IDispatchAction<ConcurrencyTestResult>
{
	public int Value { get; init; }

	public override string ActivityDisplayName => "Distributed Concurrency Query";

	public override string ActivityDescription => "Query used for distributed cache concurrency tests";
}

[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class ConcurrencyTestResult
{
	public int Value { get; init; }
}

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
	Justification = "Instantiated via DI")]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class ConcurrencyTestQueryHandler : IActionHandler<ConcurrencyTestQuery, ConcurrencyTestResult>
{
	private static int _callCount;

	public static int CallCount
	{
		get => Volatile.Read(ref _callCount);
		set => Interlocked.Exchange(ref _callCount, value);
	}

	public ValueTask<ConcurrencyTestResult> HandleAsync(ConcurrencyTestQuery message, IMessageContext context, CancellationToken cancellationToken = default)
	{
		_ = Interlocked.Increment(ref _callCount);
		var result = new ConcurrencyTestResult { Value = message.Value * 2 };
		return ValueTask.FromResult(result);
	}
}

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
	Justification = "Instantiated via DI")]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class ConcurrencyInvalidateCacheCommand : ICacheInvalidator, ITestCacheInvalidator, IDispatchAction
{
	public Guid Id => Guid.NewGuid();

	public string MessageId => Guid.NewGuid().ToString();

	public DateTimeOffset Timestamp => DateTimeOffset.UtcNow;

	public MessageKinds Kind => MessageKinds.Action;

	public IReadOnlyDictionary<string, object> Headers => new Dictionary<string, object>();

	public object Body => nameof(ConcurrencyInvalidateCacheCommand);

	public string MessageType => nameof(ConcurrencyInvalidateCacheCommand);

	public IEnumerable<string> TagsToInvalidate { get; init; } = [];

	public IEnumerable<string> KeysToInvalidate { get; init; } = [];

	public string ActivityDisplayName => "Invalidate Cache";

	public string ActivityDescription => "Invalidates cached entries";

	public IEnumerable<string> GetCacheTagsToInvalidate() => TagsToInvalidate;

	public IEnumerable<string> GetCacheKeysToInvalidate() => KeysToInvalidate;

	public Task InvalidateAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task InvalidateAsync(string[] keys, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task InvalidateManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task InvalidateByPatternAsync(string pattern, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
	Justification = "Instantiated via DI")]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class ConcurrencyInvalidateCacheCommandHandler : IActionHandler<ConcurrencyInvalidateCacheCommand>
{
	public ValueTask HandleAsync(ConcurrencyInvalidateCacheCommand action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

/// <summary>
/// Validates distributed caching with concurrent dispatches and invalidations.
/// </summary>
[Collection("CachingIntegrationTests")]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
public sealed class DistributedCacheConcurrencyShould : IntegrationTestBase
{
	[Fact]
	public async Task HandleConcurrentDispatchesAndInvalidateCorrectly()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddMemoryCache();
		var distSvc = new ServiceCollection();
		_ = distSvc.AddDistributedMemoryCache();
		var distCache = distSvc.BuildServiceProvider().GetRequiredService<IDistributedCache>();
		_ = services.AddSingleton<IDistributedCache>(new ForwardingDistributedCache(distCache));
		_ = services.AddSingleton<DispatchJsonSerializer>();
		// Register the test handler explicitly
		_ = services.AddTransient<IActionHandler<ConcurrencyTestQuery, ConcurrencyTestResult>, ConcurrencyTestQueryHandler>();
		_ = services.AddTransient<IActionHandler<ConcurrencyInvalidateCacheCommand>, ConcurrencyInvalidateCacheCommandHandler>();

		_ = services.AddDispatch(dispatch =>
		{
			_ = dispatch.UseResilience()
				.UseCaching()
				.WithCachingOptions(o =>
				{
					o.Enabled = true;
					o.UseDistributedCache = true;
				});
		});
		var provider = services.BuildServiceProvider();
		_ = provider.GetRequiredKeyedService<IMessageBus>("Local");
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var query = new ConcurrencyTestQuery { Value = 202 };
		ConcurrencyTestQueryHandler.CallCount = 0;

		// Act - dispatch query concurrently
		var firstTasks = Enumerable.Range(0, 5)
			.Select(_ => dispatcher.DispatchAsync<ConcurrencyTestQuery, ConcurrencyTestResult>(
				query,
				new MessageContext(new TestDispatchAction(), provider), cancellationToken: default).AsTask());
		var firstResults =
			await Task.WhenAll(firstTasks);

		foreach (var r in firstResults)
		{
			r.Succeeded.ShouldBeTrue();
		}

		// Ensure cache is warm before testing invalidation behavior.
		var warmedResult = await DispatchUntilCacheHitAsync(dispatcher, query, provider, TimeSpan.FromSeconds(5));
		warmedResult.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
		var callCountBeforeInvalidation = ConcurrencyTestQueryHandler.CallCount;

		// Invalidate concurrently
		var invalidate = new ConcurrencyInvalidateCacheCommand { TagsToInvalidate = ["test-tag"] };
		var invalidationTasks = Enumerable.Range(0, 3)
			.Select(_ => dispatcher.DispatchAsync(
				invalidate,
				new MessageContext(new TestDispatchAction(), provider), cancellationToken: default).AsTask());
		var invalidationResults = await Task.WhenAll(invalidationTasks);
		foreach (var result in invalidationResults)
		{
			result.Succeeded.ShouldBeTrue();
		}

		// Invalidation should force at least one recomputation once we dispatch again.
		var recomputedResult = await DispatchUntilCallCountIncreasesAsync(
			dispatcher,
			query,
			provider,
			callCountBeforeInvalidation,
			TimeSpan.FromSeconds(5));
		recomputedResult.Succeeded.ShouldBeTrue();

		var rewarmedResult = await DispatchUntilCacheHitAsync(dispatcher, query, provider, TimeSpan.FromSeconds(5));
		rewarmedResult.Succeeded.ShouldBeTrue();
		rewarmedResult.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
		ConcurrencyTestQueryHandler.CallCount.ShouldBeGreaterThan(callCountBeforeInvalidation);
	}

	private static async Task<Excalibur.Dispatch.IMessageResult<ConcurrencyTestResult>> DispatchUntilCacheHitAsync(
		IDispatcher dispatcher,
		ConcurrencyTestQuery query,
		IServiceProvider provider,
		TimeSpan timeout)
	{
		var deadline = DateTimeOffset.UtcNow + timeout;
		Excalibur.Dispatch.IMessageResult<ConcurrencyTestResult>? lastResult = null;

		while (DateTimeOffset.UtcNow < deadline)
		{
			lastResult = await dispatcher.DispatchAsync<ConcurrencyTestQuery, ConcurrencyTestResult>(
				query,
				new MessageContext(new TestDispatchAction(), provider),
				cancellationToken: default);

			if (lastResult.Disposition == MessageDisposition.ServedFromCache)
			{
				return lastResult;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(50));
		}

		lastResult.ShouldNotBeNull();
		return lastResult!;
	}

	private static async Task<Excalibur.Dispatch.IMessageResult<ConcurrencyTestResult>> DispatchUntilCallCountIncreasesAsync(
		IDispatcher dispatcher,
		ConcurrencyTestQuery query,
		IServiceProvider provider,
		int baselineCallCount,
		TimeSpan timeout)
	{
		var deadline = DateTimeOffset.UtcNow + timeout;
		Excalibur.Dispatch.IMessageResult<ConcurrencyTestResult>? lastResult = null;

		while (DateTimeOffset.UtcNow < deadline)
		{
			lastResult = await dispatcher.DispatchAsync<ConcurrencyTestQuery, ConcurrencyTestResult>(
				query,
				new MessageContext(new TestDispatchAction(), provider),
				cancellationToken: default);

			if (ConcurrencyTestQueryHandler.CallCount > baselineCallCount)
			{
				return lastResult;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(50));
		}

		lastResult.ShouldNotBeNull();
		ConcurrencyTestQueryHandler.CallCount.ShouldBeGreaterThan(baselineCallCount);
		return lastResult!;
	}
}
