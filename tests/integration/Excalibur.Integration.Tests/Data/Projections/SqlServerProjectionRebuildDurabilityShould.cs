// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Integration.Tests.Data.EventStore;
using Excalibur.LeaderElection.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.Projections;

/// <summary>
/// The durable, leased in-place rebuild against real SQL Server: the SQL Server event store, projection store,
/// subscription checkpoint store and <c>sp_getapplock</c> leader election.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Database", "SqlServer")]
[Collection(SqlServerEventStoreTestCollection.CollectionName)]
public sealed class SqlServerProjectionRebuildDurabilityShould(SqlServerEventStoreContainerFixture fixture)
	: ProjectionRebuildDurabilityRealStoreBase
{
	protected override async Task PrepareAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("a resumable rebuild proven only against fakes proves nothing about SQL Server; never skipped");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(
			"src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/004_CreateSubscriptionCheckpointSchema.sql"))
		{
#pragma warning disable CA2100 // Shipped schema script.
			await using var command = new SqlCommand(batch, connection);
#pragma warning restore CA2100
			_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
	}

	protected override async Task CreateProjectionTableAsync(string table)
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
#pragma warning disable CA2100 // Provider-generated DDL over a generated identifier.
		await using var command = new SqlCommand(SqlServerProjectionSchema.CreateTableScript(table), connection);
#pragma warning restore CA2100
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	protected override void AddProvider(IServiceCollection services, IEventSourcingBuilder eventSourcing, string table)
	{
		var connectionString = fixture.ConnectionString;
		_ = eventSourcing.UseSqlServer(sql => sql.ConnectionString(connectionString));
		_ = services.AddSqlServerProjectionStore<RebuildDurabilityRow>(o =>
		{
			o.ConnectionString = connectionString;
			o.TableName = table;
		});
		_ = services.AddSqlServerSubscriptionCheckpointStore(() => new SqlConnection(connectionString));
	}

	protected override ILeaderElectionFactory CreateLeaderElectionFactory(IServiceProvider services) =>
		new SqlServerLeaderElectionFactory(fixture.ConnectionString, services.GetRequiredService<ILoggerFactory>(),
			Options.Create(ShortLease()), failureClassifier: null,
			fencingTokenProvider: new SqlServerFencingTokenProvider(fixture.ConnectionString));

	protected override async Task KillLeaseHolderAsync()
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var find = new SqlCommand(
			"SELECT DISTINCT request_session_id FROM sys.dm_tran_locks "
			+ "WHERE resource_type = 'APPLICATION' AND request_mode = 'X' AND request_session_id <> @@SPID",
			connection);
		var sessions = new List<int>();
		await using (var reader = await find.ExecuteReaderAsync().ConfigureAwait(false))
		{
			while (await reader.ReadAsync().ConfigureAwait(false)) { sessions.Add(Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)); }
		}

		sessions.Count.ShouldBe(1, "exactly one session holds an application lock: the rebuild's lease");
#pragma warning disable CA2100 // A session id read from the server.
		await using var kill = new SqlCommand($"KILL {sessions[0]}", connection);
#pragma warning restore CA2100
		_ = await kill.ExecuteNonQueryAsync().ConfigureAwait(false);
	}
}
