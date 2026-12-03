// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// Extends <see cref="IEventStore"/> with GDPR Article 17 (Right to Erasure) support.
/// </summary>
/// <remarks>
/// <para>
/// Implementations perform cryptographic erasure by redacting or deleting event data
/// for a given aggregate. The stream itself may be retained (with tombstoned payloads)
/// to preserve the event sequence for other aggregates that reference these events.
/// </para>
/// <para>
/// Event stores that do not support erasure should not implement this interface.
/// </para>
/// <para>
/// This is a <b>capability of the event store</b>, not a separately registered service. It is never added to
/// the service collection on its own, so resolving it from the container always yields <see langword="null"/>.
/// Probe the resolved <see cref="IEventStore"/> instead:
/// </para>
/// <code>
/// var eventStore = serviceProvider.GetRequiredKeyedService&lt;IEventStore&gt;("default");
/// if (eventStore.GetService(typeof(IEventStoreErasure)) is IEventStoreErasure erasure)
/// {
///     _ = await erasure.EraseEventsAsync(aggregateId, aggregateType, requestId, cancellationToken);
/// }
/// </code>
/// <para>
/// Ask the store for the capability, as above; do not test its type. A store is commonly reached through a
/// decorator, whose own interface list is fixed when it is compiled while the capabilities of the store it
/// wraps are known only at run time — so a type test reports the decorator and answers <see langword="false"/>
/// for a store that supports erasure perfectly well. A decorator answers this probe on behalf of the store it
/// wraps, and a decorator that cannot honour the capability over its inner store answers <see langword="null"/>
/// rather than claiming it.
/// </para>
/// <para>
/// <b>Tenant confinement.</b> Both operations are confined to the ambient tenant established for this store
/// instance: <see cref="EraseEventsAsync"/> tombstones only that tenant's stream for the given aggregate, and
/// <see cref="IsErasedAsync"/> answers only for it. The confinement is structural, not conventional, and the
/// mechanism differs by provider family. The relational stores bind an unconditional tenant term on every
/// erase and existence check, routed through a partition type that has no empty inhabitant, so a tenant-less
/// erase is unconstructable rather than merely unwritten; the document and in-memory stores address a key
/// whose leading segment is the owning tenant, so another tenant's stream is unaddressable rather than
/// filtered out. Under ambient multi-tenancy the composition additionally refuses an erase that never
/// resolved a tenant, before any row is mutated.
/// </para>
/// <para>
/// <b>Where a provider composes the tenant into a key, the composition is injective.</b> Erasure is
/// destructive and irreversible — a confinement failure here destroys another tenant's history rather than
/// disclosing it — so the tenant and the record identifier are encoded, not concatenated: no pair of
/// identifiers can compose to another pair's key, whatever characters they contain. Identifiers
/// containing the separator are supported and need no special handling by the caller. A store presenting
/// no tenant capability marker is not confined by the framework.
/// </para>
/// </remarks>
[TenantOwned]
public interface IEventStoreErasure
{
	/// <summary>
	/// Erases all event payloads for the specified aggregate, replacing them with
	/// a tombstone marker.
	/// </summary>
	/// <param name="aggregateId">The aggregate whose events should be erased.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="erasureRequestId">The GDPR erasure request tracking ID for audit purposes.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The number of events that were erased.</returns>
	/// <remarks>
	/// <para>
	/// Confined to the ambient tenant established for this store instance: tombstones events only in the
	/// caller's own tenant's stream for <paramref name="aggregateId"/>, and cannot reach or be triggered
	/// by another tenant's stream under the same identifier.
	/// </para>
	/// <para>
	/// <b>IMPLEMENTATION OBLIGATION — THIS MUST BE ALL-OR-NOTHING.</b> An interrupted erase must leave the
	/// stream exactly as it was. It must not leave some events tombstoned and others carrying payloads,
	/// and that is not a quality preference: <see cref="IsErasedAsync"/> answers EXISTENTIALLY — it reports
	/// erased when ANY event in the stream carries the tombstone marker — so a partly-tombstoned stream
	/// reports itself FULLY ERASED while the surviving events still hold personal data, and a projection
	/// ordered globally still folds them. The erasure then completes, a certificate can be signed over it,
	/// and nothing downstream ever learns.
	/// </para>
	/// <para>
	/// The existential form of <see cref="IsErasedAsync"/> is CORRECT, and it is correct only because this
	/// obligation holds. Every shipped relational provider satisfies it by erasing in a single statement,
	/// which is why the dependency has never been visible. An implementation that applies the erase
	/// per-document, per-partition or per-shard does NOT satisfy it by default and must take a transaction
	/// or session to do so. Do not resolve a conflict here by weakening the predicate: that would make one
	/// provider answer a different question from the others about the same contract, and would silently
	/// redefine erasure for a stream whose events were resurrected after the fact.
	/// </para>
	/// <para>
	/// A conformance arm for this must CONSTRUCT a partly-tombstoned stream. A stream erased normally in one
	/// call never reaches that state, so an arm over a normally-erased stream passes against the defect.
	/// </para>
	/// </remarks>
	Task<int> EraseEventsAsync(
		string aggregateId,
		string aggregateType,
		Guid erasureRequestId,
		CancellationToken cancellationToken);

	/// <summary>
	/// Checks whether erasure has been performed for the specified aggregate.
	/// </summary>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns><see langword="true"/> if the aggregate's events have been erased; otherwise, <see langword="false"/>.</returns>
	/// <remarks>
	/// Confined to the ambient tenant established for this store instance: answers for the caller's own
	/// tenant's stream, never another tenant's stream under the same identifier.
	/// </remarks>
	Task<bool> IsErasedAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken);
}
