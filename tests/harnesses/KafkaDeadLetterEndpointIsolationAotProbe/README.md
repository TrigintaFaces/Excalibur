# Kafka dead-letter endpoint isolation NativeAOT probe

This executable links the same 68-check public-DI exercise as `KafkaDeadLetterEndpointIsolationIntegrationShould`. It requires two actual Kafka brokers. They use identical fresh topic names and distinct bodies and consumer groups, so a manager that follows the other endpoint's configuration cannot pass through accidentally different topic names. The exercise checks copy, read, statistics, replay, explicit purge, committed offsets, foreign receipt refusal, same-manager clone acceptance, and continued endpoint B use after endpoint A disposal. All clients and the provider are disposed before the final result returns.

From the repository root on Windows x64, use the receipt-bound verification scripts. They select the pinned SDK, require native C++ tools and Docker, and publish into a fresh GUID directory on every attempt:

```powershell
pwsh -File artifacts/verification/kafka-dlq-isolation-20261209/run-native-publish.ps1 -Mode Candidate
if ($LASTEXITCODE -ne 0) { throw 'Native publish failed; do not execute an older output.' }
$latest = Get-Content artifacts/verification/kafka-dlq-isolation-20261209/native-candidate-latest.json -Raw | ConvertFrom-Json
if (!$latest.successful) { throw 'The latest publish did not succeed.' }
pwsh -File artifacts/verification/kafka-dlq-isolation-20261209/run-native.ps1 -Receipt $latest.result
if ($LASTEXITCODE -ne 0) { throw 'Native verification failed.' }
```

The execution runner requires the successful publish receipt, verifies its source, package and output hashes, and owns both broker lifetimes. It passes their actual distinct bootstrap addresses. Managed execution is refused. Require exit code zero and exactly one final line:

```text
PASS Kafka dead-letter endpoint isolation NativeAOT: brokers=2, checks=68, dynamicCodeSupported=False
```

The 68 checks exclude executable argument and dynamic-code guards. This is an acceptance target until an actual execution receipt is recorded. Preserve the full strict publish log and executable hash. The project enables compiler, trimming and NativeAOT warnings as errors without a diagnostic waiver. `PublishAot` belongs in this executable project, not as a global property on referenced generator projects.

The shipping Confluent.Kafka 2.14.0 package has strict NativeAOT blockers tracked by `Excalibur_Dispatch-luenre`. The `Candidate` publish mode selects the reviewed `2.14.1-excalibur-aot.1` package with isolated NuGet configuration/cache and outputs. Use `-Mode Shipping` to retain a separate strict shipping-package diagnostic; a failed publish is never executable evidence. The candidate run proves this path only against that exact package; it does not change repository package pins, close the shipping blocker, or certify package-wide NativeAOT compatibility. Unit injection remains the evidence for construction and cleanup faults. The separate `KafkaDeadLetterAdapterRoutingIntegrationShould` supplies managed, actual-broker evidence for direct-adapter poison and explicit-reject routing; it is not part of these 68 native checks. Neither exercise proves public named source-receive isolation, active-operation drain, exactly-once delivery, or throughput.
