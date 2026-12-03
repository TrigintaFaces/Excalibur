// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Maps gRPC services whose methods dispatch to Dispatch handlers.
/// </summary>
public static class DispatchGrpcEndpointRouteBuilderExtensions
{
	/// <summary>
	/// Maps one gRPC service. Each method declared on <paramref name="configure"/>'s builder dispatches
	/// its request and maps the result to a gRPC response or status.
	/// </summary>
	/// <param name="endpoints">The endpoint route builder.</param>
	/// <param name="serviceName">The fully-qualified service name as a client sees it, for example <c>orders.v1.Orders</c>.</param>
	/// <param name="configure">Declares the service's methods.</param>
	/// <returns>A builder for endpoint conventions, such as <c>RequireAuthorization</c>, applied to every method of the service.</returns>
	/// <exception cref="InvalidOperationException">
	/// <c>AddDispatchGrpc</c> was not called, the service declares no methods, or a service with this name is already mapped.
	/// </exception>
	public static GrpcServiceEndpointConventionBuilder MapDispatchGrpcService(
		this IEndpointRouteBuilder endpoints,
		string serviceName,
		Action<DispatchGrpcServiceBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(endpoints);
		ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
		ArgumentNullException.ThrowIfNull(configure);

		var registry = endpoints.ServiceProvider.GetService<DispatchGrpcMethodRegistry>()
			?? throw new InvalidOperationException(
				"Dispatch gRPC services are not registered. Call services.AddDispatchGrpc() before mapping a Dispatch gRPC service.");

		var service = new DispatchGrpcServiceBuilder(serviceName);
		configure(service);
		if (service.Bindings.Count == 0)
		{
			throw new InvalidOperationException($"The gRPC service '{serviceName}' declares no methods.");
		}

		registry.Add(serviceName, service.Bindings);
		return endpoints.MapGrpcService<DispatchGrpcService>();
	}
}
