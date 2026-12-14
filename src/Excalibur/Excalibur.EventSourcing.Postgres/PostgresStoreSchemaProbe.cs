// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Npgsql;

namespace Excalibur.EventSourcing.Postgres;

/// <summary>
/// Reads, from the catalog, whether one PostgreSQL table exists and carries every column a store's
/// statements bind.
/// </summary>
/// <remarks>
/// A type of its own rather than an interface on the store: the store hands it out through
/// <c>GetService</c>, built from the same data source and the same qualified name its statements use, so the
/// capability cannot be registered for a store that was wired differently.
/// </remarks>
internal sealed class PostgresStoreSchemaProbe(NpgsqlDataSource dataSource, StoreSchemaRequirement requirement)
	: IStoreSchemaProbe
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

	public StoreSchemaRequirement SchemaRequirement => requirement;

	public async ValueTask<StoreSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken)
	{
		await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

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
			return StoreSchemaState.Absent;
		}

		var missing = await reader.GetFieldValueAsync<string[]>(1, cancellationToken).ConfigureAwait(false);
		return new StoreSchemaState(true, missing);
	}
}
