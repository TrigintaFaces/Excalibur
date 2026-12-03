// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Postgres;
using Excalibur.Integration.Tests.Data.EventStore;
using Excalibur.LeaderElection.Postgres;

using Npgsql;

using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.Projections;

/// <summary>
/// The durable, leased in-place rebuild against real PostgreSQL: the PostgreSQL event store, projection store,
/// subscription checkpoint store and advisory-lock leader election.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Database", "Postgres")]
[Collection(PostgresEventStoreTestCollection.CollectionName)]
public sealed class PostgresProjectionRebuildDurabilityShould(PostgresEventStoreContainerFixture fixture)
	: ProjectionRebuildDurabilityRealStoreBase
{
	protected override async Task PrepareAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("a resumable rebuild proven only against fakes proves nothing about PostgreSQL; never skipped");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		foreach (var sql in ShippedSchemaScript.ReadAll(
			"src/Excalibur/Excalibur.EventSourcing.Postgres/Scripts/004_CreateSubscriptionCheckpointSchema.sql"))
		{
#pragma warning disable CA2100 // Shipped schema script.
			await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
			_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
	}

	protected override async Task CreateProjectionTableAsync(string table)
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
#pragma warning disable CA2100 // Provider-generated DDL over a generated identifier.
		await using var command = new NpgsqlCommand(PostgresProjectionSchema.CreateTableScript(table), connection);
#pragma warning restore CA2100
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	protected override void AddProvider(IServiceCollection services, IEventSourcingBuilder eventSourcing, string table)
	{
		var connectionString = fixture.ConnectionString;
		_ = eventSourcing.UsePostgres(pg => pg.ConnectionString(connectionString));
		_ = services.AddPostgresProjectionStore<RebuildDurabilityRow>(o =>
		{
			o.ConnectionString = connectionString;
			o.TableName = table;
		});
		_ = services.AddPostgresSubscriptionCheckpointStore(() => new NpgsqlConnection(connectionString));
		_ = services.AddPostgresLeaderElection(o => o.ConnectionString = connectionString, election =>
		{
			var lease = ShortLease();
			election.LeaseDuration = lease.LeaseDuration;
			election.RenewInterval = lease.RenewInterval;
			election.RetryInterval = lease.RetryInterval;
			election.GracePeriod = lease.GracePeriod;
			election.EnableHealthChecks = lease.EnableHealthChecks;
		});
	}

	// The package's own registration, resolved through the abstraction it now exposes; no alias is added here.
	protected override ILeaderElectionFactory CreateLeaderElectionFactory(IServiceProvider services) =>
		services.GetRequiredKeyedService<ILeaderElectionFactory>("postgres");

	protected override async Task KillLeaseHolderAsync()
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var kill = new NpgsqlCommand(
			"SELECT count(pg_terminate_backend(pid)) FROM pg_locks "
			+ "WHERE locktype = 'advisory' AND granted AND pid <> pg_backend_pid()",
			connection);
		var terminated = Convert.ToInt64(await kill.ExecuteScalarAsync().ConfigureAwait(false),
			System.Globalization.CultureInfo.InvariantCulture);
		terminated.ShouldBe(1L, "exactly one backend holds an advisory lock: the rebuild's lease");
	}
}
