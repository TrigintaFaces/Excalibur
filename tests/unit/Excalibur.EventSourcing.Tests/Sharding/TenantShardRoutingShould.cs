// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Sharding;

namespace Excalibur.EventSourcing.Tests.Sharding;

/// <summary>
/// B.12 (0pfdie): Unit tests for tenant shard resolution, routing, unknown tenant, fail-fast.
/// Covers InMemoryTenantShardMap, TenantRoutingEventStore, TenantRoutingProjectionStore.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Contract")]
public sealed class TenantShardRoutingShould
{
	private static readonly ShardInfo Shard1 = new("shard-1", "Server=shard1;");
	private static readonly ShardInfo Shard2 = new("shard-2", "Server=shard2;");

	#region InMemoryTenantShardMap

	[Fact]
	public void ResolveMappedTenantToCorrectShard()
	{
		// Arrange
		var map = CreateShardMap(defaultShardId: null);

		// Act
		var result = map.GetShardInfo("tenant-a");

		// Assert
		result.ShouldBe(Shard1);
	}

	[Fact]
	public void ResolveDifferentTenantsToCorrectShards()
	{
		var map = CreateShardMap(defaultShardId: null);

		map.GetShardInfo("tenant-a").ShardId.ShouldBe("shard-1");
		map.GetShardInfo("tenant-b").ShardId.ShouldBe("shard-2");
	}

	[Fact]
	public void RefuseUnmappedCaseVariantsForTenantLookup()
	{
		var map = CreateShardMap(defaultShardId: null);

		Should.Throw<TenantShardNotFoundException>(() => map.GetShardInfo("TENANT-A"));
		Should.Throw<TenantShardNotFoundException>(() => map.GetShardInfo("Tenant-A"));
	}

	[Fact]
	public void PreserveCaseDistinctAndPaddedTenantMappings()
	{
		var map = new InMemoryTenantShardMap(
			new() { ["shard-1"] = Shard1, ["shard-2"] = Shard2 },
			new(StringComparer.Ordinal) { ["a"] = "shard-1", ["A"] = "shard-2", ["a "] = "shard-2" },
			() => null);
		map.GetShardInfo("a").ShouldBe(Shard1);
		map.GetShardInfo("A").ShouldBe(Shard2);
		map.GetShardInfo("a ").ShouldBe(Shard2);
	}

	[Fact]
	public void ThrowTenantShardNotFoundForUnknownTenantWithoutDefault()
	{
		// Arrange -- no default shard (fail-fast S2)
		var map = CreateShardMap(defaultShardId: null);

		// Act & Assert
		var ex = Should.Throw<TenantShardNotFoundException>(
			() => map.GetShardInfo("unknown-tenant"));
		ex.TenantId.ShouldBe("unknown-tenant");
		ex.Message.ShouldContain("unknown-tenant");
	}

	[Fact]
	public void RouteUnknownTenantToDefaultShard()
	{
		// Arrange -- default shard configured (S2)
		var map = CreateShardMap(defaultShardId: "shard-1");

		// Act
		var result = map.GetShardInfo("unknown-tenant");

		// Assert
		result.ShouldBe(Shard1);
	}

	[Fact]
	public void ThrowOnNullTenantId()
	{
		var map = CreateShardMap(defaultShardId: "shard-1");

		Should.Throw<ArgumentNullException>(() => map.GetShardInfo(null!));
	}

	[Fact]
	public void ThrowOnInvalidDefaultShardId()
	{
		// Arrange -- default shard references non-existent shard
		var shards = new Dictionary<string, ShardInfo>
		{
			["shard-1"] = Shard1
		};
		var tenantMappings = new Dictionary<string, string>
		{
			["tenant-a"] = "shard-1"
		};
		var options = new ShardMapOptions { DefaultShardId = "non-existent-shard" };

		// Act & Assert
		Should.Throw<InvalidOperationException>(
			() => new InMemoryTenantShardMap(shards, tenantMappings, () => options.DefaultShardId).GetShardInfo("unknown"));
	}

	[Fact]
	public void ThrowOnTenantMappedToNonExistentShard()
	{
		var shards = new Dictionary<string, ShardInfo>
		{
			["shard-1"] = Shard1
		};
		var tenantMappings = new Dictionary<string, string>
		{
			["tenant-a"] = "non-existent-shard"
		};
		var options = new ShardMapOptions();

		Should.Throw<InvalidOperationException>(
			() => new InMemoryTenantShardMap(shards, tenantMappings, () => options.DefaultShardId).GetShardInfo("unknown"));
	}

	#endregion

	#region CurrentShard (ambient bridge)

	// LIVENESS. The ambient tenant actually selects that tenant's shard — not the default one. A
	// fail-closed change that refused everything, or one that always answered with the default shard,
	// would pass the safety arm below and fail here.
	[Fact]
	public void RouteCurrentShardToTheAmbientTenantsOwnShard()
	{
		// A default shard is configured AND it is not the shard this tenant maps to, so answering with
		// the default is distinguishable from answering with the tenant's own.
		var map = CreateShardMap(defaultShardId: "shard-1");
		var context = new MutableTenantContext { TenantId = "tenant-b" };

		map.CurrentShard(context).ShouldBe(Shard2);

		// Changing the ambient tenant re-routes.
		context.TenantId = "tenant-a";
		map.CurrentShard(context).ShouldBe(Shard1);
	}

	// SAFETY, and the composed defect this lock exists for. With a default shard configured, an
	// unresolved ambient tenant used to be folded onto the empty key, which the map answers with the
	// default shard — so the caller silently read and wrote the default shard's tenant data with no
	// exception and no log. Reintroducing the fold makes this call return Shard1 instead of throwing.
	[Fact]
	public void FailClosedOnCurrentShard_WhenThereIsNoAmbientTenant_EvenWithADefaultShardConfigured()
	{
		var map = CreateShardMap(defaultShardId: "shard-1");
		var context = new MutableTenantContext { TenantId = null };

		_ = Should.Throw<TenantRequiredException>(() => map.CurrentShard(context));
	}

	// The refusal happens before the map is consulted: no tenant term is substituted, so no shard is
	// ever selected. This holds whatever default-shard policy the map carries.
	[Fact]
	public void NotConsultTheShardMapAtAll_WhenThereIsNoAmbientTenant()
	{
		var map = A.Fake<ITenantShardMap>();
		var context = new MutableTenantContext { TenantId = null };

		_ = Should.Throw<TenantRequiredException>(() => map.CurrentShard(context));

		A.CallTo(() => map.GetShardInfo(A<string>._)).MustNotHaveHappened();
	}

	// "Belongs to no tenant" is a value the caller states, not a tenant left unset. The untenanted
	// partition term is routed like any other key, so a deliberately untenanted caller still resolves.
	[Fact]
	public void RouteAnExplicitlyUntenantedCallerToTheMapsAnswerForTheUntenantedPartition()
	{
		var map = CreateShardMap(defaultShardId: "shard-1");

		// The untenanted partition has no mapping of its own here, so the map's own unknown-tenant
		// policy applies to it — exactly as it would to any real tenant that is not mapped.
		map.CurrentShard(UntenantedContext.Instance).ShouldBe(Shard1);
	}

	#endregion

	#region TenantRoutingEventStore

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectDuplicateBatchIdentitiesBeforeResolvingShard(bool transactional, bool sameInstance)
    {
        var fixture = new EventAppendFixture(transactional);
        var first = new EventData("event", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
        var second = sameInstance ? first
            : new EventData("event", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 2 }, null);

        var error = await Should.ThrowAsync<ArgumentException>(() => fixture.Append([first, second], CancellationToken.None));

        error.ParamName.ShouldBe("events");
        A.CallTo(() => fixture.Resolver.Resolve(A<string>._)).MustNotHaveHappened();
        Fake.GetCalls(fixture.Store).ShouldNotContain(call => call.Method.Name.StartsWith("Append", StringComparison.Ordinal));
        Fake.GetCalls(fixture.Transactional).ShouldNotContain(call => call.Method.Name.StartsWith("Append", StringComparison.Ordinal));
        fixture.Captured.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnumerateAppendOnceAndRouteCaseDistinctIdentities(bool transactional)
    {
        var fixture = new EventAppendFixture(transactional);
        var first = new EventData("event", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
        var second = new EventData("EVENT", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 2 }, null);
        var enumerations = 0;
        using var cancellation = new CancellationTokenSource();

        IEnumerable<EventData> Events()
        {
            enumerations++;
            enumerations.ShouldBe(1);
            yield return first;
            yield return second;
        }

        var result = await fixture.Append(Events(), cancellation.Token);

        result.Success.ShouldBeTrue();
        enumerations.ShouldBe(1);
        fixture.Captured.ShouldNotBeNull().ShouldBe(new[] { first, second });
        A.CallTo(() => fixture.Resolver.Resolve("tenant-a")).MustHaveHappenedOnceExactly();
        var target = transactional ? (object)fixture.Transactional : fixture.Store;
        var append = Fake.GetCalls(target).Single(call => call.Method.Name.StartsWith("Append", StringComparison.Ordinal));
        append.Arguments[0].ShouldBe("aggregate");
        append.Arguments[1].ShouldBe("Order");
        append.Arguments[3].ShouldBe(-1L);
        append.Arguments[transactional ? 5 : 4].ShouldBe(cancellation.Token);
        if (transactional)
        {
            append.Arguments[4].ShouldBeSameAs(fixture.Stage);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopBeforeResolvingShardWhenProducerCancels(bool transactional)
    {
        var fixture = new EventAppendFixture(transactional);
        using var cancellation = new CancellationTokenSource();
        IEnumerable<EventData> Events()
        {
            yield return new EventData("event", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);
            cancellation.Cancel();
        }

        var error = await Should.ThrowAsync<OperationCanceledException>(() => fixture.Append(Events(), cancellation.Token));

        error.CancellationToken.ShouldBe(cancellation.Token);
        A.CallTo(() => fixture.Resolver.Resolve(A<string>._)).MustNotHaveHappened();
        fixture.Captured.ShouldBeNull();
    }

    [Theory]
    [InlineData(false, "producer")]
    [InlineData(true, "producer")]
    [InlineData(false, "resolver")]
    [InlineData(true, "resolver")]
    [InlineData(true, "capability")]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    public async Task RefuseCallbackTenantDriftBeforeAppending(bool transactional, string driftAt)
    {
        using var originalScope = TenantContextHolder.BeginScope("tenant-a");
        IDisposable? changedScope = null;
        var persisted = new InMemoryEventStore(TenantContextHolder.AmbientContext);
        var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
        var shard = A.Fake<IEventStore>();
        var transaction = A.Fake<ITransactionalEventStore>();
        var armed = false;
        var appendCalls = 0;
        var eventData = new EventData("event", "OrderCreated", DateTimeOffset.UnixEpoch, new byte[] { 1 }, null);

        void ChangeTenantAt(string callback)
        {
            if (armed && driftAt == callback)
            {
                changedScope = TenantContextHolder.BeginScope("tenant-b");
            }
        }

        A.CallTo(() => resolver.Resolve("tenant-a"))
            .Invokes(() => ChangeTenantAt("resolver")).Returns(shard);
        A.CallTo(() => shard.GetService(typeof(ITransactionalEventStore)))
            .Invokes(() => ChangeTenantAt("capability")).Returns(transaction);
        A.CallTo(() => shard.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
            .Invokes(() => appendCalls++)
            .ReturnsLazily((string id, string type, IEnumerable<EventData> events, long version, CancellationToken token) =>
                persisted.AppendAsync(id, type, events, version, token));
        A.CallTo(() => transaction.AppendWithOutboxStagingAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
                A<long>._, A<Func<IDbTransaction, CancellationToken, ValueTask>>._, A<CancellationToken>._))
            .Invokes(() => appendCalls++)
            .ReturnsLazily((string id, string type, IEnumerable<EventData> events, long version,
                Func<IDbTransaction, CancellationToken, ValueTask> stage, CancellationToken token) =>
                persisted.AppendAsync(id, type, events, version, token));
        var router = new TenantRoutingEventStore(resolver, TenantContextHolder.AmbientContext);
        var view = transactional ? (ITransactionalEventStore)router.GetService(typeof(ITransactionalEventStore))! : null;
        Fake.ClearRecordedCalls(resolver);
        armed = true;

        IEnumerable<EventData> Events()
        {
            ChangeTenantAt("producer");
            yield return eventData;
        }

        ValueTask<AppendResult> Append() => view is null
            ? router.AppendAsync("aggregate", "Order", Events(), -1, CancellationToken.None)
            : view.AppendWithOutboxStagingAsync("aggregate", "Order", Events(), -1,
                static (_, _) => ValueTask.CompletedTask, CancellationToken.None);

        try
        {
            if (driftAt == "none")
            {
                (await Append()).Success.ShouldBeTrue();
                appendCalls.ShouldBe(1);
            }
            else
            {
                await Should.ThrowAsync<InvalidOperationException>(() => Append().AsTask());
                appendCalls.ShouldBe(0);
                if (driftAt == "producer")
                {
                    A.CallTo(() => resolver.Resolve(A<string>._)).MustNotHaveHappened();
                }
            }

            using (TenantContextHolder.BeginScope("tenant-a"))
            {
                var rows = await persisted.LoadAsync("aggregate", "Order", CancellationToken.None);
                rows.Count.ShouldBe(driftAt == "none" ? 1 : 0);
            }
            using (TenantContextHolder.BeginScope("tenant-b"))
            {
                (await persisted.LoadAsync("aggregate", "Order", CancellationToken.None)).ShouldBeEmpty();
            }
        }
        finally
        {
            changedScope?.Dispose();
        }
    }

    private sealed class EventAppendFixture
    {
        internal readonly ITenantStoreResolver<IEventStore> Resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
        internal readonly IEventStore Store = A.Fake<IEventStore>();
        internal readonly ITransactionalEventStore Transactional = A.Fake<ITransactionalEventStore>();
        internal readonly Func<IDbTransaction, CancellationToken, ValueTask> Stage = static (_, _) => ValueTask.CompletedTask;
        internal EventData[]? Captured;
        private readonly TenantRoutingEventStore _router;
        private readonly ITransactionalEventStore? _transactionalView;

        internal EventAppendFixture(bool transactional)
        {
            A.CallTo(() => Resolver.Resolve("tenant-a")).Returns(Store);
            A.CallTo(() => Store.GetService(typeof(ITransactionalEventStore))).Returns(Transactional);
            A.CallTo(() => Store.AppendAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
                .Invokes(call => Captured = ((IEnumerable<EventData>)call.Arguments[2]!).ToArray())
                .Returns(AppendResult.CreateSuccess(1, 1, 2));
            A.CallTo(() => Transactional.AppendWithOutboxStagingAsync(A<string>._, A<string>._, A<IEnumerable<EventData>>._,
                A<long>._, A<Func<IDbTransaction, CancellationToken, ValueTask>>._, A<CancellationToken>._))
                .Invokes(call => Captured = ((IEnumerable<EventData>)call.Arguments[2]!).ToArray())
                .Returns(AppendResult.CreateSuccess(1, 1, 2));
            _router = new TenantRoutingEventStore(Resolver, new MutableTenantContext { TenantId = "tenant-a" });
            _transactionalView = transactional ? (ITransactionalEventStore)_router.GetService(typeof(ITransactionalEventStore))! : null;
            Fake.ClearRecordedCalls(Resolver);
            Fake.ClearRecordedCalls(Store);
        }

        internal async Task<AppendResult> Append(IEnumerable<EventData> events, CancellationToken cancellationToken)
        {
            if (_transactionalView is null)
            {
                return await _router.AppendAsync("aggregate", "Order", events, -1, cancellationToken);
            }

            return await _transactionalView.AppendWithOutboxStagingAsync(
                "aggregate", "Order", events, -1, Stage, cancellationToken);
        }
    }

	[Fact]
	public async Task RouteAppendToCorrectShardStore()
	{
		// Arrange
		var tenantAStore = A.Fake<IEventStore>();
		_ = A.CallTo(() => tenantAStore.AppendAsync(
			A<string>._, A<string>._, A<IEnumerable<EventData>>._, A<long>._, A<CancellationToken>._))
			.Returns(AppendResult.CreateSuccess(1, 1, 1));

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(tenantAStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		// Act
		var result = await routingStore.AppendAsync(
			"agg-1", "Order", Array.Empty<IDomainEvent>(), 0, CancellationToken.None);

		// Assert
		result.Success.ShouldBeTrue();
		A.CallTo(() => resolver.Resolve("tenant-a")).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteLoadToCorrectShardStore()
	{
		// Arrange
		var tenantBStore = A.Fake<IEventStore>();
		_ = A.CallTo(() => tenantBStore.LoadAsync(
			A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(new List<StoredEvent>());

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-b")).Returns(tenantBStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-b" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		// Act
		var events = await routingStore.LoadAsync("agg-1", "Order", CancellationToken.None);

		// Assert
		events.ShouldNotBeNull();
		A.CallTo(() => resolver.Resolve("tenant-b")).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteLoadWithVersionToCorrectShardStore()
	{
		// Arrange
		var store = A.Fake<IEventStore>();
		_ = A.CallTo(() => store.LoadAsync(
			A<string>._, A<string>._, A<long>._, A<CancellationToken>._))
			.Returns(new List<StoredEvent>());

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(store);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		// Act
		var events = await routingStore.LoadAsync("agg-1", "Order", 5, CancellationToken.None);

		// Assert
		events.ShouldNotBeNull();
		A.CallTo(() => store.LoadAsync("agg-1", "Order", 5, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// The documented exception for a tenant-required path with no ambient tenant is
	/// <see cref="TenantRequiredException"/>. A consumer writing that catch clause must catch this store too,
	/// so asserting only the base <see cref="InvalidOperationException"/> would pass over the defect.
	/// </summary>
	[Theory]
	[InlineData("")]
	[InlineData(null)]
	[InlineData("   ")]
	public async Task ThrowTenantRequired_WhenEventStoreHasNoAmbientTenant(string? unresolved)
	{
		// Arrange
		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		var tenantId = new MutableTenantContext { TenantId = unresolved! };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		// Act & Assert
		_ = await Should.ThrowAsync<TenantRequiredException>(
			async () => await routingStore.LoadAsync("agg-1", "Order", CancellationToken.None));
	}

	[Theory]
	[InlineData("")]
	[InlineData(null)]
	[InlineData("   ")]
	public async Task ThrowTenantRequired_WhenEventStoreAppendHasNoAmbientTenant(string? unresolved)
	{
		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		var tenantId = new MutableTenantContext { TenantId = unresolved! };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		_ = await Should.ThrowAsync<TenantRequiredException>(
			async () => await routingStore.AppendAsync("agg-1", "Order", [], 0, CancellationToken.None));
	}

	[Fact]
	public void ThrowOnNullResolverInConstructor()
	{
		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		Should.Throw<ArgumentNullException>(
			() => new TenantRoutingEventStore(null!, tenantId));
	}

	[Fact]
	public void ThrowOnNullTenantIdInConstructor()
	{
		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		Should.Throw<ArgumentNullException>(
			() => new TenantRoutingEventStore(resolver, null!));
	}

	// -----------------------------------------------------------------------------------------------
	// Erasure (rjxf95). The router must forward IEventStoreErasure to the AMBIENT TENANT'S OWN SHARD,
	// never a fixed inner — mirroring how Load/Append already route. A plain type test would read this
	// class's unconditional interface declaration and claim erasure over every shard, including one
	// whose own store cannot; the probe must instead answer for the resolved shard.
	// -----------------------------------------------------------------------------------------------

	[Fact]
	public async Task RouteEraseEventsToCorrectShardStore()
	{
		var shardStore = A.Fake<IEventStore>();
		var erasure = A.Fake<IEventStoreErasure>();
		var requestId = Guid.NewGuid();
		A.CallTo(() => shardStore.GetService(typeof(IEventStoreErasure))).Returns(erasure);
		_ = A.CallTo(() => erasure.EraseEventsAsync("agg-1", "Order", requestId, A<CancellationToken>._))
			.Returns(3);

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(shardStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		var erased = await routingStore.EraseEventsAsync("agg-1", "Order", requestId, CancellationToken.None);

		erased.ShouldBe(3);
		A.CallTo(() => resolver.Resolve("tenant-a")).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteIsErasedToCorrectShardStore()
	{
		var shardStore = A.Fake<IEventStore>();
		var erasure = A.Fake<IEventStoreErasure>();
		A.CallTo(() => shardStore.GetService(typeof(IEventStoreErasure))).Returns(erasure);
		_ = A.CallTo(() => erasure.IsErasedAsync("agg-1", "Order", A<CancellationToken>._)).Returns(true);

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-b")).Returns(shardStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-b" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		var result = await routingStore.IsErasedAsync("agg-1", "Order", CancellationToken.None);

		result.ShouldBeTrue();
	}

	[Fact]
	public async Task ThrowNotSupported_WhenResolvedShardCannotErase()
	{
		var shardStore = A.Fake<IEventStore>();
		A.CallTo(() => shardStore.GetService(typeof(IEventStoreErasure))).Returns(null);

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(shardStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		_ = await Should.ThrowAsync<NotSupportedException>(
			async () => await routingStore.EraseEventsAsync("agg-1", "Order", Guid.NewGuid(), CancellationToken.None));
	}

	[Theory]
	[InlineData("")]
	[InlineData(null)]
	[InlineData("   ")]
	public async Task ThrowTenantRequired_WhenEraseHasNoAmbientTenant(string? unresolved)
	{
		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		var tenantId = new MutableTenantContext { TenantId = unresolved! };
		var routingStore = new TenantRoutingEventStore(resolver, tenantId);

		_ = await Should.ThrowAsync<TenantRequiredException>(
			async () => await routingStore.EraseEventsAsync("agg-1", "Order", Guid.NewGuid(), CancellationToken.None));

		A.CallTo(() => resolver.Resolve(A<string>._)).MustNotHaveHappened();
	}

	/// <summary>
	/// Safety, and the reported defect (rjxf95): before this fix, the router implemented only
	/// <see cref="IEventStore"/>, so <see cref="IEventStore.GetService"/>'s default answered
	/// <see langword="null"/> for EVERY shard regardless of what it could actually do — erasure was
	/// silently unreachable through a sharded deployment.
	/// </summary>
	[Fact]
	public void AnswerNullForTheErasureProbe_WhenTheResolvedShardCannotErase()
	{
		var shardStore = A.Fake<IEventStore>();
		A.CallTo(() => shardStore.GetService(typeof(IEventStoreErasure))).Returns(null);

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(shardStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		IEventStore routingStore = new TenantRoutingEventStore(resolver, tenantId);

		routingStore.GetService(typeof(IEventStoreErasure)).ShouldBeNull(
			"a router over a shard that cannot erase must not claim it can");
	}

	/// <summary>
	/// Liveness. Without this, a probe that answered null for everything would satisfy the arm above.
	/// </summary>
	[Fact]
	public void AnswerWithItselfForTheErasureProbe_WhenTheResolvedShardCanErase()
	{
		var shardStore = A.Fake<IEventStore>();
		var erasure = A.Fake<IEventStoreErasure>();
		A.CallTo(() => shardStore.GetService(typeof(IEventStoreErasure))).Returns(erasure);

		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(shardStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		IEventStore routingStore = new TenantRoutingEventStore(resolver, tenantId);

		routingStore.GetService(typeof(IEventStoreErasure)).ShouldBeSameAs(
			routingStore,
			"the erase must be reached through the router so it keeps routing to the correct shard");
	}

	[Fact]
	public void ThrowTenantRequired_WhenTheErasureProbeHasNoAmbientTenant()
	{
		var resolver = A.Fake<ITenantStoreResolver<IEventStore>>();
		var tenantId = new MutableTenantContext { TenantId = null };
		IEventStore routingStore = new TenantRoutingEventStore(resolver, tenantId);

		_ = Should.Throw<TenantRequiredException>(() => routingStore.GetService(typeof(IEventStoreErasure)));
	}

	#endregion

	#region TenantRoutingProjectionStore

	[Fact]
	public async Task RouteProjectionGetByIdToCorrectShard()
	{
		// Arrange
		var projStore = A.Fake<IProjectionStore<TestProjection>>();
		_ = A.CallTo(() => projStore.GetByIdAsync("proj-1", A<CancellationToken>._))
			.Returns(new TestProjection { Name = "from-shard-a" });

		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(projStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		// Act
		var result = await routingStore.GetByIdAsync("proj-1", CancellationToken.None);

		// Assert
		result.ShouldNotBeNull();
		result.Name.ShouldBe("from-shard-a");
		A.CallTo(() => resolver.Resolve("tenant-a")).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteProjectionUpsertToCorrectShard()
	{
		var projStore = A.Fake<IProjectionStore<TestProjection>>();
		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-b")).Returns(projStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-b" };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		// Act
		await routingStore.UpsertAsync("proj-1", new TestProjection { Name = "updated" }, CancellationToken.None);

		// Assert
		A.CallTo(() => projStore.UpsertAsync("proj-1", A<TestProjection>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteProjectionDeleteToCorrectShard()
	{
		var projStore = A.Fake<IProjectionStore<TestProjection>>();
		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(projStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		await routingStore.DeleteAsync("proj-1", CancellationToken.None);

		A.CallTo(() => projStore.DeleteAsync("proj-1", A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteProjectionQueryToCorrectShard()
	{
		var projStore = A.Fake<IProjectionStore<TestProjection>>();
		_ = A.CallTo(() => projStore.QueryAsync(A<IDictionary<string, object>?>._, A<QueryOptions?>._, A<CancellationToken>._))
			.Returns(new List<TestProjection> { new() { Name = "result" } });

		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(projStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		var results = await routingStore.QueryAsync(null, null, CancellationToken.None);

		results.Count.ShouldBe(1);
	}

	[Fact]
	public async Task RouteProjectionCountToCorrectShard()
	{
		var projStore = A.Fake<IProjectionStore<TestProjection>>();
		_ = A.CallTo(() => projStore.CountAsync(A<IDictionary<string, object>?>._, A<CancellationToken>._))
			.Returns(42L);

		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(projStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		var count = await routingStore.CountAsync(null, CancellationToken.None);

		count.ShouldBe(42L);
	}

	[Theory]
	[InlineData("")]
	[InlineData(null)]
	[InlineData("   ")]
	public async Task ThrowTenantRequired_WhenProjectionStoreHasNoAmbientTenant(string? unresolved)
	{
		var resolver = A.Fake<ITenantStoreResolver<IProjectionStore<TestProjection>>>();
		var tenantId = new MutableTenantContext { TenantId = unresolved! };
		var routingStore = new TenantRoutingProjectionStore<TestProjection>(resolver, tenantId);

		_ = await Should.ThrowAsync<TenantRequiredException>(
			async () => await routingStore.GetByIdAsync("proj-1", CancellationToken.None));
	}

	#endregion

	#region Helpers

	private static InMemoryTenantShardMap CreateShardMap(string? defaultShardId)
	{
		var shards = new Dictionary<string, ShardInfo>
		{
			["shard-1"] = Shard1,
			["shard-2"] = Shard2
		};
		var tenantMappings = new Dictionary<string, string>
		{
			["tenant-a"] = "shard-1",
			["tenant-b"] = "shard-2"
		};
		var options = new ShardMapOptions { DefaultShardId = defaultShardId };
		return new InMemoryTenantShardMap(shards, tenantMappings, () => options.DefaultShardId);
	}

	#endregion
}

/// <summary>
/// Test projection type for TenantRoutingProjectionStore tests.
/// Must be public for FakeItEasy proxy generation.
/// </summary>
public sealed class TestProjection
{
	public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Gap-fill tests for TenantRoutingSagaStore and TenantShardHealthCheck (V.9, V.11).
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TenantSagaAndHealthCheckShould
{
	[Fact]
	public async Task RouteSagaLoadToCorrectShard()
	{
		var sagaStore = A.Fake<ISagaStore>();
		_ = A.CallTo(() => sagaStore.LoadAsync<TestSagaState>(A<Guid>._, A<CancellationToken>._))
			.Returns(new TestSagaState());

		var resolver = A.Fake<ITenantStoreResolver<ISagaStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-a")).Returns(sagaStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-a" };
		var routingStore = new TenantRoutingSagaStore(resolver, tenantId);

		var sagaId = Guid.NewGuid();
		var result = await routingStore.LoadAsync<TestSagaState>(sagaId, CancellationToken.None);

		result.ShouldNotBeNull();
		A.CallTo(() => resolver.Resolve("tenant-a")).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RouteSagaSaveToCorrectShard()
	{
		var sagaStore = A.Fake<ISagaStore>();
		var resolver = A.Fake<ITenantStoreResolver<ISagaStore>>();
		_ = A.CallTo(() => resolver.Resolve("tenant-b")).Returns(sagaStore);

		var tenantId = new MutableTenantContext { TenantId = "tenant-b" };
		var routingStore = new TenantRoutingSagaStore(resolver, tenantId);

		var state = new TestSagaState();
		await routingStore.SaveAsync(state, CancellationToken.None);

		A.CallTo(() => sagaStore.SaveAsync(state, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData("")]
	[InlineData(null)]
	[InlineData("   ")]
	public async Task ThrowTenantRequired_WhenSagaStoreHasNoAmbientTenant(string? unresolved)
	{
		var resolver = A.Fake<ITenantStoreResolver<ISagaStore>>();
		var tenantId = new MutableTenantContext { TenantId = unresolved! };
		var routingStore = new TenantRoutingSagaStore(resolver, tenantId);

		_ = await Should.ThrowAsync<TenantRequiredException>(
			async () => await routingStore.LoadAsync<TestSagaState>(Guid.NewGuid(), CancellationToken.None));
	}

	[Fact]
	public async Task HealthCheckDoesNotTreatMapEnumerationAsDatabaseReadiness()
	{
		var shardMap = A.Fake<ITenantShardMap>();
		var healthCheck = new TenantShardHealthCheck(shardMap);

		var result = await healthCheck.CheckHealthAsync(
			new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext(),
			CancellationToken.None);

		result.Status.ShouldBe(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy);
	}

	[Fact]
	public void ThrowOnNullSagaResolver()
	{
		var tenantId = new MutableTenantContext { TenantId = "t" };
		Should.Throw<ArgumentNullException>(() => new TenantRoutingSagaStore(null!, tenantId));
	}

	[Fact]
	public void ThrowOnNullSagaTenantId()
	{
		var resolver = A.Fake<ITenantStoreResolver<ISagaStore>>();
		Should.Throw<ArgumentNullException>(() => new TenantRoutingSagaStore(resolver, null!));
	}

}

/// <summary>
/// Test saga state for TenantRoutingSagaStore tests.
/// </summary>
public sealed class TestSagaState : SagaState { }
