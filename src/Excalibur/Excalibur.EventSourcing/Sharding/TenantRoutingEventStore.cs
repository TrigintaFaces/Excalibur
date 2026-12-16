// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Decorators;

namespace Excalibur.EventSourcing.Sharding;

/// <summary>
/// Decorator that routes <see cref="IEventStore"/> operations to the correct
/// tenant's shard based on the current <see cref="ITenantContext"/>.
/// </summary>
/// <remarks>
/// <para>
/// Registered as a singleton router with an unkeyed scoped alias and a keyed default singleton alias
/// when <c>IEventSourcingBuilder.EnableTenantSharding(...)</c> is called.
/// Ordinary <see cref="IEventStore"/> methods route using the current tenant.
/// </para>
/// <para>
/// Store instances are cached per shard ID via <see cref="ITenantStoreResolver{TStore}"/>
/// to avoid creating new connections per call.
/// </para>
/// <para>
/// <b>Erasure.</b> This store also implements <see cref="IEventStoreErasure"/> and forwards it the same
/// way every other operation is forwarded: resolved to the ambient tenant's shard, never to a single
/// fixed inner. A capability probe (<see cref="GetService"/>) therefore answers for the resolved shard's
/// own store, not for this router's static type — a router over shards that do not support erasure must
/// not claim they do.
/// </para>
/// </remarks>
internal sealed class TenantRoutingEventStore : IEventStore, IEventStoreErasure, ITenantShardRoutedStore
{
	private readonly ITenantStoreResolver<IEventStore> _resolver;
	private readonly ITenantContext _tenantContext;

	// Public on a type that is internal sealed, so this widens nothing outside the assembly. It is public
	// because AddTenantAwareStore derives the tenancy mechanism from the PUBLIC constructors, and an
	// internal one is invisible to that probe: the seam would classify this store as having no tenancy
	// mechanism and emit no capability marker, which is the opposite of the truth -- it reads the ambient
	// tenant below and refuses without one.
	public TenantRoutingEventStore(
		ITenantStoreResolver<IEventStore> resolver,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(resolver);
		ArgumentNullException.ThrowIfNull(tenantContext);

		_resolver = resolver;
		_tenantContext = tenantContext;
	}

	/// <inheritdoc />
	public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		var store = ResolveStore();
		return store.LoadAsync(aggregateId, aggregateType, cancellationToken);
	}

	/// <inheritdoc />
	public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		var store = ResolveStore();
		return store.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken);
	}

	/// <inheritdoc />
	public ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		var store = ResolveAppendStore(aggregateId, aggregateType, events, cancellationToken, out var captured, out _);
		return store.AppendAsync(aggregateId, aggregateType, captured, expectedVersion, cancellationToken);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Routed to the ambient tenant's own shard, exactly like <see cref="LoadAsync(string, string, CancellationToken)"/>
	/// and <see cref="AppendAsync"/> — never to a fixed inner. Fails closed with
	/// <see cref="TenantRequiredException"/> when no tenant is ambient, and with
	/// <see cref="NotSupportedException"/> when the resolved shard's own store does not support erasure.
	/// </remarks>
	public Task<int> EraseEventsAsync(
		string aggregateId,
		string aggregateType,
		Guid erasureRequestId,
		CancellationToken cancellationToken)
		=> RequireErasure(ResolveStore()).EraseEventsAsync(aggregateId, aggregateType, erasureRequestId, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// Routed to the ambient tenant's own shard. See <see cref="EraseEventsAsync"/> for the failure modes.
	/// </remarks>
	public Task<bool> IsErasedAsync(string aggregateId, string aggregateType, CancellationToken cancellationToken)
		=> RequireErasure(ResolveStore()).IsErasedAsync(aggregateId, aggregateType, cancellationToken);

	/// <summary>
	/// Resolves optional capabilities through the ambient tenant's outer shard store.
	/// </summary>
	/// <param name="serviceType">The capability interface being resolved.</param>
	/// <returns>
	/// This router when <paramref name="serviceType"/> is <see cref="IEventStoreErasure"/> and the ambient
	/// tenant's resolved shard provides it; the router itself when <paramref name="serviceType"/> is
	/// <see cref="IEventStore"/>; a mediated bounded reader or transactional view when the selected
	/// outer store supports that capability; otherwise <see langword="null"/>.
	/// </returns>
	/// <remarks>
	/// A plain type test (<c>this is IEventStoreErasure</c>) would read this class's unconditional interface
	/// declaration and answer <see langword="true"/> for every shard, including one whose own store cannot
	/// erase — the same over-claiming hazard <see cref="Decorators.DelegatingEventStore"/> documents for
	/// decorators. The probe is resolved against the resolved shard instead, so a router over shards that
	/// cannot erase truthfully answers <see langword="null"/>. Resolving requires an ambient tenant, so this
	/// probe fails closed with <see cref="TenantRequiredException"/> exactly as every other operation on
	/// this store does — there is no shard-independent answer to "can this router erase".
	/// A bounded reader captures the tenant and outer store binding at resolution. Every read requires
	/// the same authorized tenant and outer binding; it never redirects an existing run to another store.
	/// This check is not a migration fence and cannot detect changes hidden inside the same binding,
	/// or a binding replaced and restored between observations.
	/// </remarks>
	/// <exception cref="ArgumentNullException"><paramref name="serviceType"/> is <see langword="null"/>.</exception>
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IEventStoreStreamReader))
		{
			var tenant = KeyedTenantPartition.FromContext(_tenantContext);
			var store = _resolver.Resolve(tenant.TenantId);
			return store.GetService(serviceType) is IEventStoreStreamReader reader
				? new TenantRoutingStreamReader(this, tenant, store, reader) : null;
		}

		if (serviceType == typeof(IEventStoreErasure))
		{
			return ResolveStore().GetService(serviceType) is null ? null : this;
		}

		// The transactional append+outbox capability must be forwarded, not dropped. Answering null here
		// does not degrade the caller loudly: EventSourcedRepository falls back to staging the outbox on
		// its own connection, so the events and the outbox rows stop sharing a transaction and integration
		// events are silently lost whenever the append commits and the staging does not. Over a sharded
		// deployment that is every tenant, on providers that do support the capability.
		//
		// Nothing upstream catches it either. The startup validator probes the DI REGISTRATION rather than
		// the resolved store, and the registration is present because the shard's provider registers it —
		// so startup passes while the resolved chain has lost the capability.
		//
		// The view re-resolves the shard on EVERY call rather than closing over one, which is the whole
		// difference between this router and the decorators it sits beside: they wrap ONE inner store, and
		// the shard this router delegates to is a function of the ambient tenant. Capturing a shard here
		// would pin the first tenant's shard into a capability the next tenant then uses.
		if (serviceType == typeof(ITransactionalEventStore))
		{
			return ResolveStore().GetService(serviceType) is null ? null : new TenantRoutingTransactionalView(this);
		}

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

	// A bounded stream run has an explicit address and must not silently switch history between pages.
	// Compare the outer store, not just a shared provider marker: replacement wrappers may restrict access.
	private sealed class TenantRoutingStreamReader(
		TenantRoutingEventStore owner, KeyedTenantPartition capturedTenant, IEventStore capturedStore,
		IEventStoreStreamReader capturedReader) : IEventStoreStreamReader
	{
		public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, CancellationToken cancellationToken)
		{
			RequireCapturedRoute(tenant, cancellationToken);
			return capturedReader.GetHeadAsync(tenant, aggregateId, aggregateType, cancellationToken);
		}

		public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
		{
			RequireCapturedRoute(tenant, cancellationToken);
			return capturedReader.LoadPageAsync(tenant, aggregateId, aggregateType, afterVersion, maxCount, cancellationToken);
		}

		private void RequireCapturedRoute(KeyedTenantPartition tenant, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(tenant);
			cancellationToken.ThrowIfCancellationRequested();
			var authorized = KeyedTenantPartition.FromContext(owner._tenantContext);
			cancellationToken.ThrowIfCancellationRequested();
			if (!capturedTenant.Equals(tenant) || !capturedTenant.Equals(authorized))
			{
				throw new InvalidOperationException("The bounded reader belongs to a different tenant scope.");
			}
			var current = owner._resolver.Resolve(capturedTenant.TenantId);
			cancellationToken.ThrowIfCancellationRequested();
			if (!ReferenceEquals(current, capturedStore))
			{
				throw new InvalidOperationException("The tenant's outer event-store binding changed. Resolve a new bounded reader before reading another stream run.");
			}
		}
	}

	/// <summary>
	/// Routes a transactional append+outbox to the ambient tenant's shard, resolving the shard per call.
	/// </summary>
	/// <remarks>
	/// Every member other than the transactional append defers to the router, so the routing and the
	/// fail-closed tenant check stay in one place.
	/// </remarks>
	private sealed class TenantRoutingTransactionalView(TenantRoutingEventStore outer)
		: EventStoreCapabilityView(outer), ITransactionalEventStore
	{
		public ValueTask<AppendResult> AppendWithOutboxStagingAsync(
			string aggregateId,
			string aggregateType,
			IEnumerable<EventData> events,
			long expectedVersion,
			Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(stageOutbox);
			var shard = outer.ResolveAppendStore(aggregateId, aggregateType, events, cancellationToken, out var captured, out var tenant);

			// Resolved fresh with the shard, for the same reason the shard itself is: a capability captured
			// at construction would belong to whichever tenant happened to resolve first.
			var capability = shard.GetService(typeof(ITransactionalEventStore));
			outer.RequireAppendTenant(tenant, cancellationToken);
			return capability is ITransactionalEventStore transactional
				? transactional.AppendWithOutboxStagingAsync(
					aggregateId, aggregateType, captured, expectedVersion, stageOutbox, cancellationToken)
				: throw new NotSupportedException(
					$"The resolved shard's event store ({shard.GetType().Name}) does not support "
					+ "transactional outbox staging (ITransactionalEventStore). The capability probe "
					+ "answered for a different shard, so the shards backing this deployment do not agree "
					+ "on it.");
		}
	}

	private static IEventStoreErasure RequireErasure(IEventStore resolvedShard)
		=> resolvedShard.GetService(typeof(IEventStoreErasure)) as IEventStoreErasure
			?? throw new NotSupportedException(
				$"The resolved shard's event store ({resolvedShard.GetType().Name}) does not support GDPR erasure (IEventStoreErasure).");

	private IEventStore ResolveAppendStore(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		CancellationToken cancellationToken,
		out List<EventData> captured,
		out TenantScope tenant)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		cancellationToken.ThrowIfCancellationRequested();

		// Preserve the operation's tenant before enumerating caller-owned input, but do not invoke
		// the shard resolver (which may construct provider resources) until the whole batch is valid.
		tenant = TenantScope.FromContext(_tenantContext);
		captured = [.. events];
		var identities = captured.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
		foreach (var evt in captured)
		{
			ArgumentNullException.ThrowIfNull(evt);
			if (identities is not null && !identities.Add(evt.EventId))
			{
				throw new ArgumentException("An append requires distinct event identifiers.", nameof(events));
			}
		}

		RequireAppendTenant(tenant, cancellationToken);
		var store = _resolver.Resolve(tenant.TenantId);
		RequireAppendTenant(tenant, cancellationToken);
		return store;
	}

	private void RequireAppendTenant(TenantScope expected, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		// Producer, resolver and capability callbacks can establish a different ambient scope. A
		// provider must not capture that changed tenant after this router selected the original shard.
		if (TenantScope.FromContext(_tenantContext) != expected)
		{
			throw new InvalidOperationException("The tenant context changed while preparing the event append.");
		}
		cancellationToken.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// Resolves the shard for the ambient tenant, failing closed when none is established.
	/// </summary>
	/// <returns>The event store for the ambient tenant's shard.</returns>
	/// <exception cref="TenantRequiredException">
	/// No tenant is resolved. The guard is <see cref="TenantScope.FromContext(ITenantContext)"/> rather than a
	/// local null check, so this path throws the same documented type as every other tenant-required path in
	/// the framework — a consumer's <c>catch (TenantRequiredException)</c> handler covers routing too.
	/// </exception>
	private IEventStore ResolveStore() => _resolver.Resolve(TenantScope.FromContext(_tenantContext).TenantId);
}
