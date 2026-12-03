// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Security.Claims;

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.Middleware.Auth;

/// <summary>
/// Binds the tenant to an authenticated principal's <c>tenant_id</c> / <c>tid</c> claim. Tenant resolution runs before
/// in-pipeline authentication, so the authentication step applies this again once it has established the principal.
/// </summary>
internal static class TenantClaimBinding
{
	/// <summary>Context item set by tenant resolution when it fell back to the default tenant; its value is the tenant header name.</summary>
	internal const string DefaultedTenantItem = "Excalibur.Dispatch.TenantDefaulted";

	private static readonly string[] TenantClaimTypes = ["tenant_id", "tid"];

	/// <summary>Reads the tenant claim of an authenticated principal, or <see langword="null"/>.</summary>
	internal static string? ClaimedTenant(ClaimsPrincipal? principal)
	{
		if (principal is not { Identity.IsAuthenticated: true })
		{
			return null;
		}

		foreach (var claimType in TenantClaimTypes)
		{
			var value = principal.FindFirst(claimType)?.Value;
			if (!string.IsNullOrEmpty(value))
			{
				return value;
			}
		}

		return null;
	}

	/// <summary>
	/// Applies the principal's tenant claim to a tenant that resolution already established.
	/// </summary>
	/// <returns>
	/// The tenant to run the rest of the pipeline under when the established tenant was only the default and the claim
	/// replaces it; otherwise <see langword="null"/> (no claim, no established tenant, or the two agree).
	/// </returns>
	/// <exception cref="UnauthorizedAccessException">
	/// An asserted tenant contradicts the claim, or the claim that would replace a defaulted tenant carries
	/// leading or trailing whitespace.
	/// </exception>
	internal static string? BindAfterAuthentication(IMessageContext context, ClaimsPrincipal principal)
	{
		// A caller stated by the entry point is the principal the tenant was already bound to. A principal
		// an authentication step produces afterwards must not re-bind the tenant to its own claim.
		if (context.GetCallerFeature() is not null)
		{
			return null;
		}

		var claimed = ClaimedTenant(principal);
		var established = context.GetTenantId();
		if (claimed is null || string.IsNullOrEmpty(established) || string.Equals(established, claimed, StringComparison.Ordinal))
		{
			return null;
		}

		if (context.GetItem<string>(DefaultedTenantItem) is not { } tenantHeader)
		{
			throw Mismatch();
		}

		// The claim is about to become the tenant for the rest of the pipeline, so it meets the same rule
		// resolution applies: a padded identifier is refused, not trimmed.
		if (TenantId.HasSurroundingWhitespace(claimed))
		{
			throw InvalidFormat(claimed);
		}

		context.GetOrCreateIdentityFeature().TenantId = claimed;
		context.SetItem("TenantId", claimed);
		if (tenantHeader.Length > 0)
		{
			context.SetItem(tenantHeader, claimed);
		}

		context.RemoveItem(DefaultedTenantItem);
		return claimed;
	}

	/// <summary>The one refusal for a tenant identifier whose format is not acceptable.</summary>
	internal static UnauthorizedAccessException InvalidFormat(string tenantId) =>
		new(string.Format(
			CultureInfo.CurrentCulture,
			Resources.TenantIdentityMiddleware_InvalidTenantIdentifierFormat,
			tenantId));

	internal static UnauthorizedAccessException Mismatch() =>
		new("The tenant asserted for this message does not match the tenant claim of the authenticated principal.");
}
