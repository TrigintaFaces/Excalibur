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
| DirectProperty_CorrelationId                  |   0.0349 ns |  0.0271 ns |  0.0253 ns |   0.0466 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_UserId                         |   2.6069 ns |  0.0594 ns |  0.0556 ns |   2.6109 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_TenantId                       |   2.5540 ns |  0.0345 ns |  0.0305 ns |   2.5501 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageId                      |   0.1715 ns |  0.0221 ns |  0.0196 ns |   0.1766 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Source                         |   2.6153 ns |  0.0430 ns |  0.0402 ns |   2.6211 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_MessageType                    |   3.1791 ns |  0.0755 ns |  0.0630 ns |   3.1971 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CorrelationId                 |   3.8625 ns |  0.0518 ns |  0.0459 ns |   3.8597 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_UserId                        |   3.2573 ns |  0.0747 ns |  0.0699 ns |   3.2773 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TenantId                      |   2.4383 ns |  0.0611 ns |  0.0571 ns |   2.4331 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_CustomItem                    |   2.7748 ns |  0.0596 ns |  0.0558 ns |   2.7858 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_SQS         |   2.9472 ns |  0.0610 ns |  0.0570 ns |   2.9446 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TransportSpecific_RabbitMQ    |   3.0932 ns |  0.0639 ns |  0.0566 ns |   3.1138 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_Exists            |   4.7320 ns |  0.0716 ns |  0.0670 ns |   4.7519 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_TryGetValue_NotExists         |   3.0701 ns |  0.0507 ns |  0.0474 ns |   3.0870 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_Exists            |   4.3618 ns |  0.0433 ns |  0.0405 ns |   4.3618 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_ContainsKey_NotExists         |   3.1508 ns |  0.0661 ns |  0.0586 ns |   3.1455 ns |     ? |       ? |      - |         - |           ? |
| DirectProperty_Write_CorrelationId            |   0.0029 ns |  0.0041 ns |  0.0036 ns |   0.0008 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_NewKey                  |   3.8849 ns |  0.0605 ns |  0.0566 ns |   3.8628 ns |     ? |       ? |      - |         - |           ? |
| ItemsDictionary_Write_ExistingKey             |   5.8297 ns |  0.0768 ns |  0.0718 ns |   5.8338 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_String                          |   2.8082 ns |  0.0202 ns |  0.0179 ns |   2.8113 ns |     ? |       ? |      - |         - |           ? |
| GetItem_Typed_Bool                            |   3.2165 ns |  0.0388 ns |  0.0363 ns |   3.2280 ns |     ? |       ? |      - |         - |           ? |
| SetItem_Typed                                 |   2.4491 ns |  0.0349 ns |  0.0326 ns |   2.4566 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_Exists                           |   2.6329 ns |  0.0431 ns |  0.0403 ns |   2.6401 ns |     ? |       ? |      - |         - |           ? |
| ContainsItem_NotExists                        |   1.6634 ns |  0.0311 ns |  0.0291 ns |   1.6690 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_CachingMiddlewarePattern    |  14.6443 ns |  0.1404 ns |  0.1172 ns |  14.6724 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_ValidationMiddlewarePattern |  46.1635 ns |  0.9317 ns |  1.0729 ns |  46.7079 ns |     ? |       ? | 0.0029 |      56 B |           ? |
| CompoundOperation_TransportReceiverPattern    |  24.7375 ns |  0.2463 ns |  0.2304 ns |  24.7677 ns |     ? |       ? |      - |         - |           ? |
| CompoundOperation_FullHotPathAccess           |  24.1558 ns |  0.3151 ns |  0.2794 ns |  24.0339 ns |     ? |       ? |      - |         - |           ? |
| CreateChildContext_Basic                      | 783.5878 ns | 15.5326 ns | 19.0754 ns | 783.2436 ns |     ? |       ? | 0.1173 |    2224 B |           ? |
