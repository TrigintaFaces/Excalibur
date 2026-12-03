# Local dispatch overhead — proof sheet, 2 December 2026

This directory is the **retained evidence** for one measurement run. It is self-contained: the
environment, the exact binaries, the exact commands, and every per-process observation are recorded
here, so the figures can be audited and challenged without any other file.

`results/` holds one BenchmarkDotNet report per process, named `<fixture>-p<N>-report-github.md`.

## Environment

```
BenchmarkDotNet v0.15.8
Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
Runtime .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT x86-64-v3
GC = Concurrent Workstation
Job = WarmPathBenchmarkConfig, Toolchain=InProcessEmitToolchain, Arguments=-m:1
Comparison peer: MediatR 12.5.0
```

## Which configuration these figures describe

**The default registration: `AddDispatch()` alone, with no `IMessageContextAccessor`.** This is
load-bearing for reading the allocation numbers. A handler receives its message context as a parameter of
`HandleAsync`, and a host that has not called `AddMessageContextAccessor()` publishes nothing to flow that
context — no `AsyncLocal` write and no execution-context copy per dispatch. A host that *does* register
the accessor pays both, and that cost scales with how many `AsyncLocal` values the application keeps live.
**Figures for the accessor-registered configuration are not in this run and cannot be inferred from it.**

Handlers in these fixtures are registered `Transient`, which is the discovery default and adds one handler
instance per dispatch. The 48 B and 24 B rows below differ by exactly that instance: 24 B on 64-bit .NET.

Source revision: `761d039b339dcf76c72bd23aaab20ce8d9cb9432`. No compiled source file was modified
relative to that commit; the working tree carried only a Markdown file, a tracker export and six
`packages.lock.json` files, none of which contribute to the measured binaries.

## Binaries measured, and the control that proves which build ran

A benchmark can bind to an unoptimized build of the framework and still report a clean, plausible
number. Measuring the framework binary is therefore a precondition, not a formality, and the run
refuses to proceed unless the binary under test is byte-identical to the Release build.

```
sha256  9273dcd1b9e4788dacf4bc9a7eca397bb74dcc1ce458ee7f0e698206411abd0d
        src/Dispatch/Excalibur.Dispatch/bin/Release/net10.0/Excalibur.Dispatch.dll
        benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.dll
        -- identical, so the host under test carried the Release framework build

sha256  1fff3b1bb298c97cde427e02b8fa8740f1542930d6655688ae34a21fce5d6b9b
        benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.Benchmarks.dll
```

The hash was re-read after the final process and had not moved.

**Run the benchmarks through `dotnet run --configuration Release`.** Building with
`dotnet build -c Release` and then invoking the built assembly directly was measured resolving the
framework ProjectReferences to their `bin/Debug` output, which silently measures unoptimized code.

## Commands

```
dotnet run --project benchmarks/Excalibur.Dispatch.Benchmarks/Excalibur.Dispatch.Benchmarks.csproj \
    --configuration Release -- \
    --filter Excalibur.Dispatch.Benchmarks.Comparative.MediatRWarmPathComparisonBenchmarks.<Fixture> \
    --exporters fulljson --artifacts <per-process directory>
```

Each fixture ran in **three independent processes**. The headline figure is the **median of the three
process means**, which is the same method the previous epoch used, so the two are method-comparable.

## Observations — every process, nothing dropped

| Fixture | p1 (ns) | p2 (ns) | p3 (ns) | Median (ns) | Allocated |
|---|---:|---:|---:|---:|---:|
| `Dispatch_SingleCommandHandler` | 77.82 | 74.22 | 76.41 | **76.41** | **48 B** |
| `Dispatch_QueryWithReturnValue_TypedApi` | 90.23 | 90.28 | 96.97 | **90.28** | **48 B** |
| `Dispatch_QueryWithReturnValue_ContextLessOverload` | 91.18 | 91.04 | 91.92 | **91.18** | **48 B** |
| `Dispatch_Query_SingletonPromoted` | 76.42 | 73.87 | 77.12 | **76.42** | **24 B** |
| `Dispatch_SingleCommand_SingletonPromoted` | 63.05 | 63.31 | 70.58 | **63.31** | **24 B** |
| `Dispatch_SingleCommand_ContextLessOverload` | 77.52 | 77.42 | 77.78 | **77.52** | **48 B** |
| `Dispatch_SingleCommand_StrictDirectLocal` | 71.35 | 143.3 | 132.8 | *inconclusive* | 48 B |
| `MediatR_SingleCommandHandler` | 34.44 | 33.96 | 33.68 | **33.96** | 152 B |
| `MediatR_QueryWithReturnValue` | 34.40 | 35.31 | 34.41 | **34.41** | 224 B |

**`Dispatch_SingleCommand_StrictDirectLocal` is reported as inconclusive on latency, deliberately.** Its
three process means span 71.35 to 143.3 ns — a factor of two on unchanged code, far outside the 0.46–3.25
ns within-process error each process reported. A median of those three would be an arithmetically valid
number that conceals the spread, so no latency figure is published for this fixture. Its allocation was
byte-identical at 48 B in all three processes and is reported.

Allocation was byte-identical across all three processes of every fixture. Reported BenchmarkDotNet
error was 0.50–1.82 ns and `MValue = 2`, i.e. no multimodal distribution was flagged in these arms.

The command handler is a no-op and the query handlers double the input. These fixtures measure
dispatch and completion overhead, not application work. MediatR shows lower latency and higher
allocation than Dispatch in both fixtures; that is what the numbers say and it is not qualified here.

## What may be compared with the previous epoch, and what may not

The previous epoch (19 October 2026) ran on **runtime 10.0.12 / SDK 10.0.401**; this one on
**10.0.15 / 10.0.404**. MediatR is unchanged third-party code at a pinned version, so it serves as an
environment control across the two epochs:

| Control (MediatR 12.5.0, same version both epochs) | 19 Oct | 2 Dec | Move |
|---|---:|---:|---:|
| Single command, latency | 30.004 ns | 33.96 ns | +13% |
| Query, latency | 53.211 ns | 34.41 ns | **-35%** |
| Single command, allocation | 152 B | 152 B | **0** |
| Query, allocation | 224 B | 224 B | **0** |

**Latency is therefore NOT comparable across the two epochs.** Code that did not change moved by up to
35%, so a latency difference cannot be attributed to this framework rather than to the runtime beneath
it. No improvement or regression in latency is claimed here.

**Allocation IS comparable**, because the same control held byte-identical in both epochs:

| Path | 19 Oct | 2 Dec |
|---|---:|---:|
| Single command | 96 B | **48 B** |
| Typed query, default pipeline | 288 B | **48 B** |
| Typed query, context-less overload | 288 B | **48 B** |
| Typed query, singleton promotion configured | 288 B | **24 B** |

## Limits of this run

- One machine, one architecture, one OS. Measure your own workload before choosing a framework.
- Warm, in-process, single-operation fixtures. No sustained-throughput, percentile or cold-start
  conclusion follows from them.
- These are managed timings under the JIT. Native AOT execution is a separate instrument with its own
  evidence; a fixture name is not evidence of native execution.
- Between-process spread is reported above as the three process means. BenchmarkDotNet's own error
  figure describes spread *within* one process and is not a reproducibility bound *between* processes.
