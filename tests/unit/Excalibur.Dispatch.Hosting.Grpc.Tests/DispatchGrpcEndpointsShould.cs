// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Grpc.Core;
using Grpc.Net.Client;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Hosting.Grpc.Tests;

/// <summary>
/// Drives each Dispatch-mapped gRPC method through a real Kestrel host over HTTP/2 and a real gRPC
/// client, so the binding, the marshallers, the dispatch and the status mapping are all on the path.
/// </summary>
// Category=Unit, deliberately, despite the real Kestrel host described above. The category selects a
// JOB, not a style: the unit shards run (Category=Unit|Category=DependencyInjection) and the
// integration legs run Category=Integration over the projects named in an integration solution filter.
// This project appears in no such filter, so while these facts were tagged Integration they were
// selected by NO job and had never executed -- 10 facts, green in 398ms. The host is loopback-only and
// needs no container, emulator, credential or network egress, so the unit path is the honest home for
// them. Retag this only together with adding the project to an integration filter, or it stops running.
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
[SuppressMessage("Design", "CA1034", Justification = "Message and handler types are discovered by Dispatch.")]
public sealed class DispatchGrpcEndpointsShould
{
	private const string Service = "orders.v1.Orders";

	private static readonly Marshaller<PlaceOrder> PlaceOrderMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.PlaceOrder);
	private static readonly Marshaller<OrderPlaced> OrderPlacedMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.OrderPlaced);
	private static readonly Marshaller<CancelOrder> CancelOrderMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.CancelOrder);
	private static readonly Marshaller<LookupOrder> LookupMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.LookupOrder);
	private static readonly Marshaller<OrderBatch> BatchMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.OrderBatch);
	private static readonly Marshaller<OrderLine> LineMarshaller = DispatchGrpcMarshallers.Json(GrpcTestJson.Default.OrderLine);
	private static readonly Marshaller<Empty> EmptyMarshaller = Marshallers.Create(static _ => [], static bytes => new Empty(bytes.Length));

	[Fact]
	public async Task ReturnTheHandlersResponseForAUnaryAction()
	{
		await using var host = await GrpcHost.StartAsync();

		var reply = await host.Invoker.AsyncUnaryCall(
			Method(MethodType.Unary, "Place", PlaceOrderMarshaller, OrderPlacedMarshaller), null, new CallOptions(),
			new PlaceOrder("widget", 3));

		reply.OrderId.ShouldBe("widget-3");
		host.Effects.Placed.ShouldBe(1);
		host.Effects.Source.ShouldBe("GrpcRequest");
	}

	[Fact]
	public async Task ReturnAnEmptyPayloadWhenTheHandlerReturnsNoValue()
	{
		await using var host = await GrpcHost.StartAsync();

		var reply = await host.Invoker.AsyncUnaryCall(
			Method(MethodType.Unary, "Cancel", CancelOrderMarshaller, EmptyMarshaller), null, new CallOptions(),
			new CancelOrder("o-1"));

		reply.Length.ShouldBe(0);
		host.Effects.Cancelled.ShouldBe(["o-1"]);
	}

	[Fact]
	public async Task RefuseAnInvalidRequestWithInvalidArgumentBeforeTheHandlerRuns()
	{
		await using var host = await GrpcHost.StartAsync();
		var method = Method(MethodType.Unary, "Place", PlaceOrderMarshaller, OrderPlacedMarshaller);

		var refused = await Should.ThrowAsync<RpcException>(async () =>
			await host.Invoker.AsyncUnaryCall(method, null, new CallOptions(), new PlaceOrder(string.Empty, 3)));

		refused.StatusCode.ShouldBe(StatusCode.InvalidArgument);
		host.Effects.Placed.ShouldBe(0);

		// Liveness: the same method still admits a valid request.
		(await host.Invoker.AsyncUnaryCall(method, null, new CallOptions(), new PlaceOrder("ok", 1))).OrderId.ShouldBe("ok-1");
		host.Effects.Placed.ShouldBe(1);
	}

	[Fact]
	public async Task EndTheCallWithInternalWhenTheHandlerReturnsNoResponse()
	{
		await using var host = await GrpcHost.StartAsync();

		var failed = await Should.ThrowAsync<RpcException>(async () =>
			await host.Invoker.AsyncUnaryCall(
				Method(MethodType.Unary, "Place", PlaceOrderMarshaller, OrderPlacedMarshaller), null, new CallOptions(),
				new PlaceOrder("none", 1)));

		failed.StatusCode.ShouldBe(StatusCode.Internal);
	}

	[Fact]
	public async Task StreamEachItemTheStreamingHandlerYields()
	{
		await using var host = await GrpcHost.StartAsync();

		using var call = host.Invoker.AsyncServerStreamingCall(
			Method(MethodType.ServerStreaming, "Lines", LookupMarshaller, LineMarshaller), null, new CallOptions(),
			new LookupOrder("o-7", 3));

		var lines = new List<OrderLine>();
		await foreach (var line in call.ResponseStream.ReadAllAsync())
		{
			lines.Add(line);
		}

		lines.Select(static l => l.Sku).ShouldBe(["o-7/0", "o-7/1", "o-7/2"]);
	}

	[Fact]
	public async Task HandTheClientStreamToTheConsumerHandler()
	{
		await using var host = await GrpcHost.StartAsync();

		using var call = host.Invoker.AsyncClientStreamingCall(
			Method(MethodType.ClientStreaming, "Import", BatchMarshaller, EmptyMarshaller), null, new CallOptions());
		foreach (var sku in new[] { "a", "b", "c" })
		{
			await call.RequestStream.WriteAsync(new OrderBatch(sku));
		}

		await call.RequestStream.CompleteAsync();
		(await call.ResponseAsync).Length.ShouldBe(0);

		host.Effects.Imported.ShouldBe(["a", "b", "c"]);
	}

	[Fact]
	public async Task TransformADuplexStreamThroughTheTransformHandler()
	{
		await using var host = await GrpcHost.StartAsync();

		using var call = host.Invoker.AsyncDuplexStreamingCall(
			Method(MethodType.DuplexStreaming, "Price", BatchMarshaller, LineMarshaller), null, new CallOptions());
		foreach (var sku in new[] { "x", "y" })
		{
			await call.RequestStream.WriteAsync(new OrderBatch(sku));
		}

		await call.RequestStream.CompleteAsync();

		var priced = new List<string>();
		await foreach (var line in call.ResponseStream.ReadAllAsync())
		{
			priced.Add(line.Sku);
		}

		priced.ShouldBe(["priced:x", "priced:y"]);
	}

	[Fact]
	public async Task ServeEveryMappedServiceAndOnlyTheirMethods()
	{
		await using var host = await GrpcHost.StartAsync();

		var second = await host.Invoker.AsyncUnaryCall(
			new Method<CancelOrder, Empty>(MethodType.Unary, "orders.v1.Admin", "Purge", CancelOrderMarshaller, EmptyMarshaller),
			null, new CallOptions(), new CancelOrder("o-9"));
		second.Length.ShouldBe(0);
		host.Effects.Cancelled.ShouldBe(["o-9"]);

		// A method declared on one service is not reachable under another service's name.
		var unknown = await Should.ThrowAsync<RpcException>(async () =>
			await host.Invoker.AsyncUnaryCall(
				new Method<CancelOrder, Empty>(MethodType.Unary, "orders.v1.Admin", "Cancel", CancelOrderMarshaller, EmptyMarshaller),
				null, new CallOptions(), new CancelOrder("o-10")));
		unknown.StatusCode.ShouldBe(StatusCode.Unimplemented);
		host.Effects.Cancelled.ShouldBe(["o-9"]);
	}

	[Fact]
	public void RefuseToMapWithoutTheRegistration()
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Services.AddDispatch();
		var app = builder.Build();

		var refused = Should.Throw<InvalidOperationException>(() =>
			app.MapDispatchGrpcService(Service, s => s.MapUnary<CancelOrder>("Cancel", CancelOrderMarshaller)));
		refused.Message.ShouldContain("AddDispatchGrpc");
	}

	[Fact]
	public void RefuseToMapTheSameServiceTwice()
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Services.AddDispatch();
		builder.Services.AddDispatchGrpc();
		var app = builder.Build();

		// Liveness: the first mapping is admitted.
		_ = app.MapDispatchGrpcService(Service, s => s.MapUnary<CancelOrder>("Cancel", CancelOrderMarshaller));

		Should.Throw<InvalidOperationException>(() =>
			app.MapDispatchGrpcService(Service, s => s.MapUnary<CancelOrder>("Other", CancelOrderMarshaller)))
			.Message.ShouldContain(Service);
	}

	private static Method<TRequest, TResponse> Method<TRequest, TResponse>(
		MethodType type, string name, Marshaller<TRequest> request, Marshaller<TResponse> response) =>
		new(type, Service, name, request, response);

	public sealed record Empty(int Length);

	public sealed record PlaceOrder([property: Required] string Sku, int Quantity) : IDispatchAction<OrderPlaced>;

	public sealed record OrderPlaced(string OrderId);

	public sealed record CancelOrder(string OrderId) : IDispatchAction;

	public sealed record LookupOrder(string OrderId, int Lines) : IDispatchDocument;

	public sealed record OrderBatch(string Sku) : IDispatchDocument;

	public sealed record OrderLine(string Sku);

	public sealed class Effects
	{
		private readonly Lock _gate = new();

		public int Placed { get; set; }

		public string? Source { get; set; }

		public List<string> Cancelled { get; } = [];

		public List<string> Imported { get; } = [];

		public void Add(List<string> list, string value)
		{
			lock (_gate)
			{
				list.Add(value);
			}
		}
	}

	public sealed class PlaceHandler(Effects effects) : IActionHandler<PlaceOrder, OrderPlaced>
	{
		public ValueTask<OrderPlaced> HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			effects.Placed++;
			effects.Source = context.GetRoutingFeature()?.Source;
			return ValueTask.FromResult(action.Sku == "none" ? null! : new OrderPlaced($"{action.Sku}-{action.Quantity}"));
		}
	}

	public sealed class CancelHandler(Effects effects) : IActionHandler<CancelOrder>
	{
		public ValueTask HandleAsync(CancelOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			effects.Add(effects.Cancelled, action.OrderId);
			return ValueTask.CompletedTask;
		}
	}

	public sealed class LinesHandler : IStreamingDocumentHandler<LookupOrder, OrderLine>
	{
		public async IAsyncEnumerable<OrderLine> HandleAsync(
			LookupOrder document, IMessageContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
		{
			for (var i = 0; i < document.Lines; i++)
			{
				await Task.Yield();
				yield return new OrderLine($"{document.OrderId}/{i}");
			}
		}
	}

	public sealed class ImportHandler(Effects effects) : IStreamConsumerHandler<OrderBatch>
	{
		public async Task HandleAsync(IAsyncEnumerable<OrderBatch> documents, IMessageContext context, CancellationToken cancellationToken)
		{
			await foreach (var batch in documents.WithCancellation(cancellationToken))
			{
				effects.Add(effects.Imported, batch.Sku);
			}
		}
	}

	public sealed class PriceHandler : IStreamTransformHandler<OrderBatch, OrderLine>
	{
		public async IAsyncEnumerable<OrderLine> HandleAsync(
			IAsyncEnumerable<OrderBatch> input, IMessageContext context, [EnumeratorCancellation] CancellationToken cancellationToken)
		{
			await foreach (var batch in input.WithCancellation(cancellationToken))
			{
				yield return new OrderLine($"priced:{batch.Sku}");
			}
		}
	}

	private sealed class GrpcHost : IAsyncDisposable
	{
		private readonly WebApplication _app;
		private readonly GrpcChannel _channel;

		private GrpcHost(WebApplication app, GrpcChannel channel)
		{
			_app = app;
			_channel = channel;
			Invoker = channel.CreateCallInvoker();
		}

		public CallInvoker Invoker { get; }

		public Effects Effects => _app.Services.GetRequiredService<Effects>();

		public static async Task<GrpcHost> StartAsync()
		{
			var builder = WebApplication.CreateSlimBuilder();
			builder.Logging.ClearProviders();
			builder.WebHost.ConfigureKestrel(static kestrel =>
				kestrel.Listen(System.Net.IPAddress.Loopback, 0, static listen => listen.Protocols = HttpProtocols.Http2));
			builder.Services.AddSingleton<Effects>();
			builder.Services.AddDispatch(static dispatch =>
			{
				dispatch.AddHandlersFromAssembly(typeof(DispatchGrpcEndpointsShould).Assembly);
				dispatch.UseValidation().WithDataAnnotationsValidation();
			});
			builder.Services.AddTransient<IStreamingDocumentHandler<LookupOrder, OrderLine>, LinesHandler>();
			builder.Services.AddTransient<IStreamConsumerHandler<OrderBatch>, ImportHandler>();
			builder.Services.AddTransient<IStreamTransformHandler<OrderBatch, OrderLine>, PriceHandler>();
			builder.Services.AddDispatchGrpc();

			var app = builder.Build();
			_ = app.MapDispatchGrpcService(Service, static orders => orders
				.MapUnary<PlaceOrder, OrderPlaced>("Place", PlaceOrderMarshaller, OrderPlacedMarshaller)
				.MapUnary<CancelOrder>("Cancel", CancelOrderMarshaller)
				.MapServerStreaming<LookupOrder, OrderLine>("Lines", LookupMarshaller, LineMarshaller)
				.MapClientStreaming<OrderBatch>("Import", BatchMarshaller)
				.MapDuplexStreaming<OrderBatch, OrderLine>("Price", BatchMarshaller, LineMarshaller));
			_ = app.MapDispatchGrpcService("orders.v1.Admin", static admin => admin
				.MapUnary<CancelOrder>("Purge", CancelOrderMarshaller));
			await app.StartAsync();

			var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
			return new GrpcHost(app, GrpcChannel.ForAddress(address));
		}

		public async ValueTask DisposeAsync()
		{
			_channel.Dispose();
			await _app.StopAsync();
			await _app.DisposeAsync();
		}
	}
}

[JsonSerializable(typeof(DispatchGrpcEndpointsShould.PlaceOrder))]
[JsonSerializable(typeof(DispatchGrpcEndpointsShould.OrderPlaced))]
[JsonSerializable(typeof(DispatchGrpcEndpointsShould.CancelOrder))]
[JsonSerializable(typeof(DispatchGrpcEndpointsShould.LookupOrder))]
[JsonSerializable(typeof(DispatchGrpcEndpointsShould.OrderBatch))]
[JsonSerializable(typeof(DispatchGrpcEndpointsShould.OrderLine))]
internal sealed partial class GrpcTestJson : JsonSerializerContext;
