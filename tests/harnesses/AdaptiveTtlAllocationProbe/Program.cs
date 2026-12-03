// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Excalibur.Benchmarks.Caching;
using Excalibur.Caching.AdaptiveTtl;

namespace Excalibur.Tests.Harnesses.AdaptiveTtlAllocation;

internal static class Program
{
    private const int WarmupCount = 1_000;
    private const int InvocationCount = 100_000;

    public static void Main()
    {
        var assemblyPath = typeof(AdaptiveTtlCache).Assembly.Location;
        using (var assembly = File.OpenRead(assemblyPath))
        {
            Console.Error.WriteLine($"CachingAssembly={assemblyPath}; SHA256={Convert.ToHexString(SHA256.HashData(assembly))}");
        }
        Console.Error.WriteLine($"Process={Environment.ProcessId}; Runtime={RuntimeInformation.FrameworkDescription}; Architecture={RuntimeInformation.ProcessArchitecture}; ServerGC={GCSettings.IsServerGC}; Latency={GCSettings.LatencyMode}; SizeOrder=100,1000; Warmup={WarmupCount}; Calls={InvocationCount}");
        Console.WriteLine("cacheSize,invocations,allocatedBytes,elapsedTicks,stopwatchFrequency");
        foreach (var size in new[] { 100, 1_000 })
        {
            var benchmark = new AdaptiveTtlBenchmarks { CacheSize = size };
            try
            {
                benchmark.GlobalSetup();
                var first = benchmark.CacheHit();
                var expected = CompletedPayload(first)?.ToArray() ?? throw new InvalidOperationException("Missing initial payload.");
                Check(expected.Length == 1_024, "Original workload payload size changed.");
                for (var i = 0; i < WarmupCount; i++) Read(benchmark, expected);

                var threadId = Environment.CurrentManagedThreadId;
                var start = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < InvocationCount; i++) Read(benchmark, expected);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var elapsed = Stopwatch.GetTimestamp() - start;
                Check(Environment.CurrentManagedThreadId == threadId, "Measurement changed threads.");
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{size},{InvocationCount},{allocated},{elapsed},{Stopwatch.Frequency}"));
            }
            finally
            {
                benchmark.GlobalCleanup();
            }
        }
    }

    private static void Read(AdaptiveTtlBenchmarks benchmark, byte[] expected)
    {
        var task = benchmark.CacheHit();
        var value = CompletedPayload(task);
        Check(value is not null && value.AsSpan().SequenceEqual(expected), "CacheHit payload changed.");
    }

    private static byte[]? CompletedPayload(Task<byte[]?> task)
    {
        Check(task.IsCompletedSuccessfully, "Asynchronous completion invalidates current-thread accounting.");
        // The check above rejects pending/faulted tasks. No blocking wait is possible;
        // awaiting would undermine this diagnostic's fixed-thread allocation contract.
#pragma warning disable RS0030
        return task.GetAwaiter().GetResult();
#pragma warning restore RS0030
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
