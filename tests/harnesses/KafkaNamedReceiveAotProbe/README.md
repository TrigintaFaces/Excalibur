# Kafka named receive NativeAOT probe

This executable shares the public-DI exercise used by `KafkaNamedReceiveIntegrationShould`. Two actual brokers contain the same fresh single-partition topic names, with distinct bodies at equal coordinates. The 59-check isolation arm covers independently configured handles, shared adapters within each name, independent consumer groups and committed prefixes, a later ACK held behind an earlier delivery, sibling survival, endpoint A shutdown followed by endpoint B work, and actual named poison/reject dead-letter copies. Independent checkpoint observers never subscribe, assign, consume, store or commit. DLQ observers use manual assignment under separate observation groups.

The eight-check raw-alias arm resolves the first endpoint's default raw native client before either adapter, rejects a second name that returns that same handle, and proves the first endpoint can still receive and commit. It uses existing public DI APIs; there is no internal construction hook. This is a provider-local ownership guarantee. Caller-created aliases across providers and callers directly using the raw client are outside it.

Publish the applied project with strict NativeAOT diagnostics, private outputs and package identities bound to a successful receipt. Execute that receipt's binary with two distinct actual Kafka bootstrap addresses. Require exit code zero and exactly one of each anchored line:

```text
PASS Kafka named receive isolation arm: brokers=2, checks=59
PASS Kafka named receive raw alias arm: checks=8
PASS Kafka named receive NativeAOT: brokers=2, checks=67, dynamicCodeSupported=False
```

Both shared exercise methods finish their provider/client disposal before returning. The final PASS follows both successful methods; argument and dynamic-code guards are excluded from the 67 checks. The caller owns broker lifetime and must preserve baseline container/volume inventory while cleaning only its own resources. Each exercise creates GUID-named topics on those brokers. It does not delete unrelated broker resources.

These are staged acceptance targets until managed and native executions are recorded. The shipping Confluent.Kafka 2.14.0 strict NativeAOT failure remains tracked by `Excalibur_Dispatch-luenre`. A run against the isolated reviewed `2.14.1-excalibur-aot.1` candidate proves only that exact dependency and exercised path; it does not change shipping pins or establish shipping/package-wide NativeAOT compatibility. Keep shipping diagnostics separate from any candidate success. No IL diagnostic waiver belongs in this project.

The unit suite supplies descriptor precedence, repeated-name framing/options, laziness, provider snapshots, ownership, and sampled concurrent alias-binding controls. This probe does not claim exactly-once delivery, active-operation drain under faults, background commit-thread correctness, or throughput. Those lifecycle and commit-thread topics remain separate backlog work.
