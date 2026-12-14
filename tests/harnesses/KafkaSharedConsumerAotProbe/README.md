# Kafka shared-consumer NativeAOT probe

Run from the repository root on Windows x64 with the SDK pinned in `global.json`, the native C++ build tools, and Docker available. The [dedicated workflow](../../../.github/workflows/kafka-native-aot.yml) runs weekly and on manual dispatch on Linux x64. It publishes the probe, starts a real Kafka broker, and requires a successful native process and the exact success marker. The required managed transport suite independently runs the same 59 checks with its Kafka fixture.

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

For a local run after a successful publish, start a broker and supply its bootstrap address to the executable. For example, with port 9092 available:

```powershell
$broker = docker run -d -p 127.0.0.1:9092:9092 apache/kafka:4.1.2
if ($LASTEXITCODE -ne 0) { throw 'Broker startup failed.' }
try {
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    do {
        docker exec $broker /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:9092 --list
        if ($LASTEXITCODE -eq 0) { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Broker unavailable.' }
        Start-Sleep -Seconds 2
    } while ($true)
    $result = & ./artifacts/kafka-shared-consumer-native/KafkaSharedConsumerAotProbe.exe localhost:9092
    if ($LASTEXITCODE -ne 0 -or @($result) -cnotcontains 'PASS Kafka shared consumer NativeAOT: checks=59, dynamicCodeSupported=False') {
        throw 'Native Kafka checks failed.'
    }
    $result
} finally {
    docker rm -f $broker
}
```

The exercise covers the public DI receive/subscriber path, contiguous commits, interrupted handlers, redelivery and recovery by a fresh provider. This verifies only the exercised path. The managed test cannot establish NativeAOT compatibility.
