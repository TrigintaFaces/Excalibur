// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.InMemory;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.InMemory.Tests.InMemory;

/// <summary>
/// The in-memory outbox refuses a message whose tenant identifier carries leading or trailing
/// whitespace, exactly as the persisting providers do, and stages nothing for it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class InMemoryOutboxRefusesAPaddedTenantShould
{
	[Theory]
	[InlineData("tenant-a ")]
	[InlineData(" tenant-a")]
	[InlineData("tenant-a\t")]
	public async Task RefuseAPaddedTenantAndStageNothing(string padded)
	{
		using var store = NewStore();
		var token = TestContext.Current.CancellationToken;

		_ = await Should.ThrowAsync<ArgumentException>(async () =>
			await store.StageMessageAsync(new OutboundMessage("type", [1], "destination") { TenantId = padded }, token));

		(await store.GetAllTenantsStatisticsAsync(token)).StagedMessageCount.ShouldBe(0);
	}

	[Fact]
	public async Task StillStageAnOrdinaryAnUntenantedAndABlankTenantMessage()
	{
		// LIVENESS. A blank tenant is the untenanted partition, folded on the way in.
		using var store = NewStore();
		var token = TestContext.Current.CancellationToken;

		await store.StageMessageAsync(new OutboundMessage("type", [1], "destination") { TenantId = "tenant-a" }, token);
		await store.StageMessageAsync(new OutboundMessage("type", [1], "destination"), token);
		await store.StageMessageAsync(new OutboundMessage("type", [1], "destination") { TenantId = "  " }, token);

		(await store.GetAllTenantsStatisticsAsync(token)).StagedMessageCount.ShouldBe(3);
	}

	private static InMemoryOutboxStore NewStore() =>
		new(Options.Create(new InMemoryOutboxOptions()), NullLogger<InMemoryOutboxStore>.Instance);
}
