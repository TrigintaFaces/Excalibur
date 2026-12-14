# Excalibur.Inbox.Firestore

Google Cloud Firestore implementation of the inbox pattern for Excalibur.

`CreateEntryAsync` stores the partition selected for the message key in the entry's `TenantId`.
The estate-wide failed-entry reader retains that value so a background retry can restore the original
tenant scope. `TryClaimAsync`, `TryMarkAsProcessedAsync`, and lease acquisition also capture the partition
before initialization and stamp it when creating an absent entry. Reacquiring an existing entry preserves
its stored tenant and message data; existing records with an omitted tenant are not migrated.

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

Both retry methods throw `InvalidOperationException` if conditional writes keep conflicting through
`MaxConcurrencyRetries`. Exhausted contention does not establish that an entry is ineligible or its
receipt is obsolete; `null` from admission and `false` from failure require an observed refusal.
The ordinary `TryAcquireLeaseAsync` and `FailAsync` methods retain their existing exhaustion behavior.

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

Recovery admission and finalization use snapshot-version preconditions to bind their status, count,
marker and ownership checks to the write. Admission uses the existing server read/lease clock;
recorded failure times retain the existing application UTC clock. Inventory pages status candidates
in document-ID order and filters missing/zero `recoveryDisposition` values after reading: a field-equality
query alone would omit legacy documents. Pages containing only acknowledged rows are skipped until
eligible work or the end is reached. This uses the existing status index and adds no marker index or TTL.
