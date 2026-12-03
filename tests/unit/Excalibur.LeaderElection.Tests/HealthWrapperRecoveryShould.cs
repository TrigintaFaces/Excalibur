// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.Postgres;
using Excalibur.LeaderElection.SqlServer;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.LeaderElection.Tests;

/// <summary>
/// A leader that reports itself unhealthy steps down; these arms hold the other half: it competes again once it
/// reports healthy, and only then, and never after the host stopped it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
public sealed class HealthWrapperRecoveryShould
{
    /// <summary>
    /// LIVENESS. RED input: a step-down that stops the inner elector and never starts it again, which leaves the
    /// resource without this candidate until the process restarts while every call keeps reporting success.
    /// </summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task CompeteAgainAfterReportingHealthy(bool postgres)
    {
        await using var fixture = new Harness(postgres);
        await fixture.Wrapper.StartAsync(CancellationToken.None);
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        fixture.Wrapper.IsLeader.ShouldBeFalse();

        await fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);

        fixture.Starts.ShouldBe(2);
        fixture.Wrapper.IsLeader.ShouldBeTrue();
    }

    /// <summary>SAFETY: while it keeps reporting unhealthy it stays out, including across a redundant start.</summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task StayOutWhileStillUnhealthy(bool postgres)
    {
        await using var fixture = new Harness(postgres);
        await fixture.Wrapper.StartAsync(CancellationToken.None);
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);

        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        await fixture.Wrapper.StartAsync(CancellationToken.None);

        fixture.Starts.ShouldBe(1);
        fixture.Wrapper.IsLeader.ShouldBeFalse();
    }

    /// <summary>SAFETY: a healthy report must not restart a candidate the host stopped after the step-down.</summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task NotResumeACandidateTheHostStopped(bool postgres)
    {
        await using var fixture = new Harness(postgres);
        await fixture.Wrapper.StartAsync(CancellationToken.None);
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        await fixture.Wrapper.StopAsync(CancellationToken.None);

        await fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);

        fixture.Starts.ShouldBe(1);
        fixture.Wrapper.IsLeader.ShouldBeFalse();
    }

    /// <summary>SAFETY: a healthy report on a candidate that never stepped down starts nothing.</summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task NotStartACandidateThatNeverSteppedDown(bool postgres)
    {
        await using var fixture = new Harness(postgres);

        await fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);

        fixture.Starts.ShouldBe(0);
    }

    /// <summary>LIVENESS: a failed resume is retried by the next healthy report instead of being forgotten.</summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task RetryAResumeThatFailed(bool postgres)
    {
        await using var fixture = new Harness(postgres);
        await fixture.Wrapper.StartAsync(CancellationToken.None);
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        fixture.FailNextStart = true;
        await Should.ThrowAsync<IOException>(() => fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None));

        // A faulted start can leave the inner elector's run unsettled, so the failed resume has to stop it.
        fixture.Stops.ShouldBe(2);

        await fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);

        fixture.Wrapper.IsLeader.ShouldBeTrue();
    }

    /// <summary>
    /// LIVENESS under concurrent reports. A resume is still inside the inner start when an unhealthy report steps
    /// the candidate down again. RED input: the resume recording "not suspended" after its start returns, which
    /// erases the step-down that happened meanwhile and strands the candidate for good.
    /// </summary>
    [Theory][InlineData(false)][InlineData(true)]
    public async Task KeepAStepDownThatLandsWhileAResumeIsStillStarting(bool postgres)
    {
        await using var fixture = new Harness(postgres);
        await fixture.Wrapper.StartAsync(CancellationToken.None);
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextStart = release;
        fixture.ResetStartEntered();
        var resuming = fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);
        await fixture.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await fixture.Wrapper.UpdateHealthAsync(false, null, CancellationToken.None);
        release.SetResult();
        await resuming;
        fixture.Wrapper.IsLeader.ShouldBeFalse();

        await fixture.Wrapper.UpdateHealthAsync(true, null, CancellationToken.None);

        fixture.Wrapper.IsLeader.ShouldBeTrue();
    }

    private sealed class Harness : IAsyncDisposable
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The wrapper owns and joins the inner elector's disposal.")]
        private readonly ILeaderElection _inner = A.Fake<ILeaderElection>();
        private bool _leader;

        internal Harness(bool postgres)
        {
            A.CallTo(() => _inner.CandidateId).Returns("candidate");
            A.CallTo(() => _inner.IsLeader).ReturnsLazily(() => _leader);
            A.CallTo(() => _inner.StartAsync(A<CancellationToken>._)).ReturnsLazily(() =>
            {
                if (FailNextStart) { FailNextStart = false; return Task.FromException(new IOException("start failed")); }
                Starts++; _leader = true;
                var hold = HoldNextStart; HoldNextStart = null;
                StartEntered.TrySetResult();
                return hold?.Task ?? Task.CompletedTask;
            });
            A.CallTo(() => _inner.StopAsync(A<CancellationToken>._)).ReturnsLazily(() => { Stops++; _leader = false; return Task.CompletedTask; });
            A.CallTo(() => _inner.DisposeAsync()).ReturnsLazily(() => { _leader = false; return ValueTask.CompletedTask; });
            var store = new Store();
            Wrapper = postgres
                ? new PostgresHealthBasedLeaderElection(Options.Create(new PostgresLeaderElectionOptions { ConnectionString = "Host=localhost" }),
                    Options.Create(new PostgresHealthBasedLeaderElectionOptions()), NullLogger<PostgresHealthBasedLeaderElection>.Instance, _inner, store)
                : new SqlServerHealthBasedLeaderElection(Options.Create(new SqlServerHealthBasedLeaderElectionOptions { ConnectionString = "Server=localhost", LockResource = "resource" }),
                    NullLogger<SqlServerHealthBasedLeaderElection>.Instance, _inner, store);
        }

        internal IHealthBasedLeaderElection Wrapper { get; }
        internal int Starts { get; private set; }
        internal bool FailNextStart { get; set; }
        internal int Stops { get; private set; }
        internal TaskCompletionSource? HoldNextStart { get; set; }
        internal void ResetStartEntered() => StartEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource StartEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => Wrapper.DisposeAsync();
    }

    private sealed class Store : IHealthElectionStore
    {
        public Task CreateAsync(CancellationToken token) => Task.CompletedTask;
        public Task UpsertAsync(string candidateId, bool healthy, string metadataJson, bool leader, CancellationToken token) => Task.CompletedTask;
        public Task<IEnumerable<CandidateHealth>> ReadAsync(CancellationToken token) => Task.FromResult<IEnumerable<CandidateHealth>>([]);
        public Task RemoveAsync(string candidateId, CancellationToken token) => Task.CompletedTask;
    }
}
