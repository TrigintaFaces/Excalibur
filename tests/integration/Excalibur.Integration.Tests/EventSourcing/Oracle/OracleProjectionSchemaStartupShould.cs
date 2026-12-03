// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Oracle;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.EventSourcing.Oracle;

[Collection(OracleEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "Oracle")]
public sealed class OracleProjectionSchemaStartupShould(OracleEventStoreContainerFixture fixture)
	: ProjectionSchemaStartupArms, IClassFixture<OracleEventStoreContainerFixture>, IAsyncLifetime
{
	public async ValueTask InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("The start-up schema check is only proven against a real Oracle; no arm may skip.");
		await fixture.EnsureInitializedAsync();
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	protected override string ExpectedColumn => "LastAppliedPosition";

	protected override string ExpectedScript => "OracleProjectionSchema.CreateTransactionalTableScript";

	// Oracle folds the unquoted name to upper case, and the primary key's name must fit its identifier limit.
	protected override string NewTableName() => "SS" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();

	protected override string ExpectedTable(string tableName) => $"\"{fixture.Schema.ToUpperInvariant()}\".\"{tableName}\"";

	protected override string CreateScript(string tableName) =>
		OracleProjectionSchema.CreateTransactionalTableScript(tableName, fixture.Schema);

	protected override IReadOnlyList<string> DropPositionColumn(string tableName) =>
		[$"ALTER TABLE {ExpectedTable(tableName)} DROP COLUMN LastAppliedPosition"];

	protected override void Register(IServiceCollection services, string tableName) =>
		services.AddOracleProjectionStore<SchemaStartupProjection>(fixture.ConnectionString, tableName, schemaName: fixture.Schema);

	protected override async Task ExecuteAsync(string sql)
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync();
		await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Test-owned statements over a generated table name.
		command.CommandText = sql;
#pragma warning restore CA2100
		await command.ExecuteNonQueryAsync();
	}
}
