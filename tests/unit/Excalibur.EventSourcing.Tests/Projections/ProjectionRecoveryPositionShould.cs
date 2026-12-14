// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// Recovery over a positioned projection store writes the highest position it folded, so it needs a
/// position for every event, and refuses before writing when the event store reports none.
/// </summary>
/// <remarks>
/// Composed through the real registration path. The positioned store is the in-box
/// <c>InMemoryProjectionStore</c>; the event store is the in-memory store, which allocates positions,
/// and for the refusal arm the same store behind a reader that drops them, which is what a document or
/// key-value store returns.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionRecoveryPositionShould
{
	private const string AggregateType = "RecoveryPositionItem";
	private const string AggregateId = "item-1";

	/// <summary>LIVENESS: a store that reports positions is recovered, and the row ends at the last position.</summary>
	[Fact]
	public async Task AdvanceTheRowToTheHighestFoldedPositionWhenTheStoreReportsPositions()
	{
		await using var provider = Compose(dropPositions: false);
		var appended = await AppendTwoAsync(provider);

		await provider.GetRequiredService<IProjectionRecovery>()
			.ReapplyAsync<CountView>(AggregateId, AggregateType, CancellationToken.None);

		var (view, position) = await ReadRowAsync(provider);
		view.ShouldNotBeNull().Count.ShouldBe(2);
		position.ExpectedPositionOrNull.ShouldBe(
			appended.LastEventPosition,
			"recovery writes the highest position it folded, so the live processor can advance the row afterwards");
	}

	/// <summary>SAFETY: a store that reports no position is refused before anything is written.</summary>
	[Fact]
	public async Task RefuseBeforeWritingWhenTheStoreReportsNoPosition()
	{
		await using var provider = Compose(dropPositions: true);
		_ = await AppendTwoAsync(provider);

		var thrown = await Should.ThrowAsync<InvalidOperationException>(() => provider
			.GetRequiredService<IProjectionRecovery>()
			.ReapplyAsync<CountView>(AggregateId, AggregateType, CancellationToken.None));

		thrown.Message.ShouldContain(nameof(PositionDroppingEventStore), Case.Sensitive, "the message names the store");
		thrown.Message.ShouldContain("reports no global position", Case.Sensitive);

		var (view, _) = await ReadRowAsync(provider);
		view.ShouldBeNull("recovery must not write a row it cannot number: the live processor could never advance it");
	}

	/// <summary>
	/// SAFETY. An aggregate with no events is left alone, which is what keeps the numbered path below from
	/// ever meeting a fold it cannot number.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This arm pins a PRECONDITION rather than a feature, and the precondition is load-bearing twice
	/// over. Recovery over a positioned store writes the highest position it folded; an aggregate with no
	/// events folds nothing, so there is no position to write. Returning early is the only honest answer —
	/// the row may legitimately hold another aggregate's contribution through the override hatch, so
	/// replacing it with the initial state would destroy a fold this call never examined.
	/// </para>
	/// <para>
	/// Together with <see cref="RefuseBeforeWritingWhenTheStoreReportsNoPosition"/> it establishes that a
	/// positioned store always reaches the write with a number: either nothing was examined and we
	/// returned here, or something was and the replay refused unless every examined event carried a
	/// position. RED when the early return is removed: the empty fold then reaches the write and the row
	/// is replaced by initial state, or the numbered write refuses a fold it cannot place.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task WriteNothingWhenTheAggregateHasNoEvents()
	{
		await using var provider = Compose(dropPositions: false);

		// A row another writer positioned, which this recovery call must not touch.
		var store = provider.GetRequiredService<IProjectionStore<CountView>>();
		var positioned = (IPositionedProjectionStore<CountView>)store.GetService(typeof(IPositionedProjectionStore<CountView>))!;
		var seeded = await positioned.UpsertAtPositionAsync(
			AggregateId, new CountView { Count = 7 }, expectedPosition: null, newPosition: 42, CancellationToken.None);
		seeded.Outcome.ShouldBe(ProjectionAdvanceOutcome.Applied);

		await provider.GetRequiredService<IProjectionRecovery>()
			.ReapplyAsync<CountView>(AggregateId, AggregateType, CancellationToken.None);

		var (view, position) = await ReadRowAsync(provider);
		view.ShouldNotBeNull().Count.ShouldBe(
			7, "an aggregate with no events has nothing to contribute, so the stored fold must survive untouched");
		position.ExpectedPositionOrNull.ShouldBe(
			42, "the row must keep the position its writer established, or the next batch cannot advance it");
	}

	private static async Task<AppendResult> AppendTwoAsync(ServiceProvider provider)
	{
		var store = provider.GetRequiredService<InMemoryEventStore>();
		var appended = await store.AppendAsync(
			AggregateId, AggregateType, [new Counted(), new Counted()], -1, CancellationToken.None);
		appended.Success.ShouldBeTrue();
		appended.LastEventPosition.ShouldNotBeNull("the in-memory store allocates positions");
		return appended;
	}

	private static async Task<(CountView? View, ProjectionPosition Position)> ReadRowAsync(IServiceProvider provider)
	{
		var store = provider.GetRequiredService<IProjectionStore<CountView>>();
		var positioned = (IPositionedProjectionStore<CountView>)store.GetService(typeof(IPositionedProjectionStore<CountView>))!;
		return await positioned.GetWithPositionAsync(AggregateId, CancellationToken.None);
	}

	private static ServiceProvider Compose(bool dropPositions)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<CountView>();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(Counted));
			_ = es.AddProjection<CountView>(p => p.Async().When<Counted>((view, _) => view.Count++));
		}));
		if (dropPositions)
		{
			_ = services.AddKeyedSingleton<IEventStore>("default", (sp, _) =>
				new PositionDroppingEventStore(sp.GetRequiredService<InMemoryEventStore>()));
		}

		var provider = services.BuildServiceProvider();
		_ = provider.ValidateStartupGates();
		return provider;
	}

	[MessageName("Tests.RecoveryPosition.Counted")]
	internal sealed record Counted : DomainEvent;

	internal sealed class CountView
	{
		public int Count { get; set; }
	}

	/// <summary>Reads like a store with no global order: every event comes back without a position.</summary>
	private sealed class PositionDroppingEventStore(IEventStore inner) : IEventStore
	{
		public object? GetService(Type serviceType) => inner.GetService(serviceType);

		public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			Drop(await inner.LoadAsync(aggregateId, aggregateType, cancellationToken).ConfigureAwait(false));

		public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			Drop(await inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken).ConfigureAwait(false));

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events, long expectedVersion,
			CancellationToken cancellationToken) =>
			inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken);

		private static List<StoredEvent> Drop(IReadOnlyList<StoredEvent> events) =>
			[.. events.Select(e => e with { GlobalPosition = null })];
	}
}
