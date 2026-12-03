// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using FakeItEasy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using InboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// The outbox and inbox processors take their batch-processing meter from the container's
/// <see cref="IMeterFactory"/>. A processor that built a process-wide <c>new Meter</c> shared its
/// instruments with every listener and every other host in the process.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class ProcessorBatchMetricsMeterScopeShould
{
    [Theory]
    [InlineData(false, "OutboxProcessor.BatchProcessingMetrics")]
    [InlineData(true, "InboxProcessor.BatchProcessingMetrics")]
    public async Task Create_the_batch_metrics_meter_from_the_containers_factory(bool inbox, string meterName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var store = A.Fake<IOutboxStore>(b => b.Implements<IClaimScopedOutboxStore>()
            .Implements<IClaimScopedDeadLetterableOutboxStore>());
        A.CallTo(() => store.GetService(A<Type>._))
            .ReturnsLazily((Type capability) => capability.IsInstanceOfType(store) ? store : null);
        services.AddSingleton(store);
        services.AddSingleton(A.Fake<IInboxStore>());
        services.AddSingleton(Options.Create(new InboxOptions()));
        services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
        if (inbox)
        {
            services.AddInboxHostedService();
        }
        else
        {
            services.AddExcalibur(builder => builder.AddOutbox(_ => { }));
        }

        await using var provider = services.BuildServiceProvider();

        var meters = new List<Meter>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                lock (meters) { meters.Add(instrument.Meter); }
            }
        };
        listener.Start();

        object processor = inbox
            ? provider.GetRequiredService<IInboxProcessor>()
            : provider.GetRequiredService<IOutboxProcessor>();
        await ((IAsyncDisposable)processor).DisposeAsync();

        var factory = provider.GetService<IMeterFactory>();
        factory.ShouldNotBeNull("the registration must register the container's meter factory");
        lock (meters)
        {
            meters.ShouldNotBeEmpty();
            // The listener is process-wide, so other tests' containers may publish the same meter name too.
            meters.ShouldContain(m => ReferenceEquals(m.Scope, factory));
        }
    }
}
