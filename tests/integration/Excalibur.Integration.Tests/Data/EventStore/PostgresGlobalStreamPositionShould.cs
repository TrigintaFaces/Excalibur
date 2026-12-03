// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.Postgres.DependencyInjection;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Shouldly;

using Xunit;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// The PostgreSQL event store allocates gapless global positions and exposes them through a readable
/// global stream.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is being protected.</b> <c>position</c> was previously a <c>BIGSERIAL</c>. PostgreSQL
/// advances a sequence NON-TRANSACTIONALLY by design -- that is documented behaviour, not an
/// implementation accident -- so <c>nextval()</c> is not rolled back by an aborted transaction and two
/// concurrent appends can commit in the opposite order to the positions they hold. Either one is silent,
/// permanent event loss for a subscriber tailing the stream: the event is committed and durable and
/// below a high-water mark that has already passed it.
/// </para>
/// <para>
/// The store now allocates the position by UPDATEing a counter row inside the appending transaction. The
/// row lock is released only at COMMIT and the increment rolls back with the transaction.
/// </para>
/// <para>
/// <b>verify-against-real-infra-not-mock.</b> The property under test IS PostgreSQL's locking and
/// rollback behaviour, which a mocked connection cannot reproduce -- it returns what it was told.
/// NON-SKIPPED (<c>DockerAvailable.ShouldBeTrue</c>).
/// </para>
/// <para>
/// <b>Both arms (testing-patterns section 3).</b> SAFETY -- a losing append consumes no position and the
/// committed stream stays contiguous. LIVENESS -- appends still succeed and the stream reads them back,
/// so a store that refused every append (and is therefore trivially gapless) fails rather than passes.
/// </para>
/// <para>
/// Positions are asserted RELATIVE to a seed rather than as absolute values: the fixture's cleanup
/// truncates the events table but does not reset the position counter, which is correct -- positions are
/// monotonic for the life of the database, not per test.
/// </para>
/// </remarks>
[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Postgres")]
public sealed class PostgresGlobalStreamPositionShould
{
	private const string AggregateType = "Order";

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task ReadUtcTimestampsAndNullablePayloadsWithoutReflectiveRowMapping()
	{
		_fixture.DockerAvailable.ShouldBeTrue();
		await _fixture.EnsureInitializedAsync();
		await _fixture.CleanupTableAsync();
		var first = await AppendAsync(Store(), Guid.NewGuid().ToString("N"), -1);
		var second = await AppendAsync(Store(), Guid.NewGuid().ToString("N"), -1);
		var third = await AppendAsync(Store(), Guid.NewGuid().ToString("N"), -1);
		var timestamp = new DateTimeOffset(2026, 10, 28, 9, 30, 0, TimeSpan.FromHours(-5));
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		await using (var command = new NpgsqlCommand("""
			UPDATE public.events SET timestamp=@timestamp,
			metadata=CASE WHEN position=@first THEN decode('0102','hex') ELSE NULL END,
			event_data=CASE WHEN position=@first THEN event_data ELSE NULL END,
			archived_at=CASE WHEN position=@second THEN @timestamp ELSE NULL END,
			event_type=CASE WHEN position=@second THEN 'Archived' ELSE 'LiveOrErased' END
			""", connection))
		{
			command.Parameters.AddWithValue("timestamp", timestamp.ToUniversalTime());
			command.Parameters.AddWithValue("first", first);
			command.Parameters.AddWithValue("second", second);
			(await command.ExecuteNonQueryAsync()).ShouldBe(3);
		}
		await using var source = NpgsqlDataSource.Create(_fixture.ConnectionString);
		var query = Query(source);
		var all = await query.ReadAllAsync(GlobalStreamPosition.Start, 3, CancellationToken.None);
		all.Count.ShouldBe(3);
		all.Select(row => row.GlobalPosition).ShouldBe([first, second, third]);
		all.ShouldAllBe(row => row.Event.Timestamp == timestamp && row.Event.Timestamp.Offset == TimeSpan.Zero);
		all[0].Event.EventData.ShouldNotBeNull();
		all[0].Event.Metadata.ShouldBe(new byte[] { 1, 2 });
		all[1].Event.EventData.ShouldBeNull();
		all[1].Event.ArchivedAt.ShouldBe(timestamp);
		all[1].Event.Metadata.ShouldBeNull();
		all[2].Event.EventData.ShouldBeNull();
		all[2].Event.ArchivedAt.ShouldBeNull();
		var page = await query.ReadAllAsync(new GlobalStreamPosition(first, timestamp), 1, CancellationToken.None);
		page.Single().GlobalPosition.ShouldBe(second);
		var filtered = await query.ReadByEventTypeAsync("LiveOrErased", new GlobalStreamPosition(first, timestamp), 1, CancellationToken.None);
		filtered.Single().GlobalPosition.ShouldBe(third);
		(await query.GetHeadPositionAsync(CancellationToken.None)).ShouldBe(third);
		(await query.ReadAllAsync(new GlobalStreamPosition(third, timestamp), 1, CancellationToken.None)).ShouldBeEmpty();
	}

	private readonly PostgresEventStoreContainerFixture _fixture;

	public PostgresGlobalStreamPositionShould(PostgresEventStoreContainerFixture fixture) => _fixture = fixture;

	[MessageName("Test.PostgresGlobalStreamPosition.OrderPlaced")]
	private sealed record OrderPlaced(string AggregateId) : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata { get; init; }
	}

	[Fact]
	public async Task PreserveTenantIdentityAcrossBothGlobalQueryMethods()
	{
		_fixture.DockerAvailable.ShouldBeTrue();
		await _fixture.EnsureInitializedAsync();
		await _fixture.CleanupTableAsync();
		string[] tenants = ["Acme", "acme", "__untenanted__"];
		var sharedId = Guid.NewGuid().ToString("N");
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		for (var index = 0; index < tenants.Length; index++)
		{
			var originalId = sharedId + index;
			_ = await AppendAsync(Store(), originalId, -1);
			await using var command = new NpgsqlCommand(
				"UPDATE public.events SET tenant_id=@tenant, aggregate_id=@shared WHERE aggregate_id=@original", connection);
			_ = command.Parameters.AddWithValue("tenant", tenants[index]);
			_ = command.Parameters.AddWithValue("shared", sharedId);
			_ = command.Parameters.AddWithValue("original", originalId);
			(await command.ExecuteNonQueryAsync()).ShouldBe(1);
		}

		await using var dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
		var query = Query(dataSource);
		var all = await query.ReadAllAsync(GlobalStreamPosition.Start, 100, CancellationToken.None);
		all.Select(e => e.Event.TenantId).ShouldBe(tenants);
		all.Select(e => e.Event.AggregateId).Distinct().ShouldBe([sharedId]);
		var filtered = await query.ReadByEventTypeAsync(all[0].Event.EventType, GlobalStreamPosition.Start, 100, CancellationToken.None);
		filtered.Select(e => e.Event.TenantId).ShouldBe(tenants);
		filtered.Select(e => e.Event.EventId).ShouldBe(all.Select(e => e.Event.EventId));

		// A separate legacy projection exercises nullable provenance without weakening shipped DDL.
		await using var legacy = new NpgsqlCommand("""
			CREATE TABLE public.legacy_tenant_events AS
			SELECT position, event_id, aggregate_id, aggregate_type, event_type, event_data,
			       metadata, version, timestamp, archived_at,
			       NULLIF(tenant_id, '__untenanted__') AS tenant_id
			FROM public.events
			""", connection);
		_ = await legacy.ExecuteNonQueryAsync();
		try
		{
			var legacyQuery = new PostgresGlobalStreamQuery(dataSource, Options.Create(new PostgresEventSourcingOptions
			{
				EventStoreSchema = "public",
				EventStoreTable = "legacy_tenant_events",
			}));
			var legacyAll = await legacyQuery.ReadAllAsync(GlobalStreamPosition.Start, 100, CancellationToken.None);
			legacyAll.Select(e => e.Event.TenantId).ShouldBe(tenants);
			var legacyFiltered = await legacyQuery.ReadByEventTypeAsync(all[0].Event.EventType, GlobalStreamPosition.Start, 100, CancellationToken.None);
			legacyFiltered.Select(e => e.Event.TenantId).ShouldBe(tenants);
		}
		finally
		{
			await using var cleanup = new NpgsqlCommand("DROP TABLE public.legacy_tenant_events", connection);
			_ = await cleanup.ExecuteNonQueryAsync();
		}
	}

	private PostgresEventStore Store() =>
		new(_fixture.ConnectionString, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);

	private PostgresGlobalStreamQuery Query(NpgsqlDataSource dataSource) =>
		new(dataSource, Options.Create(new PostgresEventSourcingOptions
		{
			EventStoreSchema = "public",
			EventStoreTable = _fixture.TableName,
		}));

	private static async Task<long> AppendAsync(PostgresEventStore store, string aggregateId, long expectedVersion)
	{
		var result = await store.AppendAsync(
				aggregateId,
				AggregateType,
				new IDomainEvent[] { new OrderPlaced(aggregateId) },
				expectedVersion,
				CancellationToken.None)
			.ConfigureAwait(false);

		result.Success.ShouldBeTrue("the append must succeed for its position to mean anything");

		return result.FirstEventPosition.ShouldNotBeNull(
			"a successful append must report the global position it was allocated");
	}

	[Fact]
	public async Task ReadTheGlobalStreamInPositionOrderAcrossAggregates()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"global stream ordering is a data-loss boundary -- this real-PostgreSQL lock must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var store = Store();
		var first = "agg-" + Guid.NewGuid().ToString("N");
		var second = "agg-" + Guid.NewGuid().ToString("N");

		var p1 = await AppendAsync(store, first, -1).ConfigureAwait(false);
		var p2 = await AppendAsync(store, second, -1).ConfigureAwait(false);
		var p3 = await AppendAsync(store, first, 0).ConfigureAwait(false);

		// SAFETY -- the counter is global, not per stream: returning to the first aggregate yields the
		// highest position, not a value continuing that stream's own numbering.
		p2.ShouldBe(p1 + 1);
		p3.ShouldBe(p2 + 1);

		await using var dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
		// Reads are EXCLUSIVE of the cursor, so starting at p1 - 1 is what includes p1. The cursor is
		// the last DELIVERED position, never the next one to fetch.
		var events = await Query(dataSource)
			.ReadAllAsync(new GlobalStreamPosition(p1 - 1, DateTimeOffset.MinValue), 100, CancellationToken.None)
			.ConfigureAwait(false);

		// LIVENESS -- the query actually returns them. Everything above would still hold if the stream
		// were unreadable, which is the state this provider was in before it had a query at all.
		events.Count.ShouldBe(3, "the global stream must return every appended event");
		events.Select(static e => e.GlobalPosition).ShouldBe(new[] { p1, p2, p3 }, "in position order");

		// The row mapping is aliased rather than conventional, so assert a non-position column actually
		// arrived: a mis-aliased SELECT would still produce the right count and order.
		events[0].Event.AggregateType.ShouldBe(AggregateType, "the aliased columns must map onto StoredEvent");
		events[0].Event.EventData.ShouldNotBeNull();

		var head = await Query(dataSource).GetHeadPositionAsync(CancellationToken.None).ConfigureAwait(false);
		head.ShouldBe(p3, "the head is the highest committed position");
	}

	[Fact]
	public async Task NotBurnAPositionWhenAnAppendLosesAConcurrencyRace()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"global stream ordering is a data-loss boundary -- this real-PostgreSQL lock must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var store = Store();
		var contended = "agg-" + Guid.NewGuid().ToString("N");

		var seed = await AppendAsync(store, contended, -1).ConfigureAwait(false);

		// Two appends at the SAME expected version. Exactly one can win; the loser rolls back. Which one
		// wins is not deterministic, but the outcome asserted below is.
		var racers = await Task.WhenAll(
				Task.Run(() => store.AppendAsync(
					contended, AggregateType, new IDomainEvent[] { new OrderPlaced(contended) }, 0, CancellationToken.None).AsTask()),
				Task.Run(() => store.AppendAsync(
					contended, AggregateType, new IDomainEvent[] { new OrderPlaced(contended) }, 0, CancellationToken.None).AsTask()))
			.ConfigureAwait(false);

		// LIVENESS -- one of them committed. A store that failed both would satisfy the gapless assertion
		// below trivially.
		racers.Count(static r => r.Success).ShouldBe(1, "exactly one append may win a same-version race");

		var next = await AppendAsync(store, "agg-" + Guid.NewGuid().ToString("N"), -1).ConfigureAwait(false);

		// SAFETY -- the losing append consumed no position. Under BIGSERIAL the loser's nextval() would
		// be burned (sequence advancement is not transactional) and this would be seed + 3.
		next.ShouldBe(
			seed + 2,
			"an append that rolls back must not consume a global position -- the counter increment rolls " +
			"back with its transaction, unlike a sequence");
	}
}
