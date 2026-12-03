// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.EventSourcing.Projections;

using Microsoft.Data.SqlClient;

namespace Excalibur.EventSourcing.SqlServer;

public sealed partial class SqlServerProjectionStore<TProjection> : IProjectionSchemaProbe
{
	// One round trip answers both questions, so they cannot disagree: OBJECT_ID is NULL for a table this
	// connection cannot see, and sys.columns is read only once the table is known to exist.
	private const string SchemaProbeSql =
		"SELECT CASE WHEN OBJECT_ID(@Table, N'U') IS NULL THEN 0 "
		+ "WHEN EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(@Table, N'U') AND name = @Column) THEN 2 "
		+ "ELSE 1 END";

	ProjectionSchemaRequirement IProjectionSchemaProbe.SchemaRequirement => new(
		_qualifiedTable,
		SqlServerProjectionSchema.LastAppliedPositionColumn,
		$"[{SqlServerProjectionSchema.LastAppliedPositionColumn}] BIGINT NOT NULL DEFAULT ({ProjectionPosition.UnplaceableSentinel.ToString(CultureInfo.InvariantCulture)})",
		(_destinationKind == ProjectionDestinationKind.Transactional
			? "SqlServerProjectionSchema.CreateTransactionalTableScript"
			: "SqlServerProjectionSchema.CreateTableScript")
		+ " (packaged as scripts/005_CreateProjectionSchema.sql)");

	async ValueTask<ProjectionTableState> IProjectionSchemaProbe.ProbeSchemaAsync(CancellationToken cancellationToken)
	{
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var command = connection.CreateCommand();
		command.CommandText = SchemaProbeSql;
		_ = command.Parameters.Add(new SqlParameter("@Table", _qualifiedTable));
		_ = command.Parameters.Add(new SqlParameter("@Column", SqlServerProjectionSchema.LastAppliedPositionColumn));

		var state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return (ProjectionTableState)Convert.ToInt32(state, CultureInfo.InvariantCulture);
	}
}
