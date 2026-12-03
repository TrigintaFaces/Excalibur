// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Hosting.Grpc;

using Grpc.AspNetCore.Server;
using Grpc.AspNetCore.Server.Model;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the services that let Dispatch handlers be exposed as gRPC methods.
/// </summary>
public static class DispatchGrpcServiceCollectionExtensions
{
	/// <summary>
	/// Adds ASP.NET Core gRPC and the Dispatch method binder. Call it alongside <c>AddDispatch</c>, then
	/// map services with <c>MapDispatchGrpcService</c>.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The gRPC server builder, for configuring gRPC itself (message sizes, interceptors, compression).</returns>
	public static IGrpcServerBuilder AddDispatchGrpc(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var builder = services.AddGrpc();
		services.TryAddSingleton<DispatchGrpcMethodRegistry>();
		services.TryAddSingleton<DispatchGrpcService>();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IServiceMethodProvider<DispatchGrpcService>, DispatchGrpcMethodProvider>());
		return builder;
	}
}
