// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Grpc.AspNetCore.Server.Model;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Holds the method bindings of the service being mapped, and the names of the services already mapped.
/// </summary>
internal sealed class DispatchGrpcMethodRegistry
{
	private readonly Lock _gate = new();
	private readonly HashSet<string> _services = new(StringComparer.Ordinal);
	private List<Action<ServiceMethodProviderContext<DispatchGrpcService>>> _pending = [];

	internal void Add(string serviceName, List<Action<ServiceMethodProviderContext<DispatchGrpcService>>> bindings)
	{
		lock (_gate)
		{
			if (!_services.Add(serviceName))
			{
				throw new InvalidOperationException(
					$"The gRPC service '{serviceName}' is already mapped. Map each service once, with all of its methods.");
			}

			_pending.AddRange(bindings);
		}
	}

	internal List<Action<ServiceMethodProviderContext<DispatchGrpcService>>> TakePending()
	{
		lock (_gate)
		{
			var taken = _pending;
			_pending = [];
			return taken;
		}
	}
}
