// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Subscriptions;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Health;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Health;

/// <summary>
/// The projection health check: how far behind the read models are, and whether applying has failed.
/// </summary>
/// <remarks>
/// <para>
/// <b>These arms drive the lag READ MODEL, not a field.</b> The earlier version of this suite assigned
/// <c>ProjectionHealthState.AsyncLag</c> directly and asserted the resulting status — three green arms
/// over a field that <b>no production host ever assigned</b>. The check therefore reported healthy at
/// every lag, including a host that had stopped entirely, and the suite could not see it because the
/// suite was the only thing writing the value.
/// </para>
/// <para>
/// That is the failure this file now exists to prevent, so the fake below is a lag <i>source</i> — the
/// seam the check really consults — and no arm writes a progress figure the production code would have
/// to publish for itself.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ProjectionHealthCheckShould
{
	private const string Subscription = "AsyncProjectionProcessingHost";

	// A cursor is addressed by the pair, so an arm about one cursor still has to name its projection.
	// Lag is reported per subscription, so which projection it is does not matter here -- only that the
	// pair is the key.
	private const string ProjectionKey = "Proj.A";

	private readonly ProjectionHealthState _state = new();
    private GlobalStreamGapTracker? _gapTracker;
    private void RecordGap()
    {
        _gapTracker ??= _state.CreateGlobalStreamGapTracker();
        _gapTracker.Observe(_gapTracker.CaptureGeneration(), 49, 49, 50);
    }

    [Fact]
    public async Task ReportIncompleteInventoryWhenGapTrackingCapacityIsExceeded()
    {
        var tracker = _state.CreateGlobalStreamGapTracker();
        for (var index = 1; index <= GlobalStreamGapTracker.Capacity + 1; index++)
        {
            tracker.Observe(tracker.CaptureGeneration(), index * 2 - 1, index * 2 - 1, index * 2);
        }
        tracker.Observe(tracker.CaptureGeneration(), 0, 5000, null);
        var result = await Create(lag: 0, gapWindow: TimeSpan.FromDays(1))
            .CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Description.ShouldContain("inventory is incomplete");
    }

	[Fact]
	public async Task ReportHealthyWhenNothingIsBehindAndNothingHasFailed()
	{
		var check = Create(lag: 0);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
		result.Description.ShouldContain("operating normally");
	}

	[Fact]
	public async Task ReportUnhealthyWhenASubscriptionIsFurtherBehindThanTheThreshold()
	{
		// THE ARM THAT MATTERS, and the one the previous suite only appeared to cover. A host that has
		// stopped -- crashed, shut down with its process, an IIS app pool idled out, standing by for a
		// leadership it will never be granted -- emits no exception and no log line. Growing distance
		// between the head and the checkpoint is the only evidence that exists.
		var check = Create(lag: 1500, head: 1500, checkpoint: 0);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
		result.Description.ShouldContain("1500");
		result.Description.ShouldContain(
			Subscription, customMessage: "the verdict must name WHICH subscription stopped advancing");
	}

	[Fact]
	public async Task ReportDegradedBetweenTheTwoThresholds()
	{
		var check = Create(lag: 500);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
	}

	[Fact]
	public async Task ReportDegradedWhenNoLagReadModelIsRegisteredAtAll()
	{
		// Registering projections without enabling projection processing leaves nothing applying them.
		// Healthy here is how that host looks identical to a fully caught-up one -- which is the defect
		// this whole area has been carrying, so the absence must be visible rather than benign.
		var check = new ProjectionHealthCheck(_state, Options.Create(new ProjectionHealthCheckOptions()), lag: null);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
		result.Description.ShouldContain("EnableProjectionProcessing");
	}

	[Fact]
	public async Task ReportDegradedWhenLagCannotBeMeasured()
	{
		// A provider with no global-stream head gives nothing to subtract a checkpoint from. Unknown is
		// not the same as zero, and reporting healthy would assert a measurement nobody took.
		var check = new ProjectionHealthCheck(
			_state,
			Options.Create(new ProjectionHealthCheckOptions()),
			new StubLagReadModel(new ProjectionLagReport(ProjectionLagAvailability.NoHeadSource, [])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
		result.Description.ShouldContain("cannot be measured");
	}

	[Fact]
	public async Task ReportDegradedAfterAnApplyError()
	{
		_state.RecordInlineError("OrderSummary");

		var check = Create(lag: 0, errorWindow: TimeSpan.FromMinutes(5));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
		result.Description.ShouldContain("OrderSummary");
	}

	/// <summary>
	/// The degraded description must name CONTENTION as a cause, not only an apply error.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This signal carries two causes and the state cannot distinguish them: a handler that threw, and a
	/// reader repeatedly losing the checkpoint race to another instance. The health check's own comment
	/// has always listed a contested checkpoint among the cases it covers, while its message said only
	/// "apply error" -- so an operator whose reader was in a standoff was sent to hunt a failing handler
	/// that does not exist, and would have found nothing wrong with any handler.
	/// </para>
	/// <para>
	/// That wording became actively misleading rather than merely narrow once a repeatedly-superseded
	/// reader started recording here. This arm pins the operator-facing guidance, which is the part of a
	/// health message that does the work: it has to say where to look.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NameContentionAsAPossibleCause_NotOnlyAnApplyError()
	{
		_state.RecordInlineError("OrderSummary");

		var check = Create(lag: 0, errorWindow: TimeSpan.FromMinutes(5));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);

		_ = result.Description.ShouldNotBeNull();

		result.Description.ShouldContain(
			"checkpoint race",
			Case.Insensitive,
			"the message must name contention, because a reader repeatedly superseded records through this "
			+ "same signal and an operator told only 'apply error' looks for the wrong fault.");

		result.Description.ShouldContain(
			"second writer",
			Case.Insensitive,
			"and it must say where to look. A health message that names a symptom without naming the next "
			+ "action costs the reader the same investigation every time.");
	}

	[Fact]
	public async Task ReportHealthyOnceAnApplyErrorHasAgedOutOfItsWindow()
	{
		_state.RecordInlineError("OrderSummary");

		var check = Create(lag: 0, errorWindow: TimeSpan.Zero);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	[Fact]
	public async Task PreferTheWorstStateWhenAStalledSubscriptionAlsoHasARecentError()
	{
		// A recent error used to return Degraded before lag was even looked at, so a read model a hundred
		// thousand events behind reported the smaller problem. The error is a visible fault the host
		// retries; unbounded lag means nothing is advancing at all.
		_state.RecordInlineError("OrderSummary");

		var check = Create(lag: 1500, errorWindow: TimeSpan.FromMinutes(5));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
	}

	[Fact]
	public async Task JudgeByTheFurthestBehindSubscriptionRatherThanTheAverage()
	{
		// One stalled projection is a fault even when every other subscription is current. An average
		// over four healthy streams and one dead one reports healthy.
		var check = new ProjectionHealthCheck(
			_state,
			Options.Create(new ProjectionHealthCheckOptions
			{
				UnhealthyLagThreshold = 1000,
				DegradedLagThreshold = 100,
			}),
			new StubLagReadModel(new ProjectionLagReport(
				ProjectionLagAvailability.Measured,
				[
					new ProjectionLag("current-a", 900, 900, 0),
					new ProjectionLag("current-b", 900, 900, 0),
					new ProjectionLag("stalled", 0, 5000, 5000),
					new ProjectionLag("current-c", 900, 900, 0),
				])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
		result.Description.ShouldContain("stalled");
	}

	[Fact]
	public async Task ReportUnhealthyWhenHaltedEvenWithNoLagAndNoRecentError()
	{
		// THE HOLE THE LAG FIX LEFT OPEN. A host halted on a poison event does not advance, so on a quiet
		// stream -- a dev box, a low-traffic subscription -- it sits about one event from the head. Lag is
		// below every threshold, the apply error ages out of its window after five minutes, and the host
		// is frozen forever. Both of the other signals report healthy here; only a latch does not.
		_state.RecordHalt(Subscription);

		var check = Create(lag: 1, errorWindow: TimeSpan.Zero);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
		result.Description.ShouldContain("stopped advancing");
		result.Description.ShouldContain(Subscription);
	}

	[Fact]
	public async Task ReportHealthyOnceTheHaltedSubscriptionAppliesCleanlyAgain()
	{
		// LIVENESS, and the arm that stops the latch becoming a one-way trip. A latch that can never be
		// cleared satisfies the arm above perfectly and poisons the health endpoint for the process
		// lifetime, so the clearing path has to be asserted too -- and it must be PROGRESS that clears
		// it, which is what RecordApplied represents.
		_state.RecordHalt(Subscription);
		_state.RecordApplied(Subscription, 42);

		var check = Create(lag: 0);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	[Fact]
	public async Task NotClearAHaltBecauseADIFFERENTSubscriptionMadeProgress()
	{
		// Progress on one subscription says nothing about another. Clearing on any apply at all would let
		// a busy subscription mask a frozen one -- the furthest-behind problem again, in the latch.
		_state.RecordHalt(Subscription);
		_state.RecordApplied("some-other-subscription", 42);

		var check = Create(lag: 0);

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
	}

	[Fact]
	public void ThrowOnNullConstructorArguments()
	{
		var opts = Options.Create(new ProjectionHealthCheckOptions());

		_ = Should.Throw<ArgumentNullException>(() => new ProjectionHealthCheck(null!, opts));
		_ = Should.Throw<ArgumentNullException>(() => new ProjectionHealthCheck(_state, null!));
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task ReportHealthyAfterACleanFirstBatchBeforeItsCheckpointIsWritten()
	{
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var head = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => head.GetHeadPositionAsync(A<CancellationToken>._)).Returns(10L);
		_state.RecordApplied(Subscription, 10);
		var check = new ProjectionHealthCheck(_state, Options.Create(new ProjectionHealthCheckOptions()),
			new ProjectionLagReadModel(checkpoints, head, expectedSubscription: Subscription));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
		(await checkpoints.GetCheckpointAsync(
			Subscription, ProjectionKey, TestContext.Current.CancellationToken)).ShouldBeNull();
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task NotTreatAnotherSubscriptionsApplyAsEvidenceTheExpectedOneStarted()
	{
		_state.RecordApplied("other", 10);
		var check = new ProjectionHealthCheck(_state, Options.Create(new ProjectionHealthCheckOptions()),
			new StubLagReadModel(new ProjectionLagReport(ProjectionLagAvailability.Measured,
				[new ProjectionLag(Subscription, null, 10, 10)])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
		result.Description.ShouldContain("no progress at all");
	}

	[Theory]
	[InlineData(10, 2000)]
	[InlineData(2000, 10)]
	[Trait("Pattern", "Regression")]
	public async Task UseTheGreaterOfDurableAndLocalProgress(long checkpoint, long applied)
	{
		_state.RecordApplied(Subscription, applied);
		var check = new ProjectionHealthCheck(_state,
			Options.Create(new ProjectionHealthCheckOptions { UnhealthyLagThreshold = 1000 }),
			new StubLagReadModel(new ProjectionLagReport(ProjectionLagAvailability.Measured,
				[new ProjectionLag(Subscription, checkpoint, 2000, 2000 - checkpoint)])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task ReportUnhealthyWhenTheHeadOutrunsAStaleAppliedMark()
	{
		_state.RecordApplied(Subscription, 10);
		var check = new ProjectionHealthCheck(_state,
			Options.Create(new ProjectionHealthCheckOptions { UnhealthyLagThreshold = 1000 }),
			new StubLagReadModel(new ProjectionLagReport(ProjectionLagAvailability.Measured,
				[new ProjectionLag(Subscription, null, 2000, 2000)])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
		result.Description.ShouldContain("1990");
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task NotLetAShortNeverStartedSubscriptionMaskAnUnhealthyOne()
	{
		var check = new ProjectionHealthCheck(_state,
			Options.Create(new ProjectionHealthCheckOptions { UnhealthyLagThreshold = 1000 }),
			new StubLagReadModel(new ProjectionLagReport(ProjectionLagAvailability.Measured,
				[
					new ProjectionLag("never-started", null, 10, 10),
					new ProjectionLag("stalled", 0, 2000, 2000),
				])));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Unhealthy);
		result.Description.ShouldContain("stalled");
	}

	private ProjectionHealthCheck Create(long lag, long? head = null, long? checkpoint = null, TimeSpan? errorWindow = null, TimeSpan? gapWindow = null)
	{
		var headPosition = head ?? lag;
		var checkpointPosition = checkpoint ?? (headPosition - lag);

		var options = new ProjectionHealthCheckOptions
		{
			UnhealthyLagThreshold = 1000,
			DegradedLagThreshold = 100,
		};

		if (errorWindow is { } window)
		{
			options.InlineErrorWindow = window;
		}

		if (gapWindow is { } gap)
		{
			options.GlobalStreamGapWindow = gap;
		}

		return new ProjectionHealthCheck(
			_state,
			Options.Create(options),
			new StubLagReadModel(new ProjectionLagReport(
				ProjectionLagAvailability.Measured,
				[new ProjectionLag(Subscription, checkpointPosition, headPosition, lag)])));
	}

	private sealed class StubLagReadModel(ProjectionLagReport report) : IProjectionLagReadModel
	{
		public ValueTask<ProjectionLagReport> GetLagAsync(CancellationToken cancellationToken) =>
			new(report);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task NotReportHealthyForAConfiguredSubscriptionThatHasNeverRun()
	{
		// THE AUDIT'S CASE, and it composes the REAL read model against an empty checkpoint store
		// rather than handing the check an already-measured lag. That substitution is why the arms in
		// this file could not see it: the defect is in what the read model FINDS, not in how the check
		// interprets what it is given.
		//
		// Enumeration returns only subscriptions that have recorded progress, so a configured
		// projection with a 100,000-event backlog and no first run contributed no entry at all -- and
		// an empty entry list is exactly what "nothing is behind" looks like.
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var head = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => head.GetHeadPositionAsync(A<CancellationToken>._)).Returns(100_000L);

		var check = new ProjectionHealthCheck(
			_state,
			Options.Create(new ProjectionHealthCheckOptions()),
			new ProjectionLagReadModel(checkpoints, head, expectedSubscription: Subscription));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldNotBe(
			HealthStatus.Healthy,
			customMessage: "a subscription holding no checkpoint has applied nothing; healthy asserts the opposite");
		result.Description.ShouldContain("no progress at all");
		result.Description.ShouldContain(Subscription);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task NotReportHealthyForANeverStartedSubscriptionEvenOnAShortStream()
	{
		// The same condition BELOW every threshold. A never-started subscription on a stream of ten
		// events trails by ten, which is under the degraded threshold of 100 -- so a lag number alone
		// still reports healthy. Whether it is running at all is a different question from how far it
		// trails, which is why the check tests the missing checkpoint directly.
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		var head = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => head.GetHeadPositionAsync(A<CancellationToken>._)).Returns(10L);

		var check = new ProjectionHealthCheck(
			_state,
			Options.Create(new ProjectionHealthCheckOptions { DegradedLagThreshold = 100, UnhealthyLagThreshold = 1000 }),
			new ProjectionLagReadModel(checkpoints, head, expectedSubscription: Subscription));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldNotBe(HealthStatus.Healthy);
	}

	[Fact]
	public async Task ReportHealthyOnceTheSubscriptionHasRecordedProgressAndIsCaughtUp()
	{
		// LIVENESS, and the arm that stops the two above being satisfied by a check that never reports
		// healthy. A subscription that HAS a checkpoint at the head is the good case and must pass.
		var checkpoints = new InMemorySubscriptionCheckpointStore();
		_ = await checkpoints.AdvanceBoundCheckpointAsync(
			Subscription, ProjectionKey, null, 10, TestContext.Current.CancellationToken).ConfigureAwait(false);

		var head = A.Fake<IGlobalStreamQuery>();
		A.CallTo(() => head.GetHeadPositionAsync(A<CancellationToken>._)).Returns(10L);

		var check = new ProjectionHealthCheck(
			_state,
			Options.Create(new ProjectionHealthCheckOptions()),
			new ProjectionLagReadModel(checkpoints, head, expectedSubscription: Subscription));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	/// <summary>
	/// A contiguity gap that has outlasted its window degrades health.
	/// </summary>
	/// <remarks>
	/// The condition the subsystem had none of. A read that stops at a gap returns a shorter list, which
	/// is indistinguishable from "no new events" to every caller, so a subscriber stalled behind a
	/// permanently missing position reported IDLE rather than stalled. Lag cannot substitute: a stalled
	/// reader does not advance, so on a quiet stream it sits near the head with a lag below any
	/// threshold while never applying anything again.
	/// RED-detecting mutant: delete the gap branch from CheckHealthAsync, or read the recorded instant
	/// as recency (elapsed &lt; window) instead of persistence (elapsed &gt; window) -- the inversion
	/// reports a gap present for days as healthy, which is the exact invisibility this closes.
	/// </remarks>
	[Fact]
	public async Task ReportDegradedWhenAGlobalStreamGapOutlastsItsWindow()
	{
		RecordGap();

		// A negative window makes "has it lasted longer than this" true without depending on elapsed wall
		// time. The arm is about the CHECK's comparison, not about how fast the clock moves.
		var check = Create(lag: 0, gapWindow: TimeSpan.FromMilliseconds(-1));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		result.Status.ShouldBe(HealthStatus.Degraded);
		result.Description.ShouldContain(
			"contiguity gap",
			Case.Sensitive,
			"an operator reading this must learn WHICH condition fired; a bare Degraded sends them to "
			+ "check lag, which is the one measurement that looks fine on a stalled reader.");
	}

	/// <summary>
	/// LIVENESS: a gap inside its window does not degrade.
	/// </summary>
	/// <remarks>
	/// A single gap is the healthy signature of an append that was in flight when the read ran -- the
	/// position exists, the read stops short of it, the next read passes through. Reporting that would
	/// degrade every busy deployment and train an operator to ignore the signal, which is the same
	/// failure as warning on a routine event. Without this arm the arm above is satisfied by a condition
	/// that fires on the first gap.
	/// </remarks>
	[Fact]
	public async Task NotDegradeOnAGapThatHasNotOutlastedItsWindow()
	{
		RecordGap();

		var check = Create(lag: 0, gapWindow: TimeSpan.FromHours(1));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		(result.Description ?? string.Empty).ShouldNotContain(
			"contiguity gap",
			Case.Sensitive,
			"the gap is seconds old and the window is an hour, so this deployment is behaving normally. "
			+ "A concurrent append must not look like a fault.");
	}

	/// <summary>
	/// LIVENESS: a contiguous read clears the condition.
	/// </summary>
	/// <remarks>
	/// The clear is the half that would be forgotten, and without it the condition latches on the first
	/// gap and never recovers -- so a deployment that had one in-flight append an hour ago reports
	/// degraded forever. RED-detecting mutant: prevent GlobalStreamGapTracker.Observe from removing
	/// an observation covered by the validated contiguous prefix.
	/// </remarks>
	[Fact]
	public async Task NotDegradeOnceAContiguousReadHasClearedTheGap()
	{
		RecordGap();
		_gapTracker!.Observe(_gapTracker.CaptureGeneration(), 49, 50, null);

		var check = Create(lag: 0, gapWindow: TimeSpan.FromMilliseconds(-1));

		var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

		(result.Description ?? string.Empty).ShouldNotContain(
			"contiguity gap",
			Case.Sensitive,
			"the gap cleared, so there is nothing to report however permissive the window. A condition "
			+ "that survives its own clear reports every healthy host as stalled.");
	}

	/// <summary>
	/// The recorded instant is when the gap was FIRST seen, so the window measures persistence.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is what makes the window mean anything. Re-stamping on every poll would keep the instant
	/// within one polling interval of now, so a gap present for days would never appear to have lasted
	/// longer than a single poll -- and the condition above could never fire. RED-detecting mutant:
	/// replace first-seen preservation in GlobalStreamGapTracker.Observe with a fresh timestamp on every poll.
	/// </para>
	/// <para>
	/// The spin is bounded by clock granularity rather than a fixed delay, and it is what makes the
	/// assertion non-vacuous: without waiting for the clock to advance, two records would produce the
	/// same instant whether or not first-seen-wins holds.
	/// </para>
	/// </remarks>
	[Fact]
	public void KeepTheFirstGapInstantWhenAGapIsObservedAgain()
	{
		RecordGap();
		var firstSeen = _state.GlobalStreamGapSince;

		firstSeen.ShouldNotBeNull("precondition: the first observation must record something.");

		var before = DateTimeOffset.UtcNow;
		while (DateTimeOffset.UtcNow == before)
		{
			// Wait for the clock to tick so a second record COULD store a different instant.
		}

		RecordGap();

		_state.GlobalStreamGapSince.ShouldBe(
			firstSeen,
			"the stored instant must be the start of the run, not its most recent observation. A gap that "
			+ "re-stamps every poll can never be shown to have persisted.");
	}
}
