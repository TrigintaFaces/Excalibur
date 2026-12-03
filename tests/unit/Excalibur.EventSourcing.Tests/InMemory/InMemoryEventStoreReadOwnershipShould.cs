// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Queries;

namespace Excalibur.EventSourcing.Tests.InMemory;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class InMemoryEventStoreReadOwnershipShould
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task IsolateReturnedBuffersFromHistoryAndOtherReads(int route, bool erased)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var events = Enumerable.Range(0, 3).Select(_ => (IDomainEvent)new OwnershipEvent
        {
            EventId = Guid.NewGuid().ToString(),
            AggregateId = "order",
            Metadata = new Dictionary<string, object> { ["source"] = "ownership-test" },
        }).ToArray();
        (await store.AppendAsync("order", "Order", events, -1, CancellationToken.None)).Success.ShouldBeTrue();
        if (erased)
        {
            (await ((IEventStoreErasure)store).EraseEventsAsync("order", "Order", Guid.NewGuid(), CancellationToken.None)).ShouldBe(3);
        }

        var first = await Read(store, route, erased);
        var sibling = await Read(store, route, erased);
        first.Count.ShouldBe(route == 0 ? 3 : 2);
        var expectedData = first[0].EventData!.ToArray();
        var expectedMetadata = first[0].Metadata?.ToArray();
        var otherData = first[1].EventData!.ToArray();
        var original = first[0];
        first[0].EventData![0] ^= 0xff;
        if (!erased)
        {
            first[0].Metadata.ShouldNotBeNull();
            first[0].Metadata![0] ^= 0xff;
        }

        first[1].EventData.ShouldBe(otherData);
        sibling[0].EventData.ShouldBe(expectedData);
        sibling[0].Metadata.ShouldBe(expectedMetadata);
        var reloaded = (await Read(store, route, erased))[0];
        reloaded.EventData.ShouldBe(expectedData);
        reloaded.Metadata.ShouldBe(expectedMetadata);
        reloaded.ShouldNotBeSameAs(original);
        // Record equality checks all scalar fields after substituting the intentionally mutated buffers.
        (reloaded with { EventData = original.EventData, Metadata = original.Metadata }).ShouldBe(original);
    }

    private static ValueTask<IReadOnlyList<StoredEvent>> Read(InMemoryEventStore store, int route, bool erased)
    {
        var query = new InMemoryGlobalStreamQuery(store);
        return route switch
        {
            0 => store.LoadAsync("order", "Order", CancellationToken.None),
            1 => store.LoadAsync("order", "Order", 0, CancellationToken.None),
            2 => Unwrap(query.ReadAllAsync(GlobalStreamPosition.Start, 2, CancellationToken.None)),
            3 => Unwrap(query.ReadByEventTypeAsync(erased ? "$erased" : "Test.EventStore.Ownership", GlobalStreamPosition.Start, 2, CancellationToken.None)),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    private static async ValueTask<IReadOnlyList<StoredEvent>> Unwrap(ValueTask<IReadOnlyList<PositionedEvent>> page) =>
        [.. (await page).Select(p => p.Event)];

    [MessageName("Test.EventStore.Ownership")]
    private sealed class OwnershipEvent : IDomainEvent
    {
        public required string EventId { get; init; }
        public required string AggregateId { get; init; }
        public long Version { get; init; }
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        public IDictionary<string, object>? Metadata { get; init; }
    }
}
