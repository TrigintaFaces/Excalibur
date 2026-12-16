# Kafka dead-letter confirmation NativeAOT probe

This probe links the same broker exercise as `KafkaDeadLetterConfirmationIntegrationShould`. It runs two public-DI scenarios: ordinary business publishing, and an active business transaction alongside dead-letter copying. The latter requires read-committed DLQ visibility before business abort, preserves that copy after abort, observes a competing transaction epoch fencing the business producer, then copies and reprocesses through the independent DLQ writer. Both cases check exact bytes and broker checkpoints.

Run from the repository root on Windows x64 with the pinned SDK, native C++ tools, and an actual Kafka broker. The broker must support transactions with its deployed replication configuration. The root verification runner owns broker lifetime; this executable accepts its bootstrap endpoint directly.

```powershell
dotnet publish tests/harnesses/KafkaDeadLetterConfirmationAotProbe/KafkaDeadLetterConfirmationAotProbe.csproj `
  -c Release -r win-x64 -m:1 -nr:false `
  -p:BuildExamplesAndTests=true -p:UsePackageReferences=false -p:UseSharedCompilation=false `
  "-p:SolutionDir=$($PWD.Path)/" -p:SolutionName=Excalibur `
  -p:NuGetLockFilePath=obj/kafka-confirmation-native/packages.lock.json `
  -o artifacts/kafka-dead-letter-confirmation-native

& artifacts/kafka-dead-letter-confirmation-native/KafkaDeadLetterConfirmationAotProbe.exe localhost:9092
```

The project retains strict compiler, trimming and NativeAOT diagnostics. Keep the full publish log and executable hash. `PublishAot` belongs in the probe project; do not pass it globally into referenced analyzer/source-generator projects. Managed execution is refused by the dynamic-code guard.

The shipping Confluent.Kafka 2.14.0 pin has known strict NativeAOT diagnostic blockers tracked by `Excalibur_Dispatch-luenre`. A separate local experiment may override it with the reviewed `2.14.1-excalibur-aot.1` candidate through `artifacts/verification/confluent-aot-contracts-20261209/experiment-packages.props`, an isolated NuGet configuration/cache, and separate build outputs. Such a run proves only the tested path against that exact candidate. It does not close the shipping blocker, alter the repository package pin, or establish package-wide NativeAOT compatibility. No diagnostic waiver is part of this probe.

Require exit code zero and all three output lines, with the actual fencing code recorded:

```text
Kafka dead-letter confirmation: transactionalBusiness=False, checks=19, fencingCode=None
Kafka dead-letter confirmation: transactionalBusiness=True, checks=26, fencingCode=Local_Fenced
PASS Kafka dead-letter confirmation NativeAOT: cases=2, checks=45, dynamicCodeSupported=False
```

`ProducerFenced` is also accepted as the specific fencing code; a generic fatal failure is refused. The 45 checks exclude executable argument/dynamic-code guards. These are acceptance targets, not a claim that this newly added probe has already run.

The first business `BeginTransaction`/`ProduceAsync` attempt must fail; either API may deliver that refusal. A delivery report can describe message purging without the producer's fatal flag, so a separate, single `BeginTransaction` must expose a fatal, specifically fenced producer state. The recorded code comes from that transaction error. The pinned [fatal-state update](https://github.com/confluentinc/librdkafka/blob/v2.14.0/src/rdkafka_txnmgr.c#L285-L296) and [transaction-state check](https://github.com/confluentinc/librdkafka/blob/v2.14.0/src/rdkafka_txnmgr.c#L1257-L1302) use the same native lock; the [.NET transaction call](https://github.com/confluentinc/confluent-kafka-dotnet/blob/v2.14.0/src/Confluent.Kafka/Impl/SafeKafkaHandle.cs#L496-L502) preserves the [rich error's fatal flag](https://github.com/confluentinc/confluent-kafka-dotnet/blob/v2.14.0/src/Confluent.Kafka/Error.cs#L62-L79). This distinguishes [message purge fate](https://github.com/confluentinc/librdkafka/blob/v2.14.0/src/rdkafka.c#L832-L880) from the producer state, without sleeps, retries or log-based acceptance. Uncertain-copy status injection remains managed unit evidence; this probe establishes actual broker copy/transaction/reprocess behavior, not exactly-once delivery or throughput.
