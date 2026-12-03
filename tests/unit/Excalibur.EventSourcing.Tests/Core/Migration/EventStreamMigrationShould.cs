// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;

using static Excalibur.EventSourcing.Tests.Core.Migration.MigrationTestStore;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

/// <summary>
/// The event-stream migrator against a real in-memory event store. The target is always a prefix of the
/// plan's output, a reported count never exceeds what an append confirmed, and running the same plan again
/// after any interruption completes the copy.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventStreamMigrationShould
{
	private static readonly MigrationPlan Plan = new(AggregateType, "order-1", "order-2");

	[Fact]
	public async Task MigrateAStreamWhoseAggregateTypeIsNotItsIdentifier()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 3);

		var result = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(3);
		result.LastSourceVersionRead.ShouldBe(2);
		result.TargetVersion.ShouldBe(2);
		result.Error.ShouldBeNull();
		await ShouldBeTheMigratedCopyAsync(store, "order-1", "order-2", 3);
	}

	[Fact]
	public async Task MigrateIntoADifferentAggregateTypeUnderTheSameIdentifier()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 2);
		var plan = new MigrationPlan(AggregateType, "order-1", "order-1", TargetAggregateType: "OrderV2");

		var result = await Migrator(store).MigrateAsync(plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		(await LoadAsync(store, "order-1", "OrderV2")).Count.ShouldBe(2);
		(await LoadAsync(store, "order-1")).Count.ShouldBe(2);
	}

	[Fact]
	public async Task AppendEveryBatchWhenTheStreamSpansSeveral()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 5);

		var result = await Migrator(store).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(5);
		result.TargetVersion.ShouldBe(4);
		await ShouldBeTheMigratedCopyAsync(store, "order-1", "order-2", 5);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StopAndReportOnlyConfirmedEventsWhenAnAppendIsRefused(bool asConcurrencyConflict)
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 6);
		var store = new InterceptingEventStore(inner)
		{
			OnAppend = (call, real) => call != 2
				? real()
				: new(asConcurrencyConflict
					? AppendResult.CreateConcurrencyConflict(1, 7)
					: AppendResult.CreateFailure("the disk is full")),
		};

		var result = await Migrator(store).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		result.EventsAppended.ShouldBe(2);
		result.TargetVersion.ShouldBe(1);
		result.Error.ShouldNotBeNullOrWhiteSpace();
		store.AppendCalls.ShouldBe(2, "nothing may be appended after the first append that was not confirmed");
		await ShouldBeTheMigratedCopyAsync(inner, "order-1", "order-2", 2);
	}

	[Fact]
	public async Task StopWithALowerBoundCountWhenAnAppendOutcomeIsUnknownAndCompleteOnTheNextRun()
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 6);
		var store = new InterceptingEventStore(inner)
		{
			// The lost acknowledgement: the batch is written and the caller is told nothing certain.
			OnAppend = async (call, real) =>
			{
				var written = await real();
				return call == 2 ? AppendResult.CreateUnknown("the connection dropped") : written;
			},
		};

		var result = await Migrator(store).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Unknown);
		result.EventsAppended.ShouldBe(2, "only the confirmed batch is counted; the unconfirmed one makes it a lower bound");
		result.Error.ShouldContain("the connection dropped");
		store.AppendCalls.ShouldBe(2);

		var resumed = await Migrator(inner).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		resumed.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		resumed.EventsAlreadyInTarget.ShouldBe(4);
		resumed.EventsAppended.ShouldBe(2);
		await ShouldBeTheMigratedCopyAsync(inner, "order-1", "order-2", 6);
	}

	[Fact]
	public async Task GiveEachMigratedEventANewIdentifierSoTheCopyIsAcceptedBesideItsSource()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 2);

		var result = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		var source = await LoadAsync(store, "order-1");
		var target = await LoadAsync(store, "order-2");
		target.Count.ShouldBe(2);
		target.Select(e => e.EventId).ShouldNotContain(id => source.Any(s => s.EventId == id));
		// Computed outside this code base from the documented field encoding.
		target[0].EventId.ShouldBe("d040f70039f90e94ebcc63b8f4f644a2314ea907e6bce0745ef793643ee8e341");
	}

	[Fact]
	public void DeriveDifferentIdentifiersWhenAFieldBoundaryMoves()
	{
		var one = EventBatchMigrator.DeriveTargetEventId("ab", "c", 0, "e", "t", "x");
		var other = EventBatchMigrator.DeriveTargetEventId("a", "bc", 0, "e", "t", "x");

		one.ShouldNotBe(other);
		one.ShouldBe(EventBatchMigrator.DeriveTargetEventId("ab", "c", 0, "e", "t", "x"));
		one.ShouldNotBe(EventBatchMigrator.DeriveTargetEventId("ab", "c", 1, "e", "t", "x"));
		one.ShouldMatch("^[0-9a-f]{64}$");
	}

	[Fact]
	public async Task FailThePlanBeforeWritingWhenASourceEventHasNoPayload()
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 5);
		var store = new InterceptingEventStore(inner)
		{
			OnLoad = events => events.Select(e => e.Version == 3 ? e with { EventData = null } : e).ToList(),
		};

		var result = await Migrator(store).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		result.EventsAppended.ShouldBe(0);
		result.Error.ShouldNotBeNull().ShouldContain("3");
		store.AppendCalls.ShouldBe(0);
		(await LoadAsync(inner, "order-2")).ShouldBeEmpty();
	}

	[Fact]
	public async Task MigrateTheRestWhenTheFilterExcludesTheEventWithNoPayload()
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 5);
		var store = new InterceptingEventStore(inner)
		{
			OnLoad = events => events.Select(e =>
				e.AggregateId == "order-1" && e.Version == 3 ? e with { EventData = null } : e).ToList(),
		};
		var plan = Plan with { EventFilter = e => e.EventData is not null };

		var result = await Migrator(store).MigrateAsync(plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(4);
		result.EventsSkipped.ShouldBe(1);
		(await LoadAsync(inner, "order-2")).Count.ShouldBe(4);
	}

	[Fact]
	public async Task ReportTruncatedWhenMaxEventsCutsTheRunShortAndResumeFromThere()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 5);
		var options = new MigrationOptions { BatchSize = 2, MaxEvents = 3 };

		var first = await Migrator(store).MigrateAsync(Plan, options, CancellationToken.None);

		first.Outcome.ShouldBe(MigrationPlanOutcome.Truncated);
		first.EventsAppended.ShouldBe(3);
		first.EventsRemaining.ShouldBe(2, "a truncated run says how much is left");
		await ShouldBeTheMigratedCopyAsync(store, "order-1", "order-2", 3);

		var second = await Migrator(store).MigrateAsync(Plan, options, CancellationToken.None);

		second.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		second.EventsAlreadyInTarget.ShouldBe(3);
		second.EventsAppended.ShouldBe(2);
		second.EventsRemaining.ShouldBe(0);
		await ShouldBeTheMigratedCopyAsync(store, "order-1", "order-2", 5);
	}

	[Fact]
	public async Task ReportCompletedWhenMaxEventsIsExactlyWhatRemained()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 3);

		var result = await Migrator(store).MigrateAsync(
			Plan, new MigrationOptions { MaxEvents = 3 }, CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(3);
	}

	[Fact]
	public async Task CompleteTheCopyWhenRunAgainAfterACrashBetweenBatches()
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 6);
		var crashing = new InterceptingEventStore(inner)
		{
			OnAppend = (call, real) => call == 3 ? throw new IOException("the process lost its store") : real(),
		};

		var interrupted = await Migrator(crashing).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 2 }, CancellationToken.None);

		interrupted.Outcome.ShouldBe(MigrationPlanOutcome.Unknown, "an append that threw may or may not have been written");
		interrupted.EventsAppended.ShouldBe(4);
		await ShouldBeTheMigratedCopyAsync(inner, "order-1", "order-2", 4);

		// A different batch size on the way back: resume depends on the target, not on batch boundaries.
		var resumed = await Migrator(inner).MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 5 }, CancellationToken.None);

		resumed.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		resumed.EventsAlreadyInTarget.ShouldBe(4);
		resumed.EventsAppended.ShouldBe(2);
		resumed.TargetVersion.ShouldBe(5);
		await ShouldBeTheMigratedCopyAsync(inner, "order-1", "order-2", 6);
	}

	[Fact]
	public async Task ReportNothingAppendedWhenTheCopyIsAlreadyComplete()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 3);
		_ = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		var again = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		again.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		again.EventsAppended.ShouldBe(0);
		again.EventsAlreadyInTarget.ShouldBe(3);
		again.TargetVersion.ShouldBe(2);
		(await LoadAsync(store, "order-2")).Count.ShouldBe(3);
	}

	[Theory]
	[InlineData("data")]
	[InlineData("metadata")]
	[InlineData("type")]
	public async Task RefuseToResumeWhenTheTransformNoLongerProducesWhatTheTargetHolds(string changed)
	{
		var store = Create();
		await SeedAsync(store, "order-1", 4);
		var first = await Migrator(store).MigrateAsync(
			Plan with { TransformFunc = e => e }, new MigrationOptions { MaxEvents = 2 }, CancellationToken.None);
		first.Outcome.ShouldBe(MigrationPlanOutcome.Truncated);
		var before = await LoadAsync(store, "order-2");

		var changedPlan = Plan with
		{
			TransformFunc = e => changed switch
			{
				"data" => e with { EventData = [.. e.EventData!, 0xFF] },
				"metadata" => e with { Metadata = [.. e.Metadata!, 0xFF] },
				_ => e with { EventType = "Test.Renamed" },
			},
		};
		var result = await Migrator(store).MigrateAsync(changedPlan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		result.EventsAppended.ShouldBe(0);
		result.Error.ShouldNotBeNullOrWhiteSpace();
		before.Count.ShouldBe(2);
		await ShouldBeTheMigratedCopyAsync(store, "order-1", "order-2", 2);
	}

	[Fact]
	public async Task RefuseATargetThatHoldsAnEventThePlanDidNotProduce()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 3);
		await SeedAsync(store, "order-2", 1);

		var result = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		result.EventsAppended.ShouldBe(0);
		result.Error.ShouldNotBeNullOrWhiteSpace();
		(await LoadAsync(store, "order-2")).ShouldHaveSingleItem().EventId.ShouldBe("order-2-evt-0");
	}

	[Fact]
	public async Task RefuseATargetThatIsLongerThanThePlansOutput()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 3);
		_ = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		var shorter = Plan with { EventFilter = e => e.Version < 2 };
		var result = await Migrator(store).MigrateAsync(shorter, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		result.EventsAppended.ShouldBe(0);
		(await LoadAsync(store, "order-2")).Count.ShouldBe(3);
	}

	[Fact]
	public async Task WriteNothingInADryRunAndStillVerifyTheTarget()
	{
		var inner = Create();
		await SeedAsync(inner, "order-1", 3);
		var store = new InterceptingEventStore(inner);
		var options = new MigrationOptions { DryRun = true };

		var clean = await Migrator(store).MigrateAsync(Plan with { EventFilter = e => e.Version != 1 }, options, CancellationToken.None);

		clean.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		clean.EventsAppended.ShouldBe(0);
		clean.EventsRemaining.ShouldBe(2, "a dry run reports what a real run would append");
		clean.EventsSkipped.ShouldBe(1);
		clean.LastSourceVersionRead.ShouldBe(2);
		store.AppendCalls.ShouldBe(0);
		(await LoadAsync(inner, "order-2")).ShouldBeEmpty();

		await SeedAsync(inner, "order-2", 1);
		var blocked = await Migrator(store).MigrateAsync(Plan, options, CancellationToken.None);

		blocked.Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		blocked.EventsRemaining.ShouldBeNull("a target that failed verification has no meaningful remainder");
		store.AppendCalls.ShouldBe(0);
	}

	[Fact]
	public async Task ApplyTheTransformAndIgnoreTheIdentityItReturns()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 2);
		var plan = Plan with
		{
			TransformFunc = e => e with
			{
				EventId = "chosen-by-the-transform",
				AggregateId = "elsewhere",
				Version = 99,
				EventType = "Test.HappenedV2",
				EventData = [7, 7],
			},
		};

		var result = await Migrator(store).MigrateAsync(plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		var target = await LoadAsync(store, "order-2");
		target.Count.ShouldBe(2);
		target[1].Version.ShouldBe(1);
		target[1].EventType.ShouldBe("Test.HappenedV2");
		target[1].EventData.ShouldBe(new byte[] { 7, 7 });
		target[1].EventId.ShouldBe(EventBatchMigrator.DeriveTargetEventId(
			AggregateType, "order-1", 1, "order-1-evt-1", AggregateType, "order-2"));
		(await LoadAsync(store, "elsewhere")).ShouldBeEmpty();
	}

	[Fact]
	public async Task RefuseAPlanWhoseSourceAndTargetAreTheSameStream()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 2);
		var migrator = Migrator(store);

		_ = await Should.ThrowAsync<ArgumentException>(() => migrator.MigrateAsync(
			new MigrationPlan(AggregateType, "order-1", "order-1"), new MigrationOptions(), CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => migrator.MigrateAsync(
			new MigrationPlan(AggregateType, "order-1", "order-1", AggregateType), new MigrationOptions(), CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => migrator.MigrateAsync(
			new MigrationPlan(AggregateType, "order-1", " "), new MigrationOptions(), CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(() => migrator.MigrateAsync(
			Plan, new MigrationOptions { BatchSize = 0 }, CancellationToken.None));
		(await LoadAsync(store, "order-1")).Count.ShouldBe(2);
	}

	[Fact]
	public async Task CompleteWithNothingToDoWhenTheSourceIsEmpty()
	{
		var store = Create();

		var result = await Migrator(store).MigrateAsync(Plan, new MigrationOptions(), CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(0);
		result.LastSourceVersionRead.ShouldBe(-1);
		result.TargetVersion.ShouldBe(-1);
	}

	[Fact]
	public async Task ThrowWhenCancelled()
	{
		var store = Create();
		await SeedAsync(store, "order-1", 2);
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();

		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			Migrator(store).MigrateAsync(Plan, new MigrationOptions(), cancelled.Token));
	}
}
