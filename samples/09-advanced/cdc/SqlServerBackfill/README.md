# SQL Server missing-only backfill

This consumer sample maps a complete `(TenantId, CustomerId)` identity explicitly, adapts `SqlServerBackfillStore<CustomerSnapshot>` to `IBatchBackfillRecordHandler<CustomerSnapshot>`, and demonstrates batched coverage, atomic insertion, retry, and a retained delete marker. It uses the shipping provider directly and contains no linked test implementation.

The helper requires SQL Server 2016 or later because its startup schema validation reads catalog fields introduced in that version.

Apply [setup.sql](setup.sql) to a dedicated SQL Server sample database. The program performs no schema changes. Set `BACKFILL_SQL` to that database, then run from the repository root:

```powershell
dotnet run --project samples/09-advanced/cdc/SqlServerBackfill -c Release -p:BuildExamplesAndTests=true
```

The login needs `SELECT`, `INSERT`, and `UPDATE` on the target table. Startup checks the deployed metadata before returning a store. The primary key contains the entire identity, the tombstone marker is a nonnullable `bit`, and the payload is nullable so a delete can create a key-only tombstone. Enabled DML triggers and enabled unique indexes using `IGNORE_DUP_KEY` are refused. Keep the validated schema stable for the store's lifetime.

Each run generates a new tenant and leaves one live row and one tombstone. The console prints that tenant so you can inspect the rows. Dispose of the dedicated sample database when finished. Never purge production tombstones while an older backfill or retry can still arrive.

`ExistsBatchAsync` preserves input order and duplicate positions. A `true` covers either a live row or a tombstone. A negative lookup is only a hint: `TryInsertIfMissingAsync` makes the decision again under SQL locking, so an intervening newer row or delete survives. SQL equality follows the target index's collation and padding rules; use a tenant representation and schema that implement your required identity semantics.

In a DataProcessing application, register the validated store instance and the adapter with `AddBackfillRecordHandler<CustomerBackfillHandler, CustomerSnapshot>()`. Your processor still supplies `IBackfillRecordFetcher<CustomerSnapshot>`, uses the persisted `BackfillWindow`, and fetches a stable newest-first cursor such as `(ChangedAtUtc, CustomerId)`. See [DataProcessing](../../../../docs-site/docs/patterns/data-processing.md) and [CDC cutover](../../../../docs-site/docs/patterns/cdc.md) for the shared cutoff, durable task, and checkpoint configuration.

CDC updates remain application-owned. Apply CDC changes in source order, including retries of an uncertain delete; this store does not compare source versions or perform general upserts. Every helper operation owns its connection and local transaction and refuses an ambient transaction. An exception or cancellation after the server commits can leave an uncertain outcome; retrying missing-only insertion is safe, while delete retries must remain ordered with subsequent CDC changes.

For actual NativeAOT and real-provider race verification, use the separate [CDC/backfill acceptance executable](../../../10-aot/CdcBackfillCutover/README.md). Its SqlClient vendor-diagnostic limitations apply; this small managed demo does not claim warning-free NativeAOT support.
