// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Dapper;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Testcontainers.PostgreSql;

using Tests.Shared.Conformance.EventStore;
using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.EventSourcing.Migrations;

/// <summary>
/// Proves that <c>AutoMigrateOnStartup</c>, configured with nothing but a connection string, turns an empty
/// PostgreSQL database into one the event store can append to and read from -- with no script copied out of
/// the package.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
[Trait("Component", "Migrations")]
public sealed class PostgresFrameworkSchemaMigrationShould : IAsyncLifetime
{
	private readonly RequiredContainer _requiredContainer = new("Postgres (Docker)");
	private PostgreSqlContainer? _container;

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new PostgreSqlBuilder()
				.WithImage("postgres:16-alpine")
				.WithName($"postgres-framework-schema-{Guid.NewGuid():N}")
				.WithDatabase("schema_admin")
				.WithUsername("postgres")
				.WithPassword("postgres_password")
				.WithCleanUp(true)
				.Build();

			await _container.StartAsync().ConfigureAwait(false);
			_requiredContainer.MarkStarted();
		}
		catch (Exception ex)
		{
			throw _requiredContainer.Failed(ex);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_container is not null)
		{
			await _container.DisposeAsync().ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task MakeAnEmptyDatabaseAcceptAnAppendWithNoCopiedScripts()
	{
		_requiredContainer.Require();
		var ct = TestContext.Current.CancellationToken;
		var connectionString = await CreateDatabaseAsync().ConfigureAwait(false);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddPostgresMigrator(options =>
		{
			options.ConnectionString = connectionString;
			options.AutoMigrateOnStartup = true;
		});

		await using (var provider = services.BuildServiceProvider())
		{
			foreach (var hosted in provider.GetServices<IHostedService>())
			{
				await hosted.StartAsync(ct).ConfigureAwait(false);
			}

			// Liveness partner: a second start on the migrated database has nothing left to apply.
			(await provider.GetRequiredService<IMigrator>().GetPendingMigrationsAsync(ct).ConfigureAwait(false))
				.ShouldBeEmpty();
		}

		await using var dataSource = NpgsqlDataSource.Create(connectionString);
		var store = new PostgresEventStore(
			dataSource, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);

		var append = await store.AppendAsync(
			"order-1", "Order", [new TestDomainEvent { AggregateId = "order-1" }], -1, ct).ConfigureAwait(false);
		append.Success.ShouldBeTrue(append.ErrorMessage);

		(await store.LoadAsync("order-1", "Order", ct).ConfigureAwait(false)).Count.ShouldBe(1);
	}

	private async Task<string> CreateDatabaseAsync()
	{
		var databaseName = "schema_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
		var adminConnectionString = _container!.GetConnectionString();

		await using (var admin = new NpgsqlConnection(adminConnectionString))
		{
			await admin.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
			await admin.ExecuteAsync(new CommandDefinition(
				$"CREATE DATABASE \"{databaseName}\"",
				cancellationToken: TestContext.Current.CancellationToken)).ConfigureAwait(false);
		}

		return new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = databaseName }.ConnectionString;
	}
}
