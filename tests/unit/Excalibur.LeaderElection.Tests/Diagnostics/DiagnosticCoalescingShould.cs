// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.LeaderElection.Tests.Diagnostics;

/// <summary>
/// Diagnostics coalesce so a blocked logger cannot accumulate one closure per renewal, but only a
/// repeat of the SAME diagnostic may replace a pending one. A single shared slot let a different
/// diagnostic enqueued before the worker ran overwrite it: the SQL Server "lock not granted" line was
/// replaced by the session-cleanup "lock released" line, and "became leader" by "fencing token issued".
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
[Trait("Pattern", "Regression")]
public sealed class DiagnosticCoalescingShould
{
    [Fact]
    public async Task DeliverEveryDistinctDiagnosticEnqueuedBeforeTheWorkerRuns()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new LeaderElectionNotifications(scheduleWorker: async operation =>
        {
            await release.Task.ConfigureAwait(false);
            await operation().ConfigureAwait(false);
        });
        var written = new System.Collections.Concurrent.ConcurrentQueue<string>();

        notifications.EnqueueDiagnostic(WriteFailed, "candidate", -1);
        notifications.EnqueueDiagnostic(WriteReleased, "candidate");
        release.SetResult();
        notifications.Seal();
        await notifications.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5));

        written.ToArray().ShouldBe(["failed:candidate:-1", "released:candidate"],
            "a different diagnostic must not overwrite one the worker has not yet written");

        void WriteFailed(string candidate, int result) => written.Enqueue($"failed:{candidate}:{result}");
        void WriteReleased(string candidate) => written.Enqueue($"released:{candidate}");
    }

    [Fact]
    public async Task StillCoalesceRepeatsOfOneDiagnosticBehindABlockedWorker()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new LeaderElectionNotifications(scheduleWorker: async operation =>
        {
            await release.Task.ConfigureAwait(false);
            await operation().ConfigureAwait(false);
        });
        var written = new System.Collections.Concurrent.ConcurrentQueue<int>();

        for (var renewal = 1; renewal <= 1000; renewal++) { notifications.EnqueueDiagnostic(WriteRenewal, renewal); }
        release.SetResult();
        notifications.Seal();
        await notifications.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5));

        written.ToArray().ShouldBe([1000], "repeats of one diagnostic keep one pending slot, holding the latest");

        void WriteRenewal(int renewal) => written.Enqueue(renewal);
    }
}
