// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Subscriptions;
using Excalibur.EventSourcing.InMemory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class LiveSubscriptionBoundedReaderShould
{
    [Theory]
    [InlineData(SubscriptionStartPosition.Beginning)]
    [InlineData(SubscriptionStartPosition.Position)]
    [InlineData(SubscriptionStartPosition.End)]
    public async Task RefuseEveryStartModeWhenOuterStoreDeniesBoundedReads(SubscriptionStartPosition mode)
    {
        var store = A.Fake<IEventStore>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        // A legacy head probe cannot establish the bounded-reader contract.
        A.CallTo(() => store.GetService(typeof(IEventStoreVersionProbe))).Returns(A.Fake<IEventStoreVersionProbe>());
        await using var subscription = Create(store, mode);
        await Should.ThrowAsync<NotSupportedException>(() => subscription.SubscribeAsync(
            "id", "Order", _ => Task.CompletedTask, CancellationToken.None));
        A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ApplyBufferSizeAtTheReaderBeforeMaterializingHistory()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", -1, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long _, int count, CancellationToken _) =>
            {
                observed.TrySetResult(count);
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
            });
        A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                observed.TrySetResult(-1);
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
            });
        await using var subscription = Create(store, SubscriptionStartPosition.Beginning);
        await subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None);
        var count = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        count.ShouldBe(3);
        A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task CaptureTenantBeforeCapabilityResolutionAndRetainItForHeadAndPages()
    {
        var context = A.Fake<ITenantContext>();
        var currentTenant = "A";
        A.CallTo(() => context.TenantId).ReturnsLazily(() => currentTenant);
        A.CallTo(() => context.HasTenant).Returns(true);
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).ReturnsLazily(() =>
        {
            currentTenant = "a";
            return reader;
        });
        string? headTenant = null;
        A.CallTo(() => reader.GetHeadAsync(A<KeyedTenantPartition>._, "id", "Order", A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition tenant, string _, string _, CancellationToken _) =>
            {
                headTenant = tenant.TenantId;
                return ValueTask.FromResult(7L);
            });
        var observed = new TaskCompletionSource<(string Tenant, long Cursor)>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition tenant, string _, string _, long cursor, int _, CancellationToken _) =>
            {
                observed.TrySetResult((tenant.TenantId, cursor));
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
            });
        await using var subscription = new EventStoreLiveSubscription(store, A.Fake<IEventSerializer>(),
            new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.End, PollingInterval = TimeSpan.FromMilliseconds(1) },
            NullLogger<EventStoreLiveSubscription>.Instance, context);
        await subscription.SubscribeAsync("id", "Order", _ => Task.CompletedTask, CancellationToken.None);
        var page = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        headTenant.ShouldBe("A");
        page.Tenant.ShouldBe("A");
        page.Cursor.ShouldBe(7);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("type")]
    [InlineData("id")]
    [InlineData("gap")]
    [InlineData("oversize")]
    public async Task RejectTheWholeMalformedPageBeforeDecodingAnyPrefix(string fault)
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var first = new StoredEvent("e0", "id", "Order", "Event", [], null, 0, DateTimeOffset.UtcNow)
            { TenantId = KeyedTenantPartition.Untenanted.TenantId };
        var second = first with { EventId = "e1", Version = 1 };
        second = fault switch
        {
            "tenant" => second with { TenantId = first.TenantId + " " },
            "type" => second with { AggregateType = "order" },
            "id" => second with { AggregateId = "id " },
            "gap" => second with { Version = 2 },
            _ => second
        };
        IReadOnlyList<StoredEvent> page = fault == "oversize"
            ? [first, second, first with { Version = 2 }, first with { Version = 3 }]
            : [first, second];
        var retried = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long cursor, int _, CancellationToken _) =>
            {
                if (++calls > 1) { retried.TrySetResult(cursor); }
                return ValueTask.FromResult(page);
            });
        await using var subscription = new EventStoreLiveSubscription(store, serializer,
            new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.Beginning, BufferSize = 3, PollingInterval = TimeSpan.FromMilliseconds(1) },
            NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
        var deliveries = 0;
        await subscription.SubscribeAsync("id", "Order", _ => { deliveries++; return Task.CompletedTask; }, CancellationToken.None);
        var cursor = await retried.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        cursor.ShouldBe(-1);
        deliveries.ShouldBe(0);
        A.CallTo(() => serializer.ResolveType(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task DeliverAnAppendBetweenEndObservationAndRunInstallation()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        (await store.AppendAsync("id", "Order", [new SubscriptionObserved("old")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        var inner = (IEventStoreStreamReader)((IEventStore)store).GetService(typeof(IEventStoreStreamReader))!;
        var reader = A.Fake<IEventStoreStreamReader>();
        var outer = A.Fake<IEventStore>();
        A.CallTo(() => outer.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var headObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.GetHeadAsync(A<KeyedTenantPartition>._, "id", "Order", A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition tenant, string id, string type, CancellationToken token) =>
                new ValueTask<long>(ObserveHeadAsync(tenant, id, type, token)));
        async Task<long> ObserveHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken token)
        {
            var head = await inner.GetHeadAsync(tenant, id, type, token);
            headObserved.TrySetResult();
            await releaseHead.Task.WaitAsync(token);
            return head;
        }
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition tenant, string id, string type, long cursor, int bound, CancellationToken token) =>
                inner.LoadPageAsync(tenant, id, type, cursor, bound, token));
        await using var subscription = new EventStoreLiveSubscription(outer,
            new AotJsonEventSerializer(LiveSubscriptionJson.Default, typeof(SubscriptionObserved)),
            new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.End, PollingInterval = TimeSpan.FromMilliseconds(1) },
            NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
        var delivered = new TaskCompletionSource<IReadOnlyList<IDomainEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = subscription.SubscribeAsync("id", "Order", events => { delivered.TrySetResult(events); return Task.CompletedTask; }, CancellationToken.None);
        try
        {
            await headObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            (await store.AppendAsync("id", "Order", [new SubscriptionObserved("between")], 0, CancellationToken.None)).Success.ShouldBeTrue();
        }
        finally { releaseHead.TrySetResult(); }
        await starting.WaitAsync(TimeSpan.FromSeconds(30));
        var events = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        events.Count.ShouldBe(1);
        events[0].ShouldBeOfType<SubscriptionObserved>().Value.ShouldBe("between");
    }

    [Fact]
    public async Task ReplaySuccessfulEarlierBatchesAfterHandlerFailureAndRetainCapturedBounds()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        var serializer = A.Fake<IEventSerializer>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var page = Enumerable.Range(0, 3).Select(index => new StoredEvent($"e{index}", "id", "Order", "Event",
            [(byte)index], null, index, DateTimeOffset.UtcNow) { TenantId = KeyedTenantPartition.Untenanted.TenantId }).ToArray();
        A.CallTo(() => serializer.ResolveType("Event")).Returns(typeof(SubscriptionObserved));
        A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, typeof(SubscriptionObserved)))
            .ReturnsLazily((byte[] data, Type _) => new SubscriptionObserved(data[0].ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var readCursors = new List<long>();
        var readBounds = new List<int>();
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "id", "Order", A<long>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((KeyedTenantPartition _, string _, string _, long cursor, int bound, CancellationToken _) =>
            {
                readCursors.Add(cursor);
                readBounds.Add(bound);
                if (cursor == 2) { advanced.TrySetResult(); }
                return ValueTask.FromResult<IReadOnlyList<StoredEvent>>(cursor == 2 ? [] : page);
            });
        var options = new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.Beginning, BufferSize = 3, MaxBatchSize = 2, PollingInterval = TimeSpan.FromMilliseconds(1) };
        await using var subscription = new EventStoreLiveSubscription(store, serializer, options,
            NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
        var batches = new List<string>();
        await subscription.SubscribeAsync("id", "Order", events =>
        {
            batches.Add(string.Join(",", events.Cast<SubscriptionObserved>().Select(item => item.Value)));
            options.BufferSize = 1;
            options.MaxBatchSize = 1;
            return batches.Count == 2 ? Task.FromException(new InvalidOperationException("reject second batch once")) : Task.CompletedTask;
        }, CancellationToken.None);
        await advanced.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        string[] expectedBatches = ["0,1", "2", "0,1", "2"];
        long[] expectedCursors = [-1, -1, 2];
        batches.ShouldBe(expectedBatches);
        readCursors.Take(3).ShouldBe(expectedCursors);
        readBounds.ShouldAllBe(bound => bound == 3);
    }

    private static EventStoreLiveSubscription Create(IEventStore store, SubscriptionStartPosition mode) => new(
        store, A.Fake<IEventSerializer>(),
        new EventSubscriptionOptions { StartPosition = mode, BufferSize = 3, MaxBatchSize = 2, PollingInterval = TimeSpan.FromMilliseconds(1) },
        NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
}
