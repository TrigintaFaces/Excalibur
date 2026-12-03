// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Microsoft.Data.SqlClient;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Plants and counts rows owned by a tenant identifier carrying surrounding whitespace, using the raw
/// database client.
/// </summary>
/// <remarks>
/// A padded identifier is refused at every door that authors a tenant identity, so no store can write one.
/// The rows can still exist — written by an older build, another writer, or by hand — and SQL Server pads
/// on comparison, so a store's predicate for <c>T</c> matches a stored <c>"T "</c> unless its length term
/// holds. The isolation arms therefore write a row through the store under a throwaway staging tenant and
/// re-stamp it here, then act only as the unpadded neighbour.
/// </remarks>
internal static class RawTenantRows
{
	public static bool IsPadded(string? tenantId) => tenantId is not null && tenantId != tenantId.Trim();

	public static string NewStagingTenant() => $"staging-{Guid.NewGuid():N}";

	/// <summary>Re-stamps every row of <paramref name="table"/> owned by the staging tenant.</summary>
	public static async Task<int> RestampAsync(
		string connectionString, string table, string stagingTenant, string paddedTenant, CancellationToken cancellationToken)
	{
#pragma warning disable CA2100 // Test code: the table name is a literal supplied by the arm
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync(cancellationToken);
		return await connection.ExecuteAsync(
			$"UPDATE {table} SET TenantId = @To WHERE TenantId = @From AND DATALENGTH(TenantId) = DATALENGTH(@From)",
			new { From = stagingTenant, To = paddedTenant });
#pragma warning restore CA2100
	}

	/// <summary>
	/// Counts rows owned by exactly <paramref name="tenantId"/>, by byte length as well as by value —
	/// <c>TenantId = 'T '</c> alone would also count rows owned by <c>'T'</c>.
	/// </summary>
	public static async Task<int> CountExactAsync(
		string connectionString, string table, string tenantId, string andWhere, object? parameters, CancellationToken cancellationToken)
	{
#pragma warning disable CA2100 // Test code: the table name and predicate are literals supplied by the arm
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync(cancellationToken);
		var bound = new DynamicParameters(parameters);
		bound.Add("ExactTenantId", tenantId);
		return await connection.ExecuteScalarAsync<int>(
			$"SELECT COUNT(*) FROM {table} WHERE TenantId = @ExactTenantId AND DATALENGTH(TenantId) = DATALENGTH(@ExactTenantId) AND ({andWhere})",
			bound);
#pragma warning restore CA2100
	}
}
