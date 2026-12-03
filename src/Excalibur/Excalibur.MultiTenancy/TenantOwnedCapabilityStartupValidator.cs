// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.MultiTenancy;

/// <summary>
/// Refuses to start the host when any registered contract that declares
/// <see cref="TenantOwnedAttribute"/> presents neither <see cref="ITenantScopingCapability{TContract}"/>
/// nor <see cref="ITenantPartitionedCapability{TContract}"/>, for every tenant-isolation strategy, and when
/// any registered tenant-owned store resolves to a store the tenant-aware registration seam did not attest.
/// </summary>
/// <remarks>
/// <para>
/// This is the order-independent half of a two-part gate. The composition-time sweep asks the same
/// question of the same registrations, but it asks it at the instant <c>AddMultiTenancy</c> runs, and a
/// service collection is a mutable list: a store registered <em>after</em> that call is never seen, the
/// assertion never evaluates for it, and startup succeeds into the unconfined configuration. Reversing
/// two registration calls must not change whether a safety gate runs. Evaluating the assertion once the
/// collection is complete removes that degree of freedom by construction.
/// </para>
/// <para>
/// It is registered for every multi-tenant host rather than for one isolation strategy. Sharding does not
/// exempt a store: sharding confines tenants only while the tenant-to-shard mapping is injective, and the
/// mapping is consumer configuration that no startup check can establish, so a store whose reads are not
/// confined by some mechanism of its own is no safer there than under row discrimination.
/// </para>
/// <para>
/// The predicate is the same one the composition-time sweep uses, not a second copy of the rule. It
/// derives coverage from the registration and from each contract's own declaration, so a tenant-owned
/// contract added to the framework, or declared by a consumer, is covered the moment it is declared -
/// there is no list here to forget to update.
/// </para>
/// <para>
/// A capability marker is emitted once per contract, so the contract-level sweeps pass a host holding two
/// stores of one contract when only one was attested. The last check therefore builds every registered
/// tenant-owned store, in a scope, looks through each <see cref="IStoreDecorator"/> to the store underneath,
/// and refuses the start unless the tenant-aware registration seam attested that store's type for the
/// contract it is registered under. Stores are built here exactly as a consumer would first build them, so a
/// store that does I/O in its constructor does that I/O at host start.
/// </para>
/// </remarks>
// DO NOT convert this to a BackgroundService. IHostedService.StartAsync throwing REFUSES THE START,
// deterministically and before traffic; BackgroundService.ExecuteAsync throwing is governed by
// HostOptions.BackgroundServiceExceptionBehavior and runs asynchronously to startup, so the host may
// already be serving requests before the gate fires. That change would be invisible in the signature.
internal sealed class TenantOwnedCapabilityStartupValidator : IHostedService, IStartupPrerequisiteValidator
{
	// A decorator chain longer than this is a cycle, not a configuration.
	private const int MaxDecoratorDepth = 32;

	private readonly IServiceCollection _services;
	private readonly TenantIsolationStrategy _strategy;
	private readonly IServiceScopeFactory _scopeFactory;

	/// <summary>
	/// Initializes a new instance of the <see cref="TenantOwnedCapabilityStartupValidator"/> class.
	/// </summary>
	/// <param name="services">
	/// The collection the host was composed from. Held rather than snapshotted: the assertion must see
	/// every registration, including those made after <c>AddMultiTenancy</c>.
	/// </param>
	/// <param name="strategy">
	/// The isolation strategy the host selected. The per-contract requirements replayed below are properties
	/// of row discrimination, so replaying them under a different strategy would refuse configurations that
	/// composition time never refused -- which is a widening, not an order-independence fix.
	/// </param>
	/// <param name="scopeFactory">Creates the scope each registered tenant-owned store is built in.</param>
	/// <exception cref="ArgumentNullException">
	/// <paramref name="services"/> or <paramref name="scopeFactory"/> is <see langword="null"/>.
	/// </exception>
	public TenantOwnedCapabilityStartupValidator(
		IServiceCollection services,
		TenantIsolationStrategy strategy,
		IServiceScopeFactory scopeFactory)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(scopeFactory);

		_services = services;
		_strategy = strategy;
		_scopeFactory = scopeFactory;
	}

	/// <summary>
	/// Asserts every registered tenant-owned contract, and every registered tenant-owned store, presents a
	/// tenant capability before the host starts.
	/// </summary>
	/// <param name="cancellationToken">Propagates notification that the start should be canceled.</param>
	/// <returns>A task that completes when the configuration is permitted.</returns>
	/// <exception cref="InvalidOperationException">
	/// A registered tenant-owned contract presents neither tenant capability, or a registered tenant-owned store
	/// resolves to a store no tenant-aware registration attested.
	/// </exception>
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		ValidateRegistrations();

		var owned = new List<object>();
		await using var scope = _scopeFactory.CreateAsyncScope();
		try
		{
			RefuseUnattestedStores(scope.ServiceProvider, owned);
		}
		finally
		{
			foreach (var instance in owned)
			{
				if (instance is IAsyncDisposable asyncDisposable)
				{
					await asyncDisposable.DisposeAsync().ConfigureAwait(false);
				}
				else if (instance is IDisposable disposable)
				{
					disposable.Dispose();
				}
			}
		}
	}

	/// <inheritdoc />
	public void Validate()
	{
		ValidateRegistrations();

		var owned = new List<object>();
		using var scope = _scopeFactory.CreateScope();
		try
		{
			RefuseUnattestedStores(scope.ServiceProvider, owned);
		}
		finally
		{
			// Only the synchronous half is reachable here. A store this check built that is disposable only
			// asynchronously is left to the collector rather than blocked on.
			foreach (var instance in owned)
			{
				(instance as IDisposable)?.Dispose();
			}
		}
	}

	/// <summary>
	/// Does nothing; the guard holds no resources.
	/// </summary>
	/// <param name="cancellationToken">Propagates notification that the shutdown should no longer be graceful.</param>
	/// <returns>A completed task.</returns>
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	private void ValidateRegistrations()
	{
		// The specific per-contract requirements, replayed against the completed collection. The attribute
		// sweep below is a FLOOR that accepts either capability, and for at least one contract the two are not
		// interchangeable -- an outbox attesting ambient scoping is claiming a mechanism that would be a defect
		// if it were real -- so the floor alone cannot carry every contract into order-independence. This is
		// the same list the composition-time pass evaluates, not a second copy of it.
		if (_strategy == TenantIsolationStrategy.RowDiscriminator)
		{
			_ = MultiTenancyServiceCollectionExtensions.AssertPerContractCapabilities(_services);
		}

		_ = MultiTenancyServiceCollectionExtensions.RequireEveryTenantOwnedContractPresentsACapability(_services);

		RefuseStoresComposedAfterMultiTenancy();
	}

	// A capability marker is a fact about a CONTRACT, not about one descriptor, so the sweeps above accept a
	// tenant-unaware store registered after AddMultiTenancy whenever an earlier provider of the same contract
	// attested. Such a store is also outside the protection AddMultiTenancy applied at its call site: row
	// discrimination decorated only the descriptors present then, and sharding replaced the event and saga
	// stores with its routing store, which a later unkeyed registration displaces as the resolved service.
	// AddMultiTenancy registers this validator last but for its marker, so its position is that call site.
	private void RefuseStoresComposedAfterMultiTenancy()
	{
		var boundary = -1;
		for (var i = 0; i < _services.Count; i++)
		{
			if (_services[i].ServiceType == typeof(TenantOwnedCapabilityStartupValidator))
			{
				boundary = i;
				break;
			}
		}

		if (boundary < 0)
		{
			return;
		}

		for (var i = boundary + 1; i < _services.Count; i++)
		{
			var descriptor = _services[i];
			if (descriptor.IsKeyedDefaultForwardingAlias())
			{
				continue;
			}

			var serviceType = descriptor.ServiceType;
			var guarded = serviceType == typeof(IEventStore)
				|| serviceType == typeof(ISagaStore)
				|| (_strategy == TenantIsolationStrategy.RowDiscriminator
					&& serviceType.IsGenericType
					&& !serviceType.ContainsGenericParameters
					&& serviceType.GetGenericTypeDefinition() == typeof(IProjectionStore<>));

			if (guarded)
			{
				throw new InvalidOperationException(
					$"{serviceType.Name} is registered after AddMultiTenancy, so the {_strategy} tenant isolation "
					+ "applied by that call does not cover it and its reads are not confined to a tenant. Register "
					+ "persistence stores before calling AddMultiTenancy.");
			}
		}
	}

	// The per-store half. Every registration of a tenant-owned contract is built and unwrapped to the store
	// that does the reads and writes, and that store's type must carry an attestation the seam emitted for this
	// contract. Registrations of a concrete class are skipped: the framework resolves contracts, and the seam's
	// own concrete registration is what the contract registrations forward to.
	private void RefuseUnattestedStores(IServiceProvider provider, List<object> owned)
	{
		var attestations = new List<TenantStoreAttestation>();
		var descriptors = new ServiceDescriptor[_services.Count];
		_services.CopyTo(descriptors, 0);

		foreach (var descriptor in descriptors)
		{
			if (descriptor.ServiceType == typeof(TenantStoreAttestation)
				&& descriptor.GetImplementationInstance() is TenantStoreAttestation attestation)
			{
				attestations.Add(attestation);
			}
		}

		for (var i = 0; i < descriptors.Length; i++)
		{
			var descriptor = descriptors[i];
			var serviceType = descriptor.ServiceType;
			if (!serviceType.IsInterface
				|| serviceType.ContainsGenericParameters
				|| descriptor.IsKeyedDefaultForwardingAlias()
				|| (descriptor.IsKeyedService && ReferenceEquals(descriptor.ServiceKey, KeyedService.AnyKey)))
			{
				continue;
			}

			var contract = MultiTenancyServiceCollectionExtensions.ResolveTenantOwnedContract(serviceType)
				?? (serviceType == typeof(IOutboxStore) || serviceType == typeof(IColdEventStore)
					? serviceType
					: null);

			if (contract is null)
			{
				continue;
			}

			var resolved = Build(provider, descriptors, i, owned);
			var store = resolved;
			for (var depth = 0; depth < MaxDecoratorDepth && store is IStoreDecorator decorator; depth++)
			{
				store = decorator.InnerStore;
			}

			// Which mechanism a contract requires is asserted per contract above; this asks only whether the
			// store doing the work was attested at all.
			var attested = attestations.Exists(a =>
				(a.Contract == serviceType || contract.IsAssignableFrom(a.Contract))
				&& a.StoreType.IsInstanceOfType(store));

			if (!attested)
			{
				var through = ReferenceEquals(resolved, store)
					? string.Empty
					: $" (reached through the decorator {resolved.GetType().FullName})";

				throw new InvalidOperationException(
					$"{DisplayName(serviceType)} resolves to {store.GetType().FullName}{through}, which presents no "
					+ $"tenant capability for {DisplayName(contract)}: no tenant-aware registration attested that "
					+ "store type, so its reads and writes are not confined to a tenant even though another provider "
					+ "of the contract may be. Register the store through a tenant-aware provider registration, "
					+ "remove the other registration, or, for a decorator of your own that forwards every operation "
					+ $"to the store it wraps, implement {nameof(IStoreDecorator)}.");
			}

			// Sharding promises each tenant's rows live in that tenant's shard. A store that keeps every tenant in
			// one database confines its reads by a tenant column but breaks that promise, and under transactional
			// outbox staging it is worse: the row is written on the shard's transaction into a database no
			// processor drains. So under this strategy the store doing the work must declare that it routes by
			// shard.
			if (_strategy == TenantIsolationStrategy.Sharding && store is not ITenantShardRoutedStore)
			{
				var through = ReferenceEquals(resolved, store)
					? string.Empty
					: $" (reached through the decorator {resolved.GetType().FullName})";

				throw new InvalidOperationException(
					$"{DisplayName(serviceType)} resolves to {store.GetType().FullName}{through}, which keeps every "
					+ $"tenant's {DisplayName(contract)} rows in one shared database. The {_strategy} tenant-isolation "
					+ "strategy places each tenant's data in the store of its shard, and this store does not route by "
					+ "shard, so starting would place one tenant's rows outside its shard. Remove the registration, "
					+ $"register a store that routes by shard and implements {nameof(ITenantShardRoutedStore)}, or "
					+ $"select the {nameof(TenantIsolationStrategy.RowDiscriminator)} strategy.");
			}
		}
	}

	// The registration a contract resolves to is built through the container, so its lifetime and caching hold.
	// An earlier registration of the same service and key is shadowed there, so it is built from its own
	// descriptor; an instance this check constructs from a type is recorded so the caller disposes it.
	private static object Build(IServiceProvider provider, ServiceDescriptor[] descriptors, int index, List<object> owned)
	{
		var descriptor = descriptors[index];
		var shadowed = false;
		for (var j = index + 1; j < descriptors.Length; j++)
		{
			var later = descriptors[j];
			if (later.ServiceType == descriptor.ServiceType
				&& later.IsKeyedService == descriptor.IsKeyedService
				&& Equals(later.ServiceKey, descriptor.ServiceKey))
			{
				shadowed = true;
				break;
			}
		}

		if (!shadowed)
		{
			return descriptor.IsKeyedService
				? provider.GetRequiredKeyedService(descriptor.ServiceType, descriptor.ServiceKey)
				: provider.GetRequiredService(descriptor.ServiceType);
		}

		if (descriptor.GetImplementationInstance() is { } instance)
		{
			return instance;
		}

		if (descriptor.GetImplementationFactoryWithRequestedKey() is { } factory)
		{
			return factory(provider, descriptor.ServiceKey);
		}

		var implementationType = descriptor.GetImplementationType()
			?? throw new InvalidOperationException($"The registration of {descriptor.ServiceType} cannot be built.");
		var created = descriptor.IsKeyedService
			? KeyedStoreTypeActivator.Create(provider, descriptor.ServiceType, implementationType, descriptor.ServiceKey)
			: ActivatorUtilities.CreateInstance(provider, implementationType);
		owned.Add(created);
		return created;
	}

	private static string DisplayName(Type type)
	{
		if (!type.IsGenericType)
		{
			return type.Name;
		}

		var name = type.Name;
		var tick = name.IndexOf('`', StringComparison.Ordinal);
		return $"{(tick < 0 ? name : name[..tick])}<{string.Join(", ", type.GetGenericArguments().Select(DisplayName))}>";
	}
}
