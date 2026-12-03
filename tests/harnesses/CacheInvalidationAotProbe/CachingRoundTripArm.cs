// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;

using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Harnesses.CacheInvalidation;

/// <summary>
/// Result caching with the default <c>AddDispatchCaching()</c> registration stores an entry in a distributed cache and serves
/// a second host from it, natively, with only the application's source-generated context on the cache options.
/// </summary>
internal static partial class Program
{
    private static async Task CachedResultsRoundTripThroughTheDistributedCache()
    {
        var l2 = new SharedL2();
        var runs = 0;

        await using (var first = BuildCachingHost(l2))
        {
            var stored = await InvokeCachingAsync(first, new ParcelLookup("p-9"), () => runs++);
            Check(stored.Succeeded && l2.Count == 1, "the first host wrote the cached result to the distributed cache natively");
        }

        await using (var second = BuildCachingHost(l2))
        {
            var served = await InvokeCachingAsync(second, new ParcelLookup("p-9"), () => runs++);
            Check(runs == 1 && served.Disposition == MessageDisposition.ServedFromCache
                && served.UntypedReturnValue is ParcelCard { Id: "p-9", Pieces: 2 },
                "a second host is served the typed result from the distributed entry natively");
        }

        var undescribed = 0;
        await using var host = BuildCachingHost(new SharedL2());
        var a = await InvokeCachingAsync(host, new UndescribedLookup(), () => undescribed++);
        var b = await InvokeCachingAsync(host, new UndescribedLookup(), () => undescribed++);
        Check(a.Succeeded && b.Succeeded && undescribed == 2,
            "a result the application's context does not describe is served by the handler, not cached");
    }

    private static ServiceProvider BuildCachingHost(SharedL2 l2)
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddMetrics();
        _ = services.AddSingleton<IDistributedCache>(l2);
        _ = services.AddDispatchCaching(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, CachingProbeJson.Default));
        return services.BuildServiceProvider();
    }

    private static async Task<IMessageResult> InvokeCachingAsync(ServiceProvider provider, IDispatchMessage message, Action onHandler)
    {
        var caching = provider.GetServices<IDispatchMiddleware>()
            .Single(static m => m.GetType().Name == "CachingMiddlewareWrapper");
        return await caching.InvokeAsync(
            message,
            new MessageContext(message, provider),
            (m, _, _) =>
            {
                onHandler();
                object result = m is ParcelLookup lookup ? new ParcelCard(lookup.Id, 2) : new UndescribedCard("x");
                return ValueTask.FromResult<IMessageResult>(MessageResult.Success(result));
            },
            CancellationToken.None);
    }

    /// <summary>A distributed cache two hosts share, standing in for one Redis instance behind two processes.</summary>
    private sealed class SharedL2 : IDistributedCache
    {
        private readonly ConcurrentDictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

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

public sealed record ParcelCard(string Id, int Pieces);

public sealed record ParcelLookup(string Id) : ICacheable<ParcelCard>
{
    public int ExpirationSeconds => 60;

    public string GetCacheKey() => $"parcel:{Id}";

    public bool ShouldCache(object? result) => true;
}

public sealed record UndescribedLookup : ICacheable<UndescribedCard>
{
    public int ExpirationSeconds => 60;

    public string GetCacheKey() => "undescribed";

    public bool ShouldCache(object? result) => true;
}

public sealed record UndescribedCard(string Value);

[JsonSerializable(typeof(ParcelCard))]
internal sealed partial class CachingProbeJson : JsonSerializerContext;
