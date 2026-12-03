// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Hosting.AspNetCore;

/// <summary>
/// Builds endpoints as plain <see cref="RequestDelegate"/> instances, so nothing is bound by reflection and
/// nothing is compiled at run time. JSON goes through the metadata the application registered with
/// <c>ConfigureHttpJsonOptions</c>.
/// </summary>
internal static class MetadataEndpointDelegates
{
	internal static RouteHandlerBuilder MapJsonBody<TRequest, TAction, TResponse>(
		IEndpointRouteBuilder endpoints,
		string route,
		Func<TRequest, HttpContext, TAction> actionFactory,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler)
		where TRequest : class
		where TAction : class, IDispatchAction<TResponse>
	{
		var requestInfo = RequireJsonTypeInfo<TRequest>(endpoints, route, "request body");
		if (responseHandler is null)
		{
			_ = RequireJsonTypeInfo<TResponse>(endpoints, route, "response");
		}

		var respond = responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult());

		return Map(endpoints, HttpMethods.Post, route, async httpContext =>
		{
			var request = await ReadBodyAsync(httpContext, requestInfo).ConfigureAwait(false);
			if (request is null)
			{
				return;
			}

			var result = await httpContext.RequestServices.GetRequiredService<IDispatcher>()
				.DispatchAsync<TAction, TResponse>(
					actionFactory(request, httpContext), httpContext.CreateDispatchMessageContext(), httpContext.RequestAborted)
				.ConfigureAwait(false);

			await respond(httpContext, result).ExecuteAsync(httpContext).ConfigureAwait(false);
		});
	}

	internal static RouteHandlerBuilder MapBound<TMessage>(
		IEndpointRouteBuilder endpoints,
		string method,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TMessage>> binder,
		Func<HttpContext, IMessageResult, IResult>? responseHandler)
		where TMessage : class, IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		ArgumentNullException.ThrowIfNull(route);
		ArgumentNullException.ThrowIfNull(binder);

		var respond = responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult());

		return Map(endpoints, method, route, async httpContext =>
		{
			var message = await binder(httpContext, httpContext.RequestAborted).ConfigureAwait(false);
			var result = await httpContext.RequestServices.GetRequiredService<IDispatcher>()
				.DispatchAsync(message, httpContext.CreateDispatchMessageContext(), httpContext.RequestAborted)
				.ConfigureAwait(false);

			await respond(httpContext, result).ExecuteAsync(httpContext).ConfigureAwait(false);
		});
	}

	internal static RouteHandlerBuilder MapBound<TAction, TResponse>(
		IEndpointRouteBuilder endpoints,
		string method,
		string route,
		Func<HttpContext, CancellationToken, ValueTask<TAction>> binder,
		Func<HttpContext, IMessageResult<TResponse>, IResult>? responseHandler)
		where TAction : class, IDispatchAction<TResponse>
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		ArgumentNullException.ThrowIfNull(route);
		ArgumentNullException.ThrowIfNull(binder);

		if (responseHandler is null)
		{
			_ = RequireJsonTypeInfo<TResponse>(endpoints, route, "response");
		}

		var respond = responseHandler ?? (static (_, messageResult) => messageResult.ToHttpResult());

		return Map(endpoints, method, route, async httpContext =>
		{
			var action = await binder(httpContext, httpContext.RequestAborted).ConfigureAwait(false);
			var result = await httpContext.RequestServices.GetRequiredService<IDispatcher>()
				.DispatchAsync<TAction, TResponse>(action, httpContext.CreateDispatchMessageContext(), httpContext.RequestAborted)
				.ConfigureAwait(false);

			await respond(httpContext, result).ExecuteAsync(httpContext).ConfigureAwait(false);
		});
	}

	/// <summary>
	/// Looks <typeparamref name="T"/> up in the application's HTTP JSON options and refuses, naming the type
	/// and the route, when no resolver in the chain describes it.
	/// </summary>
	/// <remarks>
	/// Runs while endpoints are being mapped, so a missing type stops the application at start-up rather than
	/// failing the first request that carries it.
	/// </remarks>
	internal static JsonTypeInfo<T> RequireJsonTypeInfo<T>(IEndpointRouteBuilder endpoints, string route, string role)
	{
		var options = endpoints.ServiceProvider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
		JsonTypeInfo? info = null;
		try
		{
			_ = options.TryGetTypeInfo(typeof(T), out info);
		}
		catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
		{
			// No resolver at all is configured: the same refusal as a resolver that does not know the type.
		}

		return info as JsonTypeInfo<T> ?? throw new InvalidOperationException(
			$"The endpoint '{route}' uses '{typeof(T)}' as its {role}, and the application's JSON options carry no "
			+ "metadata for that type. On a host without reflection-based serialization (trimmed or Native AOT), "
			+ "add the type to a JsonSerializerContext and register it: services.ConfigureHttpJsonOptions(o => "
			+ "o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default)).");
	}

	private static RouteHandlerBuilder Map(IEndpointRouteBuilder endpoints, string method, string route, RequestDelegate handler) =>
		new([endpoints.MapMethods(route, [method], handler)]);

	/// <summary>
	/// Reads a required JSON body. Writes 400 for a request with no body, a malformed body or a JSON
	/// <c>null</c>, and 415 for a body with a non-JSON content type, and returns <see langword="null"/> in
	/// each case so the caller does not dispatch. These are the statuses the reflective binder gives.
	/// </summary>
	private static async ValueTask<TRequest?> ReadBodyAsync<TRequest>(HttpContext httpContext, JsonTypeInfo<TRequest> requestInfo)
		where TRequest : class
	{
		TRequest? request = null;
		if (httpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
		{
			if (!httpContext.Request.HasJsonContentType())
			{
				httpContext.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
				return null;
			}

			try
			{
				request = await httpContext.Request.ReadFromJsonAsync(requestInfo, httpContext.RequestAborted).ConfigureAwait(false);
			}
			catch (JsonException)
			{
				// Reported as 400 below, the same status the reflective binder gives a body it cannot read.
			}
		}

		if (request is null)
		{
			httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
		}

		return request;
	}
}
