// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.Inbox.MongoDB;

public sealed partial class MongoDbInboxStore
{
	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(
		string messageId, string handlerType, TimeSpan leaseDuration,
		DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken) =>
		AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, lastAttemptBefore, true, cancellationToken);

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filterBuilder = Builders<MongoDbInboxDocument>.Filter;

		// The drain's re-admission predicate. A Failed document is retryable, and so is a Processing
		// document whose lease has run out: that is a processor that died holding the entry, and admitting
		// it is the only way it ever reaches a terminal state. Without the expired-lease arm, leasing the
		// drain would move a document to Processing and never select it again -- trading a duplicate
		// dispatch for a permanently stranded entry, which is the worse failure.
		//
		// Expiry is compared against the SERVER clock ('$$NOW'), never an app-side clock, for the same
		// reason the lease CAS is: competing processors must not decide expiry with skewed local clocks.
		// The '$type: date' guard is load-bearing -- a claim taken through the lease-less overload carries
		// a null leaseExpiresAt, which means "no expiry", never "expired", and must not be admitted here.
		var expiredLease = new BsonDocument
		{
			{ "status", (int)InboxStatus.Processing },
			{ "leaseExpiresAt", new BsonDocument("$type", "date") },
			{ "$expr", new BsonDocument("$lt", new BsonArray { "$leaseExpiresAt", "$$NOW" }) }
		};

		var filter = filterBuilder.And(
			filterBuilder.Or(
				filterBuilder.Eq(d => d.Status, (int)InboxStatus.Failed),
				new BsonDocumentFilterDefinition<MongoDbInboxDocument>(expiredLease)),
			NoRecoveryDisposition());

		if (olderThan.HasValue)
		{
			filter = filterBuilder.And(filter,
				filterBuilder.Eq(d => d.LastAttemptAt, null) | StoredInstantBefore("lastAttemptAt", olderThan.Value));
		}

		var documents = await _collection!
			.Find(filter)
			.Limit(batchSize)
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		return documents.Select(d => d.ToInboxEntry());
	}


	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(CurrentTenantScope.TenantId, messageId, handlerType,
			lease.RetryCount, lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		return RecordRecoveryDispositionCoreAsync(tenant.TenantId, messageId, handlerType,
			expectedRetryCount, null, disposition, recordFailure, errorMessage, cancellationToken);
	}

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		string? tenantId, string messageId, string handlerType, int expectedRetryCount,
		LeaseToken? lease, InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRetryCount);
		if (disposition is not (InboxRecoveryDisposition.DeadLetterAcknowledged or InboxRecoveryDisposition.Discarded))
		{
			throw new ArgumentOutOfRangeException(nameof(disposition));
		}

		if (recordFailure)
		{
			ArgumentOutOfRangeException.ThrowIfEqual(expectedRetryCount, int.MaxValue);
		}

		var newRetryCount = recordFailure ? checked(expectedRetryCount + 1) : expectedRetryCount;
		if (lease.HasValue && string.IsNullOrEmpty(lease.Value.Value))
		{
			return false;
		}

		var id = MongoDbInboxDocument.CreateId(messageId, handlerType, tenantId);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var builder = Builders<MongoDbInboxDocument>.Filter;
		var state = lease.HasValue
			? builder.Eq(d => d.Status, (int)InboxStatus.Processing) & builder.Eq(d => d.LeaseToken, lease.Value.Value)
			: builder.In(d => d.Status, [(int)InboxStatus.Failed, (int)InboxStatus.Processing]);
		var filter = builder.Eq(d => d.Id, id) & state
			& builder.Eq(d => d.RetryCount, expectedRetryCount) & NoRecoveryDisposition();
		var update = Builders<MongoDbInboxDocument>.Update
			.Set(d => d.Status, (int)InboxStatus.Failed)
			.Set(d => d.RecoveryDisposition, (int)disposition)
			.Set(d => d.LastError, errorMessage)
			.Set(d => d.LeaseExpiresAt, null)
			.Unset(d => d.LeaseToken);
		if (recordFailure)
		{
			update = update.Set(d => d.RetryCount, newRetryCount).Set(d => d.LastAttemptAt, DateTimeOffset.UtcNow);
		}

		var result = await _collection!.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);
		return result.MatchedCount > 0;
	}

	// Legacy documents did not persist the field. Undefined means None; unknown numeric states fail closed.
	private static FilterDefinition<MongoDbInboxDocument> NoRecoveryDisposition() =>
		Builders<MongoDbInboxDocument>.Filter.Eq(d => d.RecoveryDisposition, 0)
		| Builders<MongoDbInboxDocument>.Filter.Exists(d => d.RecoveryDisposition, false);
}
