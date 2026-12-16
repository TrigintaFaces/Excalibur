# Excalibur Performance Benchmarks

Comprehensive BenchmarkDotNet suite for **Excalibur** framework performance validation and competitive analysis.

### November 2 diagnostic evidence and limits

The November 2, 2026 captures used Release, SDK 10.0.403, managed .NET 10.0.14,
BenchmarkDotNet 0.15.8, and an Intel Core i9-14900K Windows workstation. The
captured source revision was `6b9c97b342188008f3cee0ab0772ef9e2e62c0f0` with
uncommitted inputs recorded in `data-processing-docs-source-r1.json`. A Git
revision alone does not reproduce that source state. Evidence filenames below
are relative to `artifacts/benchmarks/current-refresh-20261101/`.

| Fixture | Captured scope | Evidence |
| --- | --- | --- |
| `LongRunAllocationGcBenchmarks` | 21 original cases, numerical and recorded-provenance checks completed | `longrun-evidence-r1.json` |
| `CdcLatencyBenchmarks` | 18 original cases executed; 4 met numerical checks and 14 were refused for insufficient precision | `cdc-latency-evidence-r1.json` |
| Standalone `AppendAllocationStrategyBenchmarks` | 24 original cases with committed-row, source, runtime and cleanup checks | `append-allocation-evidence-r2.json` |

These are scoped observations, not completion of the benchmark campaign or a
framework speedup. Append and long-run observations use one retained launch per
case. The CDC evidence retains all original attempts and three separately
declared two-case repetitions; refused timings are not measured passes.
Keep raw confidence intervals, allocation/GC reports and refused attempts. The
captures used a 2 GiB committed-memory limit for each benchmark process tree;
the append fixture additionally used a campaign-owned SQL Server container
with a separate 4 GiB limit. Exact commands, configuration, environment and
input hashes are linked by the evidence receipts and each run's `spec.json`.

Every long-run method measures an entire batch of 10,000, 50,000 or 100,000
dispatches. Its BenchmarkDotNet time and allocation units are **per outer batch**.
The returned throughput, percentile and GC-rate scalars are not the ordinary
BenchmarkDotNet result columns. Inner dispatch results are discarded, so
numerical completion does not independently certify every handler outcome.
The historical managed exception and subsequent native termination did not
reproduce in these smaller current subsets; their cause remains unresolved in
`Excalibur_Dispatch-s16sto`.

The CDC fixture uses synthetic events and an in-memory channel. Its wait case
starts with data already available; producer and consumer run sequentially;
the processing case counts entries without invoking an application handler.
Separate controls checked all 18 cases' return values and remaining channel
contents over 16 calls each. They do not establish timing precision. Original
three-iteration jobs and matched repetitions produced intermittent millisecond
samples among much shorter samples. Do not interpret the historical P95 and
allocation targets as achieved results or report stable CDC latency from these
captures. Follow-up `Excalibur_Dispatch-1erw3v` remains open.

The append fixture measures a whole writer wave against synthetic SQL tables,
not a production event-store, outbox or DataProcessing job. All rows accumulated
through each original case; cleanup occurred afterward. No production retention
policy changed. Two earlier attempts remain refused, including a residual-session
audit failure; later clean captures do not establish that failure's cause was
fixed. The 24 linked test-host cases are not included in standalone coverage.
These managed captures are not actual NativeAOT measurements.

To reproduce one CDC workload after a separate Release build, use an exact case
selector and a fresh artifact directory:

```powershell
dotnet build benchmarks/Excalibur.Dispatch.Benchmarks -c Release -p:BuildExamplesAndTests=true
if ($LASTEXITCODE -ne 0) { throw 'Release build failed' }
$results = "artifacts/benchmarks/cdc-write-$([Guid]::NewGuid().ToString('N'))"
dotnet benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.Benchmarks.dll --filter 'Excalibur.Dispatch.Benchmarks.Patterns.CdcLatencyBenchmarks.WriteBatch(BatchSize: 500)' --exporters fulljson --keepFiles true --artifacts $results
if ($LASTEXITCODE -ne 0) { throw 'Benchmark process failed' }
```

This selects the original workload; it does not recreate the archived containment
or source epoch. Use the campaign's recorded bounded runner and renewed local
reservations when reproducing its environment. An exit code of zero still requires
checking the selected case, raw measurements and failures. Do not measure alongside builds,
tests, profiling, source edits or IDE activity, and do not reuse an artifact directory.

### Retry filter fixture verification

`RetryPolicyMicroBenchmarks` applies its allow-list and deny-list through the Polly
policy's `ShouldRetry` predicate. Earlier setup populated filter lists without
passing them to the policy; those results cannot distinguish the filter modes.
The repaired fixture is a separate measurement epoch, not a framework speedup.
Its original methods, parameters, delays and diagnostic job remain unchanged.

Run the regression checks before measuring:

```powershell
dotnet test tests/unit/Excalibur.Dispatch.Middleware.Tests -c Release -p:BuildExamplesAndTests=true --filter FullyQualifiedName~RetryBenchmarkFilterShould
dotnet build benchmarks/Excalibur.Dispatch.Benchmarks -c Release -p:BuildExamplesAndTests=true
dotnet benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.Benchmarks.dll --filter '*RetryPolicyMicroBenchmarks*' --exporters fulljson --artifacts artifacts/benchmarks/retry-new-run
```

Success uses three attempts; exhaustion uses four. Enabled logging has a no-op
sink, and a requested 1 ms delay does not guarantee 1 ms of elapsed time. The
November 2, 2026 managed .NET 10.0.14 capture used BenchmarkDotNet 0.15.8 and the
original `diag-default` job. Its 24 cases, exact bounded commands, dirty-source
hashes, environment and raw results are linked by
`artifacts/benchmarks/current-refresh-20261101/retry-filter-evidence-r1.json` and
`retry-filter-source-r1.json` at source revision
`6b9c97b342188008f3cee0ab0772ef9e2e62c0f0`.
These single-launch observations do not establish comparative improvement or
actual NativeAOT performance. Numeric BenchmarkDotNet exception-frequency
records are retained separately from failure diagnostics; expected retry behavior
is verified independently by fixture controls.

### Handler invoker fixture verification

Build with `dotnet build benchmarks/Excalibur.Dispatch.Benchmarks -c Release -p:BuildExamplesAndTests=true`.
Before measuring `HandlerInvokerPathBenchmarks`, run each control in a fresh process:

```powershell
$bundle = 'benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0/Excalibur.Dispatch.Benchmarks.dll'
dotnet $bundle handler-invoker-path-verify normal
dotnet $bundle handler-invoker-path-verify frozen-registry
dotnet $bundle handler-invoker-path-verify frozen-invoker
dotnet $bundle handler-invoker-path-verify cleanup-frozen-registry
dotnet $bundle handler-invoker-path-verify cleanup-frozen-invoker
dotnet $bundle --filter '*HandlerInvokerPathBenchmarks*' --exporters json --artifacts artifacts/benchmarks/invoker-new-run
```

Keep builds, tests, profiling, source edits and other cache mutations out of the measurement window.
This in-process fixture requires initially mutable caches. Setup registers only its private
synthetic handler/message pair through the public registry and warms the unregistered runtime
pair. Cleanup releases fixture references without clearing shared registrations or unfreezing
caches; process termination retires the static entries. The controls check results, fallback
refusal, repeated lifecycle calls and preservation of a foreign registration.

The repaired public-registration setup and private fallback guard define a new fixture epoch.
The two timed bodies, payloads and diagnostic job remain unchanged. Earlier setup failures are
retained as failures. These are managed synthetic invoker observations, not source-generated
dispatch, Native AOT measurements or evidence of a production speedup.

One isolated Release capture on October 19, 2026 (.NET 10.0.12 RyuJIT,
BenchmarkDotNet 0.15.8, original `diag-default` job) produced:

| Synthetic invoker path | Mean | Standard deviation | Allocated per operation |
| --- | ---: | ---: | ---: |
| Registered pair (`Invoke_PrecompiledCacheHit`) | 28.928 ns | 0.252 ns | 168 B |
| Warmed runtime fallback | 25.646 ns | 0.606 ns | 96 B |

Both cases have eight actual measurements; the runtime case retains seven results after
one outlier removal. BenchmarkDotNet also detected a registered-case outlier without removing
a result. The registered synthetic delegate and runtime handler have different completion
representations; this table does not rank production dispatch strategies. Raw measurements,
five functional control captures and reconciliation are under
`artifacts/benchmarks/full-refresh-20261015/hot-current-controls/invoker-path-repair-r1/`.
The source fence passed; the runtime fence covers listed top-level files, not the complete
transitive runtime population. Repeated-process stability has not been established here.

### Outbox fixture isolation

`OutboxStagingBenchmarks` and `OutboxPublishingBenchmarks` create an empty store in
`IterationSetup` and dispose it in `IterationCleanup`, outside timed work. Each iteration
invokes the unchanged operation once (`InvocationCount=1`, `UnrollFactor=1`). The store
still uses unlimited capacity: no eviction or production retention policy was changed.
One operation retains at most 100 messages or 1 MiB of payload before cleanup.

The previous fixtures retained every staged or sent message across invocations. Their
growing populations caused increasing scan costs and memory exhaustion. Those results
are unsuitable for performance claims. Isolated measurements are a new measurement
epoch, not evidence of a production speedup. Single-invocation microbenchmarks can have
low iteration times and high timing error; retain BenchmarkDotNet warnings and do not
publish precise comparisons unsupported by repeated results. See the
[BenchmarkDotNet lifecycle guidance](https://benchmarkdotnet.org/articles/features/setup-and-cleanup.html).

Before running these benchmarks, build Release and run the bounded regression controls:

```powershell
pwsh eng/performance/verify-outbox-benchmark-isolation.ps1 `
  -BenchmarkBundle benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0 `
  -ArtifactsPath artifacts/benchmarks/outbox-isolation-new-run
```

Use a fresh artifact directory. The controls exercise all ten operations across 1,280
isolated cycles, checking counts, payloads, delivery status, envelope headers and cleanup.
They enforce a two-minute deadline, a 512 MiB observed private-memory limit and a
64 MiB retained managed-memory growth limit. These are fixture regression controls,
not throughput, allocation or NativeAOT measurements.

### Event-sourcing workload verification

The shared `Patterns.TestDomainEvent` declares the permanent fixture identity
`excalibur.benchmarks.test-domain-event.v1`. Its `EventType` payload property is data;
it does not replace the declared name used by event stores.

Before measuring `EventSourcingConcurrentLoadTest`, run the bounded diagnostic controls
against the Release benchmark bundle:

```powershell
pwsh eng/performance/verify-eventsourcing-benchmark-isolation.ps1 `
  -BenchmarkBundle benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0 `
  -ArtifactsPath artifacts/benchmarks/event-sourcing-controls-new-run
```

The controls execute the existing methods outside measurement, with fresh stores and
each writer/event-count combination. They validate stored events and observe append
classifications through an activity listener. The listener is confined to the diagnostic
process; it is not installed during BenchmarkDotNet measurements. Direct append-result
controls separately verify result classification. Stored versions begin at zero while
the fixture payload's version field begins at one.

For the current in-memory provider, `ConcurrentAppend` and `ConcurrentAppendThenLoad`
complete their operations synchronously and execute sequentially. Their original names
are retained, but the writer parameter determines streams per invocation, not simultaneous
writers. Report their timings and allocations as multi-stream append / append-and-load;
do not describe them as parallel throughput or concurrent scaling measurements. The
conflict method uses scheduled competing tasks, with append critical sections serialized
by the store.

The existing HostProcess job uses managed reflection-based serialization. These controls
do not establish NativeAOT performance or compatibility. Keep actual NativeAOT publication
and execution evidence separate, and retain the earlier cases that failed naming validation.

### Isolated end-to-end scenarios

`EndToEndScenarioBenchmarks` creates fresh providers and stores before each iteration,
then executes one original workload and disposes its fixture state outside timing.
This is a new, isolated **fresh-instance** epoch: first use of provider-local caches is
inside the timed dispatch. Do not compare it directly with the old GlobalSetup fixture's
warmed, progressively growing stores or describe it as steady-state dispatch overhead.
Production retention policies are unchanged.

The ten-dispatch full-pipeline cases deliberately retain their original same-order workload:
one event commits, nine appends conflict, ten messages are staged and ten sends are recorded.
Their successful dispatch count is not a count of successful event writes. The synthetic
snapshot case retains snapshot version 20 over twenty stored events at versions 0..19;
it does not establish correctly versioned snapshot hydration.

```powershell
pwsh eng/performance/verify-endtoend-benchmark-isolation.ps1 `
  -BenchmarkBundle benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0 `
  -ArtifactsPath artifacts/benchmarks/end-to-end-controls-new-run
```

The diagnostic executes all eight original methods across 64 isolated cycles. It checks
append classifications, whole-store/index integrity, outbox and transport effects, snapshot
state and successful-path cleanup, with 15 negative validator controls. It does not prove
cleanup under injected disposal failures or independently observe discarded read results.

The diagnostic awaits `Task`, `ValueTask`, and `ValueTask<T>` returns before validating
their results. Seven additional adapter controls check task identity, supported return
shapes, pending completion with exactly one consumption, fault and cancellation propagation,
and rejection of null or unsupported returns. These are managed functional controls;
they do not measure throughput or establish NativeAOT compatibility.

### Encryption fixture integrity

Each pre-encrypted payload owns its matching authentication-tag buffer. The earlier fixture
overwrote one shared tag across four payload sizes, leaving three decrypt arms with invalid
inputs. Repairing those operands is a fixture correction, not a crypto throughput improvement;
preserve any earlier authentication failures as failed history.

```powershell
pwsh eng/performance/verify-encryption-benchmark-isolation.ps1 `
  -BenchmarkBundle benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0 `
  -ArtifactsPath artifacts/benchmarks/encryption-controls-new-run -Mode Fixed
```

The diagnostic invokes all eleven operations across eight fresh fixtures, checks every
plaintext byte for all four payload sizes, rejects independent tag/ciphertext/nonce tampering,
and checks cleanup. `-Mode Broken` is only for a preserved old compiled fixture: its three
expected authentication failures are diagnostic evidence, not measured passes.

Fixed-nonce arms measure raw primitive cost; they are not production nonce-management
examples. Only `EncryptWithNonceGeneration` includes that cost. Production encryption must
use a unique nonce for each encryption under a key, as required by
[the AesGcm contract](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.aesgcm.encrypt).

For these controls, use a fresh artifact directory and retain the runtime asset fence and
process receipt. When BenchmarkDotNet rebuilds a separate workload bundle, repeat the controls
against that exact retained bundle. Sampled memory limits and diagnostic reflection do not
establish published latency, framework integration guarantees or actual NativeAOT execution.

### Span serializer fixture integrity

`SpanEventSerializerBenchmarks` directly serializes its existing event type. The repaired
fixture generates all seven event members and supplies a member-scoped formatter for its
string/null metadata values. That formatter supports up to 1,024 entries in this benchmark
fixture; it is neither a general object serializer nor a production framework metadata limit.
Earlier setup failures from the missing formatter remain failed evidence.

```powershell
pwsh eng/performance/verify-span-serializer-benchmark.ps1 `
  -BenchmarkBundle benchmarks/Excalibur.Dispatch.Benchmarks/bin/Release/net10.0 `
  -ArtifactsPath artifacts/benchmarks/span-controls-new-run
```

The bounded controls execute all sixteen unchanged methods across eight fixtures, compare
every event field and metadata value, verify byte totals and replay counts, exercise malformed
metadata and unsupported values, and check repeated cleanup. They also test that normal return
with unread bytes cannot masquerade as malformed-input rejection. Repeat them against the
exact generated workload bundle before accepting measured results.

The IBufferWriter arms allocate an ArrayBufferWriter inside each invocation. Their separate
fixture buffer does not establish zero allocation. Append/replay arms perform serialization
loops without database I/O. Source-generated fixture metadata and managed diagnostic checks
do not establish NativeAOT execution or a general serializer speedup.

`.NET 10.0` | Discover the selected method, job and parameter population from the compiled executable.

---

## Table of Contents

1. [Overview](#overview)
2. [Quick Start](#quick-start)
3. [Benchmark Categories](#benchmark-categories)
4. [Diagnostic Slowdown Isolation](#7-diagnostic-slowdown-isolation-benchmarks)
5. [Running Benchmarks](#running-benchmarks)
6. [Performance Targets](#performance-targets)
7. [Interpreting Results](#interpreting-results)
8. [Comparative Analysis](#comparative-analysis)
9. [Infrastructure](#infrastructure)
10. [Contributing](#contributing)

---

## Overview

This benchmark suite provides:

- ✅ **Core Framework Benchmarks** - Event Sourcing, Outbox, Pipeline, Serialization
- ✅ **Competitive Analysis** - Direct comparison with MediatR and Wolverine
- ✅ **Performance Baselines** - Regression detection and continuous monitoring
- ✅ **Real-World Scenarios** - SQL Server, concurrency, batching, large payloads
- ✅ **Memory Profiling** - Gen0/Gen1 collections, allocations, GC pressure

**Target Runtime**: .NET 10.0

**Infrastructure**: BenchmarkDotNet + Testcontainers (SQL Server 2022)

---

## Quick Start

### Open Benchmark Selection

Opening the switcher does not prove that every benchmark executes. Use compiled discovery to account for the population and run bounded subsets with preserved commands and evidence.

```bash
# From repository root
cd benchmarks/Excalibur.Dispatch.Benchmarks
dotnet run -c Release
```

### Run Comparative + Diagnostics Matrix (Recommended for Doc Sync)

```bash
# From repository root
pwsh ./eng/run-benchmark-matrix.ps1
```

This runs the comparative + diagnostics class matrix sequentially, writes per-class logs to
`benchmarks/runs/BenchmarkDotNet.Artifacts/results/run-<Class>-<timestamp>.log`, and emits a matrix summary:

- `benchmarks/runs/BenchmarkDotNet.Artifacts/results/benchmark-matrix-summary-<timestamp>.json`
- `benchmarks/runs/BenchmarkDotNet.Artifacts/results/benchmark-matrix-summary-<timestamp>.md`

Useful flags:

```bash
# Comparative-only classes
pwsh ./eng/run-benchmark-matrix.ps1 -ComparativeOnly

# Diagnostics-only classes
pwsh ./eng/run-benchmark-matrix.ps1 -DiagnosticsOnly

# Quick smoke subset
pwsh ./eng/run-benchmark-matrix.ps1 -CiSmoke -NoBuild -NoRestore

# Focused parity rerun (MediatR + routing-first only, per-class logs)
pwsh ./eng/run-benchmark-matrix.ps1 -NoBuild -NoRestore -Classes MediatRComparisonBenchmarks,RoutingFirstParityBenchmarks,WolverineComparisonBenchmarks,MassTransitComparisonBenchmarks -ArtifactsPath ./benchmarks/runs/BenchmarkDotNet.Artifacts.FullRefresh-20260219

# Keep verbose framework logs (default is quiet warning-level logs)
pwsh ./eng/run-benchmark-matrix.ps1 -VerboseFrameworkLogs
```

### Run Specific Category

```bash
# Event Sourcing benchmarks only
dotnet run -c Release -- --filter "*EventAppend*"

# Comparative benchmarks (MediatR + Wolverine)
dotnet run -c Release -- --filter "*Comparison*"

# Outbox pattern benchmarks
dotnet run -c Release -- --filter "*Outbox*"

# Diagnostic slowdown isolation suites
dotnet run -c Release -- --filter "*DispatchHotPathBreakdownBenchmarks*"
dotnet run -c Release -- --filter "*MiddlewareCostCurveBenchmarks*"
dotnet run -c Release -- --filter "*HandlerResolutionBenchmarks*"
dotnet run -c Release -- --filter "*ActivationStrategyBenchmarks*"
dotnet run -c Release -- --filter "*HandlerFanOutBenchmarks*"
dotnet run -c Release -- --filter "*FanOutColdDecompositionBenchmarks*"
# Note: FanOutColdDecompositionBenchmarks uses a dedicated cold-start config (`diag-cold`) for lower-noise cold-path measurements.
dotnet run -c Release -- --filter "*FanOutBehaviorMatrixBenchmarks*"
dotnet run -c Release -- --filter "*TransportAdapterPhaseBenchmarks*"
dotnet run -c Release -- --filter "*TransportConcurrencyBreakdownBenchmarks*"
dotnet run -c Release -- --filter "*FailurePathBenchmarks*"
dotnet run -c Release -- --filter "*RetryPolicyMicroBenchmarks*"
dotnet run -c Release -- --filter "*CancellationCostBenchmarks*"
dotnet run -c Release -- --filter "*DispatchContextCostBenchmarks*"
dotnet run -c Release -- --filter "*AllocationHotspotBenchmarks*"
dotnet run -c Release -- --filter "*ConcurrencyContentionBenchmarks*"
dotnet run -c Release -- --filter "*LongRunAllocationGcBenchmarks*"
dotnet run -c Release -- --filter "*HandlerInvokerPathBenchmarks*"
```

### View Results

Results are automatically exported to `benchmarks/runs/BenchmarkDotNet.Artifacts/results/`:

- **HTML**: Interactive charts and tables
- **CSV**: Machine-readable data
- **Markdown**: GitHub-friendly summaries

---

## Benchmark Categories

### 1. Baseline Benchmarks

**File**: `BaselineBenchmarks.cs`

Simple infrastructure validation benchmarks to verify BenchmarkDotNet setup.

| Benchmark | Description |
|-----------|-------------|
| `StringConcatenation` | Baseline string operations |
| `StringInterpolation` | String interpolation performance |
| `StringFormat` | String.Format performance |

**Purpose**: Sanity check for benchmark infrastructure (MemoryDiagnoser, exporters, statistical analysis).

---

### 2. Event Sourcing Benchmarks

**Directory**: `Patterns/`

Comprehensive benchmarks for event store operations using SQL Server.

#### EventAppendBenchmarks.cs

| Benchmark | Payload Size | Target (P50/P95) |
|-----------|--------------|------------------|
| `AppendSingleEvent` | 1KB | < 10ms / < 20ms |
| `AppendTenEvents` | 10KB | < 50ms / < 100ms |
| `AppendHundredEvents` | 100KB | < 100ms / < 200ms |
| `AppendThousandEvents` | 1MB | < 500ms / < 1000ms |
| `AppendConcurrentTenAggregates` | 10KB (concurrent) | < 100ms / < 200ms |

#### AggregateLoadBenchmarks.cs

| Benchmark | Event Count | Target (P50/P95) |
|-----------|-------------|------------------|
| `LoadAggregateSmall` | 10 events | < 50ms / < 100ms |
| `LoadAggregateMedium` | 100 events | < 100ms / < 200ms |
| `LoadAggregateLarge` | 1000 events | < 500ms / < 1000ms |
| `LoadAggregateConcurrentTen` | 10 events (concurrent) | < 100ms / < 200ms |

**Infrastructure**: SQL Server 2022 (Testcontainers), SqlServerEventStore

**Key Metrics**: Append latency, load latency, memory allocations, GC collections

---

### 3. Outbox Pattern Benchmarks

**Directory**: `Patterns/`

Transactional outbox pattern performance for reliable message delivery.

#### OutboxStagingBenchmarks.cs

| Benchmark | Messages | Target (P50/P95) |
|-----------|----------|------------------|
| `StageSingleMessage` | 1 | < 5ms / < 10ms |
| `StageTenMessages` | 10 | < 20ms / < 40ms |
| `StageHundredMessages` | 100 | < 50ms / < 100ms |
| `StageThousandMessages` | 1000 | < 200ms / < 400ms |
| `ConcurrentStageTenTransactions` | 10 (concurrent) | < 50ms / < 100ms |
| `StageLargePayload` | 1MB payload | < 20ms / < 40ms |

#### OutboxPollingBenchmarks.cs

| Benchmark | Messages | Target (P50/P95) |
|-----------|----------|------------------|
| `PollEmptyOutbox` | 0 | < 5ms / < 10ms |
| `PollTenMessages` | 10 | < 10ms / < 20ms |
| `PollHundredMessages` | 100 | < 50ms / < 100ms |
| `PollThousandMessages` | 1000 | < 200ms / < 400ms |
| `RapidPolling` | 10 polls | < 50ms / < 100ms |

#### OutboxPublishingBenchmarks.cs

| Benchmark | Scenario | Target (P50/P95) |
|-----------|----------|------------------|
| `PublishSingleMessage` | 1 message | < 5ms / < 10ms |
| `PublishTenMessages` | 10 messages | < 20ms / < 40ms |
| `PublishHundredMessages` | 100 messages | < 50ms / < 100ms |
| `PublishWithRetry` | Retry cycle | < 10ms / < 20ms |
| `PublishToDeadLetter` | Dead letter | < 10ms / < 20ms |
| `PublishBatchWithRetries` | Batch retry | < 100ms / < 200ms |

**Infrastructure**: SQL Server 2022 (Testcontainers), SqlServerOutboxStore

**Key Metrics**: Staging latency, polling efficiency, publish throughput, retry overhead

---

### 4. Pipeline Benchmarks

**Directory**: `Core/`

Core message dispatch pipeline performance.

#### HandlerInvocationBenchmarks.cs

| Benchmark | Handlers | Target (P50/P95) |
|-----------|----------|------------------|
| `InvokeSingleActionHandler` | 1 | < 1ms / < 2ms |
| `InvokeSingleEventHandler` | 1 | < 1ms / < 2ms |
| `InvokeMultipleEventHandlers` | 5 | < 5ms / < 10ms |
| `InvokeTenEventHandlers` | 10 | < 10ms / < 20ms |

#### MiddlewareChainBenchmarks.cs

| Benchmark | Middleware | Target (P50/P95) |
|-----------|------------|------------------|
| `NoMiddleware` | 0 (baseline) | < 1ms / < 2ms |
| `SingleMiddleware` | 1 | < 2ms / < 4ms |
| `FiveMiddleware` | 5 | < 5ms / < 10ms |
| `TenMiddleware` | 10 | < 10ms / < 20ms |

#### PipelineOrchestrationBenchmarks.cs

| Benchmark | Scenario | Target (P50/P95) |
|-----------|----------|------------------|
| `FullPipelineAction` | Full pipeline (action) | < 5ms / < 10ms |
| `FullPipelineEvent` | Full pipeline (event) | < 5ms / < 10ms |
| `PipelineWithContextPropagation` | Context propagation | < 5ms / < 10ms |
| `PipelineWithCancellation` | Cancellation support | < 5ms / < 10ms |

**Infrastructure**: In-memory.

**Key Metrics**: Handler invocation latency, middleware overhead, context propagation cost

---

### 5. Serialization Benchmarks

**Directory**: `Serialization/`

Serialization performance for message payloads (JSON, MemoryPack, upcasting, encryption).

#### JsonSerializationBenchmarks.cs

| Benchmark | Payload | Target (P50/P95) |
|-----------|---------|------------------|
| `SerializeSmallPayload` | 1KB | < 1ms / < 2ms |
| `DeserializeSmallPayload` | 1KB | < 1ms / < 2ms |
| `RoundTripSmallPayload` | 1KB | < 2ms / < 4ms |
| `SerializeMediumPayload` | 10KB | < 5ms / < 10ms |
| `DeserializeMediumPayload` | 10KB | < 5ms / < 10ms |
| `RoundTripMediumPayload` | 10KB | < 10ms / < 20ms |
| `SerializeLargePayload` | 100KB | < 20ms / < 40ms |
| `DeserializeLargePayload` | 100KB | < 20ms / < 40ms |
| `RoundTripLargePayload` | 100KB | < 40ms / < 80ms |

**Infrastructure**: System.Text.Json

**Key Metrics**: Serialization speed, deserialization speed, round-trip efficiency, allocations

---

### 6. Comparative Benchmarks

**Directory**: `Comparative/`

Head-to-head performance comparison with leading .NET messaging frameworks.

#### MediatRComparisonBenchmarks.cs

**Framework Versions**: Record the exact resolved Excalibur and MediatR package/build versions from the selected build and preserved report. Historical results retain their captured versions.

**Categories**:

1. **Handler Invocation (Hot Path)**
   - `Dispatch_SingleCommandHandler` vs `MediatR_SingleCommandHandler`
   - `Dispatch_NotificationMultipleHandlers` (3 handlers) vs `MediatR_NotificationMultipleHandlers`
   - `Dispatch_QueryWithReturnValue` vs `MediatR_QueryWithReturnValue`

2. **Concurrent Operations**
   - `Dispatch_ConcurrentCommands10` vs `MediatR_ConcurrentCommands10`
   - `Dispatch_ConcurrentCommands100` vs `MediatR_ConcurrentCommands100`

**Key Findings**:
- Excalibur uses explicit benchmark `AddDispatch(builder => ...)` options (light-mode equivalent, no hidden defaults)
- Inspect each arm's handler work, result consumption, context handling and completion boundary before comparing; fixture labels alone do not establish equivalent work.

Historical values (February 19, 2026):

| Scenario | Dispatch | MediatR |
|----------|----------|---------|
| Single command handler | 118.79 ns | 40.92 ns |
| Notification to 3 handlers | 154.47 ns | 96.10 ns |
| Query with return value | 126.63 ns | 49.29 ns |
| 10 concurrent commands | 1,244.58 ns | 497.81 ns |
| 100 concurrent commands | 12,107.20 ns | 4,797.88 ns |

#### RoutingFirstParityBenchmarks.cs

Scenarios for MediatR + transport replacement patterns where routing is precomputed before dispatch.

Methodology and intent:
- Precompute `IMessageContext.RoutingDecision` before dispatch to isolate routing-first branch overhead.
- Measure local command/query and remote event publish branches in the same benchmark fixture.
- Model transport parity using provider-specific remote buses (`aws-sqs`, `azure-servicebus`, `kafka`, `rabbitmq`) without network I/O.

Historical values (February 19, 2026):

| Scenario | Mean |
|----------|------|
| `Dispatch_PreRoutedLocalCommand` | 106.0 ns |
| `Dispatch_PreRoutedLocalQuery` | 141.3 ns |
| `Dispatch_PreRoutedRemoteEvent_AwsSqs` | 183.3 ns |
| `Dispatch_PreRoutedRemoteEvent_AzureServiceBus` | 191.8 ns |
| `Dispatch_PreRoutedRemoteEvent_Kafka` | 189.1 ns |
| `Dispatch_PreRoutedRemoteEvent_RabbitMq` | 184.1 ns |
| `Dispatch_PreRoutedRemoteEvent_Kafka_Throughput` | 253.2 ns |
| `Dispatch_PreRoutedRemoteEvent_Kafka_Retry` | 240.5 ns |
| `Dispatch_PreRoutedRemoteEvent_Kafka_Poison` | 228.3 ns |
| `Dispatch_PreRoutedRemoteEvent_Kafka_Observability` | 321.2 ns |
| `Dispatch_PreRoutedRemoteEvent_RabbitMq_Throughput` | 250.9 ns |
| `Dispatch_PreRoutedRemoteEvent_RabbitMq_Retry` | 242.3 ns |
| `Dispatch_PreRoutedRemoteEvent_RabbitMq_Poison` | 232.2 ns |
| `Dispatch_PreRoutedRemoteEvent_RabbitMq_Observability` | 321.4 ns |

#### WolverineComparisonBenchmarks.cs

**Framework Versions**: Record the exact resolved Excalibur and Wolverine package/build versions from the selected build and preserved report. Historical results retain their captured versions.

**Categories**:

1. **Handler Invocation**
   - `Dispatch_SingleCommandHandler` vs `Wolverine_SingleCommandHandler`
   - `Dispatch_NotificationMultipleHandlers` (3 handlers) vs `Wolverine_NotificationMultipleHandlers`
   - `Dispatch_QueryWithReturnValue` vs `Wolverine_QueryWithReturnValue`

2. **Concurrent Operations**
   - `Dispatch_ConcurrentCommands10` vs `Wolverine_ConcurrentCommands10`
   - `Dispatch_ConcurrentCommands100` vs `Wolverine_ConcurrentCommands100`

3. **Async Message Handling**
   - `Dispatch_AsyncMessageHandling` vs `Wolverine_AsyncMessageHandling`

**Key Findings**:
- Wolverine specializes in async message handling with durable messaging
- Excalibur focuses on lightweight in-process dispatch
- Benchmarks highlight different architectural approaches

**Competitive Positioning**:

| Scenario | Excalibur Strength | Competitor Strength |
|----------|----------------------------|---------------------|
| In-Process Dispatch | Measure the selected workload and configuration | MediatR: Mature ecosystem |
| Event Sourcing | ✅ Native support | Both: No native support |
| Outbox Pattern | ✅ Native support | Both: Third-party libraries |
| Async Messaging | Excalibur framework | Wolverine: Advanced features |
| Memory Efficiency | Measure allocations for the selected workload | Measure the equivalent workload |

---

### 7. Diagnostic Slowdown Isolation Benchmarks

**Directory**: `Diagnostics/`

These suites focus on root-cause analysis when end-to-end comparative results regress.

**Historical matrix run**: February 19, 2026 (`class-loop total time: 01:13:06.6268006`, `executed benchmarks: 317`). The following values belong to that historical epoch; they are not measurements of the current checkout.

#### DispatchHotPathBreakdownBenchmarks.cs

| Benchmark Area | Purpose |
|----------------|---------|
| Dispatcher entry | Isolate dispatch front-door overhead |
| Middleware invoker | Measure chain invocation overhead independent of handler logic |
| Final dispatch handler | Quantify route selection + final publish path cost |
| Local message bus | Measure handler dispatch and cache-hit bypass costs |
| Handler activator/invoker | Separate DI activation from invocation overhead |
| Handler registry lookup | Track lookup hit-path overhead |

Historical February 19 values:

| Measurement | Mean | Allocated |
|-------------|------|-----------|
| Dispatcher: Single command | 100.092 ns | 160 B |
| Dispatcher: Query with response | 128.962 ns | 392 B |
| MiddlewareInvoker: Direct invoke | 59.696 ns | 280 B |
| FinalDispatchHandler: Action | 142.505 ns | 304 B |
| LocalMessageBus: Send action | 81.292 ns | 88 B |
| HandlerActivator: Activate | 45.335 ns | 24 B |
| HandlerActivator: Activate (precreated context) | 19.957 ns | 24 B |
| HandlerInvoker: Invoke | 8.557 ns | 0 B |
| HandlerRegistry: Lookup | 3.472 ns | 0 B |

#### HandlerInvokerPathBenchmarks.cs

Historical February 19 fixture values, retained for provenance. The current fixture repair
uses public registration and a fallback guard; its October 19 measurements appear in
[Handler invoker fixture verification](#handler-invoker-fixture-verification). The fixture
epochs are not a before/after production performance comparison.

| Measurement | Mean | Allocated |
|-------------|------|-----------|
| HandlerInvoker: precompiled cache-hit | 31.05 ns | 96 B |
| HandlerInvoker: runtime fallback (cached) | 31.71 ns | 96 B |

#### MiddlewareCostCurveBenchmarks.cs

| Dimension | Values |
|-----------|--------|
| Middleware depth | 0, 1, 3, 5, 10 |
| Message shape | Command, Query, Event |
| Cache mode | Hit, Miss |

Purpose: produce a cost curve that exposes incremental overhead per middleware layer.

February 19 historical depth curve (depth 0 vs depth 10):

| Scenario | Depth 0 | Depth 10 | Allocated (depth 0 -> 10) |
|----------|---------|----------|-----------------------------|
| Command (miss) | 123.0 ns | 1,112.6 ns | 592 B -> 4600 B |
| Command (hit) | 172.9 ns | 1,102.2 ns | 832 B -> 4664 B |
| Query (miss) | 162.6 ns | 1,142.4 ns | 824 B -> 4704 B |
| Query (hit) | 215.0 ns | 1,081.2 ns | 1064 B -> 4536 B |
| Event (miss) | 156.3 ns | 1,185.0 ns | 616 B -> 4672 B |
| Event (hit) | 154.7 ns | 1,108.9 ns | 616 B -> 4672 B |

#### HandlerResolutionBenchmarks.cs + HandlerFanOutBenchmarks.cs

| Dimension | Values |
|-----------|--------|
| Handler lifetime | Transient, Scoped, Singleton |
| Registry lookup | Warm hit, cold miss |
| Fan-out counts | 1, 3, 10, 50 handlers |

Purpose: isolate resolution pressure and event fan-out scaling.

February 19 historical values:

| Measurement | Mean |
|-------------|------|
| Resolve action handler (Transient) | 6.944 ns |
| Resolve action handler (Scoped) | 73.188 ns |
| Resolve action handler (Singleton) | 5.661 ns |
| Dispatch command (Transient) | 109.877 ns |
| Dispatch command (Scoped) | 100.967 ns |
| Dispatch command (Singleton) | 108.866 ns |

| Event handlers | Warm dispatch | Cold dispatch |
|----------------|---------------|---------------|
| 1 | 90.93 ns | 91.21 ns |
| 3 | 143.75 ns | 145.94 ns |
| 10 | 322.83 ns | 325.75 ns |
| 50 | 1,579.10 ns | 1,595.75 ns |

#### TransportAdapterPhaseBenchmarks.cs

| Phase | Description |
|-------|-------------|
| Context mapping | `DefaultMessageMapper` conversion |
| Serialization | `DispatchJsonSerializer` payload serialization |
| Publish | `InMemoryTransportAdapter.SendAsync` |
| Receive + dispatch | `InMemoryTransportAdapter.ReceiveAsync` |
| Ack tracking | In-memory acknowledgment bookkeeping |

Purpose: split adapter-phase costs by payload size and concurrency.

February 19 historical values:

| Phase | Mean range | Notes |
|-------|------------|-------|
| Map transport context | 485.87-501.63 ns | Stable across payload/concurrency |
| Serialize payload | 199.14-9,545.53 ns | Valid rows across all payload/concurrency combinations |
| Publish to in-memory adapter | 9,181.69-9,595.13 ns | Stable across payload/concurrency |
| Receive + dispatch | 256.80-262.36 ns | Stable across payload/concurrency |
| Publish+receive concurrent | 296.50-2,150.33 ns | Concurrency-sensitive; improvement was an original historical interpretation, not a current verified gain |
| Ack tracking (in-memory) | 50.63-56.93 ns | Stable |

#### FailurePathBenchmarks.cs

| Failure Mode | Description |
|--------------|-------------|
| Retry success path | Transient failures recovered within retry budget |
| Retry exhausted path | Persistent failure and retry exhaustion cost |
| Faulting handler | Exception propagation overhead |
| Cancellation in-flight / pre-canceled | Cancellation overhead split by cancellation mode |
| Dead-letter store | Store/query/replay marker operations |

Purpose: quantify overhead in non-happy-path execution.

February 19 historical values:

| Failure mode | Mean | Allocated |
|--------------|------|-----------|
| Retry: succeeds on third attempt | 30,846,810.9 ns | 1176 B |
| Retry overhead: succeeds on third attempt (zero delay) | 2,981.5 ns | 728 B |
| Retry: exhausted failures | 30,839,850.0 ns | 2946 B |
| Retry overhead: exhausted failures (zero delay) | 7,615.3 ns | 2208 B |
| Dispatch: faulting handler | 2,019.4 ns | 1416 B |
| Dispatch: cancellation in-flight | 8,009.9 ns | 2930 B |
| Dispatch: pre-canceled token | 2,608.6 ns | 1040 B |
| Dead-letter: store message | 634.6 ns | 2352 B |
| Dead-letter: query + replay marker | 1,092.2 ns | 3120 B |

#### LongRunAllocationGcBenchmarks.cs

| Metric | Description |
|--------|-------------|
| Throughput | Operations/sec over sustained windows |
| Latency p50/p95/p99 | Distribution-focused latency signals |
| Allocated bytes/op | Per-operation allocation pressure |
| Gen0 collections/sec | GC churn under sustained load |

These are diagnostic scalars returned by the methods. Ordinary BenchmarkDotNet columns measure
the entire outer batch and do not automatically report these returned values.

Purpose: sustained-window diagnostics for tail-latency and GC behavior.

February 19 historical values:

| Operation count | Window duration mean | Allocated |
|-----------------|----------------------|-----------|
| 10,000 | 4.527 ms | 13.96 MB |
| 50,000 | 22.769 ms | 69.82 MB |
| 100,000 | 45.731 ms | 139.64 MB |

That historical report records method-level batch timing by operation count. Trend comparisons require matched workload, configuration and source evidence.

---

## Running Benchmarks

### Prerequisites

- **Repository-pinned .NET SDK** and the recorded runtime/package versions for the intended comparison
- **Docker** (for SQL Server Testcontainers)
- **Release mode** (required for accurate results)

### Discover This Benchmark Host

Follow the [bounded Release subset guide](BENCHMARKS.md) and [repository runbook](../RUNBOOK.md). Build under the serialized slot before measurement, then list the built host's available methods:

```bash
cd benchmarks/Excalibur.Dispatch.Benchmarks
dotnet bin/Release/net10.0/Excalibur.Dispatch.Benchmarks.dll --list flat
```

This is discovery for one host, not execution or a repository-wide census. Expand parameters and jobs for each selected configuration, including benchmarks in other projects. An unfiltered invocation can prompt for selection; it does not prove that all cases ran.

### Comparative + Diagnostics Matrix

```bash
# From the repository root: inspect options before selecting a bounded subset
Get-Help ./eng/run-benchmark-matrix.ps1 -Detailed
```

The matrix runner provides:
- Avoids interactive benchmark selection prompts.
- Avoids overwhelming Wolverine/MassTransit info logs by default.
- Preserves one log file per class for post-failure diagnosis.
- Produces a row-count summary to reconcile against the exact expanded selection. Counts alone do not establish successful measurements or valid comparisons.

Earlier duration estimates were **10–15 minutes**, or **65–80 minutes** for the diagnostics matrix. These are unverified historical estimates, not bounds for the current population. Use small sequential subsets with explicit time, process-tree memory and log limits. Verify bounded retention before outbox or other growing-store workloads. Keep builds, tests, profiling, source edits and other benchmarks outside measurement windows.

### Specific Benchmark Class

The commands below illustrate filter selection, not a controlled campaign protocol. `dotnet run` can build; use the separately built, frozen binary as shown in the bounded guide for measurements. A class filter can expand to many parameter/job cases and is not necessarily a bounded subset.

```bash
# Event Sourcing only
dotnet run -c Release -- --filter "*EventAppendBenchmarks*"

# Outbox only
dotnet run -c Release -- --filter "*OutboxStagingBenchmarks*"

# Comparative only
dotnet run -c Release -- --filter "*ComparisonBenchmarks*"

# Hot-path breakdown only
dotnet run -c Release -- --filter "*DispatchHotPathBreakdownBenchmarks*"

# Middleware cost curve only
dotnet run -c Release -- --filter "*MiddlewareCostCurveBenchmarks*"

# Failure-path diagnostics only
dotnet run -c Release -- --filter "*FailurePathBenchmarks*"

# Retry policy diagnostics only
dotnet run -c Release -- --filter "*RetryPolicyMicroBenchmarks*"

# Transport concurrency breakdown only
dotnet run -c Release -- --filter "*TransportConcurrencyBreakdownBenchmarks*"

# Long-run GC/allocation diagnostics only
dotnet run -c Release -- --filter "*LongRunAllocationGcBenchmarks*"

# Handler invoker path diagnostics only
dotnet run -c Release -- --filter "*HandlerInvokerPathBenchmarks*"
```

### Filter by Method Name

```bash
# All "Append" benchmarks across all classes
dotnet run -c Release -- --filter "*Append*"

# All concurrent benchmarks
dotnet run -c Release -- --filter "*Concurrent*"
```

### Export Formats

Results are automatically exported to `benchmarks/runs/BenchmarkDotNet.Artifacts/results/`:

```
benchmarks/runs/BenchmarkDotNet.Artifacts/
└── results/
    ├── Excalibur.Dispatch.Benchmarks.Patterns.EventAppendBenchmarks-report.html
    ├── Excalibur.Dispatch.Benchmarks.Patterns.EventAppendBenchmarks-report.csv
    ├── Excalibur.Dispatch.Benchmarks.Patterns.EventAppendBenchmarks-report.md
    ├── Excalibur.Dispatch.Benchmarks.Comparative.MediatRComparisonBenchmarks-report.html
    └── ... (one set per benchmark class)
```

---

## Performance Targets

Performance targets from `management/specs/testing-and-benchmarking-strategy-spec.md`:

### Event Sourcing

| Operation | Target (P50) | Target (P95) |
|-----------|--------------|--------------|
| Event Append (SQL Server) | < 10ms | < 20ms |
| Aggregate Load (100 events) | < 100ms | < 200ms |
| Snapshot Creation | < 50ms | < 100ms |

### Outbox Pattern

| Operation | Target (P50) | Target (P95) |
|-----------|--------------|--------------|
| Outbox Staging | < 5ms | < 10ms |
| Batch Polling (100 messages) | < 50ms | < 100ms |
| Message Publishing | < 20ms per message | < 40ms per message |

### Core Messaging

| Operation | Target (P50) | Target (P95) |
|-----------|--------------|--------------|
| Dispatch Latency (in-memory) | < 1ms | < 2ms |
| Dispatch Latency (with persistence) | < 10ms | < 20ms |
| Throughput | 10,000+ msg/sec | - |
| Memory Overhead | < 500KB per 1,000 messages | - |

**Note**: Targets are guidelines for v1.0. Actual results may vary based on hardware and workload.

---

## Interpreting Results

### Understanding BenchmarkDotNet Output

**Console Output Example**:

```
| Method                  | Mean      | Error    | StdDev   | Median    | Allocated |
|------------------------ |----------:|---------:|---------:|----------:|----------:|
| AppendSingleEvent       |  8.234 ms | 0.145 ms | 0.128 ms |  8.201 ms |   1.23 KB |
| AppendTenEvents         | 42.567 ms | 0.832 ms | 0.778 ms | 42.412 ms |  12.45 KB |
```

**Key Columns**:

- **Mean**: Average execution time (primary metric)
- **Error**: Half of 99.9% confidence interval
- **StdDev**: Standard deviation of measurements
- **Median**: Middle value (50th percentile)
- **Allocated**: Total memory allocated per operation

### Performance Analysis

#### ✅ Good Performance Indicators

1. **Mean**: Report the measured mean and its uncertainty; mean is not P50.
2. **StdDev**: Report within-process spread; assess reproducibility with independent processes and predeclared comparison limits.
3. **Low Allocated**: Minimal memory allocations (especially hot paths)
4. **Percentiles**: Establish P50/P95 targets from an appropriate latency distribution; do not derive P95 from Mean + 2*StdDev.

#### ⚠️ Warning Signs

1. **Distribution warnings**: Investigate spread and outliers alongside independent-process variation; no universal percentage establishes consistency.
2. **High Allocated**: Unexpected memory pressure (GC impact)
3. **P95 > Target**: Unacceptable tail latency

### Memory Diagnostics

BenchmarkDotNet's displayed `Gen0`, `Gen1` and `Gen2` columns report collections
per **1,000 operations**, not per operation. Raw JSON collection counts have their
own operation denominators; do not interpret them as the displayed normalized values.
See the [MemoryDiagnoser documentation](https://benchmarkdotnet.org/articles/configs/diagnosers.html).

Interpret collections alongside allocation, pause behavior, workload size and the
configured GC mode. A Gen1 or Gen2 collection is not automatically a failed benchmark;
use matched repetitions and application requirements to assess its impact.

### Comparative Analysis

**Ratio Column** (comparative benchmarks only):

The numbers below illustrate report interpretation; they are not current-source measurements.

```
| Method                          | Mean      | Ratio |
|-------------------------------- |----------:|------:|
| Dispatch_SingleCommandHandler   | 118.79 ns | 1.00  | (baseline)
| MediatR_SingleCommandHandler    | 40.92 ns  | 0.34  | (faster)
```

- **Ratio = 1.00**: Baseline (Excalibur)
- **Ratio < 1.00**: Lower reported mean than the baseline in this comparison
- **Ratio > 1.00**: Higher reported mean than the baseline in this comparison

**Interpreting Competitive Results**:

A ratio describes this comparison; equivalence or advantage requires matched work,
configuration and uncertainty across repetitions. Fixed ratio bands alone do not
establish statistical or practical significance.

---

## Comparative Analysis

### Market Positioning

Excalibur competes in the **.NET messaging framework** space:

**Primary Competitors**:
1. **MediatR** (in-process request and notification dispatch)
2. **Wolverine** (modern alternative, advanced async features)

**Feature overview** (capabilities and measured performance require separate evidence):

The historical tables do not establish a current performance ranking. The October
refresh remains incomplete; failures and timing variance are still under
investigation. Compare only matched verified WarmPath workloads, not standalone
fixture timings or feature availability.

| Feature | Excalibur | MediatR | Wolverine |
|---------|-------------------|---------|-----------|
| **Event Sourcing** | ✅ Native (SqlServerEventStore) | ❌ No | ❌ No |
| **Outbox Pattern** | ✅ Native (SqlOutboxStore) | ❌ No | ✅ Limited |
| **In-Process Dispatch** | Current ranking unverified | Current ranking unverified | Current ranking unverified |
| **Memory Efficiency** | Match the measured workload | Match the measured workload | Match the measured workload |
| **Async Messaging** | ⚠️ Framework layer | ❌ No | ✅ Advanced |
| **CloudEvents** | ✅ Native support | ❌ No | ❌ No |
| **Multi-Cloud** | ✅ AWS/Azure/GCP | ❌ No | ⚠️ Limited |

### When to Choose Excalibur

**Best Use Cases**:
- ✅ **Event-sourced systems** (native aggregate support)
- ✅ **Reliable messaging** (transactional outbox)
- ✅ **Cloud-native applications** (CloudEvents, multi-cloud)
- **In-process dispatch** (measure the selected workload and configuration)
- ✅ **DDD/CQRS architectures** (opinionated patterns)

**When to Choose Competitors**:
- **MediatR**: Mature ecosystem, existing integrations, simple CQRS
- **Wolverine**: Advanced async messaging, durable queues, scheduling

### Benchmark Methodology

**Fair Comparison Requirements**:

Inspect each captured runtime, job, diagnoser, handler behavior and configuration.
Do not assume every fixture has identical settings or performs equivalent completed
work. Disclose middleware, return-value semantics, queueing, correlation/tracking work,
and whether setup, cold-start or steady-state execution is being measured.

**What a Fixture Can Measure**:

- Its configured dispatch, handler-resolution, invocation and result-handling work
- Allocations when the selected diagnoser and execution mode report them
- Task-batch execution; batches of 10 or 100 tasks alone do not establish overlapping execution or scalability

**What We Don't Measure**:
- Application logic complexity (all handlers are minimal)
- Database operations (handled separately in Event Sourcing/Outbox benchmarks)
- Network latency (in-process benchmarks only)

---

## Infrastructure

### BenchmarkDotNet Configuration

**Runtime**: .NET 10.0 (`RuntimeMoniker.Net100`)

**Attributes**:
- `[MemoryDiagnoser]`: Tracks Gen0/Gen1/Gen2 collections, allocations
- `[SimpleJob]`: Single runtime configuration (Release mode)
- `[Baseline = true]`: Marks baseline for comparative analysis

**Exporters** (configured in `Program.cs`):
- `MarkdownExporter`: GitHub-friendly tables
- `CsvExporter`: Machine-readable data
- `HtmlExporter`: Interactive charts

### Testcontainers (SQL Server)

**Image**: `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04`

**Usage**: Event Sourcing and Outbox benchmarks

**Lifecycle**:
1. `[GlobalSetup]`: Start container, create schema, initialize stores
2. Benchmarks run (warm-up + measurement iterations)
3. `[GlobalCleanup]`: Stop container, dispose resources

**Setup Duration**:
Record setup duration separately; image availability, network, container engine and machine
resources affect download and startup time.

### Test Data

**Event Payloads**:
- **Small**: 1KB (typical domain event)
- **Medium**: 10KB (aggregate with metadata)
- **Large**: 100KB (complex aggregate)
- **Extra Large**: 1MB (stress test)

**Outbox Messages**:
- **Standard**: 1KB JSON payload
- **Large**: 1MB payload (edge case)
- **Metadata**: UserId, TenantId, CorrelationId (real-world structure)

---

## Contributing

### Adding New Benchmarks

1. **Create benchmark class** in appropriate directory:
   - `Patterns/` - Event sourcing, outbox, transport, delivery guarantee operations
   - `Core/` - Core dispatch pipeline, middleware, handler invocation
   - `Serialization/` - Serialization/deserialization (JSON, MemoryPack, encryption, upcasting)
   - `Comparative/` - Competitor comparisons (MediatR, Wolverine, MassTransit)
   - `Optimization/` - Memory allocation, AOT compatibility, pooling

2. **Use standard attributes**:
   ```csharp
   [MemoryDiagnoser]
   [SimpleJob(RuntimeMoniker.Net100)]
   public class MyNewBenchmarks
   {
       [Benchmark(Baseline = true)]
       public void MyBaselineBenchmark() { }

       [Benchmark]
       public void MyComparisonBenchmark() { }
   }
   ```

3. **Follow naming conventions**:
   - Class: `{Category}{Operation}Benchmarks.cs` (e.g., `OutboxStagingBenchmarks.cs`)
   - Method: `{Action}{Scenario}` (e.g., `AppendSingleEvent`, `PollTenMessages`)

4. **Document performance targets**:
   ```csharp
   /// <remarks>
   /// Performance Targets:
   /// - Operation X: < 10ms (P50), < 20ms (P95)
   /// </remarks>
   ```

5. **Update this README**:
   - Add to appropriate benchmark category section
   - Document new benchmark methods and targets
   - Update total benchmark count

### Running Benchmarks in CI/CD

**Example GitHub Actions**:

```yaml
- name: Run MediatR Local Parity Gate
  run: |
    pwsh ./eng/run-benchmark-matrix.ps1 -NoBuild -NoRestore -Classes MediatRComparisonBenchmarks,RoutingFirstParityBenchmarks -ArtifactsPath ./benchmarks/runs/BenchmarkDotNet.Artifacts.MediatRParity
    pwsh ./eng/validate-performance-gates.ps1 -Gate MediatRLocalParity -ResultsPath ./benchmarks/runs/BenchmarkDotNet.Artifacts.MediatRParity/results

- name: Run Transport Comparison Gate
  run: |
    pwsh ./eng/run-benchmark-matrix.ps1 -NoBuild -NoRestore -Classes WolverineComparisonBenchmarks,MassTransitComparisonBenchmarks -ArtifactsPath ./benchmarks/runs/BenchmarkDotNet.Artifacts.TransportComparison
    pwsh ./eng/validate-performance-gates.ps1 -Gate TransportComparison -ResultsPath ./benchmarks/runs/BenchmarkDotNet.Artifacts.TransportComparison/results

- name: Run Comparative + Diagnostics Matrix
  run: |
    pwsh ./eng/run-benchmark-matrix.ps1 -NoBuild -NoRestore
    # Summary: benchmarks/runs/BenchmarkDotNet.Artifacts/results/benchmark-matrix-summary-*.json
```

**Regression Detection**:
- Store baseline results (CSV) in repository
- Compare new results with baseline
- Use the selected gate’s [documented policy](../../eng/ci/perf-regression-check.ps1) and matching baseline configuration; preserve refusals and missing-result failures.

---

## Troubleshooting

### Docker Issues

**Problem**: `Cannot connect to Docker daemon`

**Solution**:
```bash
# Ensure Docker Desktop is running
docker info

# On Windows with WSL2, ensure WSL integration is enabled
```

**Problem**: `SQL Server container startup timeout`

**Solution**:
- Increase timeout in benchmark code (default: 60 seconds)
- Check Docker resources (RAM, CPU allocation)

### Inconsistent Results

**Problem**: High StdDev, unstable benchmarks

**Solution**:
1. Run small Release subsets with exclusive execution; keep builds, tests and profiling separate.
2. Preserve the workload, dependency versions, job, warmup and runtime configuration for each comparison.
3. Repeat in fresh processes and alternate matched baseline/candidate runs. Retain every raw run and failure.
4. Inspect timing trends, outlier removal and run-to-run ranges. Withhold regression or speedup claims while results change timing regimes.
5. Label any diagnostic configuration as a separate experiment, including changes to warmup, runtime settings or processor placement.

### Low Performance

**Problem**: Benchmarks significantly slower than targets

**Solution**:
1. Verify Release mode: `dotnet run -c Release`
2. Check Docker resources (SQL Server needs 2GB+ RAM)
3. Profile suspected framework costs in a separately recorded diagnostic run.
4. Separate dispatch CPU costs, database I/O, startup and actual NativeAOT measurements when interpreting results.

---

## Summary

This comprehensive benchmark suite provides:

The compiled discovery inventories describe the benchmark population for each recorded
configuration. Available fixtures and exported reports do not establish completed
coverage or a competitive ranking.

- ✅ **Real-world scenarios** (SQL Server, concurrency, batching)
- ✅ **Competitive analysis** (MediatR, Wolverine)
- ✅ **Performance baselines** for regression detection
- ✅ **Memory profiling** for GC optimization
- ✅ **Automated export** (HTML, CSV, Markdown)

**Categories**:
- Baseline: Infrastructure validation
- Core: Pipeline, middleware, handler invocation, dispatch throughput
- Patterns: Event sourcing, outbox, transport, delivery guarantees, CDC, inbox
- Serialization: JSON, MemoryPack, upcasting, encryption, span-based
- Comparative: MediatR, Wolverine, MassTransit, pipeline, startup
- Optimization: Memory allocation, AOT, pooling, LINQ elimination, ValueTask

---

**Questions or Issues?** Open a GitHub issue or contact the Excalibur team.

**License**: Excalibur License 1.1 OR AGPL-3.0-or-later OR SSPL-1.0 (see `../../LICENSE`)
