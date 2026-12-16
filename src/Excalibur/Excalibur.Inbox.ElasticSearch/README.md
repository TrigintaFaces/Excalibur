# Excalibur.Inbox.ElasticSearch

Elasticsearch implementation of the inbox pattern for Excalibur.

`CreateEntryAsync` stores the partition selected for the message key in the entry's `TenantId`.
The estate-wide failed-entry reader retains that value so a background retry can restore the original
tenant scope. `TryClaimAsync`, `TryMarkAsProcessedAsync`, and lease acquisition also capture the partition
before initialization and stamp it when creating an absent entry. Reacquiring an existing entry preserves
its stored tenant and message data; existing records with an omitted tenant are not migrated.

## Native AOT and trimming

The store serializes its own entry with source-generated metadata and sends and reads it through the
client's transport. What is stored does not depend on the `ElasticsearchClient` you supply: a client with
default settings and a client whose source serializer knows only your application's types store the same
entry, with every field, on a managed host and on a trimmed or Native AOT host. Your client supplies the
connection, authentication and node pool.

Metadata values may be strings, booleans, numbers, dates, GUIDs, JSON elements, and dictionaries or lists of
those. On a host without reflection-based serialization, a metadata value of any other type makes
`CreateEntryAsync` throw `NotSupportedException` naming the type, and nothing is stored. Convert such a value
to one of the supported forms before handing it to the inbox. Where reflection is available, a value of any
type is written as before.

`tests/harnesses/ConsumerTypeJsonAotProbe` (modes `inbox` and `inboxstrict`) publishes a Native AOT
executable and checks each write path's stored document over plain HTTP, and each read, against a real
Elasticsearch. Each runtime identifier needs its own publish and run.

## The index

The store creates its index, with this mapping, the first time it is needed: when the host starts
(both `UseElasticSearch` and `AddElasticsearchInboxStore` register a start-up check), and otherwise
before the store's first write that could create it or search of it.

```json
{
  "mappings": {
    "dynamic": false,
    "properties": {
      "status": { "type": "integer" },
      "retryCount": { "type": "integer" },
      "recoveryDisposition": { "type": "integer" },
      "lastAttemptAt": { "type": "date" },
      "processedAt": { "type": "date" },
      "leaseExpiresAt": { "type": "long" },
      "metadata": { "type": "object", "enabled": false }
    }
  }
}
```

Only the fields the store filters on are indexed. Everything else, metadata included, is stored in
the document and returned on read, and is not indexed. Two entries may therefore carry the same
metadata name with different value types, and neither affects whether the other can be recorded.

An index that already exists is checked against this mapping. If it differs (for example an index
Elasticsearch mapped dynamically for an earlier version of this package), the host fails to start,
and every store operation throws `InvalidOperationException` naming the index, what differs and
what to do. Nothing is read from or written to it. Stored entries are not migrated, and you have
two choices:

- To keep the record of processed messages, create a new index with the mapping above, reindex
  into it, and set `IndexName` to it.
- Otherwise delete the index and let the store recreate it at start-up. Deleting it deletes the
  record of which messages were processed, so a message processed before the deletion and
  delivered again after it is processed again.

To choose shard, replica or lifecycle settings, create the index yourself with this mapping before
the host starts.

The check needs permission to read the index mapping, and to create the index when it does not
exist. If Elasticsearch cannot be reached when the host starts, a warning is logged, the host
starts, and the store repeats the check before it is first needed.

## A read that fails is an error

A read, search or count that Elasticsearch refuses or does not answer throws
`InvalidOperationException` carrying Elasticsearch's response. `IsProcessedAsync` returns `false`
and `GetEntryAsync` returns `null` only when Elasticsearch answers that there is no entry; a failed
read is never reported as "not processed", an empty result or a zero count.

## Processed is terminal

`MarkProcessingAsync` and `MarkProcessedAsync` each read the entry and write it back only if it is
still at the version they read. If another writer marks the entry processed between the read and
the write, the write is refused, the entry is read again and found processed:
`MarkProcessingAsync` then returns without changing it, and `MarkProcessedAsync` throws
`InvalidOperationException` ("already processed"). Both make up to `MaxConcurrencyRetries` attempts
and throw if every one is refused; nothing is written in that case.

## Leases

`TryAcquireLeaseAsync` returns `null` when a live lease is held by another processor or the entry
is processed. `CompleteAsync` returns `false` when there is no entry, and `FailAsync` returns
`false` when the caller's lease is no longer current or there is no entry. Each of these is an
answer from Elasticsearch. If instead every one of `MaxConcurrencyRetries` attempts is refused
because the entry changed first, nothing was decided: the call throws `InvalidOperationException`,
nothing was written, and it can be repeated.

## Releasing a claim

`ReleaseAsync` removes a claim taken with `TryClaimAsync` so the message can be claimed again. It
returns normally when the claim was removed, when there was no entry, and when the entry is
processed. If Elasticsearch refuses the delete, or every one of `MaxConcurrencyRetries` attempts
loses to another writer that left the entry unfinished, it throws `InvalidOperationException` and
the claim is still held.

A claim taken with `TryClaimAsync` carries no lease and does not expire. While it is held, every
`TryClaimAsync` and `TryAcquireLeaseAsync` for that message and handler is refused. It is cleared by
calling `ReleaseAsync` again or by deleting the entry. The claim protocol carries no claim identity:
if a release did reach Elasticsearch and only its response was lost, and another delivery claimed the
message before the release was repeated, the repeated release removes that delivery's claim. The inbox
middleware does not use this protocol with this store: it takes a lease
(`TryAcquireLeaseAsync`), and an abandoned lease is offered for retry once it expires, on the
Elasticsearch node's clock.

## Registration

`AddElasticsearchInboxStore`, `UseElasticsearchInboxStore` and `UseElasticSearch` each register the
store as `IInboxStore`, both unkeyed and under the `"elasticsearch"` and `"default"` keys, so the
inbox service and the retry drain (`AddInboxHostedService`) resolve it. `AddElasticsearchInboxStore`
and `UseElasticsearchInboxStore` use the `ElasticsearchClient` you registered. `UseElasticSearch`
applies only what you set through it; options you configured earlier keep their values.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.


## Retry admission and failure

`ILeasedInboxStore.TryAcquireRetryLeaseAsync` admits only an existing failed entry or an expired
processing lease. The conditional write checks the current retry count against `maxAttempts` and
requires a missing last-attempt timestamp or one strictly before `lastAttemptBefore`. It returns an
`InboxRetryLease` containing the new ownership token and the retry count from that same transition.
A stale retry inventory cannot recreate a deleted entry or bypass the attempt limit or cooldown.

`FailRetryAsync` requires the entry to remain processing under that token and retry count. It increments
the count once, records the error and attempt time, and clears ownership in one conditional write.
Expiration alone does not invalidate settlement: replacement by another owner does. The payload,
metadata, message type, tenant and original receipt time remain intact.

This provider does not persist per-entry retry schedules. Pass `null` for `nextAttemptAt`; a non-null
value throws `NotSupportedException` before any write. The retry drain retains its base cooldown floor.

## Background recovery after retry exhaustion

`GetAllTenantsRecoveryEntriesAsync` finds unacknowledged recovery work without a retry-count ceiling.
The processor uses the stored count to choose another handler attempt or a dead-letter-only handoff.
`RecordRecoveryDispositionAsync` records `DeadLetterAcknowledged` only after the selected queue
acknowledges, or `Discarded` after an explicit discard decision. A queue acknowledgement promises that
queue's retention contract; it does not add durable retention to a discarding implementation.

The marker is cleared by successful ordinary admission, processing/failure transitions and completion.
The older maximum-filtered inventory/admission APIs retain their existing semantics. Missing legacy
markers mean `None`: upgrading may replay a dead letter previously acknowledged by an older version,
because neither its count nor error text proves acknowledgement. Stop old writers/drainers during the
upgrade. This change adds no TTL or cleanup of acknowledged Failed entries.

`recordFailure: false` preserves the count and last-attempt time, including `int.MaxValue`; true records
one failed handler invocation and rejects overflow before writing. Unknown queue or storage outcomes
remain retryable, so duplicates are possible. The retained acknowledgement-before-final-failure ordering
limits recorded failures, not all actual handler calls across ambiguous persistence or acknowledgement.

Recovery uses atomic scripts for lease admission and ownership/count-fenced acknowledgement. The new
`recoveryDisposition` field must be mapped as `integer`; startup validation refuses an existing index
without that mapping. With old writers stopped, an operator can add it to an otherwise compatible index:

```http
PUT your-inbox-index/_mapping
{"properties":{"recoveryDisposition":{"type":"integer"}}}
```

The store does not modify an existing index mapping. Documents without the field remain eligible through
an explicit missing-field query arm, so old documents do not need rewriting. A field already mapped with
a different type requires a compatible replacement index and reindexing as described above. Admission
retains the node clock for lease expiry; recorded failure times retain application UTC.
