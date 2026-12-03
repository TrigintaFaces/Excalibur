// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization.Grants;

namespace Excalibur.A3.Governance.AccessReviews;

/// <summary>
/// Reads an access-review item's grant scope back into the grant store's key, using the grant scope type's
/// own format so the campaign side and the store can never disagree about which grant an item names.
/// </summary>
internal static class AccessReviewGrantScope
{
	public static bool TryParse(string? scope, out string tenantId, out string grantType, out string qualifier)
	{
		tenantId = grantType = qualifier = string.Empty;
		if (string.IsNullOrEmpty(scope))
		{
			return false;
		}

		try
		{
			var parsed = GrantScope.FromString(scope);
			(tenantId, grantType, qualifier) = (parsed.TenantId, parsed.GrantType, parsed.Qualifier);
			return true;
		}
		catch (Exception ex) when (ex is ArgumentException or FormatException)
		{
			return false;
		}
	}
}
