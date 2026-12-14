// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Net;
using k8s.Models;
namespace Excalibur.LeaderElection.Tests.Kubernetes;

/// <summary>
/// The two REFUSAL outcomes of a Kubernetes health report, which nothing else asserts.
/// </summary>
/// <remarks>
/// <para>
/// Kubernetes is the only provider that can produce all three members: health lives in the Lease's
/// annotations, so writing it needs ownership proof and a competing follower genuinely cannot publish.
/// Both arms below are about what the CALLER LEARNS -- a caller that reads the fleet to decide whether to
/// drain must not read "declined" as "recorded", and the outcome is the only thing that tells it apart.
/// </para>
/// <para>
/// Non-vacuity. Both arms go RED when the refusal branch returns <c>Applied</c>, and the two
/// discriminate from EACH OTHER: swapping the branch's two members (<c>run is null ? NotLeader :
/// NotParticipating</c>) reddens both, so neither arm is satisfied by the other's state. Every type
/// stays present under both mutants -- they break the behaviour, not the shape.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
[Trait("Pattern", "Regression")]
public sealed class KubernetesHealthRefusalShould
{
	/// <summary>
	/// A participating candidate that lost the race is told its health was NOT published.
	/// </summary>
	[Fact]
	public async Task ReportNotLeaderWhenAParticipatingCandidateDoesNotHoldTheLease()
	{
		await using var f = new KubeTenureFixture();
		var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		// Every ownership write conflicts, so the run exists and never acquires a proof -- participating,
		// not the leader. This is the only state in which NotLeader is reachable.
		f.Replace = (_, _) => Task.FromException<V1Lease>(KubeTenureFixture.Status(HttpStatusCode.Conflict));
		f.Sut.AcquisitionFailed += (_, _) => failed.TrySetResult();
		await f.Sut.StartAsync(CancellationToken.None);
		await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		f.Sut.IsLeader.ShouldBeFalse("the arm needs a follower, not a leader");

		var outcome = await f.Sut.UpdateHealthAsync(true, null, CancellationToken.None)
			.WaitAsync(TimeSpan.FromSeconds(5));

		outcome.ShouldBe(HealthUpdateOutcome.NotLeader,
			"a running candidate without ownership proof cannot write the Lease, and must say so");
		var observable = await f.Sut.GetCandidateHealthAsync(CancellationToken.None)
			.WaitAsync(TimeSpan.FromSeconds(5));
		observable.ShouldNotContain(candidate => candidate.CandidateId == f.Sut.CandidateId,
			"the refusal must be honest: nothing was published, so the caller cannot observe its own health");
	}

	/// <summary>
	/// A candidate that never started is told it is not participating, not that it was published.
	/// </summary>
	[Fact]
	public async Task ReportNotParticipatingWhenTheCandidateIsNotRunning()
	{
		await using var f = new KubeTenureFixture();

		var outcome = await f.Sut.UpdateHealthAsync(true, null, CancellationToken.None)
			.WaitAsync(TimeSpan.FromSeconds(5));

		outcome.ShouldBe(HealthUpdateOutcome.NotParticipating,
			"there is no election to publish health against, which is not the same as not leading");
		f.Calls.ShouldBe(0, "a non-participating candidate must not reach the API server at all");
	}
}
