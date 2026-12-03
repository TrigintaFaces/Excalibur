// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

namespace Excalibur.Dispatch.Features;

/// <summary>
/// The party that caused one invocation, as stated by the framework entry point that received it.
/// </summary>
/// <remarks>
/// An instance is bound to the one context it was set on. A reader that finds an instance on any other
/// context treats it as absent, so copying a context's feature entries into another context does not carry
/// the caller with them. It is never built from inbound metadata, never serialized and never written to a
/// store. The type and its setter are internal: only a framework entry point states a caller.
/// </remarks>
internal sealed class MessageCallerFeature
{
	internal MessageCallerFeature(ClaimsPrincipal principal, string? tenantId, IMessageContext owner)
	{
		Principal = principal;
		TenantId = tenantId;
		Owner = owner;
	}

	internal ClaimsPrincipal Principal { get; }

	internal string? TenantId { get; }

	internal IMessageContext Owner { get; }
}
