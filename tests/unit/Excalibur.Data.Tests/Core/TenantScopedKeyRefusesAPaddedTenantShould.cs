// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;

namespace Excalibur.Data.Tests.Core;

/// <summary>
/// A tenant-scoped key is never composed from a tenant term with leading or trailing whitespace.
/// </summary>
[Trait("Category", "Unit")]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class TenantScopedKeyRefusesAPaddedTenantShould
{
	[Theory]
	[InlineData("acme ")]
	[InlineData(" acme")]
	[InlineData("acme\t")]
	public void RefuseAPaddedTenantTermInBothShapes(string tenant)
	{
		Should.Throw<ArgumentException>(() => TenantScopedKey.Compose(tenant, "order-42")).ParamName.ShouldBe("tenantId");
		Should.Throw<ArgumentException>(() => TenantScopedKey.Compose(tenant, "Order", "order-42")).ParamName.ShouldBe("tenantId");
	}

	[Fact]
	public void StillComposeForAnOrdinaryTenantTheUntenantedTermAndAPaddedRecordId()
	{
		// LIVENESS. Only the TENANT term is an identity; a record id is the caller's own data.
		TenantScopedKey.Compose("acme", "order-42").ShouldNotBeNullOrEmpty();
		TenantScopedKey.Compose(Excalibur.Dispatch.TenantScope.UntenantedSentinel, "Order", "order-42").ShouldNotBeNullOrEmpty();
		TenantScopedKey.Compose("acme", "order-42 ").ShouldNotBe(TenantScopedKey.Compose("acme", "order-42"));
	}
}
