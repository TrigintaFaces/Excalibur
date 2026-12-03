// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Excalibur.Dispatch.Hosting.AspNetCore;

/// <content>
/// Overloads in which the caller builds the message from the <see cref="HttpContext"/>. Nothing is bound by
/// reflection, so they are safe to call from a trimmed or Native AOT application and behave identically on
/// every host.
/// </content>
public static partial class EndpointRouteBuilderExtensions
{
	/// <summary>
	/// Registers a POST endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request.
	/// </summary>
	/// <remarks>
	/// Read route values, the query string and headers from the <see cref="HttpContext"/>; read a JSON body with
	/// <c>httpContext.Request.ReadFromJsonAsync(AppJsonContext.Default.MyRequest, cancellationToken)</c>. An
	/// exception thrown by the binder propagates to the application's exception handling. With no
	/// <paramref name="responseHandler"/> the result is converted by
	/// <see cref="MessageResultExtensions.ToHttpResult(Excalibur.Dispatch.IMessageResult)"/>.
	/// </remarks>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchPostAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Post, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a POST endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request and returns its typed response.
	/// </summary>
	/// <remarks>
	/// With no <paramref name="responseHandler"/> the response is written as JSON through the metadata registered
	/// with <c>ConfigureHttpJsonOptions</c>; a <typeparamref name="TResponse"/> with no metadata there stops the
	/// application while endpoints are mapped, naming the type and the route.
	/// </remarks>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	/// <exception cref="InvalidOperationException">
	/// No <paramref name="responseHandler"/> is supplied and the application's JSON options carry no metadata
	/// for <typeparamref name="TResponse"/>.
	/// </exception>
	public static RouteHandlerBuilder DispatchPostAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse> =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Post, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a POST endpoint that dispatches the event <paramref name="eventBinder"/> builds from the request.
	/// </summary>
	/// <typeparam name="TEvent">The type of the event to dispatch.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="eventBinder">Builds the event from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchPostEvent<TEvent>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TEvent>> eventBinder,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TEvent : class, IDispatchEvent =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Post, route, eventBinder, responseHandler);

	/// <summary>
	/// Registers a GET endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request and returns its typed response.
	/// </summary>
	/// <inheritdoc cref="DispatchPostAction{TAction, TResponse}(IEndpointRouteBuilder, string, Func{HttpContext, CancellationToken, ValueTask{TAction}}, Func{HttpContext, IMessageResult{TResponse}, IResult}?)" path="/remarks"/>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	/// <exception cref="InvalidOperationException">
	/// No <paramref name="responseHandler"/> is supplied and the application's JSON options carry no metadata
	/// for <typeparamref name="TResponse"/>.
	/// </exception>
	public static RouteHandlerBuilder DispatchGetAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse> =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Get, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a PUT endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request.
	/// </summary>
	/// <inheritdoc cref="DispatchPostAction{TAction}(IEndpointRouteBuilder, string, Func{HttpContext, CancellationToken, ValueTask{TAction}}, Func{HttpContext, IMessageResult, IResult}?)" path="/remarks"/>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchPutAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Put, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a PUT endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request and returns its typed response.
	/// </summary>
	/// <inheritdoc cref="DispatchPostAction{TAction, TResponse}(IEndpointRouteBuilder, string, Func{HttpContext, CancellationToken, ValueTask{TAction}}, Func{HttpContext, IMessageResult{TResponse}, IResult}?)" path="/remarks"/>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	/// <exception cref="InvalidOperationException">
	/// No <paramref name="responseHandler"/> is supplied and the application's JSON options carry no metadata
	/// for <typeparamref name="TResponse"/>.
	/// </exception>
	public static RouteHandlerBuilder DispatchPutAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse> =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Put, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a DELETE endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request.
	/// </summary>
	/// <inheritdoc cref="DispatchPostAction{TAction}(IEndpointRouteBuilder, string, Func{HttpContext, CancellationToken, ValueTask{TAction}}, Func{HttpContext, IMessageResult, IResult}?)" path="/remarks"/>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchDeleteAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Delete, route, actionBinder, responseHandler);

	/// <summary>
	/// Registers a DELETE endpoint that dispatches the action <paramref name="actionBinder"/> builds from the request and returns its typed response.
	/// </summary>
	/// <inheritdoc cref="DispatchPostAction{TAction, TResponse}(IEndpointRouteBuilder, string, Func{HttpContext, CancellationToken, ValueTask{TAction}}, Func{HttpContext, IMessageResult{TResponse}, IResult}?)" path="/remarks"/>
	/// <typeparam name="TAction">The type of the action to dispatch.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionBinder">Builds the action from the current request.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	/// <exception cref="InvalidOperationException">
	/// No <paramref name="responseHandler"/> is supplied and the application's JSON options carry no metadata
	/// for <typeparamref name="TResponse"/>.
	/// </exception>
	public static RouteHandlerBuilder DispatchDeleteAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> actionBinder,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse> =>
		MetadataEndpointDelegates.MapBound(endpoints, HttpMethods.Delete, route, actionBinder, responseHandler);
}
