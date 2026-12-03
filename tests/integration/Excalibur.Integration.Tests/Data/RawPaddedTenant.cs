// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

#pragma warning disable CA2100 // Table/column/filter text is supplied by test code only; every value is a parameter.

namespace Excalibur.Integration.Tests.Data;

/// <summary>
/// Plants and inspects rows whose stored tenant has surrounding whitespace, using the raw SQL Server client.
/// </summary>
/// <remarks>
/// Every framework door that authors a tenant identity refuses a padded identifier, so a store can no longer
/// write one. Such rows are still reachable in a database (legacy data, a foreign writer), and SQL Server pads
/// the shorter operand of <c>=</c>, so <c>TenantId = N'T'</c> is true for a stored <c>N'T '</c>. The store's
/// length-aware predicate is what keeps the two apart; these helpers build the stored state that proves it.
/// Both helpers match the tenant EXACTLY (value and byte length), so they cannot themselves confuse the pair.
/// </remarks>
internal static class RawPaddedTenant
{
	/// <summary>Rewrites the rows stored for exactly <paramref name="from"/> to <paramref name="to"/>.</summary>
	/// <returns>The number of rows rewritten.</returns>
	internal static async Task<int> RetagAsync(
		string connectionString, string table, string from, string to,
		string? and = null, object? andValue = null, string column = "TenantId")
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand(
			$"UPDATE {table} SET [{column}] = @to WHERE [{column}] = @from AND DATALENGTH([{column}]) = DATALENGTH(@from)"
			+ (and is null ? string.Empty : $" AND {and}"), connection);
		_ = command.Parameters.AddWithValue("@to", to);
		_ = command.Parameters.AddWithValue("@from", from);
		if (andValue is not null)
		{
			_ = command.Parameters.AddWithValue("@v", andValue);
		}

		return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	/// <summary>Counts the rows stored for exactly <paramref name="tenant"/> (value and byte length).</summary>
	internal static async Task<int> CountAsync(
		string connectionString, string table, string tenant,
		string? and = null, object? andValue = null, string column = "TenantId")
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand(
			$"SELECT COUNT(*) FROM {table} WHERE [{column}] = @tenant AND DATALENGTH([{column}]) = DATALENGTH(@tenant)"
			+ (and is null ? string.Empty : $" AND {and}"), connection);
		_ = command.Parameters.AddWithValue("@tenant", tenant);
		if (andValue is not null)
		{
			_ = command.Parameters.AddWithValue("@v", andValue);
		}

		return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
	}
}
