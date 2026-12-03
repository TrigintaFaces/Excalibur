// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Sqlite;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.EventSourcing.Sqlite;

[Collection(SqliteEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "Sqlite")]
public sealed class SqliteProjectionSchemaStartupShould(SqliteEventStoreFixture fixture)
	: ProjectionSchemaStartupArms, IClassFixture<SqliteEventStoreFixture>
{
	protected override string ExpectedColumn => "LastAppliedPosition";

	protected override string ExpectedScript => "SqliteProjectionSchema.CreateTransactionalTableScript";

	protected override string ExpectedTable(string tableName) => $"[{tableName}]";

	protected override string CreateScript(string tableName) => SqliteProjectionSchema.CreateTransactionalTableScript(tableName);

	protected override IReadOnlyList<string> DropPositionColumn(string tableName) =>
		[$"ALTER TABLE [{tableName}] DROP COLUMN LastAppliedPosition"];

	protected override void Register(IServiceCollection services, string tableName) =>
		services.AddSqliteProjectionStore<SchemaStartupProjection>(fixture.ConnectionString, tableName);

	protected override async Task ExecuteAsync(string sql)
	{
		await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(fixture.ConnectionString);
		await connection.OpenAsync();
		await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test-owned statements over a generated table name.
		command.CommandText = sql;
#pragma warning restore CA2100
		await command.ExecuteNonQueryAsync();
	}
}
