// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Handlers;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Saga.Tests.Telemetry;

[Collection("SagaActiveGauge")]
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
[Trait("Pattern", "Behavior")]
public sealed class SagaExecutionMetricsShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresUnreferencedCode("Exercises runtime saga activation.")]
    [RequiresDynamicCode("Exercises runtime saga activation.")]
    public async Task BalanceActiveHandlersAcrossListenerDisableAndFailure(bool collectDuration)
    {
        long observed = 0;
        Instrument? gauge = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name != SagaMetrics.MeterName) { return; }
            if (instrument.Name == "dispatch.saga.active") { gauge = instrument; current.EnableMeasurementEvents(instrument); }
            if (collectDuration && instrument.Name == "dispatch.saga.handler_duration") { current.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(GaugeSaga))) { observed = value; }
            }
        });
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(GaugeSaga)))
                {
                    throw new ApplicationException("Listener failure.");
                }
            }
        });
        listener.Start();
        var services = new ServiceCollection();
        services.AddSingleton(A.Fake<IDispatcher>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        var manager = new SagaManager(A.Fake<ISagaStore>(), provider, NullLoggerFactory.Instance);
        var first = new GaugeInvocation(false);
        var second = new GaugeInvocation(true);
        var firstRun = manager.HandleEventAsync<GaugeSaga, MeasuredState>(Guid.NewGuid(), first, CancellationToken.None);
        var secondRun = manager.HandleEventAsync<GaugeSaga, MeasuredState>(Guid.NewGuid(), second, CancellationToken.None);
        try
        {
            await Task.WhenAll(first.Entered.Task, second.Entered.Task).WaitAsync(TimeSpan.FromSeconds(10));
            listener.RecordObservableInstruments();
            observed.ShouldBe(2);
            first.Release.SetResult();
            await firstRun;
            listener.RecordObservableInstruments();
            observed.ShouldBe(1);
            listener.DisableMeasurementEvents(gauge.ShouldNotBeNull());
            second.Release.SetResult();
            var error = await Should.ThrowAsync<InvalidOperationException>(() => secondRun);
            error.Message.ShouldBe("Handler failure.");
            listener.EnableMeasurementEvents(gauge);
            listener.RecordObservableInstruments();
            observed.ShouldBe(0);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            try { await Task.WhenAll(firstRun, secondRun); }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class GaugeInvocation(bool fail)
    {
        internal bool Fail { get; } = fail;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GaugeSaga(MeasuredState state, IDispatcher dispatcher, ILogger<GaugeSaga> logger)
        : SagaBase<MeasuredState>(state, dispatcher, logger)
    {
        public override bool HandlesEvent(object eventMessage) => eventMessage is GaugeInvocation;
        public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
        {
            var invocation = (GaugeInvocation)eventMessage;
            invocation.Entered.SetResult();
            await invocation.Release.Task;
            if (invocation.Fail) { throw new InvalidOperationException("Handler failure."); }
            return SagaEventOutcome.Handled;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [RequiresUnreferencedCode("Exercises runtime timeout reflection.")]
    [RequiresDynamicCode("Exercises runtime timeout reflection.")]
    public async Task ExcludeSynchronousTimeoutCallerCancellationFromFailures(bool throwCancellation)
    {
        long failures = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == SagaMetrics.MeterName && instrument.Name == "dispatch.saga.failed_total")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(CancelingTimeoutSaga))) { failures += value; }
            }
        });
        listener.Start();
        using var cancellation = new CancellationTokenSource();
        var store = A.Fake<ISagaStore>();
        var id = Guid.NewGuid();
        A.CallTo(() => store.LoadAsync<MeasuredState>(id, A<CancellationToken>._))
            .Returns(new MeasuredState { SagaId = id });
        var services = new ServiceCollection();
        services.AddSingleton(cancellation);
        services.AddSingleton(new TimeoutFailureChoice(throwCancellation));
        services.AddSingleton(A.Fake<IDispatcher>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        SagaRegistry.Register<CancelingTimeoutSaga, MeasuredState>(info => info.StartsWith<CancelingTimeoutEvent>());
        using var coordinator = new SagaCoordinator(provider, store,
            Microsoft.Extensions.Options.Options.Create(new SagaOptions { MaxAttempts = 1 }), NullLogger<SagaCoordinator>.Instance);
        var error = await Record.ExceptionAsync(() => coordinator.ProcessEventAsync(
            A.Fake<IMessageContext>(), new CancelingTimeoutEvent(id.ToString()), cancellation.Token));
        error.ShouldNotBeNull();
        if (throwCancellation) { error.GetBaseException().ShouldBeAssignableTo<OperationCanceledException>(); }
        else { error.GetBaseException().ShouldBeAssignableTo<InvalidOperationException>(); }
        failures.ShouldBe(throwCancellation ? 0 : 1);
    }

    private sealed record CancelingTimeoutEvent(string SagaId) : ISagaEvent
    {
        public string? StepId => null;
    }

    private sealed record TimeoutFailureChoice(bool ThrowCancellation);

    private sealed class CancelingTimeoutSaga(MeasuredState state, IDispatcher dispatcher,
        ILogger<CancelingTimeoutSaga> logger, CancellationTokenSource cancellation, TimeoutFailureChoice failure)
        : SagaBase<MeasuredState>(state, dispatcher, logger), ISagaTimeout<CancelingTimeoutEvent>
    {
        public override bool HandlesEvent(object eventMessage) => false;
        public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken) =>
            Task.FromResult(SagaEventOutcome.Declined);
        public Task HandleTimeoutAsync(CancelingTimeoutEvent message, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            if (!failure.ThrowCancellation) { throw new InvalidOperationException("Unrelated handler failure."); }
            throw new OperationCanceledException(cancellationToken);
        }
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(-10, false)]
    [InlineData(10, true)]
    [RequiresUnreferencedCode("Exercises runtime saga persistence with a JSON reload.")]
    [RequiresDynamicCode("Exercises runtime saga persistence with a JSON reload.")]
    public async Task MeasureLifetimeAcrossPersistedReload(int elapsedMinutes, bool unknownStart)
    {
        var durations = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == SagaMetrics.MeterName && instrument.Name == "dispatch.saga.duration")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(MeasuredSaga))) { durations.Add(value); }
            }
        });
        listener.Start();
        var clock = new LifetimeClock();
        var store = A.Fake<ISagaStore>();
        var id = Guid.NewGuid();
        string? persisted = null;
        A.CallTo(() => store.LoadAsync<MeasuredState>(id, A<CancellationToken>._))
            .ReturnsLazily(() => persisted is null ? null : JsonSerializer.Deserialize<MeasuredState>(persisted));
        A.CallTo(() => store.SaveAsync(A<MeasuredState>._, A<CancellationToken>._))
            .Invokes(call => persisted = JsonSerializer.Serialize(call.GetArgument<MeasuredState>(0)));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(A.Fake<IDispatcher>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        var manager = new SagaManager(store, provider, NullLoggerFactory.Instance);
        await manager.HandleEventAsync<MeasuredSaga, MeasuredState>(id, new MeasuredEvent { SagaId = id.ToString() }, CancellationToken.None);
        durations.ShouldBeEmpty();
        if (unknownStart)
        {
            var previous = JsonSerializer.Deserialize<MeasuredState>(persisted.ShouldNotBeNull())!;
            previous.StartedAt = null;
            persisted = JsonSerializer.Serialize(previous);
        }
        clock.UtcNow += TimeSpan.FromMinutes(elapsedMinutes);
        await manager.HandleEventAsync<MeasuredSaga, MeasuredState>(id,
            new MeasuredEvent { SagaId = id.ToString(), Complete = true }, CancellationToken.None);
        if (unknownStart || elapsedMinutes < 0)
        {
            durations.ShouldBeEmpty();
        }
        else
        {
            durations.ShouldBe([600_000d]);
        }
    }

    private sealed class LifetimeClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [RequiresUnreferencedCode("Exercises runtime saga creation and persistence.")]
    [RequiresDynamicCode("Exercises runtime saga creation and persistence.")]
    public async Task CountLifecycleTransitionsOnlyAfterAcknowledgedSave(bool saveFails, bool useCoordinator)
    {
        var counters = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == SagaMetrics.MeterName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(MeasuredSaga)))
                {
                    counters[instrument.Name] = counters.GetValueOrDefault(instrument.Name) + value;
                }
            }
        });
        listener.Start();
        var store = A.Fake<ISagaStore>();
        var id = Guid.NewGuid();
        A.CallTo(() => store.LoadAsync<MeasuredState>(id, A<CancellationToken>._)).Returns((MeasuredState?)null);
        if (saveFails)
        {
            A.CallTo(() => store.SaveAsync(A<MeasuredState>._, A<CancellationToken>._))
                .ThrowsAsync(new InvalidOperationException("Save refused."));
        }

        var services = new ServiceCollection();
        services.AddSingleton(A.Fake<IDispatcher>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        var manager = new SagaManager(store, provider, NullLoggerFactory.Instance);
        var message = new MeasuredEvent { SagaId = id.ToString(), Complete = true };
        using var coordinator = new SagaCoordinator(provider, store,
            Microsoft.Extensions.Options.Options.Create(new SagaOptions()), NullLogger<SagaCoordinator>.Instance);
        var info = new SagaInfo(typeof(MeasuredSaga), typeof(MeasuredState));
        info.StartsWith<MeasuredEvent>();
        var context = A.Fake<IMessageContext>();
        A.CallTo(() => context.MessageId).Returns(Guid.NewGuid().ToString());
        Task ExecuteAsync() => useCoordinator
            ? coordinator.HandleEventInternalAsync<MeasuredSaga, MeasuredState>(context, message, info, CancellationToken.None)
            : manager.HandleEventAsync<MeasuredSaga, MeasuredState>(id, message, CancellationToken.None);
        if (saveFails)
        {
            await Should.ThrowAsync<InvalidOperationException>(ExecuteAsync);
        }
        else
        {
            await ExecuteAsync();
        }

        counters.GetValueOrDefault("dispatch.saga.started_total").ShouldBe(saveFails ? 0 : 1);
        counters.GetValueOrDefault("dispatch.saga.completed_total").ShouldBe(saveFails ? 0 : 1);
    }

    [Fact]
    [RequiresUnreferencedCode("Loads an isolated copy to exercise cold instrument publication.")]
    public void PreserveExecutionWhenColdInstrumentPublicationThrows()
    {
        var publications = 0;
        var armed = false;
        // Initialize the shared test assembly before arming; only the isolated copy is cold.
        _ = SagaMetrics.HandlerDurationEnabled;
        using var listener = new MeterListener();
        var isolated = new AssemblyLoadContext("SagaTelemetryColdPublication", isCollectible: true);
        try
        {
            listener.InstrumentPublished = (instrument, _) =>
            {
                if (armed && instrument.Meter.Name == SagaMetrics.MeterName)
                {
                    publications++;
                    throw new ApplicationException("Deliberate publication failure.");
                }
            };
            // Start before loading the isolated assembly: its metrics have never been initialized.
            // Existing instruments from other tests must not trigger this listener during Start.
            listener.Start();
            armed = true;
            var assembly = isolated.LoadFromAssemblyPath(typeof(SagaMetrics).Assembly.Location);
            var helper = assembly.GetType("Excalibur.Saga.Telemetry.SagaHandlerTelemetry", throwOnError: true)!;
            var measure = helper.GetMethod("MeasureHandler", BindingFlags.NonPublic | BindingFlags.Static)!;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var scope = measure.Invoke(null, [nameof(MeasuredSaga)]);
                scope.ShouldNotBeNull();
                ((IDisposable)scope).Dispose();
            }

            publications.ShouldBeGreaterThan(0);
        }
        finally
        {
            isolated.Unload();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [RequiresUnreferencedCode("Exercises the runtime saga manager.")]
    [RequiresDynamicCode("Exercises the runtime saga manager.")]
    public async Task ObserveHandlerDurationThroughExecutionIncludingFailure(bool fail, bool listenerThrows, bool useCoordinator)
    {
        var measurements = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == SagaMetrics.MeterName
                && instrument.Name == "dispatch.saga.handler_duration")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(MeasuredSaga)))
                {
                    measurements.Add(value);
                    if (listenerThrows)
                    {
                        throw new ApplicationException("Deliberate listener failure.");
                    }
                }
            }
        });
        listener.Start();

        var store = A.Fake<ISagaStore>();
        var sagaId = Guid.NewGuid();
        A.CallTo(() => store.LoadAsync<MeasuredState>(sagaId, A<CancellationToken>._))
            .Returns(new MeasuredState { SagaId = sagaId });
        var services = new ServiceCollection();
        services.AddSingleton(A.Fake<IDispatcher>());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        using var provider = services.BuildServiceProvider();
        var manager = new SagaManager(store, provider, NullLoggerFactory.Instance);
        using var coordinator = new SagaCoordinator(provider, store,
            Microsoft.Extensions.Options.Options.Create(new SagaOptions()), NullLogger<SagaCoordinator>.Instance);
        var message = new MeasuredEvent { SagaId = sagaId.ToString(), Fail = fail };
        var info = new SagaInfo(typeof(MeasuredSaga), typeof(MeasuredState));
        info.StartsWith<MeasuredEvent>();
        var context = A.Fake<IMessageContext>();
        A.CallTo(() => context.MessageId).Returns(Guid.NewGuid().ToString());
        Task ExecuteAsync() => useCoordinator
            ? coordinator.HandleEventInternalAsync<MeasuredSaga, MeasuredState>(context, message, info, CancellationToken.None)
            : manager.HandleEventAsync<MeasuredSaga, MeasuredState>(sagaId, message, CancellationToken.None);

        if (fail)
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(ExecuteAsync);
            error.Message.ShouldBe("Deliberate handler failure.");
            A.CallTo(() => store.SaveAsync(A<MeasuredState>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
        else
        {
            await ExecuteAsync();
            A.CallTo(() => store.SaveAsync(A<MeasuredState>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        }

        measurements.Count.ShouldBe(1);
        measurements[0].ShouldBeGreaterThanOrEqualTo(0);
    }

    private sealed class MeasuredState : SagaState;

    private sealed class MeasuredEvent : ISagaEvent
    {
        public string SagaId { get; init; } = string.Empty;
        public string? StepId { get; init; }
        public bool Fail { get; init; }
        public bool Complete { get; init; }
    }

    private sealed class MeasuredSaga(MeasuredState state, IDispatcher dispatcher, ILogger<MeasuredSaga> logger)
        : SagaBase<MeasuredState>(state, dispatcher, logger)
    {
        public override bool HandlesEvent(object eventMessage) => eventMessage is MeasuredEvent;

        public override Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
        {
            if (eventMessage is MeasuredEvent { Fail: true })
            {
                throw new InvalidOperationException("Deliberate handler failure.");
            }

            if (eventMessage is MeasuredEvent { Complete: true })
            {
                State.Completed = true;
            }

            return Task.FromResult(SagaEventOutcome.Handled);
        }
    }
}
