// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// The default caching registration stores and serves an entry through a distributed cache using only the
/// source-generated metadata the consumer supplies on <see cref="CacheOptions.SerializerOptions"/>, which is the
/// path a trimmed or Native AOT host has.
/// </summary>
/// <remarks>
/// Each arm clears the reflection-based resolver from the serializer options, so on this JIT runtime the value can be
/// written and read only through the consumer's context, exactly as it can under Native AOT.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachedValueSourceGeneratedSerializationShould
{
	private readonly SharedDistributedCache _l2 = new();

	[Fact]
	public void Register_its_own_hybrid_cache_serializer_for_cached_entries()
	{
		using var provider = BuildHost();

		var serializer = provider.GetService<IHybridCacheSerializer<CachedValue>>();

		_ = serializer.ShouldNotBeNull("HybridCache would otherwise serialize the entry with reflection-based JSON");
		serializer.GetType().Name.ShouldBe("CachedValueHybridCacheSerializer");
	}

	[Fact]
	public async Task Serve_a_second_host_from_the_distributed_entry_using_only_the_consumers_context()
	{
		var firstRuns = 0;
		var secondRuns = 0;

		using (var first = BuildHost())
		{
			var stored = await DispatchAsync(first, new ParcelQuery("p-1"), () => firstRuns++);
			stored.Succeeded.ShouldBeTrue();
		}

		_l2.Count.ShouldBe(1, "the first host must have written the entry to the distributed cache");

		using var second = BuildHost();
		var served = await DispatchAsync(second, new ParcelQuery("p-1"), () => secondRuns++);

		firstRuns.ShouldBe(1);
		secondRuns.ShouldBe(0, "the second host must be served from the distributed entry, not run the handler");
		served.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
		served.UntypedReturnValue.ShouldBe(new ParcelView("p-1", 3));
	}

	[Fact]
	public async Task Run_the_handler_every_time_for_a_result_the_consumers_context_does_not_describe()
	{
		var runs = 0;
		using var host = BuildHost();

		var first = await DispatchAsync(host, new UndescribedQuery(), () => runs++);
		var second = await DispatchAsync(host, new UndescribedQuery(), () => runs++);

		first.Succeeded.ShouldBeTrue("a result that cannot be cached must still be served");
		second.Succeeded.ShouldBeTrue();
		runs.ShouldBe(2, "a result with no metadata is not cached, so the handler serves every request");
		_l2.Count.ShouldBe(0);
	}

	private ServiceProvider BuildHost()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddSingleton<IDistributedCache>(_l2);
		_ = services.AddDispatchCaching(o =>
		{
			o.SerializerOptions.TypeInfoResolverChain.Clear();
			o.SerializerOptions.TypeInfoResolverChain.Add(CacheProbeJson.Default);
		});
		return services.BuildServiceProvider();
	}

	private static async Task<IMessageResult> DispatchAsync(ServiceProvider provider, IDispatchMessage message, Action onHandler)
	{
		var middleware = provider.GetRequiredService<CachingMiddleware>();
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());

		return await middleware.InvokeAsync(
			message,
			context,
			(m, _, _) =>
			{
				onHandler();
				object result = m is ParcelQuery query ? new ParcelView(query.Id, 3) : new UndescribedView("x");
				return new ValueTask<IMessageResult>(MessageResult.Success(result));
			},
			CancellationToken.None);
	}

	internal sealed record ParcelView(string Id, int Items);

	internal sealed record UndescribedView(string Value);

	private sealed record ParcelQuery(string Id) : ICacheable<ParcelView>
	{
		public int ExpirationSeconds => 120;

		public string GetCacheKey() => $"parcel:{Id}";

		public bool ShouldCache(object? result) => true;
	}

	private sealed record UndescribedQuery : ICacheable<UndescribedView>
	{
		public int ExpirationSeconds => 120;

		public string GetCacheKey() => "undescribed";

		public bool ShouldCache(object? result) => true;
	}

	/// <summary>A distributed cache two hosts share, standing in for one Redis instance behind two processes.</summary>
	private sealed class SharedDistributedCache : IDistributedCache
	{
		private readonly ConcurrentDictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

		// No arm here uses tags, so every entry is a cached result.
		public int Count => _entries.Count;

		public byte[]? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

		public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

		public void Refresh(string key)
		{
		}

		public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Remove(string key) => _entries.TryRemove(key, out _);

		public Task RemoveAsync(string key, CancellationToken token = default)
		{
			Remove(key);
			return Task.CompletedTask;
		}

		public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _entries[key] = value;

		public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
		{
			Set(key, value, options);
			return Task.CompletedTask;
		}
	}
}

[JsonSerializable(typeof(CachedValueSourceGeneratedSerializationShould.ParcelView))]
internal sealed partial class CacheProbeJson : JsonSerializerContext;
