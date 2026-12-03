// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Excalibur.Data;
using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

using Microsoft.Azure.Cosmos;

namespace Excalibur.EventSourcing.CosmosDb;

/// <summary>
/// The authoritative, tenant-bound, bounded stream reader for the Cosmos DB event store.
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
/// <b>How the head is observed, and why nothing is written.</b> Under Session, Consistent Prefix and
/// Eventual consistency a plain read is served by a single replica, and a client that has not itself written
/// to the partition reads as Eventual, so a plain read can lag an append made by another process. Each call
/// therefore reads the stream head inside a transactional batch that contains only that read. The SDK
/// classifies a batch as a write operation, so it is executed on the write path by the partition's primary
/// in the account's single write region - the same place the append's conditional batch is decided - and it
/// observes the head as of that execution, including its absence. A read-only batch writes nothing: it does
/// not change the head's ETag, so readers never invalidate an append's admission or one another, and a read
/// of a stream that was never written persists no document.
/// That the service evaluates a read-only batch at the primary is inferred from that routing; the service
/// documentation does not state it separately, so it is UNVERIFIED against a multi-replica account.
/// </para>
/// <para>
/// <b>Pages, and why a lagging replica is safe.</b> The page query is an ordinary read. Under Strong
/// consistency, and under Bounded Staleness when the client reads from the account's write region, it is a
/// quorum read in that region and holds every committed version. Under Session consistency it carries the
/// client's own session token, so it reflects every append this client made, but an append made by another
/// client can still be missing from the replica that answers. That is why a page must contain every
/// committed version up to the head just observed (bounded by the requested count): a replica that has not
/// caught up surfaces as a refused page, never as a short one, and a replay that meets one fails and can be
/// retried. The session token of the read-only batch is not passed to the query: the emulator answers a
/// query carrying it with "read session not available".
/// </para>
/// <para>
/// <b>Account requirement:</b> the account default consistency, and any client-level override, must be
/// Session or stronger. Below Session, and for a Bounded Staleness client reading from a read region, the
/// query is not bound to the latest commit, so refused pages become more likely; the head itself is always
/// observed on the write path.
/// </para>
/// <para>
/// <b>A page is verified to be a contiguous prefix, per row.</b> Each row's version, stream key, aggregate
/// identity and tenant are re-checked against what was asked for, so a hole, a foreign row or an
/// out-of-order row is refused rather than believed.
/// </para>
/// </remarks>
public sealed partial class CosmosDbEventStore : IEventStoreStreamReader
{
	// Test seam: replaces the rows a page query returned, to simulate a lagging replica or a foreign row.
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
		var head = await ReadHeadOnWritePathAsync(streamId, aggregateId, aggregateType, cancellationToken)
			.ConfigureAwait(false);
		if (head is null)
		{
			await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			return -1;
		}

		return head.Version;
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
		var head = await ReadHeadOnWritePathAsync(streamId, aggregateId, aggregateType, cancellationToken)
			.ConfigureAwait(false);
		if (head is null || head.Version <= afterVersion)
		{
			if (head is null)
			{
				await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			}

			return [];
		}

		var expected = (int)Math.Min(maxCount, head.Version - afterVersion);
		var query = new QueryDefinition(
				"SELECT TOP @count * FROM c WHERE c.streamId = @streamId AND c.id != @headId AND c.id != @manifestId AND c.version > @afterVersion ORDER BY c.version")
			.WithParameter("@count", expected)
			.WithParameter("@streamId", streamId)
			.WithParameter("@headId", HeadDocumentId)
			.WithParameter("@manifestId", ManifestDocumentId)
			.WithParameter("@afterVersion", afterVersion);
		var queryOptions = new QueryRequestOptions
		{
			PartitionKey = new Microsoft.Azure.Cosmos.PartitionKey(streamId),
			MaxItemCount = expected,
		};

		var documents = new List<CloudStoredEvent>(expected);
		using (var iterator = _container!.GetItemQueryIterator<EventDocument>(query, requestOptions: queryOptions))
		{
			while (iterator.HasMoreResults && documents.Count < expected)
			{
				var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
				documents.AddRange(response.Select(ToCloudStoredEvent));
			}
		}

		var page = StreamPageInterceptor?.Invoke(documents) ?? documents;

		// Every version up to the observed head is committed, so a shorter page means the answering replica
		// had not applied them or a version is missing. Either way it is not the next prefix.
		if (page.Count != expected)
		{
			throw new InvalidOperationException(
				"The Cosmos DB stream page does not hold every committed version up to the stream head.");
		}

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
					"The Cosmos DB stream page is not a contiguous prefix of the requested stream.");
			}

			rows.Add(row);
		}

		cancellationToken.ThrowIfCancellationRequested();
		return rows;
	}

	/// <summary>
	/// Reads the stream head in a read-only transactional batch, which executes on the write path and writes
	/// nothing.
	/// </summary>
	/// <returns>The validated head, or <see langword="null"/> when the stream has no head document.</returns>
	private async Task<EventDocument?> ReadHeadOnWritePathAsync(
		string streamId, string aggregateId, string aggregateType, CancellationToken cancellationToken)
	{
		using var response = await _container!
			.CreateTransactionalBatch(new Microsoft.Azure.Cosmos.PartitionKey(streamId))
			.ReadItem(HeadDocumentId)
			.ExecuteAsync(cancellationToken)
			.ConfigureAwait(false);

		if (response.StatusCode == HttpStatusCode.NotFound)
		{
			return null;
		}

		if (!response.IsSuccessStatusCode)
		{
			throw new CosmosException(
				"The Cosmos DB stream head could not be read: " + response.ErrorMessage,
				response.StatusCode, 0, response.ActivityId, response.RequestCharge);
		}

		var head = response.GetOperationResultAtIndex<EventDocument>(0).Resource;
		ValidateHead(head, streamId, aggregateId, aggregateType);
		return head;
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
				"The requested Cosmos DB stream tenant is outside the current scope.");
		}
	}
}
