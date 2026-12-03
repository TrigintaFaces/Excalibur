// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// The page loop every position-writing global-stream reader shares. The property under test: the walk's
/// DeliveredThrough covers only positions that are present, within the bound, and applied, filtered or
/// tombstoned, and a gap is reported only when it lies within the bound.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class GlobalStreamPageLoopShould
{
	[Fact]
	public async Task DeliverAWholeContiguousPage()
	{
		var applied = new List<long>();

		var walk = await WalkAsync(0, Page(1, 2, 3), applied);

		applied.ShouldBe([1, 2, 3]);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(3);
		walk.MissingPosition.ShouldBeNull();
		walk.BackOff.ShouldBeFalse();
	}

	[Fact]
	public async Task NotHoldABoundedPageForAGapAboveTheBound()
	{
		// A save's target sits just below an in-flight append: the gap is not this walk's business.
		var applied = new List<long>();

		var walk = await WalkAsync(0, Page(1, 2, 5), applied, through: 2);

		applied.ShouldBe([1, 2]);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(2);
		walk.MissingPosition.ShouldBeNull("a gap above the bound must not hold or refuse a walk that stops at the bound");
	}

	[Fact]
	public async Task CutAPageAtAGapWithinTheBound()
	{
		var applied = new List<long>();

		var walk = await WalkAsync(0, Page(1, 3), applied, through: 3);

		applied.ShouldBe([1]);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(1);
		walk.MissingPosition.ShouldBe(2);
		walk.BackOff.ShouldBeTrue();
	}

	[Fact]
	public async Task HaltBelowAPoisonEventWithoutCoveringIt()
	{
		var applied = new List<long>();

		var walk = await WalkAsync(0, Page(1, 2, 3), applied, poisonAt: 2);

		applied.ShouldBe([1]);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(1);
		walk.Covered.ShouldBe(1);
		walk.PoisonEvent!.GlobalPosition.ShouldBe(2);
		walk.PoisonError.ShouldBeOfType<InvalidOperationException>();
		walk.BackOff.ShouldBeTrue();
	}

	[Fact]
	public async Task CoverATombstoneWithoutApplyingIt()
	{
		var applied = new List<long>();
		var tombstones = new List<long>();

		var walk = await WalkAsync(0, [Event(1), Event(2, ErasedEventMarker.EventType), Event(3)], applied,
			tombstone: e => tombstones.Add(e.GlobalPosition));

		applied.ShouldBe([1, 3]);
		tombstones.ShouldBe([2]);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(3);
	}

	[Fact]
	public async Task PassOverAnExcludedEventBeforeAskingWhetherItIsATombstone()
	{
		var applied = new List<long>();
		var tombstones = new List<long>();

		var walk = await WalkAsync(0, [Event(1), Event(2, ErasedEventMarker.EventType, "Other"), Event(3, aggregateType: "Other")],
			applied, include: e => e.Event.AggregateType == "Agg", tombstone: e => tombstones.Add(e.GlobalPosition));

		applied.ShouldBe([1]);
		tombstones.ShouldBeEmpty();
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(3, "excluded events are passed over and the checkpoint advances through them");
	}

	[Fact]
	public async Task TreatAnApplysOwnCancellationAsAPoisonEvent()
	{
		// The apply's own timeout, not the caller's cancellation: halt and retry, never propagate as shutdown.
		using var timeout = new CancellationTokenSource();
		timeout.Cancel();

		var walk = await GlobalStreamPageLoop.WalkAsync(0, Page(1, 2), "test", null, null, null,
			(stored, _) => stored.GlobalPosition == 2
				? ValueTask.FromException(new TaskCanceledException("timed out", null, timeout.Token))
				: ValueTask.CompletedTask,
			CancellationToken.None);

		walk.PoisonEvent!.GlobalPosition.ShouldBe(2);
		walk.DeliveredThrough!.GlobalPosition.ShouldBe(1);
	}

	[Fact]
	public async Task PropagateTheCallersCancellation()
	{
		using var caller = new CancellationTokenSource();

		_ = await Should.ThrowAsync<OperationCanceledException>(() => GlobalStreamPageLoop.WalkAsync(0, Page(1, 2), "test",
			null, null, null, (_, token) =>
			{
				caller.Cancel();
				token.ThrowIfCancellationRequested();
				return ValueTask.CompletedTask;
			}, caller.Token).AsTask());
	}

	[Fact]
	public async Task RefuseAnUnorderedPageBeforeApplyingAnything()
	{
		var applied = new List<long>();

		_ = await Should.ThrowAsync<InvalidOperationException>(() => WalkAsync(0, Page(1, 1, 2), applied).AsTask());

		applied.ShouldBeEmpty();
	}

	private static ValueTask<GlobalStreamPageWalk> WalkAsync(
		long position,
		IReadOnlyList<PositionedEvent> page,
		List<long> applied,
		long? through = null,
		long? poisonAt = null,
		Func<PositionedEvent, bool>? include = null,
		Action<PositionedEvent>? tombstone = null) =>
		GlobalStreamPageLoop.WalkAsync(position, page, "test", through, include, tombstone, (stored, _) =>
		{
			if (stored.GlobalPosition == poisonAt)
			{
				throw new InvalidOperationException("poison");
			}

			applied.Add(stored.GlobalPosition);
			return ValueTask.CompletedTask;
		}, CancellationToken.None);

	private static PositionedEvent[] Page(params long[] positions) => [.. positions.Select(p => Event(p))];

	private static PositionedEvent Event(long position, string eventType = "Evt", string aggregateType = "Agg") =>
		new(position, new StoredEvent($"e-{position}", "a-1", aggregateType, eventType, [1], null, position, DateTimeOffset.UnixEpoch)
		{
			GlobalPosition = position,
		});
}
