// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Sharding;
using Excalibur.MultiTenancy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.Tests.Sharding;

/// <summary>
/// The event-store tenant gate under the isolation strategy and the registration order that
/// <see cref="RowDiscriminatorTenantCapabilityGuardShould"/> does not cover: <see cref="TenantIsolationStrategy.Sharding"/>,
/// and an event store registered AFTER <c>AddMultiTenancy</c>.
/// </summary>
/// <remarks>
/// Capable stores are registered the way every document provider (Cosmos DB, DynamoDB, Firestore, MongoDB)
/// registers: the concrete store through <c>AddTenantAwareStore</c>, then a keyed provider alias and a keyed
/// "default" forwarding to it. Each refusal arm is paired with a start arm, so a gate that refused every host
/// fails here too.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class EventStoreTenantGateOrderAndStrategyShould
{
	[Fact]
	public async Task StartAShardingHostAndRouteEveryRead_WhenTheProviderStoreWasRegisteredFirst()
	{
		var services = new ServiceCollection();
		AddDocumentProviderShapedStore(services);

		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.Sharding);
		AddShardResolver(services);

		await using var provider = services.BuildServiceProvider();
		await Should.NotThrowAsync(() => StartHostedServicesAsync(provider));

		using var scope = provider.CreateScope();
		scope.ServiceProvider.GetRequiredService<IEventStore>().ShouldBeOfType<TenantRoutingEventStore>();
		provider.GetRequiredKeyedService<IEventStore>("default").ShouldBeOfType<TenantRoutingEventStore>();
	}

	[Fact]
	public async Task RefuseToStartAShardingHost_WhenATenantUnawareEventStoreIsRegisteredAfterMultiTenancy()
	{
		var services = new ServiceCollection();
		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.Sharding);
		AddShardResolver(services);

		// Registered after the routing store, so it is the last IEventStore descriptor and is what a plain
		// GetRequiredService<IEventStore>() returns. It ignores the ambient tenant entirely.
		_ = services.AddSingleton<IEventStore>(new TenantUnawareEventStore());

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartHostedServicesAsync(provider));
		ex.Message.ShouldContain(nameof(IEventStore));
	}

	[Fact]
	public async Task StartAShardingHost_WhenMultiTenancyIsComposedBeforeAnyStore()
	{
		var services = new ServiceCollection();
		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.Sharding);
		AddShardResolver(services);

		await using var provider = services.BuildServiceProvider();
		await Should.NotThrowAsync(() => StartHostedServicesAsync(provider));

		using var scope = provider.CreateScope();
		scope.ServiceProvider.GetRequiredService<IEventStore>().ShouldBeOfType<TenantRoutingEventStore>();
	}

	[Fact]
	public async Task RefuseToStartARowDiscriminatorHost_WhenATenantUnawareEventStoreIsRegisteredAfterMultiTenancy()
	{
		var services = new ServiceCollection();
		AddDocumentProviderShapedStore(services);
		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		// A second, tenant-unaware event store composed later. It is never decorated (decoration ran at the
		// AddMultiTenancy call) and, being the last unkeyed descriptor, it is the IEventStore a consumer gets.
		_ = services.AddSingleton<IEventStore>(new TenantUnawareEventStore());

		await using var provider = services.BuildServiceProvider();

		var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartHostedServicesAsync(provider));
		ex.Message.ShouldContain(nameof(IEventStore));
	}

	[Fact]
	public async Task StartARowDiscriminatorHost_WhenOnlyCapableStoresAreRegistered()
	{
		var services = new ServiceCollection();
		AddDocumentProviderShapedStore(services);
		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);

		await using var provider = services.BuildServiceProvider();
		await Should.NotThrowAsync(() => StartHostedServicesAsync(provider));

		provider.GetRequiredKeyedService<IEventStore>("default").ShouldBeOfType<TenantScopedEventStore>();
	}

	[Fact]
	public async Task StartARowDiscriminatorHost_WhenEventSourcingIsComposedAfterMultiTenancy()
	{
		// Event sourcing emits a non-keyed IEventStore alias forwarding to the keyed "default" store. It backs
		// no store of its own, so composing it after AddMultiTenancy must not read as a late store.
		var services = new ServiceCollection();
		AddDocumentProviderShapedStore(services);
		_ = services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.RowDiscriminator);
		_ = services.AddExcaliburEventSourcing();

		await using var provider = services.BuildServiceProvider();

		// Only the tenancy gate: event sourcing's own validators refuse this fixture for registering no event types.
		var tenancyGate = provider.GetServices<IHostedService>()
			.Single(static s => s.GetType().Name == "TenantOwnedCapabilityStartupValidator");
		await Should.NotThrowAsync(() => tenancyGate.StartAsync(CancellationToken.None));
	}

	[Fact]
	public void RefuseARowDiscriminatorComposition_WhenTheEventStoreIsRegisteredOnlyAfterMultiTenancy()
	{
		// Row discrimination decorates the stores present when AddMultiTenancy runs, so it refuses a
		// composition with none, naming the ordering, instead of starting over an undecorated store.
		var services = new ServiceCollection();

		var ex = Should.Throw<InvalidOperationException>(() =>
			services.AddMultiTenancy(o => o.Strategy = TenantIsolationStrategy.RowDiscriminator));

		ex.Message.ShouldContain("before calling AddMultiTenancy");
	}

	private static async Task StartHostedServicesAsync(IServiceProvider provider)
	{
		foreach (var hostedService in provider.GetServices<IHostedService>())
		{
			await hostedService.StartAsync(CancellationToken.None);
		}
	}

	// The consumer's half of a sharding host: something that maps a tenant to its physical store.
	private static void AddShardResolver(IServiceCollection services) =>
		services.AddSingleton(A.Fake<ITenantStoreResolver<IEventStore>>());

	private static void AddDocumentProviderShapedStore(IServiceCollection services)
	{
		_ = services.AddTenantAwareStore<IEventStore, CapableEventStore>(
			sp => new CapableEventStore(sp.GetRequiredService<ITenantContext>()));
		services.AddKeyedSingleton<IEventStore>("document", (sp, _) => sp.GetRequiredService<CapableEventStore>());
		services.TryAddKeyedSingleton<IEventStore>("default", (sp, _) => sp.GetRequiredKeyedService<IEventStore>("document"));
	}

	private sealed class CapableEventStore(ITenantContext tenantContext) : IEventStore
	{
		public ITenantContext TenantContext { get; } = tenantContext;

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events,
			long expectedVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult(AppendResult.CreateSuccess(0, null, null));
	}

	private sealed class TenantUnawareEventStore : IEventStore
	{
		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events,
			long expectedVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult(AppendResult.CreateSuccess(0, null, null));
	}
}
