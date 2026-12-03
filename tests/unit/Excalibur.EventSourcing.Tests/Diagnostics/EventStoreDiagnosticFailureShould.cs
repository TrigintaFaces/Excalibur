// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Observability;

namespace Excalibur.EventSourcing.Tests.Diagnostics;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class EventStoreDiagnosticFailureShould
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(0, true, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, false)]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(0, true, true)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    public async Task PreserveProviderOutcomeAndAmbientWhenActivityCallbacksThrow(int stage, bool providerFails, bool withoutParent)
    {
        var initialActivity = Activity.Current;
        if (withoutParent) { Activity.Current = null; }
        using var parent = withoutParent ? null : new Activity("parent").Start();
        var previous = Activity.Current;
        if (withoutParent) { previous.ShouldBeNull(); }
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var source = new ActivitySource(Guid.NewGuid().ToString());
        Activity? child = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => stage == 0
                ? throw new InvalidOperationException("sample") : ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => { child = activity; if (stage == 1) { throw new InvalidOperationException("start"); } },
            ActivityStopped = _ => { if (stage == 2) { throw new InvalidOperationException("stop"); } },
        };
        ActivitySource.AddActivityListener(listener);
        var inner = A.Fake<IEventStore>();
        var error = new OperationCanceledException("provider cancellation");
        var result = AppendResult.CreateSuccess(0, 10, 10);
        var calls = 0;
        A.CallTo(() => inner.AppendAsync("id", "Order", A<IEnumerable<EventData>>._, -1, CancellationToken.None))
            .ReturnsLazily(() =>
            {
                calls++;
                if (stage != 2) { Activity.Current.ShouldBeSameAs(previous); }
                if (providerFails) { throw error; }
                return ValueTask.FromResult(result);
            });
        var restorations = 0;
        void ObserveRestoration(object? sender, ActivityChangedEventArgs args)
        {
            if (child is not null && ReferenceEquals(args.Previous, child) && ReferenceEquals(args.Current, previous))
            {
                restorations++;
            }
        }
        Activity.CurrentChanged += ObserveRestoration;
        try
        {
            var store = new TelemetryEventStore(inner, meter, source, "test");
            if (providerFails)
            {
                (await Record.ExceptionAsync(() => store.AppendAsync("id", "Order", [], -1, CancellationToken.None).AsTask())).ShouldBeSameAs(error);
            }
            else
            {
                (await store.AppendAsync("id", "Order", [], -1, CancellationToken.None)).ShouldBe(result);
            }
            calls.ShouldBe(1);
            Activity.Current.ShouldBeSameAs(previous);
            if (stage == 2) { restorations.ShouldBe(1); }
        }
        finally
        {
            Activity.CurrentChanged -= ObserveRestoration;
            Activity.Current = initialActivity;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreserveBothLoadResultsAndAttemptBothInstruments(bool throughput, bool versioned)
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var source = new ActivitySource(Guid.NewGuid().ToString());
        using var listener = new MeterListener();
        var counters = 0;
        var histograms = 0;
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) { owner.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { counters++; throw new InvalidOperationException("counter"); });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { histograms++; throw new InvalidOperationException("histogram"); });
        listener.Start();
        var inner = A.Fake<IEventStore>();
        IReadOnlyList<StoredEvent> rows = [new StoredEvent("e", "id", "Order", "Event", [], null, 0, DateTimeOffset.UtcNow)];
        using var cancellation = new CancellationTokenSource();
        A.CallTo(() => inner.LoadAsync("id", "Order", cancellation.Token)).Returns(rows);
        A.CallTo(() => inner.LoadAsync("id", "Order", -1, cancellation.Token)).Returns(rows);
        IEventStore store = throughput ? new EventStoreThroughputMetrics(inner, meter, "test") : new TelemetryEventStore(inner, meter, source, "test");
        var actual = versioned ? await store.LoadAsync("id", "Order", -1, cancellation.Token)
            : await store.LoadAsync("id", "Order", cancellation.Token);
        actual.ShouldBeSameAs(rows);
        counters.ShouldBe(1);
        histograms.ShouldBe(1);
    }

    [Theory]
    [InlineData(AppendOutcome.Committed, 1, false)]
    [InlineData(AppendOutcome.AlreadyCommitted, 0, false)]
    [InlineData(AppendOutcome.ConcurrencyConflict, 0, false)]
    [InlineData(AppendOutcome.Unknown, 0, false)]
    [InlineData(AppendOutcome.Failed, 0, false)]
    [InlineData(AppendOutcome.Committed, 1, true)]
    [InlineData(AppendOutcome.AlreadyCommitted, 0, true)]
    [InlineData(AppendOutcome.ConcurrencyConflict, 0, true)]
    [InlineData(AppendOutcome.Unknown, 0, true)]
    [InlineData(AppendOutcome.Failed, 0, true)]
    public async Task CountOnlyObservedNewCommits(AppendOutcome outcome, long expected, bool hostileListeners)
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var source = new ActivitySource(Guid.NewGuid().ToString());
        using var listener = new MeterListener();
        long count = 0;
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) { owner.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == EventSourcingMetricNames.EventsAppended) { count += value; }
            if (hostileListeners) { throw new InvalidOperationException("counter"); }
        });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            if (hostileListeners) { throw new InvalidOperationException("histogram"); }
        });
        listener.Start();
        var result = outcome switch
        {
            AppendOutcome.Committed => AppendResult.CreateSuccess(0, 1, 1),
            AppendOutcome.AlreadyCommitted => AppendResult.CreateAlreadyCommitted(0, 1, 1),
            AppendOutcome.ConcurrencyConflict => AppendResult.CreateConcurrencyConflict(-1, 0),
            AppendOutcome.Unknown => AppendResult.CreateUnknown("uncertain"),
            _ => AppendResult.CreateFailure("refused"),
        };
        var inner = A.Fake<IEventStore>();
        Excalibur.EventSourcing.EventData[] events = [new Excalibur.EventSourcing.EventData("evt-1", "Test.Event", DateTimeOffset.UnixEpoch, Array.Empty<byte>(), null)];
        A.CallTo(() => inner.AppendAsync("id", "Order", events, -1, CancellationToken.None)).Returns(result);
        var store = new TelemetryEventStore(new EventStoreThroughputMetrics(inner, meter, "test"), meter, source, "test");
        (await store.AppendAsync("id", "Order", events, -1, CancellationToken.None)).ShouldBe(result);
        count.ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveProviderErrorsAcrossStackedDiagnostics(bool cancellation)
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var source = new ActivitySource(Guid.NewGuid().ToString());
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _ => throw new InvalidOperationException("stop"),
        };
        ActivitySource.AddActivityListener(activityListener);
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) { owner.EnableMeasurementEvents(instrument); }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("counter"));
        meterListener.SetMeasurementEventCallback<double>((_, _, _, _) => throw new InvalidOperationException("histogram"));
        meterListener.Start();
        using var tokenSource = new CancellationTokenSource();
        Exception error = cancellation ? new OperationCanceledException(tokenSource.Token) : new HostileMessageException();
        var inner = A.Fake<IEventStore>();
        A.CallTo(() => inner.AppendAsync("id", "Order", A<IEnumerable<EventData>>._, -1, tokenSource.Token)).Throws(error);
        var store = new TelemetryEventStore(new EventStoreThroughputMetrics(inner, meter, "test"), meter, source, "test");
        Exception? actual = null;
        try { await store.AppendAsync("id", "Order", [], -1, tokenSource.Token); }
        catch (Exception caught) { actual = caught; }
        ReferenceEquals(actual, error).ShouldBeTrue();
        A.CallTo(() => inner.AppendAsync("id", "Order", A<IEnumerable<EventData>>._, -1, tokenSource.Token)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PreserveReturnedCollectionWhenDiagnosticCountFails()
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var source = new ActivitySource(Guid.NewGuid().ToString());
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(activityListener);
        var inner = A.Fake<IEventStore>();
        var rows = A.Fake<IReadOnlyList<StoredEvent>>();
        A.CallTo(() => rows.Count).Throws(new InvalidOperationException("count"));
        A.CallTo(() => inner.LoadAsync("id", "Order", CancellationToken.None)).Returns(rows);
        A.CallTo(() => inner.LoadAsync("id", "Order", -1, CancellationToken.None)).Returns(rows);
        var store = new TelemetryEventStore(new EventStoreThroughputMetrics(inner, meter, "test"), meter, source, "test");
        (await store.LoadAsync("id", "Order", CancellationToken.None)).ShouldBeSameAs(rows);
        (await store.LoadAsync("id", "Order", -1, CancellationToken.None)).ShouldBeSameAs(rows);
    }

    private sealed class HostileMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("message getter");
    }

    [Fact]
    public async Task PreserveCommittedAppendWhenInputCountThrowsAndStillRecordDuration()
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var listener = new MeterListener();
        var durations = 0;
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) { owner.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => durations++);
        listener.Start();
        var events = A.Fake<IReadOnlyCollection<Excalibur.EventSourcing.EventData>>();
        A.CallTo(() => events.Count).Throws(new InvalidOperationException("count after commit"));
        var inner = A.Fake<IEventStore>();
        var result = AppendResult.CreateSuccess(0, 1, 1);
        A.CallTo(() => inner.AppendAsync("id", "Order", events, -1, CancellationToken.None)).Returns(result);
        var store = new EventStoreThroughputMetrics(inner, meter, "test");
        (await store.AppendAsync("id", "Order", events, -1, CancellationToken.None)).ShouldBe(result);
        A.CallTo(() => inner.AppendAsync("id", "Order", events, -1, CancellationToken.None)).MustHaveHappenedOnceExactly();
        A.CallTo(() => events.Count).MustHaveHappenedOnceExactly();
        durations.ShouldBe(1);
    }
}
