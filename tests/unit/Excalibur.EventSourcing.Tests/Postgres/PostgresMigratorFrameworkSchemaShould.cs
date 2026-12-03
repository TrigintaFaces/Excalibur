// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Postgres;

/// <summary>
/// A migrator configured with only a connection string applies the package's own schema scripts, which
/// ship embedded in the provider assembly, so a consumer never copies DDL out of the package.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Migrations")]
[Trait("Feature", "Postgres")]
public sealed class PostgresMigratorFrameworkSchemaShould
{
	private static readonly string[] ExpectedScripts =
	[
		"001_CreateSnapshotSchema",
		"002_CreateEventStoreSchema",
		"003_CreateCursorMapSchema",
		"004_CreateSubscriptionCheckpointSchema",
		"005_CreateProjectionSchema",
	];

	[Fact]
	public void EmbedEveryShippedSchemaScriptInTheProviderAssembly()
	{
		var names = typeof(PostgresMigrator).Assembly.GetManifestResourceNames();

		foreach (var script in ExpectedScripts)
		{
			names.ShouldContain($"Excalibur.EventSourcing.Postgres.Schema.{script}.sql");
		}
	}

	[Fact]
	public void RegisterAMigratorForTheFrameworkSchemaWhenNoMigrationAssemblyIsNamed()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddPostgresMigrator(options => options.ConnectionString = "Host=localhost;Database=unused");

		using var provider = services.BuildServiceProvider();
		_ = provider.GetRequiredService<IMigrator>().ShouldBeOfType<PostgresMigrator>();
	}

	[Fact]
	public void StillRefuseAMigrationAssemblyWithoutItsNamespace()
	{
		var services = new ServiceCollection();

		var ex = Should.Throw<InvalidOperationException>(() => services.AddPostgresMigrator(options =>
		{
			options.ConnectionString = "Host=localhost;Database=unused";
			options.MigrationAssembly = typeof(PostgresMigratorFrameworkSchemaShould).Assembly;
		}));

		ex.Message.ShouldContain(nameof(PostgresMigratorOptions.MigrationNamespace));
	}

	[Fact]
	public async Task RefuseTwoSourcesThatSupplyTheSameMigrationId()
	{
		// Both sources resolve to the same five scripts, so every id appears twice. The refusal happens while
		// enumerating scripts, before any connection is opened.
		var assembly = typeof(PostgresMigrator).Assembly;
		await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=localhost;Database=unused");
		var migrator = new PostgresMigrator(
			dataSource,
			[(assembly, "Excalibur.EventSourcing.Postgres.Schema"), (assembly, "Excalibur.EventSourcing.Postgres.Schema")],
			Microsoft.Extensions.Logging.Abstractions.NullLogger<PostgresMigrator>.Instance);

		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => migrator.GetPendingMigrationsAsync(CancellationToken.None));

		ex.Message.ShouldContain("001_CreateSnapshotSchema");
	}
}
