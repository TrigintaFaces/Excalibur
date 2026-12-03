```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

Job=diag-default  PowerPlanMode=00000000-0000-0000-0000-000000000000  Arguments=-m:1,/p:BuildExamplesAndTests=true  
Toolchain=InProcessEmitToolchain  IterationCount=8  LaunchCount=1  
UnrollFactor=1  WarmupCount=3  

```
| Method                        | HandlerLifetime | Mean       | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------ |---------------- |-----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **&#39;Resolve action handler&#39;**      | **Transient**       |   **6.038 ns** | **0.5730 ns** | **0.2997 ns** |  **1.00** |    **0.07** | **0.0013** |      **24 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Transient       |  88.725 ns | 3.0506 ns | 1.5955 ns | 14.73 |    0.72 | 0.0136 |     256 B |       10.67 |
| &#39;Registry lookup (warm hit)&#39;  | Transient       |   3.666 ns | 0.0267 ns | 0.0139 ns |  0.61 |    0.03 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Transient       |   5.658 ns | 0.1517 ns | 0.0793 ns |  0.94 |    0.04 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Scoped**          |  **59.713 ns** | **1.9164 ns** | **1.0023 ns** |  **1.00** |    **0.02** | **0.0178** |     **336 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Scoped          | 127.997 ns | 3.6343 ns | 1.9008 ns |  2.14 |    0.05 | 0.0203 |     384 B |        1.14 |
| &#39;Registry lookup (warm hit)&#39;  | Scoped          |   3.540 ns | 0.0246 ns | 0.0128 ns |  0.06 |    0.00 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Scoped          |   5.566 ns | 0.0527 ns | 0.0275 ns |  0.09 |    0.00 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Singleton**       |   **5.363 ns** | **0.0444 ns** | **0.0158 ns** |  **1.00** |    **0.00** |      **-** |         **-** |          **NA** |
| &#39;Dispatch command&#39;            | Singleton       |  90.308 ns | 2.9670 ns | 1.5518 ns | 16.84 |    0.28 | 0.0136 |     256 B |          NA |
| &#39;Registry lookup (warm hit)&#39;  | Singleton       |   3.583 ns | 0.0987 ns | 0.0516 ns |  0.67 |    0.01 |      - |         - |          NA |
| &#39;Registry lookup (cold miss)&#39; | Singleton       |   5.596 ns | 0.0385 ns | 0.0137 ns |  1.04 |    0.00 |      - |         - |          NA |
