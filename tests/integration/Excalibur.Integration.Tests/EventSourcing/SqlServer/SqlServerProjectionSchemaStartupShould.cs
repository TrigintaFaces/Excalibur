// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.SqlServer;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.EventSourcing.SqlServer;

[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerProjectionSchemaStartupShould(SqlServerEventStoreContainerFixture fixture)
	: ProjectionSchemaStartupArms, IClassFixture<SqlServerEventStoreContainerFixture>, IAsyncLifetime
{
	public async ValueTask InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("The start-up schema check is only proven against a real SQL Server; no arm may skip.");
		await fixture.EnsureInitializedAsync();
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	[Fact]
	public async Task Start_and_report_when_the_database_cannot_be_reached()
	{
		// Nothing listens on port 1, so the probe's own connection attempt fails. A catalog the login may
		// not read is not usable for this arm: SQL Server reports such a table as absent rather than failing.
		var unreachable = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.ConnectionString)
		{
			DataSource = "127.0.0.1,1",
			ConnectTimeout = 3,
			ConnectRetryCount = 0,
		};
		var table = NewTableName();

		using var host = BuildHost(
			services => services.AddSqlServerProjectionStore<SchemaStartupProjection>(options =>
			{
				options.ConnectionString = unreachable.ConnectionString;
				options.TableName = table;
			}),
			out var log);

		await host.StartAsync();
		await host.StopAsync();

		var report = log.Entries.ShouldHaveSingleItem();
		report.Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Error);
		report.Message.ShouldContain(ExpectedTable(table));
		report.Message.ShouldContain(ExpectedScript);
		report.Message.ShouldNotContain(unreachable.Password);
	}

	protected override string ExpectedColumn => "LastAppliedPosition";

	protected override string ExpectedScript => "005_CreateProjectionSchema.sql";

	protected override string ExpectedTable(string tableName) => $"[dbo].[{tableName}]";

	protected override string CreateScript(string tableName) => SqlServerProjectionSchema.CreateTableScript(tableName);

	protected override IReadOnlyList<string> DropPositionColumn(string tableName) =>
	[
		$"ALTER TABLE [dbo].[{tableName}] DROP CONSTRAINT [DF_{tableName}_LastAppliedPosition]",
		$"ALTER TABLE [dbo].[{tableName}] DROP COLUMN [LastAppliedPosition]",
	];

	protected override void Register(IServiceCollection services, string tableName) =>
		services.AddSqlServerProjectionStore<SchemaStartupProjection>(options =>
		{
			options.ConnectionString = fixture.ConnectionString;
			options.TableName = tableName;
		});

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
