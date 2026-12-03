// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Migration;

using MigrationOptions = Excalibur.EventSourcing.Migration.MigrationOptions;
using Excalibur.EventSourcing.SqlServer;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Event-stream migration against a REAL SQL Server, which keeps event identifiers unique across streams
/// and enforces the expected version in the database: a copy within one store is accepted because each
/// copied event has its own identifier, and an interrupted copy is completed by running the plan again.
/// </summary>
[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerEventStreamMigrationShould(SqlServerEventStoreContainerFixture fixture)
	: IClassFixture<SqlServerEventStoreContainerFixture>
{
	private const string AggregateType = "MigrationTest";

	[Fact]
	public async Task CopyAStreamWithinOneStoreAndCompleteAnInterruptedCopyOnTheNextRun()
	{
		var ct = TestContext.Current.CancellationToken;
		await fixture.EnsureInitializedAsync();
		var store = new SqlServerEventStore(
			fixture.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var sourceId = "src-" + Guid.NewGuid().ToString("N");
		var targetId = "dst-" + Guid.NewGuid().ToString("N");
		var seeded = await store.AppendAsync(
			sourceId,
			AggregateType,
			Enumerable.Range(0, 6).Select(i => new EventData(
				Guid.NewGuid().ToString(), "Test.Migrated", DateTimeOffset.UtcNow, new byte[] { 1, (byte)i }, new byte[] { 2, (byte)i })),
			-1,
			ct);
		seeded.Success.ShouldBeTrue(seeded.ErrorMessage);
		var plan = new MigrationPlan(AggregateType, sourceId, targetId);

		// The third append is lost before it reaches the database: two batches are in, one is not.
		var interrupted = await new EventBatchMigrator(new FailingOnAppend(store, 3), NullLogger<EventBatchMigrator>.Instance)
			.MigrateAsync(plan, new MigrationOptions { BatchSize = 2 }, ct);

		interrupted.Outcome.ShouldBe(MigrationPlanOutcome.Unknown);
		interrupted.EventsAppended.ShouldBe(4);
		(await store.LoadAsync(targetId, AggregateType, ct)).Count.ShouldBe(4);

		var resumed = await new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance)
			.MigrateAsync(plan, new MigrationOptions { BatchSize = 4 }, ct);

		resumed.Outcome.ShouldBe(MigrationPlanOutcome.Completed, resumed.Error);
		resumed.EventsAlreadyInTarget.ShouldBe(4);
		resumed.EventsAppended.ShouldBe(2);

		var source = await store.LoadAsync(sourceId, AggregateType, ct);
		var target = await store.LoadAsync(targetId, AggregateType, ct);
		target.Count.ShouldBe(6);
		for (var i = 0; i < 6; i++)
		{
			target[i].Version.ShouldBe(source[i].Version);
			target[i].EventType.ShouldBe(source[i].EventType);
			target[i].EventData.ShouldBe(source[i].EventData);
			target[i].Metadata.ShouldBe(source[i].Metadata);
			target[i].EventId.ShouldNotBe(source[i].EventId);
			target[i].EventId.ShouldMatch("^[0-9a-f]{64}$");
		}

		var again = await new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance)
			.MigrateAsync(plan, new MigrationOptions(), ct);
		again.Outcome.ShouldBe(MigrationPlanOutcome.Completed, again.Error);
		again.EventsAppended.ShouldBe(0);
		again.EventsAlreadyInTarget.ShouldBe(6);
	}

	private sealed class FailingOnAppend(IEventStore inner, int failingCall) : IEventStore
	{
		private int _calls;

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
			string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken);

		public ValueTask<AppendResult> AppendAsync(
			string aggregateId, string aggregateType, IEnumerable<EventData> events, long expectedVersion,
			CancellationToken cancellationToken) =>
			++_calls == failingCall
				? throw new IOException("the connection was lost")
				: inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken);
	}
}
