---
sidebar_position: 4
title: gRPC Endpoints
description: Expose Dispatch handlers as gRPC methods, unary and streaming, with Native AOT support
---

# gRPC Endpoints

The `Excalibur.Dispatch.Hosting.Grpc` package maps gRPC methods to Dispatch handlers. A call's request
is dispatched to its handler and the result is turned into a gRPC response or status, the same way the
[Minimal API bridge](./minimal-api-bridge.md) does it for HTTP. Methods are bound with no reflection, so
the service publishes trimmed and as Native AOT.

This is different from `Excalibur.Dispatch.Transport.Grpc`, which moves messages between processes as a
transport. Use this package when clients call your handlers as a gRPC API.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Hosting.Grpc
```

## Setup

```csharp
using Excalibur.Dispatch.Hosting.Grpc;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
builder.Services.AddDispatchGrpc(); // ASP.NET Core gRPC plus the Dispatch method binder

var app = builder.Build();

app.MapDispatchGrpcService("orders.v1.Orders", orders => orders
    .MapUnary<PlaceOrder, OrderPlaced>("Place",
        DispatchGrpcMarshallers.Json(AppJson.Default.PlaceOrder),
        DispatchGrpcMarshallers.Json(AppJson.Default.OrderPlaced))
    .MapUnary<CancelOrder>("Cancel", DispatchGrpcMarshallers.Json(AppJson.Default.CancelOrder))
    .MapServerStreaming<ListLines, OrderLine>("Lines",
        DispatchGrpcMarshallers.Json(AppJson.Default.ListLines),
        DispatchGrpcMarshallers.Json(AppJson.Default.OrderLine)));

app.Run();

[JsonSerializable(typeof(PlaceOrder))]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(CancelOrder))]
[JsonSerializable(typeof(ListLines))]
[JsonSerializable(typeof(OrderLine))]
internal sealed partial class AppJson : JsonSerializerContext;
```

`AddDispatchGrpc()` returns the `IGrpcServerBuilder`, so gRPC options (message size limits,
interceptors, compression) are configured as usual. `MapDispatchGrpcService` returns a
`GrpcServiceEndpointConventionBuilder`, so `RequireAuthorization()` and other conventions apply to every
method of the service.

gRPC needs HTTP/2. Over plain HTTP, configure the endpoint for HTTP/2 only, because there is no TLS
negotiation to upgrade an HTTP/1.1 connection with.

## Method types

| method | handler | gRPC method type |
|---|---|---|
| `MapUnary<TMessage>` | `IActionHandler<T>` or `IEventHandler<T>` | unary, returns `google.protobuf.Empty` |
| `MapUnary<TAction, TResponse>` | `IActionHandler<TAction, TResponse>` | unary |
| `MapServerStreaming<TDocument, TOutput>` | `IStreamingDocumentHandler<TDocument, TOutput>` | server streaming |
| `MapClientStreaming<TDocument>` | `IStreamConsumerHandler<TDocument>` | client streaming, returns `google.protobuf.Empty` |
| `MapDuplexStreaming<TInput, TOutput>` | `IStreamTransformHandler<TInput, TOutput>` | bidirectional streaming |

Streaming methods write each item to the response stream as the handler yields it, and hand the request
stream to the handler as the client writes it.

## Marshallers

Each method takes a `Grpc.Core.Marshaller<T>` for its request and response, which decides the wire format:

- `DispatchGrpcMarshallers.Json(JsonTypeInfo<T>)` writes UTF-8 JSON through source-generated
  `System.Text.Json` metadata. It refuses a payload that deserializes to `null`.
- A protobuf-generated message keeps the protobuf wire format through its own parser, for example
  `Marshallers.Create(m => m.ToByteArray(), PlaceOrder.Parser.ParseFrom)`. Generated message classes are
  `partial`, so they can implement `IDispatchAction<TResponse>` directly.

Response types are reference types; a handler that returns a value type needs a wrapper message.

## Result mapping

A failed dispatch ends the call with a gRPC status. The first matching rule wins, in the same order the
HTTP endpoints use:

| dispatch result | gRPC status |
|---|---|
| authorization failed | `PermissionDenied` |
| validation failed | `InvalidArgument` |
| problem details with status 400 / 401 / 403 / 404 | `InvalidArgument` / `Unauthenticated` / `PermissionDenied` / `NotFound` |
| problem details with status 409 / 412 / 429 / 499 | `Aborted` / `FailedPrecondition` / `ResourceExhausted` / `Cancelled` |
| problem details with status 501 / 503 / 504 | `Unimplemented` / `Unavailable` / `DeadlineExceeded` |
| problem details with any other 5xx | `Internal` |
| problem details with any other status | `Unknown` |
| any other failure | `Internal` |

A successful dispatch whose handler returned `null` for a method declared with a response ends the call
with `Internal`, because a gRPC response cannot be absent. An exception that carries a status — a
`DispatchException` such as the `ValidationException` the validation middleware throws, or an
`ApiException` — ends the call with the code for that status from the table above, and the same message
the HTTP endpoints return outside Development; the exception's own text is not sent. Any other exception
is left to ASP.NET Core gRPC, which ends the call with `Unknown` and hides the exception unless
`EnableDetailedErrors` is on.

Each call dispatches once and nothing is retried here, so a client retry is a second dispatch: handlers
reached through gRPC need the same idempotency as handlers reached through HTTP.

## Message context

Each call dispatches with an `IMessageContext` built from the call's `HttpContext`, as the HTTP
endpoints build it: correlation and causation identifiers, the user, the tenant, and any request headers
you opted in with request header capture. The routing source is `GrpcRequest`.

## Native AOT

The [gRPC endpoints sample](https://github.com/TrigintaFaces/Excalibur/tree/main/samples/03-cloud-native/GrpcEndpoints)
publishes as Native AOT and, run with no argument, calls its own unary and streaming methods
through a real gRPC client:

```bash
dotnet publish samples/03-cloud-native/GrpcEndpoints -c Release -r win-x64
./GrpcEndpoints        # checks itself through a real gRPC client and exits 0; pass serve to keep running
```

## See also

- [Aspire integration](./aspire.md) — telemetry and health for the same service under an Aspire AppHost
- [Minimal API bridge](./minimal-api-bridge.md) — the HTTP equivalent
- [Native AOT](../advanced/aot-compatibility.md)
