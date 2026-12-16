// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Net;

using Excalibur.Dispatch;

using Microsoft.Azure.Cosmos;

namespace Excalibur.Inbox.CosmosDb;

public sealed partial class CosmosDbInboxStore
{
	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		// This store has no expiring lease. Processing claims cannot be reclaimed by a query.
		var sql = "SELECT * FROM c WHERE c.status = @failed "
			+ "AND (NOT IS_DEFINED(c.recovery_disposition) OR c.recovery_disposition = 0)";
		if (olderThan.HasValue)
		{
			sql += " AND (NOT IS_DEFINED(c.last_attempt_at) OR IS_NULL(c.last_attempt_at) OR c.last_attempt_at < @olderThan)";
		}

		var query = new QueryDefinition(sql).WithParameter("@failed", (int)InboxStatus.Failed);
		if (olderThan.HasValue)
		{
			_ = query.WithParameter("@olderThan", olderThan.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
		}

		using var iterator = _container!.GetItemQueryIterator<CosmosDbInboxDocument>(query,
			requestOptions: new QueryRequestOptions { MaxItemCount = batchSize });
		var entries = new List<InboxEntry>(batchSize);
		while (iterator.HasMoreResults && entries.Count < batchSize)
		{
			var page = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
			foreach (var document in page)
			{
				if (entries.Count == batchSize)
				{
					break;
				}

				entries.Add(document.ToInboxEntry());
			}
		}

		return entries;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// This operation is unfenced. The caller must exclude concurrent ordinary inbound and administrative
	/// activity for this entry throughout recovery, not merely run one background processor. The ETag
	/// protects the checked write but does not create an ownership term for the earlier queue handoff.
	/// </remarks>
	public async ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRetryCount);
		if (disposition is not (InboxRecoveryDisposition.DeadLetterAcknowledged or InboxRecoveryDisposition.Discarded))
		{
			throw new ArgumentOutOfRangeException(nameof(disposition));
		}

		if (recordFailure && expectedRetryCount == int.MaxValue)
		{
			throw new ArgumentOutOfRangeException(nameof(expectedRetryCount));
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var documentId = CosmosDbInboxDocument.CreateId(messageId, handlerType, tenant.TenantId);
		var partition = ResolvePartitionKey(handlerType);
		for (var attempt = 0; attempt < MarkFailedMaxEtagRetries; attempt++)
		{
			ItemResponse<CosmosDbInboxDocument> response;
			try
			{
				response = await _container!.ReadItemAsync<CosmosDbInboxDocument>(documentId, partition,
					cancellationToken: cancellationToken).ConfigureAwait(false);
			}
			catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
			{
				return false;
			}

			var document = response.Resource;
			if ((InboxStatus)document.Status is not (InboxStatus.Failed or InboxStatus.Processing)
				|| document.RetryCount != expectedRetryCount
				|| document.RecoveryDisposition != (int)InboxRecoveryDisposition.None)
			{
				return false;
			}

			document.Status = (int)InboxStatus.Failed;
			document.RecoveryDisposition = (int)disposition;
			document.LastError = errorMessage;
			if (recordFailure)
			{
				document.RetryCount = checked(expectedRetryCount + 1);
				document.LastAttemptAt = DateTimeOffset.UtcNow;
			}

			try
			{
				_ = await _container!.ReplaceItemAsync(document, documentId, partition,
					new ItemRequestOptions { IfMatchEtag = response.ETag }, cancellationToken).ConfigureAwait(false);
				return true;
			}
			catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
			{
				// Re-evaluate the current state; a lost conditional write has no effects.
			}
			catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
			{
				return false;
			}
		}

		throw new InvalidOperationException($"Failed to record inbox recovery disposition on '{documentId}' due to concurrent modification.");
	}
}
