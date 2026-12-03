# Excalibur.Workflows

Embedded durable-execution engine for the Excalibur framework. Run durable workflows on the event store
you already have — no separate server, sidecar, or dedicated database.

A workflow body is ordinary async C#. Every non-deterministic decision (activity calls, timers, signals,
time, identifiers, continue-as-new) flows through an `IWorkflowContext` and is recorded to an append-only
journal. An instance runs in episodes: each replays the journal (activities whose completion is already
journaled return their recorded result without re-executing), runs the body until it completes or must
wait, journals the wait and ends. An instance index records when the instance is next due, and the hosted
pump (or `IWorkflowResumer` from a serverless timer) resumes it. The in-process index is the default; for
resumption after a restart or on another node, register a durable index: `AddSqlServerWorkflowInstanceIndex`
(`Excalibur.Workflows.SqlServer`), `AddPostgresWorkflowInstanceIndex` (`Excalibur.Workflows.Postgres`) or
`AddMongoDbWorkflowInstanceIndex` (`Excalibur.Workflows.MongoDB`).

The example below defines the application payloads and activity as well as registration and invocation.
Configure the host's real `IEventStore` and `IEventSerializer` first, then call `CheckoutWorkflow.Configure`
before building that host. Supply your own `ICardPayments` implementation; it must deduplicate charges by
the activity context's `IdempotencyKey`. Call `StartAsync` with that host's service provider and a stable
order ID.
The interface and records below belong to the application, not the framework.

```csharp
using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Excalibur.Workflows;
using Microsoft.Extensions.DependencyInjection;

public static class CheckoutWorkflow
{
    public static void Configure(IServiceCollection services, ICardPayments payments)
    {
        services.AddSingleton<ICardPayments>(payments);
        services
            .AddWorkflows(WorkflowPayloadContext.Default)
            .AddActivity<ChargeCard, ChargeRequest, Receipt>("charge-card")
            .AddWorkflow<Order, Receipt>("checkout", async (ctx, order, ct) =>
                await ctx.CallActivityAsync<Receipt>("charge-card", order.Charge, ct));
    }

    public static ValueTask StartAsync(IServiceProvider services, Order order, CancellationToken ct) =>
        services.GetRequiredService<IWorkflowExecutor>()
            .StartAsync("checkout", instanceId: order.Id, input: order, cancellationToken: ct);
}

public sealed record Order(string Id, ChargeRequest Charge);
public sealed record ChargeRequest(decimal Amount);
public sealed record Receipt(string PaymentId);

public interface ICardPayments
{
    ValueTask<Receipt> ChargeAsync(ChargeRequest request, string idempotencyKey, CancellationToken cancellationToken);
}

public sealed class ChargeCard(ICardPayments payments) : IActivity<ChargeRequest, Receipt>
{
    // The key is stable across attempts of this step and qualified by the tenant.
    public ValueTask<Receipt> ExecuteAsync(ChargeRequest input, WorkflowActivityContext context, CancellationToken cancellationToken) =>
        payments.ChargeAsync(input, context.IdempotencyKey, cancellationToken);
}

[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(ChargeRequest))]
[JsonSerializable(typeof(Receipt))]
internal sealed partial class WorkflowPayloadContext : JsonSerializerContext;
```

Supply generated metadata for every additional activity, workflow and signal payload type.

The non-null resolver overload has no implicit reflection fallback; an uncovered payload fails by type.
The parameterless `AddWorkflows()` remains available for ordinary JIT hosts and preserves late
`WorkflowOptions.PayloadTypeInfoResolver` configuration, but it now carries honest trimming and dynamic-code
warnings. Even if you previously set that property to a generated context, migrate to the explicit overload
to select the annotation-free route. Options are composed once per service provider and are read-only.
Repeated identical explicit resolvers are idempotent; different explicit resolvers, or a different non-null
resolver in options, are refused. A harmless parameterless call never overrides an explicit resolver.

Activities run **at-least-once** and therefore **must be idempotent**: a crash, a lost lease or a retry
between an activity running and its completion being journaled runs it again. Pass
`WorkflowActivityContext.IdempotencyKey` to the system the activity changes.

## Bounded journal reads

The selected outer `IEventStore` must expose `IEventStoreStreamReader` through `GetService`.
The engine captures the tenant, replay limit and authoritative stream head before fetching journal
payloads. A journal whose row count exceeds `WorkflowOptions.MaxReplayEvents` is rejected before those rows are loaded.
Otherwise it reads every version through that head, including when the provider returns short pages.
Missing pages, gaps and foreign stream rows stop replay before the workflow body runs. An erased payload,
an unknown entry type or an oversized journal makes the instance `Unreplayable`; it can be terminated.
Later appends are not chased; this is not a lock against concurrent workflow runners.

The in-memory provider, SQLite with a provisioned schema, the authoritative SQL Server/PostgreSQL
reader profiles, MongoDB, Cosmos DB and Firestore expose this capability. Cosmos DB requires the account
default consistency, and any client-level override, to be Session or stronger. SQLite URI filenames do not expose it; use the ordinary
connection-string filename/memory settings instead.
SQL Server requires framework-owned primary connections; a borrowed connection does not expose it.
Decorators must preserve the capability through their own boundary. Unsupported compositions throw
`NotSupportedException` before workflow execution, with no fallback to an unbounded load.
The in-memory provider is for local execution/testing and does not survive process termination.

The limit bounds journal rows, not payload bytes. A nonempty replay adds one head query before its
bounded page reads; an oversized journal fetches no payload rows. Tiered cold storage can still download
whole archive objects. Choose the limit and payload sizes for the host's memory budget.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
