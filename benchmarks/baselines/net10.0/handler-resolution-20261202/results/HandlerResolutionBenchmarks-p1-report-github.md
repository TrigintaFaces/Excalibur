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
| **&#39;Resolve action handler&#39;**      | **Transient**       |   **6.557 ns** | **0.2724 ns** | **0.1425 ns** |  **1.00** |    **0.03** | **0.0013** |      **24 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Transient       |  87.716 ns | 1.0609 ns | 0.4710 ns | 13.38 |    0.28 | 0.0136 |     256 B |       10.67 |
| &#39;Registry lookup (warm hit)&#39;  | Transient       |   3.655 ns | 0.0249 ns | 0.0130 ns |  0.56 |    0.01 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Transient       |   5.882 ns | 0.0148 ns | 0.0077 ns |  0.90 |    0.02 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Scoped**          |  **61.142 ns** | **1.5632 ns** | **0.8176 ns** |  **1.00** |    **0.02** | **0.0178** |     **336 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Scoped          | 132.549 ns | 1.0668 ns | 0.4737 ns |  2.17 |    0.03 | 0.0203 |     384 B |        1.14 |
| &#39;Registry lookup (warm hit)&#39;  | Scoped          |   3.584 ns | 0.0251 ns | 0.0131 ns |  0.06 |    0.00 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Scoped          |   5.840 ns | 0.0487 ns | 0.0254 ns |  0.10 |    0.00 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Singleton**       |   **5.542 ns** | **0.1068 ns** | **0.0558 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| &#39;Dispatch command&#39;            | Singleton       |  92.580 ns | 2.3509 ns | 1.2296 ns | 16.71 |    0.26 | 0.0136 |     256 B |          NA |
| &#39;Registry lookup (warm hit)&#39;  | Singleton       |   3.601 ns | 0.0107 ns | 0.0056 ns |  0.65 |    0.01 |      - |         - |          NA |
| &#39;Registry lookup (cold miss)&#39; | Singleton       |   5.884 ns | 0.0282 ns | 0.0147 ns |  1.06 |    0.01 |      - |         - |          NA |
