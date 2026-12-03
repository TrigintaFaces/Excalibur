// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Saga.Abstractions;

namespace Excalibur.Saga.Oracle;

public sealed partial class OracleSagaTimeoutStore : ISagaTimeoutClaimRenewal
{
	/// <inheritdoc />
	async Task<bool> ISagaTimeoutClaimRenewal.TryRenewClaimAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(claim);

		// The same row address and ownership terms as MarkDeliveredAsync, in one conditional UPDATE. The lease
		// restarts on SYSTIMESTAMP, the clock the claim's staleness test reads. A held row carries no claim
		// token, so it matches nothing.
		var sql = $"UPDATE {_options.QualifiedTableName} SET ClaimedAt = SYSTIMESTAMP WHERE TenantId = :TenantId AND TimeoutId = :TimeoutId AND ClaimedBy = :ClaimToken";

		var dp = new DynamicParameters();
		dp.Add("TenantId", CurrentPartition().TenantId);
		dp.Add("TimeoutId", claim.Timeout.TimeoutId);
		dp.Add("ClaimToken", claim.ClaimToken);

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var rowsAffected = await connection.ExecuteAsync(new CommandDefinition(
			sql, new OracleDynamicParameters(dp), cancellationToken: cancellationToken)).ConfigureAwait(false);
		return rowsAffected == 1;
	}
}
