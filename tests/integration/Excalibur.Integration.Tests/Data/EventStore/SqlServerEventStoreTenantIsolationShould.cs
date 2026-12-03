// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.SqlServer.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Excalibur.EventSourcing.SqlServer;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Exercises tenant isolation against SQL Server, including case, trailing spaces and the
/// explicit untenanted partition. Each isolation control also verifies the owner's data remains usable.
/// </summary>
[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerEventStoreTenantIsolationShould
{
	private const string AggregateType = "Order";

	// A padded tenant can no longer be AUTHORED through the store (every tenant door refuses surrounding
	// whitespace), so the padded neighbor in the arms below is planted with the raw client. What they protect is
	// unchanged: SQL Server pads the shorter operand of '=', so the store's predicate for "T" matches a stored
	// "T " row unless its length term holds. Dropping that term turns each of these arms red.
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	[Trait("Pattern", "Regression")]
	public async Task NeverReadAnotherTenantThatDiffersOnlyByTrailingSpace(bool storedWithSpace, bool sentinel)
	{
		_fixture.DockerAvailable.ShouldBeTrue("Tenant isolation requires actual SQL comparison semantics.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		var tenant = sentinel ? TenantScope.UntenantedSentinel : "tenant-" + Guid.NewGuid().ToString("N");
		var unpadded = StoreFor(sentinel ? null : tenant);
		var stream = Guid.NewGuid().ToString("N");
		var written = await unpadded.AppendAsync(stream, AggregateType, [new OrderPlaced(stream, 0)], -1, CancellationToken.None)
			.ConfigureAwait(false);
		written.Outcome.ShouldBe(AppendOutcome.Committed);
		(await RetagStreamAsync(tenant, tenant + " ", stream).ConfigureAwait(false)).ShouldBe(1);

		if (storedWithSpace)
		{
			// Only the padded tenant holds the stream: the unpadded reader must see nothing.
			(await unpadded.LoadAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
		}
		else
		{
			// Both tenants hold the stream: the unpadded reader must see exactly its own event.
			var own = new OrderPlaced(stream, 0);
			(await unpadded.AppendAsync(stream, AggregateType, [own], -1, CancellationToken.None).ConfigureAwait(false))
				.Outcome.ShouldBe(AppendOutcome.Committed, "the padded neighbor's row is not this tenant's stream head");
			(await unpadded.LoadAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false))
				.ShouldHaveSingleItem().EventId.ShouldBe(own.EventId);
		}

		(await CountStreamAsync(tenant + " ", stream).ConfigureAwait(false)).ShouldBe(1, "the padded row is still stored, untouched");
		await Should.ThrowAsync<ArgumentException>(async () =>
			await StoreFor(tenant + " ").LoadAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task AppendAndRetryTheSameIdentityIndependentlyForTrailingSpaceTenants()
	{
		_fixture.DockerAvailable.ShouldBeTrue("Tenant uniqueness requires actual SQL keys.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		var tenant = "tenant-" + Guid.NewGuid().ToString("N");
		var first = StoreFor(tenant);
		var stream = Guid.NewGuid().ToString("N");
		var payload = new OrderPlaced(stream, 0);
		var a = await first.AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false);
		a.Outcome.ShouldBe(AppendOutcome.Committed);

		// The committed event now belongs to the padded neighbor: same stream, same version, same event id.
		(await RetagStreamAsync(tenant, tenant + " ", stream).ConfigureAwait(false)).ShouldBe(1);

		// Neither the version check nor the idempotent-retry lookup may match the neighbor's row.
		var b = await first.AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false);
		b.Outcome.ShouldBe(AppendOutcome.Committed);
		b.FirstEventPosition.ShouldNotBe(a.FirstEventPosition);
		var retry = await first.AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false);
		retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
		retry.FirstEventPosition.ShouldBe(b.FirstEventPosition);
		(await CountStreamAsync(tenant + " ", stream, "[Position] = @v", a.FirstEventPosition).ConfigureAwait(false))
			.ShouldBe(1, "the neighbor keeps its own row at its own position");
		(await CountStreamAsync(tenant, stream).ConfigureAwait(false)).ShouldBe(1);
		await Should.ThrowAsync<ArgumentException>(async () =>
			await StoreFor(tenant + " ").AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false))
			.ConfigureAwait(false);
	}

	private readonly SqlServerEventStoreContainerFixture _fixture;

	[Fact]
	[Trait("Pattern", "Regression")]
	public async Task EraseOnlyTheExactTenantAndKeepItsNeighborSnapshot()
	{
		_fixture.DockerAvailable.ShouldBeTrue();
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		var tenant = "tenant-" + Guid.NewGuid().ToString("N");
		var stream = Guid.NewGuid().ToString("N");
		var first = StoreFor(tenant);
		var payload = new OrderPlaced(stream, 0);

		// The padded neighbor's event and snapshot are written as the unpadded tenant and re-tagged raw; the
		// unpadded tenant then writes its own event and snapshot for the same stream.
		(await first.AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false))
			.Outcome.ShouldBe(AppendOutcome.Committed);
		(await RetagStreamAsync(tenant, tenant + " ", stream).ConfigureAwait(false)).ShouldBe(1);
		(await first.AppendAsync(stream, AggregateType, [payload], -1, CancellationToken.None).ConfigureAwait(false))
			.Outcome.ShouldBe(AppendOutcome.Committed);
		var snapshotsA = new SqlServerSnapshotStore(_fixture.CreateConnection,
			NullLogger<SqlServerSnapshotStore>.Instance, new FixedTenant(tenant));
		var snapshotId = Guid.NewGuid().ToString("N");
		await snapshotsA.SaveSnapshotAsync(new ConfiguredSnapshot(snapshotId, stream, AggregateType, 0,
			DateTimeOffset.UtcNow, new byte[] { 2 }, null, tenant), CancellationToken.None).ConfigureAwait(false);
		(await RawPaddedTenant.RetagAsync(_fixture.ConnectionString, SnapshotTable, tenant, tenant + " ", "[AggregateId] = @v", stream)
			.ConfigureAwait(false)).ShouldBe(1);
		(await snapshotsA.GetLatestSnapshotAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeNull("the neighbor's snapshot is not this tenant's");
		await snapshotsA.SaveSnapshotAsync(new ConfiguredSnapshot(snapshotId, stream, AggregateType, 0,
			DateTimeOffset.UtcNow, new byte[] { 1 }, null, tenant), CancellationToken.None).ConfigureAwait(false);
		(await snapshotsA.GetLatestSnapshotAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false))!
			.Data.ToArray().ShouldBe(new byte[] { 1 });
		(await RawPaddedTenant.CountAsync(_fixture.ConnectionString, SnapshotTable, tenant + " ", "[AggregateId] = @v AND [Data] = 0x02", stream)
			.ConfigureAwait(false)).ShouldBe(1, "saving as the unpadded tenant must insert, not overwrite the neighbor's snapshot");

		(await first.EraseEventsAsync(stream, AggregateType, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false)).ShouldBe(1);
		(await first.IsErasedAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
		(await CountStreamAsync(tenant + " ", stream, "[EventData] IS NOT NULL").ConfigureAwait(false))
			.ShouldBe(1, "the neighbor's event must keep its payload");
		(await CountStreamAsync(tenant, stream, "[EventData] IS NULL").ConfigureAwait(false)).ShouldBe(1);
		await snapshotsA.DeleteSnapshotsAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false);
		(await snapshotsA.GetLatestSnapshotAsync(stream, AggregateType, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		(await RawPaddedTenant.CountAsync(_fixture.ConnectionString, SnapshotTable, tenant + " ", "[AggregateId] = @v AND [Data] = 0x02", stream)
			.ConfigureAwait(false)).ShouldBe(1, "the neighbor's snapshot survives this tenant's delete");
		await Should.ThrowAsync<ArgumentException>(async () =>
			await StoreFor(tenant + " ").EraseEventsAsync(stream, AggregateType, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false))
			.ConfigureAwait(false);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	[Trait("Pattern", "Regression")]
	public async Task ScanOneTenantAtATimeWithoutMixingArchiveEligibility(bool firstIneligible)
	{
		_fixture.DockerAvailable.ShouldBeTrue();
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);
		var tenant = "tenant-" + Guid.NewGuid().ToString("N");
		var stream = Guid.NewGuid().ToString("N");
		var first = StoreFor(tenant);

		// The padded neighbor's event is written as the unpadded tenant and re-tagged raw.
		(await first.AppendAsync(stream, AggregateType,
			[new OrderPlaced(stream, 0) { OccurredAt = DateTimeOffset.UtcNow.AddDays(firstIneligible ? -30 : 0) }], -1, CancellationToken.None)
			.ConfigureAwait(false)).Success.ShouldBeTrue();
		(await RetagStreamAsync(tenant, tenant + " ", stream).ConfigureAwait(false)).ShouldBe(1);
		(await first.AppendAsync(stream, AggregateType,
			[new OrderPlaced(stream, 0) { OccurredAt = DateTimeOffset.UtcNow.AddDays(firstIneligible ? 0 : -30) }], -1, CancellationToken.None)
			.ConfigureAwait(false)).Success.ShouldBeTrue();
		var scanner = new SqlServerArchiveScanner(_fixture.CreateConnection, _fixture.SchemaName, _fixture.TableName);
		var policy = new ArchivePolicy { MaxAge = TimeSpan.FromDays(7) };
		var pageA = await scanner.ScanArchiveCandidatesAsync(policy, 1, null, CancellationToken.None).ConfigureAwait(false);
		if (firstIneligible) { pageA.Candidates.ShouldBeEmpty(); }
		else { pageA.Candidates.ShouldHaveSingleItem().Tenant.TenantId.ShouldBe(tenant); }
		pageA.Continuation.ShouldNotBeNull();
		var pageB = await scanner.ScanArchiveCandidatesAsync(policy, 1, pageA.Continuation, CancellationToken.None).ConfigureAwait(false);
		if (firstIneligible) { pageB.Candidates.ShouldHaveSingleItem().Tenant.TenantId.ShouldBe(tenant + " "); }
		else { pageB.Candidates.ShouldBeEmpty(); }
		pageB.Continuation.ShouldNotBeNull("the ineligible neighboring tenant was examined separately");
		var end = await scanner.ScanArchiveCandidatesAsync(policy, 1, pageB.Continuation, CancellationToken.None).ConfigureAwait(false);
		end.Continuation.ShouldBeNull();
	}

	private string EventTable => $"[{_fixture.SchemaName}].[{_fixture.TableName}]";

	private const string SnapshotTable = "[dbo].[EventStoreSnapshots]";

	// The stream id is a test-generated GUID, so it is inlined; the tenant values are always parameters.
	private Task<int> RetagStreamAsync(string from, string to, string stream) =>
		RawPaddedTenant.RetagAsync(_fixture.ConnectionString, EventTable, from, to, $"[AggregateId] = N'{stream}'");

	private Task<int> CountStreamAsync(string tenant, string stream, string? and = null, object? andValue = null) =>
		RawPaddedTenant.CountAsync(_fixture.ConnectionString, EventTable, tenant,
			$"[AggregateId] = N'{stream}'" + (and is null ? string.Empty : $" AND {and}"), andValue);

	public SqlServerEventStoreTenantIsolationShould(SqlServerEventStoreContainerFixture fixture) => _fixture = fixture;

	private sealed class FixedTenant(string? tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => TenantId is not null;
	}

	private SqlServerEventStore StoreFor(string? tenantId, string? table = null) =>
		new(
			() => _fixture.CreateConnection(),
			NullLogger<SqlServerEventStore>.Instance,
			schema: _fixture.SchemaName,
			table: table ?? _fixture.TableName,
			tenantContext: tenantId is null ? UntenantedTestTenantContext.Instance : (ITenantContext)new FixedTenant(tenantId));

[MessageName("Test.SqlServerEventStoreTenantIsolation.OrderPlaced")]
private sealed record OrderPlaced(string AggregateId, long Version) : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	[Trait("Pattern", "Integration")]
	public async Task UseResolvedLocationForBothAppendsAndGlobalReads(bool useAdvancedSource, bool ownedPrimary)
	{
		_fixture.DockerAvailable.ShouldBeTrue();
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);
		var services = new ServiceCollection();
		services.AddLogging();
		var outerFactoryCalls = 0;
		new ExcaliburEventSourcingBuilder(services).UseSqlServer(builder =>
		{
			if (useAdvancedSource)
			{
				Func<Microsoft.Data.SqlClient.SqlConnection> CreateFactory(IServiceProvider _)
				{
					Interlocked.Increment(ref outerFactoryCalls).ShouldBe(1,
						"the outer source factory must be resolved only once for writes, snapshots and global reads");
					return () => _fixture.CreateConnection();
				}
				if (ownedPrimary)
				{
					builder.OwnedPrimaryConnectionFactory(CreateFactory);
				}
				else
				{
					builder.ConnectionFactory(CreateFactory);
				}
			}
			else
			{
				builder.ConnectionString(_fixture.ConnectionString);
			}
			builder
			.EventStoreSchema("unused_builder_schema")
			.EventStoreTable("unused_builder_table")
			.SnapshotStoreSchema("unused_snapshot_schema")
			.SnapshotStoreTable("unused_snapshot_table");
		});
		services.PostConfigure<SqlServerEventSourcingOptions>(options =>
		{
			options.EventStoreSchema = _fixture.SchemaName;
			options.EventStoreTable = _fixture.TableName;
			options.SnapshotStoreSchema = _fixture.SchemaName;
			options.SnapshotStoreTable = "EventStoreSnapshots";
		});
		await using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var eventId = Guid.NewGuid().ToString("N");
		var aggregateId = "configured-" + eventId;
		(await store.AppendAsync(aggregateId, AggregateType,
			[new OrderPlaced(aggregateId, 0) { EventId = eventId }], -1, CancellationToken.None)
			.ConfigureAwait(false)).Success.ShouldBeTrue();
		var loaded = await store.LoadAsync(aggregateId, AggregateType, CancellationToken.None).ConfigureAwait(false);
		loaded.Single().EventId.ShouldBe(eventId);
		var capability = store.GetService(typeof(IEventStoreAuthoritativeReader));
		if (!useAdvancedSource || ownedPrimary)
		{
			var reader = capability.ShouldBeAssignableTo<IEventStoreAuthoritativeReader>();
			var state = await reader.ReadCurrentAsync(KeyedTenantPartition.FromStoredValue(loaded.Single().TenantId!),
				aggregateId, AggregateType, eventId, 0, CancellationToken.None).ConfigureAwait(false);
			state.ShouldNotBeNull();
			state.EventId.ShouldBe(eventId);
		}
		else
		{
			capability.ShouldBeNull("an ordinary custom factory has not transferred independent connection ownership");
		}
		var query = provider.GetRequiredService<IGlobalStreamQuery>();
		var global = await query.ReadAllAsync(GlobalStreamPosition.Start, 100, CancellationToken.None).ConfigureAwait(false);
		global.ShouldContain(e => e.Event.EventId == eventId && e.Event.AggregateId == aggregateId);
		var snapshots = provider.GetRequiredKeyedService<ISnapshotStore>("default");
		var snapshot = new ConfiguredSnapshot(Guid.NewGuid().ToString("N"), aggregateId, AggregateType,
			0, DateTimeOffset.UtcNow, new byte[] { 1, 2, 3 }, null, null);
		await snapshots.SaveSnapshotAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
		var restored = await snapshots.GetLatestSnapshotAsync(aggregateId, AggregateType, CancellationToken.None).ConfigureAwait(false);
		restored.ShouldNotBeNull();
		restored.SnapshotId.ShouldBe(snapshot.SnapshotId);
		restored.Data.ToArray().ShouldBe(snapshot.Data.ToArray());
		outerFactoryCalls.ShouldBe(useAdvancedSource ? 1 : 0);
	}

	[Fact]
	public async Task PreserveTenantProvenanceAcrossAggregateLoadOverloads()
	{
		_fixture.DockerAvailable.ShouldBeTrue("tenant provenance requires a real provider test");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);
		var aggregateId = "provenance-" + Guid.NewGuid().ToString("N");
		var originals = new Dictionary<string, OrderPlaced[]>(StringComparer.Ordinal);
		foreach (var tenantId in new string?[] { "Acme", "acme", null })
		{
			var tenant = tenantId ?? KeyedTenantPartition.Untenanted.TenantId;
			var events = new[] { new OrderPlaced(aggregateId, 0), new OrderPlaced(aggregateId, 1) };
			originals.Add(tenant, events);
			var store = StoreFor(tenantId);
			(await store.AppendAsync(aggregateId, AggregateType, events, -1, CancellationToken.None))
				.Success.ShouldBeTrue();
			(await store.TombstoneArchivedEventsUpToVersionAsync(
				KeyedTenantPartition.FromStoredValue(tenant), aggregateId, AggregateType, 0, CancellationToken.None))
				.ShouldBe(1);
		}

		foreach (var tenantId in new string?[] { "Acme", "acme", null })
		{
			var tenant = tenantId ?? KeyedTenantPartition.Untenanted.TenantId;
			var store = StoreFor(tenantId);
			var all = await store.LoadAsync(aggregateId, AggregateType, CancellationToken.None);
			all.Select(e => e.TenantId).ShouldBe(new[] { tenant, tenant });
			all.Select(e => e.EventId).ShouldBe(originals[tenant].Select(e => e.EventId));
			all.Select(e => e.Version).ShouldBe(new long[] { 0, 1 });
			all[0].EventData.ShouldBeNull();
			all[0].ArchivedAt.ShouldNotBeNull();
			all[0].GlobalPosition!.Value.ShouldBeGreaterThan(0);

			var suffix = await store.LoadAsync(aggregateId, AggregateType, 0, CancellationToken.None);
			suffix.Count.ShouldBe(1);
			suffix[0].TenantId.ShouldBe(tenant);
			suffix[0].EventId.ShouldBe(originals[tenant][1].EventId);
			suffix[0].Version.ShouldBe(1);
		}

		// Exercise legacy nullable tenant storage without weakening the shipped table.
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		await using var copy = new Microsoft.Data.SqlClient.SqlCommand("""
			SELECT EventId, AggregateId, AggregateType, EventType, EventData, Metadata,
			       Version, Timestamp, Position, ArchivedAt,
			       NULLIF(TenantId, '__untenanted__') AS TenantId
			INTO dbo.LegacyAggregateTenantEvents FROM dbo.EventStoreEvents
			""", connection);
		_ = await copy.ExecuteNonQueryAsync();
		try
		{
			var legacyStore = StoreFor(null, "LegacyAggregateTenantEvents");
			var all = await legacyStore.LoadAsync(aggregateId, AggregateType, CancellationToken.None);
			all.Select(e => e.TenantId).ShouldBe(new[]
			{
				KeyedTenantPartition.Untenanted.TenantId, KeyedTenantPartition.Untenanted.TenantId,
			});
			all.Select(e => e.EventId).ShouldBe(originals[KeyedTenantPartition.Untenanted.TenantId].Select(e => e.EventId));
			all[0].EventData.ShouldBeNull();
			all[0].ArchivedAt.ShouldNotBeNull();
			var suffix = await legacyStore.LoadAsync(aggregateId, AggregateType, 0, CancellationToken.None);
			suffix.Count.ShouldBe(1);
			suffix[0].TenantId.ShouldBe(KeyedTenantPartition.Untenanted.TenantId);
			suffix[0].EventId.ShouldBe(originals[KeyedTenantPartition.Untenanted.TenantId][1].EventId);
			suffix[0].Version.ShouldBe(1);
		}
		finally
		{
			await using var cleanup = new Microsoft.Data.SqlClient.SqlCommand("DROP TABLE dbo.LegacyAggregateTenantEvents", connection);
			_ = await cleanup.ExecuteNonQueryAsync();
		}
	}

	[Fact]
	public async Task ScopeEveryStreamToItsTenant_OneTenantNeverSeesAnother()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"cross-tenant isolation is a security boundary — this real-SQL Server lock must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var aggId = "agg-" + Guid.NewGuid().ToString("N");
		var tenantA = StoreFor("tenant-A");
		var tenantB = StoreFor("tenant-B");

		// Tenant A writes a 2-event stream.
		_ = await tenantA.AppendAsync(
			aggId, AggregateType,
			new IDomainEvent[] { new OrderPlaced(aggId, 0), new OrderPlaced(aggId, 1) },
			-1, CancellationToken.None).ConfigureAwait(false);

		// SAFETY — tenant B cannot LOAD tenant A's events.
		(await tenantB.LoadAsync(aggId, AggregateType, -1, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeEmpty("tenant B must not load tenant A's event stream (row-level TenantId scoping)");

		// SAFETY — tenant B sees no ERASURE state for tenant A's aggregate.
		(await tenantB.IsErasedAsync(aggId, AggregateType, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("tenant B must not observe tenant A's aggregate erasure state");

		// LIVENESS — tenant A still sees exactly its own 2 events (reads scoped to the writing tenant).
		(await tenantA.LoadAsync(aggId, AggregateType, -1, CancellationToken.None).ConfigureAwait(false))
			.Count.ShouldBe(2, "tenant A sees exactly its own 2 events (its own tenant-scoped stream)");
	}

	[Fact]
	public async Task RoundTripUnscoped_WhenNoTenantContext_WithNoTenantPredicate()
	{
		// LIVENESS (non-MT / AC-K1.1) — a store with NO tenant context is the genuine non-multi-tenant path:
		// it must round-trip append→load and not throw. Under the keyed migration the None scope no longer emits an
		// empty predicate: it binds the reserved __untenanted__ sentinel, so this store reaches exactly the
		// the column on INSERT nor the predicate on SELECT).
		_fixture.DockerAvailable.ShouldBeTrue(
			"the non-multi-tenant round-trip is the keystone's fail-open path — this real lock must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var aggId = "agg-" + Guid.NewGuid().ToString("N");
		var nonTenant = StoreFor(null);

		_ = await nonTenant.AppendAsync(
			aggId, AggregateType,
			new IDomainEvent[] { new OrderPlaced(aggId, 0), new OrderPlaced(aggId, 1) },
			-1, CancellationToken.None).ConfigureAwait(false);

		(await nonTenant.LoadAsync(aggId, AggregateType, -1, CancellationToken.None).ConfigureAwait(false))
			.Count.ShouldBe(2, "the non-multi-tenant store round-trips its own events via the untenanted partition");
	}

	[Fact]
	public async Task NotDiscloseATenantsEvents_ToAnUnscopedReader()
	{
		// SAFETY (18c3el read-leak). The event-read fixes shipped without a non-vacuous SAFETY lock — the
		// existing arms are scoped-vs-scoped + unscoped-LIVENESS only, neither proving an unscoped read does not
		// DISCLOSE a tenant's events. RED against the pre-fix empty predicate; GREEN once the unscoped branch is
		// bounded to the untenanted partition (the __untenanted__ sentinel). Property-based: asserts the disclosure.
		_fixture.DockerAvailable.ShouldBeTrue(
			"cross-tenant read disclosure is a security boundary — this real-SQL-Server lock must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var aggId = "agg-" + Guid.NewGuid().ToString("N");

		_ = await StoreFor("tenant-B").AppendAsync(
			aggId, AggregateType,
			new IDomainEvent[] { new OrderPlaced(aggId, 0), new OrderPlaced(aggId, 1) },
			-1, CancellationToken.None).ConfigureAwait(false);

		(await StoreFor(null).LoadAsync(aggId, AggregateType, -1, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeEmpty(
				"an unscoped reader must not receive a tenant's events — the untenanted partition "
				+ "(the __untenanted__ sentinel, onto which COALESCE folds legacy NULL rows) excludes tenant-scoped rows; the empty-branch predicate disclosed every "
				+ "tenant's events to an unscoped host");
	}
	private sealed record ConfiguredSnapshot(string SnapshotId, string AggregateId, string AggregateType,
		long Version, DateTimeOffset CreatedAt, ReadOnlyMemory<byte> Data,
		IDictionary<string, object>? Metadata, string? TenantId) : ISnapshot;

}
