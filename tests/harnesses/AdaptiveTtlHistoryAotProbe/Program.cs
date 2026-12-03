// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Excalibur.Caching.AdaptiveTtl;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Tests.Harnesses.AdaptiveTtlHistory;

internal static class Program
{
    public static async Task Main()
    {
        Check(!RuntimeFeature.IsDynamicCodeSupported, "Run the published native executable.");
        Check(!JsonSerializer.IsReflectionEnabledByDefault, "Reflection JSON must be disabled.");
        var clock = new ManualClock();
        var memory = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var strategy = new RecordingStrategy();
        await using var cache = new AdaptiveTtlCache(memory, strategy,
            NullLogger<AdaptiveTtlCache>.Instance, new FixedLoadMonitor(), clock);
        byte[] payload = [1, 2, 3];
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) };
        await cache.SetAsync("key", payload, options, CancellationToken.None);
        CheckContext(strategy, 0, 0);
        for (var i = 0; i < 100_000; i++)
        {
            var value = i % 2 == 0 ? cache.Get("key") : await cache.GetAsync("key", CancellationToken.None);
            Check(value is not null && value.AsSpan().SequenceEqual(payload), "Read changed the payload.");
        }

        Check(strategy.FeedbackCount == 100_000 && strategy.HitCount == 100_000 && strategy.LastFeedbackKey == "key", "Feedback counts or key differ.");
        Check(strategy.LastFeedbackTtl == RecordingStrategy.Ttl, "Chosen TTL was not retained in feedback.");
        cache.Set("key", payload, options);
        CheckContext(strategy, 100_000 / 60d, 1);
        var context = strategy.LastContext ?? throw new InvalidOperationException("Missing strategy context.");
        Near(context.AccessFrequency, 100_000 / 60d, "Strategy frequency");
        Near(context.HitRate, 1, "Strategy hit rate");
        Check(context.Key == "key" && context.ContentSize == payload.Length && context.BaseTtl == TimeSpan.FromMinutes(10),
            "Strategy context lost consumer inputs.");
        Near(context.SystemLoad, 0.25, "Cached system load");

        clock.Minute = 60;
        Near(Frequency(cache), 100_000 / 60d, "Minute 60 inclusion");
        clock.Minute = 61;
        Near(Frequency(cache), 0, "Minute 61 expiration");
        Near(cache.GetMetrics().AverageHitRate, 1, "Lifetime hits survive expiration");
        Check(memory.Get("key") is { } retained && retained.AsSpan().SequenceEqual(payload), "History expiry evicted value.");

        // Remove only the underlying value: the wrapper must retain its lifetime history.
        memory.Remove("key");
        Check(await cache.GetAsync("key", CancellationToken.None) is null, "Missing value control.");
        await cache.SetAsync("key", payload, options, CancellationToken.None);
        CheckContext(strategy, 1 / 60d, 100_000 / 100_001d);
        Near(strategy.LastContext!.HitRate, 100_000 / 100_001d, "Lifetime miss denominator");
        clock.Minute = 20;
        Check(cache.Get("key") is not null, "Backward-clock read lost value.");
        Near(Frequency(cache), 2 / 60d, "Backward-clock sample clamped to minute 61");
        clock.Minute = 121;
        Near(Frequency(cache), 2 / 60d, "Clamped samples retained through minute 121");
        clock.Minute = 122;
        Near(Frequency(cache), 0, "Clamped samples expire at minute 122");
        Near(cache.GetMetrics().AverageHitRate, 100_001 / 100_002d, "Lifetime rate after second expiration");
        Console.WriteLine("PASS: NativeAOT adaptive TTL; 100000 payload reads, context, feedback, minute window, backward clock and lifetime hit rate. DynamicCode=false; ReflectionJson=false.");
    }

    private static double Frequency(AdaptiveTtlCache cache) => cache.GetMetrics().CustomMetrics["AccessFrequencyPerMin"];

    private static void CheckContext(RecordingStrategy strategy, double frequency, double hitRate)
    {
        var context = strategy.LastContext ?? throw new InvalidOperationException("Missing strategy context.");
        Check(context.Key == "key" && context.ContentSize == 3 && context.BaseTtl == TimeSpan.FromMinutes(10), "Context inputs differ.");
        Near(context.AccessFrequency, frequency, "Context frequency");
        Near(context.HitRate, hitRate, "Context lifetime hit rate");
        Near(context.SystemLoad, 0.25, "Context system load");
    }

    private static void Near(double actual, double expected, string name) =>
        Check(Math.Abs(actual - expected) < 1e-10, $"{name}: expected {expected}, actual {actual}.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Minute { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMinutes(Minute);
        // This probe isolates access-history expiration from idle metadata cleanup.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new InertTimer();
    }

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedLoadMonitor : ISystemLoadMonitor
    {
        public Task<double> GetCurrentLoadAsync(CancellationToken cancellationToken) => Task.FromResult(0.25);
    }

    private sealed class RecordingStrategy : IAdaptiveTtlStrategy
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(20);
        public AdaptiveTtlContext? LastContext { get; private set; }
        public long FeedbackCount { get; private set; }
        public long HitCount { get; private set; }
        public TimeSpan LastFeedbackTtl { get; private set; }
        public string? LastFeedbackKey { get; private set; }

        public TimeSpan CalculateTtl(AdaptiveTtlContext context)
        {
            LastContext = context;
            return Ttl;
        }

        public void UpdateStrategy(CachePerformanceFeedback feedback)
        {
            FeedbackCount++;
            if (feedback.IsHit) HitCount++;
            LastFeedbackTtl = feedback.CurrentTtl;
            LastFeedbackKey = feedback.Key;
        }

        public AdaptiveTtlMetrics GetMetrics() => new();
    }
}
