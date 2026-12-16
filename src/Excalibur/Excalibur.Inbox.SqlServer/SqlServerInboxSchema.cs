// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using Microsoft.Data.SqlClient;

namespace Excalibur.Inbox.SqlServer;

/// <summary>One SQL catalog handshake, shared by inbox CRUD and atomic outbox completion.</summary>
/// <remarks>The schema must remain stable after successful verification. Connections and transactions are borrowed.</remarks>
internal sealed class SqlServerInboxSchema(string tableName, int commandTimeoutSeconds, bool requireTenant)
{
	private sealed record Verified(bool HasTenantColumn);
	private Verified? _verified;
	internal bool? HasTenantColumn => Volatile.Read(ref _verified)?.HasTenantColumn;

	internal async ValueTask<bool> EnsureAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
	{
		if (Volatile.Read(ref _verified) is { } verified)
		{
			return verified.HasTenantColumn;
		}
		var primaryKeyColumns = new List<string>();
		await using (var command = new SqlCommand("""
			SELECT c.name
			FROM sys.indexes i
			JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
			JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
			WHERE i.object_id = OBJECT_ID(@TableName) AND i.is_primary_key = 1 AND ic.key_ordinal > 0
			ORDER BY ic.key_ordinal
			""", connection, transaction))
		{
			command.CommandTimeout = commandTimeoutSeconds;
			_ = command.Parameters.Add("@TableName", SqlDbType.NVarChar, 517);
			command.Parameters["@TableName"].Value = tableName;
			await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				primaryKeyColumns.Add(reader.GetString(0));
			}
		}
		bool? tenantNullable;
		await using (var command = new SqlCommand(
			"SELECT c.is_nullable FROM sys.columns c WHERE c.object_id = OBJECT_ID(@TableName) AND c.name = N'TenantId'", connection, transaction))
		{
			command.CommandTimeout = commandTimeoutSeconds;
			_ = command.Parameters.Add("@TableName", SqlDbType.NVarChar, 517);
			command.Parameters["@TableName"].Value = tableName;
			var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			tenantNullable = value is bool nullable ? nullable : null;
		}
		if (requireTenant)
		{
			await VerifyTenantIdentityAsync(connection, transaction, primaryKeyColumns, cancellationToken).ConfigureAwait(false);
			// The SQL-specific physical discriminator has been verified; the shared contract checks logical identity.
			primaryKeyColumns.Remove("TenantIdLength");
		}
		var result = new Verified(InboxSchemaContract.Verify(tableName, requireTenant, primaryKeyColumns,
			tenantNullable, "MessageId", "HandlerType", "TenantId"));
		await using (var command = new SqlCommand("""
			SELECT COUNT(*) FROM sys.columns
			WHERE object_id = OBJECT_ID(@TableName) AND name = N'LeaseToken'
			  AND system_type_id = 167 AND max_length = 32 AND is_nullable = 1
			  AND collation_name = N'Latin1_General_BIN2'
			""", connection, transaction))
		{
			command.CommandTimeout = commandTimeoutSeconds;
			_ = command.Parameters.Add("@TableName", SqlDbType.NVarChar, 517);
			command.Parameters["@TableName"].Value = tableName;
			if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1)
			{
				throw new InvalidOperationException($"Inbox table {tableName} requires LeaseToken VARCHAR(32) COLLATE Latin1_General_BIN2 NULL. Apply Scripts/002_AddLeaseToken.sql before processing messages.");
			}
		}
		await using (var command = new SqlCommand("""
			SELECT COUNT(*) FROM sys.columns
			WHERE object_id = OBJECT_ID(@TableName) AND name = N'RecoveryDisposition'
			  AND system_type_id = 56 AND is_nullable = 0
			""", connection, transaction))
		{
			command.CommandTimeout = commandTimeoutSeconds;
			_ = command.Parameters.Add("@TableName", SqlDbType.NVarChar, 517);
			command.Parameters["@TableName"].Value = tableName;
			if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not 1)
			{
				throw new InvalidOperationException($"Inbox table {tableName} requires RecoveryDisposition INT NOT NULL. Apply Scripts/003_AddRecoveryDisposition.sql before processing messages.");
			}
		}
		// Publish only complete successes. Concurrent first reads converge under the stable-schema contract.
		return (Interlocked.CompareExchange(ref _verified, result, null) ?? result).HasTenantColumn;
	}

	private async Task VerifyTenantIdentityAsync(SqlConnection connection, SqlTransaction? transaction,
		List<string> primaryKeyColumns, CancellationToken cancellationToken)
	{
		var valid = false;
		await using var command = new SqlCommand("""
			SELECT helper.definition
			FROM sys.columns tenant
			JOIN sys.computed_columns helper ON helper.object_id = tenant.object_id
			WHERE tenant.object_id = OBJECT_ID(@TableName) AND tenant.name COLLATE Latin1_General_BIN2 = N'TenantId'
			  AND tenant.system_type_id = 231 AND tenant.max_length = 128 AND tenant.is_nullable = 0
			  AND tenant.collation_name = N'Latin1_General_BIN2'
			  AND helper.name COLLATE Latin1_General_BIN2 = N'TenantIdLength' AND helper.is_persisted = 1
			  AND helper.system_type_id = 56 AND helper.max_length = 4
			""", connection, transaction);
		command.CommandTimeout = commandTimeoutSeconds;
		_ = command.Parameters.Add("@TableName", SqlDbType.NVarChar, 517);
		command.Parameters["@TableName"].Value = tableName;
		if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string definition)
		{
			// Accept only catalog forms emitted by the shipped DDL, never arbitrary computed expressions.
			valid = string.Equals(definition, "(datalength([TenantId]))", StringComparison.Ordinal)
				|| string.Equals(definition, "datalength([TenantId])", StringComparison.Ordinal);
		}
		if (!valid || primaryKeyColumns.Count != 4
			|| !primaryKeyColumns.Contains("MessageId", StringComparer.Ordinal)
			|| !primaryKeyColumns.Contains("HandlerType", StringComparer.Ordinal)
			|| !primaryKeyColumns.Contains("TenantId", StringComparer.Ordinal)
			|| !primaryKeyColumns.Contains("TenantIdLength", StringComparer.Ordinal))
		{
			throw new InvalidOperationException($"Multi-tenant inbox store: table {tableName} requires "
				+ "TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL, a persisted computed "
				+ "TenantIdLength AS DATALENGTH(TenantId), and PRIMARY KEY (MessageId, HandlerType, TenantId, TenantIdLength). "
				+ "Apply the shipped multi-tenant inbox schema before processing messages.");
		}
	}

	internal void VerifyEntryTenant(bool hasTenantColumn, string? tenantId) =>
		InboxSchemaContract.VerifyTenantAdmissible(tableName, hasTenantColumn,
			!string.IsNullOrWhiteSpace(tenantId), tenantId);
}
