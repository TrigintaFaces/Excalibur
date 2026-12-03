// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.EventSourcing.Projections;

using Npgsql;

namespace Excalibur.EventSourcing.Postgres;

/// <summary>Reads, from the catalog, whether a PostgreSQL projection table carries the position column.</summary>
/// <remarks>
/// A type of its own rather than an interface on the store: the store hands it out through
/// <c>GetService</c>, built from the same data source and the same qualified name its statements use.
/// </remarks>
internal sealed class PostgresProjectionSchemaProbe(
	NpgsqlDataSource dataSource,
	string qualifiedTable,
	ProjectionDestinationKind destinationKind) : IProjectionSchemaProbe
{
	// to_regclass resolves the same quoted, schema-qualified name every statement uses and yields NULL
	// rather than an error when there is no such table. pg_attribute keeps a dropped column's row, so
	// attisdropped is part of the question.
	private const string SchemaProbeSql =
		"SELECT CASE WHEN to_regclass(@Table) IS NULL THEN 0 "
		+ "WHEN EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass(@Table) AND attname = @Column "
		+ "AND NOT attisdropped) THEN 2 ELSE 1 END";

	public ProjectionSchemaRequirement SchemaRequirement => new(
		qualifiedTable,
		PostgresProjectionSchema.LastAppliedPositionColumn,
		$"{PostgresProjectionSchema.LastAppliedPositionColumn} BIGINT NOT NULL DEFAULT {ProjectionPosition.UnplaceableSentinel.ToString(CultureInfo.InvariantCulture)}",
		(destinationKind == ProjectionDestinationKind.Transactional
			? "PostgresProjectionSchema.CreateTransactionalTableScript"
			: "PostgresProjectionSchema.CreateTableScript")
		+ " (packaged as scripts/005_CreateProjectionSchema.sql)");

	public async ValueTask<ProjectionTableState> ProbeSchemaAsync(CancellationToken cancellationToken)
	{
		await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		await using var command = new NpgsqlCommand(SchemaProbeSql, connection);
		_ = command.Parameters.AddWithValue("Table", qualifiedTable);
		_ = command.Parameters.AddWithValue("Column", PostgresProjectionSchema.LastAppliedPositionColumn);

		var state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return (ProjectionTableState)Convert.ToInt32(state, CultureInfo.InvariantCulture);
	}
}
