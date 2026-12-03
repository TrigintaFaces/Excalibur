// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Shouldly;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// The tenant on an outbound message is a plain settable property, so the outbox judges it where the
/// message is admitted: a padded identifier is refused, never trimmed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxAdmissionRefusesAPaddedTenantShould
{
	public static TheoryData<string> Padded => new() { "tenant-a ", " tenant-a", "tenant-a\t" };

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAtTheConversionEveryRelationalStagingPathShares(string padded)
	{
		var message = new OutboundMessage("type", [1], "destination") { TenantId = padded };

		Should.Throw<ArgumentException>(() => OutboxMessage.FromOutboundMessage(message)).ParamName.ShouldBe("message");
		Should.Throw<ArgumentException>(() => OutboxMessage.FromOutboundMessage(message, "{}")).ParamName.ShouldBe("message");
	}

	[Theory]
	[InlineData("tenant-a")]
	[InlineData("tenant a")]
	[InlineData("__untenanted__")]
	[InlineData(null)]
	[InlineData("  ")]
	public void StillConvertAnOrdinaryUntenantedOrAbsentTenant(string? tenant)
	{
		// LIVENESS. A blank value is the untenanted partition, which the store folds on the way in.
		var message = new OutboundMessage("type", [1], "destination") { TenantId = tenant };

		OutboxMessage.FromOutboundMessage(message).TenantId.ShouldBe(tenant);
	}
}
