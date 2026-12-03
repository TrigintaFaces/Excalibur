# Excalibur.Workflows.Postgres

PostgreSQL implementation of the durable workflow instance index for Excalibur.

## Part Of

The [Excalibur](https://github.com/Excalibur-Framework) durable-execution engine (`Excalibur.Workflows`).

## What It Provides

A restart-durable `IWorkflowInstanceIndex`: the schedule of unfinished instances (status, next wake time,
lease owner, fencing token, wake sequence). With it, an instance waiting on a timer, a signal or a retry is
resumed after a restart and by any node running the workflow pump. Every claim, renewal, release and wake
is one conditional statement compared against the server's clock (`now()`); claims lock their rows
`FOR UPDATE SKIP LOCKED`, so concurrent pumps never claim one entry twice.

```csharp
services.AddWorkflows(WorkflowPayloadContext.Default);
services.AddPostgresWorkflowInstanceIndex(options =>
    options.ConnectionString = configuration.GetConnectionString("Workflows")!);
```

Provision `Scripts/001_CreateWorkflowInstanceIndexSchema.sql` before the first workflow starts; the index
never creates its table. Its primary key `(tenant_id, instance_id)` is load-bearing: it is what keeps a
second start of an existing instance from resetting its fencing token. Tenant ids compare by bytes
(`COLLATE "C"`).

The journal is your event store; register a PostgreSQL event store for it
(`Excalibur.EventSourcing.Postgres`). The signal inbox is registered separately.
