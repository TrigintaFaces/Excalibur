// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.MongoDB;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Shouldly;

using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Real-infrastructure atomicity lock for <see cref="MongoDbEventStore"/>'s batch append (ccn3qt): all-or-nothing
/// persistence, contiguous version order, and a contiguous sequence block reserved by a single
/// <c>Inc(count)</c> that anchors each batch's identity. The store reports no global position.
/// </summary>
[Collection(MongoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "MongoDb")]
[Trait("Component", "EventStore")]
public sealed class MongoDbEventStoreBatchAppendAtomicityShould : IClassFixture<MongoDbEventStoreContainerFixture>
{
	private const string AggregateType = "BatchAppendAtomicityAggregate";
	private readonly MongoDbEventStoreContainerFixture _fixture;

	public MongoDbEventStoreBatchAppendAtomicityShould(MongoDbEventStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	private MongoDbEventStore CreateStore()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"MongoDB EventStore batch-append atomicity runs against real infrastructure and is never skipped.");
		var options = Options.Create(new MongoDbEventStoreOptions
		{
			ConnectionString = _fixture.ConnectionString,
			DatabaseName = _fixture.DatabaseName,
		});
		return new MongoDbEventStore(options, NullLogger<MongoDbEventStore>.Instance, UntenantedContext.Instance);
	}

	private static List<TestDomainEvent> NewBatch(string aggregateId, int count) =>
		[.. Enumerable.Range(0, count).Select(_ => new TestDomainEvent
		{
			AggregateId = aggregateId,
			OccurredAt = DateTimeOffset.UtcNow,
			Data = $"data-{Guid.NewGuid():N}",
		})];

	[Fact]
	public async Task Persist_the_whole_batch_atomically_in_contiguous_version_order()
	{
		var store = CreateStore();
		var aggregateId = $"agg-{Guid.NewGuid():N}";

		var first = await store.AppendAsync(aggregateId, AggregateType, NewBatch(aggregateId, 5), expectedVersion: -1, CancellationToken.None);
		first.Success.ShouldBeTrue();

		var loaded = await store.LoadAsync(aggregateId, AggregateType, CancellationToken.None);
		loaded.Count.ShouldBe(5, "a multi-event batch append must be all-or-nothing");
		loaded.Select(e => e.Version).ShouldBe(Enumerable.Range(0, 5).Select(i => (long)i),
			"the batch must load in contiguous ascending version order");

		var aggregateB = $"agg-{Guid.NewGuid():N}";
		var second = await store.AppendAsync(aggregateB, AggregateType, NewBatch(aggregateB, 3), expectedVersion: -1, CancellationToken.None);
		second.Success.ShouldBeTrue();
		// The store reports no global position: its block is reserved before the write, so it is not a
		// commit-ordered prefix. The block still anchors each batch's identity, so it is read from storage.
		first.FirstEventPosition.ShouldBeNull("this store offers no global order to report");
		second.FirstEventPosition.ShouldBeNull("this store offers no global order to report");
		loaded.ShouldAllBe(e => e.GlobalPosition == null, "read-back must tell the same story as the append");

		var firstAnchors = await ReadBatchAnchorsAsync(loaded.Select(e => e.EventId));
		var secondLoaded = await store.LoadAsync(aggregateB, AggregateType, CancellationToken.None);
		var secondAnchors = await ReadBatchAnchorsAsync(secondLoaded.Select(e => e.EventId));
		firstAnchors.Select(a => a.Sequence).ShouldBe(
			Enumerable.Range(0, 5).Select(i => firstAnchors[0].BatchFirst + i),
			"one batch occupies one contiguous block, assigned in version order");
		secondAnchors[0].BatchFirst.ShouldBe(firstAnchors[0].BatchFirst + 5,
			"the sequence must advance by exactly the prior batch's event count (single Inc block reservation)");
	}

	private async Task<List<(long Sequence, long BatchFirst)>> ReadBatchAnchorsAsync(IEnumerable<string> eventIds)
	{
		var collection = new MongoClient(_fixture.ConnectionString).GetDatabase(_fixture.DatabaseName)
			.GetCollection<BsonDocument>("event_store_events");
		var rows = await collection.Find(Builders<BsonDocument>.Filter.In("eventId", eventIds))
			.Sort(Builders<BsonDocument>.Sort.Ascending("globalSequence")).ToListAsync();
		return [.. rows.Select(r => (r["globalSequence"].ToInt64(), r["batchFirstGlobalSequence"].ToInt64()))];
	}

	[Fact]
	public async Task Append_all_or_nothing_under_concurrent_contention()
	{
		var store = CreateStore();
		const int aggregates = 8;
		const int perBatch = 4;

		var ids = Enumerable.Range(0, aggregates).Select(_ => $"agg-{Guid.NewGuid():N}").ToArray();

		var results = await Task.WhenAll(ids
			.Select(id => Task.Run(() =>
				store.AppendAsync(id, AggregateType, NewBatch(id, perBatch), expectedVersion: -1, CancellationToken.None).AsTask())))
			.ConfigureAwait(false);

		for (var i = 0; i < ids.Length; i++)
		{
			var loaded = await store.LoadAsync(ids[i], AggregateType, CancellationToken.None);
			if (results[i].Success)
			{
				loaded.Count.ShouldBe(perBatch, "a successful concurrent append must persist its WHOLE batch (no torn prefix)");
			}
			else
			{
				loaded.Count.ShouldBe(0, "a failed concurrent append must persist NOTHING (all-or-nothing)");
			}
		}

		results.ShouldAllBe(r => r.FirstEventPosition == null && r.LastEventPosition == null,
			"this store reports no global position on any append");
		var committedAnchors = new List<long>();
		for (var i = 0; i < ids.Length; i++)
		{
			if (results[i].Success)
			{
				var loaded = await store.LoadAsync(ids[i], AggregateType, CancellationToken.None);
				committedAnchors.Add((await ReadBatchAnchorsAsync(loaded.Select(e => e.EventId)))[0].BatchFirst);
			}
		}

		committedAnchors.ShouldNotBeEmpty("at least one concurrent append must commit");
		committedAnchors.Distinct().Count().ShouldBe(
			committedAnchors.Count,
			"committed concurrent batches must each reserve a distinct sequence block");
	}

	[Fact]
	public async Task Reject_a_second_concurrent_append_to_the_same_aggregate_version()
	{
		var store = CreateStore();
		var aggregateId = $"agg-{Guid.NewGuid():N}";
		_ = await store.AppendAsync(aggregateId, AggregateType, NewBatch(aggregateId, 1), expectedVersion: -1, CancellationToken.None);

		async Task<bool> TryAppend()
		{
			try
			{
				var r = await store.AppendAsync(aggregateId, AggregateType, NewBatch(aggregateId, 1), expectedVersion: 0, CancellationToken.None);
				return r.Success;
			}
			catch (ConcurrencyException)
			{
				return false;
			}
		}

		var results = await Task.WhenAll(TryAppend(), TryAppend()).ConfigureAwait(false);
		results.Count(ok => ok).ShouldBe(1, "optimistic concurrency must admit exactly one of two racers at the same version");
	}
}
