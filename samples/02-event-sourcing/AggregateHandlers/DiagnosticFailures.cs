// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Examples.AggregateHandlers;

internal static class DiagnosticFailures
{
    public static async Task VerifyDiagnosticFailuresAsync()
    {
        await VerifyDiagnosticFailuresAsync(throwOnStart: true);
        await VerifyDiagnosticFailuresAsync(throwOnStart: false);
        Console.WriteLine("PASS real persistence, replay and bounded reads through stacked telemetry with throwing activity and metric listeners.");
    }

    private static async Task VerifyDiagnosticFailuresAsync(bool throwOnStart)
    {
        using var meter = new Meter("AggregateHandlers.DiagnosticFailures");
        using var source = new ActivitySource("AggregateHandlers.DiagnosticFailures");
        using var listener = CreateFailingActivityListener(source, throwOnStart);
        using var measurements = new FailingMeasurements(meter);
        await using var provider = Program.CreateProvider(configureServices: services =>
            services.DecorateKeyedStores<IEventStore>((inner, _) =>
                new TelemetryEventStore(new EventStoreThroughputMetrics(inner, meter, "inmemory"), meter, source, "inmemory")));
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Order, Guid>>();
        var order = new Order(Guid.NewGuid());
        order.Rename("Diagnostics do not own commit results");
        var saved = await repository.SaveAsync(order, CancellationToken.None);
        var reloaded = await repository.GetByIdAsync(order.Id, CancellationToken.None);
        await VerifyBoundedReadsAsync(scope.ServiceProvider, order);
        if (saved.SessionToken is null || reloaded?.Name != order.Name
            || measurements.Counters == 0 || measurements.Histograms == 0
            || measurements.HeadOperations != 1 || measurements.PageOperations != 1)
        {
            throw new InvalidOperationException("Diagnostic failures changed persistence/replay or suppressed an independent instrument.");
        }
    }

    private static async Task VerifyBoundedReadsAsync(IServiceProvider services, Order order)
    {
        var store = services.GetRequiredKeyedService<IEventStore>("default");
        var reader = store.GetService(typeof(IEventStoreStreamReader)) as IEventStoreStreamReader
            ?? throw new InvalidOperationException("The telemetry stack lost bounded reading.");
        var tenant = KeyedTenantPartition.FromContext(services.GetRequiredService<ITenantContext>());
        var head = await reader.GetHeadAsync(tenant, order.Id.ToString(), order.AggregateType, CancellationToken.None);
        var page = await reader.LoadPageAsync(tenant, order.Id.ToString(), order.AggregateType, -1, 1, CancellationToken.None);
        if (head != 0 || page.Count != 1 || page[0].Version != 0 || page[0].TenantId != tenant.TenantId)
        {
            throw new InvalidOperationException("Diagnostic failures changed bounded stream identity or results.");
        }
    }

    private static ActivityListener CreateFailingActivityListener(ActivitySource source, bool throwOnStart)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => { if (throwOnStart) { throw new InvalidOperationException("Example failing start listener"); } },
            ActivityStopped = _ => throw new InvalidOperationException("Example failing stop listener"),
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class FailingMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        public int Counters { get; private set; }
        public int Histograms { get; private set; }
        public int HeadOperations { get; private set; }
        public int PageOperations { get; private set; }

        public FailingMeasurements(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, meter)) { owner.EnableMeasurementEvents(instrument); }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                Counters++;
                foreach (var tag in tags)
                {
                    if (tag.Key == EventSourcingTags.Operation && tag.Value is string operation)
                    {
                        if (operation == "get_head") { HeadOperations++; }
                        if (operation == "load_page") { PageOperations++; }
                    }
                }
                throw new InvalidOperationException("Example failing counter listener");
            });
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            {
                Histograms++;
                throw new InvalidOperationException("Example failing histogram listener");
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }
}
