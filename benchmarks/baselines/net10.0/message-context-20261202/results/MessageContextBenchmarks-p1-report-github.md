```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
Intel Core i9-14900K 3.20GHz, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  Job-ZHBQHC : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

PowerPlanMode=00000000-0000-0000-0000-000000000000  Arguments=-m:1,/p:BuildExamplesAndTests=true  

```
| Method                                        | Mean        | Error      | StdDev     | Median      | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------------------------------- |------------:|-----------:|-----------:|------------:|------:|--------:|-------:|----------:|------------:|
| DirectProperty_CorrelationId                  |   0.0088 ns |  0.0115 ns |  0.0108 ns |   0.0000 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_UserId                         |   2.4869 ns |  0.0507 ns |  0.0475 ns |   2.4886 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_TenantId                       |   2.5749 ns |  0.0527 ns |  0.0493 ns |   2.5897 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageId                      |   0.2244 ns |  0.0210 ns |  0.0176 ns |   0.2287 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Source                         |   2.5997 ns |  0.0522 ns |  0.0488 ns |   2.6149 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageType                    |   3.1197 ns |  0.0644 ns |  0.0603 ns |   3.1296 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CorrelationId                 |   3.8993 ns |  0.0796 ns |  0.0706 ns |   3.9070 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_UserId                        |   3.0857 ns |  0.0924 ns |  0.0865 ns |   3.1293 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TenantId                      |   2.4078 ns |  0.0571 ns |  0.0534 ns |   2.4028 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CustomItem                    |   3.0072 ns |  0.0534 ns |  0.0499 ns |   3.0108 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_SQS         |   2.9099 ns |  0.1049 ns |  0.0981 ns |   2.8937 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_RabbitMQ    |   2.9855 ns |  0.0836 ns |  0.0782 ns |   2.9886 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_Exists            |   4.6137 ns |  0.0619 ns |  0.0579 ns |   4.6135 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_NotExists         |   3.1218 ns |  0.0678 ns |  0.0634 ns |   3.1470 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_Exists            |   4.3647 ns |  0.0658 ns |  0.0583 ns |   4.3695 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_NotExists         |   3.0190 ns |  0.0681 ns |  0.0604 ns |   3.0408 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Write_CorrelationId            |   0.0006 ns |  0.0014 ns |  0.0013 ns |   0.0000 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_NewKey                  |   3.9209 ns |  0.0470 ns |  0.0416 ns |   3.9372 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_ExistingKey             |   5.8581 ns |  0.0788 ns |  0.0737 ns |   5.8943 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_String                          |   2.7948 ns |  0.0789 ns |  0.0738 ns |   2.8129 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_Bool                            |   3.1300 ns |  0.0408 ns |  0.0362 ns |   3.1334 ns |     ? |       ? |      - |         - |           ? |
| SetItem_Typed                                 |   2.4119 ns |  0.0406 ns |  0.0379 ns |   2.4159 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_Exists                           |   2.7461 ns |  0.0501 ns |  0.0469 ns |   2.7521 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_NotExists                        |   1.6585 ns |  0.0326 ns |  0.0305 ns |   1.6641 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_CachingMiddlewarePattern    |  14.8897 ns |  0.1122 ns |  0.1049 ns |  14.9049 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_ValidationMiddlewarePattern |  46.1397 ns |  0.8377 ns |  0.7836 ns |  46.2419 ns |     ? |       ? | 0.0029 |      56 B |           ? |
| CompoundOperation_TransportReceiverPattern    |  24.6316 ns |  0.2517 ns |  0.2354 ns |  24.6799 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_FullHotPathAccess           |  23.7168 ns |  0.2927 ns |  0.2738 ns |  23.7133 ns |     ? |       ? |      - |         - |           ? |
| CreateChildContext_Basic                      | 813.1906 ns | 15.9250 ns | 24.3191 ns | 815.5185 ns |     ? |       ? | 0.1173 |    2224 B |           ? |
