// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Saga.Tests.Orchestration;

public sealed partial class SagaAtomicCoordinatorRetryShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CountFailedDispatchOnlyAfterRetriesFinish(bool recovers, bool cancel)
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
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(ProbeSaga))) { failures += value; }
            }
        });
        listener.Start();
        var store = A.Fake<ISagaAtomicTransitionStore>();
        A.CallTo(() => store.LoadSnapshotAsync(A<SagaScopeIdentity>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult<SagaDurableSnapshot?>(null));
        var commits = 0;
        A.CallTo(() => store.CommitAsync(A<SagaPreparedTransition>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                commits++;
                return ValueTask.FromResult(recovers && commits == 2
                    ? new SagaTransitionCommitResult(SagaTransitionCommitOutcome.AlreadyCommitted, 1)
                    : new SagaTransitionCommitResult(SagaTransitionCommitOutcome.Unknown, null) { Failure = new IOException("Lost reply.") });
            });
        using var cancellation = new CancellationTokenSource();
        var counter = new Counter
        {
            OnHandle = cancel ? () =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            } : null,
        };
        using var provider = CreateProvider(store, counter);
        using var coordinator = CreateCoordinator(provider);
        Task ExecuteAsync() => coordinator.ProcessEventAsync(CreateContext(), new ProbeEvent(Guid.NewGuid().ToString()), cancellation.Token);
        if (cancel) { await Should.ThrowAsync<OperationCanceledException>(ExecuteAsync); }
        else if (recovers) { await ExecuteAsync(); }
        else { await Should.ThrowAsync<IOException>(ExecuteAsync); }

        commits.ShouldBe(cancel ? 0 : 2);
        counter.Handlers.ShouldBe(1);
        failures.ShouldBe(recovers || cancel ? 0 : 1);
    }

    [Theory]
    [InlineData(false, SagaTransitionCommitOutcome.Committed)]
    [InlineData(true, SagaTransitionCommitOutcome.AlreadyCommitted)]
    [InlineData(false, SagaTransitionCommitOutcome.VersionConflict)]
    [InlineData(false, SagaTransitionCommitOutcome.DeliveryAlreadyCommitted)]
    public async Task CountAcknowledgedAtomicLifecycleOnceAcrossReentry(bool unknownFirst, SagaTransitionCommitOutcome outcome)
    {
        var measurements = new Dictionary<string, long>();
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
                if (tag.Key == "saga_type" && Equals(tag.Value, nameof(ProbeSaga)))
                {
                    measurements[instrument.Name] = measurements.GetValueOrDefault(instrument.Name) + value;
                }
            }
        });
        listener.Start();
        var store = A.Fake<ISagaAtomicTransitionStore>();
        var reads = 0;
        A.CallTo(() => store.LoadSnapshotAsync(A<SagaScopeIdentity>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult<SagaDurableSnapshot?>(++reads == 1 ? null
                : new SagaDurableSnapshot(Guid.NewGuid(), 1, 0, 0, false, "{}"u8.ToArray(), null)));
        var commits = 0;
        A.CallTo(() => store.CommitAsync(A<SagaPreparedTransition>._, A<CancellationToken>._))
            .ReturnsLazily(() => ValueTask.FromResult(unknownFirst && ++commits == 1
                ? new SagaTransitionCommitResult(SagaTransitionCommitOutcome.Unknown, null) { Failure = new IOException("Lost reply.") }
                : new SagaTransitionCommitResult(outcome, 1)));
        Counter counter = null!;
        counter = new Counter { OnHandle = () => counter.State.ShouldNotBeNull().Completed = true };
        using var provider = CreateProvider(store, counter);
        var executor = new SagaAtomicAttemptExecutor(provider, provider.GetRequiredService<ISagaStore>(),
            static (_, message) => Guid.Parse(message.SagaId), "#msg:", NullLogger.Instance);
        var attempt = new SagaAtomicAttemptExecutor.AtomicAttemptScope();
        var message = new ProbeEvent(Guid.NewGuid().ToString());
        var context = CreateContext();
        var info = new SagaInfo(typeof(ProbeSaga), typeof(ProbeState));
        info.StartsWith<ProbeEvent>();
        var policy = provider.GetRequiredService<SagaAtomicPreparationPolicy>();
        Task EnterAsync() => executor.HandleAtomicAttemptAsync<ProbeSaga, ProbeState>(attempt, policy,
            context, message, info, state => new ProbeSaga(state, provider.GetRequiredService<IDispatcher>(), counter),
            (saga, token) => saga.HandleAsync(message, token), static _ => false, CancellationToken.None);

        if (unknownFirst)
        {
            await Should.ThrowAsync<IOException>(EnterAsync);
            measurements.GetValueOrDefault("dispatch.saga.started_total").ShouldBe(0);
            measurements.GetValueOrDefault("dispatch.saga.completed_total").ShouldBe(0);
        }

        if (outcome is SagaTransitionCommitOutcome.VersionConflict or SagaTransitionCommitOutcome.DeliveryAlreadyCommitted)
        {
            if (outcome == SagaTransitionCommitOutcome.VersionConflict)
            {
                await Should.ThrowAsync<Excalibur.Data.ConcurrencyException>(EnterAsync);
            }
            else { await EnterAsync(); }
            measurements.GetValueOrDefault("dispatch.saga.started_total").ShouldBe(0);
            measurements.GetValueOrDefault("dispatch.saga.completed_total").ShouldBe(0);
            AssertNoLegacyWrites(provider);
            return;
        }

        await EnterAsync();
        await EnterAsync();
        measurements.GetValueOrDefault("dispatch.saga.started_total").ShouldBe(1);
        measurements.GetValueOrDefault("dispatch.saga.completed_total").ShouldBe(1);
        counter.Handlers.ShouldBe(1);
        counter.Preparations.ShouldBe(1);
        AssertNoLegacyWrites(provider);
    }
}
