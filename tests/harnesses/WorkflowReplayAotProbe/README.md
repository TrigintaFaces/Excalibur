# Bounded workflow replay consumer

Uses public registration and generated journal/payload metadata. It creates a two-event completed
workflow, replays at the exact limit without executing its body again, then lowers the limit and
requires rejection. The workflow unit suite separately counts fetched rows and covers short pages.

From the repository root:

```powershell
dotnet publish tests/harnesses/WorkflowReplayAotProbe/WorkflowReplayAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:SolutionDir=D:/Excalibur.Dispatch/ -p:SolutionName=Excalibur -o artifacts/workflow-native
& artifacts/workflow-native/WorkflowReplayAotProbe.exe
```

Replace `SolutionDir` with your checkout's absolute path, including its trailing slash.
The default `InMemory` profile needs no external service. Its state exists only within the process.

For SQL Server, select `-p:WorkflowProvider=SqlServer` at build/publish time and set `WORKFLOW_SQL`
to an isolated test database connection string. Provision the event-store scripts `001`, `002`, and
`006` from `src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts` first, with quoted identifiers
enabled. Every invocation uses a new instance ID and leaves its journal available for inspection.
For a managed run, use `dotnet build` with the same provider property, then run the resulting DLL.

SQL Server managed behavior passes. SQL native publication currently fails in the pinned SqlClient
dependency (tracked by `Excalibur_Dispatch-481e8z`); it must not be reported as a passing native profile.
Provider selection is explicit so this failure does not contaminate the independent in-memory result.
The probe does not suppress trimming or dynamic-code diagnostics.

For a self-contained relational native check, publish with `-p:WorkflowProvider=Sqlite` and set
`WORKFLOW_SQLITE` to an isolated database file before running the executable. The probe copies and
applies the shipping SQLite schema before resolving the workflow engine; bounded reads do not create
schema. The SQLite native profile passes the same exact-limit and oversized-journal scenarios.
The database is retained for inspection. Remove only that test database and its `-wal`/`-shm` files
after the process exits if you no longer need them.
