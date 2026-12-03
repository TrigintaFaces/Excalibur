// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Sharding;

namespace Excalibur.EventSourcing.Tests.Sharding;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class TenantScopedStreamReaderShould
{
    private readonly IEventStore _inner = A.Fake<IEventStore>();
    private readonly IEventStoreStreamReader _reader = A.Fake<IEventStoreStreamReader>();
    private readonly ITenantContext _context = A.Fake<ITenantContext>();

    [Fact]
    public async Task PreserveExactPartitionArgumentsAndResultsForBothMethods()
    {
        var tenant = KeyedTenantPartition.Scoped("tenant-a");
        A.CallTo(() => _context.TenantId).Returns(tenant.TenantId);
        var view = View();
        IReadOnlyList<StoredEvent> rows = [new StoredEvent("e", "id ", "Order", "Event", [], null, 4, DateTimeOffset.UtcNow)
            { TenantId = tenant.TenantId }];
        using var cancellation = new CancellationTokenSource();
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).Returns(4L);
        A.CallTo(() => _reader.LoadPageAsync(tenant, "id ", "Order", 3, 7, cancellation.Token)).Returns(rows);
        (await view.GetHeadAsync(tenant, "id ", "Order", cancellation.Token)).ShouldBe(4);
        (await view.LoadPageAsync(tenant, "id ", "Order", 3, 7, cancellation.Token)).ShouldBeSameAs(rows);
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id ", "Order", 3, 7, cancellation.Token)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _inner.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("tenant-a ")]
    [InlineData("Tenant-a")]
    [InlineData("tenant-b")]
    public async Task RefuseDifferentOrdinalPartitionsBeforeCallingInner(string requested)
    {
        A.CallTo(() => _context.TenantId).Returns("tenant-a");
        var view = View();
        var tenant = KeyedTenantPartition.FromStoredValue(requested);
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(tenant, "id", "Order", -1, 1, CancellationToken.None).AsTask());
        AssertInnerUntouched();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task RefuseUnresolvedAuthorityForBothMethods(string? current)
    {
        A.CallTo(() => _context.TenantId).Returns(current);
        var view = View();
        var tenant = KeyedTenantPartition.Scoped("tenant-a");
        await Should.ThrowAsync<TenantRequiredException>(() => view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<TenantRequiredException>(() => view.LoadPageAsync(tenant, "id", "Order", -1, 1, CancellationToken.None).AsTask());
        AssertInnerUntouched();
    }

    [Fact]
    public async Task ReauthorizeRetainedViewAndNeverRewriteTheExplicitPartition()
    {
        var current = "tenant-a";
        A.CallTo(() => _context.TenantId).ReturnsLazily(() => current);
        var view = View();
        var tenant = KeyedTenantPartition.Scoped(current);
        A.CallTo(() => _reader.GetHeadAsync(tenant, "id", "Order", A<CancellationToken>._)).ReturnsLazily(() =>
        {
            current = "Tenant-a";
            return ValueTask.FromResult(8L);
        });
        (await view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None)).ShouldBe(8);
        await Should.ThrowAsync<InvalidOperationException>(() => view.GetHeadAsync(tenant, "id", "Order", CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => view.LoadPageAsync(tenant, "id", "Order", 8, 2, CancellationToken.None).AsTask());
        current = tenant.TenantId;
        await view.LoadPageAsync(tenant, "id", "Order", 8, 2, CancellationToken.None);
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id", "Order", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>.That.IsSameAs(tenant), "id", "Order", 8, 2, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RefuseCancellationBeforeOrDuringAuthorityLookup(bool duringLookup, bool readPage)
    {
        using var cancellation = new CancellationTokenSource();
        var tenant = KeyedTenantPartition.Scoped("tenant-a");
        A.CallTo(() => _context.TenantId).ReturnsLazily(() =>
        {
            if (duringLookup) { cancellation.Cancel(); }
            return tenant.TenantId;
        });
        var view = View();
        if (!duringLookup) { cancellation.Cancel(); }
        if (readPage)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => view.LoadPageAsync(tenant, "id", "Order", -1, 1, cancellation.Token).AsTask());
        }
        else
        {
            await Should.ThrowAsync<OperationCanceledException>(() => view.GetHeadAsync(tenant, "id", "Order", cancellation.Token).AsTask());
        }
        if (duringLookup) { A.CallTo(() => _context.TenantId).MustHaveHappenedOnceExactly(); }
        if (!duringLookup) { A.CallTo(() => _context.TenantId).MustNotHaveHappened(); }
        AssertInnerUntouched();
    }

    [Fact]
    public async Task PreserveInnerFailuresAndExplicitUntenantedScope()
    {
        A.CallTo(() => _context.TenantId).Returns(KeyedTenantPartition.Untenanted.TenantId);
        var view = View();
        var error = new InvalidOperationException("provider refusal");
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<CancellationToken>._))
            .Throws(error);
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._))
            .Throws(error);
        (await Record.ExceptionAsync(() => view.GetHeadAsync(KeyedTenantPartition.Untenanted, "id", "Order", CancellationToken.None).AsTask())).ShouldBeSameAs(error);
        (await Record.ExceptionAsync(() => view.LoadPageAsync(KeyedTenantPartition.Untenanted, "id", "Order", -1, 1, CancellationToken.None).AsTask())).ShouldBeSameAs(error);
    }

    [Fact]
    public void RefuseCapabilityWhenInnerDoesNotExposeIt()
    {
        A.CallTo(() => _inner.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        new TenantScopedEventStore(_inner, _context).GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
    }

    private IEventStoreStreamReader View()
    {
        A.CallTo(() => _inner.GetService(typeof(IEventStoreStreamReader))).Returns(_reader);
        var capability = new TenantScopedEventStore(_inner, _context).GetService(typeof(IEventStoreStreamReader));
        capability.ShouldNotBeNull();
        capability.ShouldNotBeSameAs(_reader);
        capability.ShouldNotBeAssignableTo<IServiceProvider>();
        return (IEventStoreStreamReader)capability;
    }

    private void AssertInnerUntouched()
    {
        A.CallTo(() => _reader.GetHeadAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _reader.LoadPageAsync(A<KeyedTenantPartition>._, A<string>._, A<string>._, A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }
}
