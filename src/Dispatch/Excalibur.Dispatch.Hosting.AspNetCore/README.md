# Excalibur.Dispatch.Hosting.AspNetCore

ASP.NET Core hosting integration for the Excalibur framework.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Hosting.AspNetCore
```

## Configuration

```csharp
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDispatch(options =>
{
    options.AddHandlersFromAssembly(typeof(Program).Assembly);
});

builder.Services.AddDispatchExceptionHandler();

var app = builder.Build();
app.UseExceptionHandler();

// Map one endpoint per action. The request is bound, dispatched, and its result returned.
app.DispatchPostAction<GreetRequest, GreetAction, string>("/greet");
app.Run();
```

## Native AOT and trimming

Two families of endpoint helpers carry no trimming or AOT requirement and are verified by a Native AOT
publish and run:

- `DispatchPostBodyAction` reads a JSON body through the metadata registered with `ConfigureHttpJsonOptions`.
- Every overload that takes an `actionBinder` or `eventBinder` lets you build the message from the
  `HttpContext`, so nothing is bound by reflection.

```csharp
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

app.DispatchPostBodyAction<CreateOrderRequest, CreateOrder, OrderCreated>(
    "/orders", (request, _) => new CreateOrder(request.Sku, request.Quantity));
app.DispatchGetAction<GetOrder, OrderView>(
    "/orders/{id}", (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
```

A request or response type with no JSON metadata stops the application while endpoints are mapped, naming
the type and the route. The overloads that bind a request type with `[AsParameters]` use reflection, declare
it with `[RequiresDynamicCode]` and `[RequiresUnreferencedCode]`, and are for hosts that run with the
just-in-time compiler.

## Features

- Automatic handler registration
- Health check endpoints
- OpenAPI/Swagger integration
- Request/response middleware
- Dependency injection integration
- Framework exception status mapping and problem details with production-safe responses

`AddDispatchExceptionHandler` uses the existing Dispatch ASP.NET Core integration package. Production
responses retain the mapped HTTP status and public per-property validation errors, while internal
messages and stack traces remain in server logs. Development responses include diagnostic details.
Customize status reference URLs through its optional configuration callback. Call `UseExceptionHandler`
to activate the registered handler; multiple handler types run in registration order.

Existing `Excalibur.Hosting.Web.AddGlobalExceptionHandler` consumers retain their original entry point,
options type and logger category, including demystified development stack traces. The lean Dispatch
handler uses the exception's standard `ToString()` diagnostic text and does not add a Demystifier
dependency. Both handlers omit stack traces and error codes outside Development.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
