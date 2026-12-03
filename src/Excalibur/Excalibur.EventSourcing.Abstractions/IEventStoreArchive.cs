// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing;

/// <summary>
/// Describes an aggregate with events eligible for archival to cold storage.
/// </summary>
/// <remarks>
/// The candidate carries the tenant that owns the events. Discovery enumerates across all tenants, so the
/// tenant term cannot be supplied by the caller; it is read from the row and flows unchanged into both the
/// cold write and the hot delete, so those two operations provably address the same tenant.
/// </remarks>
/// <param name="Tenant">The tenant partition that owns the aggregate's events.</param>
/// <param name="AggregateId">The aggregate identifier.</param>
/// <param name="AggregateType">The aggregate type name.</param>
/// <param name="ArchivableUpToVersion">
/// The inclusive ceiling of the safe archival prefix, before the first retained, ineligible, erased,
/// or unresolved event. Previously archived markers may occur inside this prefix.
/// </param>
/// <param name="EventCount">The number of payload-bearing events pending archival in the prefix.</param>
public sealed record ArchiveCandidate(
	KeyedTenantPartition Tenant,
	string AggregateId,
	string AggregateType,
	long ArchivableUpToVersion,
	int EventCount);

/// <summary>
/// ISP interface for event stores that support archive operations.
/// </summary>
/// <remarks>
/// <para>
/// This is an ISP extension to <see cref="IEventStore"/>. Providers that support
/// tiered storage implement this alongside <see cref="IEventStore"/> to enable
/// the <c>EventArchiveService</c> to discover and move old events to cold storage.
/// </para>
/// <para>
/// Hot store providers (SQL Server, Postgres) implement this interface.
/// The archive service uses it on a schedule to identify and archive old events.
/// </para>
/// </remarks>
public interface IEventStoreArchive
{
	/// <summary>
	/// Finds aggregates with events eligible for archival based on the archive policy.
	/// </summary>
	/// <remarks>
	/// Discovery is deliberately cross-tenant: one pass enumerates candidates for every tenant, and each
	/// returned candidate carries the tenant that owns it. Scoping this enumeration to a single tenant would
	/// stall archival for all others, so the tenant term is a result here, never a parameter.
	/// Candidates must contain pending work. Apply the policy's retention override and stop each stream's
	/// prefix at its first ineligible or unresolved event before applying the candidate batch limit.
	/// Read candidate payloads through the same hot store's <see cref="IEventStoreArchiveReader"/>
	/// capability, using the candidate's tenant, aggregate identity, and inclusive version ceiling.
	/// </remarks>
	/// <param name="policy">The archive policy criteria.</param>
	/// <param name="batchSize">Maximum number of candidates to return.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A list of aggregates with archivable events.</returns>
	Task<IReadOnlyList<ArchiveCandidate>> GetArchiveCandidatesAsync(
		ArchivePolicy policy,
		int batchSize,
		CancellationToken cancellationToken);

	/// <summary>
	/// Clears archived payloads from the hot store up to and including the specified version,
	/// preserving event identity, ordering, and archive markers.
	/// </summary>
	/// <param name="tenant">
	/// The tenant partition whose payloads are to be cleared. The update is addressed by this term, so a
	/// run for one tenant cannot clear another tenant's payloads for the same aggregate identifier.
	/// </param>
	/// <param name="aggregateId">The aggregate identifier.</param>
	/// <param name="aggregateType">The aggregate type name.</param>
	/// <param name="toVersion">The version up to which payloads should be cleared (inclusive).</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The number of event payloads cleared.</returns>
	/// <remarks>
	/// <para>
	/// The caller must bound this operation by both the candidate ceiling and the cold store's confirmed
	/// durable prefix. Completion of a write attempt alone does not establish that the full submitted
	/// range is durable. Preserve hot rows and their global positions so subscribers can hydrate them
	/// from cold storage without silently skipping committed events.
	/// </para>
	/// <para>
	/// The tenant term is required and must be the same one under which the cold write was confirmed.
	/// Implementations MUST emit it as a predicate on the deletion; a deletion addressed by aggregate
	/// identifier alone spans every tenant sharing that identifier and destroys events this call never
	/// archived.
	/// </para>
	/// <para>
	/// <b>This does NOT erase anything, and must never be relied on to discharge an erasure obligation.</b>
	/// The word <i>tombstone</i> describes the same mechanical act in two places with opposite consequences
	/// for the data, so the distinction is stated here rather than left to the reader: this call clears the
	/// HOT copy of a payload that has already been written to cold storage, so the data continues to exist
	/// and remains readable by hydrating the preserved row. Erasure tombstoning destroys the payload
	/// outright and the data does not survive anywhere. Treating a completed call here as evidence that a
	/// data subject's events are gone would record a compliance claim for data still held in the archive.
	/// To erase, use the compliance erasure path, which also destroys the archived copy.
	/// </para>
	/// </remarks>
	Task<int> TombstoneArchivedEventsUpToVersionAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		long toVersion,
		CancellationToken cancellationToken);
}
