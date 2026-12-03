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
public sealed class BoundedReaderTelemetryShould
{
    public static TheoryData<int, bool, bool> FailureScenarios
    {
        get
        {
            var cases = new TheoryData<int, bool, bool>();
            for (var fault = 0; fault < 5; fault++)
            {
                foreach (var page in new[] { false, true })
                {
                    cases.Add(fault, page, false);
                    cases.Add(fault, page, true);
                }
            }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(FailureScenarios))]
    public async Task PreserveReadOutcomesUnderThrowingDiagnostics(int fault, bool page, bool providerFails)
    {
        using var parent = new Activity("bounded-parent").Start();
        using var metrics = new Measurements(fault);
        using var cancellation = new CancellationTokenSource();
        var tenant = KeyedTenantPartition.FromStoredValue("tenant ");
        var inner = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var error = new OperationCanceledException(cancellation.Token);
        IReadOnlyList<StoredEvent> rows = [];
        A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var calls = 0;
        void ObserveProvider()
        {
            calls++;
            if (fault <= 1) { Activity.Current.ShouldBeSameAs(parent); }
            if (providerFails) { throw error; }
        }
        A.CallTo(() => reader.GetHeadAsync(tenant, "id", "Order", cancellation.Token)).ReturnsLazily(() =>
        {
            ObserveProvider();
            return ValueTask.FromResult(-1L);
        });
        A.CallTo(() => reader.LoadPageAsync(tenant, "id", "Order", -1, 2, cancellation.Token)).ReturnsLazily(() =>
        {
            ObserveProvider();
            return ValueTask.FromResult(rows);
        });
        var view = (IEventStoreStreamReader)metrics.Wrap(inner, 2).GetService(typeof(IEventStoreStreamReader))!;
        Exception? caught = null;
        try
        {
            if (page) { (await view.LoadPageAsync(tenant, "id", "Order", -1, 2, cancellation.Token)).ShouldBeSameAs(rows); }
            else { (await view.GetHeadAsync(tenant, "id", "Order", cancellation.Token)).ShouldBe(-1); }
        }
        catch (Exception ex) { caught = ex; }
        ReferenceEquals(caught, providerFails ? error : null).ShouldBeTrue();
        calls.ShouldBe(1);
        Activity.Current.ShouldBeSameAs(parent);
        var operation = page ? "load_page" : "get_head";
        metrics.Counters.Single(item => item.Operation == operation).Outcome.ShouldBe(providerFails ? "failure" : "success");
        metrics.Histograms.Count(name => name == EventSourcingMetricNames.EventStoreDuration).ShouldBe(1);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task InstrumentExactBoundedReadsWithoutCountingHeadsAsLoadedRows(int mode, bool empty)
    {
        using var metrics = new Measurements();
        var inner = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var tenant = KeyedTenantPartition.FromStoredValue("tenant ");
        IReadOnlyList<StoredEvent> rows = empty ? [] :
            [new StoredEvent("e", "id ", "Order", "$erased", [], null, 5, DateTimeOffset.UtcNow) { TenantId = tenant.TenantId }];
        using var cancellation = new CancellationTokenSource();
        A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        A.CallTo(() => reader.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).Returns(empty ? -1L : 5L);
        A.CallTo(() => reader.LoadPageAsync(tenant, "id ", "Order", 4, 7, cancellation.Token)).Returns(rows);
        var store = metrics.Wrap(inner, mode);
        var view = (IEventStoreStreamReader)store.GetService(typeof(IEventStoreStreamReader))!;
        (await view.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).ShouldBe(empty ? -1L : 5L);
        metrics.Counters.Count(item => item.Name == EventSourcingMetricNames.EventsLoaded).ShouldBe(0);
        metrics.Histograms.Count(name => name == EventSourcingMetricNames.LoadDuration).ShouldBe(0);
        (await view.LoadPageAsync(tenant, "id ", "Order", 4, 7, cancellation.Token)).ShouldBeSameAs(rows);
        if (mode != 1)
        {
            metrics.Counters.Count(item => item.Operation == "get_head" && item.Outcome == "success").ShouldBe(1);
            metrics.Counters.Count(item => item.Operation == "load_page" && item.Outcome == "success").ShouldBe(1);
            metrics.Histograms.Count(name => name == EventSourcingMetricNames.EventStoreDuration).ShouldBe(2);
        }
        if (mode != 0)
        {
            metrics.Counters.Single(item => item.Name == EventSourcingMetricNames.EventsLoaded).Value.ShouldBe(rows.Count);
            metrics.Histograms.Count(name => name == EventSourcingMetricNames.LoadDuration).ShouldBe(1);
        }
        view.ShouldNotBeSameAs(reader);
        view.ShouldNotBeAssignableTo<IServiceProvider>();
        A.CallTo(() => reader.GetHeadAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", 4, 7, cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => inner.LoadAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => inner.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PreserveMissingCapability(int mode)
    {
        using var metrics = new Measurements();
        var inner = A.Fake<IEventStore>();
        A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        metrics.Wrap(inner, mode).GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    private sealed class Measurements : IDisposable
    {
        private readonly Meter _meter = new(Guid.NewGuid().ToString());
        private readonly ActivitySource _source = new(Guid.NewGuid().ToString());
        private readonly MeterListener _listener = new();
        private readonly ActivityListener _activities;
        public List<(string Name, long Value, string? Operation, string? Outcome)> Counters { get; } = [];
        public List<string> Histograms { get; } = [];

        public Measurements(int fault = -1)
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = candidate => ReferenceEquals(candidate, _source),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => fault == 0
                    ? throw new InvalidOperationException("sampling") : ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = _ => { if (fault == 1) { throw new InvalidOperationException("start"); } },
                ActivityStopped = _ => { if (fault == 2) { throw new InvalidOperationException("stop"); } },
            };
            ActivitySource.AddActivityListener(_activities);
            _listener.InstrumentPublished = (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, _meter)) { owner.EnableMeasurementEvents(instrument); }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                string? operation = null;
                string? outcome = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == EventSourcingTags.Operation) { operation = tag.Value as string; }
                    if (tag.Key == EventSourcingTags.OperationResult) { outcome = tag.Value as string; }
                }
                Counters.Add((instrument.Name, value, operation, outcome));
                if (fault == 3) { throw new InvalidOperationException("counter"); }
            });
            _listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
            {
                Histograms.Add(instrument.Name);
                if (fault == 4) { throw new InvalidOperationException("histogram"); }
            });
            _listener.Start();
        }

        public IEventStore Wrap(IEventStore inner, int mode) => mode switch
        {
            0 => new TelemetryEventStore(inner, _meter, _source, "test"),
            1 => new EventStoreThroughputMetrics(inner, _meter, "test"),
            _ => new TelemetryEventStore(new EventStoreThroughputMetrics(inner, _meter, "test"), _meter, _source, "test"),
        };

        public void Dispose()
        {
            _listener.Dispose();
            _activities.Dispose();
            _source.Dispose();
            _meter.Dispose();
        }
    }
}
