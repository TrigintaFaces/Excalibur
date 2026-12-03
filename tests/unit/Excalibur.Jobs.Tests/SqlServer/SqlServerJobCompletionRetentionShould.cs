// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Jobs.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Fixtures;

namespace Excalibur.Jobs.Tests.SqlServer;

/// <summary>
/// The completion retention period, against a real SQL Server and the schema script the package ships.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Platform")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerJobCompletionRetentionShould(SqlServerContainerFixture database)
	: IClassFixture<SqlServerContainerFixture>
{
	private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

	[Fact]
	public async Task DeleteCompletionsOlderThanTheRetentionAndKeepTheRest()
	{
		database.EnsureAvailable();
		await ApplyShippedSchemaAsync();
		await using var connection = new SqlConnection(database.ConnectionString);
		await connection.ExecuteAsync("DELETE FROM [Jobs].[Completions]");

		var clock = new SettableTimeProvider(Now.AddMinutes(-30));
		var coordinator = Create(clock, TimeSpan.FromMinutes(10));
		await coordinator.ReportJobCompletionAsync("expired", "host-1", true, null, CancellationToken.None);

		clock.UtcNow = Now.AddMinutes(-5);
		await coordinator.ReportJobCompletionAsync("recent", "host-1", true, null, CancellationToken.None);

		clock.UtcNow = Now;
		await coordinator.ReportJobCompletionAsync("current", "host-1", true, null, CancellationToken.None);

		var kept = (await connection.QueryAsync<string>("SELECT [JobKey] FROM [Jobs].[Completions] ORDER BY [Id]")).ToList();

		// Safety: the record past the retention is gone. Liveness: the two inside it are still there.
		kept.ShouldBe(["recent", "current"]);
	}

	[Fact]
	public async Task KeepACompletionForALongerRetention()
	{
		database.EnsureAvailable();
		await ApplyShippedSchemaAsync();
		await using var connection = new SqlConnection(database.ConnectionString);
		await connection.ExecuteAsync("DELETE FROM [Jobs].[Completions]");

		var clock = new SettableTimeProvider(Now.AddMinutes(-30));
		var coordinator = Create(clock, TimeSpan.FromHours(1));
		await coordinator.ReportJobCompletionAsync("half-an-hour-old", "host-1", true, null, CancellationToken.None);

		clock.UtcNow = Now;
		await coordinator.ReportJobCompletionAsync("current", "host-1", true, null, CancellationToken.None);

		var kept = (await connection.QueryAsync<string>("SELECT [JobKey] FROM [Jobs].[Completions] ORDER BY [Id]")).ToList();

		kept.ShouldBe(["half-an-hour-old", "current"]);
	}

	private SqlServerJobCoordinator Create(TimeProvider clock, TimeSpan retention) =>
		new(
			Options.Create(new SqlServerJobCoordinatorOptions
			{
				ConnectionString = database.ConnectionString,
				CompletionRetention = retention,
			}),
			clock,
			NullLogger<SqlServerJobCoordinator>.Instance);

	private async Task ApplyShippedSchemaAsync()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Excalibur.sln")))
		{
			directory = directory.Parent;
		}

		directory.ShouldNotBeNull("the repository root was not found above the test output directory.");
		var script = await File.ReadAllTextAsync(Path.Combine(
			directory.FullName, "src", "Excalibur", "Excalibur.Jobs.SqlServer", "Sql", "001_CreateJobCoordinationSchema.sql"));

		await using var connection = new SqlConnection(database.ConnectionString);
		foreach (var batch in script.Split(["\nGO"], StringSplitOptions.RemoveEmptyEntries))
		{
			if (!string.IsNullOrWhiteSpace(batch))
			{
				await connection.ExecuteAsync(batch);
			}
		}
	}

	private sealed class SettableTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public DateTimeOffset UtcNow { get; set; } = utcNow;

		public override DateTimeOffset GetUtcNow() => UtcNow;
	}
}
