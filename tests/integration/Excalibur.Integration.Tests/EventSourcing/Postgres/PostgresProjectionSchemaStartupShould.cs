// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Postgres;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.EventSourcing.Postgres;

[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "Postgres")]
public sealed class PostgresProjectionSchemaStartupShould(PostgresEventStoreContainerFixture fixture)
	: ProjectionSchemaStartupArms, IClassFixture<PostgresEventStoreContainerFixture>, IAsyncLifetime
{
	public async ValueTask InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("The start-up schema check is only proven against a real PostgreSQL; no arm may skip.");
		await fixture.EnsureInitializedAsync();
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	protected override string ExpectedColumn => "last_applied_position";

	protected override string ExpectedScript => "005_CreateProjectionSchema.sql";

	protected override string ExpectedTable(string tableName) => $"\"public\".\"{tableName}\"";

	protected override string CreateScript(string tableName) => PostgresProjectionSchema.CreateTableScript(tableName);

	protected override IReadOnlyList<string> DropPositionColumn(string tableName) =>
		[$"ALTER TABLE \"public\".\"{tableName}\" DROP COLUMN last_applied_position"];

	protected override void Register(IServiceCollection services, string tableName) =>
		services.AddPostgresProjectionStore<SchemaStartupProjection>(options =>
		{
			options.ConnectionString = fixture.ConnectionString;
			options.TableName = tableName;
		});

	protected override async Task ExecuteAsync(string sql)
	{
		await using var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
		await connection.OpenAsync();
		await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test-owned statements over a generated table name.
		command.CommandText = sql;
#pragma warning restore CA2100
		await command.ExecuteNonQueryAsync();
	}
}
