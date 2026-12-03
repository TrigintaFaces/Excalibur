# Prepared outbox submissions

This runnable sample uses immutable preparation and generated JSON metadata with the in-memory or SQL provider.
It stages one message and two transport rows, retries the original handle, rejects changed input under
the same identity, and refuses an expired new admission. The default in-memory mode verifies a real drain snapshot. SQL mode independently reads the durable rows
and leaves its uniquely identified message for inspection; it does not run a SQL transport drain.

Use .NET 10. The default mode needs no external infrastructure:

```powershell
dotnet run --project samples/04-reliability/PreparedOutbox -c Release
```

For SQL mode, apply
[`001_CreateOutboxSchema.sql`](../../../src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql)
to a dedicated sample database before running. The provider does not provision tables automatically.
Set the connection string through the environment rather than editing source:

```powershell
$env:PREPARED_OUTBOX_SQL = '<connection string for the provisioned sample database>'
dotnet run --project samples/04-reliability/PreparedOutbox -c Release -- --sql
```

For native execution, install the Native AOT toolchain for your platform and publish for its runtime:

```powershell
dotnet publish samples/04-reliability/PreparedOutbox -c Release -r win-x64 -o artifacts/prepared-outbox-native
./artifacts/prepared-outbox-native/PreparedOutbox.exe
./artifacts/prepared-outbox-native/PreparedOutbox.exe --sql
```

The verified Windows x64 run succeeds against SQL Server 2022 CU27. Native publishing with the pinned
SqlClient 7.1.1 still reports upstream trimming/AOT warnings, which originate in that package rather
than in this framework and are recorded in the project's AOT warning baseline;
this is execution evidence for the paths below, not a warning-free Native AOT certification.

The same executable exercises generated header encoding, atomic insertion and receipt recognition in
both providers, plus the SQL driver in SQL mode. This sample's success does not verify other providers, transport delivery, encryption, or aggregate
repository integration. Those paths require their own acceptance runs.

Keep the returned handle when an attempt returns `Unknown`; retry that handle to reconcile its receipt.
Do not regenerate timestamps, identifiers, encryption output, or admission deadlines to bypass an uncertain
result. This sample deliberately fails on unexpected outcomes rather than hiding them in an unbounded loop.
Handles are process-local. They do not provide crash recovery across a restarted producer.

The fixed admission deadline is separate from delivery scheduling and payload retention. A retained
matching receipt can establish earlier acceptance after expiry. The in-memory admission clock prevents
an expired handle from inserting after receipt removal. SQL retains that protection in a durable
control row inside its receipt table, including across server clock rollback. `AdmissionExpired` does not
prove that an earlier uncertain attempt rolled back. Receipts use versioned SHA-256 digests and rely on
collision resistance, not equality of reconstructed mutable delivery records.

An ordinary prepared handle owns atomic admission; SQL implements that with its own transaction. A transactional prepared handle remains provisional
until its caller commits. The two capabilities cannot be cast into each other. No new project template is
needed for this optional API; add the SQL provider and generated metadata to the application's existing host.

In-memory acceptance lasts only for the owning store instance. It is not durable across disposal or
restart. Its receipt count is separately bounded by `MaxPreparedSubmissions`; expired receipts can be
cleaned, while unexpired receipts are retained even after payload cleanup. Its admission clock keeps a
nondecreasing observed time, so a backward clock jump cannot reopen an expired admission. SQL uses a durable nondecreasing floor instead. Never delete or reset its `RecordKind=0` control row;
receipt counts and maintenance must target `RecordKind=1`. Missing history fails closed, and rerunning
the schema never recreates it. A forward clock jump can shorten admission availability in either provider.
