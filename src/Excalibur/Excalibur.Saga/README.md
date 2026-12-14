# Excalibur.Saga

Saga state persistence and coordination for distributed transactions in .NET applications.

## Overview

`Excalibur.Saga` provides the foundation for implementing the Saga pattern - a way to manage distributed transactions across multiple services without requiring two-phase commit (2PC). It ensures data consistency in microservices architectures by coordinating compensating transactions when failures occur.

## Installation

```bash
dotnet add package Excalibur.Saga
```

For SQL Server persistence:

```bash
dotnet add package Excalibur.Saga.SqlServer
```

## Features

| Feature                   | Description                                      |
| ------------------------- | ------------------------------------------------ |
| **ISagaStore**            | Saga state persistence abstraction               |
| **SagaOptions**           | Configuration for timeouts, retries, concurrency |
| **Compensation Tracking** | Track compensation status per step               |
| **Retry Policies**        | Built-in exponential backoff and fixed delay     |
| **AOT Compatible**        | Full Native AOT support                          |
| **Provider Agnostic**     | Pluggable storage backends                       |

## Quick Start

### 1. Register Services

```csharp
using Microsoft.Extensions.DependencyInjection;

// AddSagas configures the saga BUILDER; SagaOptions is a separate surface reached through the
// builder's Services collection.
services.AddExcalibur(x => x.AddSagas(saga =>
    saga.Services.Configure<SagaOptions>(options =>
    {
        options.MaxConcurrency = 10;
        options.DefaultTimeout = TimeSpan.FromMinutes(30);
        options.MaxAttempts = 3;
        options.RetryDelay = TimeSpan.FromMinutes(1);
    })));

// Add SQL Server persistence (optional)
services.AddExcalibur(excalibur => excalibur.AddSagas(saga =>
    saga.UseSqlServer(sql => sql.ConnectionString(connectionString))));
```

### 2. Define Saga State

```csharp
using Excalibur.Dispatch.Messaging;

public class OrderFulfillmentState : SagaState
{
    public Guid OrderId { get; set; }
    public Guid CustomerId { get; set; }
    public decimal TotalAmount { get; set; }

    // Step completion tracking
    public bool OrderCreated { get; set; }
    public bool PaymentProcessed { get; set; }
    public bool InventoryReserved { get; set; }
    public bool ShipmentScheduled { get; set; }

    // Compensation tracking
    public bool PaymentRefunded { get; set; }
    public bool InventoryReleased { get; set; }

    // Error information
    public string? FailureReason { get; set; }
    public DateTimeOffset? FailedAt { get; set; }
}
```

### 3. Implement Saga Orchestrator

A saga is a state machine. Derive from `ProcessManager<TData>` and declare, per state, which
messages it accepts and where each one leads. The framework routes the message, applies the
transition and persists the state; there is no switch to write and no event plumbing to maintain.

```csharp
using Excalibur.Dispatch;
using Excalibur.Saga.StateMachine;
using Microsoft.Extensions.Logging;

public sealed class OrderFulfillmentSaga : ProcessManager<OrderFulfillmentState>
{
    public OrderFulfillmentSaga(
        OrderFulfillmentState state,
        IDispatcher dispatcher,
        ILogger<OrderFulfillmentSaga> logger)
        : base(state, dispatcher, logger)
    {
        // Initially: what the saga accepts before it has transitioned anywhere.
        Initially(initial => initial
            .When<StartOrderFulfillment>(start => start
                .Then(ctx =>
                {
                    ctx.Data.OrderId = ctx.Message.OrderId;
                    ctx.Data.CustomerId = ctx.Message.CustomerId;
                    ctx.Data.TotalAmount = ctx.Message.TotalAmount;
                })
                .TransitionTo("AwaitingPayment")));

        During("AwaitingPayment", awaiting => awaiting
            .When<PaymentProcessed>(processed => processed
                .Then(ctx => ctx.Data.PaymentProcessed = true)
                .TransitionTo("ReservingInventory"))
            // A guard keeps the unhappy path explicit rather than buried in a handler body.
            .When<PaymentFailed>(failed => failed
                .Then(ctx =>
                {
                    ctx.Data.FailureReason = ctx.Message.Reason;
                    ctx.Data.FailedAt = DateTimeOffset.UtcNow;
                })
                .TransitionTo("Compensating")));

        During("ReservingInventory", reserving => reserving
            .When<InventoryReserved>(reserved => reserved
                .Then(ctx => ctx.Data.InventoryReserved = true)
                .TransitionTo("Shipping")));

        During("Shipping", shipping => shipping
            .When<ShipmentScheduled>(scheduled => scheduled
                .Then(ctx => ctx.Data.ShipmentScheduled = true)
                .Complete()));

        // Compensation is a state like any other. The state base tracks what is still owed in
        // PendingCompensations, so a restarted saga resumes where it stopped.
        During("Compensating", compensating => compensating
            .When<PaymentRefunded>(refunded => refunded
                .Then(ctx => ctx.Data.PaymentRefunded = true)
                .Complete()));
    }
}
```

`OnEnter` and `OnExit` on a state run side effects at the boundary, and `If` guards a transition on
the message and the current data:

```csharp
During("AwaitingPayment", awaiting => awaiting
    .OnEnter(data => data.PaymentRequestedAt = DateTimeOffset.UtcNow)
    .When<PaymentProcessed>(processed => processed
        .If((data, message) => message.Amount >= data.TotalAmount)
        .Then(ctx => ctx.Data.PaymentProcessed = true)
        .TransitionTo("ReservingInventory")));
```

## Core Concepts

### Which base class to derive from

This package ships two saga base classes, and they are not alternatives to pick between — one
derives from the other:

| Base class | State constraint | What it adds |
| --- | --- | --- |
| `SagaBase<TSagaState>` | `TSagaState : SagaState` | Implements `ISaga<TSagaState>`. Handles events, dispatches commands, and tracks completion and compensation. You decide what "progress" means by reading your own state. |
| `ProcessManager<TData>` | `TData : ProcessManagerState` | Derives from `SagaBase<TData>` and adds an explicit state machine: named states you register, with the current state persisted on `ProcessManagerState.CurrentStateName`. |

Because `ProcessManager<TData>` *is* a `SagaBase<TData>`, everything described elsewhere in this
README — the store, timeouts, compensation, retries, the SQL Server schema — applies to both.

Derive from `ProcessManager<TData>` when your saga's position is naturally one of a few named
states that you want persisted and visible when inspecting a stored saga. Derive from
`SagaBase<TSagaState>` directly when progress is implied by the data you already keep and a
separate state name would be a second source of truth.

`ProcessManagerState` derives from `SagaState`, so a process manager's state carries everything
described under [Saga State](#saga-state) plus the current state name.

### Saga State

The `SagaState` base class provides essential tracking:

```csharp
public abstract class SagaState
{
    /// <summary>
    /// Unique identifier for this saga instance.
    /// </summary>
    public Guid SagaId { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Whether the saga has completed (successfully or via compensation).
    /// </summary>
    public bool Completed { get; set; }

    /// <summary>
    /// Current step in the saga workflow.
    /// </summary>
    public int CurrentStep { get; set; }

    /// <summary>
    /// When the saga was started.
    /// </summary>
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
}
```

### Saga Store

`ISagaStore` persists saga state across process restarts:

```csharp
public interface ISagaStore
{
    Task<TSagaState?> GetAsync<TSagaState>(
        Guid sagaId,
        CancellationToken cancellationToken)
        where TSagaState : SagaState;

    Task SaveAsync<TSagaState>(
        TSagaState state,
        CancellationToken cancellationToken)
        where TSagaState : SagaState;

    Task DeleteAsync(
        Guid sagaId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<TSagaState>> GetPendingAsync<TSagaState>(
        CancellationToken cancellationToken)
        where TSagaState : SagaState;
}
```

### Compensation Status

Track compensation state per step:

```csharp
public enum CompensationStatus
{
    /// <summary>
    /// Step completed successfully, no compensation needed.
    /// </summary>
    NotRequired,

    /// <summary>
    /// Compensation is pending.
    /// </summary>
    Pending,

    /// <summary>
    /// Compensation is currently executing.
    /// </summary>
    Running,

    /// <summary>
    /// Compensation completed successfully.
    /// </summary>
    Succeeded,

    /// <summary>
    /// Compensation failed.
    /// </summary>
    Failed,

    /// <summary>
    /// Step cannot be compensated.
    /// </summary>
    NotCompensable
}
```

## Configuration Options

### SagaOptions

```csharp
public class SagaOptions
{
    /// <summary>
    /// Maximum concurrent saga executions.
    /// Default: 10
    /// </summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>
    /// Default timeout for saga steps.
    /// Default: 30 minutes
    /// </summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Maximum retry attempts before dead letter.
    /// Default: 3
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between retry attempts.
    /// Default: 1 minute
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}
```

### Retries and timeouts

Retries are not a saga concept in this framework. A saga reacts to messages, so a failed step
arrives as a failure message and the state machine decides what to do with it -- the
`PaymentFailed` transition above is the whole mechanism. Delivery-level retry belongs to the
transport and the dispatch pipeline, configured there rather than per saga.

For a step that must not be waited on forever, declare a saga timeout
(`Excalibur.Saga.Abstractions.ISagaTimeout<TMessage>`) and handle the timeout message as a
transition like any other.

## Saga Patterns

### Orchestration Pattern

A central coordinator manages the saga workflow:

```
┌─────────────┐
│ Orchestrator│
└──────┬──────┘
       │
       ├──► Step 1: Create Order
       ├──► Step 2: Process Payment
       ├──► Step 3: Reserve Inventory
       └──► Step 4: Schedule Shipment
```

**Use when:**

- Complex workflows with conditional logic
- Need central visibility and monitoring
- Easier debugging requirements

### Choreography Pattern

Services react to events without central coordination:

```
OrderPlaced ──► PaymentProcessed ──► InventoryReserved ──► ShipmentScheduled
     │                │                      │
     ▼                ▼                      ▼
  Payment          Inventory              Shipping
  Service          Service                Service
```

**Use when:**

- Simple, linear workflows
- Loose coupling required
- High scalability needed

## Compensation

Compensation is expressed as a state, not as a step object. When a transition fails, move the saga
to a compensating state and let it handle the undo messages; `SagaState.PendingCompensations` and
`CompensationStarted` record progress so a restart resumes rather than repeats.

```csharp
During("Compensating", compensating => compensating
    .OnEnter(data => data.CompensationStarted = DateTimeOffset.UtcNow)
    .When<PaymentRefunded>(refunded => refunded
        .Then(ctx => ctx.Data.PaymentRefunded = true)
        .TransitionTo("ReleasingInventory")))
    ;

During("ReleasingInventory", releasing => releasing
    .When<InventoryReleased>(released => released
        .Then(ctx => ctx.Data.InventoryReleased = true)
        .Complete()));
```

## Timeouts

A saga that waits on an external system declares a timeout and handles the timeout message as an
ordinary transition. There is no retry object and no per-step policy: the state machine decides,
which keeps the decision visible next to the states it affects.

```csharp
During("AwaitingPayment", awaiting => awaiting
    .When<PaymentProcessed>(processed => processed
        .Then(ctx => ctx.Data.PaymentProcessed = true)
        .TransitionTo("ReservingInventory"))
    // The timeout arrives as a message, so the unhappy path is declared, not implicit.
    .When<PaymentTimedOut>(timedOut => timedOut
        .Then(ctx => ctx.Data.FailureReason = "payment timed out")
        .TransitionTo("Compensating")));
```

Timeout scheduling and recovery are provided by `ISagaTimeoutStore` and its claim-renewal and
failure-store companions; a store provider wires them, and `SagaState` carries the
`PendingTimerRecovery` bookkeeping the recovery pass reads.

## Integration with Event Sourcing

Sagas work seamlessly with event-sourced aggregates:

```csharp
public sealed class OrderSagaEventHandler : IEventHandler<OrderPlaced>
{
    private readonly ISagaCoordinator _coordinator;

    public async ValueTask HandleAsync(
        OrderPlaced @event,
        IMessageContext context,
        CancellationToken cancellationToken)
    {
        // Start saga when order is placed
        await _coordinator.StartAsync(new StartOrderFulfillment
        {
            SagaId = Guid.NewGuid().ToString(),
            OrderId = @event.OrderId,
            CustomerId = @event.CustomerId,
            TotalAmount = @event.TotalAmount
        }, cancellationToken);
    }
}
```

## SQL Server Implementation

For production use, add SQL Server persistence:

```csharp
services.AddExcalibur(excalibur => excalibur.AddSagas(saga =>
    saga.UseSqlServer(sql => sql.ConnectionString(connectionString))));

// Optional. These are the defaults, and they must match the table you provisioned:
//   sql.SchemaName("dispatch")
//   sql.TableName("sagas")
```

### Provisioning the schema

The store does **not** create its table at runtime. Provision it before the first saga is
started, by running the script shipped inside the `Excalibur.Saga.SqlServer` package:

```text
scripts/01-SagaSchema.sql
```

That script creates `dispatch.sagas` and its indexes, and it is the authoritative definition
of the table's shape. It is safe to re-run: each statement is guarded, and it also upgrades a
table created by an earlier version.

The DDL is deliberately not reproduced here. A copy in a README drifts out of step with the
script the moment a column is added, and a consumer who follows the drifted copy gets a table
the store cannot read.

Two properties of that schema are worth knowing before you provision it, because they affect
how you operate the table:

- **The tenant discriminator is part of the primary key**, which is `(TenantId, SagaId)`. Sagas
  are correlated by a business key such as an order id, so two tenants can legitimately hold
  the same `SagaId`; keyed on `SagaId` alone, one tenant's saga would overwrite the other's. A
  row that is genuinely not tenant-scoped stores a reserved sentinel rather than `NULL`.
- **`CompletedAt` drives retention.** The purge deletes on that column, so it is indexed, and
  it is stored with its UTC offset.

## Monitoring

`HandleAsync` returns a `SagaEventOutcome` -- `Handled` or `Declined` -- so an override can observe
routing as well as failure. `SagaMetrics` already records completion, compensation and handler
duration; add tracing around the base call when you want per-event spans.

```csharp
using System.Diagnostics;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.StateMachine;
using Microsoft.Extensions.Logging;

public sealed class MonitoredSaga : ProcessManager<OrderFulfillmentState>
{
    private static readonly ActivitySource ActivitySource = new("Contoso.Orders.Saga");

    public MonitoredSaga(
        OrderFulfillmentState state,
        IDispatcher dispatcher,
        ILogger<MonitoredSaga> logger)
        : base(state, dispatcher, logger)
    {
    }

    public override async Task<SagaEventOutcome> HandleAsync(
        object eventMessage,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Saga.HandleEvent");
        activity?.SetTag("event.type", eventMessage.GetType().Name);

        try
        {
            var outcome = await base.HandleAsync(eventMessage, cancellationToken);

            // Declined is not a failure: it means no state accepts this message right now.
            activity?.SetTag("saga.outcome", outcome.ToString());
            return outcome;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }
}
```

## Best Practices

### DO

- **Persist state before external calls** - Recover from crashes
- **Make steps idempotent** - Handle duplicate deliveries
- **Design compensations carefully** - Not all actions can be undone
- **Use correlation IDs** - Track the entire distributed transaction
- **Set appropriate timeouts** - Prevent indefinite hanging
- **Monitor saga health** - Alert on stuck or failed sagas

### DON'T

- **Don't mix orchestration and choreography** - Choose one per saga
- **Don't store transient data in saga state** - Only track step completion
- **Don't make orchestrators do business logic** - Delegate to services
- **Don't forget compensation** - Always plan for failure scenarios
- **Don't use sagas for simple operations** - Adds unnecessary complexity

## Related Packages

| Package                    | Purpose                                  |
| -------------------------- | ---------------------------------------- |
| `Excalibur.Saga.SqlServer` | SQL Server saga store implementation     |
| `Excalibur.Dispatch.Patterns`        | Saga step abstractions and orchestration |
| `Excalibur.Dispatch.Abstractions`    | Core saga interfaces                     |
| `Dispatch`                 | Message dispatching for saga events      |

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
