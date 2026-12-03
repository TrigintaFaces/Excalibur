// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// A host with no leader election cannot exclude a second process from clearing the same destination, so it refuses
/// an in-place rebuild unless the consumer states it runs on a single host.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRebuildSingleHostShould
{
	// SAFETY: refused before the destination is touched -- the row written before the call survives.
	[Fact]
	public async Task RefuseAnInPlaceRebuildWithoutLeaderElectionOrSingleHostMode()
	{
		await using var provider = await BuildAsync(singleHost: false);
		var store = provider.GetRequiredService<IProjectionStore<Item>>();

		var refused = await Should.ThrowAsync<InvalidOperationException>(() =>
			provider.GetRequiredService<IProjectionRebuildService>().RebuildAsync<Item>(CancellationToken.None));

		refused.Message.ShouldContain(nameof(ProjectionRebuildOptions.SingleHost));
		(await store.GetByIdAsync("ghost", CancellationToken.None)).ShouldNotBeNull("a refused rebuild changes nothing");
	}

	// LIVENESS: the same host, opted into single-host mode, rebuilds and clears.
	[Fact]
	public async Task RebuildInPlaceWithoutLeaderElectionInSingleHostMode()
	{
		await using var provider = await BuildAsync(singleHost: true);
		var store = provider.GetRequiredService<IProjectionStore<Item>>();

		await provider.GetRequiredService<IProjectionRebuildService>().RebuildAsync<Item>(CancellationToken.None);

		(await store.GetByIdAsync("item-1", CancellationToken.None)).ShouldBe(new Item { Count = 1 });
		(await store.GetByIdAsync("ghost", CancellationToken.None)).ShouldBeNull("the rebuild cleared its destination first");
	}

	private static async Task<ServiceProvider> BuildAsync(bool singleHost)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<Item>();
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o =>
		{
			o.OfflineRebuildAcknowledged = true;
			o.SingleHost = singleHost;
		});
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemCreated));
			_ = es.AddImmutableProjection<Item>(p => p.Async().WhenCreating<ItemCreated>(_ => new Item { Count = 1 }));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-single-host/events/views");
		}));
		var provider = services.BuildServiceProvider();
		_ = await provider.GetRequiredService<IEventStore>().AppendAsync("item-1", "Item", [new ItemCreated()], -1, CancellationToken.None);
		var store = provider.GetRequiredService<IProjectionStore<Item>>();
		_ = await ((IPositionedProjectionStore<Item>)store.GetService(typeof(IPositionedProjectionStore<Item>))!)
			.UpsertAtPositionAsync("ghost", new Item { Count = 99 }, null, 1, CancellationToken.None);
		return provider;
	}

	internal sealed record Item
	{
		public int Count { get; init; }
	}

	[MessageName("Tests.RebuildSingleHost.ItemCreated")]
	internal sealed record ItemCreated : DomainEvent;
}
