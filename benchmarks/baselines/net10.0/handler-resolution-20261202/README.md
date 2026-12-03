# Handler resolution and registry lookup — proof sheet, 2 December 2026

Retained evidence for one measurement run. Self-contained: the environment, the exact binaries, the
exact commands and every per-process observation are here, so the figures can be audited and
challenged without any other file.

`results/` holds one BenchmarkDotNet report per process.

## Environment

```
BenchmarkDotNet v0.15.8
Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
Runtime .NET 10.0.15, X64 RyuJIT
Config = DiagnosticsBenchmarkConfig: InProcessEmitToolchain, 3 warmups, 8 iterations
Fixture = Excalibur.Dispatch.Benchmarks.Diagnostics.HandlerResolutionBenchmarks
```

Source revision `74caf56a87b78c476d2298631e79b4fe1a24ca05`. The working tree carried only
`packages.lock.json` files, which do not contribute to the measured binaries.

## Which configuration, and the control that proves which build ran

The default registration: `AddDispatch()` with no `IMessageContextAccessor`. The run refuses to
proceed unless the framework binary under test is byte-identical to the Release build.

```
sha256  21d0b5f59f90668aea894529635248a5535b60564318420399bcaed1ebf77e40
        benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.dll
        src/Dispatch/Excalibur.Dispatch/bin/Release/net10.0/Excalibur.Dispatch.dll
        -- identical, re-read after the final process and unchanged
```

**A changed hash between runs does not imply changed source.** .NET builds are not deterministic by
default, so this value identifies the binary measured, not a source fingerprint.

Selection control: the filter resolved **4 methods**, as expected. BenchmarkDotNet then expands the
`HandlerLifetime` parameter axis at run time, giving 12 cases per process. `--list flat` enumerates
methods, not cases — a count from it is a method count.

## Commands

```
cd benchmarks/Excalibur.Dispatch.Benchmarks
dotnet run --project Excalibur.Dispatch.Benchmarks.csproj --configuration Release -- \
    --filter Excalibur.Dispatch.Benchmarks.Diagnostics.HandlerResolutionBenchmarks.* \
    --exporters fulljson --artifacts <per-process directory>
```

Three independent processes. Each figure below is the **median of the three process means**.

## Observations — every process, nothing dropped

| Case | Lifetime | p1 (ns) | p2 (ns) | p3 (ns) | Median (ns) | Allocated |
|---|---|---:|---:|---:|---:|---:|
| Registry lookup (warm hit) | Transient | 3.655 | 3.580 | 3.666 | **3.655** | 0 B |
| Registry lookup (warm hit) | Scoped | 3.584 | 3.541 | 3.540 | **3.541** | 0 B |
| Registry lookup (warm hit) | Singleton | 3.601 | 3.608 | 3.583 | **3.601** | 0 B |
| Registry lookup (cold miss) | Transient | 5.882 | 5.640 | 5.658 | **5.658** | 0 B |
| Registry lookup (cold miss) | Scoped | 5.840 | 5.694 | 5.566 | **5.694** | 0 B |
| Registry lookup (cold miss) | Singleton | 5.884 | 5.614 | 5.596 | **5.614** | 0 B |
| Resolve action handler | Transient | 6.557 | 6.324 | 6.038 | **6.324** | 24 B |
| Resolve action handler | Scoped | 61.142 | 62.248 | 59.713 | **61.142** | 336 B |
| Resolve action handler | Singleton | 5.542 | 5.488 | 5.363 | **5.488** | 0 B |
| Dispatch command | Transient | 87.716 | 93.017 | 88.725 | **88.725** | 256 B |
| Dispatch command | Scoped | 132.549 | 129.650 | 127.997 | **129.650** | 384 B |
| Dispatch command | Singleton | 92.580 | 87.308 | 90.308 | **90.308** | 256 B |

Allocation was byte-identical across all three processes of every case.

**The `Alloc Ratio` column in the raw reports reads `NA` for the three Singleton rows.** That is not a
failed measurement: the Singleton baseline allocates 0 B, so a ratio against it is undefined. Every
mean in those rows is a real value.

## What these figures do and do not establish

- **Not a before/after-freeze comparison.** No unfrozen arm was measured, so nothing here quantifies
  what freezing saves.
- A warm hit beats a cold miss by about **1.55x** (3.6 ns against 5.7 ns), not by an order of
  magnitude. Both allocate nothing.
- **The transient-versus-singleton resolve gap is the handler instance**: 24 B against 0 B, which is
  one instance per dispatch on 64-bit .NET.
- Scoped resolution is an order of magnitude dearer than either, and this fixture does not separate
  scope creation from the rest of the work it does.
- Warm, in-process, single-operation measurements. No sustained-throughput, percentile or cold-start
  conclusion follows. BenchmarkDotNet's error figure describes spread *within* a process; the three
  process means above are the only between-process evidence here.

## Relationship to the previous snapshot

The page these figures back previously carried a 2026-09-04 snapshot taken on **.NET 10.0.11**. Its
values were 10-13% higher on every row, with the same ordering and the same zero allocations. **The
runtime differs between the two epochs, so that difference is not attributable to this framework**
and no improvement is claimed from it.
