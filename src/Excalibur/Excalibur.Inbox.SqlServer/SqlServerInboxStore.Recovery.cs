// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;
using Excalibur.Dispatch;

namespace Excalibur.Inbox.SqlServer;

public sealed partial class SqlServerInboxStore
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
		var tenantSelectColumn = hasTenantColumn ? ", TenantId" : string.Empty;
		var sql = $"""
		           SELECT TOP (@BatchSize)
		               MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt,
		               Status, RecoveryDisposition, LastError, RetryCount, LastAttemptAt, NextAttemptAt, CorrelationId, Source{tenantSelectColumn}
		           FROM {_options.QualifiedTableName}
		           WHERE (Status = @FailedStatus
		                   OR (Status = @ProcessingStatus AND LeaseExpiresAtUtc IS NOT NULL AND LeaseExpiresAtUtc < SYSUTCDATETIME()))
		               AND RecoveryDisposition = 0
		               AND (@OlderThan IS NULL OR LastAttemptAt IS NULL OR LastAttemptAt < @OlderThan)
		               AND (NextAttemptAt IS NULL OR NextAttemptAt <= @Now)
		           ORDER BY RetryCount ASC, LastAttemptAt ASC
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { BatchSize = batchSize, FailedStatus = (int)InboxStatus.Failed, ProcessingStatus = (int)InboxStatus.Processing, OlderThan = olderThan, Now = DateTimeOffset.UtcNow },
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
		RecordRecoveryDispositionCoreAsync(CurrentTenantPartition, messageId, handlerType,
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

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		InboxSchemaContract.VerifyTenantAdmissible(_options.QualifiedTableName, hasTenantColumn,
			!string.IsNullOrWhiteSpace(tenant.TenantId), tenant.TenantId);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var ownershipPredicate = lease.HasValue
			? "Status = @ProcessingStatus AND LeaseToken = @Lease"
			: "(Status = @FailedStatus OR Status = @ProcessingStatus)";
		var failureAssignment = recordFailure ? ", RetryCount = @NewRetryCount, LastAttemptAt = @Now" : string.Empty;
		var sql = $"""
			DECLARE @Applied TABLE (Matched BIT NOT NULL);
			UPDATE {_options.QualifiedTableName}
			SET Status = @FailedStatus, RecoveryDisposition = @Disposition, LastError = @Error,
				LeaseExpiresAtUtc = NULL, LeaseToken = NULL, NextAttemptAt = NULL{failureAssignment}
			OUTPUT CAST(1 AS BIT) INTO @Applied
			WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
				AND {ownershipPredicate} AND RetryCount = @ExpectedRetryCount AND RecoveryDisposition = 0;
			SELECT COUNT(*) FROM @Applied;
			""";
		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
		var command = new CommandDefinition(sql, new
		{
			MessageId = messageId, HandlerType = handlerType, TenantId = tenant.TenantId,
			ExpectedRetryCount = expectedRetryCount, NewRetryCount = newRetryCount,
			Lease = lease?.Value, Disposition = (int)disposition, Error = errorMessage,
			FailedStatus = (int)InboxStatus.Failed, ProcessingStatus = (int)InboxStatus.Processing,
			Now = DateTimeOffset.UtcNow
		}, commandTimeout: _options.CommandTimeoutSeconds, cancellationToken: cancellationToken);
		return await connection.ExecuteScalarAsync<int>(command).ConfigureAwait(false) == 1;
	}
}
