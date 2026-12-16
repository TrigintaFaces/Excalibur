// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Amazon.DynamoDBv2.Model;

using Excalibur.Dispatch;

namespace Excalibur.Inbox.DynamoDb;

public sealed partial class DynamoDbInboxStore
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
		var values = new Dictionary<string, AttributeValue>
		{
			[":failed"] = new() { N = ((int)InboxStatus.Failed).ToString(CultureInfo.InvariantCulture) },
			[":processing"] = new() { N = ((int)InboxStatus.Processing).ToString(CultureInfo.InvariantCulture) },
			[":now"] = new() { N = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
			[":none"] = new() { N = "0" },
		};
		var filter = "(#status = :failed OR (#status = :processing AND lease_expires_at < :now)) "
			+ "AND (attribute_not_exists(recovery_disposition) OR recovery_disposition = :none)";
		if (olderThan.HasValue)
		{
			filter += " AND (attribute_not_exists(last_attempt_at) OR attribute_type(last_attempt_at, :nullType) OR last_attempt_at < :olderThan)";
			values[":olderThan"] = new() { S = olderThan.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) };
			values[":nullType"] = new() { S = "NULL" };
		}

		var request = new ScanRequest
		{
			TableName = _options.TableName,
			FilterExpression = filter,
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = values,
			Limit = batchSize,
		};
		var entries = new List<InboxEntry>(batchSize);
		do
		{
			var response = await _client!.ScanAsync(request, cancellationToken).ConfigureAwait(false);
			foreach (var item in response.Items)
			{
				if (entries.Count == batchSize)
				{
					break;
				}

				entries.Add(ItemToEntry(item));
			}

			request.ExclusiveStartKey = response.LastEvaluatedKey;
		} while (entries.Count < batchSize && request.ExclusiveStartKey is { Count: > 0 });

		return entries.OrderBy(entry => entry.LastAttemptAt);
	}

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease, InboxRecoveryDisposition disposition,
		bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(TenantTerm, messageId, handlerType, lease.RetryCount,
			lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		return RecordRecoveryDispositionCoreAsync(tenant.TenantId, messageId, handlerType, expectedRetryCount,
			null, disposition, recordFailure, errorMessage, cancellationToken);
	}

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		string tenant, string messageId, string handlerType, int expectedRetryCount, LeaseToken? lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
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

		if (lease.HasValue && string.IsNullOrEmpty(lease.Value.Value))
		{
			return false;
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var values = new Dictionary<string, AttributeValue>
		{
			[":failed"] = new() { N = ((int)InboxStatus.Failed).ToString(CultureInfo.InvariantCulture) },
			[":processing"] = new() { N = ((int)InboxStatus.Processing).ToString(CultureInfo.InvariantCulture) },
			[":count"] = new() { N = expectedRetryCount.ToString(CultureInfo.InvariantCulture) },
			[":none"] = new() { N = "0" },
			[":disposition"] = new() { N = ((int)disposition).ToString(CultureInfo.InvariantCulture) },
			[":error"] = new() { S = errorMessage },
		};
		var condition = "(#status = :failed OR #status = :processing) AND retry_count = :count "
			+ "AND (attribute_not_exists(recovery_disposition) OR recovery_disposition = :none)";
		if (lease.HasValue)
		{
			condition += " AND #status = :processing AND lease_token = :token";
			values[":token"] = new() { S = lease.Value.Value };
		}

		var update = "SET #status = :failed, recovery_disposition = :disposition, last_error = :error";
		if (recordFailure)
		{
			update += ", retry_count = :nextCount, last_attempt_at = :attempt";
			values[":nextCount"] = new() { N = checked(expectedRetryCount + 1).ToString(CultureInfo.InvariantCulture) };
			values[":attempt"] = new() { S = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) };
		}

		var request = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = CreateKey(tenant, messageId, handlerType),
			ConditionExpression = condition,
			UpdateExpression = update + " REMOVE lease_expires_at, lease_token",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = values,
		};
		try
		{
			_ = await _client!.UpdateItemAsync(request, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			return false;
		}
	}
}
