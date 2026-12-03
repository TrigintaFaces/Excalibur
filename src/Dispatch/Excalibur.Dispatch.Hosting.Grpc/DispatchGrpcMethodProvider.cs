// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Grpc.AspNetCore.Server.Model;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Hands the methods of the service being mapped to gRPC's endpoint builder.
/// </summary>
/// <remarks>
/// gRPC asks every provider for methods each time a service is mapped. The registry hands each set out
/// once, so mapping a second Dispatch service does not add the first one's methods again.
/// </remarks>
internal sealed class DispatchGrpcMethodProvider(DispatchGrpcMethodRegistry registry)
	: IServiceMethodProvider<DispatchGrpcService>
{
	public void OnServiceMethodDiscovery(ServiceMethodProviderContext<DispatchGrpcService> context)
	{
		foreach (var bind in registry.TakePending())
		{
			bind(context);
		}
	}
}
