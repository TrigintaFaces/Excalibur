# Excalibur.Dispatch.Hosting.Grpc — Architecture

This package exposes Dispatch handlers as gRPC methods on ASP.NET Core. It is a hosting bridge: it
owns how a gRPC call becomes a dispatch and how a dispatch result becomes a gRPC response or status.
It owns no delivery guarantee of its own; a call is dispatched once per gRPC request, with whatever
pipeline (validation, authorization, retry, outbox) the application configured.

## Guarantee

1. **One call, one dispatch.** Each unary call dispatches its request exactly once through
   `IDispatcher`; each streaming call makes exactly one `IStreamingDispatcher` call. Nothing here
   retries. A client retry is a second dispatch, so handlers reached through gRPC carry the same
   idempotency obligation as handlers reached through HTTP.
2. **Result mapping is total and ordered.** A failed `IMessageResult` always ends the call with a
   non-OK status, never with a default-valued response. The first matching rule wins:

   | dispatch result | gRPC status |
   |---|---|
   | `AuthorizationResult` with `IsAuthorized == false` | `PermissionDenied` |
   | `ValidationResult` with `IsValid == false` | `InvalidArgument` |
   | `ProblemDetails.Status` 400 / 401 / 403 / 404 | `InvalidArgument` / `Unauthenticated` / `PermissionDenied` / `NotFound` |
   | `ProblemDetails.Status` 409 / 412 / 429 / 499 | `Aborted` / `FailedPrecondition` / `ResourceExhausted` / `Cancelled` |
   | `ProblemDetails.Status` 501 / 503 / 504 | `Unimplemented` / `Unavailable` / `DeadlineExceeded` |
   | `ProblemDetails.Status` any other 5xx | `Internal` |
   | `ProblemDetails.Status` any other value | `Unknown` |
   | failed, none of the above | `Internal` |

   The order is the HTTP endpoints' order (`MessageResultExtensions.MapFailureToResult`), so one
   handler gives the same verdict over both. The status codes invert the gRPC-to-HTTP table used by
   gRPC JSON transcoding.
3. **A successful typed result with no value is a failure.** A handler that returns `null` for a
   method declared with a response ends the call with `Internal`; a gRPC response cannot be absent.
   A method declared without a response returns a zero-length payload, which is `google.protobuf.Empty`
   on the wire.
4. **An exception carrying a status is mapped; any other exception is not.** An exception for which
   `ExceptionExtensions.GetStatusCode` returns a status (a `DispatchException`, an `ApiException`, or a
   status in its data) ends the call with the gRPC code for that status, using the table above, and the
   message the HTTP endpoints give outside Development: "One or more validation errors occurred." for a
   `ValidationException`, "The request could not be completed." otherwise. The exception's own text is
   not sent. Any other exception propagates to ASP.NET Core gRPC, which ends the call with `Unknown`
   and, unless `EnableDetailedErrors` is set, no detail.
5. **No reflection.** Methods are bound through `IServiceMethodProvider<T>` with closed generic
   delegates and caller-supplied marshallers. The service type is registered in DI, so the gRPC
   activator resolves it instead of constructing it.

## How it is achieved

- Binding: `DispatchGrpcServiceBuilder.cs` (one `Map*` per gRPC method type), handed to gRPC by
  `DispatchGrpcMethodProvider.cs`. `DispatchGrpcMethodRegistry.cs` hands each service's methods out
  once and refuses a service name mapped twice, so mapping several services does not duplicate methods.
- Context: each call builds its `IMessageContext` with `HttpContextExtensions.CreateDispatchMessageContext`
  (the HTTP endpoints' builder) and sets the routing source to `GrpcRequest`.
- Mapping: `DispatchGrpcResultMapper.cs`.

## Evidence

`tests/unit/Excalibur.Dispatch.Hosting.Grpc.Tests` runs a real Kestrel host over HTTP/2 with a real
gRPC client:

- `DispatchGrpcEndpointsShould.RefuseAnInvalidRequestWithInvalidArgumentBeforeTheHandlerRuns` — the
  validation middleware's `ValidationException` becomes `InvalidArgument` (guarantee 4); safety (status
  and zero handler calls) and liveness (a valid request on the same method succeeds).
- `DispatchGrpcEndpointsShould.EndTheCallWithInternalWhenTheHandlerReturnsNoResponse` — guarantee 3.
- `DispatchGrpcEndpointsShould.ServeEveryMappedServiceAndOnlyTheirMethods` — no method leaks between services.
- `DispatchGrpcResultMapperShould` — every row of the table above, in order, and that a mapped
  exception's own message is not sent.

## Consumer obligations

- Handlers must be idempotent if clients retry, exactly as for HTTP.
- Supply a marshaller per message type. `DispatchGrpcMarshallers.Json` uses source-generated
  `System.Text.Json` metadata; a protobuf-generated type can be used through its own parser, and can
  implement `IDispatchAction` in a partial class.
- Response types are reference types; a handler returning a value type needs a wrapper message.

## Known gaps

- There is no `.proto` generation from Dispatch message types; a non-.NET client needs a contract
  written by hand that matches the chosen marshaller.
- Rich error details (`google.rpc.Status` with field violations) are not emitted; validation errors
  are reduced to the status message.
