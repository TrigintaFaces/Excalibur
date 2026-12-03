// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// The party on whose behalf one tool invocation runs, as stated by an <see cref="IAgentToolCallerResolver"/>.
/// </summary>
public sealed class AgentToolCaller
{
	/// <summary>
	/// Initializes a new instance of the <see cref="AgentToolCaller"/> class.
	/// </summary>
	/// <param name="principal">The caller's principal. Authorization is evaluated against it.</param>
	/// <param name="tenantId">
	/// The caller's tenant, or <see langword="null"/> when the application is not multi-tenant or the tenant is
	/// carried by the principal's tenant claim. A value with leading or trailing whitespace is refused, never trimmed.
	/// </param>
	public AgentToolCaller(ClaimsPrincipal principal, string? tenantId = null)
	{
		ArgumentNullException.ThrowIfNull(principal);
		Principal = principal;
		TenantId = tenantId;
	}

	/// <summary>
	/// Gets the caller's principal.
	/// </summary>
	/// <value>The principal authorization is evaluated against.</value>
	public ClaimsPrincipal Principal { get; }

	/// <summary>
	/// Gets the caller's tenant.
	/// </summary>
	/// <value>The tenant identifier, or <see langword="null"/>.</value>
	public string? TenantId { get; }
}
