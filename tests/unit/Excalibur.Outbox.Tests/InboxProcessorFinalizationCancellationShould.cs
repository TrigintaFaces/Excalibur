// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
public sealed class InboxProcessorFinalizationCancellationShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecordCompletedHandlerAfterCancellation_WithoutDispatchingItAgain(bool leased, bool batchTimeout)
    {
        await using var harness = await Harness.CreateAsync(leased, batchTimeout);

        await harness.DrainAsync(harness.Caller.Token);

        harness.DispatchCount.ShouldBe(1, "the handler must have run before cancellation");
        harness.DispatchToken.IsCancellationRequested.ShouldBeTrue();
        harness.Caller.IsCancellationRequested.ShouldBe(!batchTimeout,
            "the timeout arm must expire the batch while the host remains running");
        harness.DedupWritten.ShouldBeTrue("completed work must first be recorded in deduplication");
        harness.FinalizationAttempts.ShouldBe(1);
        harness.FinalizationWasAlreadyCancelled.ShouldBeFalse();
        harness.DedupWasWrittenBeforeFinalization.ShouldBeTrue();
        (await harness.GetEntryAsync())!.Status.ShouldBe(InboxStatus.Processed);

        await harness.DrainAsync(CancellationToken.None);

        harness.DispatchCount.ShouldBe(1, "a later retry drain must not repeat completed work");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizeAKnownDuplicateAfterCallerCancellation(bool leased)
    {
        await using var harness = await Harness.CreateAsync(leased, batchTimeout: false, duplicate: true);

        await harness.DrainAsync(harness.Caller.Token);

        harness.Caller.IsCancellationRequested.ShouldBeTrue();
        harness.DispatchCount.ShouldBe(0);
        harness.FinalizationAttempts.ShouldBe(1);
        harness.FinalizationWasAlreadyCancelled.ShouldBeFalse();
        (await harness.GetEntryAsync())!.Status.ShouldBe(InboxStatus.Processed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAStalledCooperativeFinalization_WithoutChargingAHandlerFailure(bool leased)
    {
        await using var harness = await Harness.CreateAsync(leased, batchTimeout: false, blockFinalization: true);

        await harness.DrainAsync(harness.Caller.Token);

        harness.DispatchCount.ShouldBe(1);
        harness.FinalizationAttempts.ShouldBe(1);
        harness.FinalizationWasAlreadyCancelled.ShouldBeFalse();
        harness.FinalizationCancellationObserved.ShouldBeTrue(
            "an independent token must still bound a store that waits until cancellation");
        var entry = await harness.GetEntryAsync();
        entry!.Status.ShouldNotBe(InboxStatus.Processed);
        entry.RetryCount.ShouldBe(1, "a finalization timeout is not a handler failure");
    }

    private sealed record CompletionProbeMessage(string Id) : IDispatchEvent;

    private sealed class Harness : IAsyncDisposable
    {
        private const string MessageId = "inbox-finalization-cancellation";
        private const string HandlerType = "CompletionProbeHandler";
        private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(1);
        private readonly ServiceProvider _services;
        private readonly IInboxStore _inner;
        private InboxProcessor _processor = null!;

        private Harness(ServiceProvider services, IInboxStore inner)
        {
            _services = services;
            _inner = inner;
        }

        public CancellationTokenSource Caller { get; } = new();
        public int DispatchCount { get; private set; }
        public CancellationToken DispatchToken { get; private set; }
        public bool DedupWritten { get; private set; }
        public int FinalizationAttempts { get; private set; }
        public bool FinalizationWasAlreadyCancelled { get; private set; }
        public bool DedupWasWrittenBeforeFinalization { get; private set; }
        public bool FinalizationCancellationObserved { get; private set; }

        public static async Task<Harness> CreateAsync(
            bool leased, bool batchTimeout, bool duplicate = false, bool blockFinalization = false)
        {
            MessageTypeRegistry.RegisterType<CompletionProbeMessage>();
            var dispatcher = A.Fake<IDispatcher>();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddInMemoryInboxStore();
            services.AddScoped(_ => dispatcher);
            var provider = services.BuildServiceProvider();
            var inner = provider.GetRequiredKeyedService<IInboxStore>("inmemory");
            var harness = new Harness(provider, inner);
            var store = A.Fake<IInboxStore>(options =>
            {
                options.Wrapping(inner).Implements<IInboxStoreAdmin>();
                if (leased)
                {
                    options.Implements<ILeasedInboxStore>();
                }
            });

            A.CallTo(() => ((IInboxStoreAdmin)store).GetAllTenantsRecoveryEntriesAsync(
				A<DateTimeOffset?>._, A<int>._, A<CancellationToken>._))
                .ReturnsLazily((DateTimeOffset? olderThan, int batchSize, CancellationToken token) =>
                    ((IInboxStoreAdmin)inner).GetAllTenantsRecoveryEntriesAsync(olderThan, batchSize, token));
            A.CallTo(() => store.MarkProcessedAsync(A<string>._, A<string>._, A<CancellationToken>._))
                .ReturnsLazily((string messageId, string handlerType, CancellationToken token) =>
                    new ValueTask(harness.FinalizeAsync(blockFinalization, token)));
            A.CallTo(() => ((IInboxStoreAdmin)store).RecordRecoveryDispositionAsync(A<KeyedTenantPartition>._,
                    A<string>._, A<string>._, A<int>._, A<InboxRecoveryDisposition>._, A<bool>._, A<string>._, A<CancellationToken>._))
                .ReturnsLazily((KeyedTenantPartition tenant, string id, string handler, int count,
                    InboxRecoveryDisposition disposition, bool recordFailure, string error, CancellationToken token) =>
                    ((IInboxStoreAdmin)inner).RecordRecoveryDispositionAsync(tenant, id, handler, count, disposition, recordFailure, error, token));
            if (leased)
            {
                A.CallTo(() => ((ILeasedInboxStore)store).RecordRecoveryDispositionAsync(A<string>._,
                        A<string>._, A<InboxRetryLease>._, A<InboxRecoveryDisposition>._, A<bool>._, A<string>._, A<CancellationToken>._))
                    .ReturnsLazily((string id, string handler, InboxRetryLease lease,
                        InboxRecoveryDisposition disposition, bool recordFailure, string error, CancellationToken token) =>
                        ((ILeasedInboxStore)inner).RecordRecoveryDispositionAsync(id, handler, lease, disposition, recordFailure, error, token));
                A.CallTo(() => ((ILeasedInboxStore)store).TryAcquireLeaseAsync(
                        A<string>._, A<string>._, A<TimeSpan>._, A<CancellationToken>._))
                    .ReturnsLazily((string messageId, string handlerType, TimeSpan duration, CancellationToken token) =>
                        ((ILeasedInboxStore)inner).TryAcquireLeaseAsync(messageId, handlerType, duration, token));
                A.CallTo(() => ((ILeasedInboxStore)store).TryAcquireRecoveryLeaseAsync(
                        A<string>._, A<string>._, A<TimeSpan>._, A<DateTimeOffset>._, A<CancellationToken>._))
                    .ReturnsLazily((string messageId, string handlerType, TimeSpan duration, DateTimeOffset cutoff, CancellationToken token) =>
                        ((ILeasedInboxStore)inner).TryAcquireRecoveryLeaseAsync(messageId, handlerType, duration, cutoff, token));
                A.CallTo(() => ((ILeasedInboxStore)store).FailRetryAsync(
                        A<string>._, A<string>._, A<InboxRetryLease>._, A<string>._, A<DateTimeOffset?>._, A<CancellationToken>._))
                    .ReturnsLazily((string messageId, string handlerType, InboxRetryLease lease, string error, DateTimeOffset? next, CancellationToken token) =>
                        ((ILeasedInboxStore)inner).FailRetryAsync(messageId, handlerType, lease, error, next, token));
                A.CallTo(() => ((ILeasedInboxStore)store).CompleteAsync(
                        A<string>._, A<string>._, A<LeaseToken>._, A<CancellationToken>._))
                    .ReturnsLazily((string messageId, string handlerType, LeaseToken lease, CancellationToken token) =>
                        new ValueTask<bool>(harness.CompleteAsync(lease, blockFinalization, token)));
            }

            var dedup = A.Fake<IDeduplicationStore>();
            A.CallTo(() => dedup.ContainsAsync(A<string>._, A<CancellationToken>._))
                .ReturnsLazily(() =>
                {
                    if (duplicate)
                    {
                        harness.Caller.Cancel();
                    }
                    return Task.FromResult(duplicate || harness.DedupWritten);
                });
            A.CallTo(() => dedup.AddAsync(A<string>._, A<TimeSpan?>._, A<CancellationToken>._))
                .ReturnsLazily((string messageId, TimeSpan? expiry, CancellationToken token) =>
                {
                    token.ThrowIfCancellationRequested();
                    harness.DedupWritten = true;
                    return Task.CompletedTask;
                });
            A.CallTo(() => dispatcher.DispatchAsync(
                    A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
                .ReturnsLazily((IDispatchMessage message, IMessageContext context, CancellationToken token) =>
                    new ValueTask<IMessageResult>(harness.HandleAsync(batchTimeout, token)));

            await inner.CreateEntryAsync(MessageId, HandlerType, typeof(CompletionProbeMessage).Name,
                JsonSerializer.SerializeToUtf8Bytes(new CompletionProbeMessage(MessageId)),
                new Dictionary<string, object>(StringComparer.Ordinal), CancellationToken.None);
            await inner.MarkFailedAsync(MessageId, HandlerType, "seeded failure", CancellationToken.None);
            (await harness.GetEntryAsync())!.LastAttemptAt = DateTimeOffset.UtcNow.AddHours(-1);

            harness._processor = new InboxProcessor(Options.Create(new DeliveryInboxOptions
            {
                MaxAttempts = 3,
                Capacity = { QueueCapacity = 1, ProducerBatchSize = 1, ConsumerBatchSize = 1,
                    PerRunTotal = 1, ParallelProcessingDegree = 1 },
                BatchTuning = { BatchProcessingTimeout = BatchTimeout },
            }), store, MeteredServiceProvider.With(provider), new DispatchJsonSerializer(),
                NullLogger<InboxProcessor>.Instance, PassThroughCircuitBreakerRegistry.Instance,
                deadLetterQueue: NullDeadLetterQueue.Instance, deduplicationStore: dedup);
            harness._processor.Init("finalization-cancellation-probe");
            return harness;
        }

        public async Task DrainAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _processor.DispatchPendingMessagesAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                // The drain may still report cancellation after recording the completed handler.
            }
        }

        public ValueTask<InboxEntry?> GetEntryAsync() =>
            _inner.GetEntryAsync(MessageId, HandlerType, CancellationToken.None);

        private async Task<IMessageResult> HandleAsync(bool batchTimeout, CancellationToken token)
        {
            DispatchCount++;
            DispatchToken = token;
            if (batchTimeout)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => cancelled.TrySetResult());
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                Caller.Cancel();
            }
            return MessageResult.Success();
        }

        private async Task ObserveFinalizationAsync(bool blockFinalization, CancellationToken token)
        {
            FinalizationAttempts++;
            FinalizationWasAlreadyCancelled = token.IsCancellationRequested;
            DedupWasWrittenBeforeFinalization = DedupWritten;
            token.ThrowIfCancellationRequested();
            if (blockFinalization)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    FinalizationCancellationObserved = true;
                    throw;
                }
            }
        }

        private async Task FinalizeAsync(bool blockFinalization, CancellationToken token)
        {
            await ObserveFinalizationAsync(blockFinalization, token);
            await _inner.MarkProcessedAsync(MessageId, HandlerType, token);
        }

        private async Task<bool> CompleteAsync(LeaseToken lease, bool blockFinalization, CancellationToken token)
        {
            await ObserveFinalizationAsync(blockFinalization, token);
            return await ((ILeasedInboxStore)_inner).CompleteAsync(MessageId, HandlerType, lease, token);
        }

        public async ValueTask DisposeAsync()
        {
            await _processor.DisposeAsync();
            await _services.DisposeAsync();
            Caller.Dispose();
        }
    }
}
