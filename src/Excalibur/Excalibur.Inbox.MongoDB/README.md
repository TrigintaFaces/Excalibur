# Excalibur.Inbox.MongoDB

MongoDB implementation of the inbox pattern for Excalibur.

## Acknowledged recovery outcomes

Legacy documents missing `recoveryDisposition` read and query as `None = 0`.
New writes persist the numeric marker. Stop old writers before deploying the new provider;
mixed old and new writers are unsupported. No data rewrite or new TTL is introduced.

`GetAllTenantsRecoveryEntriesAsync` includes due Failed entries and expired real Processing leases,
regardless of retry count, while excluding acknowledged recovery outcomes. `TryAcquireRecoveryLeaseAsync`
rechecks eligibility atomically and returns a fresh term with the current failure count.
The older maximum-filtered inventory and retry APIs retain their existing predicates.

After the selected dead-letter queue acknowledges enqueue, or after an explicit discard decision,
`RecordRecoveryDispositionAsync` stores `DeadLetterAcknowledged` or `Discarded`. A leased write requires
Processing status, the current term and the receipt's count. The administrative overload requires
exclusive ownership of the entire entry lifecycle, including ordinary delivery and deletion/recreation;
a count is not a fencing token. A stale/refused write changes nothing.

`recordFailure: true` records exactly one failure and updates the attempt time; `false` preserves both
count and time, including an exhausted `int.MaxValue` count. Both forms retain message content and clear
ownership and any supported retry schedule. Ordinary successful admission, MarkProcessing, MarkFailed,
and completion clear the marker atomically. Failed records receive no new expiration or cleanup policy.
An enqueue acknowledgement reflects that queue's retention contract, not universal durable custody;
unknown acknowledgements remain replayable and can cause another dead-letter enqueue.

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

The cutoff uses the existing BSON date and legacy date-subdocument comparison, at millisecond precision.
A fractional-millisecond cutoff is rounded down, so an otherwise eligible entry may be deferred by less
than one millisecond. Equality is refused; repeated calls with advancing cutoffs eventually admit it.

`FailRetryAsync` requires the entry to remain processing under that token and retry count. It increments
the count once, records the error and attempt time, and clears ownership in one conditional write.
Expiration alone does not invalidate settlement: replacement by another owner does. The payload,
metadata, message type, tenant and original receipt time remain intact.

This provider does not persist per-entry retry schedules. Pass `null` for `nextAttemptAt`; a non-null
value throws `NotSupportedException` before any write. The retry drain retains its base cooldown floor.

Ownership uses a random `leaseToken` independent of `leaseExpiresAt`. Existing deadline-only leases
remain exclusive until expiry, but their deadline cannot authorize failure after upgrade. Deploy this
change with old processors drained or stopped; mixed old and new binaries do not provide the new fence.
