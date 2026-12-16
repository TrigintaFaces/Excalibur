// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// A snapshot's category is CONSUMER-SUPPLIED. ISnapshot declares it as a required init-only property, so
// a consumer-built snapshot carried whatever string it liked into the store with nothing between -- while
// EventData guards its own identity fields at construction, with a comment explaining why. That asymmetry
// is what these arms close.
//
// The WRITE path is guarded and the READ path deliberately is not. A category already sitting in a
// consumer's store is not ours to reject when they ask for it back; refusing it there would make existing
// data unreadable rather than prevent a bad write. The same asymmetry the event migrator uses, and for
// the same reason.
//
// One thing makes guarding the write cheaper here than anywhere else in the framework: a snapshot is a
// DERIVED artifact. It can be deleted and regenerated from the event stream, so refusing to write one
// costs a consumer a regeneration rather than their history. Events do not have that property, which is
// why the equivalent guard on an append is a separate and harder question.

using Excalibur.Data.InMemory.Snapshots;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Snapshots;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Snapshots;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SnapshotCategoryAddressabilityShould
{
	[Theory]
	[InlineData("orders/2024")]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("-leading")]
	[InlineData("trailing-")]
	[InlineData("two words")]
	public async Task RefuseToSaveASnapshotWhoseCategoryCannotAddressAStream(string badCategory)
	{
		var manager = new DefaultSnapshotManager(NewStore());

		_ = await Should.ThrowAsync<ArgumentException>(
			async () => await manager.SaveSnapshotAsync("s-1", SnapshotWith(badCategory), CancellationToken.None));
	}

	[Fact]
	public async Task SaveASnapshotWhoseCategoryCanAddressAStream()
	{
		// LIVENESS. Every arm above is satisfied by a save that refuses everything.
		var store = NewStore();
		var manager = new DefaultSnapshotManager(store);

		await manager.SaveSnapshotAsync("s-1", SnapshotWith("orders.2024"), CancellationToken.None);

		var read = await store.GetLatestSnapshotAsync("a-1", "orders.2024", CancellationToken.None);
		read.ShouldNotBeNull().AggregateType.ShouldBe("orders.2024");
	}

	[Fact]
	public async Task StillReadBackASnapshotStoredUnderACategoryTheWritePathWouldNowRefuse()
	{
		// LIVENESS, and the arm that would catch this guard doing real harm. A consumer upgrading into
		// this version has snapshots under whatever category they were writing before. Reading one must
		// keep working: the guard exists to stop a bad category being WRITTEN, not to make data already
		// written unreachable. Nothing on the read path validates, deliberately.
		var store = NewStore();
		await store.SaveSnapshotAsync(SnapshotWith("orders/2024"), CancellationToken.None);

		var manager = new DefaultSnapshotManager(store);

		var read = await manager.GetLatestSnapshotAsync("a-1", "orders/2024", CancellationToken.None);
		read.ShouldNotBeNull().AggregateType.ShouldBe("orders/2024");
	}

	private static InMemorySnapshotStore NewStore() =>
		new(Options.Create(new InMemorySnapshotOptions()),
			NullLogger<InMemorySnapshotStore>.Instance,
			UntenantedContext.Instance);

	private static Snapshot SnapshotWith(string category) =>
		new()
		{
			SnapshotId = "snap-1",
			AggregateId = "a-1",
			AggregateType = category,
			Version = 1,
			CreatedAt = DateTimeOffset.UnixEpoch,
			Data = new byte[] { 1, 2, 3 },
		};
}
