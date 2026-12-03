// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.Tests.InMemory;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class InMemoryStreamReaderShould
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(100)]
    public async Task ReadBoundedConsecutivePagesIncludingErasureMarkers(int size)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var source = Enumerable.Range(0, 7).Select(i => (IDomainEvent)new ReaderEvent(i.ToString())).ToArray();
        (await store.AppendAsync("id", "Order", source, -1, CancellationToken.None)).Success.ShouldBeTrue();
        IEventStore outer = store;
        var reader = outer.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
        (await reader.GetHeadAsync(KeyedTenantPartition.Untenanted, "id", "Order", CancellationToken.None)).ShouldBe(6);
        var all = new List<StoredEvent>();
        var cursor = -1L;
        while (true)
        {
            var page = await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", cursor, size, CancellationToken.None);
            page.Count.ShouldBeLessThanOrEqualTo(size);
            if (page.Count == 0) { break; }
            all.AddRange(page);
            cursor = page[^1].Version;
        }
        all.Select(e => e.EventId).ShouldBe(source.Select(e => e.EventId));
        all.Select(e => e.Version).ShouldBe(Enumerable.Range(0, 7).Select(i => (long)i));
        await ((IEventStoreErasure)store).EraseEventsAsync("id", "Order", Guid.NewGuid(), CancellationToken.None);
        var erased = await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, size, CancellationToken.None);
        erased.Count.ShouldBe(Math.Min(size, 7));
        erased.ShouldAllBe(e => ErasedEventMarker.IsErased(e.EventType));
        (await reader.GetHeadAsync(KeyedTenantPartition.Untenanted, "id", "Order", CancellationToken.None)).ShouldBe(6);
        (await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", long.MaxValue, size, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BindTheAuthorizedPartitionEvenIfAmbientContextChangesDuringAuthorization()
    {
        var context = new ChangingContext { Value = "T" };
        var store = new InMemoryEventStore(context);
        (await store.AppendAsync("id", "Order", [new ReaderEvent("T")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        context.Value = "t";
        (await store.AppendAsync("id", "Order", [new ReaderEvent("T-space"), new ReaderEvent("second")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        context.Value = "T";
        (await store.AppendAsync("id", "order", [new ReaderEvent("other-type")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        IEventStoreStreamReader reader = store;
        context.SwitchAfterRead = "t";
        (await reader.GetHeadAsync(KeyedTenantPartition.Scoped("T"), "id", "Order", CancellationToken.None)).ShouldBe(0);
        context.Value.ShouldBe("t");
        context.Value = "T";
        context.SwitchAfterRead = "t";
        var page = await reader.LoadPageAsync(KeyedTenantPartition.Scoped("T"), "id", "Order", -1, 10, CancellationToken.None);
        page.Count.ShouldBe(1);
        page[0].TenantId.ShouldBe("T");
        page[0].AggregateType.ShouldBe("Order");
        await Should.ThrowAsync<InvalidOperationException>(() => reader.LoadPageAsync(KeyedTenantPartition.Scoped("T"), "id", "Order", -1, 1, CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => reader.GetHeadAsync(KeyedTenantPartition.Scoped("T"), "id", "Order", CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task CopyOnlyRequestedPayloadsAndDetachReturnedBuffers()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        (await store.AppendAsync("id", "Order", Enumerable.Range(0, 256).Select(_ => (IDomainEvent)new ReaderEvent(new string('x', 4096))), -1, CancellationToken.None)).Success.ShouldBeTrue();
        IEventStoreStreamReader reader = store;
        _ = await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, CancellationToken.None);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBeLessThan(64 * 1024, "one row must not copy the entire megabyte stream before truncation");
        page.Count.ShouldBe(1);
        var original = page[0].EventData![0];
        page[0].EventData![0] ^= 0xff;
        var reread = await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, CancellationToken.None);
        reread[0].EventData![0].ShouldBe(original);
    }

    [Theory]
    [InlineData(-2, 1)]
    [InlineData(-1, 0)]
    [InlineData(-1, -1)]
    public async Task RefuseInvalidPageRequests(long cursor, int count)
    {
        IEventStoreStreamReader reader = new InMemoryEventStore(UntenantedContext.Instance);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", cursor, count, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task PreserveEmptyAndCancelledOutcomes()
    {
        IEventStoreStreamReader reader = new InMemoryEventStore(UntenantedContext.Instance);
        (await reader.GetHeadAsync(KeyedTenantPartition.Untenanted, "id", "Order", CancellationToken.None)).ShouldBe(-1);
        (await reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, CancellationToken.None)).ShouldBeEmpty();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => reader.GetHeadAsync(KeyedTenantPartition.Untenanted, "id", "Order", cancellation.Token).AsTask());
        await Should.ThrowAsync<OperationCanceledException>(() => reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, cancellation.Token).AsTask());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RefuseMissingHistoryInsteadOfSkippingToALaterVersion(int removedVersion)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        (await store.AppendAsync("id", "Order", [new ReaderEvent("zero"), new ReaderEvent("one"), new ReaderEvent("two")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        // Fault injection models a missing persisted row; normal erasure must retain its tombstone.
        var field = typeof(InMemoryEventStore).GetField("_events", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var streams = (System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), List<StoredEvent>>)field.GetValue(store)!;
        var rows = streams[(KeyedTenantPartition.Untenanted.TenantId, "id", "Order")];
        lock (rows) { rows.RemoveAt(removedVersion); }
        IEventStoreStreamReader reader = store;
        await Should.ThrowAsync<InvalidOperationException>(() => reader.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 3, CancellationToken.None).AsTask());
    }

    [MessageName("Test.BoundedStream.ReaderEvent")]
    private sealed record ReaderEvent(string Text) : DomainEvent;

    // Deliberately violates the ambient-context stability contract to exercise addressing separately
    // from authorization. A second ambient read would redirect the operation to another partition.
    private sealed class ChangingContext : ITenantContext
    {
        internal string Value { get; set; } = "T";
        internal string? SwitchAfterRead { get; set; }
        public bool HasTenant => true;
        public string TenantId
        {
            get
            {
                var result = Value;
                if (SwitchAfterRead is { } next) { Value = next; SwitchAfterRead = null; }
                return result;
            }
        }
    }
}
