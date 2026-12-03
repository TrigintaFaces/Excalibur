# Adaptive TTL history NativeAOT probe

This executable exercises `Excalibur.Caching` through its public cache API with
100,000 alternating synchronous/asynchronous payload reads. It checks strategy
contexts, feedback and chosen TTL, minute-window expiry, backward-clock handling,
and lifetime hit rates including a deliberate miss on the same key.

From the repository root, publish and run on Windows x64:

```powershell
dotnet publish tests/harnesses/AdaptiveTtlHistoryAotProbe/AdaptiveTtlHistoryAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:SolutionDir="$PWD/" -p:SolutionName=Excalibur -o artifacts/adaptive-ttl-native
& ./artifacts/adaptive-ttl-native/AdaptiveTtlHistoryAotProbe.exe
```

The executable rejects dynamic-code support and reflection-based JSON defaults.
Publishing treats compiler, trimming and AOT warnings as errors, without warning
suppressions. Native publishing follows the [Microsoft NativeAOT deployment
workflow](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/).
Retain both the publish log and executable output; a successful build alone does
not establish native execution.

The wrapper clock has inert timers so idle metadata cleanup cannot confound
history expiration. The underlying memory cache keeps its own clock. This proves
history expiry without value eviction, not backend expiration or cleanup behavior.
Exactly one key is tracked because the current frequency metric is per-entry.
Managed `AdaptiveTtlCacheHistoryShould` tests separately inspect the structural
history bound and concurrent rotation. This probe does not measure allocations,
throughput, cold starts, all cache providers, or historical benchmark claims.
