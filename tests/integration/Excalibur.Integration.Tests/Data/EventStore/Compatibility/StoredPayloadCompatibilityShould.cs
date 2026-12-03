// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.Data.EventStore.Compatibility;

/// <summary>
/// Events stored before serialization moved out of the event store stay readable, and events written now are
/// byte-identical to them.
/// </summary>
/// <remarks>
/// <para>
/// The fixture rows were captured from each provider's own append against a real database while the provider
/// still serialized events itself: once with no type-info resolver (the reflection path) and once with a
/// source-generated one. These arms run against the same real database.
/// </para>
/// <para>
/// <b>Read arm.</b> The captured bytes are put back exactly as they were stored, which the store now does
/// verbatim, and the aggregate is loaded through the repository: the old rows fold to the expected state.
/// <b>Write arm.</b> The same domain events are encoded by the host's registered encoder, appended, and read
/// back: every stored payload, metadata blob, type name and timestamp equals the captured row.
/// </para>
/// </remarks>
public abstract class StoredPayloadCompatibilityShould
{
	/// <summary>Gets the fixture name the rows were captured under.</summary>
	protected abstract string Provider { get; }

	/// <summary>Registers the provider under test.</summary>
	protected abstract void UseProvider(IEventSourcingBuilder builder);

	/// <summary>Empties the provider's event table.</summary>
	protected abstract Task CleanupAsync();

	public static TheoryData<string> Variants => new() { "reflection", "resolver" };

	[Theory]
	[MemberData(nameof(Variants))]
	public async Task LoadRowsWrittenBeforeEncodingMovedThroughTheRepository(string variant)
	{
		await CleanupAsync();
		await using var services = Build(variant);
		var store = services.GetRequiredService<IEventStore>();
		var aggregateId = "compat-" + variant;
		var captured = Captured(variant);

		var put = await store.AppendAsync(aggregateId, StoredPayloadCompatibility.AggregateType,
			captured.Select(static row => new EventData(row.EventId, row.EventType, row.Timestamp,
				Convert.FromBase64String(row.EventData),
				row.Metadata is null ? null : Convert.FromBase64String(row.Metadata))).ToList(),
			-1, CancellationToken.None);
		put.Success.ShouldBeTrue(put.ErrorMessage);
		AssertStoredRowsEqual(await store.LoadAsync(aggregateId, StoredPayloadCompatibility.AggregateType, CancellationToken.None), captured);

		var repository = services.GetRequiredService<IEventSourcedRepository<CompatOrder>>();
		var order = (await repository.GetByIdAsync(aggregateId, CancellationToken.None)).ShouldNotBeNull();
		order.Version.ShouldBe(2);
		order.OrderId.ShouldBe("order-77");
		order.Total.ShouldBe(1234.56m);
		order.Status.ShouldBe(CompatOrderStatus.Confirmed);
		order.Customer.ShouldBe("Zoë <&> \"quoted\" 日本");
		order.LineCount.ShouldBe(2);
		order.Parcels.ShouldBe(2);
	}

	[Theory]
	[MemberData(nameof(Variants))]
	public async Task WriteTheBytesTheStoreWroteBeforeEncodingMoved(string variant)
	{
		await CleanupAsync();
		await using var services = Build(variant);
		var store = services.GetRequiredService<IEventStore>();
		var encoder = services.GetRequiredService<EventDataEncoder>();
		var aggregateId = "compat-" + variant;

		var result = await store.AppendAsync(aggregateId, StoredPayloadCompatibility.AggregateType,
			encoder.Encode(StoredPayloadCompatibility.CreateEvents(variant), aggregateId, StoredPayloadCompatibility.AggregateType),
			-1, CancellationToken.None);
		result.Success.ShouldBeTrue(result.ErrorMessage);

		AssertStoredRowsEqual(await store.LoadAsync(aggregateId, StoredPayloadCompatibility.AggregateType, CancellationToken.None),
			Captured(variant));
	}

	private List<CapturedRow> Captured(string variant)
	{
		var rows = StoredPayloadCompatibility.LoadFixture(Provider).Where(row => row.Variant == variant).ToList();
		rows.Count.ShouldBe(2, "the fixture holds both captured events for the variant");
		return rows;
	}

	private static void AssertStoredRowsEqual(IReadOnlyList<StoredEvent> stored, IReadOnlyList<CapturedRow> captured)
	{
		stored.Count.ShouldBe(captured.Count);
		for (var i = 0; i < captured.Count; i++)
		{
			stored[i].EventId.ShouldBe(captured[i].EventId);
			stored[i].EventType.ShouldBe(captured[i].EventType);
			stored[i].Version.ShouldBe(captured[i].Version);
			stored[i].Timestamp.ShouldBe(captured[i].Timestamp);
			Convert.ToBase64String(stored[i].EventData.ShouldNotBeNull()).ShouldBe(captured[i].EventData);
			(stored[i].Metadata is null ? null : Convert.ToBase64String(stored[i].Metadata!)).ShouldBe(captured[i].Metadata);
		}
	}

	private ServiceProvider Build(string variant)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (variant == "resolver")
		{
			// The source-generated serializer reads and writes, and its context is the encoder's resolver.
			_ = services.AddAotEventSerializer(CompatEventContext.Default);
		}

		_ = services.AddEventTypes(typeof(CompatOrderPlaced), typeof(CompatOrderShipped));
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			UseProvider(es);
			_ = es.AddRepository<CompatOrder>(id => new CompatOrder(id));
		}));
		return services.BuildServiceProvider();
	}
}

[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerStoredPayloadCompatibilityShould(SqlServerEventStoreContainerFixture fixture)
	: StoredPayloadCompatibilityShould, IClassFixture<SqlServerEventStoreContainerFixture>
{
	protected override string Provider => "sqlserver";

	protected override void UseProvider(IEventSourcingBuilder builder) => builder.UseSqlServer(sql =>
		_ = sql.ConnectionString(fixture.ConnectionString).EventStoreSchema(fixture.SchemaName).EventStoreTable(fixture.TableName));

	protected override async Task CleanupAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Stored-payload compatibility is verified against a real SQL Server; never skipped.");
		await fixture.EnsureInitializedAsync();
		await fixture.CleanupTableAsync();
	}
}

[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
public sealed class PostgresStoredPayloadCompatibilityShould(PostgresEventStoreContainerFixture fixture)
	: StoredPayloadCompatibilityShould, IClassFixture<PostgresEventStoreContainerFixture>
{
	protected override string Provider => "postgres";

	protected override void UseProvider(IEventSourcingBuilder builder) => builder.UsePostgres(pg =>
		_ = pg.ConnectionString(fixture.ConnectionString).EventStoreSchema("public").EventStoreTable(fixture.TableName));

	protected override async Task CleanupAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Stored-payload compatibility is verified against a real Postgres; never skipped.");
		await fixture.EnsureInitializedAsync();
		await fixture.CleanupTableAsync();
	}
}

[Collection(OracleEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Oracle")]
public sealed class OracleStoredPayloadCompatibilityShould(OracleEventStoreContainerFixture fixture)
	: StoredPayloadCompatibilityShould, IClassFixture<OracleEventStoreContainerFixture>
{
	protected override string Provider => "oracle";

	protected override void UseProvider(IEventSourcingBuilder builder) => builder.UseOracle(o =>
	{
		o.ConnectionString = fixture.ConnectionString;
		o.Schema = fixture.Schema;
		o.Table = fixture.TableName;
	});

	protected override async Task CleanupAsync()
	{
		await fixture.EnsureInitializedAsync();
		await fixture.CleanupTableAsync();
	}
}

[Collection(SqliteEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Sqlite")]
public sealed class SqliteStoredPayloadCompatibilityShould(SqliteEventStoreFixture fixture)
	: StoredPayloadCompatibilityShould, IClassFixture<SqliteEventStoreFixture>
{
	protected override string Provider => "sqlite";

	protected override void UseProvider(IEventSourcingBuilder builder) => builder.UseSqlite(sqlite =>
		sqlite.ConnectionString = fixture.ConnectionString);

	protected override Task CleanupAsync() => fixture.CleanupAsync();
}
