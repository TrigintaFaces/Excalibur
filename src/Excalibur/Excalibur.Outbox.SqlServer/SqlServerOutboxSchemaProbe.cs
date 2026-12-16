// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

namespace Excalibur.Outbox.SqlServer;

/// <summary>
/// Reads, from the catalog, whether the SQL Server outbox message table exists and carries every column the
/// store's statements bind.
/// </summary>
/// <remarks>
/// A type of its own rather than an interface on the store: the store hands it out through
/// <c>GetService</c>, built from the same connection factory and the same qualified name its statements use,
/// so the capability cannot be advertised for a store wired against another table.
/// </remarks>
internal sealed class SqlServerOutboxSchemaProbe(
	Func<SqlConnection> connectionFactory,
	OutboxSchemaRequirement requirement) : IOutboxSchemaProbe
{
	// Two result sets from one command, so the answers cannot disagree about which table was read.
	// OBJECT_ID is NULL for a table this connection cannot see; sys.columns is asked only for the columns
	// the store requires, so the second set IS the delta rather than the whole table. STRING_SPLIT keeps the
	// required names a single parameter: an older compatibility level rejects it, which this probe's caller
	// treats as undetermined and reports rather than as a verdict.
	private const string SchemaProbeSql =
		"""
		SELECT CASE WHEN OBJECT_ID(@Table, N'U') IS NULL THEN 0 ELSE 1 END;
		SELECT required.value FROM STRING_SPLIT(@Columns, ',') AS required
		WHERE NOT EXISTS (SELECT 1 FROM sys.columns
		                  WHERE object_id = OBJECT_ID(@Table, N'U') AND name = required.value);
		""";

	public OutboxSchemaRequirement SchemaRequirement => requirement;

	public async ValueTask<OutboxSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken)
	{
		await using var connection = connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var command = connection.CreateCommand();
		command.CommandText = SchemaProbeSql;
		_ = command.Parameters.Add(new SqlParameter("@Table", requirement.Table));
		_ = command.Parameters.Add(new SqlParameter("@Columns", string.Join(',', requirement.Columns)));

		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			// The first statement returns exactly one row by construction; no row means the question was
			// not answered, which is undetermined rather than a verdict.
			throw new InvalidOperationException("The schema probe returned no row.");
		}

		if (reader.GetInt32(0) == 0)
		{
			return OutboxSchemaState.Absent;
		}

		var missing = new List<string>();
		_ = await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
		while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			missing.Add(reader.GetString(0));
		}

		return new OutboxSchemaState(true, missing);
	}
}
