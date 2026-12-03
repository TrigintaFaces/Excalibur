// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Excalibur.Data.Sharding;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

/// <summary>
/// Two tenants never see each other's rows under either physical isolation layout, through the shipped
/// <c>EnableTenantSharding</c> + <c>UsePostgresTenantEventStore</c> registration against a real PostgreSQL.
/// </summary>
/// <remarks>
/// <para>
/// Both tenants write the SAME aggregate id. The discriminating assertions read the engine directly: each
/// tenant's rows are in its own database (database-per-tenant) or its own schema over one shared connection
/// pool (schema-per-tenant), and nowhere else. A router that ignored the ambient tenant puts both streams in
/// one place, and the per-location counts go red. The cross-tenant read is asserted too, but the row-level
/// tenant term would keep it green on a broken router, so it does not carry the weight.
/// </para>
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Database", "Postgres")]
[Trait("Feature", "TenantRoutedSharding")]
public sealed class TenantShardIsolationAgainstRealPostgresShould(PostgresContainerFixture fixture)
{
	private const string TenantA = "tenant-a";
	private const string TenantB = "tenant-b";
	private const string AggregateType = "Order";

	/// <summary>Database-per-tenant: each shard is its own database, so its own connection string and pool.</summary>
	[Fact]
	public async Task KeepEachTenantInItsOwnDatabase()
	{
		RequireDocker();
		var suffix = Guid.NewGuid().ToString("N")[..12];
		var databaseA = "tenant_a_" + suffix;
		var databaseB = "tenant_b_" + suffix;
		try
		{
			var connectionA = await CreateDatabaseAsync(databaseA);
			var connectionB = await CreateDatabaseAsync(databaseB);
			await ApplyEventStoreSchemaAsync(connectionA, "public");
			await ApplyEventStoreSchemaAsync(connectionB, "public");

			await using var provider = BuildConsumerHost(new Map(
				(TenantA, new ShardInfo("shard-a", connectionA, SchemaName: "public")),
				(TenantB, new ShardInfo("shard-b", connectionB, SchemaName: "public"))));

			var aggregateId = await AppendInterleavedAsync(provider);

			(await CountAsync(connectionA, "public", aggregateId)).ShouldBe(
				3, "tenant A's database must hold exactly tenant A's three events; six means both tenants share it");
			(await CountAsync(connectionB, "public", aggregateId)).ShouldBe(
				3, "tenant B's database must hold exactly tenant B's three events");
			await AssertEachTenantReadsItsOwnAsync(provider, aggregateId);
		}
		finally
		{
			NpgsqlConnection.ClearAllPools();
			await DropDatabaseAsync(databaseA);
			await DropDatabaseAsync(databaseB);
		}
	}

	/// <summary>
	/// Schema-per-tenant: both shards share one connection string, and so one connection pool, and differ only
	/// in the schema each statement names.
	/// </summary>
	[Fact]
	public async Task KeepEachTenantInItsOwnSchemaOverASharedConnectionPool()
	{
		RequireDocker();
		var suffix = Guid.NewGuid().ToString("N")[..12];
		var schemaA = "tenant_a_" + suffix;
		var schemaB = "tenant_b_" + suffix;
		var shared = fixture.ConnectionString;
		try
		{
			await ApplyEventStoreSchemaAsync(shared, schemaA);
			await ApplyEventStoreSchemaAsync(shared, schemaB);

			await using var provider = BuildConsumerHost(new Map(
				(TenantA, new ShardInfo("shard-a", shared, SchemaName: schemaA)),
				(TenantB, new ShardInfo("shard-b", shared, SchemaName: schemaB))));

			var aggregateId = await AppendInterleavedAsync(provider);

			(await CountAsync(shared, schemaA, aggregateId)).ShouldBe(
				3, "tenant A's schema must hold exactly tenant A's three events; six means both tenants share it");
			(await CountAsync(shared, schemaB, aggregateId)).ShouldBe(
				3, "tenant B's schema must hold exactly tenant B's three events");
			await AssertEachTenantReadsItsOwnAsync(provider, aggregateId);
		}
		finally
		{
			foreach (var schema in new[] { schemaA, schemaB })
			{
				await ExecuteAsync(shared, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
			}
		}
	}

	private void RequireDocker() =>
		fixture.DockerAvailable.ShouldBeTrue(
			"tenant isolation across shards is a data-protection guarantee; this real-PostgreSQL arm must never be skipped");

	private static ServiceProvider BuildConsumerHost(ITenantShardMap map)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(map);
		_ = services.AddExcalibur(static x => x.AddEventSourcing(static es =>
		{
			_ = es.EnableTenantSharding(static _ => { });
			_ = es.UsePostgresTenantEventStore();
		}));
		_ = services.AddTenantContext();
		return services.BuildServiceProvider();
	}

	// Interleaves the tenants so their operations draw on each other's pooled connections.
	private static async Task<string> AppendInterleavedAsync(ServiceProvider provider)
	{
		var aggregateId = "agg-" + Guid.NewGuid().ToString("N");
		for (var version = 0; version < 3; version++)
		{
			foreach (var tenant in new[] { TenantA, TenantB })
			{
				using var scope = TenantContextHolder.BeginScope(tenant);
				var store = provider.GetRequiredService<IEventStore>();
				var result = await store.AppendAsync(
					aggregateId,
					AggregateType,
					[new OrderPlaced(aggregateId, version)],
					version - 1,
					TestContext.Current.CancellationToken);
				result.Success.ShouldBeTrue($"{tenant}'s append at version {version} must succeed");
			}
		}

		return aggregateId;
	}

	private static async Task AssertEachTenantReadsItsOwnAsync(ServiceProvider provider, string aggregateId)
	{
		foreach (var tenant in new[] { TenantA, TenantB })
		{
			using var scope = TenantContextHolder.BeginScope(tenant);
			var store = provider.GetRequiredService<IEventStore>();
			var loaded = await store.LoadAsync(aggregateId, AggregateType, TestContext.Current.CancellationToken);
			loaded.Count.ShouldBe(3, $"{tenant} must read back its own three events");
		}
	}

	private async Task<string> CreateDatabaseAsync(string database)
	{
		await ExecuteAsync(fixture.ConnectionString, $"CREATE DATABASE \"{database}\";");
		return new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
	}

	private async Task DropDatabaseAsync(string database)
	{
		try
		{
			await ExecuteAsync(fixture.ConnectionString, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);");
		}
		catch (PostgresException)
		{
			// Cleanup must not mask the arm's own result.
		}
	}

	// The shipped script targets the default schema; the schema-per-tenant layout moves every object into the
	// tenant's schema, which is what a consumer provisioning that layout runs.
	private static Task ApplyEventStoreSchemaAsync(string connectionString, string schema)
	{
		var script = global::Tests.Shared.Helpers.ShippedSchemaScript.Read(
			"src/Excalibur/Excalibur.EventSourcing.Postgres/Scripts/002_CreateEventStoreSchema.sql");
		if (!string.Equals(schema, "public", StringComparison.Ordinal))
		{
			script = script
				.Replace("\"public\"", $"\"{schema}\"", StringComparison.Ordinal)
				.Replace("public.", $"\"{schema}\".", StringComparison.Ordinal);
		}

		return ExecuteAsync(connectionString, script);
	}

	[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "Schema and table names are generated locally from a GUID; the aggregate id is a parameter.")]
	private static async Task<int> CountAsync(string connectionString, string schema, string aggregateId)
	{
		await using var connection = new NpgsqlConnection(connectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		await using var command = connection.CreateCommand();
		command.CommandText = $"SELECT COUNT(*) FROM \"{schema}\".events WHERE aggregate_id = @aggregateId";
		_ = command.Parameters.AddWithValue("aggregateId", aggregateId);
		return Convert.ToInt32(
			await command.ExecuteScalarAsync(TestContext.Current.CancellationToken), CultureInfo.InvariantCulture);
	}

	[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "Callers supply fixed DDL and locally generated GUID identifiers only.")]
	private static async Task ExecuteAsync(string connectionString, string text)
	{
		await using var connection = new NpgsqlConnection(connectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		await using var command = connection.CreateCommand();
		command.CommandText = text;
		command.CommandTimeout = 60;
		_ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
	}

	private sealed class Map(params (string TenantId, ShardInfo Shard)[] entries) : ITenantShardMap
	{
		private readonly Dictionary<string, ShardInfo> _byTenant =
			entries.ToDictionary(static e => e.TenantId, static e => e.Shard, StringComparer.Ordinal);

		public ShardInfo GetShardInfo(string tenantId) =>
			_byTenant.TryGetValue(tenantId, out var shard) ? shard : throw new TenantShardNotFoundException(tenantId);

		public ShardInfo GetShardById(string shardId) =>
			_byTenant.Values.FirstOrDefault(s => string.Equals(s.ShardId, shardId, StringComparison.Ordinal))
			?? throw new KeyNotFoundException(shardId);

		public IReadOnlyCollection<string> GetRegisteredShardIds() => [.. _byTenant.Values.Select(static s => s.ShardId)];
	}

	[MessageName("Test.TenantShardIsolationAgainstRealPostgres.OrderPlaced")]
	private sealed record OrderPlaced(string AggregateId, long Version) : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata { get; init; }
	}
}
