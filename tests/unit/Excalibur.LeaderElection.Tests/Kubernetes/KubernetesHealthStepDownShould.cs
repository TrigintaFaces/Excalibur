// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using k8s.Models;
namespace Excalibur.LeaderElection.Tests.Kubernetes;

[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
[Trait("Pattern", "Regression")]
public sealed class KubernetesHealthStepDownShould
{
    [Fact]
    public async Task ReleaseLeadershipAfterAnUnhealthyUpdateWithoutReenteringTheHeldLeaseSemaphore()
    {
        await using var f = new KubeTenureFixture();
        await f.StartAsync();
        var acquired = f.Sut.CurrentLeadership;
        acquired.ShouldNotBeNull();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Replace = (lease, _) =>
        {
            if (lease.Spec.HolderIdentity is null) { release.TrySetResult(); }
            return Task.FromResult(f.Persist(lease));
        };
        await f.Sut.UpdateHealthAsync(false, new Dictionary<string, string> { ["reason"] = "test" }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        await f.LostSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Sut.CurrentLeadership.ShouldBeNull();
        f.Lost.ShouldBe(1);
        f.Snapshot().Spec.HolderIdentity.ShouldBeNull();
        await f.Sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        f.Lost.ShouldBe(1);
    }

    /// <summary>
    /// The SAFETY half: an unhealthy candidate stays out of the election rather than retaking the lease
    /// it just released.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sibling arm above asserts only the RELEASE, and then stops the election immediately -- which
    /// suppresses the retry that this arm is about. Releasing leadership and then competing again two
    /// seconds later is not a weaker form of stepping down; the candidate resumes running the leader-only
    /// work its operator just declared it unfit for, and the only external symptom is a flapping lease.
    /// </para>
    /// <para>
    /// The fixture state is the discriminating one and that is deliberate: the lease RECORD EXISTS, with
    /// its transition count already advanced by a real tenure, and no holder. An arm starting from an
    /// absent lease could not tell the suspended candidate from the unsuspended one, because neither
    /// acquires anything on the first pass.
    /// </para>
    /// <para>
    /// It waits for the retry timer three times before asserting, so a suspended candidate is
    /// distinguished from a wedged one: the loop is demonstrably iterating and declining to compete.
    /// </para>
    /// <para>
    /// The mutant that reddens this arm: drop the health term from the loop-top gate in
    /// <c>RunActorAsync</c>. Re-run it before trusting this paragraph.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task NotRetakeTheLeaseWhileTheCandidateRemainsUnhealthy()
    {
        await using var f = new KubeTenureFixture();
        await f.StartAsync();
        f.Sut.CurrentLeadership.ShouldNotBeNull();

        await f.Sut.UpdateHealthAsync(false, metadata: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await f.LostSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var writesAfterStepDown = f.OwnershipWrites;

        // The retirement tail re-arms its retry against the tenure's own start timestamp, so its due is
        // the REMAINDER of the interval and never exactly two seconds. Flushing it is what lets the outer
        // loop reach the health gate, whose own retry starts from zero elapsed and so is due at exactly
        // the retry interval -- making a 2s-exact timer the signature of a loop that iterated and declined
        // to compete. A candidate that reacquires instead never arms one.
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        await f.Clock.WaitForDueAsync(TimeSpan.FromSeconds(2), 1);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Clock.WaitForDueAsync(TimeSpan.FromSeconds(2), 2);

        f.Acquired.ShouldBe(1);
        f.Sut.CurrentLeadership.ShouldBeNull();
        f.Sut.IsLeader.ShouldBeFalse();
        f.OwnershipWrites.ShouldBe(writesAfterStepDown);
        f.Snapshot().Spec.HolderIdentity.ShouldBeNull();
    }

    /// <summary>
    /// The LIVENESS half: the suspension ends at the next healthy report, and the candidate competes again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this arm a fix that suspends PERMANENTLY satisfies the safety half and ships a candidate
    /// that can never lead again -- which is the more damaging of the two failures, because a pod that
    /// recovers is supposed to resume carrying work.
    /// </para>
    /// <para>
    /// It also pins the decoupling the suspension depends on. This provider keeps health in the lease's
    /// annotations and so can only PUBLISH health as the leader; the healthy report here is therefore
    /// declined, and the suspension must still lift. A fix that recorded the recovery only on the
    /// publishing path would leave a candidate permanently suspended by construction, since a suspended
    /// candidate is never the leader and so can never publish the report that would release it.
    /// </para>
    /// <para>
    /// The mutant that reddens this arm: move the health write in <c>AdmitPublicAsync</c> below the
    /// refusal that returns null. Re-run it before trusting this paragraph.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task CompeteAgainOnceTheCandidateReportsHealthy()
    {
        await using var f = new KubeTenureFixture();
        await f.StartAsync();

        await f.Sut.UpdateHealthAsync(false, metadata: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await f.LostSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Flush the retirement tail, then confirm the candidate really is suspended before testing that a
        // healthy report lifts it -- otherwise a provider that never suspended at all would pass this arm.
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        await f.Clock.WaitForDueAsync(TimeSpan.FromSeconds(2), 1);
        f.Acquired.ShouldBe(1);

        // Declined, because health rides the lease annotations and this candidate no longer holds it.
        // The suspension must lift anyway.
        var outcome = await f.Sut.UpdateHealthAsync(true, metadata: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        outcome.ShouldNotBe(HealthUpdateOutcome.Applied);

        var reacquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sut.BecameLeader += (_, _) => reacquired.TrySetResult();
        f.Clock.Advance(TimeSpan.FromSeconds(2));

        await reacquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Acquired.ShouldBe(2);
        f.Sut.IsLeader.ShouldBeTrue();
    }

    /// <summary>
    /// An unhealthy report that lands while an acquisition is already in flight does not produce a leader.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gate at the top of the acquisition loop cannot carry this: it has already passed. Between it and
    /// the publication sits a round trip to the API server, and a report arriving inside that window is
    /// the case where a candidate becomes leader having already declared itself unfit. The arm holds the
    /// ownership write open to construct exactly that interleaving.
    /// </para>
    /// <para>
    /// It also pins the other half of why the suspension is recorded independently of the publication. The
    /// report here is necessarily DECLINED -- the candidate holds no ownership proof yet, so it cannot
    /// write the lease annotation that carries health -- and the suspension must take effect regardless.
    /// </para>
    /// <para>
    /// This arm is the only one that distinguishes the publish-point gate from no gate at all; the loop-top
    /// gate leaves the whole Kubernetes suite green when the publish-point gate is removed.
    /// </para>
    /// <para>
    /// The mutant that reddens this arm: drop the eligibility term from the publication expression in
    /// <c>RunActorAsync</c>, so <c>Publish</c> is called unconditionally. Re-run it before trusting this
    /// paragraph.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task NotPublishATenureWhenTheCandidateTurnsUnhealthyMidAcquisition()
    {
        await using var f = new KubeTenureFixture();
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Replace = async (lease, _) =>
        {
            if (lease.Spec.HolderIdentity is not null)
            {
                writeEntered.TrySetResult();
                await releaseWrite.Task.ConfigureAwait(false);
            }
            return f.Persist(lease);
        };

        var starting = f.Sut.StartAsync(CancellationToken.None);
        await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Inside the acquisition window. Declined, because there is no ownership proof to write under.
        var outcome = await f.Sut.UpdateHealthAsync(false, metadata: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        outcome.ShouldNotBe(HealthUpdateOutcome.Applied);

        releaseWrite.TrySetResult();
        await starting.WaitAsync(TimeSpan.FromSeconds(10));

        f.Acquired.ShouldBe(0);
        f.Sut.IsLeader.ShouldBeFalse();
        f.Sut.CurrentLeadership.ShouldBeNull();
    }

    /// <summary>
    /// An unhealthy candidate configured NOT to step down still competes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The term that BOUNDS the suspension, which is the half that gets skipped. Without this arm an
    /// eligibility predicate that ignores the option leaves the whole Kubernetes suite green: every other
    /// suspension arm configures the step-down it is testing, so none can observe a candidate being
    /// suspended when its operator asked for the opposite. The consumer who pays is the one who
    /// deliberately turned step-down off and whose pod then silently never leads again.
    /// </para>
    /// <para>
    /// The report is made BEFORE the election starts, and that is what makes the arm non-vacuous rather
    /// than merely plausible. With step-down disabled an unhealthy report never retires the tenure, so a
    /// candidate that is already leading stays leading whatever the gate says -- the gate is only ever
    /// consulted on an ACQUISITION. Reporting first puts the one path that reads it under test.
    /// </para>
    /// <para>
    /// The mutant that reddens this arm: drop the <c>StepDownWhenUnhealthy</c> term from
    /// <c>CanLeadUnderHealthGate</c>, leaving the local health alone to decide. Re-run it before trusting
    /// this paragraph.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task CompeteWhileUnhealthyWhenSteppingDownIsDisabled()
    {
        await using var f = new KubeTenureFixture();
        await using var sut = f.CreateProvider(stepDownWhenUnhealthy: false);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.BecameLeader += (_, _) => acquired.TrySetResult();

        // Declined -- health rides the lease annotations and there is no election yet -- but the local
        // health is recorded all the same, which is what the acquisition gate will read.
        var outcome = await sut.UpdateHealthAsync(false, metadata: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        outcome.ShouldBe(HealthUpdateOutcome.NotParticipating);

        await sut.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        sut.IsLeader.ShouldBeTrue();
        sut.CurrentLeadership.ShouldNotBeNull();

        await sut.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
