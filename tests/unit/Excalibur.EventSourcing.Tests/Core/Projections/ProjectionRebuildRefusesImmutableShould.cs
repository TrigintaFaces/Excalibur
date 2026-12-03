// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

/// <summary>
/// A projection registered through the immutable builder rebuilds in place through the same durable path as
/// any other projection: the destination is cleared and the stream is folded through its live apply delegate.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRebuildRefusesImmutableShould
{
	[Fact]
	public async Task RebuildAnImmutableProjectionInPlace()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<ImmutableItem>();
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o => { o.OfflineRebuildAcknowledged = true; o.SingleHost = true; });
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemCreated), typeof(ItemRenamed));
			_ = es.AddImmutableProjection<ImmutableItem>(p => p.Async()
				.WhenCreating<ItemCreated>(_ => new ImmutableItem { Count = 1 })
				.WhenTransforming<ItemRenamed>((item, _) => item with { Count = item.Count + 1 }));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-immutable/events/views");
		}));
		await using var provider = services.BuildServiceProvider();
		var events = provider.GetRequiredService<IEventStore>();
		_ = await events.AppendAsync("item-1", "Item", [new ItemCreated(), new ItemRenamed()], -1, CancellationToken.None);
		var store = provider.GetRequiredService<IProjectionStore<ImmutableItem>>();
		_ = await ((IPositionedProjectionStore<ImmutableItem>)store.GetService(typeof(IPositionedProjectionStore<ImmutableItem>))!)
			.UpsertAtPositionAsync("ghost", new ImmutableItem { Count = 99 }, null, 1, CancellationToken.None);

		await provider.GetRequiredService<IProjectionRebuildService>().RebuildAsync<ImmutableItem>(CancellationToken.None);

		(await store.GetByIdAsync("item-1", CancellationToken.None)).ShouldBe(new ImmutableItem { Count = 2 });
		(await store.GetByIdAsync("ghost", CancellationToken.None)).ShouldBeNull("the rebuild cleared its destination first");
		(await provider.GetRequiredService<IProjectionRebuildService>().GetStatusAsync<ImmutableItem>(CancellationToken.None))
			.State.ShouldBe(ProjectionRebuildState.Completed);
	}

	// A positional record has no parameterless constructor; the rebuild must not require one.
	[Fact]
	public async Task RebuildAPositionalRecordImmutableProjectionInPlace()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<PositionalItem>();
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o => { o.OfflineRebuildAcknowledged = true; o.SingleHost = true; });
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemCreated), typeof(ItemRenamed));
			_ = es.AddImmutableProjection<PositionalItem>(p => p.Async()
				.WhenCreating<ItemCreated>(_ => new PositionalItem(1))
				.WhenTransforming<ItemRenamed>((item, _) => item with { Count = item.Count + 1 }));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-positional/events/views");
		}));
		await using var provider = services.BuildServiceProvider();
		_ = await provider.GetRequiredService<IEventStore>()
			.AppendAsync("item-1", "Item", [new ItemCreated(), new ItemRenamed(), new ItemRenamed()], -1, CancellationToken.None);

		await provider.GetRequiredService<IProjectionRebuildService>().RebuildAsync<PositionalItem>(CancellationToken.None);

		(await provider.GetRequiredService<IProjectionStore<PositionalItem>>().GetByIdAsync("item-1", CancellationToken.None))
			.ShouldBe(new PositionalItem(3));
	}

	// LIVENESS of the remedy the refusal names: a new generation of an immutable projection is populated
	// from the start of the stream by the projection processor, through the real registration path.
	[Fact]
	public async Task PopulateANewGenerationOfAnImmutableProjection()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<ImmutableItemV2>();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemCreated));
			_ = es.AddImmutableProjection<ImmutableItemV2>(p => p.Async().WhenCreating<ItemCreated>(_ => new ImmutableItemV2()));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "rebuild-immutable-generation/events/views");
		}));
		await using var provider = services.BuildServiceProvider();

		var appended = await provider.GetRequiredService<IEventStore>()
			.AppendAsync("item-1", "Item", [new ItemCreated()], -1, CancellationToken.None);
		appended.Success.ShouldBeTrue();

		var processed = await provider.GetRequiredService<IProjectionProcessor>().ProcessPendingAsync(CancellationToken.None);

		processed.EventsApplied.ShouldBe(1);
		(await provider.GetRequiredService<IProjectionStore<ImmutableItemV2>>().GetByIdAsync("item-1", CancellationToken.None))
			.ShouldNotBeNull();
	}

	[MessageName("Tests.RebuildImmutable.ItemCreated")]
	internal sealed record ItemCreated : DomainEvent;

	[MessageName("Tests.RebuildImmutable.ItemRenamed")]
	internal sealed record ItemRenamed : DomainEvent;

	internal sealed record ImmutableItem
	{
		public int Count { get; init; }
	}

	[ProjectionVersion(2)]
	internal sealed record ImmutableItemV2;

	internal sealed record PositionalItem(int Count);
}
