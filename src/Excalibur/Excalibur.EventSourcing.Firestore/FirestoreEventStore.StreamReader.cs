// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.Firestore;

/// <summary>
/// The authoritative, tenant-bound, bounded stream reader for the Firestore event store.
/// </summary>
/// <remarks>
/// <para>
/// Implementing <see cref="IEventStoreStreamReader"/> is what lets this store host workflows: a workflow
/// is rebuilt from its journal through this reader before the next step is chosen. <see cref="GetService"/>
/// answers <c>serviceType.IsInstanceOfType(this) ? this : null</c>, so declaring the capability publishes it.
/// </para>
/// <para>
/// <b>The tenant parameter is authorized, then bound.</b> The explicit tenant must equal the tenant of the
/// current scope, and every key in this file is composed from that authorized value. The ambient context is
/// read once, for the comparison, so a context whose value changes afterwards cannot redirect the read.
/// </para>
/// <para>
/// <b>Reads observe committed, current state.</b> Every read here is a standalone query, issued outside
/// any transaction and without a read time. The Firestore Native mode documentation states that reads are
/// strongly consistent by default and that a client receives stale reads only by opting into the
/// <c>read_time</c> read option (https://docs.cloud.google.com/firestore/native/docs/understand-reads-writes-scale);
/// this reader sets no read time. That page sits in the Native mode (Standard edition) documentation;
/// the guarantee is not separately documented here for the Enterprise edition.
/// </para>
/// <para>
/// <b>A page is verified to be a contiguous prefix, per row.</b> Each row's version, stream key, aggregate
/// identity and tenant are re-checked against what was asked for, so a hole, a foreign row or an
/// out-of-order row is refused rather than believed.
/// </para>
/// </remarks>
public sealed partial class FirestoreEventStore : IEventStoreStreamReader
{
	// Test seam: replaces the rows a page query returned, to simulate a missing or foreign row.
	internal Func<IReadOnlyList<CloudStoredEvent>, IReadOnlyList<CloudStoredEvent>>? StreamPageInterceptor { get; init; }

	/// <inheritdoc />
	public async ValueTask<long> GetHeadAsync(
		KeyedTenantPartition tenant,
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		Authorize(tenant, aggregateId, aggregateType, cancellationToken);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var streamId = BuildStreamId(tenant, aggregateType, aggregateId);
		var snapshot = await _db!.Collection(_options.EventsCollectionName)
			.WhereEqualTo("streamId", streamId)
			.OrderByDescending("version")
			.Limit(1)
			.GetSnapshotAsync(cancellationToken)
			.ConfigureAwait(false);

		if (snapshot.Count == 0)
		{
			// -1, not 0: 0 is a real version, so it cannot double as "nothing stored".
			await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			return -1;
		}

		var highest = snapshot.Documents[0];
		if (!highest.TryGetValue<long>("version", out var version)
			|| !MatchesStoredStream(highest, streamId, aggregateId, aggregateType, version))
		{
			throw new InvalidOperationException(
				"The Firestore stream head does not belong to the requested stream.");
		}

		return version;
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

		// Nothing sits strictly above long.MaxValue, and computing the next version would overflow.
		if (afterVersion == long.MaxValue)
		{
			return [];
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var streamId = BuildStreamId(tenant, aggregateType, aggregateId);
		var snapshot = await _db!.Collection(_options.EventsCollectionName)
			.WhereEqualTo("streamId", streamId)
			.WhereGreaterThan("version", afterVersion)
			.OrderBy("version")
			.Limit(maxCount)
			.GetSnapshotAsync(cancellationToken)
			.ConfigureAwait(false);

		var documents = snapshot.Documents.Select(ToCloudStoredEvent).ToList();
		var page = StreamPageInterceptor?.Invoke(documents) ?? documents;

		var rows = new List<StoredEvent>(page.Count);
		var next = afterVersion;
		foreach (var document in page)
		{
			// ToStoredEvent re-derives the tenant from the stream key and refuses a key that does not own the
			// row's aggregate, so a foreign document cannot be mapped silently.
			var row = string.Equals(document.PartitionKeyValue, streamId, StringComparison.Ordinal)
				? ToStoredEvent(document)
				: null;
			if (row is null
				|| row.Version != ++next
				|| !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
				|| !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal)
				|| !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal))
			{
				throw new InvalidOperationException(
					"The Firestore stream page is not a contiguous prefix of the requested stream.");
			}

			rows.Add(row);
		}

		if (rows.Count == 0 && afterVersion == -1)
		{
			await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
		}

		cancellationToken.ThrowIfCancellationRequested();
		return rows;
	}

	/// <summary>
	/// Composes the stream key from the AUTHORIZED partition, never from ambient context.
	/// </summary>
	private static string BuildStreamId(KeyedTenantPartition tenant, string aggregateType, string aggregateId) =>
		TenantScopedKey.Compose(tenant.TenantId, aggregateType, aggregateId);

	/// <summary>
	/// Refuses a read whose explicit tenant is not the ambient one, and validates the stream identity.
	/// </summary>
	/// <exception cref="UnauthorizedAccessException">
	/// The requested tenant is not the tenant of the current scope.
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
				"The requested Firestore stream tenant is outside the current scope.");
		}
	}
}
