```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

Job=warmpath-inproc  PowerPlanMode=00000000-0000-0000-0000-000000000000  Arguments=-m:1,/p:BuildExamplesAndTests=true  
Toolchain=InProcessEmitToolchain  

```
| Method                             | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|----------------------------------- |---------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| &#39;Dispatch: Single command handler&#39; | 76.41 ns | 1.277 ns | 1.195 ns |  1.00 |    0.02 | 0.0025 |      48 B |        1.00 |
