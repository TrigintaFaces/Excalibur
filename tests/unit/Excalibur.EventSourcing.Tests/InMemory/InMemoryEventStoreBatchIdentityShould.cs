// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using System.Text.Json.Serialization;

namespace Excalibur.EventSourcing.Tests.InMemory;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class InMemoryEventStoreBatchIdentityShould
{
    [Theory]
    [InlineData("C,B", -1)]
    [InlineData("A,C", -1)]
    [InlineData("B,A", -1)]
    [InlineData("A", -1)]
    [InlineData("B", -1)]
    [InlineData("A,B,C", -1)]
    [InlineData("C,B", 1)]
    [InlineData("A,C", 1)]
    [InlineData("B,A", 1)]
    [InlineData("A", 1)]
    [InlineData("B", 1)]
    [InlineData("A,B,C", 1)]
    public async Task RejectPartialOrReorderedOwnershipWithoutWriting(string ids, long expectedVersion)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        await Append(store, "stream", "Order", [Event("A"), Event("B")], -1);

        var error = await Should.ThrowAsync<ArgumentException>(() =>
            Append(store, "stream", "Order", ids.Split(',').Select(Event), expectedVersion));

        error.ParamName.ShouldBe("events");
        var rows = await store.LoadAsync("stream", "Order", CancellationToken.None);
        rows.Select(row => row.EventId).ShouldBe(["A", "B"]);
        rows.Select(row => row.GlobalPosition).ShouldBe([1L, 2L]);
        var fresh = await Append(store, "stream", "Order", [Event("D")], 1);
        fresh.Outcome.ShouldBe(AppendOutcome.Committed);
        fresh.FirstEventPosition.ShouldBe(3);
    }

    [Fact]
    public async Task RejectASequenceAssembledFromSeparateAppends()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        await Append(store, "stream", "Order", [Event("A")], -1);
        await Append(store, "stream", "Order", [Event("B")], 0);
        await Should.ThrowAsync<ArgumentException>(() =>
            Append(store, "stream", "Order", [Event("A"), Event("B")], -1));
        store.GetEventCount().ShouldBe(2);
    }

    [Fact]
    public async Task StateTheOriginalPositionsOnARetryRatherThanNoPositionAtAll()
    {
        // A retry that lands on AlreadyCommitted must report the SAME global positions the original
        // append reported. Returning null here is permitted by the contract ("cannot state one"), and it
        // is the wrong implementation to exercise that permission in: this store is what a consumer
        // reaches for to test their own read-your-writes retry locally, so a null leaves them with no
        // position to wait for while a relational store would hand them one -- their test would pass
        // against the one implementation that cannot exhibit the behaviour under test.
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        IDomainEvent[] batch = [Event("A"), Event("B")];

        var first = await Append(store, "stream", "Order", batch, -1);
        var retry = await Append(store, "stream", "Order", batch, -1);

        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);

        // Liveness half: the original append really did allocate positions, so a null on retry is a
        // weakening rather than an honest "this store has no global order".
        first.FirstEventPosition.ShouldNotBeNull();
        first.LastEventPosition.ShouldNotBeNull();

        retry.FirstEventPosition.ShouldBe(first.FirstEventPosition);
        retry.LastEventPosition.ShouldBe(first.LastEventPosition);

        store.GetEventCount().ShouldBe(2);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task RecogniseTheWholeOriginalBatchAfterInterveningWrites(long expectedVersion)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        IDomainEvent[] batch = [Event("A"), Event("B")];
        var first = await Append(store, "stream", "Order", batch, -1);
        await Append(store, "stream", "Order", [Event("C")], 1);

        var retry = await Append(store, "stream", "Order", batch, expectedVersion);

        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        retry.NextExpectedVersion.ShouldBe(first.NextExpectedVersion);
        store.GetEventCount().ShouldBe(3);
    }

    [Theory]
    [InlineData("other", "Order")]
    [InlineData("stream", "Other")]
    public async Task RejectIdentityReuseInAnotherQualifiedStream(string id, string type)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        await Append(store, "stream", "Order", [Event("A")], -1);
        await Should.ThrowAsync<ArgumentException>(() => Append(store, id, type, [Event("A")], -1));
        (await store.LoadAsync(id, type, CancellationToken.None)).ShouldBeEmpty();
        store.GetEventCount().ShouldBe(1);
    }

    [Fact]
    public async Task PermitTheSameIdentitiesInIndependentTenants()
    {
        var tenant = A.Fake<ITenantContext>();
        A.CallTo(() => tenant.HasTenant).Returns(true);
        A.CallTo(() => tenant.TenantId).Returns("tenant-a");
        var store = new InMemoryEventStore(tenant);
        await Append(store, "stream", "Order", [Event("A")], -1);
        A.CallTo(() => tenant.TenantId).Returns("tenant-b");
        (await Append(store, "stream", "Order", [Event("A")], -1)).Outcome.ShouldBe(AppendOutcome.Committed);
        store.GetEventCount().ShouldBe(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("A")]
    public async Task RejectInvalidOrRepeatedIdsWithoutConsumingPositions(string? secondId)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        await Should.ThrowAsync<ArgumentException>(() =>
            Append(store, "stream", "Order", [Event("A"), Event(secondId!)], -1));
        store.GetEventCount().ShouldBe(0);
        (await Append(store, "stream", "Order", [Event("A")], -1)).FirstEventPosition.ShouldBe(1);
    }

    [Fact]
    public async Task RejectNullElementsAsABatchArgumentError()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        // The store receives serialized events; a null element is a caller defect it rejects whole.
        var error = await Should.ThrowAsync<ArgumentException>(() =>
            store.AppendAsync("stream", "Order", [.. new IDomainEvent[] { Event("A") }.ToEventData(), null!], -1,
                CancellationToken.None).AsTask());
        error.ParamName.ShouldBe("events");
        store.GetEventCount().ShouldBe(0);
    }

    [Fact]
    public async Task RetainIdentityOwnershipAfterErasureAndResetItOnlyOnClear()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        IDomainEvent[] batch = [Event("A"), Event("B")];
        await Append(store, "stream", "Order", batch, -1);
        await store.EraseEventsAsync("stream", "Order", Guid.NewGuid(), CancellationToken.None);
        var retry = await Append(store, "stream", "Order", batch, 1);
        retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);

        // The retry now states the positions the original append allocated, INCLUDING after erasure.
        // Those positions are still real: erasure tombstones the rows, it does not remove them from the
        // global feed, so a reader told to wait for the last position will reach it. Reporting null here
        // would claim the store cannot state a position when it knows exactly which ones.
        //
        // These two lines previously asserted null. That was not an erasure-specific decision -- before
        // the receipt carried positions, EVERY AlreadyCommitted returned null unconditionally, so there
        // was no contrasting behaviour for the assertion to express. It is inherited, not intended.
        retry.FirstEventPosition.ShouldNotBeNull();
        retry.LastEventPosition.ShouldBe(2);

        var rows = await store.LoadAsync("stream", "Order", CancellationToken.None);
        rows.ShouldAllBe(row => row.EventType == InMemoryEventStore.TombstoneEventType);
        store.Clear();
        var fresh = await Append(store, "stream", "Order", batch, -1);
        fresh.Outcome.ShouldBe(AppendOutcome.Committed);
        fresh.FirstEventPosition.ShouldBe(1);
    }

    [Fact]
    public async Task ReconcileConcurrentIdenticalAppendsExactlyOnce()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        IDomainEvent[] batch = [Event("A"), Event("B")];
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => Append(store, "stream", "Order", batch, -1))));
        results.Count(result => result.Outcome == AppendOutcome.Committed).ShouldBe(1);
        results.Count(result => result.Outcome == AppendOutcome.AlreadyCommitted).ShouldBe(7);
        store.GetEventCount().ShouldBe(2);
    }

    [Fact]
    public async Task RejectOuterOverlapWhenSerializationReentersTheStore()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var callbacks = 0;
        Task<AppendResult>? nested = null;
        var reentrant = new ReceiptCallbackEvent
        {
            EventId = "A",
            OnRead = () =>
            {
                callbacks++;
                nested = Append(store, "stream", "Order", [Event("A")], -1);
            },
        };

        var error = await Should.ThrowAsync<ArgumentException>(() =>
            Append(store, "stream", "Order", [reentrant, Event("B")], -1));

        error.ParamName.ShouldBe("events");
        callbacks.ShouldBe(1);
        _ = nested.ShouldNotBeNull();
        (await nested).Outcome.ShouldBe(AppendOutcome.Committed);
        var rows = await store.LoadAsync("stream", "Order", CancellationToken.None);
        rows.Count.ShouldBe(1);
        rows[0].EventId.ShouldBe("A");
        rows[0].Version.ShouldBe(0);
        rows[0].GlobalPosition.ShouldBe(1);
        (await Append(store, "stream", "Order", [Event("D")], 0)).FirstEventPosition.ShouldBe(2);
    }

    [Fact]
    public async Task ReportConflictIfSerializationReentersWithAnotherBatch()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        Task<AppendResult>? nested = null;
        var reentrant = new ReceiptCallbackEvent
        {
            EventId = "A",
            OnRead = () => nested = Append(store, "stream", "Order", [Event("X")], -1),
        };
        var result = await Append(store, "stream", "Order", [reentrant], -1);
        result.Outcome.ShouldBe(AppendOutcome.ConcurrencyConflict);
        _ = nested.ShouldNotBeNull();
        (await nested).Outcome.ShouldBe(AppendOutcome.Committed);
        (await store.LoadAsync("stream", "Order", CancellationToken.None)).Select(row => row.EventId).ShouldBe(["X"]);
    }

    [Fact]
    public async Task LeaveNoReceiptAfterSerializationFailure()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var failing = new ReceiptCallbackEvent { EventId = "B", OnRead = () => throw new InvalidOperationException("serialization fault") };
        // Serialization runs before the store is reached; the host serializer reports the fault as its own.
        var error = await Should.ThrowAsync<Excalibur.Dispatch.Serialization.SerializationException>(() =>
            Append(store, "stream", "Order", [Event("A"), failing], -1));
        error.InnerException.ShouldBeOfType<InvalidOperationException>();
        store.GetEventCount().ShouldBe(0);
        var result = await Append(store, "stream", "Order", [Event("A"), Event("B")], -1);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        result.FirstEventPosition.ShouldBe(1);
        result.LastEventPosition.ShouldBe(2);
    }

    [Fact]
    public async Task LeaveNoReceiptWhenSerializationCancelsTheAppend()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        using var cancellation = new CancellationTokenSource();
        var canceling = new ReceiptCallbackEvent { EventId = "B", OnRead = cancellation.Cancel };
        var error = await Should.ThrowAsync<OperationCanceledException>(() =>
            store.AppendAsync("stream", "Order", [Event("A"), canceling], -1, cancellation.Token).AsTask());
        error.CancellationToken.ShouldBe(cancellation.Token);
        store.GetEventCount().ShouldBe(0);
        var result = await Append(store, "stream", "Order", [Event("A"), Event("B")], -1);
        result.Outcome.ShouldBe(AppendOutcome.Committed);
        result.FirstEventPosition.ShouldBe(1);
        result.LastEventPosition.ShouldBe(2);
    }

    [Fact]
    public async Task UseCapturedIdentitiesForBothRowsAndReceipt()
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var changing = new ReceiptChangingIdentityEvent();
        var enumerations = 0;
        IEnumerable<IDomainEvent> Once()
        {
            enumerations++;
            if (enumerations > 1) { throw new InvalidOperationException("enumerated twice"); }
            yield return changing;
        }
        await Append(store, "stream", "Order", Once(), -1);
        enumerations.ShouldBe(1);
        (await store.LoadAsync("stream", "Order", CancellationToken.None))[0].EventId.ShouldBe("captured");
        (await Append(store, "stream", "Order", [Event("captured")], -1)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
        store.GetEventCount().ShouldBe(1);
    }

    private static IdentityProbeTestDomainEvent Event(string id) => new()
    {
        EventId = id, AggregateId = "stream", OccurredAt = DateTimeOffset.UnixEpoch,
    };

    private static Task<AppendResult> Append(InMemoryEventStore store, string id, string type,
        IEnumerable<IDomainEvent> events, long expectedVersion) =>
        store.AppendAsync(id, type, events, expectedVersion, CancellationToken.None).AsTask();
}

[MessageName("Test.ReceiptCallbackEvent")]
public sealed class ReceiptCallbackEvent : IDomainEvent
{
    public required string EventId { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;
    public IDictionary<string, object>? Metadata { get; init; }
    [JsonIgnore] public Action? OnRead { get; init; }
    public string Value { get { OnRead?.Invoke(); return "payload"; } }
}

[MessageName("Test.ReceiptChangingIdentityEvent")]
public sealed class ReceiptChangingIdentityEvent : IDomainEvent
{
    private int _reads;
    public string EventId => _reads++ == 0 ? "captured" : "later";
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;
    public IDictionary<string, object>? Metadata { get; init; }
}
