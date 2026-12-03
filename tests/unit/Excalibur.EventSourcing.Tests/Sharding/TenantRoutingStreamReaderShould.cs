// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Sharding;
using Excalibur.EventSourcing.TieredStorage;

namespace Excalibur.EventSourcing.Tests.Sharding;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class TenantRoutingStreamReaderShould
{
    private readonly ITenantContext _context = A.Fake<ITenantContext>();
    private readonly ITenantStoreResolver<IEventStore> _resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
    private readonly IEventStore _store = A.Fake<IEventStore>();
    private readonly IEventStoreStreamReader _reader = A.Fake<IEventStoreStreamReader>();

    public TenantRoutingStreamReaderShould()
    {
        A.CallTo(() => _context.TenantId).Returns("tenant");
        A.CallTo(() => _resolver.Resolve("tenant")).Returns(_store);
        A.CallTo(() => _store.GetService(typeof(IEventStoreStreamReader))).Returns(_reader);
    }

    [Fact]
    public async Task PreserveExplicitPartitionArgumentsAndResultsOnTheCapturedOuterStore()
    {
        var view = View();
        var tenant = KeyedTenantPartition.Scoped("tenant");
        using var cancellation = new CancellationTokenSource();
        IReadOnlyList<StoredEvent> rows = [];
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).Returns(5L);
        A.CallTo(() => _reader.LoadPageAsync(tenant, "id ", "Order", 4, 7, cancellation.Token)).Returns(rows);
        (await view.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).ShouldBe(5);
        (await view.LoadPageAsync(tenant, "id ", "Order", 4, 7, cancellation.Token)).ShouldBeSameAs(rows);
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", 4, 7, cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _resolver.Resolve("tenant")).MustHaveHappened(3, Times.Exactly);
        A.CallTo(() => _store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("tenant-")]
    [InlineData("Tenant")]
    [InlineData("other")]
    public async Task RefuseRetainedViewUnderAnotherTenant(string current)
    {
        var view = View();
        A.CallTo(() => _context.TenantId).Returns(current);
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(KeyedTenantPartition.Scoped(current), "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(KeyedTenantPartition.Scoped("tenant"), "id", "Order", -1, 1, CancellationToken.None).AsTask());
        A.CallTo(() => _resolver.Resolve(A<string>._)).MustHaveHappenedOnceExactly();
        AssertNoReads();
    }

    [Fact]
    public async Task RefuseAStoredPaddedPartitionUnderTheUnpaddedTenant()
    {
        // "tenant " can only come back from a stored row; it is a different partition from the ambient "tenant".
        var view = View();
        var padded = KeyedTenantPartition.FromStoredValue("tenant ");
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(padded, "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(padded, "id", "Order", -1, 1, CancellationToken.None).AsTask());
        AssertNoReads();
        A.CallTo(() => _reader.GetHeadAsync(KeyedTenantPartition.Scoped("tenant"), "id", "Order", CancellationToken.None)).Returns(3L);
        (await view.GetHeadAsync(KeyedTenantPartition.Scoped("tenant"), "id", "Order", CancellationToken.None)).ShouldBe(3);
    }

    [Fact]
    public async Task RefuseReplacementOuterEvenWhenItSharesTheSameProviderIdentity()
    {
        var identity = new EventStoreSourceIdentity();
        A.CallTo(() => _store.GetService(typeof(EventStoreSourceIdentity))).Returns(identity);
        var view = View();
        var replacement = A.Fake<IEventStore>();
        A.CallTo(() => replacement.GetService(typeof(EventStoreSourceIdentity))).Returns(identity);
        A.CallTo(() => replacement.GetService(typeof(IEventStoreStreamReader))).Returns(_reader);
        A.CallTo(() => _resolver.Resolve("tenant")).Returns(replacement);
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(KeyedTenantPartition.Scoped("tenant"), "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(KeyedTenantPartition.Scoped("tenant"), "id", "Order", -1, 1, CancellationToken.None).AsTask());
        AssertNoReads();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void RefuseCapabilityResolutionWithoutTenant(string? tenant)
    {
        A.CallTo(() => _context.TenantId).Returns(tenant);
        Should.Throw<TenantRequiredException>(() => new TenantRoutingEventStore(_resolver, _context).GetService(typeof(IEventStoreStreamReader)));
        A.CallTo(() => _resolver.Resolve(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public void PreserveUnsupportedShardCapability()
    {
        A.CallTo(() => _store.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        new TenantRoutingEventStore(_resolver, _context).GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task RefuseCancellationBeforeOrDuringAuthorizationAndRouting(int stage, bool page)
    {
        var view = View();
        using var cancellation = new CancellationTokenSource();
        if (stage == 0) { cancellation.Cancel(); }
        if (stage == 1)
        {
            A.CallTo(() => _context.TenantId).ReturnsLazily(() => { cancellation.Cancel(); return "tenant"; });
        }
        if (stage == 2)
        {
            A.CallTo(() => _resolver.Resolve("tenant")).ReturnsLazily(() => { cancellation.Cancel(); return _store; });
        }
        var tenant = KeyedTenantPartition.Scoped("tenant");
        if (page)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => view.LoadPageAsync(tenant, "id", "Order", -1, 1, cancellation.Token).AsTask());
        }
        else
        {
            await Should.ThrowAsync<OperationCanceledException>(() => view.GetHeadAsync(tenant, "id", "Order", cancellation.Token).AsTask());
        }
        A.CallTo(() => _resolver.Resolve("tenant")).MustHaveHappened(stage == 2 ? 2 : 1, Times.Exactly);
        AssertNoReads();
    }

    [Fact]
    public async Task NeverRedirectWhenMappingChangesAfterTheResolverObservesTheBinding()
    {
        var view = View();
        var replacement = A.Fake<IEventStore>();
        var current = _store;
        A.CallTo(() => _resolver.Resolve("tenant")).ReturnsLazily(() =>
        {
            var observed = current;
            current = replacement;
            return observed;
        });
        var tenant = KeyedTenantPartition.Scoped("tenant");
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id", "Order", CancellationToken.None)).Returns(7L);
        (await view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None)).ShouldBe(7);
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(tenant, "id", "Order", 7, 1, CancellationToken.None).AsTask());
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id", "Order", CancellationToken.None)).MustHaveHappenedOnceExactly();
        A.CallTo(() => replacement.GetService(A<Type>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task CaptureTenantBeforeCapabilityResolutionCanChangeTheAmbientContext()
    {
        A.CallTo(() => _store.GetService(typeof(IEventStoreStreamReader))).ReturnsLazily(() =>
        {
            A.CallTo(() => _context.TenantId).Returns("other");
            return _reader;
        });
        var view = View();
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(KeyedTenantPartition.Scoped("other"), "id", "Order", CancellationToken.None).AsTask());
        A.CallTo(() => _resolver.Resolve("other")).MustNotHaveHappened();
        AssertNoReads();
    }

    [Fact]
    public async Task PreserveTheOriginalProviderFailureForBothMethods()
    {
        var view = View();
        var tenant = KeyedTenantPartition.Scoped("tenant");
        var error = new InvalidOperationException("provider refusal");
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id", "Order", CancellationToken.None)).Throws(error);
        A.CallTo(() => _reader.LoadPageAsync(tenant, "id", "Order", -1, 1, CancellationToken.None)).Throws(error);
        (await Record.ExceptionAsync(() => view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None).AsTask())).ShouldBeSameAs(error);
        (await Record.ExceptionAsync(() => view.LoadPageAsync(tenant, "id", "Order", -1, 1, CancellationToken.None).AsTask())).ShouldBeSameAs(error);
    }

    private IEventStoreStreamReader View()
    {
        var view = new TenantRoutingEventStore(_resolver, _context).GetService(typeof(IEventStoreStreamReader));
        view.ShouldNotBeNull();
        view.ShouldNotBeSameAs(_reader);
        view.ShouldNotBeAssignableTo<IServiceProvider>();
        return (IEventStoreStreamReader)view;
    }

    private void AssertNoReads()
    {
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }
}
