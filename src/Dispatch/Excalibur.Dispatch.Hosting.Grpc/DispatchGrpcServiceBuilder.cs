// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Extensions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Hosting.AspNetCore;
using Excalibur.Dispatch.Messaging;

using Grpc.AspNetCore.Server.Model;
using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Declares the methods of one gRPC service, each of which dispatches its request to a Dispatch handler.
/// </summary>
/// <remarks>
/// <para>
/// Every method is bound through generic, closed types and a marshaller the caller supplies, so nothing
/// here inspects a type at run time: the service publishes trimmed and as Native AOT. The handler is
/// found by the dispatcher exactly as it is for any other dispatch, including the source-generated
/// handler registrations.
/// </para>
/// <para>
/// The <see cref="IMessageContext"/> each call dispatches with is built from the call's
/// <c>HttpContext</c> as the HTTP endpoints build it (correlation, causation, user, tenant and the
/// allowed request headers), with the routing source set to <c>GrpcRequest</c>.
/// </para>
/// </remarks>
public sealed class DispatchGrpcServiceBuilder
{
	private const string RoutingSource = "GrpcRequest";

	internal DispatchGrpcServiceBuilder(string serviceName) => ServiceName = serviceName;

	/// <summary>Gets the fully-qualified gRPC service name, for example <c>orders.v1.Orders</c>.</summary>
	/// <value>The service name every method of this builder is mapped under.</value>
	public string ServiceName { get; }

	internal List<Action<ServiceMethodProviderContext<DispatchGrpcService>>> Bindings { get; } = [];

	/// <summary>
	/// Maps a unary method that dispatches a message whose handler returns no value.
	/// </summary>
	/// <typeparam name="TMessage">The action or event type the method receives.</typeparam>
	/// <param name="methodName">The gRPC method name.</param>
	/// <param name="requestMarshaller">The marshaller for <typeparamref name="TMessage"/>.</param>
	/// <returns>This builder.</returns>
	/// <remarks>
	/// A successful dispatch returns a zero-length payload, which is <c>google.protobuf.Empty</c> on the wire.
	/// A failed one ends the call with the status the failure maps to.
	/// </remarks>
	public DispatchGrpcServiceBuilder MapUnary<TMessage>(string methodName, Marshaller<TMessage> requestMarshaller)
		where TMessage : class, IDispatchMessage
	{
		var method = CreateMethod(MethodType.Unary, methodName, requestMarshaller, DispatchGrpcEmpty.Marshaller);
		Bindings.Add(context => context.AddUnaryMethod(method, [], static async (_, request, call) =>
		{
			try
			{
				var result = await Dispatcher(call)
					.DispatchAsync(request, CreateContext(call), call.CancellationToken)
					.ConfigureAwait(false);

				return result.Succeeded ? DispatchGrpcEmpty.Instance : throw DispatchGrpcResultMapper.ToRpcException(result);
			}
			catch (Exception exception) when (exception.GetStatusCode() is int status)
			{
				throw DispatchGrpcResultMapper.ToRpcException(exception, status);
			}
		}));
		return this;
	}

	/// <summary>
	/// Maps a unary method that dispatches an action and returns its handler's response.
	/// </summary>
	/// <typeparam name="TAction">The action type the method receives.</typeparam>
	/// <typeparam name="TResponse">The response type the handler returns.</typeparam>
	/// <param name="methodName">The gRPC method name.</param>
	/// <param name="requestMarshaller">The marshaller for <typeparamref name="TAction"/>.</param>
	/// <param name="responseMarshaller">The marshaller for <typeparamref name="TResponse"/>.</param>
	/// <returns>This builder.</returns>
	/// <remarks>
	/// A failed dispatch ends the call with the status the failure maps to. A successful dispatch whose
	/// handler returned <see langword="null"/> ends it with <see cref="StatusCode.Internal"/>, because a
	/// gRPC response cannot be absent.
	/// </remarks>
	public DispatchGrpcServiceBuilder MapUnary<TAction, TResponse>(
		string methodName,
		Marshaller<TAction> requestMarshaller,
		Marshaller<TResponse> responseMarshaller)
		where TAction : class, IDispatchAction<TResponse>
		where TResponse : class
	{
		var method = CreateMethod(MethodType.Unary, methodName, requestMarshaller, responseMarshaller);
		Bindings.Add(context => context.AddUnaryMethod(method, [], static async (_, request, call) =>
		{
			try
			{
				var result = await Dispatcher(call)
					.DispatchAsync<TAction, TResponse>(request, CreateContext(call), call.CancellationToken)
					.ConfigureAwait(false);

				if (!result.Succeeded)
				{
					throw DispatchGrpcResultMapper.ToRpcException(result);
				}

				return result.ReturnValue
					?? throw new RpcException(new Status(StatusCode.Internal, "The handler returned no response."));
			}
			catch (Exception exception) when (exception.GetStatusCode() is int status)
			{
				throw DispatchGrpcResultMapper.ToRpcException(exception, status);
			}
		}));
		return this;
	}

	/// <summary>
	/// Maps a server-streaming method to an <see cref="IStreamingDocumentHandler{TDocument, TOutput}"/>:
	/// each item the handler yields is written to the response stream as it is produced.
	/// </summary>
	/// <typeparam name="TDocument">The document type the method receives.</typeparam>
	/// <typeparam name="TOutput">The item type the handler streams.</typeparam>
	/// <param name="methodName">The gRPC method name.</param>
	/// <param name="requestMarshaller">The marshaller for <typeparamref name="TDocument"/>.</param>
	/// <param name="responseMarshaller">The marshaller for <typeparamref name="TOutput"/>.</param>
	/// <returns>This builder.</returns>
	public DispatchGrpcServiceBuilder MapServerStreaming<TDocument, TOutput>(
		string methodName,
		Marshaller<TDocument> requestMarshaller,
		Marshaller<TOutput> responseMarshaller)
		where TDocument : class, IDispatchDocument
		where TOutput : class
	{
		var method = CreateMethod(MethodType.ServerStreaming, methodName, requestMarshaller, responseMarshaller);
		Bindings.Add(context => context.AddServerStreamingMethod(method, [], static async (_, request, writer, call) =>
		{
			try
			{
				var items = StreamingDispatcher(call)
					.DispatchStreamingAsync<TDocument, TOutput>(request, CreateContext(call), call.CancellationToken);

				await foreach (var item in items.WithCancellation(call.CancellationToken).ConfigureAwait(false))
				{
					await writer.WriteAsync(item, call.CancellationToken).ConfigureAwait(false);
				}
			}
			catch (Exception exception) when (exception.GetStatusCode() is int status)
			{
				throw DispatchGrpcResultMapper.ToRpcException(exception, status);
			}
		}));
		return this;
	}

	/// <summary>
	/// Maps a client-streaming method to an <see cref="IStreamConsumerHandler{TDocument}"/>:
	/// the handler consumes the request stream as the client writes it, and the call completes with an
	/// empty response when the handler returns.
	/// </summary>
	/// <typeparam name="TDocument">The document type the client streams.</typeparam>
	/// <param name="methodName">The gRPC method name.</param>
	/// <param name="requestMarshaller">The marshaller for <typeparamref name="TDocument"/>.</param>
	/// <returns>This builder.</returns>
	public DispatchGrpcServiceBuilder MapClientStreaming<TDocument>(string methodName, Marshaller<TDocument> requestMarshaller)
		where TDocument : class, IDispatchDocument
	{
		var method = CreateMethod(MethodType.ClientStreaming, methodName, requestMarshaller, DispatchGrpcEmpty.Marshaller);
		Bindings.Add(context => context.AddClientStreamingMethod(method, [], static async (_, reader, call) =>
		{
			try
			{
				await StreamingDispatcher(call)
					.DispatchStreamAsync(reader.ReadAllAsync(call.CancellationToken), CreateContext(call), call.CancellationToken)
					.ConfigureAwait(false);

				return DispatchGrpcEmpty.Instance;
			}
			catch (Exception exception) when (exception.GetStatusCode() is int status)
			{
				throw DispatchGrpcResultMapper.ToRpcException(exception, status);
			}
		}));
		return this;
	}

	/// <summary>
	/// Maps a duplex-streaming method to an <see cref="IStreamTransformHandler{TInput, TOutput}"/>:
	/// the handler reads the request stream and each item it yields is written to the response stream.
	/// </summary>
	/// <typeparam name="TInput">The document type the client streams.</typeparam>
	/// <typeparam name="TOutput">The item type the handler streams back.</typeparam>
	/// <param name="methodName">The gRPC method name.</param>
	/// <param name="requestMarshaller">The marshaller for <typeparamref name="TInput"/>.</param>
	/// <param name="responseMarshaller">The marshaller for <typeparamref name="TOutput"/>.</param>
	/// <returns>This builder.</returns>
	public DispatchGrpcServiceBuilder MapDuplexStreaming<TInput, TOutput>(
		string methodName,
		Marshaller<TInput> requestMarshaller,
		Marshaller<TOutput> responseMarshaller)
		where TInput : class, IDispatchDocument
		where TOutput : class
	{
		var method = CreateMethod(MethodType.DuplexStreaming, methodName, requestMarshaller, responseMarshaller);
		Bindings.Add(context => context.AddDuplexStreamingMethod(method, [], static async (_, reader, writer, call) =>
		{
			try
			{
				var items = StreamingDispatcher(call).DispatchTransformStreamAsync<TInput, TOutput>(
					reader.ReadAllAsync(call.CancellationToken), CreateContext(call), call.CancellationToken);

				await foreach (var item in items.WithCancellation(call.CancellationToken).ConfigureAwait(false))
				{
					await writer.WriteAsync(item, call.CancellationToken).ConfigureAwait(false);
				}
			}
			catch (Exception exception) when (exception.GetStatusCode() is int status)
			{
				throw DispatchGrpcResultMapper.ToRpcException(exception, status);
			}
		}));
		return this;
	}

	private Method<TRequest, TResponse> CreateMethod<TRequest, TResponse>(
		MethodType type,
		string methodName,
		Marshaller<TRequest> requestMarshaller,
		Marshaller<TResponse> responseMarshaller)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
		ArgumentNullException.ThrowIfNull(requestMarshaller);
		ArgumentNullException.ThrowIfNull(responseMarshaller);

		return new Method<TRequest, TResponse>(type, ServiceName, methodName, requestMarshaller, responseMarshaller);
	}

	private static IDispatcher Dispatcher(ServerCallContext call) =>
		call.GetHttpContext().RequestServices.GetRequiredService<IDispatcher>();

	private static IStreamingDispatcher StreamingDispatcher(ServerCallContext call) =>
		call.GetHttpContext().RequestServices.GetRequiredService<IStreamingDispatcher>();

	private static MessageContext CreateContext(ServerCallContext call)
	{
		var context = call.GetHttpContext().CreateDispatchMessageContext();
		context.GetOrCreateRoutingFeature().Source = RoutingSource;
		return context;
	}
}
