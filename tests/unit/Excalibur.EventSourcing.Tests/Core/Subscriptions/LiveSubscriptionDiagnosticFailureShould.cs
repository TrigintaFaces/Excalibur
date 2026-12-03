// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class LiveSubscriptionDiagnosticFailureShould
{
    [Theory]
    [InlineData(EventSourcingEventId.SubscriptionStarted, false)]
    [InlineData(EventSourcingEventId.SubscriptionStopped, false)]
    [InlineData(EventSourcingEventId.SubscriptionEventsDelivered, false)]
    [InlineData(EventSourcingEventId.ErasedEventSkipped, false)]
    [InlineData(EventSourcingEventId.SubscriptionPollingError, false)]
    [InlineData(EventSourcingEventId.SubscriptionDeserializationFailed, false)]
    [InlineData(-1, false)]
    [InlineData(EventSourcingEventId.SubscriptionStarted, true)]
    [InlineData(EventSourcingEventId.SubscriptionStopped, true)]
    [InlineData(EventSourcingEventId.SubscriptionEventsDelivered, true)]
    [InlineData(EventSourcingEventId.ErasedEventSkipped, true)]
    [InlineData(EventSourcingEventId.SubscriptionPollingError, true)]
    [InlineData(EventSourcingEventId.SubscriptionDeserializationFailed, true)]
    [InlineData(-1, true)]
    public async Task PreserveLifecycleTombstoneAndPoisonPrefixOutcomes(int fault, bool dispose)
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var page = new[] { Row(0) with { EventType = ErasedEventMarker.EventType, EventData = null }, Row(1), Row(2) };
        var storageFailure = new IOException("Retry this storage failure.");
        var poisonFailure = new InvalidOperationException("Decode fails once.");
        var reads = 0;
        var poisonAttempts = 0;
        var cursors = new List<long>();
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, 3, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long cursor, int _, CancellationToken _) =>
            {
                cursors.Add(cursor);
                if (++reads == 1) { return ValueTask.FromException<IReadOnlyList<StoredEvent>>(storageFailure); }
                if (cursor == 2) { advanced.TrySetResult(); }
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>(page.Where(row => row.Version > cursor).ToArray());
            });
        A.CallTo(() => serializer.ResolveType("Event")).Returns(typeof(SubscriptionObserved));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, typeof(SubscriptionObserved)))
            .ReturnsLazily((byte[] data, Type _) =>
            {
                if (data[0] == 2 && ++poisonAttempts == 1) { throw poisonFailure; }
                return new SubscriptionObserved(data[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
            });
        var logger = new ThrowingLogger(fault);
        await using var subscription = Create(store, serializer, logger);
        var batches = new List<string>();
        await subscription.SubscribeAsync("id", "Order", events =>
        {
            batches.Add(string.Join(',', events.Cast<SubscriptionObserved>().Select(item => item.Value)));
            return Task.CompletedTask;
        }, CancellationToken.None);
        await advanced.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (dispose) { await subscription.DisposeAsync(); }
        else { await subscription.UnsubscribeAsync(CancellationToken.None); }
        string[] expectedBatches = ["1", "2"];
        long[] expectedCursors = [-1, -1, 1, 2];
        batches.ShouldBe(expectedBatches);
        cursors.Take(4).ShouldBe(expectedCursors);
        poisonAttempts.ShouldBe(2);
        logger.FaultAttempts.ShouldBeGreaterThan(0, "the configured failing diagnostic must actually execute");
        if (fault != -1)
        {
            logger.Records.Count(row => row.Id == EventSourcingEventId.SubscriptionPollingError).ShouldBe(1);
            logger.Records.Single(row => row.Id == EventSourcingEventId.SubscriptionPollingError).Error.ShouldBeSameAs(storageFailure);
            logger.Records.Single(row => row.Id == EventSourcingEventId.SubscriptionDeserializationFailed).Error.ShouldBeSameAs(poisonFailure);
            logger.Records.Single(row => row.Id == EventSourcingEventId.SubscriptionStarted).Text.ShouldContain("id");
            logger.Records.Count(row => row.Id == EventSourcingEventId.SubscriptionStopped).ShouldBe(1);
        }
    }

    [Fact]
    public async Task RetryFailedHandlerWithoutSkippingEarlierSuccessfulBatchesWhenErrorLoggingThrows()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, 3, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long cursor, int _, CancellationToken _) =>
            {
                if (cursor == 1) { advanced.TrySetResult(); }
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>(cursor == 1 ? [] : [Row(0), Row(1)]);
            });
        A.CallTo(() => serializer.ResolveType("Event")).Returns(typeof(SubscriptionObserved));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, typeof(SubscriptionObserved)))
            .ReturnsLazily((byte[] data, Type _) => new SubscriptionObserved(data[0].ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var logger = new ThrowingLogger(EventSourcingEventId.SubscriptionPollingError);
        var failure = new InvalidOperationException("The second batch fails once.");
        var delivered = new List<string>();
        await using var subscription = Create(store, serializer, logger);
        await subscription.SubscribeAsync("id", "Order", events =>
        {
            delivered.Add(events.Cast<SubscriptionObserved>().Single().Value);
            return delivered.Count == 2 ? Task.FromException(failure) : Task.CompletedTask;
        }, CancellationToken.None);
        await advanced.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        string[] expected = ["0", "1", "0", "1"];
        delivered.ShouldBe(expected);
        logger.FaultAttempts.ShouldBe(1);
        logger.Records.Single(row => row.Id == EventSourcingEventId.SubscriptionPollingError).Error.ShouldBeSameAs(failure);
    }

    private static StoredEvent Row(byte version) => new("e" + version, "id", "Order", "Event", [version], null, version, DateTimeOffset.UtcNow)
    {
        TenantId = KeyedTenantPartition.Untenanted.TenantId,
    };

    private static EventStoreLiveSubscription Create(IEventStore store, IEventSerializer serializer, ILogger<EventStoreLiveSubscription> logger) =>
        new(store, serializer, new EventSubscriptionOptions
        {
            StartPosition = SubscriptionStartPosition.Beginning, BufferSize = 3,
            MaxBatchSize = 1, PollingInterval = TimeSpan.FromMilliseconds(1),
        }, logger, UntenantedContext.Instance);

    private sealed class ThrowingLogger(int fault) : ILogger<EventStoreLiveSubscription>
    {
        private int _faultAttempts;
        public int FaultAttempts => Volatile.Read(ref _faultAttempts);
        public ConcurrentQueue<(int Id, Exception? Error, string Text)> Records { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel)
        {
            if (fault == -1) { Interlocked.Increment(ref _faultAttempts); throw new InvalidOperationException("IsEnabled failed."); }
            return true;
        }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Records.Enqueue((eventId.Id, exception, formatter(state, exception)));
            if (eventId.Id == fault) { Interlocked.Increment(ref _faultAttempts); throw new InvalidOperationException("Log failed."); }
        }
    }
}
