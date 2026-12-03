// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using static Excalibur.EventSourcing.Tests.Core.Migration.MigrationTestStore;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

/// <summary>
/// The migration runner over the real migrator and a real in-memory event store.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class MigrationRunnerShould
{
	private static MigrationRunner Runner(IEventStore store) =>
		new(Migrator(store), NullLogger<MigrationRunner>.Instance);

	private static MigrationRunnerOptions Options(params MigrationPlan[] plans)
	{
		var options = new MigrationRunnerOptions();
		foreach (var plan in plans)
		{
			options.Plans.Add(plan);
		}

		return options;
	}

	[Fact]
	public async Task RefuseToRunWithNoPlanAndNameWhereToPutOne()
	{
		var error = await Should.ThrowAsync<InvalidOperationException>(() =>
			Runner(Create()).RunAsync(new MigrationRunnerOptions(), CancellationToken.None));

		error.Message.ShouldContain("MigrationRunnerOptions.Plans");
	}

	[Fact]
	public async Task ExecuteThePlansOnItsOptionsAndReportEachWithTheSums()
	{
		var store = Create();
		await SeedAsync(store, "a", 3);
		await SeedAsync(store, "b", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "a2", EventFilter: e => e.Version != 0),
			new MigrationPlan(AggregateType, "b", "b2"));
		options.BatchSize = 1;

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.IsDryRun.ShouldBeFalse();
		run.Plans.Select(p => p.Outcome).ShouldBe([MigrationPlanOutcome.Completed, MigrationPlanOutcome.Completed]);
		run.Plans.Select(p => p.Plan).ShouldBe(options.Plans);
		run.EventsAppended.ShouldBe(4);
		run.EventsSkipped.ShouldBe(1);
		(await LoadAsync(store, "a2")).Count.ShouldBe(2);
		await ShouldBeTheMigratedCopyAsync(store, "b", "b2", 2);

		var again = await Runner(store).RunAsync(options, CancellationToken.None);
		again.EventsAppended.ShouldBe(0);
		again.EventsAlreadyInTarget.ShouldBe(4);
	}

	[Fact]
	public async Task HandItsOwnSettingsToTheMigrator()
	{
		var store = Create();
		await SeedAsync(store, "a", 5);
		var inner = new InterceptingEventStore(store);
		var options = Options(new MigrationPlan(AggregateType, "a", "a2"));
		options.DryRun = true;

		var dry = await Runner(inner).RunAsync(options, CancellationToken.None);

		dry.IsDryRun.ShouldBeTrue();
		dry.EventsAppended.ShouldBe(0);
		inner.AppendCalls.ShouldBe(0);
		(await LoadAsync(store, "a2")).ShouldBeEmpty();

		options.DryRun = false;
		options.BatchSize = 2;
		options.MaxEvents = 3;
		var cut = await Runner(inner).RunAsync(options, CancellationToken.None);

		cut.Plans.ShouldHaveSingleItem().Outcome.ShouldBe(MigrationPlanOutcome.Truncated);
		cut.EventsAppended.ShouldBe(3);
		inner.AppendCalls.ShouldBe(2, "three events in batches of two is two appends");
	}

	[Fact]
	public async Task RefuseTwoPlansWithTheSameTargetBeforeWritingAnything()
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		await SeedAsync(store, "b", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "merged"),
			new MigrationPlan("Other", "b", "merged", TargetAggregateType: AggregateType));

		var error = await Should.ThrowAsync<InvalidOperationException>(() =>
			Runner(store).RunAsync(options, CancellationToken.None));

		error.Message.ShouldContain("merged");
		(await LoadAsync(store, "merged")).ShouldBeEmpty();
	}

	[Fact]
	public async Task AllowTheSameTargetIdentifierUnderDifferentAggregateTypes()
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "copy"),
			new MigrationPlan(AggregateType, "a", "copy", TargetAggregateType: "Archive"));

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.EventsAppended.ShouldBe(4);
	}

	[Fact]
	public async Task RefuseATargetThatIsAnotherPlansSourceBeforeWritingAnything()
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "b"),
			new MigrationPlan(AggregateType, "b", "c"));

		var error = await Should.ThrowAsync<InvalidOperationException>(() =>
			Runner(store).RunAsync(options, CancellationToken.None));

		error.Message.ShouldContain("'b'");
		(await LoadAsync(store, "b")).ShouldBeEmpty();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task TurnAPlansExceptionIntoThatPlansFailedResult(bool continueOnError)
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		await SeedAsync(store, "b", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "a2", TransformFunc: _ => throw new FormatException("cannot shape this")),
			new MigrationPlan(AggregateType, "b", "b2"));
		options.ContinueOnError = continueOnError;

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.Plans[0].Outcome.ShouldBe(MigrationPlanOutcome.Failed);
		run.Plans[0].Error.ShouldBe("cannot shape this");
		run.Plans[0].EventsAppended.ShouldBe(0);
		(await LoadAsync(store, "a2")).ShouldBeEmpty();
		if (continueOnError)
		{
			run.Plans[1].Outcome.ShouldBe(MigrationPlanOutcome.Completed);
			(await LoadAsync(store, "b2")).Count.ShouldBe(2);
		}
		else
		{
			run.Plans[1].Outcome.ShouldBe(MigrationPlanOutcome.NotRun);
			run.Plans[1].Plan.ShouldBe(options.Plans[1]);
			(await LoadAsync(store, "b2")).ShouldBeEmpty();
		}
	}

	[Fact]
	public async Task NotStartLaterPlansAfterOneThatStoppedWithoutThrowing()
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		await SeedAsync(store, "a2", 1);
		await SeedAsync(store, "b", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "a2"),
			new MigrationPlan(AggregateType, "b", "b2"));

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.Plans.Select(p => p.Outcome).ShouldBe([MigrationPlanOutcome.Failed, MigrationPlanOutcome.NotRun]);
		(await LoadAsync(store, "b2")).ShouldBeEmpty();
	}

	// A plan that reached its per-run limit did nothing wrong, so it must not hold back the plans after it.
	// Mutant: stop later plans on any outcome other than Completed -> the second plan reports NotRun.
	[Fact]
	public async Task StartLaterPlansAfterOneThatOnlyReachedItsLimit()
	{
		var store = Create();
		await SeedAsync(store, "a", 5);
		await SeedAsync(store, "b", 2);
		var options = Options(
			new MigrationPlan(AggregateType, "a", "a2"),
			new MigrationPlan(AggregateType, "b", "b2"));
		options.MaxEvents = 3;

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.Plans.Select(p => p.Outcome).ShouldBe([MigrationPlanOutcome.Truncated, MigrationPlanOutcome.Completed]);
		run.EventsRemaining.ShouldBe(2);
		(await LoadAsync(store, "b2")).Count.ShouldBe(2);
	}

	[Fact]
	public async Task StillThrowWhenCancelled()
	{
		var store = Create();
		await SeedAsync(store, "a", 2);
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();

		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			Runner(store).RunAsync(Options(new MigrationPlan(AggregateType, "a", "a2")), cancelled.Token));
	}

	[Fact]
	public async Task RunPlansInParallelAndKeepTheResultsInPlanOrder()
	{
		var store = Create();
		var options = new MigrationRunnerOptions { ParallelStreams = 4 };
		for (var i = 0; i < 8; i++)
		{
			await SeedAsync(store, $"s{i}", i + 1);
			options.Plans.Add(new MigrationPlan(AggregateType, $"s{i}", $"t{i}"));
		}

		var run = await Runner(store).RunAsync(options, CancellationToken.None);

		run.Plans.Select(p => p.Plan).ShouldBe(options.Plans);
		run.Plans.Select(p => p.EventsAppended).ShouldBe([1, 2, 3, 4, 5, 6, 7, 8]);
		run.Plans.ShouldAllBe(p => p.Outcome == MigrationPlanOutcome.Completed);
	}

	[Fact]
	public async Task ResolveFromTheContainerAndRunThePlansConfiguredThere()
	{
		var store = Create();
		await SeedAsync(store, "a", 3);
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IEventStore>(store);
		_ = services.AddEventSourcingMigration(o => o.Plans.Add(new MigrationPlan(AggregateType, "a", "a2")));
		await using var provider = services.BuildServiceProvider(validateScopes: true);

		var run = await provider.GetRequiredService<IMigrationRunner>().RunAsync(
			provider.GetRequiredService<IOptions<MigrationRunnerOptions>>().Value, CancellationToken.None);

		run.EventsAppended.ShouldBe(3);
		await ShouldBeTheMigratedCopyAsync(store, "a", "a2", 3);
	}
}
