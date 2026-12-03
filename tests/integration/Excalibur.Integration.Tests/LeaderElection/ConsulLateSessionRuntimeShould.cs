// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Runtime.ExceptionServices;
using global::Consul;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.Consul;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Excalibur.Integration.Tests.LeaderElection;

[Collection(ConsulLeaderElectionTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Consul")]
[Trait("Pattern", "Regression")]
public sealed class ConsulLateSessionRuntimeShould(ConsulContainerFixture fixture)
{
    [Fact]
    public async Task PreserveSameIdSuccessorAgainstActualLateOldRenewalAndRelease()
    {
        // A BACKSTOP against a hang, not a budget for how long real Consul work may take. At sixty
        // seconds it fired: this arm ran for exactly one minute on a shared runner and surfaced as
        // TaskCanceledException, where duration-equals-cap is the tell that the bound expired rather
        // than anything being cancelled. The arm creates a session, destroys it, drives a successor
        // through acquisition, and blocks on several rendezvous against a real agent, so a minute is
        // not a generous allowance for it.
        //
        // A backstop, not a budget. The arm is not slow: when it failed at exactly this bound it was
        // deadlocked on a missing clock rendezvous (fixed below), and raising the bound only changed how
        // long it took to report that. Kept generous so a loaded shared runner is not reported as a fault.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(
            int.TryParse(Environment.GetEnvironmentVariable("EXCALIBUR_TEST_CONSUL_DEADLINE_SECONDS"), out var configured)
            && configured > 0 ? configured : 180));
        using var client = new ConsulClient(config => config.Address = new Uri(fixture.ConsulAddress));
        var prefix = "excalibur/tests/tenure/" + Guid.NewGuid().ToString("N");
        var resource = "isolated-resource";
        var key = prefix + "/leader/" + resource;
        var options = Options.Create(new ConsulLeaderElectionOptions
        {
            ConsulAddress = fixture.ConsulAddress, KeyPrefix = prefix, InstanceId = "same-public-id",
            // RetryInterval is moved OFF 2s so that a 2s timer registration uniquely identifies the
            // monitor lane for RuntimeClock.WaitForMonitorAsync below. It defaults to 2s
            // (LeaderElectionOptions.cs:50) and reaches the same LeaderElectionDelay.WaitFromAsync from
            // ConsulLeaderElection.cs:234 and :329, so on a frozen fake clock it registers EXACTLY 2s --
            // indistinguishable from MonitorInterval at the gate.
            LockDelay = TimeSpan.Zero, MaxRetryAttempts = 0, RetryInterval = TimeSpan.FromSeconds(3)
        });
        var clock = new RuntimeClock();
        var wrapped = A.Fake<IConsulClient>();
        var sessions = A.Fake<ISessionEndpoint>();
        var kv = A.Fake<IKVEndpoint>();
        A.CallTo(() => wrapped.Session).Returns(sessions); A.CallTo(() => wrapped.KV).Returns(kv);
        var releaseRenew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMonitor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualOldRenewWasValid = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualOldRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? oldSession = null;
        var renewalCount = 0; var readCount = 0;
        A.CallTo(() => sessions.Create(A<SessionEntry>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily(async (SessionEntry entry, WriteOptions write, CancellationToken token) =>
            {
                var created = await client.Session.Create(entry, write, token);
                oldSession = created.Response; return created;
            });
        A.CallTo(() => sessions.Renew(A<string>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily(async (string session, WriteOptions write, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref renewalCount) == 1) { return await client.Session.Renew(session, write, token); }
                renewalEntered.TrySetResult(); await releaseRenew.Task;
                try
                {
                    // Forward the exact captured OLD session, ignoring cancellation as the adversary.
                    var result = await client.Session.Renew(session, write, CancellationToken.None);
                    actualOldRenewWasValid.TrySetResult(result.Response is not null);
                    return result;
                }
                catch (SessionExpiredException) { actualOldRenewWasValid.TrySetResult(false); throw; }
            });
        A.CallTo(() => sessions.Destroy(A<string>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily((string session, WriteOptions write, CancellationToken token) => client.Session.Destroy(session, write, token));
        A.CallTo(() => kv.Acquire(A<KVPair>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily((KVPair pair, WriteOptions write, CancellationToken token) => client.KV.Acquire(pair, write, token));
        A.CallTo(() => kv.Put(A<KVPair>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily((KVPair pair, WriteOptions write, CancellationToken token) => client.KV.Put(pair, write, token));
        A.CallTo(() => kv.Get(A<string>._, A<QueryOptions>._, A<CancellationToken>._))
            .ReturnsLazily(async (string name, QueryOptions query, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref readCount) == 1) { return await client.KV.Get(name, query, token); }
                monitorEntered.TrySetResult(); await releaseMonitor.Task;
                return await client.KV.Get(name, query, CancellationToken.None);
            });
        A.CallTo(() => kv.Release(A<KVPair>._, A<WriteOptions>._, A<CancellationToken>._))
            .ReturnsLazily(async (KVPair pair, WriteOptions write, CancellationToken token) =>
            {
                var released = await client.KV.Release(pair, write, token);
                actualOldRelease.TrySetResult(released.Response); return released;
            });
        var old = new ConsulLeaderElection(resource, options, wrapped, NullLogger<ConsulLeaderElection>.Instance, timeProvider: clock);
        var successor = new ConsulLeaderElection(resource, options, client, NullLogger<ConsulLeaderElection>.Instance);
        old.LostLeadership += (_, _) => lost.TrySetResult();
        var failures = new List<Exception>();
        try
        {
            await old.StartAsync(deadline.Token);
            old.IsLeader.ShouldBeTrue();
            await clock.WaitForRenewalAsync(deadline.Token);
            // Wait for BOTH lanes to arm before the one Advance that has to release both. Waiting only
            // on the renewal timer let the monitor lane take its first timestamp AFTER the advance, so it
            // armed for T+7 while the test's remaining Advance sits after the await below -- a permanent
            // self-lock, not a slow arm. FakeTimeProvider fires in due order, so one Advance(5s) releases
            // the 2s monitor timer and then the 5s renewal timer, which is what this arm always assumed.
            await clock.WaitForMonitorAsync(deadline.Token);
            clock.Advance(TimeSpan.FromSeconds(5));
            await renewalEntered.Task.WaitAsync(deadline.Token);
            await monitorEntered.Task.WaitAsync(deadline.Token);
            oldSession.ShouldNotBeNullOrWhiteSpace();
            // Explicit session destruction is a fault injection, not a TTL-expiry timing claim.
            _ = await client.Session.Destroy(oldSession!, deadline.Token);
            await successor.StartAsync(deadline.Token);
            successor.IsLeader.ShouldBeTrue();
            var successorPair = (await client.KV.Get(key, new QueryOptions { Consistency = ConsistencyMode.Consistent }, deadline.Token)).Response;
            successorPair.ShouldNotBeNull(); successorPair.Session.ShouldNotBe(oldSession);
            clock.Advance(TimeSpan.FromSeconds(5));
            await lost.Task.WaitAsync(deadline.Token); // Both old SDK lanes remain blocked.
            actualOldRelease.Task.IsCompleted.ShouldBeFalse();
            releaseMonitor.TrySetResult(); releaseRenew.TrySetResult();
            (await actualOldRenewWasValid.Task.WaitAsync(deadline.Token)).ShouldBeFalse();
            await old.StopAsync(deadline.Token);
            (await actualOldRelease.Task.WaitAsync(deadline.Token)).ShouldBeFalse();
            var retained = (await client.KV.Get(key, new QueryOptions { Consistency = ConsistencyMode.Consistent }, deadline.Token)).Response;
            retained.ShouldNotBeNull(); retained.Session.ShouldBe(successorPair.Session); retained.Value.ShouldBe(successorPair.Value);
            old.IsLeader.ShouldBeFalse(); successor.IsLeader.ShouldBeTrue();
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            releaseMonitor.TrySetResult(); releaseRenew.TrySetResult();
            await CaptureAsync(() => old.DisposeAsync().AsTask(), failures);
            await CaptureAsync(() => successor.DisposeAsync().AsTask(), failures);
            await CaptureAsync(async () => { _ = await client.KV.Delete(key); }, failures);
        }
        if (failures.Count == 1) { ExceptionDispatchInfo.Capture(failures[0]).Throw(); }
        if (failures.Count > 1) { throw new AggregateException(failures); }
    }
    private static async Task CaptureAsync(Func<Task> action, List<Exception> failures)
    {
        try { await action(); }
        catch (Exception error) { failures.Add(error); }
    }
    private sealed class RuntimeClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource _renewalReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _monitorReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task WaitForRenewalAsync(CancellationToken token) => _renewalReady.Task.WaitAsync(token);
        // The monitor lane is launched fire-and-forget and reads the clock as its FIRST statement, so
        // the renewal timer's arrival says nothing about whether the monitor has armed. Both due times
        // are exact rather than approximate: the lanes compute them from a FakeTimeProvider, where
        // elapsed is exactly zero until Advance, so LeaderElectionDelay registers the full interval.
        // CORRECTED: a previous revision of this comment claimed "MonitorInterval (2s) is the only 2s
        // timer in the election source, so this cannot collide." That was true as a grep for the literal
        // and FALSE about registered due times -- RetryInterval ALSO defaults to 2s, from an options
        // default rather than a literal. The arm now overrides it to 3s, which is what actually makes a
        // 2s registration mean the monitor lane. Keyed on a value, not on an identifier.
        internal Task WaitForMonitorAsync(CancellationToken token) => _monitorReady.Task.WaitAsync(token);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(5)) { _renewalReady.TrySetResult(); }
            if (dueTime == TimeSpan.FromSeconds(2)) { _monitorReady.TrySetResult(); }
            return timer;
        }
    }
}
