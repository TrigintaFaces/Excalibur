---
sidebar_position: 3
title: Minimal API Hosting Bridge
description: Map HTTP endpoints directly to Dispatch messages with zero boilerplate
---

# Minimal API Hosting Bridge

The `Excalibur.Dispatch.Hosting.AspNetCore` package bridges ASP.NET Core Minimal APIs to the Dispatch pipeline. Instead of writing manual endpoint handlers that resolve `IDispatcher` and convert results, you declare a mapping from HTTP to message and the bridge handles the rest.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Hosting.AspNetCore
```

## Setup

Register Dispatch on `WebApplicationBuilder`:

```csharp
using Excalibur.Dispatch.Hosting.AspNetCore;
using Excalibur.Dispatch.Configuration;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

builder.AddDispatch(dispatch =>
{
    dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);
});
```

`builder.AddDispatch()` delegates to `services.AddDispatch()` and returns the builder for chaining.

## Endpoint Routing Extensions

All methods extend `IEndpointRouteBuilder` and return `RouteHandlerBuilder` for chaining (`.WithTags()`, `.RequireAuthorization()`, `.Produces<T>()`, etc.).

### POST Endpoints

```csharp
// With request DTO → message factory (no response body → 202 Accepted)
endpoints.DispatchPostAction<TRequest, TAction>(
    "/route",
    (request, httpContext) => new MyCommand(request.Name));

// With request DTO → message factory + typed response (200 OK with body)
endpoints.DispatchPostAction<TRequest, TAction, TResponse>(
    "/route",
    (request, httpContext) => new MyCommand(request.Name));

// Direct message (request IS the message, bound via [AsParameters])
endpoints.DispatchPostAction<TAction>("/route");

// Direct message with typed response
endpoints.DispatchPostAction<TAction, TResponse>("/route");
```

#### Binding a JSON request body

Every helper above binds with `[AsParameters]`, which composes the request from route values, query
string and headers — **not** from the body. When the request arrives as a JSON document, use the
`DispatchPostBodyAction` family instead; it is the only one that binds with `[FromBody]`.

```csharp
// JSON body → message factory + typed response
endpoints.DispatchPostBodyAction<TRequest, TAction, TResponse>(
    "/route",
    (request, httpContext) => new MyCommand(request.Name));

// The action itself IS the JSON contract — no factory needed
endpoints.DispatchPostBodyAction<TAction, TResponse>("/route");
```

Choose between them by whether the wire contract and the action should stay separate types. The factory
overload keeps them apart, so the shape you accept over HTTP can evolve independently of the action your
handlers receive. The two-parameter overload deserializes the body straight into `TAction`, which is
shorter but makes your action type part of your public API shape.

The body is **required**. It is bound before dispatch, so a request with a missing or unparseable body is
rejected by model binding and the action never runs — the pipeline is never entered and no handler
observes the request. This family has no no-response variant — both overloads require a `TResponse`. For
fire-and-forget semantics use `DispatchPostAction<TRequest, TAction>`, which returns 202 Accepted, and
bind the payload from route, query or header values rather than the body.

Without a `responseHandler` the result is converted by `MessageResultExtensions.ToHttpResult()`, so the
status code comes from the dispatch result rather than from the registration — see
[HTTP Response Mapping](#http-response-mapping) for the mapping and
[Custom Response Handler](#custom-response-handler) for overriding it.

#### Native AOT and trimming

Two families of helpers are safe in an application that publishes Native AOT or enables trimming, and
carry no `[RequiresDynamicCode]` or `[RequiresUnreferencedCode]`:

| Helper | How the request becomes a message |
|--------|-----------------------------------|
| `DispatchPostBodyAction<TRequest, TAction, TResponse>` and `DispatchPostBodyAction<TAction, TResponse>` | The JSON body is read through the metadata you registered with `ConfigureHttpJsonOptions` |
| Every overload that takes an `actionBinder` or `eventBinder` (`DispatchPostAction`, `DispatchGetAction`, `DispatchPutAction`, `DispatchDeleteAction`, `DispatchPostEvent`) | You build the message from the `HttpContext` |

```csharp
// Register JSON metadata for every type that crosses the wire.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

// JSON body, read through that metadata.
app.DispatchPostBodyAction<CreateOrderRequest, CreateOrder, OrderCreated>(
    "/orders", (request, httpContext) => new CreateOrder(request.Sku, request.Quantity));

// Route and query values: you read them, so nothing is bound by reflection.
app.DispatchGetAction<GetOrder, OrderView>(
    "/orders/{id}",
    (httpContext, cancellationToken) =>
        ValueTask.FromResult(new GetOrder((string)httpContext.Request.RouteValues["id"]!)));

// A binder can read a JSON body too, for the verbs that have no body helper.
app.DispatchPutAction<RenameOrder>("/orders/{id}", async (httpContext, cancellationToken) =>
{
    var body = await httpContext.Request.ReadFromJsonAsync(AppJsonContext.Default.RenameRequest, cancellationToken);
    return new RenameOrder((string)httpContext.Request.RouteValues["id"]!, body!.Name);
});

[JsonSerializable(typeof(CreateOrderRequest))]
[JsonSerializable(typeof(OrderCreated))]
[JsonSerializable(typeof(OrderView))]
[JsonSerializable(typeof(RenameRequest))]
internal partial class AppJsonContext : JsonSerializerContext;
```

What to expect from them:

- **A type with no JSON metadata stops the application at start-up.** The body helpers need metadata for
  the request type, and every helper that writes the response for you (no `responseHandler`) needs it
  for `TResponse`. If the application's JSON options do not describe one of them, mapping the endpoint
  throws `InvalidOperationException` naming the type and the route. On a host with reflection-based
  serialization the default resolver describes every type, so this only surfaces where it matters.
- **Binder overloads behave the same on every host.** An exception your binder throws propagates to your
  exception handling; nothing is validated or bound on your behalf.
- **`DispatchPostBodyAction` keeps ASP.NET Core's reflective binder where reflection is available**, so
  endpoint filters and OpenAPI metadata inferred from the handler signature are unchanged there. On a
  trimmed or Native AOT host the body is read directly: a request with no body, a malformed body or a JSON
  `null` is answered 400, a body with a non-JSON content type 415, and in each case nothing is dispatched.
  Metadata inferred from a handler signature is not produced on that host; add it explicitly with
  `.Accepts<T>()` and `.Produces<T>()` if you publish an OpenAPI document from it.

:::warning The remaining helpers bind by reflection
The overloads that take a request type and bind it with `[AsParameters]` — composing it from route, query
and header values — carry `[RequiresDynamicCode]` and `[RequiresUnreferencedCode]`. Calling one from a
project that publishes Native AOT or enables trimming produces a build warning at the call site. Use the
binder overload of the same name instead. Verify your own publish as well, since the serializer and
transport you configure have their own requirements.
:::

### GET Endpoints

```csharp
// With request DTO → query factory + typed response
endpoints.DispatchGetAction<TRequest, TAction, TResponse>(
    "/route/{id:guid}",
    (request, httpContext) => new GetItemQuery(request.Id));

// Direct message with typed response
endpoints.DispatchGetAction<TAction, TResponse>("/route");
```

### PUT Endpoints

Same 4 overloads as POST, using `DispatchPutAction`.

### DELETE Endpoints

Same 4 overloads as POST, using `DispatchDeleteAction`.

### Event Endpoints

```csharp
// POST with request DTO → event factory
endpoints.DispatchPostEvent<TRequest, TEvent>(
    "/route",
    (request, httpContext) => new OrderShipped(request.OrderId));
```

### Type Constraints

| Parameter | Constraint |
|-----------|-----------|
| `TRequest` | `class` |
| `TMessage` | `class, IDispatchAction` or `class, IDispatchAction<TResponse>` |
| `TResponse` | `class` (use wrapper classes for value types like `Guid`) |
| `TEvent` | `class, IDispatchEvent` |

:::tip TResponse Must Be a Class

The hosting bridge requires `TResponse : class`. If your handler returns a value type like `Guid`, wrap it in a result class:

```csharp
public sealed class CreatePatientResult
{
    public required Guid PatientId { get; init; }
}

public record CreatePatientCommand(string Name)
    : IDispatchAction<CreatePatientResult>;
```
:::

## Request DTO to Message Factory

The factory lambda `Func<TRequest, HttpContext, TAction>` receives the request DTO (bound by ASP.NET Core via `[AsParameters]`) and the `HttpContext`. Use it to map API concerns to domain messages:

```csharp
group.DispatchPutAction<UpdatePatientRequest, UpdatePatientCommand>(
    "/{id:guid}",
    (request, httpContext) => new UpdatePatientCommand(
        Guid.Parse(httpContext.GetRouteValue("id")!.ToString()!),
        request.Email));
```

For GET endpoints, annotate the request DTO with binding attributes:

```csharp
public sealed class GetPatientRequest
{
    [FromRoute(Name = "id")]
    public Guid Id { get; init; }
}
```

## HTTP Response Mapping

The bridge automatically converts `IMessageResult` to HTTP responses using ProblemDetails-aware failure mapping:

| Condition | Minimal API Result | Status Code |
|-----------|-------------------|-------------|
| Authorization failed | `Results.Forbid()` | 403 |
| Validation failed | `Results.BadRequest(validationResult)` | 400 |
| ProblemDetails with Status | `Results.Problem(...)` | ProblemDetails.Status |
| Other failure | `Results.Problem("Failed to process the request")` | 500 |
| Success (no return value) | `Results.Accepted()` | 202 |
| Success (with return value) | `Results.Ok(returnValue)` | 200 |

When a handler returns a failure with `IMessageProblemDetails.Status` set (e.g., via `MessageProblemDetails.NotFound(...)` which sets Status = 404), the bridge produces an RFC 7807 Problem response with that status code, title, detail, type, and instance. This enables handlers to communicate precise HTTP semantics without coupling to ASP.NET Core.

### Custom Response Handler

Override the default mapping with a custom response handler:

```csharp
endpoints.DispatchPostAction<CreateOrderRequest, CreateOrderCommand, OrderResult>(
    "/orders",
    (request, _) => new CreateOrderCommand(request.Items),
    responseHandler: (httpContext, result) =>
        result.Succeeded
            ? Results.Created($"/orders/{result.ReturnValue!.OrderId}", result.ReturnValue)
            : Results.Problem("Order creation failed"));
```

## Fluent ROP Terminal Operators

In addition to the endpoint routing extensions above, the package provides terminal operators for converting `IMessageResult` to `IResult` at the end of a [functional composition](../core-concepts/results-and-errors.md#functional-composition) chain. These are useful when writing manual Minimal API endpoints (not using the bridge) and want fluent ROP chaining:

```csharp
using Excalibur.Dispatch.Hosting.AspNetCore;

// Query — 200 OK with value (async, chains from the dispatcher's ValueTask<MessageResult<T>>)
app.MapGet("/orders/{id}", (Guid id, IDispatcher dispatcher, CancellationToken ct) =>
    dispatcher
        .DispatchAsync<GetOrderAction, Order>(new GetOrderAction(id), ct)
        .Map(order => new OrderResponse(order))
        .ToApiResult());

// Command — 201 Created with dynamic location
app.MapPost("/orders", (CreateOrderRequest request, IDispatcher dispatcher, CancellationToken ct) =>
    dispatcher
        .DispatchAsync<CreateOrderAction, Order>(
            new CreateOrderAction(request.CustomerId, request.Items), ct)
        .ToCreatedResult(order => $"/orders/{order.Id}"));

// Command — 204 No Content
app.MapDelete("/orders/{id}", (Guid id, IDispatcher dispatcher, CancellationToken ct) =>
    dispatcher
        .DispatchAsync(new DeleteOrderAction(id), ct)
        .ToNoContentResult());
```

### Available Terminal Operators

| Method | Input | HTTP Response |
|--------|-------|---------------|
| `ToApiResult()` | `ValueTask<IMessageResult>` or `Task<IMessageResult>` | 202 Accepted |
| `ToApiResult<T>()` | `ValueTask<MessageResult<T>>` or `Task<IMessageResult<T>>` | 200 OK with value |
| `ToNoContentResult()` | `IMessageResult`, `ValueTask<IMessageResult>` or `Task<IMessageResult>` | 204 No Content |
| `ToCreatedResult<T>(location)` | `IMessageResult<T>`, `ValueTask<MessageResult<T>>` or `Task<IMessageResult<T>>` | 201 Created |
| `ToCreatedResult<T>(factory)` | `ValueTask<MessageResult<T>>` or `Task<IMessageResult<T>>` | 201 Created (dynamic) |
| `ToHttpResult()` | `IMessageResult` or `IMessageResult<T>` | 202 or 200 (sync) |

All terminal operators use the same ProblemDetails-aware failure mapping described above.

### Custom Response Mapping with Match

When convention-based status codes aren't enough, use `.Match()` from the [ROP extensions](../core-concepts/results-and-errors.md#functional-composition) as a terminal operator instead. Since `Match<TIn, IResult>` returns `Task<IResult>`, Minimal APIs handle it natively:

```csharp
app.MapGet("/orders/{id}", (Guid id, IDispatcher dispatcher, ILogger<Program> logger, CancellationToken ct) =>
    dispatcher
        .DispatchAsync<GetOrderAction, Order>(new GetOrderAction(id), ct)
        .Map(order => new OrderDto(order))
        .Tap(dto => logger.LogInformation("Retrieved order {OrderId}", dto.Id))
        .Match(
            onSuccess: dto => Results.Ok(dto),
            onFailure: problem => problem?.Status switch
            {
                404 => Results.NotFound(),
                400 => Results.BadRequest(problem),
                409 => Results.Conflict(problem),
                _ => Results.Problem(detail: problem?.Detail)
            }));
```

Use `.ToApiResult()` for convention-based mapping, `.Match()` when you need per-status control.

## Route Groups

Compose endpoints into groups per feature:

```csharp
using Microsoft.AspNetCore.Http;

var api = app.MapGroup("/api");

// Each feature registers its own routes
api.MapGroup("/patients").WithTags("Patients")
    .DispatchPostAction<RegisterPatientRequest, RegisterPatientCommand, RegisterPatientResult>(
        "/", (req, _) => new RegisterPatientCommand(req.FirstName, req.LastName));

// Or use extension methods for cleaner composition
api.MapPatientsEndpoints();
api.MapAppointmentsEndpoints();
```

## HttpContext Extensions

The bridge extracts contextual data from `HttpContext` into the Dispatch `MessageContext`:

| Data | Source | Extraction |
|------|--------|------------|
| CorrelationId | `X-Correlation-Id` header, or new GUID | Always set |
| CausationId | `X-Causation-Id` header | Optional |
| TenantId | Header, route, query, claim, or subdomain | Multi-source resolution |
| UserId | `ClaimTypes.NameIdentifier` | From authenticated user |
| ETag | `If-Match` / `If-None-Match` headers | Optional |

No other request header is copied into `context.Items`. To make specific headers available to
middleware, name them:

```csharp
builder.Services.AddDispatchRequestHeaderCapture(options =>
{
    _ = options.AllowedHeaders.Add("X-Request-Id");
    _ = options.AllowedHeaders.Add("X-Client-Version");
});
```

Each captured header appears as `context.Items["header.X-Request-Id"]`, under its original name with a
`header.` prefix. With no configuration, nothing is captured.

A captured header is **request-local**: your handlers and middleware can read it, and it does not travel
with the message. To forward one, mark it — `context.SetPropagatedItem("x-request-id", value)` — which
keeps the decision at the point where you know the value is safe to send on.

:::warning Changed behaviour
Every request header used to be copied into `context.Items` under its raw name, and a context item used
to reach the far side on several paths — onto the wire with CloudEvents, into message metadata, and
persisted by the SQL Server outbox provider under the key unchanged. That behaviour forwarded the
caller's `Authorization` and `Cookie` to downstream systems and stored them.

Two changes close it, and the second is why this one is not merely narrowed. Capture is now opt-in by
name, and `Authorization`, `Cookie` and `Proxy-Authorization` are **refused at startup** if you name
them. And `context.Items` is now request-local everywhere: nothing in this framework serializes,
persists, transmits or emits it, so a header that does reach `Items` — by any route, including your own
code — no longer leaves the process unless you mark it.

If your handlers read a header out of `context.Items`, add that header to `AllowedHeaders` and change the
key to its `header.`-prefixed form.
:::

## Authorization Bridge

Bridge ASP.NET Core `[Authorize]` attributes into the Dispatch pipeline:

```csharp
builder.AddDispatch(dispatch =>
{
    dispatch.UseAspNetCoreAuthorization(options =>
    {
        options.RequireAuthenticatedUser = true;  // Reject unauthenticated
    });
});
```

Then use standard `[Authorize]` and `[AllowAnonymous]` on message or handler types:

```csharp
[Authorize(Roles = "Physician")]
public record CreatePrescriptionCommand(Guid PatientId, string Medication)
    : IDispatchAction<CreatePrescriptionResult>;

[AllowAnonymous]
public record GetPublicInfoQuery() : IDispatchAction<PublicInfoResult>;
```

The middleware reads `[Authorize]` from both message and handler types — resolving which handlers will run from the dispatch handler registry, so a requirement declared on a **handler** is enforced even when the message declares nothing — composes them with the host's `IAuthorizationPolicyProvider`, evaluates the result via `IAuthorizationService`, and returns 403 Forbidden on failure.

When it cannot determine which handlers will run, it declines rather than assuming none applies: an **action** whose handlers are unknown is refused with a log entry naming the message type, while an **event** with no registered subscriber proceeds, because no handler will run and there is nothing to enforce. Registering handlers through `AddDispatchHandlers()` makes them determinable.

### Options

| Property | Default | Description |
|----------|---------|-------------|
| `Enabled` | `true` | Enable/disable the middleware |
| `RequireAuthenticatedUser` | `true` | Reject unauthenticated requests |

A bare `[Authorize]` resolves the host's own `AuthorizationOptions.DefaultPolicy`, configured with `AddAuthorization`. This middleware has no default-policy setting of its own — the host's is the single place a default policy is configured.

## MVC Controller Support

The package also provides extensions for traditional MVC controllers:

```csharp
using Microsoft.AspNetCore.Mvc;

public class OrdersController : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(CreateOrderRequest request, CancellationToken ct)
    {
        return await this.DispatchMessageAsync<CreateOrderCommand, OrderResult>(
            () => new CreateOrderCommand(request.Items), ct);
    }
}
```

Result mapping for controllers: same status code logic, but returns `IActionResult` (`Forbid()`, `BadRequest()`, `Problem()`, `Accepted()`, `Ok()`).

## See Also

- [Vertical Slice Architecture](../architecture/vertical-slice-architecture.md) -- Organize features as slices
- [Healthcare API Sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/11-real-world/HealthcareApi) -- Full working example
- [ASP.NET Core Deployment](./aspnet-core.md) -- General hosting guide
- [Authorization Middleware](../middleware/authorization.md) -- Full authorization middleware docs

