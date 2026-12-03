// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Data;
using Excalibur.Dispatch;

using MongoDB.Driver;

namespace Excalibur.EventSourcing.MongoDB;

/// <summary>
/// The authoritative, tenant-bound, bounded stream reader for the MongoDB event store.
/// </summary>
/// <remarks>
/// <para>
/// Implementing <see cref="IEventStoreStreamReader"/> is what makes this store able to host workflows: a
/// workflow IS its journal, and <c>WorkflowExecutor.LoadHistoryAsync</c> rebuilds every instance through
/// this reader before choosing the next step. Without it the store could append and load aggregates but
/// no workflow could ever start on it.
/// </para>
/// <para>
/// No <c>GetService</c> override is needed. <see cref="IEventStore"/>'s default implementation answers
/// <c>serviceType.IsInstanceOfType(this) ? this : null</c>, so declaring the capability here is what
/// publishes it to the capability probe.
/// </para>
/// <para>
/// <b>The tenant parameter is a CROSS-CHECK, not a cross-tenant capability.</b> This store composes the
/// tenant into <c>StreamId</c> from the AMBIENT context, so a reader that simply reused that composition
/// would silently serve the ambient tenant's stream whoever the caller asked for — and it would look
/// correct under workflow replay, because the executor passes the ambient tenant. <c>Authorize</c>
/// therefore requires the explicit tenant to EQUAL the ambient scope and refuses otherwise -- and, more
/// importantly, every store access in this file is composed from the AUTHORIZED parameter, so a context
/// that changes value after authorization cannot redirect the read at all.
/// </para>
/// <para>
/// An earlier revision of this file claimed to "mirror the SQLite reader exactly" while re-reading the
/// ambient context to compose the key. That claim was false at the only line that mattered: SQLite binds
/// its tenant PARAMETER into the predicate, so the divergence is inexpressible there, whereas a second
/// ambient read makes it merely detectable -- and undetectable on an empty page, where no row exists to
/// compare.
/// </para>
/// <para>
/// <b>A page is verified to be a contiguous prefix, per row.</b> Returning a page with a hole would let a
/// caller advance a mark past an uncommitted version, and the caller cannot tell a short page from
/// exhaustion. Each row's version, aggregate identity and tenant are re-checked against what was asked
/// for, so a store that answers with a foreign or out-of-order row is refused rather than believed.
/// </para>
/// </remarks>
public sealed partial class MongoDbEventStore : IEventStoreStreamReader
{
	/// <inheritdoc />
	public async ValueTask<long> GetHeadAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		Authorize(tenant, aggregateId, aggregateType, cancellationToken);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filterBuilder = Builders<MongoDbEventDocument>.Filter;
		var filter = filterBuilder.And(
			filterBuilder.Eq(d => d.StreamId, BuildStreamId(tenant, aggregateId)),
			filterBuilder.Eq(d => d.AggregateType, aggregateType));

		var highest = await CommittedReads()
			.Find(filter)
			.Sort(Builders<MongoDbEventDocument>.Sort.Descending(d => d.Version))
			.Limit(1)
			.FirstOrDefaultAsync(cancellationToken)
			.ConfigureAwait(false);

		// -1 for an empty stream, matching the relational readers. 0 is a real version here, so it cannot
		// double as "nothing stored" -- the same collision this codebase removed from global position.
		return highest is null ? -1 : highest.Version;
	}

	/// <inheritdoc />
	public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		long afterVersion,
		int maxCount,
		CancellationToken cancellationToken)
	{
		Authorize(tenant, aggregateId, aggregateType, cancellationToken);
		ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1L);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);

		// Nothing can sit strictly above long.MaxValue, and incrementing it to compute the expected next
		// version would overflow.
		if (afterVersion == long.MaxValue)
		{
			return [];
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filterBuilder = Builders<MongoDbEventDocument>.Filter;
		var filter = filterBuilder.And(
			filterBuilder.Eq(d => d.StreamId, BuildStreamId(tenant, aggregateId)),
			filterBuilder.Eq(d => d.AggregateType, aggregateType),
			filterBuilder.Gt(d => d.Version, afterVersion));

		var documents = await CommittedReads()
			.Find(filter)
			.Sort(Builders<MongoDbEventDocument>.Sort.Ascending(d => d.Version))
			.Limit(maxCount)
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		// ToStoredEvent re-derives the tenant from StreamId and throws when the stream's partition does
		// not own the aggregate, so a foreign document cannot be mapped silently.
		var rows = documents.Select(d => d.ToStoredEvent(aggregateId)).ToList();

		var expected = afterVersion;
		foreach (var row in rows)
		{
			if (row.Version != ++expected
				|| !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
				|| !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal)
				|| !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal))
			{
				throw new InvalidOperationException(
					"The MongoDB stream page is not a contiguous prefix of the requested stream.");
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		return rows;
	}

	/// <summary>
	/// Composes the stream key from the AUTHORIZED partition, never from ambient context.
	/// </summary>
	/// <remarks>
	/// <see cref="IEventStoreStreamReader"/> requires a provider to "bind that exact value throughout each
	/// operation; later ambient tenancy cannot redirect a read". The store's ambient-reading overload
	/// cannot satisfy that: it is a second, independent read, so a context whose value changes between
	/// authorization and composition redirects the read to a partition nobody approved. Addressing the
	/// store from the parameter makes that divergence inexpressible rather than merely detectable, which
	/// is the shape the parameterised predicate in the SQLite reader already has.
	/// </remarks>
	private static string BuildStreamId(KeyedTenantPartition tenant, string aggregateId) =>
		TenantScopedKey.Compose(tenant.TenantId, aggregateId);

	/// <summary>
	/// The collection handle pinned to committed, primary reads.
	/// </summary>
	/// <remarks>
	/// The interface requires that "earlier snapshots, ambient transactions, caches and lagging replicas
	/// must not determine visibility", and adds that "connection ownership alone does not prove these
	/// guarantees". The relational readers establish this explicitly -- SQLite with a fresh connection and
	/// <c>PRAGMA read_uncommitted=0</c>, SQL Server by suppressing an ambient transaction and refusing a
	/// read-only replica. Leaving read preference to the consumer's connection string establishes nothing:
	/// a <c>?readPreference=secondaryPreferred</c> would serve a lagging member, and the head and the page
	/// could be answered by different members with different lag. Pinning here makes the guarantee HOLD
	/// rather than making its absence detectable. The sibling precedent is MongoDbPersistenceProvider.
	/// </remarks>
	private IMongoCollection<MongoDbEventDocument> CommittedReads() =>
		_eventsCollection!
			.WithReadPreference(ReadPreference.Primary)
			.WithReadConcern(ReadConcern.Majority);

	/// <summary>
	/// Refuses a read whose explicit tenant is not the ambient one, and validates the stream identity.
	/// </summary>
	/// <exception cref="UnauthorizedAccessException">
	/// The requested tenant is not the tenant of the current scope. The explicit parameter exists to make
	/// that divergence observable; serving the ambient stream anyway is the silent cross-tenant read this
	/// refusal prevents.
	/// </exception>
	private void Authorize(
		KeyedTenantPartition tenant, string aggregateId, string aggregateType, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ObjectDisposedException.ThrowIf(_disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		if (!tenant.Equals(KeyedTenantPartition.FromContext(_tenantContext)))
		{
			throw new UnauthorizedAccessException(
				"The requested MongoDB stream tenant is outside the current scope.");
		}

		cancellationToken.ThrowIfCancellationRequested();
	}
}
