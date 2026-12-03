// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.TieredStorage;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Excalibur.EventSourcing.Tests.TieredStorage;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Decorator")]
public sealed class TieredBoundedReaderShould
{
    private static readonly KeyedTenantPartition Tenant = KeyedTenantPartition.FromContext(UntenantedContext.Instance);

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MaxValue)]
    public async Task ReturnAnEmptyHotObservationWithoutColdAccess(long cursor)
    {
        var fixture = new Fixture([], [], []);
        (await fixture.ReadAsync(afterVersion: cursor)).ShouldBeEmpty();
        fixture.PageCalls.ShouldBe(1);
        A.CallTo(() => fixture.ColdReader.ReadRangeAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._,
            A<long>._, A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachReturnedPayloadAndMetadataFromProviderBuffers(bool archived)
    {
        var row = Row(0, archived) with { Metadata = [5] };
        var cold = row with { EventData = [3] };
        var fixture = new Fixture([row], [row], [cold]);
        var result = await fixture.ReadAsync();
        result[0].EventData![0] = 99;
        result[0].Metadata![0] = 88;
        row.Metadata![0].ShouldBe((byte)5);
        cold.EventData![0].ShouldBe((byte)3);
        if (!archived) { row.EventData![0].ShouldBe((byte)7); }
    }

    [Fact]
    public async Task PreserveTheHeadResultAndOriginalFailure()
    {
        var fixture = new Fixture([], [], []);
        A.CallTo(() => fixture.HotReader.GetHeadAsync(Tenant, "id", "Order", CancellationToken.None)).Returns(73L);
        (await fixture.Reader.GetHeadAsync(Tenant, "id", "Order", CancellationToken.None)).ShouldBe(73);
        var failure = new IOException("head unavailable");
        A.CallTo(() => fixture.HotReader.GetHeadAsync(Tenant, "id", "Order", CancellationToken.None)).Throws(failure);
        (await Should.ThrowAsync<IOException>(async () =>
            await fixture.Reader.GetHeadAsync(Tenant, "id", "Order", CancellationToken.None))).ShouldBeSameAs(failure);
    }

    [Fact]
    public void DenyTheFacetWhenTheSelectedHotStoreCannotBoundReads()
    {
        var hot = A.Fake<IEventStore>();
        A.CallTo(() => hot.GetService(typeof(IEventStoreAuthoritativeReader))).Returns(A.Fake<IEventStoreAuthoritativeReader>());
        A.CallTo(() => hot.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        var cold = A.Fake<IColdEventStore>(options => options.Implements<IColdEventStoreRangeReader>());
        var decorator = new TieredEventStoreDecorator(hot, cold, NullLogger<TieredEventStoreDecorator>.Instance, UntenantedContext.Instance);
        decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    [Fact]
    public async Task KeepTheAuthorizedAddressDuringCallbacksAndReauthorizeTheNextCall()
    {
        var tenantId = Tenant.TenantId;
        var context = A.Fake<ITenantContext>();
        A.CallTo(() => context.TenantId).ReturnsLazily(() => tenantId);
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], [marker with { EventData = [8] }], context);
        fixture.BeforeColdReturn = () => tenantId = "another-tenant";
        var result = await fixture.ReadAsync();
        result.ShouldHaveSingleItem().TenantId.ShouldBe(Tenant.TenantId);
        result[0].EventData.ShouldBe(new byte[] { 8 });
        await Should.ThrowAsync<InvalidOperationException>(async () => await fixture.ReadAsync());
        fixture.PageCalls.ShouldBe(2);
    }

    [Fact]
    public async Task HonorCancellationAfterColdRetrievalBeforeTheFreshRead()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], [marker with { EventData = [1] }]);
        using var cancellation = new CancellationTokenSource();
        fixture.BeforeColdReturn = cancellation.Cancel;
        var exception = await Should.ThrowAsync<OperationCanceledException>(async () => await fixture.ReadAsync(cancellationToken: cancellation.Token));
        exception.CancellationToken.ShouldBe(cancellation.Token);
        fixture.PageCalls.ShouldBe(1);
    }

    [Fact]
    public async Task PreserveTheOriginalColdStorageFailure()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], []);
        var failure = new IOException("cold unavailable");
        fixture.BeforeColdReturn = () => throw failure;
        var exception = await Should.ThrowAsync<IOException>(async () => await fixture.ReadAsync());
        exception.ShouldBeSameAs(failure);
        fixture.PageCalls.ShouldBe(1);
    }

    [Fact]
    public async Task NormalizeErasedReplacementBytesWithoutAccessingColdStorage()
    {
        var erased = Erase(Row(0, archived: false)) with { EventData = [1], Metadata = [2] };
        var fixture = new Fixture([erased], [erased], []);
        var result = await fixture.ReadAsync();
        result.ShouldHaveSingleItem().EventData.ShouldBeNull();
        result[0].Metadata.ShouldBeNull();
        fixture.PageCalls.ShouldBe(1);
        A.CallTo(() => fixture.ColdReader.ReadRangeAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._,
            A<long>._, A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task AllowFreshErasureWithoutAnyColdPayload()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [Erase(marker)], []);
        var result = await fixture.ReadAsync();
        result.ShouldHaveSingleItem().EventType.ShouldBe(ErasedEventMarker.EventType);
        result[0].EventData.ShouldBeNull();
        fixture.AssertBoundedCalls();
    }

    [Fact]
    public async Task RefuseUnauthorizedTenantBeforeAnyRead()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], []);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await fixture.Reader.LoadPageAsync(KeyedTenantPartition.Scoped("other"), "id", "Order", -1, 2, CancellationToken.None));
        fixture.PageCalls.ShouldBe(0);
    }

    [Fact]
    public async Task HonorCancellationBeforeAnyRead()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], []);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await fixture.Reader.LoadPageAsync(Tenant, "id", "Order", -1, 2, cancellation.Token));
        fixture.PageCalls.ShouldBe(0);
    }

    [Fact]
    public void DenyTheFacetWhenColdStorageCannotBoundItsReads()
    {
        var hot = A.Fake<IEventStore>();
        A.CallTo(() => hot.GetService(typeof(IEventStoreAuthoritativeReader))).Returns(A.Fake<IEventStoreAuthoritativeReader>());
        A.CallTo(() => hot.GetService(typeof(IEventStoreStreamReader))).Returns(A.Fake<IEventStoreStreamReader>());
        var decorator = new TieredEventStoreDecorator(hot, A.Fake<IColdEventStore>(),
            NullLogger<TieredEventStoreDecorator>.Instance, UntenantedContext.Instance);
        decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    [Fact]
    public async Task RestoreArchivePayloadFromTheFreshPageWithoutPointReads()
    {
        var marker = Row(0, archived: true);
        var fixture = new Fixture([marker], [marker], [marker with { EventData = [42] }]);
        var result = await fixture.ReadAsync();
        result.ShouldHaveSingleItem().EventData.ShouldBe(new byte[] { 42 });
        result[0].GlobalPosition.ShouldBe(marker.GlobalPosition);
        fixture.AssertBoundedCalls();
    }

    [Fact]
    public async Task ReturnOneFreshObservationAfterStaggeredErasure()
    {
        var first = Row(0, archived: true);
        var second = Row(1, archived: true);
        var fixture = new Fixture([first, second],
            [Erase(first), Erase(second)],
            [first with { EventData = [1] }, second with { EventData = [2] }]);
        // A point-by-point implementation could observe A live, then erase A and B, then B erased.
        // That mixed page never existed. The fresh page is the only accepted state observation.
        A.CallTo(() => fixture.PointReader.ReadCurrentAsync(Tenant, "id", "Order", A<string>._, A<long>._, CancellationToken.None))
            .Throws(new InvalidOperationException("Point reads cannot establish the page snapshot."));
        var result = await fixture.ReadAsync();
        result.Count.ShouldBe(2);
        result.ShouldAllBe(row => row.EventType == ErasedEventMarker.EventType && row.EventData == null && row.Metadata == null);
        fixture.AssertBoundedCalls();
    }

    [Fact]
    public async Task RefuseToReuseAnOldHotPayloadWhenItBecomesArchived()
    {
        var archived = Row(0, archived: true);
        var live = Row(1, archived: false);
        var fixture = new Fixture([archived, live], [archived, live with { EventData = null, ArchivedAt = DateTimeOffset.UnixEpoch }],
            [archived with { EventData = [1] }]);
        await Should.ThrowAsync<InvalidOperationException>(async () => await fixture.ReadAsync());
        fixture.AssertBoundedCalls();
    }

    [Theory]
    [InlineData("event")]
    [InlineData("position")]
    [InlineData("timestamp")]
    [InlineData("count")]
    [InlineData("metadata")]
    public async Task RejectChangedMembershipOrStableProvenance(string fault)
    {
        var marker = Row(0, archived: true);
        var changed = fault switch
        {
            "event" => marker with { EventId = "replacement" },
            "position" => marker with { GlobalPosition = 99 },
            "timestamp" => marker with { Timestamp = marker.Timestamp.AddDays(1) },
            "metadata" => marker with { Metadata = [] },
            _ => marker,
        };
        var fixture = new Fixture([marker], fault == "count" ? [] : [changed], [marker with { EventData = [1] }]);
        await Should.ThrowAsync<InvalidOperationException>(async () => await fixture.ReadAsync());
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("outside")]
    [InlineData("duplicate")]
    public async Task RejectInvalidColdEvidenceBeforeTheSecondHotRead(string fault)
    {
        var marker = Row(0, archived: true);
        var cold = marker with { EventData = [1] };
        var invalid = fault switch
        {
            "tenant" => cold with { TenantId = "other" },
            "outside" => cold with { Version = 4 },
            _ => cold,
        };
        var fixture = new Fixture([marker], [marker], fault == "duplicate" ? [cold, invalid] : [invalid]);
        await Should.ThrowAsync<InvalidOperationException>(async () => await fixture.ReadAsync());
        fixture.PageCalls.ShouldBe(1);
    }

    [Fact]
    public async Task AvoidColdStorageForAReadableHotPage()
    {
        var live = Row(0, archived: false);
        var fixture = new Fixture([live], [live], []);
        var result = await fixture.ReadAsync();
        result.ShouldHaveSingleItem().EventData.ShouldBe(live.EventData);
        fixture.PageCalls.ShouldBe(1);
        A.CallTo(() => fixture.ColdReader.ReadRangeAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._,
            A<long>._, A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    private static StoredEvent Row(long version, bool archived) => new($"event-{version}", "id", "Order", "Created",
        archived ? null : new byte[] { 7 }, null, version, DateTimeOffset.UnixEpoch.AddSeconds(version))
    { TenantId = Tenant.TenantId, GlobalPosition = version + 10, ArchivedAt = archived ? DateTimeOffset.UnixEpoch : null };

    private static StoredEvent Erase(StoredEvent row) => row with
    { EventType = ErasedEventMarker.EventType, EventData = null, Metadata = null };

    private sealed class Fixture
    {
        private readonly IEventStore _hot = A.Fake<IEventStore>();
        private readonly IColdEventStore _cold = A.Fake<IColdEventStore>(options => options.Implements<IColdEventStoreRangeReader>());
        private readonly IEventStoreStreamReader _pages = A.Fake<IEventStoreStreamReader>();
        private readonly TieredEventStoreDecorator _decorator;
        public IEventStoreAuthoritativeReader PointReader { get; } = A.Fake<IEventStoreAuthoritativeReader>();
        public IColdEventStoreRangeReader ColdReader => (IColdEventStoreRangeReader)_cold;
        public IEventStoreStreamReader HotReader => _pages;
        public int PageCalls { get; private set; }
        public Action? BeforeColdReturn { get; set; }
        public IEventStoreStreamReader Reader => _decorator.GetService(typeof(IEventStoreStreamReader))
            .ShouldBeAssignableTo<IEventStoreStreamReader>()!;

        public Fixture(IReadOnlyList<StoredEvent> initial, IReadOnlyList<StoredEvent> fresh, IReadOnlyList<StoredEvent> cold,
            ITenantContext? context = null)
        {
            A.CallTo(() => _hot.GetService(typeof(IEventStoreAuthoritativeReader))).Returns(PointReader);
            A.CallTo(() => _hot.GetService(typeof(IEventStoreStreamReader))).Returns(_pages);
            A.CallTo(() => _pages.LoadPageAsync(Tenant, "id", "Order", A<long>._, 2, A<CancellationToken>._))
                .ReturnsLazily(() => new ValueTask<IReadOnlyList<StoredEvent>>(++PageCalls == 1 ? initial : fresh));
            var throughVersion = initial.Count == 0 ? 0 : initial[^1].Version;
            A.CallTo(() => ColdReader.ReadRangeAsync(Tenant, "id", "Order", -1, throughVersion, 2, A<CancellationToken>._))
                .ReturnsLazily(() =>
                {
                    BeforeColdReturn?.Invoke();
                    return new ValueTask<IReadOnlyList<StoredEvent>>(cold);
                });
            _decorator = new TieredEventStoreDecorator(_hot, _cold, NullLogger<TieredEventStoreDecorator>.Instance,
                context ?? UntenantedContext.Instance);
        }

        public ValueTask<IReadOnlyList<StoredEvent>> ReadAsync(long afterVersion = -1, CancellationToken cancellationToken = default) =>
            Reader.LoadPageAsync(Tenant, "id", "Order", afterVersion, 2, cancellationToken);

        public void AssertBoundedCalls()
        {
            PageCalls.ShouldBe(2);
            Fake.GetCalls(PointReader).ShouldBeEmpty();
            A.CallTo(() => _hot.LoadAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
            A.CallTo(() => _cold.ReadAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
    }
}
