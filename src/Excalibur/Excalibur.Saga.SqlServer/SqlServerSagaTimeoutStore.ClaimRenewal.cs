// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Saga.Abstractions;

namespace Excalibur.Saga.SqlServer;

public sealed partial class SqlServerSagaTimeoutStore : ISagaTimeoutClaimRenewal
{
	/// <inheritdoc />
	async Task<bool> ISagaTimeoutClaimRenewal.TryRenewClaimAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(claim);

		// The same row address and ownership terms as MarkDeliveredAsync, in one conditional UPDATE, so testing
		// the token and restarting the lease are one atomic step. The lease restarts on the server clock that the
		// claim's staleness test reads. A held row carries no claim token, so it matches nothing.
		var partition = CurrentPartition();
		var sql = $"""
			UPDATE {CaptureQualifiedTarget()} SET ClaimedAt = SYSDATETIMEOFFSET()
			WHERE TenantId = @TenantId
			  AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
			  AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND TimeoutId = @TimeoutId AND ClaimedBy = @ClaimToken
			""";

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var rowsAffected = await connection.ExecuteAsync(new CommandDefinition(
			sql,
			new { TenantId = partition.TenantId, TimeoutId = claim.Timeout.TimeoutId, ClaimToken = claim.ClaimToken },
			cancellationToken: cancellationToken)).ConfigureAwait(false);
		return rowsAffected == 1;
	}
}
