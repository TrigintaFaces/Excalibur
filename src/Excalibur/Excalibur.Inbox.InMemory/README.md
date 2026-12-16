# Excalibur.Inbox.InMemory

In-memory implementation of the inbox pattern for Excalibur, suitable for development and testing.

Background recovery inventories unfinished failed or expired leased entries regardless of their failure
count. `InboxEntry.RecoveryDisposition` records a dead-letter acknowledgement or explicit discard;
these entries remain `Failed` and are excluded only from the recovery APIs. Ordinary re-admission clears
the marker without resetting the count. Successful completion remains unfenced and records `Processed`.
Admission and recovery settlement use the same store lock and distinct lease identities. No new expiry
or cleanup policy applies to acknowledged failures. This store remains process-local and loses all state
on restart; use a persistent provider when restart durability is required.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
