// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Views;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Views;

/// <summary>
/// Unit tests for <see cref="MaterializedViewProcessor"/> (bd-9ldp4e).
/// Verifies event routing, position tracking, batch processing,
/// catch-up, rebuild, error handling, and routing map construction.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
[SuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Test code")]
[SuppressMessage("AOT", "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.", Justification = "Test code")]
public sealed class MaterializedViewProcessorShould
{
    private readonly InMemoryMaterializedViewStore _viewStore = new();
    private readonly FakeGlobalStreamQuery _globalStreamQuery = new();
    private readonly FakeEventSerializer _eventSerializer = new();
    private readonly IOptions<MaterializedViewOptions> _options =
        Options.Create(new MaterializedViewOptions { BatchSize = 100, BatchDelay = TimeSpan.Zero });

    private readonly ILogger<MaterializedViewProcessor> _logger =
        Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance.CreateLogger<MaterializedViewProcessor>();

    #region Constructor Null Guards

    [Fact]
    public void ThrowWhenViewStoreIsNull()
    {
        // Act & Assert
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            null!,
            _globalStreamQuery,
            _eventSerializer,
            [],
            _options,
            _logger)).ParamName.ShouldBe("viewStore");
    }

    [Fact]
    public void ThrowWhenGlobalStreamQueryIsNull()
    {
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            _viewStore,
            null!,
            _eventSerializer,
            [],
            _options,
            _logger)).ParamName.ShouldBe("globalStreamQuery");
    }

    [Fact]
    public void ThrowWhenEventSerializerIsNull()
    {
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            null!,
            [],
            _options,
            _logger)).ParamName.ShouldBe("eventSerializer");
    }

    [Fact]
    public void ThrowWhenRegistrationsIsNull()
    {
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            null!,
            _options,
            _logger));
    }

    [Fact]
    public void ThrowWhenOptionsIsNull()
    {
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            [],
            null!,
            _logger)).ParamName.ShouldBe("options");
    }

    [Fact]
    public void ThrowWhenLoggerIsNull()
    {
        Should.Throw<ArgumentNullException>(() => new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            [],
            _options,
            null!)).ParamName.ShouldBe("logger");
    }

    [Fact]
    public void ConstructSuccessfullyWithEmptyRegistrations()
    {
        // Act
        var processor = CreateProcessor([]);

        // Assert
        processor.ShouldNotBeNull();
    }

    #endregion Constructor Null Guards

    #region ProcessEventAsync — Single Event

    [Fact]
    public async Task ProcessEventAsync_ThrowWhenEventIsNull()
    {
        // Arrange
        var processor = CreateProcessor(CreateOrderViewRegistrations());

        // Act & Assert
        await Should.ThrowAsync<ArgumentNullException>(
            () => processor.ProcessEventAsync(null!, 1, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessEventAsync_RouteToCorrectBuilder()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var @event = new OrderCreatedEvent("order-1", "Product A", 100m);

        // Act
        await processor.ProcessEventAsync(@event, 1, CancellationToken.None);

        // Assert — builder should have applied the event
        var view = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        view.ShouldNotBeNull();
        view.OrderId.ShouldBe("order-1");
        view.ProductName.ShouldBe("Product A");
        view.TotalAmount.ShouldBe(100m);
    }

    [Fact]
    public async Task ProcessEventAsync_SavePositionAfterProcessing()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var @event = new OrderCreatedEvent("order-1", "Widget", 50m);

        // Act
        await processor.ProcessEventAsync(@event, 42, CancellationToken.None);

        // Assert — position should be saved for the view
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBe(42);
    }

    [Fact]
    public async Task ProcessEventAsync_SkipUnknownEventTypes()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var unknownEvent = new UnknownEvent("agg-1");

        // Act — should not throw
        await processor.ProcessEventAsync(unknownEvent, 1, CancellationToken.None);

        // Assert — no position saved (no builders matched)
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBeNull();
    }

    [Fact]
    public async Task ProcessEventAsync_SkipWhenGetViewIdReturnsNull()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        // OrderUpdatedEvent is handled but GetViewId returns null for it
        var @event = new OrderNullViewIdEvent("order-1");

        // Act — should not throw
        await processor.ProcessEventAsync(@event, 5, CancellationToken.None);

        // Assert — position still saved (event type matched, just view ID was null)
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBe(5);
    }

    [Fact]
    public async Task ProcessEventAsync_UpdateExistingView()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        // First event creates the view
        await processor.ProcessEventAsync(
            new OrderCreatedEvent("order-1", "Widget", 50m), 1, CancellationToken.None);

        // Second event updates it
        await processor.ProcessEventAsync(
            new OrderCreatedEvent("order-1", "Gadget", 75m), 2, CancellationToken.None);

        // Assert — view should be updated with second event
        var view = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        view.ShouldNotBeNull();
        view.ProductName.ShouldBe("Gadget");
        view.TotalAmount.ShouldBe(75m);
    }

    [Fact]
    public async Task ProcessEventAsync_RouteToMultipleBuildersForSameEventType()
    {
        // Arrange — two builders both handle OrderCreatedEvent
        var orderBuilder = new OrderSummaryViewBuilder();
        var statsBuilder = new OrderStatsViewBuilder();
        var registrations = CreateRegistrations(orderBuilder).Concat(CreateRegistrations(statsBuilder)).ToList();
        var processor = CreateProcessor(registrations);

        var @event = new OrderCreatedEvent("order-1", "Widget", 100m);

        // Act
        await processor.ProcessEventAsync(@event, 1, CancellationToken.None);

        // Assert — both views should be updated
        var orderView = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        orderView.ShouldNotBeNull();
        orderView.ProductName.ShouldBe("Widget");

        var statsView = _viewStore.GetView<OrderStatsView>("OrderStats", "global");
        statsView.ShouldNotBeNull();
        statsView.TotalOrders.ShouldBe(1);
    }

    #endregion ProcessEventAsync — Single Event

    #region ProcessEventsAsync — Batch Processing

    [Fact]
    public async Task ProcessEventsAsync_ThrowWhenEventsIsNull()
    {
        var processor = CreateProcessor(CreateOrderViewRegistrations());

        await Should.ThrowAsync<ArgumentNullException>(
            () => processor.ProcessEventsAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessEventsAsync_ProcessAllEventsInBatch()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var events = new List<(IDomainEvent Event, long Position)>
        {
            (new OrderCreatedEvent("order-1", "Widget", 50m), 1),
            (new OrderCreatedEvent("order-2", "Gadget", 75m), 2),
            (new OrderCreatedEvent("order-3", "Doohickey", 25m), 3),
        };

        // Act
        await processor.ProcessEventsAsync(events, CancellationToken.None);

        // Assert — all three views should exist
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1").ShouldNotBeNull();
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-2").ShouldNotBeNull();
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-3").ShouldNotBeNull();
    }

    [Fact]
    public async Task ProcessEventsAsync_AtomicallySavesViewAndPositionPerEvent()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var events = new List<(IDomainEvent Event, long Position)>
        {
            (new OrderCreatedEvent("order-1", "A", 10m), 10),
            (new OrderCreatedEvent("order-2", "B", 20m), 20),
            (new OrderCreatedEvent("order-3", "C", 30m), 30),
        };

        // Act
        await processor.ProcessEventsAsync(events, CancellationToken.None);

        // Assert — final position is the last event's position...
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBe(30);

        // ...and every event's view+position was persisted through the ATOMIC seam (one call per event),
        // with no separate SavePositionAsync write — the crash-safe exactly-once contract (iqx3x3).
        _viewStore.SaveViewAndPositionCallCount.ShouldBe(3);
        _viewStore.SavePositionCallCount.ShouldBe(0);
    }

    [Fact]
    public async Task ProcessEventsAsync_HandleEmptyBatch()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        // Act — should not throw
        await processor.ProcessEventsAsync([], CancellationToken.None);

        // Assert — no position saved
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBeNull();
    }

    [Fact]
    public async Task ProcessEventsAsync_SkipUnknownEventTypesInBatch()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        var events = new List<(IDomainEvent Event, long Position)>
        {
            (new OrderCreatedEvent("order-1", "Widget", 50m), 1),
            (new UnknownEvent("agg-1"), 2),  // Unknown — skipped
            (new OrderCreatedEvent("order-2", "Gadget", 75m), 3),
        };

        // Act
        await processor.ProcessEventsAsync(events, CancellationToken.None);

        // Assert — known events processed, position is last event
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1").ShouldNotBeNull();
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-2").ShouldNotBeNull();
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBe(3);
    }

    [Fact]
    public async Task ProcessEventsAsync_RespectCancellation()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var events = new List<(IDomainEvent Event, long Position)>
        {
            (new OrderCreatedEvent("order-1", "A", 10m), 1),
            (new OrderCreatedEvent("order-2", "B", 20m), 2),
        };

        // Act & Assert
        await Should.ThrowAsync<OperationCanceledException>(
            () => processor.ProcessEventsAsync(events, cts.Token));
    }

    #endregion ProcessEventsAsync — Batch Processing

    #region CatchUpAsync

    [Fact]
    public async Task CatchUpAsync_ThrowWhenViewNameIsNull()
    {
        var processor = CreateProcessor(CreateOrderViewRegistrations());

        await Should.ThrowAsync<ArgumentNullException>(
            () => processor.CatchUpAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task CatchUpAsync_ReturnSilentlyForUnknownView()
    {
        // Arrange
        var processor = CreateProcessor(CreateOrderViewRegistrations());

        // Act — should not throw for unknown view name
        await processor.CatchUpAsync("NonExistentView", CancellationToken.None);

        // Assert — no stream reads attempted
        _globalStreamQuery.ReadAllCallCount.ShouldBe(0);
    }

    [Fact]
    public async Task CatchUpAsync_ReadFromStartWhenNoPosition()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData,
            new OrderCreatedEvent("order-1", "Caught-Up", 99m));

        // Act
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert — first read from position 0 (Start)
        _globalStreamQuery.FirstRequestedPosition.ShouldBe(0);

        // View should be updated
        var view = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        view.ShouldNotBeNull();
        view.ProductName.ShouldBe("Caught-Up");
    }

    [Fact]
    public async Task CatchUpAsync_ReadExclusivelyFromTheLastDeliveredPosition()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        // Simulate existing position at 50
        await _viewStore.SavePositionAsync("OrderSummary", 50, CancellationToken.None);

        _globalStreamQuery.SetEvents([]); // No new events

        // Act
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert — the cursor is the LAST DELIVERED position and the read is exclusive of it, so the
        // processor asks from 50 and the store returns events after it. Under the previous convention
        // the caller added one here and the query used >=; the two had to agree, and at six call sites
        // they did not.
        _globalStreamQuery.FirstRequestedPosition.ShouldBe(50);
    }

    [Fact]
    public async Task CatchUpAsync_FilterEventsToSpecificView()
    {
        // Arrange — two builders registered, catch up only one
        var orderBuilder = new OrderSummaryViewBuilder();
        var statsBuilder = new OrderStatsViewBuilder();
        var registrations = CreateRegistrations(orderBuilder)
            .Concat(CreateRegistrations(statsBuilder)).ToList();
        var processor = CreateProcessor(registrations);

        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData,
            new OrderCreatedEvent("order-1", "ForOrderOnly", 55m));

        // Act — catch up only OrderSummary
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert — OrderSummary updated
        var orderView = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        orderView.ShouldNotBeNull();

        // OrderStats should NOT be updated (filtered to OrderSummary only)
        var statsView = _viewStore.GetView<OrderStatsView>("OrderStats", "global");
        statsView.ShouldBeNull();
    }

    #endregion CatchUpAsync

    #region RebuildAsync

    [Fact]
    public async Task RebuildAsync_ResetPositionsForAllViews()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        // Set existing position
        _ = await _viewStore.SavePositionAsync("OrderSummary", 100, CancellationToken.None);

        _globalStreamQuery.SetEvents([]); // No events to replay

        // Act
        await processor.RebuildAsync(CancellationToken.None);

        // Assert -- the checkpoint is CLEARED, not set to zero.
        //
        // This assertion used to read `position.ShouldBe(0)` and it was VACUOUS: it passed only because
        // this test's in-memory store assigned positions unconditionally, which no real store does. Every
        // shipped provider enforces a monotonic advance, so the rebuild's old SavePositionAsync(name, 0)
        // was refused by all five while reporting success. Absence is the stronger assertion as well as
        // the correct one -- GetPositionAsync already reports null for "no checkpoint", and a stored zero
        // would be indistinguishable from a view legitimately checkpointed at zero.
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBeNull("a rebuild must clear the checkpoint so nothing resumes from a stale one");
    }

    [Fact]
    public async Task RebuildAsync_ReplayEntireGlobalStream()
    {
        // Arrange
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData,
            new OrderCreatedEvent("order-1", "Rebuilt", 200m));

        // Act
        await processor.RebuildAsync(CancellationToken.None);

        // Assert — view should contain rebuilt data
        var view = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        view.ShouldNotBeNull();
        view.ProductName.ShouldBe("Rebuilt");
    }

    [Fact]
    public async Task RebuildAsync_ResetPositionsForMultipleViews()
    {
        // Arrange
        var orderBuilder = new OrderSummaryViewBuilder();
        var statsBuilder = new OrderStatsViewBuilder();
        var registrations = CreateRegistrations(orderBuilder)
            .Concat(CreateRegistrations(statsBuilder)).ToList();
        var processor = CreateProcessor(registrations);

        // Set existing positions for both views
        _ = await _viewStore.SavePositionAsync("OrderSummary", 50, CancellationToken.None);
        _ = await _viewStore.SavePositionAsync("OrderStats", 75, CancellationToken.None);

        _globalStreamQuery.SetEvents([]); // No events to replay

        // Act
        await processor.RebuildAsync(CancellationToken.None);

        // Assert — both positions reset to 0
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None)).ShouldBeNull();
        (await _viewStore.GetPositionAsync("OrderStats", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task RebuildAsync_RouteToAllMatchingBuilders()
    {
        // Arrange
        var orderBuilder = new OrderSummaryViewBuilder();
        var statsBuilder = new OrderStatsViewBuilder();
        var registrations = CreateRegistrations(orderBuilder)
            .Concat(CreateRegistrations(statsBuilder)).ToList();
        var processor = CreateProcessor(registrations);

        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData,
            new OrderCreatedEvent("order-1", "RebuildAll", 150m));

        // Act
        await processor.RebuildAsync(CancellationToken.None);

        // Assert — both builders should have processed the event
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1").ShouldNotBeNull();
        _viewStore.GetView<OrderStatsView>("OrderStats", "global").ShouldNotBeNull();
    }

    #endregion RebuildAsync

    #region Error Handling

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchUpAsync_HaltAtAnUninterpretableEventInsteadOfProcessingPastIt(bool nullResult)
    {
        // Also reversed. This arm previously asserted that a bad event in the middle of a batch was skipped
        // and the events after it still applied. That is precisely the silent gap the ruling forbids: the
        // view ends up missing the bad event forever with no signal.
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        var goodEvent1 = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        var badEvent = CreateStoredEvent("order-bad", "BadEventType", 2);
        var goodEvent2 = CreateStoredEvent("order-2", nameof(OrderCreatedEvent), 3);

        _globalStreamQuery.SetEvents([goodEvent1, badEvent, goodEvent2]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        if (nullResult)
        {
            _eventSerializer.RegisterType<OrderCreatedEvent>("BadEventType");
            _eventSerializer.RegisterEvent(badEvent.EventData!, null!);
        }
        _eventSerializer.RegisterEvent(goodEvent1.EventData,
            new OrderCreatedEvent("order-1", "First", 10m));
        _eventSerializer.RegisterEvent(goodEvent2.EventData,
            new OrderCreatedEvent("order-2", "Third", 30m));

        _ = await Should.ThrowAsync<MaterializedViewPoisonEventException>(
            () => processor.CatchUpAsync("OrderSummary", CancellationToken.None));

        // The event BEFORE the poison one was applied and is not rolled back; the one after is not reached.
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1").ShouldNotBeNull();
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-2").ShouldBeNull(
            "the replay halted at the poison event, so nothing after it was applied");
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldNotBeNull();
        position.Value.ShouldBeLessThan(badEvent.GlobalPosition!.Value);
    }

    [Fact]
    public async Task CatchUpAsync_RespectBatchSizeOption()
    {
        // Arrange
        var smallBatchOptions = Options.Create(
            new MaterializedViewOptions { BatchSize = 2, BatchDelay = TimeSpan.Zero });
        var builder = new OrderSummaryViewBuilder();
        var processor = new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            CreateRegistrations(builder),
            smallBatchOptions,
            _logger);

        // Act
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert — ReadAllAsync called with batch size 2
        _globalStreamQuery.LastRequestedMaxCount.ShouldBe(2);
    }

    #endregion Error Handling

    #region Routing Map Construction

    [Fact]
    public void ConstructWithNoRegistrationsAndNoRoutes()
    {
        // Act
        var processor = CreateProcessor([]);

        // Assert — just verify it constructed without error
        processor.ShouldNotBeNull();
    }

    [Fact]
    public async Task RouteMultipleEventTypesToSameBuilder()
    {
        // Arrange — builder handles both OrderCreatedEvent and OrderNullViewIdEvent
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        // Process OrderCreatedEvent
        await processor.ProcessEventAsync(
            new OrderCreatedEvent("order-1", "Widget", 50m), 1, CancellationToken.None);

        // Assert
        _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1").ShouldNotBeNull();
    }

    #endregion Routing Map Construction

    #region View Delivery Semantics Contract (iqx3x3)

    // iqx3x3 semantics lock (SA ruling): the delivery guarantee is an intrinsic property of the fold, declared
    // by the projection author. These two arms pin the contract that the ViewDeliverySemantics doc states —
    // WHY an accumulating projection must declare ExactlyOnce and an idempotent one may declare
    // AtLeastOnceIdempotent. Redelivery of the same event is modelled by re-processing it at the same position.

    [Fact]
    public async Task AdditiveFold_DoubleCountsOnRedelivery_WhyAccumulatingViewsRequireExactlyOnce()
    {
        // An accumulating (additive) fold is NON-IDEMPOTENT: re-applying the same event changes the view, so a
        // redelivered event double-counts. That is exactly why an additive projection MUST run under ExactlyOnce
        // (whose atomic view+checkpoint write is gated so each event reaches the fold once) and MUST NOT declare
        // AtLeastOnceIdempotent — under which the at-least-once replay a non-atomic store permits after a crash
        // WOULD surface this double-count. It is the documented contract, not a framework defect.
        var builder = new OrderStatsViewBuilder(); // additive: TotalOrders++, TotalRevenue += amount
        var processor = CreateProcessor(CreateRegistrations(builder));

        var redelivered = new OrderCreatedEvent("order-1", "Widget", 100m);
        await processor.ProcessEventAsync(redelivered, 1, CancellationToken.None);
        await processor.ProcessEventAsync(redelivered, 1, CancellationToken.None); // same event, same position

        var view = _viewStore.GetView<OrderStatsView>("OrderStats", "global");
        view.ShouldNotBeNull();
        view.TotalOrders.ShouldBe(2, "an additive fold is non-idempotent — redelivery double-counts (why it needs ExactlyOnce)");
        view.TotalRevenue.ShouldBe(200m);
    }

    [Fact]
    public async Task IdempotentFold_IsStableOnRedelivery_WhySetProjectionsTolerateAtLeastOnce()
    {
        // An idempotent (set / last-writer-wins) fold yields the SAME view when the same event is re-applied, so
        // it tolerates the at-least-once replay a non-atomic store permits after a crash and may safely declare
        // AtLeastOnceIdempotent — enabling stores (Elasticsearch/OpenSearch) that cannot write view+checkpoint
        // atomically. This is the liveness counterpart: the permitted mode still produces the correct view.
        var builder = new OrderSummaryViewBuilder(); // idempotent: OrderId/ProductName/TotalAmount = set
        var processor = CreateProcessor(CreateRegistrations(builder));

        var redelivered = new OrderCreatedEvent("order-1", "Widget", 100m);
        await processor.ProcessEventAsync(redelivered, 1, CancellationToken.None);
        await processor.ProcessEventAsync(redelivered, 1, CancellationToken.None); // same event, same position

        var view = _viewStore.GetView<OrderSummaryView>("OrderSummary", "order-1");
        view.ShouldNotBeNull();
        view.ProductName.ShouldBe("Widget", "an idempotent fold does not drift on redelivery (why it tolerates at-least-once)");
        view.TotalAmount.ShouldBe(100m);
    }

    #endregion View Delivery Semantics Contract (iqx3x3)

    #region Checkpoint Unit

    [Fact]
    public async Task CatchUpAsync_CheckpointTheGlobalPositionNotTheAggregateVersion()
    {
        // Arrange -- two aggregates, so the per-aggregate Version restarts and diverges from the
        // store's global position. When the two coincide (one aggregate, versions 1..n) a processor
        // that checkpoints the wrong one is indistinguishable from a correct one, which is how this
        // went unnoticed.
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        var e1 = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), version: 1, globalPosition: 101);
        var e2 = CreateStoredEvent("order-2", nameof(OrderCreatedEvent), version: 1, globalPosition: 102);
        var e3 = CreateStoredEvent("order-2", nameof(OrderCreatedEvent), version: 2, globalPosition: 103);

        // The view already stands at 100, so the stream continues contiguously from its position.
        _ = await _viewStore.SavePositionAsync("OrderSummary", 100, CancellationToken.None);
        _globalStreamQuery.SetEvents([e1, e2, e3]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));

        // Every event must deserialize: the replay now HALTS at one it cannot interpret, so an
        // unregistered payload here would stop the run before the checkpoint this arm is measuring.
        _eventSerializer.RegisterEvent(e1.EventData, new OrderCreatedEvent("order-1", "First", 10m));
        _eventSerializer.RegisterEvent(e2.EventData, new OrderCreatedEvent("order-2", "Second", 20m));
        _eventSerializer.RegisterEvent(e3.EventData, new OrderCreatedEvent("order-2", "Third", 30m));

        // Act
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert -- the global position of the last event, not its version (which is 2).
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        position.ShouldBe(103);
    }

    [Fact]
    public async Task CatchUpAsync_HaltAtAnEventWhoseTypeCannotBeResolvedRatherThanAdvancePastIt()
    {
        // REVERSED DELIBERATELY. An earlier version of this arm asserted the replay ADVANCED past an
        // unresolvable event and checkpointed 103. That is the behaviour the architecture ruling rejected:
        // advancing leaves a permanent gap in the view, which then reads as healthy while being wrong, and
        // nothing reports it. Every other replay loop in this package already halts for that reason.
        var builder = new OrderSummaryViewBuilder();
        var processor = CreateProcessor(CreateRegistrations(builder));

        var good1 = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), version: 1, globalPosition: 101);
        var poison = CreateStoredEvent("order-1", "Some.Moved.Assembly.OrderAmendedEvent", version: 2, globalPosition: 102);
        var good2 = CreateStoredEvent("order-2", nameof(OrderCreatedEvent), version: 1, globalPosition: 103);

        _ = await _viewStore.SavePositionAsync("OrderSummary", 100, CancellationToken.None);
        _globalStreamQuery.SetEvents([good1, poison, good2]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));

        // The events either side must deserialize, so the halt is attributable to the poison one at 102
        // rather than to an unrelated fixture gap at 101.
        _eventSerializer.RegisterEvent(good1.EventData, new OrderCreatedEvent("order-1", "First", 10m));
        _eventSerializer.RegisterEvent(good2.EventData, new OrderCreatedEvent("order-2", "Third", 30m));

        var failure = await Should.ThrowAsync<MaterializedViewPoisonEventException>(
            () => processor.CatchUpAsync("OrderSummary", CancellationToken.None));

        // The diagnostic must identify the event well enough to act on without reading the store.
        failure.GlobalPosition.ShouldBe(102);
        failure.EventType.ShouldBe("Some.Moved.Assembly.OrderAmendedEvent");
        failure.ViewName.ShouldBe("OrderSummary");

        // And the checkpoint must NOT have moved past it -- that is the whole point of halting.
        var position = await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None);
        (position ?? 0).ShouldBeLessThan(102);
    }

    #endregion Checkpoint Unit


    #region Helpers

    #region Refresh outcome is OBSERVABLE, not merely logged

    // These arms bind the property that a periodic refresh which permanently stops making progress must be
    // visible to a reader, because the materialized-view health check derives its whole verdict from these
    // counters. With nothing writing to them, GetFailureRatePercent() and GetMaxStalenessSeconds() both
    // return 0 by construction, so the check could only ever report Healthy -- a projection dead for hours
    // looked identical to one that had just succeeded, which is exactly how a stalled catch-up reached a
    // consumer behind a green health endpoint.
    //
    // The assertions drive the failure rate 100% -> 50% rather than reading staleness, deliberately:
    // GetMaxStalenessSeconds() returns 0 BOTH when nothing was recorded and when a fresh success was
    // recorded, so an arm built on it cannot tell the fix from the defect and would pass either way.

    [Fact]
    public async Task RefuseFalseCompletionAtGapAndResumeFromDurablePrefix()
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());
        var events = Enumerable.Range(1, 3).Select(i => CreateStoredEvent("order-1", nameof(OrderCreatedEvent), i)).ToArray();
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        for (var i = 0; i < events.Length; i++)
        {
            _eventSerializer.RegisterEvent(events[i].EventData, new OrderCreatedEvent("order-1", $"Item-{i + 1}", i + 1));
        }
        _globalStreamQuery.SetEvents([events[0], events[2]]);
        var contiguous = new ContiguousGlobalStreamQuery(_globalStreamQuery,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ContiguousGlobalStreamQuery>.Instance);
        var applied = new List<string>();
        var processor = CreateProcessorWithMetrics(CreateRegistrations(new OrderSummaryViewBuilder(applied.Add)), metrics, contiguous);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => processor.CatchUpAsync("OrderSummary", CancellationToken.None));
        error.Message.ShouldContain("head 3");
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None)).ShouldBe(1);
        metrics.GetFailureRatePercent().ShouldBe(100d);
        applied.ShouldBe(["Item-1"]);

        _globalStreamQuery.SetEvents(events);
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None)).ShouldBe(3);
        metrics.GetFailureRatePercent().ShouldBe(50d);
        applied.ShouldBe(["Item-1", "Item-2", "Item-3"]);
        var view = await _viewStore.GetAsync<OrderSummaryView>("OrderSummary", "order-1", CancellationToken.None);
        view.ShouldNotBeNull().ProductName.ShouldBe("Item-3");
    }

    // The same gapped read with the contiguity decorator DISPLACED: a consumer who registers their own
    // IGlobalStreamQuery first (TryAdd lets the first registration win) hands the processor a raw query.
    // The checkpoint write must still refuse to pass the missing position. Liveness is the second half
    // of the arm: once the gap fills, the same processor advances through it.
    [Fact]
    public async Task RefuseToCheckpointPastAGapWhenTheContiguityDecoratorIsDisplaced()
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());
        var events = Enumerable.Range(1, 3).Select(i => CreateStoredEvent("order-1", nameof(OrderCreatedEvent), i)).ToArray();
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        for (var i = 0; i < events.Length; i++)
        {
            _eventSerializer.RegisterEvent(events[i].EventData, new OrderCreatedEvent("order-1", $"Item-{i + 1}", i + 1));
        }
        _globalStreamQuery.SetEvents([events[0], events[2]]);
        var applied = new List<string>();
        var processor = CreateProcessorWithMetrics(CreateRegistrations(new OrderSummaryViewBuilder(applied.Add)), metrics, _globalStreamQuery);

        await Should.ThrowAsync<InvalidOperationException>(() => processor.CatchUpAsync("OrderSummary", CancellationToken.None));
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None)).ShouldBe(1);
        applied.ShouldBe(["Item-1"]);

        _globalStreamQuery.SetEvents(events);
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None)).ShouldBe(3);
        applied.ShouldBe(["Item-1", "Item-2", "Item-3"]);
    }

    [Fact]
    public async Task RefuseRebuildCompletionWhenAnEmptyPageIsBehindHead()
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());
        var query = new EmptyGlobalStreamQuery(3);
        var processor = CreateProcessorWithMetrics(CreateRegistrations(new OrderSummaryViewBuilder()), metrics, query);

        await Should.ThrowAsync<InvalidOperationException>(() => processor.RebuildAsync(CancellationToken.None));
        (await _viewStore.GetPositionAsync("OrderSummary", CancellationToken.None) ?? 0).ShouldBe(0);
    }

    [Theory]
    [InlineData(true, 0L)]
    [InlineData(false, 0L)]
    [InlineData(true, 3L)]
    [InlineData(false, 3L)]
    public async Task NotReportCompletionWhenCancellationEndsReplay(bool cancelBeforeRead, long head)
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());
        using var cancellation = new CancellationTokenSource();
        var query = new EmptyGlobalStreamQuery(head, cancellation.Cancel);
        if (cancelBeforeRead) cancellation.Cancel();
        var processor = CreateProcessorWithMetrics(CreateRegistrations(new OrderSummaryViewBuilder()), metrics, query);

        await Should.ThrowAsync<OperationCanceledException>(() => processor.CatchUpAsync("OrderSummary", cancellation.Token));
    }

    [Fact]
    public async Task RecordARefreshFailureSoAStalledProjectionIsObservable()
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());
        var processor = CreateProcessorWithMetrics(
            CreateRegistrations(new OrderSummaryViewBuilder()),
            metrics,
            new ThrowingGlobalStreamQuery(() => new InvalidOperationException("Invalid column name 'ArchivedAt'")));

        _ = await Should.ThrowAsync<InvalidOperationException>(
            () => processor.CatchUpAsync("OrderSummary", TestContext.Current.CancellationToken));

        metrics.GetFailureRatePercent().ShouldBe(100d,
            "a catch-up that threw must be RECORDED and not only logged: the health check reads its verdict "
            + "out of these counters, so an unrecorded failure is a projection that is dead and reports healthy");
    }

    [Fact]
    public async Task RecordARefreshSuccessSoARecoveredProjectionStopsReportingBroken()
    {
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

        var failing = CreateProcessorWithMetrics(
            CreateRegistrations(new OrderSummaryViewBuilder()),
            metrics,
            new ThrowingGlobalStreamQuery(() => new InvalidOperationException("transient")));

        _ = await Should.ThrowAsync<InvalidOperationException>(
            () => failing.CatchUpAsync("OrderSummary", TestContext.Current.CancellationToken));
        metrics.GetFailureRatePercent().ShouldBe(100d);

        // Liveness: a SUCCEEDING refresh must be recorded too. If only failures were recorded the rate
        // could only ever climb, and a projection that recovered would stay reported as broken forever.
        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData, new OrderCreatedEvent("order-1", "Recovered", 1m));

        var healthy = CreateProcessorWithMetrics(
            CreateRegistrations(new OrderSummaryViewBuilder()),
            metrics,
            _globalStreamQuery);

        await healthy.CatchUpAsync("OrderSummary", TestContext.Current.CancellationToken);

        metrics.GetFailureRatePercent().ShouldBe(50d,
            "one failure and one success is one attempt in two that failed; a rate stuck at 100% means the "
            + "success was never recorded, and a rate of 0% means neither was");
    }

    [Fact]
    public async Task NotCountAHostShutdownAsARefreshFailure()
    {
        // The baseline here is a SUCCESS, not a failure, and that choice is load-bearing. Starting from a
        // failure gives 1-of-1 failed with the guard and 2-of-2 failed without it -- both 100%, so the
        // assertion would pass either way and the arm would be vacuous against its own requirement.
        // Starting from a success gives 0% with the guard and 50% without it, which discriminates.
        using var metrics = new MaterializedViewMetrics(new global::Tests.Shared.Helpers.TestMeterFactory());

        var storedEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 1);
        _globalStreamQuery.SetEvents([storedEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(storedEvent.EventData, new OrderCreatedEvent("order-1", "Fine", 1m));

        var healthy = CreateProcessorWithMetrics(
            CreateRegistrations(new OrderSummaryViewBuilder()),
            metrics,
            _globalStreamQuery);

        await healthy.CatchUpAsync("OrderSummary", TestContext.Current.CancellationToken);
        metrics.GetFailureRatePercent().ShouldBe(0d, "the baseline refresh succeeded");

        var cancelling = CreateProcessorWithMetrics(
            CreateRegistrations(new OrderSummaryViewBuilder()),
            metrics,
            new ThrowingGlobalStreamQuery(() => new OperationCanceledException()));

        _ = await Should.ThrowAsync<OperationCanceledException>(
            () => cancelling.CatchUpAsync("OrderSummary", TestContext.Current.CancellationToken));

        metrics.GetFailureRatePercent().ShouldBe(0d,
            "a host shutting down is not a refresh failure; counting it would inflate the failure rate on "
            + "every rolling deploy and page someone for a clean shutdown");
    }

    #endregion Refresh outcome is OBSERVABLE, not merely logged

    /// <summary>
    /// A global-stream query that always faults, so a catch-up failure is attributable to the query rather
    /// than to fixture setup.
    /// </summary>
    private sealed class EmptyGlobalStreamQuery(long head, Action? onRead = null) : IGlobalStreamQuery
    {
        public ValueTask<IReadOnlyList<PositionedEvent>> ReadAllAsync(GlobalStreamPosition position, int maxCount, CancellationToken cancellationToken)
        {
            onRead?.Invoke();
            return ValueTask.FromResult<IReadOnlyList<PositionedEvent>>([]);
        }

        public ValueTask<IReadOnlyList<PositionedEvent>> ReadByEventTypeAsync(string eventType, GlobalStreamPosition position, int maxCount, CancellationToken cancellationToken)
            => ReadAllAsync(position, maxCount, cancellationToken);

        public ValueTask<long> GetHeadPositionAsync(CancellationToken cancellationToken) => ValueTask.FromResult(head);
    }

    private sealed class ThrowingGlobalStreamQuery(Func<Exception> exceptionFactory) : IGlobalStreamQuery
    {
        public ValueTask<IReadOnlyList<PositionedEvent>> ReadAllAsync(
            GlobalStreamPosition position, int maxCount, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public ValueTask<IReadOnlyList<PositionedEvent>> ReadByEventTypeAsync(
            string eventType, GlobalStreamPosition position, int maxCount, CancellationToken cancellationToken)
            => throw exceptionFactory();

        public ValueTask<long> GetHeadPositionAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(0L);
    }

    private MaterializedViewProcessor CreateProcessorWithMetrics(
        IEnumerable<MaterializedViewBuilderRegistration> registrations,
        MaterializedViewMetrics metrics,
        IGlobalStreamQuery globalStreamQuery)
    {
        return new MaterializedViewProcessor(
            _viewStore,
            globalStreamQuery,
            _eventSerializer,
            registrations,
            _options,
            _logger,
            metrics);
    }

    private MaterializedViewProcessor CreateProcessor(
        IEnumerable<MaterializedViewBuilderRegistration> registrations)
    {
        return new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            registrations,
            _options,
            _logger);
    }

    private List<MaterializedViewBuilderRegistration> CreateOrderViewRegistrations()
    {
        return CreateRegistrations(new OrderSummaryViewBuilder());
    }

    private static List<MaterializedViewBuilderRegistration> CreateRegistrations<TView>(
        IMaterializedViewBuilder<TView> builder)
        where TView : class, new()
    {
        return
        [
            new MaterializedViewBuilderRegistration(
                typeof(TView),
                builder.GetType(),
                builder,
                new ViewStoreAccessor<TView>(),
                builder.DeliverySemantics)
        ];
    }

        /// <summary>
        /// Builds a stored event. globalPosition defaults to the version so existing
        /// arms are unaffected, but the two are DISTINCT: global position is the store identity
        /// column and version is per-aggregate. Pass it whenever the difference matters.
        /// </summary>
        private static StoredEvent CreateStoredEvent(
            string aggregateId, string eventType, long version, long? globalPosition = null)
    {
        return new StoredEvent(
            EventId: Guid.NewGuid().ToString(),
            AggregateId: aggregateId,
            AggregateType: "TestAggregate",
            EventType: eventType,
            EventData: System.Text.Encoding.UTF8.GetBytes($"{{\"{eventType}\":\"{aggregateId}\"}}"),
            Metadata: null,
            Version: version,
                Timestamp: DateTimeOffset.UtcNow)
            {
                GlobalPosition = globalPosition ?? version,
            };
    }

    #endregion Helpers

    #region Test View Types

    /// <summary>
    /// Simple order summary view for testing.
    /// </summary>
    private sealed class OrderSummaryView
    {
        public string OrderId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public decimal TotalAmount { get; set; }
    }

    /// <summary>
    /// Aggregate statistics view for testing multi-builder routing.
    /// </summary>
    private sealed class OrderStatsView
    {
        public int TotalOrders { get; set; }
        public decimal TotalRevenue { get; set; }
    }

    #endregion Test View Types

    #region Test Builders

    private sealed class OrderSummaryViewBuilder(Action<string>? onApplied = null) : IMaterializedViewBuilder<OrderSummaryView>
    {
        public string ViewName => "OrderSummary";

        public IReadOnlyList<Type> HandledEventTypes { get; } =
            [typeof(OrderCreatedEvent), typeof(OrderNullViewIdEvent)];

        public string? GetViewId(IDomainEvent @event) => @event switch
        {
            OrderCreatedEvent e => e.AggregateId,
            OrderNullViewIdEvent => null, // Intentionally returns null
            _ => null,
        };

        public OrderSummaryView Apply(OrderSummaryView view, IDomainEvent @event)
        {
            if (@event is OrderCreatedEvent created)
            {
                view.OrderId = created.AggregateId;
                view.ProductName = created.ProductName;
                view.TotalAmount = created.Amount;
                onApplied?.Invoke(created.ProductName);
            }

            return view;
        }

        public OrderSummaryView CreateNew() => new();
    }

    private sealed class OrderStatsViewBuilder : IMaterializedViewBuilder<OrderStatsView>
    {
        public string ViewName => "OrderStats";

        public IReadOnlyList<Type> HandledEventTypes { get; } = [typeof(OrderCreatedEvent)];

        public string? GetViewId(IDomainEvent @event) => "global"; // Single stats document

        public OrderStatsView Apply(OrderStatsView view, IDomainEvent @event)
        {
            if (@event is OrderCreatedEvent created)
            {
                view.TotalOrders++;
                view.TotalRevenue += created.Amount;
            }

            return view;
        }

        public OrderStatsView CreateNew() => new();
    }

    #endregion Test Builders

    #region Test Events

    [MessageName("Test.Es.MvOrderCreatedEvent")]
    private sealed record OrderCreatedEvent(
        string AggregateId,
        string ProductName,
        decimal Amount) : IDomainEvent
    {
        public string EventId { get; init; } = Guid.NewGuid().ToString();
        public long Version { get; init; } = 1;
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        public IDictionary<string, object>? Metadata { get; init; } = new Dictionary<string, object>();
    }

    /// <summary>
    /// Event that returns null from GetViewId — tests the null-viewId skip path.
    /// </summary>
    [MessageName("Test.Es.OrderNullViewIdEvent")]
    private sealed record OrderNullViewIdEvent(string AggregateId) : IDomainEvent
    {
        public string EventId { get; init; } = Guid.NewGuid().ToString();
        public long Version { get; init; } = 1;
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        public IDictionary<string, object>? Metadata { get; init; } = new Dictionary<string, object>();
    }

    /// <summary>
    /// Event that no builder handles — tests the unknown event skip path.
    /// </summary>
    [MessageName("Test.Es.MvUnknownEvent")]
    private sealed record UnknownEvent(string AggregateId) : IDomainEvent
    {
        public string EventId { get; init; } = Guid.NewGuid().ToString();
        public long Version { get; init; } = 1;
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
        public IDictionary<string, object>? Metadata { get; init; } = new Dictionary<string, object>();
    }

    #endregion Test Events

    #region Erased (tombstoned) events

    // Regression lock: a GDPR-erased event must be recognized structurally and skipped, never handed to
    // the serializer.
    //
    // NOTE ON THE RED, stated honestly: unlike the projection hosts and the live subscription, this
    // processor was NEVER wedged by a tombstone. Its per-event catch already logged-and-continued, and
    // its position advances unconditionally past the last event in the batch, so there is no
    // "position fails to advance" RED available here and none is claimed. The pre-fix defect is
    // narrower: every tombstone was pushed through ResolveType, threw, and was logged at Error level as
    // a processing failure. During a rebuild over a stream containing an erased subject that is an error
    // storm which an operator cannot distinguish from real poison events. This lock binds that: no error
    // is logged for a tombstone, and a good event in the same batch still applies.
    [Fact]
    public async Task SkipErasedEventsWithoutLoggingAProcessingError()
    {
        // Arrange - a tombstone followed by a genuine event, in one batch.
        var builder = new OrderSummaryViewBuilder();
        var capturingLogger = new global::Tests.Shared.Helpers.CapturingLogger<MaterializedViewProcessor>();
        var processor = new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            CreateRegistrations(builder),
            _options,
            capturingLogger);

        var tombstone = CreateStoredEvent("order-erased", ErasedEventMarker.EventType, 1);
        var liveEvent = CreateStoredEvent("order-1", nameof(OrderCreatedEvent), 2);
        _globalStreamQuery.SetEvents([tombstone, liveEvent]);
        _eventSerializer.RegisterType<OrderCreatedEvent>(nameof(OrderCreatedEvent));
        _eventSerializer.RegisterEvent(liveEvent.EventData, new OrderCreatedEvent("order-1", "Live", 42m));

        // Act
        await processor.CatchUpAsync("OrderSummary", CancellationToken.None);

        // Assert - the tombstone produced no error. Pre-fix it was resolved, threw, and was logged as a
        // processing error: RED here.
        capturingLogger.Entries
            .Where(e => e.Level >= LogLevel.Error)
            .ShouldBeEmpty("an erased event is a normal part of the stream, not a processing failure");

        // Liveness: the non-erased event in the same batch was still applied, so the skip did not
        // swallow the batch.
        var view = await _viewStore.GetAsync<OrderSummaryView>(
            "OrderSummary", "order-1", CancellationToken.None);
        _ = view.ShouldNotBeNull("a good event alongside a tombstone must still reach its builder");
    }

    // Over-reach guard: a genuinely unresolvable (non-marker) event must STILL be logged as a processing
    // error, so real corruption is never quietly reclassified as a lawful erasure. Green on both surfaces.
    [Fact]
    public async Task StillLogAProcessingErrorForAGenuinelyUnresolvableEvent()
    {
        var builder = new OrderSummaryViewBuilder();
        var capturingLogger = new global::Tests.Shared.Helpers.CapturingLogger<MaterializedViewProcessor>();
        var processor = new MaterializedViewProcessor(
            _viewStore,
            _globalStreamQuery,
            _eventSerializer,
            CreateRegistrations(builder),
            _options,
            capturingLogger);

        _globalStreamQuery.SetEvents([CreateStoredEvent("order-1", "UnregisteredEvent", 1)]);

        _ = await Should.ThrowAsync<MaterializedViewPoisonEventException>(
            () => processor.CatchUpAsync("OrderSummary", CancellationToken.None));

        capturingLogger.Entries
            .Where(e => e.Level >= LogLevel.Error)
            .ShouldNotBeEmpty("genuine corruption must still surface as a processing error, not only as a throw");
    }

    #endregion Erased (tombstoned) events

    #region Test Doubles
    /// <summary>
    /// In-memory view store that supports the reflection-based generic calls
    /// used by <see cref="MaterializedViewProcessor"/>.
    /// </summary>
    private sealed class InMemoryMaterializedViewStore : IAtomicMaterializedViewStore
    {
        public bool SupportsAtomicWrites => true;

        private readonly Dictionary<string, object> _views = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _positions = new(StringComparer.Ordinal);

        public int SavePositionCallCount { get; private set; }

        public int SaveViewAndPositionCallCount { get; private set; }

        public ValueTask<TView?> GetAsync<TView>(
            string viewName, string viewId, CancellationToken cancellationToken)
            where TView : class
        {
            var key = $"{viewName}:{viewId}";
            return _views.TryGetValue(key, out var view)
                ? new ValueTask<TView?>((TView)view)
                : new ValueTask<TView?>(default(TView));
        }

        public ValueTask SaveAsync<TView>(
            string viewName, string viewId, TView view, CancellationToken cancellationToken)
            where TView : class
        {
            var key = $"{viewName}:{viewId}";
            _views[key] = view;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string viewName, string viewId, CancellationToken cancellationToken)
        {
            var key = $"{viewName}:{viewId}";
            _views.Remove(key);
            return ValueTask.CompletedTask;
        }

        public ValueTask<long?> GetPositionAsync(string viewName, CancellationToken cancellationToken)
        {
            return _positions.TryGetValue(viewName, out var position)
                ? new ValueTask<long?>((long?)position)
                : new ValueTask<long?>((long?)null);
        }

        // MONOTONIC, deliberately, because every real store is -- SQL Server by
        // `source.Position > target.Position`, Postgres by `WHERE position < EXCLUDED.position`, MongoDB by
        // `$max`, Elasticsearch and OpenSearch by external versioning. This double used to assign
        // unconditionally, so it accepted a position the real stores refuse. That divergence is why no unit
        // test caught a rebuild whose reset-to-zero was silently refused by all five providers: the fixture
        // was the only implementation in which the reset worked.
        public ValueTask<ViewPositionSaveOutcome> SavePositionAsync(string viewName, long position, CancellationToken cancellationToken)
        {
            SavePositionCallCount++;

            if (_positions.TryGetValue(viewName, out var stored) && stored >= position)
            {
                return new(ViewPositionSaveOutcome.RefusedAsStale);
            }

            _positions[viewName] = position;
            return new(ViewPositionSaveOutcome.Advanced);
        }

        public int ResetPositionCallCount { get; private set; }

        public ValueTask ResetPositionAsync(string viewName, CancellationToken cancellationToken)
        {
            ResetPositionCallCount++;
            _ = _positions.Remove(viewName);
            return ValueTask.CompletedTask;
        }

        // Faithful atomic override: the view write and the checkpoint advance are one operation, and the
        // position advance is monotonic. Does NOT route through SavePositionAsync, so tests can assert
        // atomicity by observing SaveViewAndPositionCallCount with SavePositionCallCount staying at zero.
        public ValueTask SaveViewAndPositionAsync<TView>(
            string viewName, string viewId, TView view, long position, CancellationToken cancellationToken)
            where TView : class
        {
            var key = $"{viewName}:{viewId}";
            _views[key] = view;
            if (!_positions.TryGetValue(viewName, out var current) || position > current)
            {
                _positions[viewName] = position;
            }

            SaveViewAndPositionCallCount++;
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Test helper to directly inspect stored views.
        /// </summary>
        public TView? GetView<TView>(string viewName, string viewId) where TView : class
        {
            var key = $"{viewName}:{viewId}";
            return _views.TryGetValue(key, out var view) ? (TView)view : null;
        }
    }

    /// <summary>
    /// Fake global stream query that returns pre-configured events.
    /// </summary>
    private sealed class FakeGlobalStreamQuery : IGlobalStreamQuery
    {
        private IReadOnlyList<PositionedEvent> _events = [];

        public int ReadAllCallCount { get; private set; }
        public long FirstRequestedPosition { get; private set; } = -1;
        public long LastRequestedPosition { get; private set; }
        public int LastRequestedMaxCount { get; private set; }

        /// <summary>Bounds a non-advancing processor so it fails rather than hangs.</summary>
        public int MaxReadAllCalls { get; set; } = 20;

        public void SetEvents(IReadOnlyList<StoredEvent> events) => _events = events.AtTheirPositions();

        /// <summary>
        /// Serves the global stream the way the real query does: filter on global position, ordered,
        /// capped at maxCount, and keep serving. It deliberately does NOT stop after one call -- a
        /// processor that checkpoints correctly terminates on its own because the next read starts past
        /// the last event, so termination is a RESULT here rather than something the double arranges.
        /// The call cap turns a processor that never advances into a clear failure instead of a hang.
        /// </summary>
        public ValueTask<IReadOnlyList<PositionedEvent>> ReadAllAsync(
            GlobalStreamPosition position, int maxCount, CancellationToken cancellationToken)
        {
            ReadAllCallCount++;
            if (FirstRequestedPosition < 0) FirstRequestedPosition = position.Position;
            LastRequestedPosition = position.Position;
            LastRequestedMaxCount = maxCount;

            if (ReadAllCallCount > MaxReadAllCalls)
            {
                throw new InvalidOperationException(
                    $"The global stream was read {ReadAllCallCount} times without the processor reaching the end. "
                    + $"It is not advancing its checkpoint; it keeps asking from position {position.Position}.");
            }

            var result = _events
                // EXCLUSIVE, matching every real provider: the cursor IS the last delivered position.
                .Where(e => e.GlobalPosition > position.Position)
                .OrderBy(e => e.GlobalPosition)
                .Take(maxCount)
                .ToList();

            return new ValueTask<IReadOnlyList<PositionedEvent>>(result);
        }

        public ValueTask<IReadOnlyList<PositionedEvent>> ReadByEventTypeAsync(
            string eventType, GlobalStreamPosition position, int maxCount,
            CancellationToken cancellationToken)
        {
            var result = _events
                .Where(e => e.Event.EventType == eventType && e.Event.Version >= position.Position)
                .Take(maxCount)
                .ToList();
            return new ValueTask<IReadOnlyList<PositionedEvent>>(result);
        }

        public ValueTask<long> GetHeadPositionAsync(CancellationToken cancellationToken)
        {
            var head = _events.Count == 0 ? 0 : _events.Max(e => e.Event.Version);
            return new ValueTask<long>(head);
        }
    }

    /// <summary>
    /// Fake event serializer that supports type resolution and deserialization
    /// via pre-registered mappings.
    /// </summary>
    private sealed class FakeEventSerializer : IEventSerializer
    {
        private readonly Dictionary<string, Type> _typeMap = new(StringComparer.Ordinal);
        private readonly Dictionary<byte[], IDomainEvent> _eventMap = new(ReferenceEqualityComparer.Instance);

        public void RegisterType<TEvent>(string typeName)
        {
            _typeMap[typeName] = typeof(TEvent);
        }

        public void RegisterEvent(byte[] data, IDomainEvent @event)
        {
            _eventMap[data] = @event;
        }

        public byte[] SerializeEvent(IDomainEvent domainEvent) =>
            System.Text.Encoding.UTF8.GetBytes(MessageNameHelper.GetName(domainEvent.GetType()));

        public IDomainEvent DeserializeEvent(byte[] data, Type eventType)
        {
            if (_eventMap.TryGetValue(data, out var @event))
            {
                return @event;
            }

            throw new InvalidOperationException(
                $"No event registered for data with type {eventType.Name}");
        }

        public string GetTypeName(Type type) => type.Name;

        public Type ResolveType(string typeName)
        {
            if (_typeMap.TryGetValue(typeName, out var type))
            {
                return type;
            }

            throw new InvalidOperationException($"Unknown event type: {typeName}");
        }
    }

    #endregion Test Doubles
}
