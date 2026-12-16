# Excalibur.Inbox.DynamoDb

Amazon DynamoDB implementation of the inbox pattern for Excalibur.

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

Recovery admission returns the current failure count with the new lease from one conditional update.
Finalization checks the current term, count, Processing status and unacknowledged marker. An expired but
unreplaced term may finalize. Recovery inventory scans the existing table with an absent-or-zero
`recovery_disposition` predicate; no additional secondary index or table migration is required.
Lease timing still uses application UTC and requires synchronized application clocks.
