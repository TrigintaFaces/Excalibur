// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Firestore;

using Excalibur.Dispatch;

using Google.Cloud.Firestore;

using Grpc.Core;

namespace Excalibur.Inbox.Firestore;

public sealed partial class FirestoreInboxStore
{
	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(
		string messageId, string handlerType, TimeSpan leaseDuration, DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken) =>
		AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, lastAttemptBefore, cancellationToken, recoveryOnly: true);

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var entries = new List<InboxEntry>(batchSize);
		foreach (var status in new[] { InboxStatus.Failed, InboxStatus.Processing })
		{
			// A field equality query would omit legacy documents without the marker. Page through
			// status candidates instead, so acknowledged rows cannot fill and hide a later page.
			var query = _collection!.WhereEqualTo("status", (int)status).OrderBy(FieldPath.DocumentId).Limit(batchSize);
			while (entries.Count < batchSize)
			{
				var page = await query.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
				foreach (var document in page.Documents)
				{
					if (ReadRecoveryDisposition(document) != InboxRecoveryDisposition.None
						|| (status == InboxStatus.Processing && !IsLeaseExpired(document))
						|| (olderThan.HasValue && document.TryGetValue<Timestamp?>("lastAttemptAt", out var lastAttempt)
							&& lastAttempt.HasValue && lastAttempt.Value.ToDateTimeOffset() >= olderThan.Value))
					{
						continue;
					}

					entries.Add(SnapshotToEntry(document));
					if (entries.Count == batchSize)
					{
						break;
					}
				}

				if (page.Documents.Count < batchSize)
				{
					break;
				}

				query = query.StartAfter(page.Documents[^1]);
			}
		}

		return entries;
	}

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease, InboxRecoveryDisposition disposition,
		bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(CurrentTenantPartition, messageId, handlerType, lease.RetryCount,
			lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(tenant, messageId, handlerType, expectedRetryCount,
			null, disposition, recordFailure, errorMessage, cancellationToken);

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount, LeaseToken? lease,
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

		cancellationToken.ThrowIfCancellationRequested();
		if (lease.HasValue && string.IsNullOrEmpty(lease.Value.Value))
		{
			return false;
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var document = _collection!.Document(ComposeDocumentId(tenant.TenantId, messageId, handlerType));
		var updates = new Dictionary<string, object>
		{
			["status"] = (int)InboxStatus.Failed,
			["recoveryDisposition"] = (int)disposition,
			["lastError"] = errorMessage,
			["leaseStartedAt"] = FieldValue.Delete,
			["leaseMs"] = FieldValue.Delete,
			["leaseToken"] = FieldValue.Delete,
		};
		if (recordFailure)
		{
			updates["retryCount"] = checked(expectedRetryCount + 1);
			updates["lastAttemptAt"] = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow);
		}

		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var snapshot = await document.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
			if (!snapshot.Exists
				|| (InboxStatus)snapshot.GetValue<int>("status") is not (InboxStatus.Failed or InboxStatus.Processing)
				|| ReadRecoveryDisposition(snapshot) != InboxRecoveryDisposition.None
				|| (snapshot.TryGetValue<int>("retryCount", out var count) ? count : 0) != expectedRetryCount
				|| (lease.HasValue && (snapshot.GetValue<int>("status") != (int)InboxStatus.Processing
					|| !snapshot.TryGetValue<string>("leaseToken", out var token)
					|| !string.Equals(token, lease.Value.Value, StringComparison.Ordinal))))
			{
				return false;
			}

			try
			{
				_ = await document.UpdateAsync(updates, Precondition.LastUpdated(snapshot.UpdateTime!.Value), cancellationToken)
					.ConfigureAwait(false);
				return true;
			}
			catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
			{
				// Re-read after a race; the failed conditional write changed nothing.
			}
			catch (RpcException ex) when (ex.StatusCode == StatusCode.Aborted)
			{
				await Task.Delay(FirestoreRetryExecutor.NextDelay(FirestoreRetryPolicy.Instance.BaseRetryDelay, attempt),
					cancellationToken).ConfigureAwait(false);
			}
		}

		throw new InvalidOperationException($"Failed to record inbox recovery disposition on '{document.Id}' due to concurrent modification.");
	}

	private static InboxRecoveryDisposition ReadRecoveryDisposition(DocumentSnapshot snapshot) =>
		snapshot.TryGetValue<int>("recoveryDisposition", out var disposition)
			? (InboxRecoveryDisposition)disposition
			: InboxRecoveryDisposition.None;
}
