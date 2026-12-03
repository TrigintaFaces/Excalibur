# Excalibur.Workflows.SqlServer

SQL Server implementations of the durable workflow signal inbox and the workflow instance index for
Excalibur.

## Part Of

The [Excalibur](https://github.com/Excalibur-Framework) durable-execution engine (`Excalibur.Workflows`).

## What It Provides

A restart-durable `IWorkflowSignalInbox`. Admitted signals and their deduplication keys are persisted to
SQL Server, so a signal admitted but not yet drained survives a process restart, and a producer's
redelivery of the same `(instanceId, signalId)` after a restart is still deduplicated — the guarantee the
in-process default cannot make.

It also provides a restart-durable `IWorkflowInstanceIndex`: the schedule of unfinished instances (status,
next wake time, lease owner, fencing token, wake sequence). With it, an instance waiting on a timer, a
signal or a retry is resumed after a restart and by any node running the workflow pump. Every claim,
renewal, release and wake is one conditional statement compared against the server's clock
(`SYSDATETIMEOFFSET()`).

```csharp
services.AddSqlServerWorkflowInstanceIndex(options =>
    options.ConnectionString = configuration.GetConnectionString("Workflows")!);
```

Provision `Scripts/002_CreateWorkflowInstanceIndexSchema.sql` before the first workflow starts; the index
never creates its table. Its primary key `(TenantId, TenantIdLength, InstanceId)` is load-bearing: it is what
keeps a second start of an existing instance from resetting its fencing token.

## Usage

```csharp
// Use your source-generated context covering workflow, activity and signal payloads.
services.AddWorkflows(WorkflowPayloadContext.Default);

// Wire the durable SQL Server signal inbox (overrides the in-process default) and, in the same call,
// register the durability and tenant-scoping capability markers.
services.AddSqlServerWorkflowSignalInbox(options =>
{
    options.ConnectionString = configuration.GetConnectionString("Workflows")!;
    options.SchemaName = "dbo";
    options.TableName = "workflow_signal_inbox";
});

// Optional: fail host start if a durable signal inbox is NOT wired (a deployment that requires
// restart-durable signals opts in to this guard).
services.RequireDurableSignalInbox();
```

### Multi-tenancy

The signal mailbox is tenant-owned: a signal belongs to the tenant whose workflow instance it addresses,
and the durable table carries the tenant in its unique key (`UNIQUE (TenantId, TenantIdLength, InstanceId, SignalId)`), so
two tenants using the same signal id are kept distinct rather than the second being treated as a
duplicate. This registration attests that scoping as part of wiring the store.

A host that supplies its **own** `IWorkflowSignalInbox` — for example to run signal admission across
processes — must register it through `AddTenantAwareStore<IWorkflowSignalInbox, TInbox>()` (or emit
`ITenantScopingCapability<IWorkflowSignalInbox>` some other way) when multi-tenancy is enabled. A plainly
registered inbox attests nothing and the host is refused at start, rather than silently deduplicating one
tenant's signal against another tenant's key.

### Schema

The store never creates its table at runtime. Run the shipped, idempotent DDL script against the target
database before the first signal is admitted:

```
Scripts/001_CreateWorkflowSignalInboxSchema.sql
```

It creates the table below (shown here for reference; the script is the source of truth and is safe to
re-run):

```sql
CREATE TABLE [dbo].[workflow_signal_inbox] (
    Sequence    BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    TenantId    NVARCHAR(64)  COLLATE Latin1_General_BIN2 NOT NULL,
    TenantIdLength AS DATALENGTH(TenantId) PERSISTED NOT NULL,
    InstanceId  NVARCHAR(200)        NOT NULL,
    SignalId    NVARCHAR(200)        NOT NULL,
    SignalName  NVARCHAR(200)        NOT NULL,
    PayloadJson NVARCHAR(MAX)        NULL,
    CONSTRAINT UQ_workflow_signal_inbox UNIQUE (TenantId, TenantIdLength, InstanceId, SignalId)
);
```

The `UNIQUE (TenantId, TenantIdLength, InstanceId, SignalId)` constraint is required for correctness, not just hygiene: it
is what makes a producer's redelivery of an already-admitted signal a no-op. Omit it and every redelivery is
admitted a second time, silently breaking exactly-once signal delivery.

`TenantId` is part of that constraint rather than a filter applied over it, and the distinction matters in
both directions. A redelivery *within* one tenant still collides and is still refused. But two tenants
presenting the same `(InstanceId, SignalId)` are two different signals, and under a constraint that omitted
the tenant the second was refused admission and silently discarded — its workflow then waited for a signal
the system had received and thrown away, with no error and no row left behind. The host verifies this exact
four-column key and computed length at startup. Every enqueue and drain also verifies the actual
connection, including when the inbox is constructed directly. Filtered, disabled, superset, and
`IGNORE_DUP_KEY` indexes cannot establish this guarantee. Schema metadata must be visible to the
application principal. Keep the schema stable while operations run.

Tenant IDs are ordinal: `tenant` and `tenant ` are distinct, as are the untenanted partition and a named
`__untenanted__ ` tenant. BIN2 alone does not distinguish trailing spaces in SQL comparisons; the
persisted byte length protects uniqueness, and reads also compare the exact binary value.

`TryEnqueueAsync` returns `false` only when the exact tenant's signal identity already exists. Other
unique-constraint failures surface as errors. Successful admission is confirmed from the inserted row;
it does not depend on affected-row counts or `NOCOUNT` settings. A database provisioned by an earlier
prerelease has no in-place upgrade path; re-provision it from
`Scripts/001_CreateWorkflowSignalInboxSchema.sql`. `Sequence` is an `IDENTITY` arrival
column: drain order is the monotonic append sequence, never a wall-clock timestamp, so consumption is
deterministic and reproducible.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
