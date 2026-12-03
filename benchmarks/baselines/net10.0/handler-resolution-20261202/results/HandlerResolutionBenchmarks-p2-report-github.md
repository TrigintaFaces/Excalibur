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
| **&#39;Resolve action handler&#39;**      | **Transient**       |   **6.324 ns** | **0.2543 ns** | **0.1330 ns** |  **1.00** |    **0.03** | **0.0013** |      **24 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Transient       |  93.017 ns | 1.9892 ns | 1.0404 ns | 14.71 |    0.33 | 0.0136 |     256 B |       10.67 |
| &#39;Registry lookup (warm hit)&#39;  | Transient       |   3.580 ns | 0.0293 ns | 0.0130 ns |  0.57 |    0.01 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Transient       |   5.640 ns | 0.1150 ns | 0.0601 ns |  0.89 |    0.02 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Scoped**          |  **62.248 ns** | **0.9919 ns** | **0.5188 ns** |  **1.00** |    **0.01** | **0.0178** |     **336 B** |        **1.00** |
| &#39;Dispatch command&#39;            | Scoped          | 129.650 ns | 1.1763 ns | 0.5223 ns |  2.08 |    0.02 | 0.0203 |     384 B |        1.14 |
| &#39;Registry lookup (warm hit)&#39;  | Scoped          |   3.541 ns | 0.0885 ns | 0.0463 ns |  0.06 |    0.00 |      - |         - |        0.00 |
| &#39;Registry lookup (cold miss)&#39; | Scoped          |   5.694 ns | 0.0869 ns | 0.0455 ns |  0.09 |    0.00 |      - |         - |        0.00 |
|                               |                 |            |           |           |       |         |        |           |             |
| **&#39;Resolve action handler&#39;**      | **Singleton**       |   **5.488 ns** | **0.1703 ns** | **0.0891 ns** |  **1.00** |    **0.02** |      **-** |         **-** |          **NA** |
| &#39;Dispatch command&#39;            | Singleton       |  87.308 ns | 3.3146 ns | 1.7336 ns | 15.91 |    0.38 | 0.0136 |     256 B |          NA |
| &#39;Registry lookup (warm hit)&#39;  | Singleton       |   3.608 ns | 0.0452 ns | 0.0236 ns |  0.66 |    0.01 |      - |         - |          NA |
| &#39;Registry lookup (cold miss)&#39; | Singleton       |   5.614 ns | 0.0860 ns | 0.0382 ns |  1.02 |    0.02 |      - |         - |          NA |
