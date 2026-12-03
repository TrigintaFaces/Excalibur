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
| DirectProperty_CorrelationId                  |   0.0000 ns |  0.0002 ns |  0.0002 ns |   0.0000 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_UserId                         |   2.6181 ns |  0.0530 ns |  0.0496 ns |   2.6291 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_TenantId                       |   2.5012 ns |  0.0489 ns |  0.0433 ns |   2.5002 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageId                      |   0.1282 ns |  0.0340 ns |  0.0318 ns |   0.1188 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Source                         |   2.5492 ns |  0.0510 ns |  0.0477 ns |   2.5449 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageType                    |   3.1813 ns |  0.0818 ns |  0.0765 ns |   3.1790 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CorrelationId                 |   3.9715 ns |  0.0891 ns |  0.0833 ns |   3.9734 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_UserId                        |   2.5282 ns |  0.0795 ns |  0.0744 ns |   2.5590 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TenantId                      |   2.3984 ns |  0.0582 ns |  0.0545 ns |   2.4022 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CustomItem                    |   3.0660 ns |  0.0676 ns |  0.0633 ns |   3.0782 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_SQS         |   2.9956 ns |  0.0706 ns |  0.0660 ns |   2.9793 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_RabbitMQ    |   2.9431 ns |  0.0672 ns |  0.0628 ns |   2.9671 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_Exists            |   4.6946 ns |  0.0483 ns |  0.0452 ns |   4.7058 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_NotExists         |   3.0494 ns |  0.0642 ns |  0.0600 ns |   3.0675 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_Exists            |   4.4216 ns |  0.0590 ns |  0.0552 ns |   4.4410 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_NotExists         |   3.0461 ns |  0.0469 ns |  0.0439 ns |   3.0388 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Write_CorrelationId            |   0.0054 ns |  0.0088 ns |  0.0083 ns |   0.0000 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_NewKey                  |   3.8849 ns |  0.0727 ns |  0.0680 ns |   3.8988 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_ExistingKey             |   5.8494 ns |  0.0995 ns |  0.0930 ns |   5.8850 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_String                          |   2.5021 ns |  0.0522 ns |  0.0488 ns |   2.5006 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_Bool                            |   3.1857 ns |  0.0413 ns |  0.0386 ns |   3.1854 ns |     ? |       ? |      - |         - |           ? |
| SetItem_Typed                                 |   2.4283 ns |  0.0657 ns |  0.0582 ns |   2.4351 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_Exists                           |   2.6174 ns |  0.0516 ns |  0.0483 ns |   2.6332 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_NotExists                        |   1.6600 ns |  0.0378 ns |  0.0354 ns |   1.6684 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_CachingMiddlewarePattern    |  14.7858 ns |  0.2493 ns |  0.2332 ns |  14.7202 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_ValidationMiddlewarePattern |  45.8055 ns |  0.8790 ns |  0.8222 ns |  45.5920 ns |     ? |       ? | 0.0029 |      56 B |           ? |
| CompoundOperation_TransportReceiverPattern    |  24.8933 ns |  0.3158 ns |  0.2954 ns |  24.9389 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_FullHotPathAccess           |  23.4711 ns |  0.3027 ns |  0.2683 ns |  23.4815 ns |     ? |       ? |      - |         - |           ? |
| CreateChildContext_Basic                      | 829.9047 ns | 12.6026 ns | 11.7885 ns | 829.8316 ns |     ? |       ? | 0.1173 |    2224 B |           ? |
