# Kafka shared-consumer NativeAOT probe

Run from the repository root on Windows x64 with the SDK pinned in `global.json`, the native C++ build tools, and Docker available. The integration gate starts the existing Kafka container fixture and keeps it alive while the native executable runs. No separate broker setup is needed.

Publish the local source graph:

```powershell
dotnet publish tests/harnesses/KafkaSharedConsumerAotProbe/KafkaSharedConsumerAotProbe.csproj `
  -c Release -r win-x64 -m:1 -nr:false `
  -p:BuildExamplesAndTests=true -p:UsePackageReferences=false -p:UseSharedCompilation=false `
  "-p:SolutionDir=$($PWD.Path)/" -p:SolutionName=Excalibur `
  -p:NuGetLockFilePath=obj/kafka-native/packages.lock.json `
  -o artifacts/kafka-shared-consumer-native
```

The project enables NativeAOT and keeps compiler, trimming, and AOT diagnostics strict and visible. Retain the complete publish log. A failed publish is a failed gate; do not suppress or silently downgrade vendor diagnostics. If using a private installation of the pinned SDK, invoke its `dotnet.exe` in both commands.

Current status (2026-12-08): strict publication is blocked in the pinned Confluent.Kafka 2.14.0 dependency by IL2091 in `Internal.Util.Marshal.PtrToStructure<T>` (constructor metadata) and IL2067 in `Impl.Librdkafka.SetDelegates` (method metadata). `Excalibur_Dispatch-luenre` tracks the repair. The 59-check native success marker below is the acceptance target; it has not been observed for this probe. See the retained diagnostic log at `artifacts/verification/kafka-shared-receive-20261208/native-publish.log`.

Set the absolute executable path and run the single native integration gate:

```powershell
$env:EXCALIBUR_KAFKA_NATIVE_PROBE = (Resolve-Path artifacts/kafka-shared-consumer-native/KafkaSharedConsumerAotProbe.exe).Path
dotnet test tests/integration/Excalibur.Dispatch.Integration.Tests/Excalibur.Dispatch.Integration.Tests.csproj `
  -c Release -m:1 -nr:false `
  -p:BuildExamplesAndTests=true -p:UsePackageReferences=false -p:UseSharedCompilation=false `
  "-p:SolutionDir=$($PWD.Path)/" -p:SolutionName=Excalibur `
  --filter "FullyQualifiedName~KafkaTransportDiWiringIntegrationShould.ExecuteThePublishedNativeProbe_AgainstTheActualBroker" `
  --logger "trx;LogFileName=kafka-native.trx"
```

Require one **Passed** test and the executable's output:

```text
PASS Kafka shared consumer NativeAOT: checks=59, dynamicCodeSupported=False
```

An unset `EXCALIBUR_KAFKA_NATIVE_PROBE` explicitly skips this opt-in test. A configured missing executable fails. A skipped result does not satisfy the native gate. The executable refuses managed execution through `RuntimeFeature.IsDynamicCodeSupported` and accepts one real Kafka bootstrap endpoint argument when run directly.

The exercise contains 59 assertions covering the public DI receive/subscriber path with distinct group and topic, a shared contiguous commit prefix, ordinary stop leaving an active handler uncanceled, explicit disposal canceling and draining that handler, exact sibling redelivery without rebalance callbacks, and progress by a fresh provider after teardown. The same exercise also runs as a managed integration test. A successful native run would establish evidence for that actual Kafka path; it would not establish package-wide NativeAOT compatibility or throughput.
