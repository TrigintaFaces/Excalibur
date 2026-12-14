# CDC and backfill cutover acceptance

The SQL backfill helper requires SQL Server 2016 or later; startup validation reads catalog fields introduced in that version. This is a minimum server requirement, not a claim that this probe has been executed against every supported version.

This executable runs the same two real SQL Server exercises as `SqlServerCdcBackfillCutoverShould`. It creates and drops uniquely named test databases, enables CDC, installs the shipping state/cutover scripts, and executes the actual coordinator, CDC processor, DataProcessor, task manager and `SqlServerBackfillStore<TRecord>`. SQL Server Agent must be enabled. `PROBE_SQL` must name a dedicated test instance whose login can create databases, enable CDC, inspect blocking sessions, and create/drop the isolated SQL login used for the least-privilege check. That temporary login receives only target-table SELECT/INSERT/UPDATE permissions; ordinary helper consumers do not need server administration rights. The test requires SQL Server's clock to use UTC; production callers configure their explicit source timezone.

The original 127 checks verify concurrent initialization, durable boundary reuse, operation-specific CDC checkpoints, an old business-date row committed after the cutoff, stale existence checks racing newer writes and tombstones, failure after a target commit, durable task restart, all-covered pages and newest-first composite pagination across mixed dates and ties. They execute the shipping DataProcessing creation and upgrade scripts and verify existing task progress survives repeat migration. Coverage and missing-only target writes use the shipping SQL helper; general CDC update application remains consumer code.

The additional 66 helper checks cover composite tenant identity, SQL collation/padding under both case-insensitive and BIN2 collations, duplicate positions, a batch exceeding 2000 key parameters, retained tombstones, concurrent insert/delete operations, cancellation while blocked before mutation, locking reads with RCSI enabled, error propagation and rollback, exact CLR key types, mutable binary-key snapshots, ambient/open-connection refusal, schema rejection, and successful startup without database VIEW DEFINITION. Competing commands must be observed waiting on held SQL locks, so merely starting two tasks is insufficient. Enabled triggers and unique IGNORE_DUP_KEY indexes are rejected, including under the limited login. These are 193 assertions across two provider scenarios, not 193 xUnit tests.

The cancellation arm accepts `OperationCanceledException` or the pinned SqlClient 7.1.1 cancellation error collection only after its token was canceled and its command was observed blocking. It retains the no-committed-row and successful-retry checks and logs the observed failure shape. Other SQL errors still fail the scenario. See [SqlClient cancellation issue #26](https://github.com/dotnet/SqlClient/issues/26); the shipping helper does not normalize provider exceptions.

The pinned SqlClient 7.1.1 stack emits trimming and NativeAOT diagnostics. Following this repository's SQL native acceptance policy in `.github/workflows/ci.yml`, publish with the eight observed codes remaining visible but nonfatal:

```powershell
dotnet publish samples/10-aot/CdcBackfillCutover -c Release -r win-x64 `
  -p:BuildExamplesAndTests=true `
  -p:NuGetLockFilePath=obj/cutover-native/packages.lock.json `
  "-p:WarningsNotAsErrors=IL2026%3BIL2057%3BIL2067%3BIL2070%3BIL2072%3BIL2075%3BIL2111%3BIL3050"
```

Retain a separate strict, zero-warning framework build and the complete native publish log. Analysis remains enabled and detailed; this command does not suppress diagnostics. Set `PROBE_SQL`, then run the published executable directly; both the 127-check CDC marker and the 66-check helper marker must finish. Running the managed DLL does not prove NativeAOT. Keep the copied SQL scripts beside the executable.

This establishes the tested SQL-authenticated CDC/backfill path. It does not certify warning-free SqlClient NativeAOT support or untested authentication, enclave, vector, or UDT features. It covers the direct CDC processor path and does not claim Quartz scheduling is NativeAOT compatible. See the [upstream NativeAOT tracking issue](https://github.com/dotnet/SqlClient/issues/1947) for the driver's remaining limitations.

The bounded comparison processes 128 SQL rows with producer/queue size 128 and consumer batches up to 32. Each all-covered and half-covered population warms scalar and batched coverage paths, then runs three alternating pairs. `CDC_BACKFILL_COST` lines report handler calls, handler input batch sizes, insert outcomes, accounted records, elapsed time and the process-wide allocation delta around `ProcessDataTasksAsync` only. These counters do not observe the helper's internal SQL command count or chunks. Schema validation/setup, target reset, enqueue and result verification are outside that region. This compares the actual managed/native task paths, not a synthetic callback loop; it is not a general throughput claim.

For a small standalone consumer example without linked acceptance code, see [SQL Server backfill](../../09-advanced/cdc/SqlServerBackfill/README.md).
