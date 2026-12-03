// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.LeaderElection.Tests.InMemory;

/// <summary>
/// Binds the lifecycle half of mutual exclusion: <b>a candidate holds the resource only while it is
/// running.</b> A candidate that has stopped must not be left holding it, whatever it was doing at the
/// moment it stopped.
/// </summary>
/// <remarks>
/// <para>
/// Every acquisition in this provider is a <c>TryAdd</c> into a process-local dictionary, reached from
/// two callers that can both be racing a shutdown: the start path, because a host may start and stop
/// concurrently, and the lease-renewal callback, because a callback already dispatched to the thread
/// pool keeps running after the timer is disarmed. An entry check cannot establish the invariant -- the
/// state can go stopped between the check and the add.
/// </para>
/// <para>
/// The interleaving, with the re-check absent: the renewal callback (or the start path) reads that it
/// is neither leader nor unhealthy and is about to acquire; the shutdown then runs to completion -- it
/// marks the candidate stopped, disarms the timer, finds nothing to release because the candidate did
/// not yet hold anything, and deregisters the candidate; the pending add then succeeds. The resource is
/// now held by a candidate that has stopped and deregistered. Disposal does not correct it: disposal
/// stops first, and a second stop returns immediately without releasing. This provider has no lease
/// expiry, so nothing ever reclaims the resource and every other candidate fails forever.
/// </para>
/// <para>
/// The add and the lifecycle read are adjacent with no interposition point, so the safety arms drive
/// the window by contention rather than by ordering, and report a rate. See the liveness arms -- a
/// guard tightened until it released every acquisition would satisfy the safety arms here and hand the
/// resource away from a perfectly healthy leader on its next renewal tick.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InMemoryLeaderElectionStoppedAcquireShould
{
	private const string Resource = "stopped-acquire-resource";
	private const string RacingCandidate = "racing-candidate";
	// 250, for the same measured reason as RenewalRaceIterations below -- and this constant is why that
	// comment was not enough. It was left at 200_000 four lines above a nineteen-line diagnosis of exactly
	// this cost, by the author of that diagnosis, so the right analysis sat adjacent to an unfixed
	// instance of what it described. Two sibling constants in InMemoryLeaderElectionStaleReleaseShould
	// were the same, and 200_000 is ~100x the count already measured at 443s on the CI runner: roughly
	// twelve hours for one arm against a five-minute blame budget. These never completed. A blame kill is
	// not a test failure, so the assembly still printed "Failed: 0" -- a false green that also took every
	// other arm in the file down with it.
	//
	// THE TRADE, STATED BECAUSE IT IS NOT THE SAME TRADE AS THE SIBLING'S. For the stale-release arms the
	// reduction cost nothing, because a review established that their target state was unreachable and a
	// key-only removal was equivalent -- they were retired and the property is now bound deterministically
	// in InMemoryExactOwnershipShould. THIS arm's property is different and is NOT known to be
	// unreachable: it guards a stopped candidate still holding the resource, and what prevents that is the
	// acquisition re-reading its own lifecycle state after the insert. Nobody has measured this arm's
	// per-iteration probability of catching that interleaving, so the honest statement is that reducing
	// the count makes it finish without establishing what it can still detect. It is retained rather than
	// retired for exactly that reason, and a deterministic arm for it is owed.
	private const int RaceIterations = 250;

	// 250, not 2,000, and the number comes from a measurement rather than taste.
	//
	// Each iteration starts two candidates, waits for the contender's 1ms renewal timer to tick, races
	// two shutdowns through a Barrier, and disposes both -- so its cost is real thread-pool scheduling,
	// not arithmetic. At 2,000 iterations that is ~30s on a Windows dev machine and 443s on the macOS
	// CI runner, a ~14x slowdown on this workload. The per-test hang budget is 5 minutes, so the arm
	// tripped blame, produced a hangdump and failed the run -- while every assembly still printed
	// "Failed: 0", because a blame kill is not a test failure. That combination is why it took a
	// start-vs-report census to find.
	//
	// 250 lands at ~4s locally and ~55s on that runner, which is a 5x margin under the budget rather
	// than a 1.4x overrun.
	//
	// THE TRADE, STATED BECAUSE IT IS REAL: this is a race hunt, so detection power is proportional to
	// iterations, and 250 is an 8x reduction. It is not a judgement that 250 suffices -- nobody has
	// measured the per-iteration probability of catching the interleaving. A soak lane that runs the
	// full 2,000 (or more) is owed; until it exists this arm is weaker than it was, and a reader should
	// know that from here rather than infer it from the constant.
	private const int RenewalRaceIterations = 250;

	[Fact]
	public async Task NeverLeaveAStoppedCandidateHoldingTheResource_WhenStartRacesStop()
	{
		var violations = new List<int>();

		for (var iteration = 0; iteration < RaceIterations; iteration++)
		{
			if (await RunStartStopRaceAsync())
			{
				violations.Add(iteration);
			}
		}

		violations.ShouldBeEmpty(
			$"the resource was left held by a stopped candidate on {violations.Count} of {RaceIterations} "
			+ "iterations: the acquisition landed after the shutdown had already run its release, and this "
			+ "provider has no expiry, so no candidate can ever take the resource again");
	}

	[Fact]
	public async Task NeverLeaveAStoppedCandidateHoldingTheResource_WhenTheRenewalTickRacesStop()
	{
		var violations = new List<int>();

		for (var iteration = 0; iteration < RenewalRaceIterations; iteration++)
		{
			if (await RunRenewalStopRaceAsync())
			{
				violations.Add(iteration);
			}
		}

		violations.ShouldBeEmpty(
			$"the resource was left held by a stopped candidate on {violations.Count} of "
			+ $"{RenewalRaceIterations} iterations: a lease-renewal callback already dispatched to the "
			+ "thread pool acquired after the shutdown had run, and disarming a timer does not recall a "
			+ "callback already in flight");
	}

	// -------------------------------------------------------------------------------------------------
	// Liveness: the guard must refuse only an acquisition by a candidate that has stopped. A guard that
	// released unconditionally, or that read the lifecycle state wrongly, would satisfy every safety arm
	// above while leaving the resource permanently unheld -- the same outage from the other side.
	// -------------------------------------------------------------------------------------------------

	[Fact]
	public async Task StillAcquire_WhenACandidateSimplyStarts()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var candidate = NewCandidate("A", state);

		await candidate.StartAsync(CancellationToken.None);

		candidate.IsLeader.ShouldBeTrue("a running candidate must be able to take a free resource");
	}

	[Fact]
	public async Task StillHoldTheResourceAcrossRenewalTicks_WhenTheCandidateIsRunning()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var candidate = NewCandidate("A", state, renewInterval: TimeSpan.FromMilliseconds(1));

		await candidate.StartAsync(CancellationToken.None);
		candidate.IsLeader.ShouldBeTrue();

		// Long enough for many renewal callbacks to run against a live candidate.
		await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

		candidate.IsLeader.ShouldBeTrue(
			"a running leader must keep the resource across renewals; the lifecycle guard applies to an "
			+ "acquisition by a stopped candidate, never to a live tenure");
	}

	[Fact]
	public async Task StillAcquire_WhenACandidateStandsAgainAfterStopping()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var candidate = NewCandidate("A", state);

		await candidate.StartAsync(CancellationToken.None);
		await candidate.StopAsync(CancellationToken.None);
		candidate.IsLeader.ShouldBeFalse();

		await candidate.StartAsync(CancellationToken.None);

		candidate.IsLeader.ShouldBeTrue("stopping must not permanently bar a candidate from standing again");
	}

	[Fact]
	public async Task StillHandTheResourceOn_WhenTheStoppedCandidateIsReplaced()
	{
		var state = new InMemoryLeaderElectionSharedState();
		var outgoing = NewCandidate("A", state);

		await outgoing.StartAsync(CancellationToken.None);
		await outgoing.StopAsync(CancellationToken.None);
		await outgoing.DisposeAsync();

		await using var successor = NewCandidate("B", state);
		await successor.StartAsync(CancellationToken.None);

		successor.IsLeader.ShouldBeTrue("a stopped candidate must leave the resource free for the next one");
	}

	// -------------------------------------------------------------------------------------------------

	/// <summary>
	/// Races one candidate start against its own stop, then asks whether the resource is still held by
	/// that candidate once every documented cleanup path has run.
	/// </summary>
	/// <remarks>
	/// Disposal is the last word on cleanup, so the probe runs after it. That is also where the defect
	/// becomes permanent rather than transient: disposal stops first, and a stop that finds the candidate
	/// already stopped returns without releasing, so a tenure begun after the shutdown survives its own
	/// dispose.
	/// </remarks>
    private static async Task<bool> RunStartStopRaceAsync()
    {
        var state = new InMemoryLeaderElectionSharedState();
        var candidate = NewCandidate(RacingCandidate, state);
        try
        {
            using var barrier = new Barrier(2);
            var starting = Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await candidate.StartAsync(CancellationToken.None);
            });
            var stopping = Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await candidate.StopAsync(CancellationToken.None);
            });
            await stopping;
            var startOutcome = await Record.ExceptionAsync(() => starting);
            if (startOutcome is not null)
            {
                var cancellation = startOutcome.ShouldBeAssignableTo<OperationCanceledException>("the joined Stop may cancel its own admitted startup");
                cancellation.CancellationToken.CanBeCanceled.ShouldBeTrue();
                cancellation.CancellationToken.IsCancellationRequested.ShouldBeTrue();
            }
        }
        finally
        {
            await candidate.DisposeAsync();
            await candidate.NotificationsCompleted;
        }
        // The start-line barrier permits a valid Stop-before-Start restart. Preserve the original
        // final-cleanup oracle rather than claiming an unproven earlier-generation admission order.
        return HoldsResource(state, RacingCandidate);
    }

	/// <summary>
	/// Races a lease-renewal tick against a stop. The contender is kept off the resource while its timer
	/// runs, so its callbacks take the acquisition branch rather than the already-leader branch, and the
	/// resource is freed at the same instant the contender is stopped.
	/// </summary>
	private static async Task<bool> RunRenewalStopRaceAsync()
	{
		var state = new InMemoryLeaderElectionSharedState();
		var incumbent = NewCandidate("incumbent", state);
		var contender = NewCandidate(RacingCandidate, state, renewInterval: TimeSpan.FromMilliseconds(1));

		await incumbent.StartAsync(CancellationToken.None);
		await contender.StartAsync(CancellationToken.None);

		// The contender is now retrying on its renewal timer, taking the acquisition branch each tick.
		await Task.Delay(TimeSpan.FromMilliseconds(5), TestContext.Current.CancellationToken);

		using (var barrier = new Barrier(2))
		{
			var freeing = Task.Run(async () =>
			{
				barrier.SignalAndWait();
				await incumbent.StopAsync(CancellationToken.None);
			});

			var stopping = Task.Run(async () =>
			{
				barrier.SignalAndWait();
				await contender.StopAsync(CancellationToken.None);
			});

			await Task.WhenAll(freeing, stopping);
		}

		await contender.DisposeAsync();
		await incumbent.DisposeAsync();

		return HoldsResource(state, RacingCandidate);
	}

	/// <summary>
	/// Reports whether the named candidate still holds the resource, read through the same public surface
	/// a consumer would read it through.
	/// </summary>
	private static bool HoldsResource(InMemoryLeaderElectionSharedState state, string candidateId)
	{
		using var probe = NewCandidate("probe", state);
		return string.Equals(probe.CurrentLeaderId, candidateId, StringComparison.Ordinal);
	}

	private static InMemoryLeaderElection NewCandidate(
		string instanceId,
		InMemoryLeaderElectionSharedState state,
		TimeSpan? renewInterval = null)
	{
		var options = new LeaderElectionOptions
		{
			InstanceId = instanceId,

			// An hour by default, so only explicit start and stop contend and a violation is attributable
			// to the lifecycle race rather than to a background renewal reacquiring behind it.
			RenewInterval = renewInterval ?? TimeSpan.FromHours(1),
		};

		return new InMemoryLeaderElection(
			Resource,
			Options.Create(options),
			NullLogger<InMemoryLeaderElection>.Instance,
			state);
	}
}
