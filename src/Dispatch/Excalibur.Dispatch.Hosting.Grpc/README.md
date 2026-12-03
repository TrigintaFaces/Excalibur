# Excalibur.Dispatch.Hosting.Grpc

Expose Dispatch handlers as gRPC methods on ASP.NET Core, with no reflection, so the service
publishes trimmed and as Native AOT.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Hosting.Grpc
```

## Usage

```csharp
using Excalibur.Dispatch.Hosting.Grpc;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
builder.Services.AddDispatchGrpc();

var app = builder.Build();
app.MapDispatchGrpcService("orders.v1.Orders", orders => orders
    .MapUnary<PlaceOrder, OrderPlaced>("Place",
        DispatchGrpcMarshallers.Json(AppJson.Default.PlaceOrder),
        DispatchGrpcMarshallers.Json(AppJson.Default.OrderPlaced))
    .MapServerStreaming<ExportOrders, OrderLine>("Export",
        DispatchGrpcMarshallers.Json(AppJson.Default.ExportOrders),
        DispatchGrpcMarshallers.Json(AppJson.Default.OrderLine)));
app.Run();
```

| method | handler | gRPC method type |
|---|---|---|
| `MapUnary<TMessage>` | `IActionHandler<T>` / `IEventHandler<T>` | unary, returns `google.protobuf.Empty` |
| `MapUnary<TAction, TResponse>` | `IActionHandler<TAction, TResponse>` | unary |
| `MapServerStreaming<TDocument, TOutput>` | `IStreamingDocumentHandler<TDocument, TOutput>` | server streaming |
| `MapClientStreaming<TDocument>` | `IStreamConsumerHandler<TDocument>` | client streaming, returns `google.protobuf.Empty` |
| `MapDuplexStreaming<TInput, TOutput>` | `IStreamTransformHandler<TInput, TOutput>` | bidirectional streaming |

Any `Grpc.Core.Marshaller<T>` works: `DispatchGrpcMarshallers.Json` uses source-generated
`System.Text.Json` metadata, and a protobuf-generated message can be used with its own parser.

A failed dispatch ends the call with a gRPC status: authorization failure `PermissionDenied`,
validation failure `InvalidArgument`, problem details mapped from their HTTP status, anything else
`Internal`. The full table is in `ARCHITECTURE.md`.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
