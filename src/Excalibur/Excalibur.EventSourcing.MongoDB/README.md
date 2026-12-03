# Excalibur.EventSourcing.MongoDB

MongoDB event store implementation for Excalibur.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.

## Appending and reconciling retries

A multi-event append uses a MongoDB transaction and requires a replica set or a transaction-capable
sharded deployment. Single-event appends use an atomic document insert.

This store reports no global position: `AppendResult.FirstEventPosition` and `LastEventPosition` are
`null`, `StoredEvent.GlobalPosition` is `null` on every read, and the package implements no
`IGlobalStreamQuery`. Each batch reserves a block from a sequence counter before its documents are
written, so two concurrent batches can commit in the opposite order; the numbers are not a commit-ordered
prefix and are kept only as the batch anchor the retry check below compares.

Retry with the same tenant, stream, original expected version, and complete ordered event-ID list.
Recognition checks every document in the original version interval, including its common batch anchor
and count. Subsets, reordered lists, and combinations of independent commits are not recognized.
A recognized retry returns `AlreadyCommitted` with the resulting version and no positions.
Anonymous IDs and documents without batch evidence cannot certify a retry.

`Unknown` means the provider cannot establish the outcome after dispatch. It is not proof of rollback.
Reconcile before retrying with a new expected version or new IDs. The event-ID index does not enforce
permanent ownership; this repair does not establish payload equality or stream-incarnation protection.
MongoDB persistence and read/write concern settings still determine durability guarantees.

The driver retries a transaction for a transient transaction error and retries the commit operation for
an unknown commit result; these are different retry scopes. See
[MongoDB transaction error handling](https://www.mongodb.com/docs/manual/core/transactions-in-applications/).

## Executable examples

The [retry scenarios](../../../tests/integration/Excalibur.Integration.Tests/Data/EventStore/MongoDbAppendRetryWitnessShould.cs)
exercise exact retries, invalid batch witnesses, duplicate-key races, legacy metadata, and tenant capture
against a real replica set. With Docker available, run from the repository root:

```powershell
dotnet test tests/integration/Excalibur.Integration.Tests/Excalibur.Integration.Tests.csproj `
  -p:BuildExamplesAndTests=true -p:SolutionDir="$PWD/" -p:SolutionName=Excalibur `
  --filter "FullyQualifiedName~MongoDbAppendRetryWitnessShould"
```

Registration is unchanged; no new template option is required. These tests establish provider behavior
on the tested runtime, not MongoDB Native AOT deployment compatibility.
