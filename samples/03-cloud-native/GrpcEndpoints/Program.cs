// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Hosting.Grpc;

using Grpc.Core;
using Grpc.Net.Client;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

// With no argument the sample checks itself and exits; with "serve" it keeps running (the AppHost passes it).
var smoke = !(args.Length > 0 && args[0] == "serve");

var builder = WebApplication.CreateSlimBuilder(args);

// gRPC needs HTTP/2. Over plain HTTP that means HTTP/2 only (there is no TLS negotiation to upgrade with).
builder.WebHost.ConfigureKestrel(kestrel =>
{
	if (smoke)
	{
		kestrel.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
	}
	else
	{
		kestrel.ConfigureEndpointDefaults(listen => listen.Protocols = HttpProtocols.Http2);
	}
});

// Excalibur sources, meters and health checks. Under an Aspire AppHost the ServiceDefaults project adds
// the OTLP exporter the dashboard reads; this adds the Excalibur telemetry to it.
builder.AddDispatchServiceDefaults();

// The source generator emits AddDiscoveredHandlers() with every handler in this project, by name.
builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
builder.Services.AddDispatchGrpc();

var app = builder.Build();

app.MapDispatchGrpcService("orders.v1.Orders", orders => orders
	.MapUnary<PlaceOrder, OrderPlaced>("Place", Wire.PlaceOrder, Wire.OrderPlaced)
	.MapServerStreaming<ListLines, OrderLine>("Lines", Wire.ListLines, Wire.OrderLine));

if (!smoke)
{
	await app.RunAsync();
	return 0;
}

// Self-check: start on a free port, call both methods through a real gRPC client, and exit 0 only if both answered.
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
using var channel = GrpcChannel.ForAddress(address);
var invoker = channel.CreateCallInvoker();

var placed = await invoker.AsyncUnaryCall(
	new Method<PlaceOrder, OrderPlaced>(MethodType.Unary, "orders.v1.Orders", "Place", Wire.PlaceOrder, Wire.OrderPlaced),
	null, new CallOptions(), new PlaceOrder("widget", 2));

var lines = new List<string>();
using (var call = invoker.AsyncServerStreamingCall(
	new Method<ListLines, OrderLine>(MethodType.ServerStreaming, "orders.v1.Orders", "Lines", Wire.ListLines, Wire.OrderLine),
	null, new CallOptions(), new ListLines(placed.OrderId, 3)))
{
	await foreach (var line in call.ResponseStream.ReadAllAsync())
	{
		lines.Add(line.Sku);
	}
}

await app.StopAsync();
Console.WriteLine($"Placed {placed.OrderId}; streamed {lines.Count} lines: {string.Join(", ", lines)}");
return placed.OrderId == "widget-2" && lines.Count == 3 ? 0 : 1;

/// <summary>Places an order and returns its id.</summary>
public sealed record PlaceOrder(string Sku, int Quantity) : IDispatchAction<OrderPlaced>;

/// <summary>The reply to <see cref="PlaceOrder"/>.</summary>
public sealed record OrderPlaced(string OrderId);

/// <summary>Asks for an order's lines, which are streamed back.</summary>
public sealed record ListLines(string OrderId, int Count) : IDispatchDocument;

/// <summary>One streamed order line.</summary>
public sealed record OrderLine(string Sku);

/// <summary>Handles <see cref="PlaceOrder"/>.</summary>
public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder, OrderPlaced>
{
	public ValueTask<OrderPlaced> HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
		ValueTask.FromResult(new OrderPlaced($"{action.Sku}-{action.Quantity}"));
}

/// <summary>Streams the lines of an order as they are produced.</summary>
public sealed class ListLinesHandler : IStreamingDocumentHandler<ListLines, OrderLine>
{
	public async IAsyncEnumerable<OrderLine> HandleAsync(ListLines document, IMessageContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
	{
		for (var i = 0; i < document.Count; i++)
		{
			await Task.Yield();
			yield return new OrderLine($"{document.OrderId}/{i}");
		}
	}
}

/// <summary>The marshallers, built from source-generated JSON metadata so nothing reflects at run time.</summary>
internal static class Wire
{
	public static readonly Marshaller<PlaceOrder> PlaceOrder = DispatchGrpcMarshallers.Json(SampleJson.Default.PlaceOrder);
	public static readonly Marshaller<OrderPlaced> OrderPlaced = DispatchGrpcMarshallers.Json(SampleJson.Default.OrderPlaced);
	public static readonly Marshaller<ListLines> ListLines = DispatchGrpcMarshallers.Json(SampleJson.Default.ListLines);
	public static readonly Marshaller<OrderLine> OrderLine = DispatchGrpcMarshallers.Json(SampleJson.Default.OrderLine);
}

[JsonSerializable(typeof(PlaceOrder))]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(ListLines))]
[JsonSerializable(typeof(OrderLine))]
internal sealed partial class SampleJson : JsonSerializerContext;
