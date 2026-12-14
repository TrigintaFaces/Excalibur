# Excalibur.Inbox.CosmosDb

Azure Cosmos DB implementation of the inbox pattern for Excalibur.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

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

This provider has no lease protocol. Recovery inventory returns Failed entries only; it cannot reclaim
Processing claims. The administrative acknowledgement method requires exclusive access to the entire
entry lifecycle, including inbound delivery, administration and deletion/recreation. Running only one
background processor does not establish that exclusion. Its ETag check protects the final conditional
write and Processed precedence; it does not fence ownership across an earlier queue handoff.

The new JSON field is `recovery_disposition`, with dual serializer annotations and default zero.
The recovery query explicitly includes documents where the field is undefined and uses the existing
container indexing policy. With a custom indexing policy, ensure status, recovery_disposition and
last_attempt_at remain queryable. No lease, TTL or automatic container-schema change is introduced.
