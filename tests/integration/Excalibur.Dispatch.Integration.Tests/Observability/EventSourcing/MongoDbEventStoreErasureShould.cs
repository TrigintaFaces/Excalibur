// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.Dispatch.Integration.Tests.Observability.EventSourcing;

/// <summary>
/// Erasure arms for the MongoDB event store, against a real replica-set MongoDB.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS FILE DID NOT EXIST, which is the reason the defect it covers shipped. Oracle, PostgreSQL and
/// SQL Server each had an erasure integration arm. MongoDB had none -- and MongoDB was the one provider
/// whose erase was not atomic, because it is the only one that cannot express the erase as a single
/// statement. The provider with no arm was the provider with the defect, which is the shape to expect
/// rather than to be surprised by.
/// </para>
/// <para>
/// WHAT THE DEFECT WAS. <c>EraseEventsAsync</c> used <c>UpdateManyAsync</c> with no session:
/// multi-document, non-transactional, applied per document. An erase interrupted part-way therefore left
/// some events tombstoned and others carrying payloads -- and <c>IsErasedAsync</c> answers EXISTENTIALLY,
/// reporting the stream erased when ANY event carries the marker. So a partly-erased stream reported
/// itself FULLY ERASED while the survivors still held personal data, a globally-ordered projection went
/// on folding them, the erasure completed, and a certificate could be signed over it.
/// </para>
/// <para>
/// WHAT THESE ARMS DO AND DO NOT ESTABLISH, stated because the distinction is the honest part. The first
/// arm asserts the property a half-erase violates -- that NO event in the stream carries a payload
/// afterwards, a universal over the stream rather than the existential the store itself asks. It is RED
/// against an erase that misses any event. It does NOT prove atomicity: that needs an interrupted erase,
/// and an interruption cannot be induced deterministically from outside the driver. The transaction is
/// what makes the partial state unreachable; these arms prove the transaction did not break the erase,
/// and that the end state is total.
/// </para>
/// <para>
/// NON-SKIPPED on purpose. A skip-gated compliance arm passes by not running, which is the gap that lets
/// this class of defect ship.
/// </para>
/// </remarks>
[Collection("EventStore Telemetry Tests")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Component", "Platform")]
[Trait("Database", "MongoDB")]
public sealed class MongoDbEventStoreErasureShould
	: IClassFixture<MongoDbEventStoreTelemetryTestFixture>, IAsyncLifetime
{
	private const string AggregateType = "ErasureTestAggregate";

	private readonly MongoDbEventStoreTelemetryTestFixture _fixture;

	public MongoDbEventStoreErasureShould(MongoDbEventStoreTelemetryTestFixture fixture) =>
		_fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		if (_fixture.IsInitialized)
		{
			await _fixture.CleanupCollectionAsync().ConfigureAwait(false);
		}
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	[Fact]
	public async Task LeaveNoEventCarryingAPayloadForTheErasedAggregateOnRealMongo()
	{
		_fixture.IsInitialized.ShouldBeTrue(
			"this arm must run against real MongoDB. A skip-gated compliance arm passes by not running, "
			+ "which is how the defect it covers reached a published package.");

		var store = _fixture.CreateEventStore();
		var aggregateId = Guid.NewGuid().ToString();

		// SEVEN events, not one. A single-event stream is erased by a single-document update even on the
		// pre-fix code, so it is the one shape where the fixed and the broken implementation agree.
		var events = Enumerable.Range(0, 7)
			.Select(i => (IDomainEvent)new ErasureProbeEvent { Detail = $"personal-data-{i}" })
			.ToList();

		_ = await store.AppendAsync(aggregateId, AggregateType, events, -1, CancellationToken.None)
			.ConfigureAwait(false);

		(await CountPayloadBearingAsync(aggregateId).ConfigureAwait(false)).ShouldBe(
			7,
			"the arrangement must actually hold seven payload-bearing events, or the assertion below is "
			+ "satisfied by an empty stream and proves nothing.");

		var erased = await store.EraseEventsAsync(
			aggregateId, AggregateType, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);

		erased.ShouldBe(7, "every one of the seven events must be reported erased.");

		(await CountPayloadBearingAsync(aggregateId).ConfigureAwait(false)).ShouldBe(
			0,
			"NO event in the stream may still carry a payload. This is a universal over the stream, "
			+ "deliberately stronger than the existential predicate the store itself asks: a stream with "
			+ "even one surviving payload still reports itself erased, while a globally-ordered projection "
			+ "goes on folding the data that survived.");

		(await store.IsErasedAsync(aggregateId, AggregateType, CancellationToken.None)
			.ConfigureAwait(false))
			.ShouldBeTrue("the store must also report the stream erased.");
	}

	[Fact]
	public async Task StillEraseAMultiEventStreamAtAll()
	{
		// THE LIVENESS HALF, and it is not ceremony. The fix wraps the erase in a session transaction, and
		// a transaction is the kind of change that fails CLOSED: a misused session, or a deployment with
		// no replica set, throws rather than under-erasing. Without this arm the assertion above is
		// satisfied by an erase that always throws, because a throwing erase leaves behind no
		// payload-bearing event that it was ever asked about.
		_fixture.IsInitialized.ShouldBeTrue("this arm must run against real MongoDB.");

		var store = _fixture.CreateEventStore();
		var aggregateId = Guid.NewGuid().ToString();

		var events = Enumerable.Range(0, 3)
			.Select(i => (IDomainEvent)new ErasureProbeEvent { Detail = $"d{i}" })
			.ToList();

		_ = await store.AppendAsync(aggregateId, AggregateType, events, -1, CancellationToken.None)
			.ConfigureAwait(false);

		// Awaited directly on purpose: a throw from the session fails this arm with the real exception,
		// which is a more useful report than a wrapped assertion message.
		var erased = await store.EraseEventsAsync(
			aggregateId, AggregateType, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);

		erased.ShouldBe(
			3,
			"the erase must COMPLETE, not merely refuse to leave data behind. A session-scoped erase that "
			+ "throws, or one that silently erases nothing, would satisfy every safety assertion in this "
			+ "file while doing no work.");
	}

	[Fact]
	public async Task StampEveryTombstoneWithTheRequestThatErasedIt()
	{
		// ATTRIBUTION. The three relational stores each write the erasure request id into the tombstone's
		// metadata; this store set it to null, so a MongoDB tombstone could not be traced to the request
		// that produced it -- and an erasure a controller cannot attribute is not evidence they can hand
		// an auditor. This arm is RED against a null metadata stamp.
		_fixture.IsInitialized.ShouldBeTrue("this arm must run against real MongoDB.");

		var store = _fixture.CreateEventStore();
		var aggregateId = Guid.NewGuid().ToString();
		var requestId = Guid.NewGuid();

		_ = await store.AppendAsync(
			aggregateId,
			AggregateType,
			new List<IDomainEvent> { new ErasureProbeEvent { Detail = "attributed" } },
			-1,
			CancellationToken.None).ConfigureAwait(false);

		_ = await store.EraseEventsAsync(aggregateId, AggregateType, requestId, CancellationToken.None)
			.ConfigureAwait(false);

		var stamps = await ReadTombstoneMetadataAsync(aggregateId).ConfigureAwait(false);

		stamps.Count.ShouldBe(
			1,
			"the arrangement must produce exactly one tombstone, or the assertion below is satisfied by "
			+ "an empty set and proves nothing.");

		stamps[0].ShouldContain(
			requestId.ToString(),
			Case.Sensitive,
			"the tombstone must name the erasure request that created it, the same way every relational "
			+ "store does. A null stamp leaves the erasure unattributable.");
	}

	[Fact]
	public async Task ReportNotErasedForAStreamNobodyErased()
	{
		// The existential predicate's OTHER side. IsErasedAsync answers true when ANY event carries the
		// marker; this pins that it answers false when none does, so the predicate is not trivially true.
		_fixture.IsInitialized.ShouldBeTrue("this arm must run against real MongoDB.");

		var store = _fixture.CreateEventStore();
		var aggregateId = Guid.NewGuid().ToString();

		_ = await store.AppendAsync(
			aggregateId,
			AggregateType,
			new List<IDomainEvent> { new ErasureProbeEvent { Detail = "retained" } },
			-1,
			CancellationToken.None).ConfigureAwait(false);

		(await store.IsErasedAsync(aggregateId, AggregateType, CancellationToken.None)
			.ConfigureAwait(false))
			.ShouldBeFalse("a stream nobody erased must not report itself erased.");
	}

	/// <summary>
	/// Counts the events of the stream that still carry a payload, read straight from MongoDB rather than
	/// through the store, so the assertion does not depend on the code path it is checking.
	/// </summary>
	private async Task<long> CountPayloadBearingAsync(string aggregateId)
	{
		// The fixture's OWN database name, not the one in the connection string. The connection string
		// carries none, so deriving it there silently yields a different, empty database -- and an empty
		// database answers zero to every question, which is exactly what the assertion about surviving
		// payloads wants to hear. The arrangement control in the first arm is what caught that.
		var collection = new MongoClient(_fixture.ConnectionString)
			.GetDatabase(_fixture.DatabaseName)
			.GetCollection<BsonDocument>(_fixture.CollectionName);

		var filter = Builders<BsonDocument>.Filter.And(
			Builders<BsonDocument>.Filter.Regex("streamId", new BsonRegularExpression(aggregateId)),
			Builders<BsonDocument>.Filter.Ne<BsonValue>("payload", BsonNull.Value));

		return await collection.CountDocumentsAsync(filter).ConfigureAwait(false);
	}

	/// <summary>
	/// Reads the metadata stamp of each tombstoned event in the stream, decoded as UTF-8 text.
	/// </summary>
	private async Task<List<string>> ReadTombstoneMetadataAsync(string aggregateId)
	{
		var collection = new MongoClient(_fixture.ConnectionString)
			.GetDatabase(_fixture.DatabaseName)
			.GetCollection<BsonDocument>(_fixture.CollectionName);

		var filter = Builders<BsonDocument>.Filter.And(
			Builders<BsonDocument>.Filter.Regex("streamId", new BsonRegularExpression(aggregateId)),
			Builders<BsonDocument>.Filter.Eq("eventType", ErasedEventMarker.EventType));

		var documents = await collection.Find(filter).ToListAsync().ConfigureAwait(false);

		return documents
			.Select(d => d.TryGetValue("metadata", out var raw) && raw is BsonBinaryData binary
				? System.Text.Encoding.UTF8.GetString(binary.Bytes)
				: string.Empty)
			.ToList();
	}

	[MessageName("Test.MongoDbEventStoreErasure.ErasureProbe")]
	private sealed record ErasureProbeEvent : DomainEvent
	{
		public string Detail { get; init; } = string.Empty;
	}
}
