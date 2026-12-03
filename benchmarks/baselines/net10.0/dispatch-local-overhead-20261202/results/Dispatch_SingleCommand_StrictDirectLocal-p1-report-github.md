```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

Job=warmpath-inproc  PowerPlanMode=00000000-0000-0000-0000-000000000000  Arguments=-m:1,/p:BuildExamplesAndTests=true  
Toolchain=InProcessEmitToolchain  

```
| Method                                         | Mean     | Error    | StdDev   | Gen0   | Allocated |
|----------------------------------------------- |---------:|---------:|---------:|-------:|----------:|
| &#39;Dispatch: Single command strict direct-local&#39; | 71.35 ns | 0.488 ns | 0.457 ns | 0.0025 |      48 B |
