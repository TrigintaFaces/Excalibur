// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly -- fakes store ValueTask in setup

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// A rebuild is a writer of projection positions too: it must not fold past a missing global position
/// and report Completed, even when a consumer's IGlobalStreamQuery registration displaced the contiguity
/// decorator.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRebuildContiguityShould
{
	// SAFETY: a stream with position 2 missing does not rebuild to Completed over 1 and 3.
	[Fact]
	public async Task RefuseToCompleteARebuildOverAMissingPosition()
	{
		var (thrown, state, folded) = await RebuildAsync([1, 3]).ConfigureAwait(false);

		thrown.ShouldBeOfType<InvalidOperationException>();
		state.ShouldBe(ProjectionRebuildState.Failed);
		folded.ShouldBe(1);
	}

	// LIVENESS: the same rebuild over a contiguous stream completes and folds everything.
	[Fact]
	public async Task CompleteARebuildOverAContiguousStream()
	{
		var (thrown, state, folded) = await RebuildAsync([1, 2, 3]).ConfigureAwait(false);

		thrown.ShouldBeNull();
		state.ShouldBe(ProjectionRebuildState.Completed);
		folded.ShouldBe(3);
	}

	private static async Task<(Exception? Thrown, ProjectionRebuildState State, int Folded)> RebuildAsync(long[] positions)
	{
		var folded = 0;
		var query = A.Fake<IGlobalStreamQuery>();
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// Registered FIRST, so the provider's TryAdd of the decorated query is displaced.
		_ = services.AddSingleton(query);
		_ = services.AddInMemoryProjectionStore<Item>();
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o => { o.OfflineRebuildAcknowledged = true; o.SingleHost = true; });
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemAdded));
			_ = es.AddProjection<Item>(p => p.Async().When<ItemAdded>((item, _) =>
			{
				item.Count++;
				Interlocked.Increment(ref folded);
			}));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-contiguity/events/views");
		}));
		await using var provider = services.BuildServiceProvider();

		var serializer = provider.GetRequiredService<IEventSerializer>();
		var page = positions.Select(p => new StoredEvent(
			$"evt-{p}", "item-1", "Item", serializer.GetTypeName(typeof(ItemAdded)),
			serializer.SerializeEvent(new ItemAdded()), null, p - 1, DateTimeOffset.UtcNow)
		{
			GlobalPosition = p,
		}).ToArray();
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				var from = ((GlobalStreamPosition)call.Arguments[0]!).Position;
				return new ValueTask<IReadOnlyList<PositionedEvent>>((page.Where(e => e.GlobalPosition > from).ToArray()).AtTheirPositions());
			});
		A.CallTo(() => query.GetHeadPositionAsync(A<CancellationToken>._)).Returns(new ValueTask<long>(positions.Max()));

		var rebuild = provider.GetRequiredService<IProjectionRebuildService>();
		Exception? thrown = null;
		try
		{
			await rebuild.RebuildAsync<Item>(CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			thrown = ex;
		}

		var status = await rebuild.GetStatusAsync<Item>(CancellationToken.None).ConfigureAwait(false);
		return (thrown, status.State, Volatile.Read(ref folded));
	}

	[MessageName("Tests.RebuildContiguity.ItemAdded")]
	internal sealed record ItemAdded : DomainEvent;

	internal sealed class Item
	{
		public int Count { get; set; }
	}
}
