---
sidebar_position: 8
title: "Tutorial: Secure Order System in 45 Minutes"
description: Extend the order system with CommandBase, grant-based authorization (A3), and audit logging using Excalibur's compliance infrastructure.
---

# Secure Order System in 45 Minutes

This tutorial extends the [Event-Sourced Order System](./event-sourcing-tutorial.md) with enterprise security: structured commands via `CommandBase`, grant-based authorization via Excalibur.A3, and compliance-grade audit logging.

:::tip Prerequisites

- Completed the [Event-Sourced Order System](./event-sourcing-tutorial.md) tutorial
- SQL Server available (LocalDB, Docker, or remote instance)
- Familiarity with authorization concepts (roles, permissions, grants)
:::

## What You'll Add

- **`CommandBase` / `QueryBase`** — structured commands with correlation IDs, tenant isolation, and transaction control
- **Grant-based authorization** — fine-grained permissions using Excalibur.A3 (`AddGrant`, `RevokeGrant`)
- **Audit logging** — compliance-grade event logging with chain integrity verification

## Step 1: Add Packages

```bash
cd OrderSystem
dotnet add package Excalibur.Application
dotnet add package Excalibur.A3
dotnet add package Excalibur.A3.Abstractions
dotnet add package Excalibur.A3.AspNetCore
dotnet add package Excalibur.AuditLogging
dotnet add package Excalibur.Compliance.Abstractions
dotnet add package Excalibur.Dispatch.Caching
```

Two of these are easy to miss, because `Excalibur.A3` does not depend on either and the calls they
supply are the ones A3 requires you to make yourself:

- **`Excalibur.A3.AspNetCore`** supplies `AddHttpGrantAuthorization()`, which bridges the
  authenticated request principal onto the `IAuthenticationToken` that grant authorization reads.
- **`Excalibur.Dispatch.Caching`** supplies `AddApplicationScopedDistributedCache()`, which
  partitions the authorization cache per application.

Without them the registrations in Step 6 do not compile.

## Step 2: Upgrade to Structured Commands

Replace the simple `IDispatchAction` records with `CommandBase` and `QueryBase`. These add correlation tracking, tenant isolation, and transaction configuration.

```csharp title="Messages/OrderCommands.cs"
using Excalibur.A3.Authorization;           // RequirePermissionAttribute
using Excalibur.A3.Authorization.Requests;  // AuthorizeCommandBase<T>
using Excalibur.Application.Requests;       // IAmAuditable
using OrderSystem.Domain;                   // OrderLineData (defined in event-sourcing tutorial Step 2)
using OrderSystem.Security;                 // OrderGrants (defined in Step 3 below)

namespace OrderSystem.Messages;

// Commands inherit from AuthorizeCommandBase for authorization support.
// [RequirePermission] ties the command to a grant type — the authorization
// middleware checks this BEFORE the handler runs.
// IAmAuditable tells the audit middleware to log execution automatically.

[RequirePermission(OrderGrants.CreateOrder)]
public sealed class CreateOrderCommand : AuthorizeCommandBase<Guid>, IAmAuditable
{
    public CreateOrderCommand(
        string customerId,
        List<OrderLineData> lines,
        Guid correlationId,
        string? tenantId = null) : base(correlationId, tenantId)
    {
        CustomerId = customerId;
        Lines = lines;
    }

    public string CustomerId { get; set; }
    public List<OrderLineData> Lines { get; set; }
}

[RequirePermission(OrderGrants.CancelOrder)]
public sealed class CancelOrderCommand : AuthorizeCommandBase<bool>, IAmAuditable, IAuthorizationResource
{
    public CancelOrderCommand(
        Guid orderId,
        string reason,
        Guid correlationId,
        string? tenantId = null) : base(correlationId, tenantId)
    {
        OrderId = orderId;
        Reason = reason;
    }

    public Guid OrderId { get; set; }
    public string Reason { get; set; }

    string? IAuthorizationResource.ResourceId => OrderId.ToString();
}
```

```csharp title="Messages/OrderQueries.cs"
using Excalibur.Application.Requests.Queries; // QueryBase<T>
using OrderSystem.ReadModels;                 // OrderSummary (defined in event-sourcing tutorial Step 4)

namespace OrderSystem.Messages;

// Queries inherit from QueryBase for correlation and tenant support
public sealed class GetOrderQuery : QueryBase<OrderSummary?>
{
    public GetOrderQuery(Guid orderId, Guid correlationId, string? tenantId = null)
        : base(correlationId, tenantId)
    {
        OrderId = orderId;
    }

    public Guid OrderId { get; set; }
}

public sealed class GetCustomerOrdersQuery : QueryBase<IReadOnlyList<OrderSummary>>
{
    public GetCustomerOrdersQuery(string customerId, Guid correlationId, string? tenantId = null)
        : base(correlationId, tenantId)
    {
        CustomerId = customerId;
    }

    public string CustomerId { get; set; }
}
```

### What `CommandBase` Gives You

| Feature | How It Works |
|---------|-------------|
| **Correlation ID** | Tracks a command across services via `CorrelationId` |
| **Tenant isolation** | `TenantId` scopes data access in multi-tenant systems |
| **Transaction control** | Declare `[Transaction(IsolationLevel = …, TimeoutSeconds = …, ScopeOption = …)]` on the command type |
| **Activity tracing** | Auto-generates `ActivityName`, `ActivityDisplayName` for OpenTelemetry |
| **Message identity** | Every command gets a unique `Id` (UUID) and typed `MessageType` |

### How Commands Connect to Grants

Two things work together:

1. **`[RequirePermission("Orders.Create")]`** — decorates the command class, declaring which grant type is required
2. **`AuthorizeCommandBase<TResponse>`** — extends `CommandBase<TResponse>` with an `IAccessToken` property carrying the caller's identity

The A3 authorization middleware reads the `[RequirePermission]` attribute, extracts the caller's identity from `IAccessToken`, and checks if a matching grant exists in the `IGrantStore`. If no grant matches, the command is rejected with a `ForbiddenException` — the handler never executes.

The command names the order it acts on by implementing `IAuthorizationResource`, so the grant is checked per order:

```csharp
// "Orders.Cancel" grant required, scoped to the specific OrderId
[RequirePermission(OrderGrants.CancelOrder)]
public sealed class CancelOrderCommand : AuthorizeCommandBase<bool>, IAmAuditable, IAuthorizationResource
{
    // ...
    string? IAuthorizationResource.ResourceId => OrderId.ToString();
}
```

Multiple `[RequirePermission]` attributes use AND logic — all must pass.

## Step 3: Define Grant Types

Grants are permission entries: "user X has permission Y in tenant Z". Define your application's grant types as constants.

```csharp title="Security/OrderGrants.cs"
namespace OrderSystem.Security;

public static class OrderGrants
{
    public const string CreateOrder = "Orders.Create";
    public const string CancelOrder = "Orders.Cancel";
    public const string ViewOrder = "Orders.View";
    public const string ViewAllOrders = "Orders.ViewAll";
}
```

## Step 4: Update Handlers

Handlers now receive structured commands. The authorization check happens in middleware *before* the handler — if the caller lacks the required grant, the handler never runs.

```csharp title="Handlers/CreateOrderHandler.cs"
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using OrderSystem.Domain;
using OrderSystem.Messages;

namespace OrderSystem.Handlers;

public sealed class CreateOrderHandler(
    IEventSourcedRepository<OrderAggregate, Guid> repository)
    : IActionHandler<CreateOrderCommand, Guid>
{
    public async ValueTask<Guid> HandleAsync(CreateOrderCommand command, IMessageContext context, CancellationToken ct)
    {
        var order = new OrderAggregate(Guid.NewGuid());
        order.Create(command.CustomerId, command.Lines);
        order.Confirm();

        await repository.SaveAsync(order, ct);

        return order.Id;
    }
}
```

```csharp title="Handlers/CancelOrderHandler.cs"
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using OrderSystem.Domain;
using OrderSystem.Messages;

namespace OrderSystem.Handlers;

public sealed class CancelOrderHandler(
    IEventSourcedRepository<OrderAggregate, Guid> repository)
    : IActionHandler<CancelOrderCommand, bool>
{
    public async ValueTask<bool> HandleAsync(CancelOrderCommand command, IMessageContext context, CancellationToken ct)
    {
        var order = await repository.GetByIdAsync(command.OrderId, ct)
            ?? throw new InvalidOperationException($"Order {command.OrderId} not found.");

        order.Cancel(command.Reason);
        await repository.SaveAsync(order, ct);

        return true;
    }
}
```

## Step 5: Add Audit Logging

Inject `IAuditLogger` to log security-sensitive operations explicitly. Commands marked with `IAmAuditable` are also logged automatically by the A3 audit middleware.

:::tip Skip this on first read

The grant management endpoints below are **admin-only plumbing**. If you just want to see the security flow end-to-end, skip ahead to [Step 6: Wire It Up](#step-6-wire-it-up) and come back here when you need to manage grants programmatically.
:::

```csharp title="Handlers/GrantManagementEndpoints.cs"
using Excalibur.A3.Authorization.Grants;  // AddGrantCommand, RevokeGrantCommand (from Excalibur.A3 package)
using Excalibur.Dispatch;    // IDispatcher
using Excalibur.Compliance;      // IAuditLogger, AuditEvent, AuditEventType, AuditOutcome

using Microsoft.AspNetCore.Builder;
namespace OrderSystem.Handlers;

public static class GrantManagementEndpoints
{
    public static void MapGrantEndpoints(this WebApplication app)
    {
        // Grant a permission to a user
        app.MapPost("/admin/grants", async (
            GrantRequest req,
            IDispatcher dispatcher,
            IAuditLogger auditLogger,
            CancellationToken ct) =>
        {
            var command = new AddGrantCommand(
                userId: req.UserId,
                fullName: req.FullName,
                grantType: req.GrantType,
                qualifier: req.Qualifier,
                expiresOn: req.ExpiresOn,
                correlationId: Guid.NewGuid(),
                tenantId: req.TenantId);

            var result = await dispatcher.DispatchAsync(command, ct);

            // Explicit audit log for grant operations
            await auditLogger.LogAsync(new AuditEvent
            {
                EventId = Guid.NewGuid().ToString(),
                EventType = AuditEventType.Authorization,
                Action = "GrantPermission",
                Outcome = result.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = "admin",
                ActorType = "User",
                ResourceId = req.UserId,
                ResourceType = "Grant",
                TenantId = req.TenantId,
                Metadata = new Dictionary<string, string>
                {
                    ["GrantType"] = req.GrantType,
                    ["Qualifier"] = req.Qualifier,
                },
            }, ct);

            return result.Succeeded
                ? Results.Created()
                : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
        });

        // Revoke a permission
        app.MapDelete("/admin/grants", async (
            RevokeRequest req,
            IDispatcher dispatcher,
            IAuditLogger auditLogger,
            CancellationToken ct) =>
        {
            var command = new RevokeGrantCommand(
                userId: req.UserId,
                grantType: req.GrantType,
                qualifier: req.Qualifier,
                correlationId: Guid.NewGuid(),
                tenantId: req.TenantId);

            var result = await dispatcher.DispatchAsync(command, ct);

            await auditLogger.LogAsync(new AuditEvent
            {
                EventId = Guid.NewGuid().ToString(),
                EventType = AuditEventType.Authorization,
                Action = "RevokePermission",
                Outcome = result.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                Timestamp = DateTimeOffset.UtcNow,
                ActorId = "admin",
                ActorType = "User",
                ResourceId = req.UserId,
                ResourceType = "Grant",
                TenantId = req.TenantId,
            }, ct);

            return result.Succeeded
                ? Results.NoContent()
                : Results.Problem(result.ErrorMessage, statusCode: result.ProblemDetails?.Status);
        });
    }
}

public record GrantRequest(
    string UserId, string FullName, string GrantType,
    string Qualifier, string? TenantId, DateTimeOffset? ExpiresOn);

public record RevokeRequest(
    string UserId, string GrantType, string Qualifier, string? TenantId);
```

:::caution Do not map a failed result to 400

A failed `IMessageResult` means your handler **ran** and reported a failure — not, by default, that
the caller sent a bad request. Hard-coding `Results.BadRequest(...)` reports a server-side fault to
the caller as their own mistake, so they retry a request that can never succeed, or abandon one that
would have.

`result.ProblemDetails.Status` carries the status the framework determined for that failure. With
the pipeline's exception mapping configured (`UseExceptionMapping()`), a validation failure arrives
as **400** and an authorization failure as **403**; a handler that threw with nothing mapping it
arrives as **500**. When no status was determined, `ProblemDetails` is `null` and `Results.Problem`
falls back to 500 — the safe direction, and never the caller's fault by accident.

The `Excalibur.Dispatch.Hosting.AspNetCore` package does the whole mapping in one call:
`return result.ToHttpResult();` — it honours an authorization failure (403) and a validation failure
(400) first, then `ProblemDetails.Status`, then falls back to 500. `ToNoContentResult()`,
`ToCreatedResult(location)` and the `Task`-chaining `ToApiResult()` cover the other success shapes.
:::

## Step 6: Wire It Up

<!-- ignore: historical or forward-looking API -- not part of the current shipped surface -->
```csharp title="Program.cs" ignore
using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AspNetCore;
using OrderSystem.Domain;
using OrderSystem.Handlers;
using OrderSystem.Messages;
using OrderSystem.ReadModels;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("OrderDb")
    ?? "Server=(localdb)\\MSSQLLocalDB;Database=OrderSystem;Trusted_Connection=true;";

// 1. Dispatch — name your handlers, then add the A3 authorization middleware.
//
// AddDispatch(Action) registers exactly what the block names and scans nothing on its own, so
// omitting the handler call here would start the app with nothing to handle your commands and
// every request in Step 7 would fail. AddDiscoveredHandlers() is source-generated at compile
// time — no reflection, and it keeps this composition publishable with trimming and Native AOT.
builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.AddExcaliburAuthorization();
});

// 2. Event Sourcing (aggregates + event store)
builder.Services.AddExcalibur(excalibur => excalibur.AddEventSourcing(es =>
{
    es.UseSqlServer(opts => opts.ConnectionString(connectionString));
    es.AddRepository<OrderAggregate, Guid>(id => new OrderAggregate(id));
}));
builder.Services.AddSqlServerProjectionStore<OrderSummary>(opts => opts.ConnectionString = connectionString);

// 3. A3 Grant-Based Authorization
//
// A3's authorization cache needs an application-scoped distributed cache, and that is TWO
// registrations, not one: the keyed wrapper wraps whichever unkeyed cache the container holds,
// so registering the wrapper alone leaves it nothing to wrap. Requires the
// Excalibur.Dispatch.Caching package.
//
// The Scope string is what stops two applications sharing a cache from reading each other's
// grants — give each application its own. A real host points the unkeyed registration at Redis
// or SQL Server; the in-memory one here is what makes this tutorial self-contained.
builder.Services.AddDistributedMemoryCache();
builder.Services.AddApplicationScopedDistributedCache(o => o.Scope = "secure-order-tutorial");

// A3 resolves the caller's identity through IAuthenticationToken. The HTTP bridge that supplies
// it ships in the Excalibur.A3.AspNetCore package; without it the container cannot construct
// A3's authorization services.
builder.Services.AddHttpGrantAuthorization();

builder.Services.AddExcaliburA3();

// 4. Audit Logging (in-memory for demo; use a persistent store in production)
builder.Services.AddAuditLogging();

var app = builder.Build();

// --- Order Endpoints ---

app.MapPost("/orders", (CreateOrderRequest req, IDispatcher dispatcher, CancellationToken ct) =>
{
    var command = new CreateOrderCommand(
        req.CustomerId, req.Lines, Guid.NewGuid(), req.TenantId);
    return dispatcher
        .DispatchAsync<CreateOrderCommand, Guid>(command, ct)
        .ToCreatedResult(id => $"/orders/{id}");
});

app.MapGet("/orders/{id:guid}", (Guid id, IDispatcher dispatcher, CancellationToken ct) =>
{
    var query = new GetOrderQuery(id, Guid.NewGuid());
    return dispatcher
        .DispatchAsync<GetOrderQuery, OrderSummary?>(query, ct)
        .Match(
            onSuccess: summary => summary is not null ? Results.Ok(summary) : Results.NotFound(),
            onFailure: problem => Results.Problem(detail: problem?.Detail));
});

app.MapGet("/orders/customer/{customerId}",
    (string customerId, IDispatcher dispatcher, CancellationToken ct) =>
    {
        var query = new GetCustomerOrdersQuery(customerId, Guid.NewGuid());
        return dispatcher
            .DispatchAsync<GetCustomerOrdersQuery, IReadOnlyList<OrderSummary>>(query, ct)
            .ToApiResult();
    });

app.MapPost("/orders/{id:guid}/cancel",
    (Guid id, CancelRequest req, IDispatcher dispatcher, CancellationToken ct) =>
    {
        var command = new CancelOrderCommand(id, req.Reason, Guid.NewGuid());
        return dispatcher
            .DispatchAsync<CancelOrderCommand, bool>(command, ct)
            .ToNoContentResult();
    });

// --- Grant Management Endpoints ---
app.MapGrantEndpoints();

app.Run();

record CreateOrderRequest(string CustomerId, List<OrderLineData> Lines, string? TenantId = null);
record CancelRequest(string Reason);
```

## Step 7: Run and Test

```bash
dotnet run
```

```bash
# 1. Grant "create order" permission to user alice
curl -X POST http://localhost:5000/admin/grants \
  -H "Content-Type: application/json" \
  -d '{
    "userId": "alice",
    "fullName": "Alice Smith",
    "grantType": "Orders.Create",
    "qualifier": "*",
    "tenantId": "tenant-1",
    "expiresOn": null
  }'

# 2. Create an order (now authorized)
curl -X POST http://localhost:5000/orders \
  -H "Content-Type: application/json" \
  -d '{
    "customerId": "cust-001",
    "lines": [
      { "productId": "prod-1", "productName": "Widget", "price": 29.99, "quantity": 2 }
    ],
    "tenantId": "tenant-1"
  }'

# 3. Revoke the permission
curl -X DELETE http://localhost:5000/admin/grants \
  -H "Content-Type: application/json" \
  -d '{
    "userId": "alice",
    "grantType": "Orders.Create",
    "qualifier": "*",
    "tenantId": "tenant-1"
  }'
```

## How the Security Layers Work Together

```
CreateOrderCommand (with IAccessToken)
    │
    ▼
AuthorizationMiddleware (from A3)
    │ checks: does caller have "Orders.Create" grant?
    │ NO  → ForbiddenException (403) — handler never runs
    │ YES ↓
    ▼
CreateOrderHandler
    │ executes business logic
    │ saves aggregate via IEventSourcedRepository
    ▼
AuditMiddleware (from A3)
    │ command implements IAmAuditable
    │ logs ActivityAudited event with outcome
    ▼
Response returned to caller
```

### Three Layers of Protection

| Layer | Package | What It Does |
|-------|---------|-------------|
| **Authorization** | `Excalibur.A3` | Checks grants before handler executes — unauthorized commands are rejected |
| **Audit logging** | `Excalibur.AuditLogging` | Records who did what, when, and whether it succeeded |
| **Structured commands** | `Excalibur.Application` | Correlation IDs, tenant isolation, and transaction control on every command |

## Key Concepts

### Grant Model

A grant is a permission record: "user X has permission Y in scope Z until time T".

```
Grant {
    UserId:    "alice"
    GrantType: "Orders.Create"     ← what permission
    Qualifier: "*"                 ← scope (wildcard = all)
    TenantId:  "tenant-1"         ← tenant boundary
    ExpiresOn: null                ← no expiration
    GrantedBy: "admin"
    GrantedOn: 2026-03-18T10:00Z
}
```

Grants are event-sourced aggregates themselves — every grant/revoke is a domain event in the A3 event store.

### Audit Event Structure

Every audit entry follows RFC 7807-aligned structured logging:

```csharp
new AuditEvent
{
    EventId = "...",                          // Unique ID
    EventType = AuditEventType.Authorization, // Category
    Action = "GrantPermission",               // What happened
    Outcome = AuditOutcome.Success,           // Result
    Timestamp = DateTimeOffset.UtcNow,        // When
    ActorId = "admin",                        // Who
    ResourceId = "alice",                     // On what
    ResourceType = "Grant",                   // What kind
    TenantId = "tenant-1",                    // Tenant scope
}
```

### Audit Chain Integrity

The audit store supports chain verification — each event's hash includes the previous event's hash, creating a tamper-evident chain. Verify with:

```csharp
var result = await auditLogger.VerifyIntegrityAsync(
    startDate: DateTimeOffset.UtcNow.AddDays(-7),
    endDate: DateTimeOffset.UtcNow,
    cancellationToken);

// result.Outcome is one of three values, not a pass/fail flag:
//   AuditIntegrityOutcome.Verified           - every event in the window was checked, chain unbroken
//   AuditIntegrityOutcome.ViolationsDetected - the chain is broken; see FirstViolationEventId
//   AuditIntegrityOutcome.NoEventsInScope    - the window held no events, so nothing was checked
//
// Treat NoEventsInScope as "no evidence", never as a pass.
```

## Production Checklist

Before going to production, swap out the demo defaults:

| Demo Default | Production Replacement |
|-------------|----------------------|
| `AddAuditLogging()` (in-memory) | `AddSqlServerAuditStore()` or a custom `IAuditStore` |
| No encryption | `UseAuditLogEncryption()` for PII fields |
| No retention | `AddAuditRetention(opts => opts.RetentionPeriod = TimeSpan.FromDays(365))` |
| No alerting | `AddAuditAlerting(opts => opts.EvaluationMode = EvaluationMode.RealTime)` |
| In-memory grant store | `UseGrantStore<SqlServerGrantStore>()` on the A3 builder |

## Next Steps

| Want to... | Add this |
|-----------|----------|
| Resource-level authorization | Use `ResourceCommandBase<TResourceType, TResponse>` for per-resource grants |
| RBAC on audit data itself | `AddRbacAuditStore()` to restrict who can read audit logs |
| Datadog audit export | `Excalibur.AuditLogging.Datadog` package |
| Time-expiring grants | Set `ExpiresOn` on grants — expired grants are automatically inactive |
| Custom grant stores | Implement `IGrantStore` and register via `UseGrantStore<T>()` |

## Tutorial Series

This is part 3 of the Excalibur tutorial series:

1. [Build an Order System in 15 Minutes](./order-system-tutorial.md) — Dispatch-only messaging
2. [Event-Sourced Order System in 30 Minutes](./event-sourcing-tutorial.md) — Aggregates, event store, projections
3. **Secure Order System in 45 Minutes** — Authorization, audit logging, structured commands *(you are here)*
