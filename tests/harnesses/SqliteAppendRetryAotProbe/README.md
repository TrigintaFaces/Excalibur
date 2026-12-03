# SQLite append retry native probe

This executable requires native code and disables reflection-based JSON serialization. It checks
append, original receipt recovery after a later append, rejection of incomplete witnesses and
matching-head identity reuse, loaded event order, metadata, transactional history, retry uncertainty,
and callback rollback against a temporary SQLite database.

From the repository root on a machine with the native compiler prerequisites:

```powershell
dotnet publish tests/harnesses/SqliteAppendRetryAotProbe -c Release -r win-x64 -p:BuildExamplesAndTests=true -o artifacts/sqlite-native
& ./artifacts/sqlite-native/SqliteAppendRetryAotProbe.exe
```

Both commands must succeed. A managed run deliberately fails. The 2026-11-22 Windows x64 strict publish and native execution pass after replacing the event-store
data path with explicit SQLite commands. The initial Dapper failure is retained in the verification
evidence for `Excalibur_Dispatch-n917kv`; other data paths remain under that work item.
Do not suppress trimming or AOT diagnostics to pass this probe. This probe does not cover snapshots,
subscriptions, projections, or transport adapters and cannot certify those capabilities.
