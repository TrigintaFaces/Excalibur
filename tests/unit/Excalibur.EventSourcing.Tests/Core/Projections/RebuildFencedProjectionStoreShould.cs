// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// The store a rebuild folds through mediates the positioned capability of the store it wraps, fencing every advance,
/// and offers that capability only when the wrapped store has it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class RebuildFencedProjectionStoreShould
{
	// SAFETY: an advance through the mediated view carries the rebuild's token, so the destination refuses it once a
	// newer clear has recorded a higher one; any write the fence cannot cover is not offered at all.
	[Fact]
	public async Task FenceEveryAdvanceAndRefuseUnfencedWrites()
	{
		var inner = new InMemoryProjectionStore<Item>();
		_ = await ((IPositionedProjectionStore<Item>)inner).ClearAsync(9, CancellationToken.None);
		IProjectionStore<Item> fenced = new RebuildFencedProjectionStore<Item>(inner, fencingToken: 7);

		var positioned = (IPositionedProjectionStore<Item>)fenced.GetService(typeof(IPositionedProjectionStore<Item>))!;
		var result = await positioned.UpsertAtPositionAsync("a", new Item(), null, 1, CancellationToken.None);

		result.Outcome.ShouldBe(ProjectionAdvanceOutcome.Fenced);
		(await inner.GetByIdAsync("a", CancellationToken.None)).ShouldBeNull();
		await Should.ThrowAsync<InvalidOperationException>(() => fenced.UpsertAsync("a", new Item(), CancellationToken.None));
		await Should.ThrowAsync<InvalidOperationException>(() => positioned.UpsertUnnumberedAsync("a", new Item(), CancellationToken.None));
	}

	// LIVENESS: under the recorded token the same advance is applied.
	[Fact]
	public async Task ApplyAnAdvanceUnderTheRecordedToken()
	{
		var inner = new InMemoryProjectionStore<Item>();
		_ = await ((IPositionedProjectionStore<Item>)inner).ClearAsync(7, CancellationToken.None);
		IProjectionStore<Item> fenced = new RebuildFencedProjectionStore<Item>(inner, fencingToken: 7);

		var positioned = (IPositionedProjectionStore<Item>)fenced.GetService(typeof(IPositionedProjectionStore<Item>))!;
		(await positioned.UpsertAtPositionAsync("a", new Item(), null, 1, CancellationToken.None)).Outcome
			.ShouldBe(ProjectionAdvanceOutcome.Applied);
	}

	// The capability is mediated, never declared: a wrapped store without it yields none.
	[Fact]
	public void OfferNoPositionedCapabilityOverAStoreWithoutOne()
	{
		IProjectionStore<Item> fenced = new RebuildFencedProjectionStore<Item>(new UnpositionedStore(), fencingToken: 7);

		fenced.GetService(typeof(IPositionedProjectionStore<Item>)).ShouldBeNull();
		(fenced is IPositionedProjectionStore<Item>).ShouldBeFalse();
	}

	internal sealed class Item
	{
		public int Count { get; set; }
	}

	/// <summary>A store with no positioned capability, implemented directly so no base class supplies one.</summary>
	private sealed class UnpositionedStore : IProjectionStore<Item>
	{
		public Task<Item?> GetByIdAsync(string id, CancellationToken cancellationToken) => Task.FromResult<Item?>(null);

		public Task UpsertAsync(string id, Item projection, CancellationToken cancellationToken) => Task.CompletedTask;

		public Task DeleteAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;

		public Task<IReadOnlyList<Item>> QueryAsync(IDictionary<string, object>? filters, QueryOptions? options,
			CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Item>>([]);

		public Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken cancellationToken) => Task.FromResult(0L);
	}
}
