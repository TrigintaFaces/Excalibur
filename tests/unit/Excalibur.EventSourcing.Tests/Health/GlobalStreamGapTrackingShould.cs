// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Reflection;

namespace Excalibur.EventSourcing.Tests.Health;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class GlobalStreamGapTrackingShould
{
    [Theory]
    [InlineData(0, 10, false)]
    [InlineData(60, 10, false)]
    [InlineData(49, 0, false)]
    [InlineData(49, 2, true)]
    public async Task KeepGapWhenAReadDoesNotProveItsRecovery(long start, int count, bool otherSource)
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        await source.Read(49, [51]);
        var since = health.GlobalStreamGapSince;
        since.ShouldNotBeNull();
        var reader = otherSource ? new Source(health) : source;
        await reader.Read(start, Enumerable.Range(1, count).Select(i => start + i).ToArray());
        health.GlobalStreamGapSince.ShouldBe(since);
        await source.Read(49, [50, 51]);
        health.GlobalStreamGapSince.ShouldBeNull();
    }

    [Fact]
    public async Task TrackIndependentHolesUntilEachHasBeenCovered()
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        await source.Read(49, [51]);
        await source.Read(99, [101]);
        await source.Read(49, [50, 51]);
        health.GlobalStreamGapSince.ShouldNotBeNull();
        await source.Read(99, [100, 101]);
        health.GlobalStreamGapSince.ShouldBeNull();
    }

    [Fact]
    public async Task KeepDelayedHoleWhenOnlyAnUnrelatedHoleRecovered()
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        var completion = new TaskCompletionSource<IReadOnlyList<StoredEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = source.Delay(49, completion.Task);
        await source.Read(99, [101]);
        await source.Read(99, [100, 101]);
        completion.SetResult([Row(51)]);
        await delayed;

        health.GlobalStreamGapSince.ShouldNotBeNull("nothing has supplied the missing position 50");
        await source.Read(49, [50, 51]);
        health.GlobalStreamGapSince.ShouldBeNull();
    }

    [Fact]
    public async Task KeepGapWhenCoveringReadStartedInAnOlderGeneration()
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        var recovery = new TaskCompletionSource<IReadOnlyList<StoredEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedRecovery = source.Delay(49, recovery.Task);
        await source.Read(99, [101]);
        var gap = new TaskCompletionSource<IReadOnlyList<StoredEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedGap = source.Delay(49, gap.Task);
        recovery.SetResult([Row(50)]);
        await delayedRecovery;
        gap.SetResult([Row(51)]);
        await delayedGap;
        await source.Read(99, [100, 101]);

        health.GlobalStreamGapSince.ShouldNotBeNull("the covering read predates the missing-position observation");
        await source.Read(49, [50, 51]);
        health.GlobalStreamGapSince.ShouldBeNull();
    }

    [Fact]
    public void ReportIncompleteMonitoringWhenDelayedGapOutlivesRecoveryHistory()
    {
        var tracker = new GlobalStreamGapTracker();
        var captured = tracker.CaptureGeneration();
        tracker.Observe(captured, 49, 50, null);
        for (var index = 0; index < GlobalStreamGapTracker.Capacity; index++)
        {
            tracker.Observe(tracker.CaptureGeneration(), 99, 100, null);
        }
        tracker.Snapshot.OverflowSince.ShouldBeNull("ordinary sequential reads do not exhaust monitoring");

        tracker.Observe(captured, 49, 49, 50);

        tracker.Snapshot.OverflowSince.ShouldNotBeNull("the relevant recovery evidence was evicted");
    }

    [Fact]
    public void UseRetainedCoveringRecoveryAfterUnrelatedHistoryWasEvicted()
    {
        var tracker = new GlobalStreamGapTracker();
        var captured = tracker.CaptureGeneration();
        tracker.Observe(captured, 99, 100, null);
        tracker.Observe(captured, 49, 50, null);
        for (var index = 0; index < GlobalStreamGapTracker.Capacity - 1; index++)
        {
            tracker.Observe(tracker.CaptureGeneration(), 99, 100, null);
        }

        tracker.Observe(captured, 49, 49, 50);

        tracker.Snapshot.Count.ShouldBe(0);
        tracker.Snapshot.GapSince.ShouldBeNull();
        tracker.Snapshot.OverflowSince.ShouldBeNull("retained evidence still proves this delayed hole recovered");
    }

    [Fact]
    public void NotReportIncompleteMonitoringForAncientSuccessfulReadsOrKnownHoles()
    {
        var tracker = new GlobalStreamGapTracker();
        var captured = tracker.CaptureGeneration();
        tracker.Observe(captured, 49, 49, 50);
        for (var index = 0; index <= GlobalStreamGapTracker.Capacity; index++)
        {
            tracker.Observe(tracker.CaptureGeneration(), 99, 100, null);
        }

        tracker.Observe(captured, 99, 100, null);
        tracker.Observe(captured, 49, 49, 50);

        tracker.Snapshot.OverflowSince.ShouldBeNull();
        tracker.Snapshot.Count.ShouldBe(1);
    }

    [Fact]
    public async Task KeepTheNextHoleWhenOnePageHealsAnEarlierHole()
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        await source.Read(49, [51]);
        await source.Read(49, [50, 51, 52, 54]);
        health.GlobalStreamGapSince.ShouldNotBeNull();
        await source.Read(52, [53, 54]);
        health.GlobalStreamGapSince.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectDelayedObservationsFromAnEarlierGeneration(bool delayedRecovery)
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        await source.Read(49, [51]);
        var completion = new TaskCompletionSource<IReadOnlyList<StoredEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = source.Delay(49, completion.Task);
        await source.Read(49, [50, 51]);
        if (delayedRecovery) { await source.Read(49, [51]); }
        completion.SetResult([Row(delayedRecovery ? 50 : 51)]);
        await delayed;
        if (delayedRecovery) { health.GlobalStreamGapSince.ShouldNotBeNull(); }
        else { health.GlobalStreamGapSince.ShouldBeNull(); }
    }

    [Fact]
    public void BoundDistinctHolesAndKeepOverflowVisibleAfterKnownHolesRecover()
    {
        var health = new ProjectionHealthState();
        var tracker = health.CreateGlobalStreamGapTracker();
        for (var index = 1; index <= GlobalStreamGapTracker.Capacity; index++)
        {
            tracker.Observe(tracker.CaptureGeneration(), index * 2 - 1, index * 2 - 1, index * 2);
        }
        tracker.Snapshot.Count.ShouldBe(GlobalStreamGapTracker.Capacity);
        health.GlobalStreamGapOverflowSince.ShouldBeNull();
        tracker.Observe(tracker.CaptureGeneration(), 2999, 2999, 3000);
        var overflow = health.GlobalStreamGapOverflowSince;
        overflow.ShouldNotBeNull();
        tracker.Observe(tracker.CaptureGeneration(), 3999, 3999, 4000);
        tracker.Snapshot.Count.ShouldBe(GlobalStreamGapTracker.Capacity);
        tracker.Observe(tracker.CaptureGeneration(), 0, 5000, null);
        tracker.Snapshot.Count.ShouldBe(0);
        health.GlobalStreamGapOverflowSince.ShouldBe(overflow);
    }

    [Fact]
    public async Task WireTheProductionReaderIntoRegisteredHealthState()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ProjectionHealthState>();
        services.AddInMemoryEventStore();
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<InMemoryEventStore>();
        // Fault injection: mimic a persisted stream whose first global row was lost.
        var streams = typeof(InMemoryEventStore).GetField("_events", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(store).ShouldBeOfType<ConcurrentDictionary<(string, string, string), List<StoredEvent>>>();
        streams[("__untenanted__", "a", "A")] = [Row(2)];
        var reader = provider.GetRequiredService<IGlobalStreamQuery>();
        (await reader.ReadAllAsync(GlobalStreamPosition.Start, 10, CancellationToken.None)).ShouldBeEmpty();
        provider.GetRequiredService<ProjectionHealthState>().GlobalStreamGapSince.ShouldNotBeNull();
    }

    [Fact]
    public async Task ContinueDeliveringContiguousPagesAfterInventoryOverflow()
    {
        var health = new ProjectionHealthState();
        var source = new Source(health);
        for (var index = 1; index <= GlobalStreamGapTracker.Capacity + 1; index++)
        {
            await source.Read(index * 2 - 1, [index * 2 + 1]);
        }
        health.GlobalStreamGapOverflowSince.ShouldNotBeNull();
        (await source.Read(0, [1, 2])).Count.ShouldBe(2);
        health.GlobalStreamGapOverflowSince.ShouldNotBeNull();
    }

    private static StoredEvent Row(long position) => new(position.ToString(), "a", "A", "E", [1], null,
        position, DateTimeOffset.UnixEpoch) { GlobalPosition = position };

    private sealed class Source
    {
        private readonly IGlobalStreamQuery _inner = A.Fake<IGlobalStreamQuery>();
        private readonly ContiguousGlobalStreamQuery _query;
        private IReadOnlyList<StoredEvent> _rows = [];
        private Task<IReadOnlyList<StoredEvent>>? _pending;

        internal Source(ProjectionHealthState health)
        {
            A.CallTo(() => _inner.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
                .ReturnsLazily(() => _pending is null ? new ValueTask<IReadOnlyList<PositionedEvent>>((_rows).AtTheirPositions()) : new ValueTask<IReadOnlyList<PositionedEvent>>((_pending).AtTheirPositions()));
            _query = new ContiguousGlobalStreamQuery(_inner, NullLogger<ContiguousGlobalStreamQuery>.Instance, health);
        }

        internal Task Delay(long after, Task<IReadOnlyList<StoredEvent>> pending)
        {
            _pending = pending;
            var task = _query.ReadAllAsync(new GlobalStreamPosition(after, DateTimeOffset.UnixEpoch), 100, CancellationToken.None).AsTask();
            _pending = null;
            return task;
        }

        internal async Task<IReadOnlyList<PositionedEvent>> Read(long after, long[] positions)
        {
            _rows = positions.Select(p => new StoredEvent(p.ToString(), "a", "A", "E", [1], null, p,
                DateTimeOffset.UnixEpoch) { GlobalPosition = p }).ToArray();
            return await _query.ReadAllAsync(new GlobalStreamPosition(after, DateTimeOffset.UnixEpoch), 100, CancellationToken.None);
        }
    }
}
