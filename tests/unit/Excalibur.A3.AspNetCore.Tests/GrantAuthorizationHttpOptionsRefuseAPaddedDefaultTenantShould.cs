// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.AspNetCore.Tests;

/// <summary>
/// A configured default tenant with leading or trailing whitespace is a configuration error, reported
/// by options validation and naming the option.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class GrantAuthorizationHttpOptionsRefuseAPaddedDefaultTenantShould
{
	[Theory]
	[InlineData("tenant-a ")]
	[InlineData(" tenant-a")]
	[InlineData("tenant-a\t")]
	public void RefuseAPaddedDefaultTenant(string padded)
	{
		var result = new GrantAuthorizationHttpOptionsValidator().Validate(
			name: null, new GrantAuthorizationHttpOptions { DefaultTenantId = padded });

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain(nameof(GrantAuthorizationHttpOptions.DefaultTenantId));
	}

	[Fact]
	public void AcceptAnOrdinaryDefaultTenant()
	{
		new GrantAuthorizationHttpOptionsValidator()
			.Validate(name: null, new GrantAuthorizationHttpOptions { DefaultTenantId = "tenant-a" })
			.Succeeded.ShouldBeTrue();
	}
}
