// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>
/// An endpoint's configured tenant with leading or trailing whitespace is a configuration error,
/// reported by options validation and naming the option.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class TransportConsumerOptionsRefuseAPaddedTenantShould
{
	[Theory]
	[InlineData("tenant-a ")]
	[InlineData(" tenant-a")]
	[InlineData("tenant-a\t")]
	public void RefuseAPaddedEndpointTenant(string padded)
	{
		var result = new TransportConsumerOptionsValidator().Validate(
			name: null, new TransportConsumerOptions { Tenancy = EndpointTenancy.PerEndpoint, TenantId = padded });

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain(nameof(TransportConsumerOptions.TenantId));
	}

	[Fact]
	public void AcceptAnOrdinaryEndpointTenant()
	{
		new TransportConsumerOptionsValidator()
			.Validate(name: null, new TransportConsumerOptions { Tenancy = EndpointTenancy.PerEndpoint, TenantId = "tenant-a" })
			.Succeeded.ShouldBeTrue();
	}
}
