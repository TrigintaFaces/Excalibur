// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Default implementation of <see cref="IMigrationRunner"/>: executes the plans on
/// <see cref="MigrationRunnerOptions.Plans"/> through an <see cref="IEventBatchMigrator"/>.
/// </summary>
public sealed partial class MigrationRunner : IMigrationRunner
{
	private readonly IEventBatchMigrator _migrator;
	private readonly ILogger<MigrationRunner> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="MigrationRunner"/> class.
	/// </summary>
	/// <param name="migrator">The event batch migrator for executing individual plans.</param>
	/// <param name="logger">The logger.</param>
	public MigrationRunner(
		IEventBatchMigrator migrator,
		ILogger<MigrationRunner> logger)
	{
		_migrator = migrator ?? throw new ArgumentNullException(nameof(migrator));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public async Task<EventMigrationResult> RunAsync(
		MigrationRunnerOptions options,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(options);

		var plans = options.Plans.ToArray();
		if (plans.Length == 0)
		{
			throw new InvalidOperationException(
				$"No migration plan was supplied. Add at least one {nameof(MigrationPlan)} to " +
				$"{nameof(MigrationRunnerOptions)}.{nameof(MigrationRunnerOptions.Plans)} before running.");
		}

		RefuseOverlappingPlans(plans);

		LogRunnerStarted(plans.Length, options.DryRun, options.ParallelStreams);

		var migrationOptions = new MigrationOptions
		{
			BatchSize = options.BatchSize,
			DryRun = options.DryRun,
			MaxEvents = options.MaxEvents,
		};

		var results = new MigrationPlanResult[plans.Length];
		var stopped = false;

		// One worker (the default) takes the plans in order, so the same loop serves both modes.
		await Parallel.ForEachAsync(
			Enumerable.Range(0, plans.Length),
			new ParallelOptions { MaxDegreeOfParallelism = options.ParallelStreams, CancellationToken = cancellationToken },
			async (index, token) =>
			{
				var plan = plans[index];
				if (Volatile.Read(ref stopped))
				{
					results[index] = Unwritten(plan, MigrationPlanOutcome.NotRun, error: null);
					return;
				}

				MigrationPlanResult result;
				try
				{
					result = await _migrator.MigrateAsync(plan, migrationOptions, token).ConfigureAwait(false);
				}
				catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
				{
					LogPlanThrew(plan.SourceAggregateId, plan.TargetAggregateId, ex);
					result = Unwritten(plan, MigrationPlanOutcome.Failed, ex.Message);
				}

				results[index] = result;
				// A plan that only reached its per-run limit is not an error and does not hold back the rest.
				if (result.Outcome is MigrationPlanOutcome.Failed or MigrationPlanOutcome.Unknown && !options.ContinueOnError)
				{
					Volatile.Write(ref stopped, true);
				}
			}).ConfigureAwait(false);

		var run = new EventMigrationResult(results, options.DryRun);
		LogRunnerCompleted(run.EventsAppended, run.EventsAlreadyInTarget, run.EventsSkipped);
		return run;
	}

	private static MigrationPlanResult Unwritten(MigrationPlan plan, MigrationPlanOutcome outcome, string? error) =>
		new(plan, outcome, EventsAppended: 0, EventsAlreadyInTarget: 0, EventsSkipped: 0,
			LastSourceVersionRead: -1, TargetVersion: -1, error);

	// Two plans writing one stream would each see the other's events as foreign, and a plan reading a stream
	// another plan is still writing would migrate a moving prefix. Both are refused before anything runs.
	private static void RefuseOverlappingPlans(MigrationPlan[] plans)
	{
		var sources = new HashSet<(string Type, string Id)>();
		foreach (var plan in plans)
		{
			if (plan is null)
			{
				throw new InvalidOperationException(
					$"{nameof(MigrationRunnerOptions)}.{nameof(MigrationRunnerOptions.Plans)} contains a null plan.");
			}

			_ = sources.Add((plan.AggregateType, plan.SourceAggregateId));
		}

		var targets = new HashSet<(string Type, string Id)>();
		foreach (var plan in plans)
		{
			var target = (Type: plan.TargetAggregateType ?? plan.AggregateType, Id: plan.TargetAggregateId);
			if (!targets.Add(target))
			{
				throw new InvalidOperationException(
					$"More than one migration plan writes to the stream '{target.Id}' of aggregate type " +
					$"'{target.Type}'. Each target stream may be written by one plan only.");
			}

			if (sources.Contains(target))
			{
				throw new InvalidOperationException(
					$"The stream '{target.Id}' of aggregate type '{target.Type}' is the target of one migration " +
					"plan and the source of a plan in the same run. Run them separately, in order.");
			}
		}
	}

	[LoggerMessage(EventSourcingEventId.MigrationStarted, LogLevel.Information,
		"Migration runner started: {PlanCount} plans, DryRun={DryRun}, ParallelStreams={ParallelStreams}")]
	private partial void LogRunnerStarted(int planCount, bool dryRun, int parallelStreams);

	[LoggerMessage(EventSourcingEventId.MigrationCompleted, LogLevel.Information,
		"Migration runner completed: {EventsAppended} events appended, {EventsAlreadyInTarget} already in target, {EventsSkipped} skipped")]
	private partial void LogRunnerCompleted(long eventsAppended, long eventsAlreadyInTarget, long eventsSkipped);

	[LoggerMessage(EventSourcingEventId.MigrationFailed, LogLevel.Error,
		"Migration plan from {SourceAggregateId} to {TargetAggregateId} threw")]
	private partial void LogPlanThrew(string sourceAggregateId, string targetAggregateId, Exception ex);
}
