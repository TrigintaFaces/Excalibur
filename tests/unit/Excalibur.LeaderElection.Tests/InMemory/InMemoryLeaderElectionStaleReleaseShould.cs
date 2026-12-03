// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.LeaderElection.Tests.InMemory;

/// <summary>
/// Binds the <i>liveness</i> half of release: a candidate that relinquishes must actually free the
/// resource, and the next candidate must be told it leads.
/// </summary>
/// <remarks>
/// <para>
/// The invariant this provider maintains is <b>a published tenure is the record</b>: for every candidate,
/// a non-null published tenure implies the resource's record is that same object — so at most one
/// candidate believes it leads. There is no lease expiry and no grace window here, so nothing downstream
/// would ever correct a violation; it is absorbing.
/// </para>
/// <para>
/// Exactly three things preserve it, and changing any one of them reopens the hazard: the acquisition is
/// a <b>conditional insert the loser fails</b>; the publish is <b>guarded by a read of the record inside
/// the same critical section</b>; and the release <b>removes the record and clears the belief in one
/// critical section</b>. The compare-and-remove in the release is a structural guard rather than a defence
/// against an interleaving — it is what keeps the invariant true even if the belief-clearing stops sharing
/// that critical section.
/// </para>
/// <para>
/// <b>This file previously described a reachable hazard here and hunted it 200,000 times per arm. The
/// hazard was not reachable.</b> Because the belief is cleared in the same critical section that removes
/// the record, two releases by one candidate serialize and the second returns before reaching the removal
/// at all — so the "second release removes a successor's record" scenario cannot occur, and a key-only
/// removal is <i>equivalent</i> to the compare-and-remove in every reachable state. No iteration count
/// could have found it. The safety property is now bound where it can actually be observed, at the
/// shared-store boundary, by
/// <c>InMemoryExactOwnershipShould.NeverRemoveASuccessorsRecordWhenAPublishedIncumbentFinallyReleases</c>,
/// which constructs the forbidden state by hand and goes red on that mutant in milliseconds.
/// </para>
/// <para>
/// What remains here is liveness, and it is not decoration: a release predicate can be tightened until it
/// never releases at all, which satisfies every safety assertion about this seam while wedging leadership
/// shut forever. These four arms are what fail in that case.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InMemoryLeaderElectionStaleReleaseShould
{
	private const string Resource = "stale-release-resource";

	// -------------------------------------------------------------------------------------------------
	// TWO SAFETY ARMS WERE REMOVED FROM HERE, and what they were is worth more than what they asserted.
	//
	// They looped a release race 200,000 times each, hunting the interleaving the class summary used to
	// describe: an outgoing leader's second release removing a successor's record. Both were measured and
	// both were vacuous, at both ends:
	//
	//   COST. At 2,000 iterations the pair ran over seven minutes without completing on a dev machine;
	//   the sibling file records the same workload at ~30s locally and 443s on the CI runner. Against a
	//   5-minute per-test blame budget, 200,000 is roughly twelve hours for one arm -- so these never
	//   completed in CI. They were blame-killed, which is a FALSE GREEN at assembly level (a blame kill
	//   is not a test failure, so the assembly still printed "Failed: 0") and it took the four liveness
	//   arms below down with it.
	//
	//   DISCRIMINATION. Replacing the release's compare-and-remove with a key-only removal -- the exact
	//   defect they existed to catch -- left them GREEN at a count that completes. The mutant was not
	//   merely missed; it is EQUIVALENT in every reachable state, because the release clears the
	//   candidate's belief inside the same critical section that removes the record. Two releases by one
	//   candidate therefore serialize, and the second returns before reaching the removal. The scenario
	//   was unreachable, so no iteration count could ever have found it.
	//
	//   Their verdict could not discriminate anything either: `believesItLeads && !IsLeader` reads a flag
	//   set on the notification worker thread that the arms never drained, so the left conjunct was
	//   usually false whatever the resource state was.
	//
	// The property is now bound deterministically, in milliseconds, by
	// InMemoryExactOwnershipShould.NeverRemoveASuccessorsRecordWhenAPublishedIncumbentFinallyReleases --
	// which has to MANUFACTURE the state at the shared-store boundary precisely because production cannot
	// reach it, and which goes RED on the key-only mutant in 2ms.
	// -------------------------------------------------------------------------------------------------

	// -------------------------------------------------------------------------------------------------
	// Liveness: a release must still release. A predicate tightened until it never removes anything
	// satisfies every safety arm above while wedging leadership shut forever.
	// -------------------------------------------------------------------------------------------------

	[Fact]
	public async Task HandLeadershipToTheNextCandidate_WhenTheLeaderStops()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var leader = Candidate("A", state);
		await using var successor = Candidate("B", state);

		await leader.StartAsync(CancellationToken.None);
		await successor.StartAsync(CancellationToken.None);
		leader.IsLeader.ShouldBeTrue();
		successor.IsLeader.ShouldBeFalse();

		await leader.StopAsync(CancellationToken.None);
		leader.IsLeader.ShouldBeFalse("stopping must actually relinquish the resource");

		// The successor's next acquisition attempt must find the resource free.
		await Candidate("B2", state).StartAsync(CancellationToken.None);
		state.ShouldHaveALeader();
	}

	[Fact]
	public async Task HandLeadershipToTheNextCandidate_WhenTheLeaderIsDisposed()
	{
		var state = new InMemoryLeaderElectionSharedState();
		var leader = Candidate("A", state);
		await leader.StartAsync(CancellationToken.None);
		leader.IsLeader.ShouldBeTrue();

		leader.Dispose();

		await using var successor = Candidate("B", state);
		await successor.StartAsync(CancellationToken.None);
		successor.IsLeader.ShouldBeTrue("disposing must actually relinquish the resource");
	}

	[Fact]
	public async Task RelinquishAndAnnounceIt_WhenTheLeaderBecomesUnhealthy()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var leader = Candidate("A", state, stepDownWhenUnhealthy: true);

		var lostLeadership = 0;
		leader.LostLeadership += (_, _) => Interlocked.Increment(ref lostLeadership);

		await leader.StartAsync(CancellationToken.None);
		leader.IsLeader.ShouldBeTrue();

		using var callbackBarrier = new InMemoryCallbackBarrier(leader, relinquished: true);
        await leader.UpdateHealthAsync(isHealthy: false, metadata: null, CancellationToken.None);
        await callbackBarrier.Completion.WaitAsync(TimeSpan.FromSeconds(5));

		leader.IsLeader.ShouldBeFalse("an unhealthy leader configured to step down must relinquish");
		lostLeadership.ShouldBe(1, "the step-down must still announce the loss");

		await using var successor = Candidate("B", state);
		await successor.StartAsync(CancellationToken.None);
		successor.IsLeader.ShouldBeTrue();
	}

	[Fact]
	public async Task LeaveTheIncumbentAlone_WhenANonLeaderStopsAndDisposes()
	{
		var state = new InMemoryLeaderElectionSharedState();
		await using var leader = Candidate("A", state);
		var follower = Candidate("B", state);

		await leader.StartAsync(CancellationToken.None);
		await follower.StartAsync(CancellationToken.None);
		follower.IsLeader.ShouldBeFalse();
        await follower.StopAsync(CancellationToken.None);
		follower.Dispose();

		leader.IsLeader.ShouldBeTrue("a candidate that never led must not evict the incumbent on the way out");
	}

	private static InMemoryLeaderElection Candidate(
		string instanceId,
		InMemoryLeaderElectionSharedState state,
		bool stepDownWhenUnhealthy = false)
	{
		var options = new LeaderElectionOptions
		{
			InstanceId = instanceId,
			StepDownWhenUnhealthy = stepDownWhenUnhealthy,

			// Only explicit acquisition contends, so a violation is attributable to the release race
			// rather than to a background renewal reacquiring behind it.
			RenewInterval = TimeSpan.FromHours(1),
		};

		return new InMemoryLeaderElection(
			Resource,
			Options.Create(options),
			NullLogger<InMemoryLeaderElection>.Instance,
			state);
	}
}

internal static class SharedStateAssertions
{
	public static void ShouldHaveALeader(this InMemoryLeaderElectionSharedState state)
	{
		var probe = new InMemoryLeaderElection(
			"stale-release-resource",
			Options.Create(new LeaderElectionOptions { InstanceId = "probe", RenewInterval = TimeSpan.FromHours(1) }),
			NullLogger<InMemoryLeaderElection>.Instance,
			state);

		using (probe)
		{
			probe.CurrentLeaderId.ShouldNotBeNull("the resource must be held by someone after a successful takeover");
		}
	}
}
