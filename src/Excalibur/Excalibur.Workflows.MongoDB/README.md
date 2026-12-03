# Excalibur.Workflows.MongoDB

MongoDB implementation of the durable workflow instance index for Excalibur.

## Part Of

The [Excalibur](https://github.com/Excalibur-Framework) durable-execution engine (`Excalibur.Workflows`).

## What It Provides

A restart-durable `IWorkflowInstanceIndex`: the schedule of unfinished instances (status, next wake time,
lease owner, fencing token, wake sequence). With it, an instance waiting on a timer, a signal or a retry is
resumed after a restart and by any node running the workflow pump. Every claim, renewal, release and wake
is one single-document write compared against the server's clock (`$$NOW`), so MongoDB 4.2 or later is
required.

```csharp
services.AddWorkflows(WorkflowPayloadContext.Default);
services.AddMongoDbWorkflowInstanceIndex(options =>
{
    options.ConnectionString = configuration.GetConnectionString("Workflows")!;
    options.DatabaseName = "workflows";
});
```

The collection and its due-entry index are created on first use. Each entry's `_id` is the
`(tenant, instance)` pair, so creating an instance that exists never resets its fencing token.

The journal is your event store; register a MongoDB event store for it (`Excalibur.EventSourcing.MongoDB`).
The signal inbox is registered separately.
