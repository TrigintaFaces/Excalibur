# Excalibur.Inbox.Redis

Redis implementation of the inbox pattern for Excalibur.

## JSON storage and Native AOT

The entry codec uses generated JSON metadata for reads and for writes on hosts without reflection-based
serialization. It retains the existing stored representation: PascalCase property names, included null
properties, unchanged metadata keys and base64 payloads. Redis key composition is unchanged.

On a Native AOT or reflection-disabled host, metadata supports `string`, `bool`, `byte`, `short`, `int`,
`long`, `float`, `double`, `decimal`, `Guid`, `DateTime`, `DateTimeOffset`, `JsonElement` and null. Use a
`JsonElement` for arbitrary nested JSON. A metadata value of an unsupported application type throws
`NotSupportedException` naming the type before any write; it is never dropped or converted to a string.
Managed hosts with reflection serialization enabled retain support for application-defined metadata types.
Reads return non-null metadata values as `JsonElement` and preserve null values as null.

`tests/harnesses/RedisInboxPreservationAotProbe` exercises public creation, reads, missing-key lease
acquisition, completion and unsupported-value rejection against real Redis in a native executable. It
also retains the existing message-preservation checks through lease failure and readmission. Each runtime
identifier needs its own native publish and execution.

## Background recovery

`GetAllTenantsRecoveryEntriesAsync` and `TryAcquireRecoveryLeaseAsync` find unfinished failed or expired
leased work regardless of its failure count. Missing legacy `RecoveryDisposition` fields mean `None`.
After the chosen dead-letter queue acknowledges enqueue, record `DeadLetterAcknowledged`; an explicit
discard uses `Discarded`. Acknowledgement follows the queue's retention contract and does not by itself
promise durable custody. Unknown acknowledgement leaves recovery eligible and can result in another enqueue.

The fenced disposition write requires the current ownership term and failure count. A just-failed handler
uses `recordFailure: true` to increment once and stamp application UTC, matching Redis's existing failure
timestamps. DLQ-only recovery uses `false` and preserves the count and timestamp, including at `Int32.MaxValue`.
Redis server time governs lease expiry in both recovery inventory and atomic admission. Inventory rechecks
each Processing candidate in a read-only, single-key Lua operation and returns the exact snapshot checked
on that key's server. The existing scan topology is unchanged; this does not add cluster-wide discovery.
The administrative overload requires exclusive control over
the whole entry lifecycle, including inbound and administrative activity; its count check is not a lease.

The existing maximum-filtered inventory and admission APIs keep their predicates. Ordinary admission,
`MarkProcessing`, and `MarkFailed` start a new lifecycle by clearing the marker. Successful processing remains
dominant. Recovery dispositions introduce no new TTL or cleanup policy. Coordinate writer upgrades: old
writers do not preserve this protocol, and legacy exhausted entries can replay an earlier acknowledged enqueue.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
