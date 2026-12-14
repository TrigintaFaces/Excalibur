// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Npgsql;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Reads, from the catalog, whether the PostgreSQL outbox message table exists and carries every column the
/// store's statements bind.
/// </summary>
/// <remarks>
/// Opens a dedicated connection rather than reusing the store's. A consumer-supplied connection may carry
/// their own transaction, and a catalog read is not the caller's work to enlist in.
/// </remarks>
internal sealed class PostgresOutboxSchemaProbe(
	Func<NpgsqlConnection> connectionFactory,
	OutboxSchemaRequirement requirement) : IOutboxSchemaProbe
{
	// to_regclass resolves the same quoted, schema-qualified name every statement uses and yields NULL
	// rather than an error when there is no such table. pg_attribute keeps a dropped column's row, so
	// attisdropped is part of the question. One round trip answers both halves: whether the table is there,
	// and which of the required columns are not — so a report names the whole delta rather than the first
	// column to be missed.
	private const string SchemaProbeSql =
		"""
		SELECT to_regclass(@Table) IS NOT NULL AS table_exists,
		       COALESCE((SELECT array_agg(required.name)
		                 FROM unnest(@Columns) AS required(name)
		                 WHERE NOT EXISTS (SELECT 1 FROM pg_attribute a
		                                   WHERE a.attrelid = to_regclass(@Table)
		                                     AND a.attname = required.name
		                                     AND NOT a.attisdropped)), '{}') AS missing
		""";

	public OutboxSchemaRequirement SchemaRequirement => requirement;

	public async ValueTask<OutboxSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken)
	{
		await using var connection = connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var command = new NpgsqlCommand(SchemaProbeSql, connection);
		_ = command.Parameters.AddWithValue("Table", requirement.Table);
		_ = command.Parameters.AddWithValue("Columns", requirement.Columns.ToArray());

		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			// The statement returns exactly one row by construction; no row means the question was not
			// answered, which is undetermined rather than a verdict.
			throw new InvalidOperationException("The schema probe returned no row.");
		}

		if (!reader.GetBoolean(0))
		{
			return OutboxSchemaState.Absent;
		}

		var missing = await reader.GetFieldValueAsync<string[]>(1, cancellationToken).ConfigureAwait(false);
		return new OutboxSchemaState(true, missing);
	}
}
