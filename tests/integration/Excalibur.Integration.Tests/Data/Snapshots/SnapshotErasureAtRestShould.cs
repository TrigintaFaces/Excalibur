// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Reflection;

using Amazon.DynamoDBv2.Model;

using Excalibur.Data.CosmosDb;
using Excalibur.Data.DynamoDb;
using Excalibur.Data.InMemory.Snapshots;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Azure.Cosmos;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

using MongoDB.Bson;
using MongoDB.Driver;

using Npgsql;

using Oracle.ManagedDataAccess.Client;

using StackExchange.Redis;

namespace Excalibur.Integration.Tests.Data.Snapshots;

#pragma warning disable CA1707 // Test method naming convention
#pragma warning disable CA2100 // Table names are fixture-owned constants

/// <summary>SQL Server: erasure against the row a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, SqlServerSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<SqlServerSnapshotStoreContainerFixture>
{
	protected override string StoreName => "SqlServer";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddSqlServerSnapshotStore(() => new SqlConnection(snapshots.ConnectionString), "dbo", "EventStoreSnapshots");

	protected override async Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		await snapshots.EnsureInitializedAsync().ConfigureAwait(false);
		await snapshots.CleanupTableAsync().ConfigureAwait(false);
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		await using var connection = new SqlConnection(snapshots.ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand(
			"SELECT TenantId, CASE WHEN Data IS NULL THEN 0 ELSE 1 END FROM dbo.EventStoreSnapshots WHERE AggregateId = @id",
			connection);
		_ = command.Parameters.AddWithValue("@id", aggregateId);
		var rows = new List<RawSnapshotRow>();
		await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
		while (await reader.ReadAsync().ConfigureAwait(false))
		{
			rows.Add(new RawSnapshotRow("TenantId=" + reader.GetString(0), reader.GetInt32(1) == 1));
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();
}

/// <summary>PostgreSQL: erasure against the row a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "Postgres")]
public sealed class PostgresSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, PostgresSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<PostgresSnapshotStoreContainerFixture>
{
	protected override string StoreName => "Postgres";

	protected override void UseSnapshotStore(IEventSourcingBuilder events) =>
		_ = events.UsePostgres(pg => pg.ConnectionString(snapshots.ConnectionString));

	protected override async Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		await snapshots.EnsureInitializedAsync().ConfigureAwait(false);
		await snapshots.CleanupTableAsync().ConfigureAwait(false);
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		await using var connection = snapshots.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new NpgsqlCommand(
			$"SELECT tenant_id, data IS NOT NULL FROM {snapshots.SchemaName}.{snapshots.TableName} WHERE aggregate_id = @id",
			connection);
		_ = command.Parameters.AddWithValue("id", aggregateId);
		var rows = new List<RawSnapshotRow>();
		await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
		while (await reader.ReadAsync().ConfigureAwait(false))
		{
			rows.Add(new RawSnapshotRow("tenant_id=" + reader.GetString(0), reader.GetBoolean(1)));
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();
}

/// <summary>Oracle: erasure against the row a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "Oracle")]
public sealed class OracleSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, OracleSnapshotStoreFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<OracleSnapshotStoreFixture>
{
	protected override string StoreName => "Oracle";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddOracleSnapshotStore(snapshots.CreateConnection, snapshots.Schema, snapshots.TableName);

	protected override async Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		await snapshots.EnsureInitializedAsync().ConfigureAwait(false);
		await snapshots.CleanupTableAsync().ConfigureAwait(false);
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		await using var connection = snapshots.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new OracleCommand(
			$"SELECT TENANTID, CASE WHEN DATA IS NULL THEN 0 ELSE 1 END FROM {snapshots.Schema}.{snapshots.TableName} WHERE AGGREGATEID = :id",
			connection);
		_ = command.Parameters.Add(new OracleParameter("id", aggregateId));
		var rows = new List<RawSnapshotRow>();
		await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
		while (await reader.ReadAsync().ConfigureAwait(false))
		{
			rows.Add(new RawSnapshotRow("TENANTID=" + reader.GetString(0), reader.GetDecimal(1) == 1));
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();
}

/// <summary>SQLite: erasure against the row a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "Sqlite")]
public sealed class SqliteSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, SqliteSnapshotStoreFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<SqliteSnapshotStoreFixture>
{
	protected override string StoreName => "Sqlite";

	protected override void UseSnapshotStore(IEventSourcingBuilder events) =>
		_ = events.UseSqlite(o => o.ConnectionString = snapshots.ConnectionString);

	protected override Task PrepareStoreAsync() => snapshots.CleanupAsync();

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		await using var connection = new SqliteConnection(snapshots.ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = connection.CreateCommand();
		command.CommandText = "SELECT TenantId, Data IS NOT NULL FROM [Snapshots] WHERE AggregateId = $id";
		_ = command.Parameters.AddWithValue("$id", aggregateId);
		var rows = new List<RawSnapshotRow>();
		await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
		while (await reader.ReadAsync().ConfigureAwait(false))
		{
			rows.Add(new RawSnapshotRow("TenantId=" + reader.GetString(0), reader.GetInt64(1) == 1));
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();
}

/// <summary>Redis: erasure against the key a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "Redis")]
public sealed class RedisSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, RedisSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<RedisSnapshotStoreContainerFixture>
{
	protected override string StoreName => "Redis";

	protected override void UseSnapshotStore(IEventSourcingBuilder events) =>
		_ = events.UseRedis(redis => redis.ConnectionString(snapshots.ConnectionString));

	protected override Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		return snapshots.CleanupAsync();
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		await using var connection = await ConnectionMultiplexer.ConnectAsync(snapshots.ConnectionString + ",allowAdmin=true")
			.ConfigureAwait(false);
		var database = connection.GetDatabase();
		var rows = new List<RawSnapshotRow>();
		foreach (var endpoint in connection.GetEndPoints())
		{
			await foreach (var key in connection.GetServer(endpoint).KeysAsync(pattern: "snap:*").ConfigureAwait(false))
			{
				if (await database.KeyTypeAsync(key).ConfigureAwait(false) != RedisType.Hash)
				{
					continue;
				}

				var storedId = await database.HashGetAsync(key, "aggregateId").ConfigureAwait(false);
				if (storedId == aggregateId)
				{
					rows.Add(new RawSnapshotRow(
						"key=" + key, await database.HashExistsAsync(key, "data").ConfigureAwait(false)));
				}
			}
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();
}

/// <summary>In-memory: erasure against the entry a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "InMemory")]
public sealed class InMemorySnapshotErasureAtRestShould(SqlServerEventStoreContainerFixture events)
	: SnapshotErasureAtRestMeasurement(events), IClassFixture<SqlServerEventStoreContainerFixture>
{
	protected override string StoreName => "InMemory";

	protected override void AddSnapshotStore(IServiceCollection services) => _ = services.AddInMemorySnapshotStore();

	/// <remarks>The store has no client other than itself, so its own dictionary is the raw view.</remarks>
	protected override Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		var store = provider.GetRequiredService<InMemorySnapshotStore>();
		var entries = (IEnumerable)typeof(InMemorySnapshotStore)
			.GetField("_snapshots", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(store)!;
		var rows = new List<RawSnapshotRow>();
		foreach (KeyValuePair<string, Excalibur.Domain.Model.ISnapshot> entry in entries)
		{
			if (entry.Value.AggregateId == aggregateId)
			{
				rows.Add(new RawSnapshotRow("key=" + entry.Key, true));
			}
		}

		return Task.FromResult<IReadOnlyList<RawSnapshotRow>>(rows);
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>MongoDB: erasure against the document a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "MongoDb")]
public sealed class MongoDbSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, MongoDbSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<MongoDbSnapshotStoreContainerFixture>
{
	protected override string StoreName => "MongoDb";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddMongoDbSnapshotStore(o =>
		{
			o.ConnectionString = snapshots.ConnectionString;
			o.DatabaseName = snapshots.DatabaseName;
			o.CollectionName = snapshots.CollectionName;
		});

	protected override Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		return snapshots.CleanupAsync();
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		var collection = new MongoClient(snapshots.ConnectionString)
			.GetDatabase(snapshots.DatabaseName)
			.GetCollection<BsonDocument>(snapshots.CollectionName);
		var documents = await collection.Find(Builders<BsonDocument>.Filter.Eq("aggregateId", aggregateId))
			.ToListAsync().ConfigureAwait(false);
		return [.. documents.Select(static d => new RawSnapshotRow("_id=" + d["_id"], d.Contains("data") && !d["data"].IsBsonNull))];
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>Cosmos DB: erasure against the document a writer wrote.</summary>
// CosmosDbSnapshotStoreContainerFixture starts a Cosmos emulator. The emulator-free shard filter
// excludes on the Infrastructure trait, not on Database, so this class needs it explicitly or it is
// admitted on a path that provides no emulator.
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, CosmosDbSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<CosmosDbSnapshotStoreContainerFixture>
{
	protected override string StoreName => "CosmosDb";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddCosmosDbSnapshotStore(o =>
		{
			o.Client = new CosmosDbClientOptions
			{
				ConnectionString = snapshots.ConnectionString,
				UseDirectMode = false,
				HttpClientFactory = () => snapshots.EmulatorHttpClient,
			};
			o.DatabaseName = snapshots.DatabaseName;
			o.ContainerName = snapshots.ContainerName;
			o.PartitionKeyPath = "/aggregateType";
			o.CreateContainerIfNotExists = true;
			o.ContainerThroughput = 400;
		});

	protected override Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		return Task.CompletedTask;
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		using var client = new CosmosClient(
			snapshots.ConnectionString,
			new CosmosClientOptions
			{
				ConnectionMode = ConnectionMode.Gateway,
				HttpClientFactory = () => snapshots.EmulatorHttpClient,
			});
		var container = client.GetContainer(snapshots.DatabaseName, snapshots.ContainerName);
		var query = new QueryDefinition("SELECT c.id, IS_DEFINED(c.data) AND NOT IS_NULL(c.data) AS hasData FROM c WHERE c.aggregateId = @id")
			.WithParameter("@id", aggregateId);
		var rows = new List<RawSnapshotRow>();

		// The stream iterator, so the rows are read as the service returned them rather than through the
		// client's configured serializer.
		using var iterator = container.GetItemQueryStreamIterator(query);
		while (iterator.HasMoreResults)
		{
			using var response = await iterator.ReadNextAsync().ConfigureAwait(false);
			if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
			{
				// The store creates its container on first use; no container means nothing was ever written.
				return rows;
			}

			_ = response.EnsureSuccessStatusCode();
			using var document = await System.Text.Json.JsonDocument.ParseAsync(response.Content).ConfigureAwait(false);
			foreach (var item in document.RootElement.GetProperty("Documents").EnumerateArray())
			{
				rows.Add(new RawSnapshotRow(
					"id=" + item.GetProperty("id").GetString(), item.GetProperty("hasData").GetBoolean()));
			}
		}

		return rows;
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>DynamoDB: erasure against the item a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "DynamoDb")]
public sealed class DynamoDbSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, DynamoDbSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<DynamoDbSnapshotStoreContainerFixture>
{
	protected override string StoreName => "DynamoDb";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddDynamoDbSnapshotStore(o =>
		{
			o.Connection = new DynamoDbConnectionOptions
			{
				ServiceUrl = snapshots.ServiceUrl,
				Region = "us-east-1",
				AccessKey = "test",
				SecretKey = "test",
			};
			o.TableName = snapshots.TableName;
			o.CreateTableIfNotExists = true;
			o.UseConsistentReads = true;
		});

	protected override Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		return Task.CompletedTask;
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		var response = await snapshots.Client.ScanAsync(new ScanRequest
		{
			TableName = snapshots.TableName,
			ConsistentRead = true,
			FilterExpression = "aggregateId = :id",
			ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":id"] = new() { S = aggregateId } },
		}).ConfigureAwait(false);
		return [.. response.Items.Select(static i => new RawSnapshotRow("PK=" + i["PK"].S + " SK=" + i["SK"].S, i.ContainsKey("data")))];
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>Firestore: erasure against the document a writer wrote.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "Firestore")]
public sealed class FirestoreSnapshotErasureAtRestShould(
	SqlServerEventStoreContainerFixture events, FirestoreSnapshotStoreContainerFixture snapshots)
	: SnapshotErasureAtRestMeasurement(events),
		IClassFixture<SqlServerEventStoreContainerFixture>, IClassFixture<FirestoreSnapshotStoreContainerFixture>
{
	protected override string StoreName => "Firestore";

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddFirestoreSnapshotStore(o =>
		{
			o.ProjectId = snapshots.ProjectId;
			o.CollectionName = snapshots.CollectionName;
			o.EmulatorHost = snapshots.EmulatorEndpoint;
		});

	protected override Task PrepareStoreAsync()
	{
		snapshots.DockerAvailable.ShouldBeTrue("never skipped");
		return Task.CompletedTask;
	}

	protected override async Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		var documents = await snapshots.Db.Collection(snapshots.CollectionName)
			.WhereEqualTo("aggregateId", aggregateId).GetSnapshotAsync().ConfigureAwait(false);
		return [.. documents.Documents.Select(static d => new RawSnapshotRow("doc=" + d.Id, d.ContainsField("data")))];
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>
/// A snapshot store a host wrote itself and registered the obvious way, as the plain
/// <see cref="ISnapshotStore"/> contract and nothing else.
/// </summary>
/// <remarks>
/// It takes its tenant term from the injected <see cref="Excalibur.Dispatch.ITenantContext"/>, as every
/// shipped store does, and that is load-bearing rather than tidy. A first version of this store read
/// <c>TenantContextHolder.Current</c> instead and failed the single-tenant arm: in a host with no tenancy
/// configured a save runs with no ambient tenant while the erasure runs inside a scope naming the default
/// tenant, so a store keyed on the raw ambient value writes under one key and is asked to delete another.
/// The context resolves the same term for both.
/// </remarks>
/// <param name="tenantContext">The host's tenant context.</param>
public sealed class ConsumerPlainSnapshotStore(Excalibur.Dispatch.ITenantContext tenantContext) : ISnapshotStore
{
	private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Excalibur.Domain.Model.ISnapshot> _rows =
		new(StringComparer.Ordinal);

	/// <summary>Gets the rows this store holds, keyed as it keyed them.</summary>
	public IReadOnlyDictionary<string, Excalibur.Domain.Model.ISnapshot> Rows => _rows;

	/// <inheritdoc />
	public ValueTask<Excalibur.Domain.Model.ISnapshot?> GetLatestSnapshotAsync(
		string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
		ValueTask.FromResult(_rows.GetValueOrDefault(Key(aggregateId, aggregateType)));

	/// <inheritdoc />
	public ValueTask SaveSnapshotAsync(Excalibur.Domain.Model.ISnapshot snapshot, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		_rows[Key(snapshot.AggregateId, snapshot.AggregateType)] = snapshot;
		return ValueTask.CompletedTask;
	}

	/// <inheritdoc />
	public ValueTask DeleteSnapshotsAsync(string aggregateId, string aggregateType, CancellationToken cancellationToken)
	{
		_ = _rows.TryRemove(Key(aggregateId, aggregateType), out _);
		return ValueTask.CompletedTask;
	}

	/// <inheritdoc />
	public ValueTask DeleteSnapshotsOlderThanAsync(
		string aggregateId, string aggregateType, long olderThanVersion, CancellationToken cancellationToken)
	{
		var key = Key(aggregateId, aggregateType);
		if (_rows.TryGetValue(key, out var row) && row.Version < olderThanVersion)
		{
			_ = _rows.TryRemove(key, out _);
		}

		return ValueTask.CompletedTask;
	}

	private string Key(string aggregateId, string aggregateType) =>
		$"{Excalibur.Dispatch.TenantScope.FromContext(tenantContext).TenantId}|{aggregateType}|{aggregateId}";
}

/// <summary>A host's own snapshot store, registered as the plain contract after event sourcing.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Database", "InMemory")]
public class ConsumerPlainSnapshotStoreErasureAtRestShould(SqlServerEventStoreContainerFixture events)
	: SnapshotErasureAtRestMeasurement(events), IClassFixture<SqlServerEventStoreContainerFixture>
{
	protected override string StoreName => "ConsumerPlain" + (RegisterStoreBeforeEventSourcing ? "(first)" : "(after)");

	protected override void AddSnapshotStore(IServiceCollection services) =>
		_ = services.AddSingleton<ISnapshotStore, ConsumerPlainSnapshotStore>();

	/// <remarks>The store is the test's own, so its rows are read off it directly.</remarks>
	protected override Task<IReadOnlyList<RawSnapshotRow>> ReadRawAsync(IServiceProvider provider, string aggregateId)
	{
		var store = provider.GetServices<ISnapshotStore>().OfType<ConsumerPlainSnapshotStore>().Single();
		return Task.FromResult<IReadOnlyList<RawSnapshotRow>>(
			[.. store.Rows.Where(r => r.Value.AggregateId == aggregateId).Select(static r => new RawSnapshotRow("key=" + r.Key, true))]);
	}

	[Fact]
	public Task SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest_Test() => SingleTenantHost_ErasedSubjectsSnapshotIsGoneAtRest();

	[Fact]
	public Task MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept_Test() =>
		MultiTenantHost_ErasedSubjectsSnapshotIsGoneAndTheOtherTenantsIsKept();

	[Fact]
	public Task ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest_Test() =>
		ConsumerManagerOverTheRegisteredStore_ErasedSubjectsSnapshotIsGoneAtRest();
}

/// <summary>A host's own snapshot store, registered as the plain contract before event sourcing.</summary>
public sealed class ConsumerPlainSnapshotStoreRegisteredFirstErasureAtRestShould(SqlServerEventStoreContainerFixture events)
	: ConsumerPlainSnapshotStoreErasureAtRestShould(events)
{
	protected override bool RegisterStoreBeforeEventSourcing => true;
}
