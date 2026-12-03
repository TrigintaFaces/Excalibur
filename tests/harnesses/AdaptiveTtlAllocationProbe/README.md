# Adaptive TTL finite allocation diagnostic

This managed executable calls the existing, unchanged
`AdaptiveTtlBenchmarks.CacheHit` method. Each process uses populations 100 then
1,000, captures one initial payload, performs 1,000 warmups and measures 100,000
calls. Every task must already have completed successfully and every payload must
match the copied initial payload. Failure rejects the process. Setup, cleanup,
output and metadata hashing are outside the allocation interval.

CSV output reports current-thread allocated bytes and stopwatch ticks. Standard
error records the loaded caching assembly path/hash and runtime/GC settings.
The second size benefits from process-wide warmup; compare corresponding sizes
only. This is neither total-process allocation nor steady-state timing evidence.

For a source-isolated comparison, build both arms using the current SDK and
dependencies. The baseline changes only `AdaptiveTtlCache.cs` to its parent source
at `2dd66bb9b969e861270a00ba50f4f8f694b24936`. `SourceIsolation.targets` supports
this without editing shipping source: pass its absolute path through
`CustomAfterMicrosoftCommonTargets`, the extracted source's absolute path through
`AdaptiveHistoryBaselineSource` for the baseline only, and an absolute
`AdaptiveHistoryCompileReceipt` path for each arm. Inspect that receipt to prove
the original cache source is absent and baseline source included exactly once.

Build this project in Release with `BuildExamplesAndTests=true`, retaining all
runtime files in separate output directories. Rebuild the current arm afterward
to restore ordinary build outputs. Create both execution directories from that
same current host payload, then replace only the baseline caching DLL/PDB with
the source-isolated build's files. This prevents rebuild-induced differences in
the benchmark host from confounding the experiment. Hash both runtime payloads: only
`Excalibur.Caching.dll` and its PDB may differ. Verify the assembly hash printed
by every executed process matches the intended arm.

Run the retained payload comparison and measurement driver after building the two
execution directories:

```powershell
./tests/harnesses/AdaptiveTtlAllocationProbe/MeasureComparison.ps1 -CurrentDirectory artifacts/current -BaselineDirectory artifacts/baseline -OutputDirectory artifacts/new-comparison
```

The output directory must be new. The driver rejects unexpected runtime files or
hash differences, wrong loaded caching assemblies, failed processes and changed
measurement populations. It retains every CSV, metadata record, exit code and
all 16 within-block/size comparisons.

Run two blocks of **current, baseline, baseline, current**, each as four fresh
processes without competing builds or benchmarks. Retain every process result;
compare all four current/baseline pairings within each block and size. An elapsed
time increase above 10% is an investigation trigger, not a steady-state regression
verdict. A new run establishes a new measurement epoch; it cannot reproduce or
validate the historical 41.55-byte figure merely by yielding a similar number.
