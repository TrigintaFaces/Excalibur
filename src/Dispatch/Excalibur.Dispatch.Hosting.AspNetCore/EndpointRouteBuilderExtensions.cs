// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Excalibur.Dispatch.Hosting.AspNetCore;

/// <summary>
/// Extensions for MinimalAPI integration.
/// </summary>
/// <remarks>
/// Two families are safe to call from a trimmed or Native AOT application: <c>DispatchPostBodyAction</c>, and
/// every overload that takes an <c>actionBinder</c> or <c>eventBinder</c>, where the caller builds the message
/// from the <see cref="HttpContext"/>. The remaining overloads bind a request type from route, query and header
/// values by reflection, declare that with <see cref="RequiresUnreferencedCodeAttribute"/> and
/// <see cref="RequiresDynamicCodeAttribute"/>, and are for hosts that run with the just-in-time compiler.
/// </remarks>
public static partial class EndpointRouteBuilderExtensions
{

	/// <summary>
	/// Registers a POST endpoint that binds a required JSON body, builds an action from it, and dispatches that action for a typed response.
	/// </summary>
	/// <remarks>
	/// With no <paramref name="responseHandler"/> the result is converted by <see cref="MessageResultExtensions.ToHttpResult{TResult}(Excalibur.Dispatch.IMessageResult{TResult})"/>, so the
	/// status code comes from the dispatch result rather than from this registration. The body is bound
	/// before dispatch, so a request that fails model binding is rejected without the action running and
	/// without reaching the pipeline.
	/// <para>
	/// This overload is safe to call from a trimmed or Native AOT application. Where reflection-based
	/// serialization is unavailable, the body is read and the response written through the JSON metadata the
	/// application registered with <c>ConfigureHttpJsonOptions</c>; a request or response type with no metadata
	/// there stops the application while endpoints are mapped, naming the type and the route. On such a host a
	/// body with a non-JSON content type is answered 415, and a malformed or empty one 400.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// Reflection-based serialization is unavailable and the application's JSON options carry no metadata for
	/// <typeparamref name="TRequest"/>, or for <typeparamref name="TResponse"/> when no
	/// <paramref name="responseHandler"/> is supplied.
	/// </exception>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchPostBodyAction<TRequest, TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		ArgumentNullException.ThrowIfNull(route);
		ArgumentNullException.ThrowIfNull(actionFactory);

		// The two switches are tested here, inline, and not through a helper or a local: the trimmer and the
		// Native AOT compiler substitute them and remove this branch, which is what keeps the reflective
		// binder out of a published application.
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026 // Reached only where dynamic code and JSON reflection are available; trimming and Native AOT remove this branch.
			return endpoints.MapPost(route, RouteMessageHandlerFactory.CreateBodyMessageHandler(
				actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));
#pragma warning restore IL2026
		}

		return MetadataEndpointDelegates.MapJsonBody(endpoints, route, actionFactory, responseHandler);
	}

	/// <summary>
	/// Registers a POST endpoint that binds the action itself from a required JSON body and dispatches it for a typed response.
	/// </summary>
	/// <remarks>
	/// Use this overload when the action type is also the request contract, so no factory is needed; prefer
	/// the <typeparamref name="TResponse"/> factory overload when the wire contract and the action should
	/// stay separate types. With no <paramref name="responseHandler"/> the result is converted by
	/// <see cref="MessageResultExtensions.ToHttpResult{TResult}(Excalibur.Dispatch.IMessageResult{TResult})"/>, so the status code comes from the dispatch result rather than from this
	/// registration.
	/// <para>
	/// This overload is safe to call from a trimmed or Native AOT application, on the same terms as the
	/// overload that takes an action factory: JSON goes through the metadata registered with
	/// <c>ConfigureHttpJsonOptions</c>, and a type with no metadata there stops the application while
	/// endpoints are mapped.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// Reflection-based serialization is unavailable and the application's JSON options carry no metadata for
	/// <typeparamref name="TAction"/>, or for <typeparamref name="TResponse"/> when no
	/// <paramref name="responseHandler"/> is supplied.
	/// </exception>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	public static RouteHandlerBuilder DispatchPostBodyAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse>
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		ArgumentNullException.ThrowIfNull(route);

		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026 // Reached only where dynamic code and JSON reflection are available; trimming and Native AOT remove this branch.
			return endpoints.MapPost(route, RouteMessageHandlerFactory.CreateBodyMessageHandler<TAction, TResponse>(
				responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));
#pragma warning restore IL2026
		}

		return MetadataEndpointDelegates.MapJsonBody<TAction, TAction, TResponse>(
			endpoints, route, static (action, _) => action, responseHandler);
	}

	/// <summary>
	/// Registers a POST endpoint that dispatches an action to the Dispatch pipeline from a request DTO.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresUnreferencedCode(
		"Minimal API registration uses reflection for dependency injection and parameter binding which may reference types not preserved during trimming.")]
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	public static RouteHandlerBuilder DispatchPostAction<TRequest, TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction =>
		endpoints.MapPost(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a POST endpoint that dispatches an action to the Dispatch pipeline from a request DTO and returns a typed response.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresUnreferencedCode(
		"Minimal API registration uses reflection for dependency injection and parameter binding which may reference types not preserved during trimming.")]
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	public static RouteHandlerBuilder DispatchPostAction<TRequest, TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapPost(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a POST endpoint that dispatches an action to the Dispatch pipeline.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPostAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		endpoints.MapPost(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a POST endpoint that dispatches an action to the Dispatch pipeline and returns a typed response.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPostAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapPost(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction, TResponse>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a POST endpoint that dispatches an event to the Dispatch pipeline from a request DTO.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the event is created.</typeparam>
	/// <typeparam name="TEvent">The type of the event to dispatch, must implement <see cref="IDispatchEvent"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="eventFactory">A function that creates the event from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPostEvent<TRequest, TEvent>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TEvent> eventFactory,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TRequest : class
		where TEvent : class, IDispatchEvent =>
		endpoints.MapPost(route, RouteMessageHandlerFactory.CreateEventHandler(
			eventFactory, responseHandler ?? (static (_, result) => result.ToHttpResult())));

	/// <summary>
	/// Registers a GET endpoint that dispatches an action to the Dispatch pipeline from a request DTO and returns a typed response.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchGetAction<TRequest, TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapGet(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a GET endpoint that dispatches an action to the Dispatch pipeline and returns a typed response.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchGetAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapGet(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction, TResponse>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a PUT endpoint that dispatches an action to the Dispatch pipeline from a request DTO.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPutAction<TRequest, TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction =>
		endpoints.MapPut(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a PUT endpoint that dispatches an action to the Dispatch pipeline from a request DTO and returns a typed response.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPutAction<TRequest, TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapPut(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a PUT endpoint that dispatches an action to the Dispatch pipeline.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPutAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		endpoints.MapPut(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a PUT endpoint that dispatches an action to the Dispatch pipeline and returns a typed response.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchPutAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapPut(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction, TResponse>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a DELETE endpoint that dispatches an action to the Dispatch pipeline from a request DTO.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchDeleteAction<TRequest, TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction =>
		endpoints.MapDelete(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a DELETE endpoint that dispatches an action to the Dispatch pipeline from a request DTO and returns a typed response.
	/// </summary>
	/// <typeparam name="TRequest">The type of the request DTO from which the action is created.</typeparam>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="actionFactory">A function that creates the action from the request DTO and HTTP context.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchDeleteAction<TRequest, TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapDelete(route, RouteMessageHandlerFactory.CreateMessageHandler(
			actionFactory, responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a DELETE endpoint that dispatches an action to the Dispatch pipeline.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction"/>.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchDeleteAction<TAction>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction =>
		endpoints.MapDelete(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));

	/// <summary>
	/// Registers a DELETE endpoint that dispatches an action to the Dispatch pipeline and returns a typed response.
	/// </summary>
	/// <typeparam name="TAction">The type of the action to dispatch, must implement <see cref="IDispatchAction{TResponse}"/>.</typeparam>
	/// <typeparam name="TResponse">The type of the response returned by the action handler.</typeparam>
	/// <param name="endpoints">The endpoint route builder to register the route with.</param>
	/// <param name="route">The route pattern for the endpoint.</param>
	/// <param name="responseHandler">Optional custom response handler. If null, uses default result-to-HTTP conversion.</param>
	/// <returns>A <see cref="RouteHandlerBuilder"/> for further endpoint configuration.</returns>
	[RequiresDynamicCode(
		"ASP.NET Core minimal API endpoint registration requires dynamic code generation for request/response handling and dependency injection.")]
	[RequiresUnreferencedCode("This method uses reflection and may not work correctly with trimming")]
	public static RouteHandlerBuilder DispatchDeleteAction<TAction, TResponse>(
		this IEndpointRouteBuilder endpoints,
		string route,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler = null)
		where TAction : class, IDispatchAction<TResponse>
		=>
		endpoints.MapDelete(route, RouteMessageHandlerFactory.CreateMessageHandler<TAction, TResponse>(
			responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult())));
}

