// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;
using Excalibur.Dispatch;

namespace Excalibur.Inbox.Postgres;

public sealed partial class PostgresInboxStore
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
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantSelectColumn = hasTenantColumn ? ", tenant_id" : string.Empty;
		var sql = $"""
		           SELECT message_id, handler_type, message_type, payload, metadata, received_at, processed_at,
		                  status, recovery_disposition, last_error, retry_count, last_attempt_at, correlation_id, source{tenantSelectColumn}
		           FROM {_options.QualifiedTableName}
		           WHERE (status = @FailedStatus
		                   OR (status = @ProcessingStatus AND lease_expires_at IS NOT NULL AND lease_expires_at < NOW()))
		               AND recovery_disposition = 0
		               AND (@OlderThan IS NULL OR last_attempt_at IS NULL OR last_attempt_at < @OlderThan)
		           ORDER BY retry_count ASC, last_attempt_at ASC
		           LIMIT @BatchSize
		           """;

		await using var connection = await OpenUntenantedConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { BatchSize = batchSize, FailedStatus = (int)InboxStatus.Failed, ProcessingStatus = (int)InboxStatus.Processing, OlderThan = olderThan },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var rows = await connection.QueryAsync<InboxEntryRow>(command).ConfigureAwait(false);
		return rows.Select(MapRowToEntry);
	}


	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(KeyedTenantPartition.FromContext(_tenantContext), messageId, handlerType,
			lease.RetryCount, lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(tenant, messageId, handlerType, expectedRetryCount,
			null, disposition, recordFailure, errorMessage, cancellationToken);

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		LeaseToken? lease, InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage,
		CancellationToken cancellationToken)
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

		if (recordFailure)
		{
			ArgumentOutOfRangeException.ThrowIfEqual(expectedRetryCount, int.MaxValue);
		}

		var newRetryCount = recordFailure ? checked(expectedRetryCount + 1) : expectedRetryCount;
		if (lease.HasValue && string.IsNullOrEmpty(lease.Value.Value))
		{
			return false;
		}

		var resolved = new ResolvedTenantTerm(tenant.TenantId);
		var hasTenantColumn = await EnsureSchemaAsync(resolved, cancellationToken).ConfigureAwait(false);
		InboxSchemaContract.VerifyTenantAdmissible(_options.QualifiedTableName, hasTenantColumn,
			!string.IsNullOrWhiteSpace(tenant.TenantId), tenant.TenantId);
		var tenantPredicate = hasTenantColumn ? " AND tenant_id = @TenantId" : string.Empty;
		var ownershipPredicate = lease.HasValue
			? "status = @ProcessingStatus AND lease_token = @Lease"
			: "(status = @FailedStatus OR status = @ProcessingStatus)";
		var failureAssignment = recordFailure ? ", retry_count = @NewRetryCount, last_attempt_at = @Now" : string.Empty;
		var sql = $"""
			UPDATE {_options.QualifiedTableName}
			SET status = @FailedStatus, recovery_disposition = @Disposition, last_error = @Error,
				lease_expires_at = NULL, lease_token = NULL{failureAssignment}
			WHERE message_id = @MessageId AND handler_type = @HandlerType{tenantPredicate}
				AND {ownershipPredicate} AND retry_count = @ExpectedRetryCount AND recovery_disposition = 0
			""";
		await using var connection = await OpenConnectionAsync(resolved, cancellationToken).ConfigureAwait(false);
		var command = new CommandDefinition(sql, new
		{
			MessageId = messageId, HandlerType = handlerType, TenantId = tenant.TenantId,
			ExpectedRetryCount = expectedRetryCount, NewRetryCount = newRetryCount,
			Lease = lease?.Value, Disposition = (int)disposition, Error = errorMessage,
			FailedStatus = (int)InboxStatus.Failed, ProcessingStatus = (int)InboxStatus.Processing,
			Now = DateTimeOffset.UtcNow
		}, commandTimeout: _options.CommandTimeoutSeconds, cancellationToken: cancellationToken);
		return await connection.ExecuteAsync(command).ConfigureAwait(false) > 0;
	}
}
