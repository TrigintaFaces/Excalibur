# Message-context access tiers — proof sheet, 2 December 2026

Retained evidence for one measurement run. Self-contained: the environment, the exact binaries, the
exact commands and every per-process observation are here, so the figures can be audited and
challenged without any other file.

`results/` holds one BenchmarkDotNet report per process.

## Environment

```
BenchmarkDotNet v0.15.8
Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404 · Runtime .NET 10.0.15, X64 RyuJIT
Job = SimpleJob(RuntimeMoniker.HostProcess), MemoryDiagnoser, auto-calibrated
Fixture = Excalibur.Dispatch.Benchmarks.Core.MessageContextBenchmarks (29 methods)
```

Source revision `ea042b6a622fc098e9ebd56a961533dfb56e5e67`.

```
sha256  683d819fae87a74e5c3e7fe068d2fb1aa0b535f5043c9992fbace18d6cc0ae64
        benchmarks/.../bin/Release/net10.0/Excalibur.Dispatch.dll
        src/Dispatch/Excalibur.Dispatch/bin/Release/net10.0/Excalibur.Dispatch.dll
        -- identical, so the host under test carried the Release framework build
```

A changed hash between runs does not imply changed source: .NET builds are not deterministic by
default, so this identifies the binary measured, not a source fingerprint.

## Run this fixture from the benchmark project directory

**This fixture cannot be measured from the repository root.** Its job builds generated boilerplate, so
BenchmarkDotNet must resolve a unique project; searching from the root finds every copy of the
benchmark project that exists under it and fails with
`NotSupportedException: Found more than one matching project file`. The run then **exits 0 having
measured nothing**, reporting a single `NA` row — a false green.

```
cd benchmarks/Excalibur.Dispatch.Benchmarks
dotnet run --project Excalibur.Dispatch.Benchmarks.csproj --configuration Release -- \
    --filter Excalibur.Dispatch.Benchmarks.Core.MessageContextBenchmarks.* \
    --exporters fulljson --artifacts <per-process directory>
```

Three independent processes, each executing all 29 methods with no generated-code failure. Each
figure below is the **median of the three process means**; ranges span all three.

## Observations

Every method in this fixture allocated **0 B**.

| Access tier | Methods | Median range (ns) |
|---|---|---:|
| **Direct property read** | `CorrelationId`, `MessageId` | **0.01 – 0.22** |
| **Feature extension** | `UserId`, `TenantId`, `Source`, `MessageType` | **2.50 – 3.18** |
| **Items dictionary, read** | `CorrelationId`, `UserId`, `TenantId`, custom, transport-specific | **2.40 – 3.97** |
| **Items dictionary, probe** | `TryGetValue` / `ContainsKey`, hit and miss | 3.02 – 4.69 |
| **Typed item** | `GetItem<T>` string and bool, `SetItem`, `ContainsItem` | **1.66 – 3.22** |
| Items dictionary, write | new key / existing key | 3.92 – 5.86 |
| Compound middleware patterns | caching, validation, transport-receive, full hot path | 14.89 – 46.14 |
| `CreateChildContext` | basic | 813.19 |

Per-process means for the four tiers the documentation publishes:

| Method | p1 | p2 | p3 | Median |
|---|---:|---:|---:|---:|
| `DirectProperty_CorrelationId` | 0.0088 | 0.0349 | 0.0000 | **0.0088** |
| `DirectProperty_MessageId` | 0.2244 | 0.1715 | 0.1282 | **0.1715** |
| `DirectProperty_UserId` | 2.4869 | 2.6069 | 2.6181 | **2.6069** |
| `DirectProperty_TenantId` | 2.5749 | 2.5540 | 2.5012 | **2.5540** |
| `DirectProperty_Source` | 2.5997 | 2.6153 | 2.5492 | **2.5997** |
| `DirectProperty_MessageType` | 3.1197 | 3.1791 | 3.1813 | **3.1791** |
| `ItemsDictionary_TenantId` | 2.4078 | 2.4383 | 2.3984 | **2.4078** |
| `ItemsDictionary_CorrelationId` | 3.8993 | 3.8625 | 3.9715 | **3.8993** |
| `GetItem_Typed_String` | 2.7948 | 2.8082 | 2.5021 | **2.7948** |
| `GetItem_Typed_Bool` | 3.1300 | 3.2165 | 3.1857 | **3.1857** |

## Read the method names with care — four of six are misnamed

**`DirectProperty_UserId`, `_TenantId`, `_Source` and `_MessageType` are NOT direct property reads.**
They are feature extensions defined in `MessageContextFeatureExtensions.cs`. Only `CorrelationId` and
`MessageId` are properties on the interface. Mapping this fixture to documentation **by method name**
publishes the feature-lookup cost as the property cost, which is a factor of roughly 20 here
(0.01–0.22 ns against 2.50–3.18 ns).

**The direct-property figures are at or below the resolution limit.** At 3.2 GHz, 0.0088 ns is far
under one cycle, and one process reported exactly 0.0000 ns. These are field reads the JIT can hoist
out of the measured loop entirely. Quote them as effectively free, never as a precise value, and do
not compute a ratio against them.

## Relationship to the previous epoch — the direction is suggestive, not attributed

The pages these figures back carried a September 2026 epoch measured on **.NET 10.0.11**:

| Tier | Sept epoch | This run |
|---|---|---|
| Direct property | ~0.2 ns | 0.01 – 0.22 ns |
| Feature extension | 5.7 – 7.7 ns | **2.50 – 3.18 ns** |
| Items dictionary read | 5.7 – 6.9 ns | **2.40 – 3.97 ns** |
| `GetItem<T>()` | 4.3 – 4.9 ns | **2.50 – 3.22 ns** |

**The runtime differs between the epochs, so no part of this is attributed to framework changes.** For
scale: a same-day re-measurement of the handler-resolution fixture across the same runtime pair moved
10–13%, while these tiers moved by roughly half. That is a larger move than the runtime alone
accounted for there, which makes a real change plausible — and plausible is not measured. Establishing
it needs both epochs on one runtime, which this run does not provide.

## Limits

- One machine, one architecture, one OS.
- These measure context *access*, not dispatch. They do not call through `IDispatcher`.
- Warm, in-process, single-operation. No sustained-throughput, percentile or cold-start conclusion
  follows. BenchmarkDotNet's error figure describes spread within a process; the three process means
  above are the only between-process evidence here.
