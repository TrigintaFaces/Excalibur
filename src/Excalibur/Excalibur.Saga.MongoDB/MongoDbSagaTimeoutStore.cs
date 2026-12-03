// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.Saga.MongoDB;

/// <summary>
/// Durable <see cref="ISagaTimeoutStore"/> for MongoDB: one document per saga scope, every write conditional on
/// the document version it read, leases judged by the server's <c>$$NOW</c>.
/// </summary>
/// <remarks>
/// Each operation is a single-document compare-and-swap, so no transaction and no replica set is required.
/// The store reads the server clock with the same aggregation that reads the scope, and claim discovery
/// compares lease expiries with <c>$$NOW</c> on the server, so hosts with skewed clocks agree on when a lease
/// has run out. Requires MongoDB 5.1 or later (the <c>$documents</c> stage). Indexes are created on first use.
/// </remarks>
internal sealed class MongoDbSagaTimeoutStore : DurableSagaTimeoutStore
{
	private readonly IMongoClient _client;
	private readonly IMongoDatabase _database;
	private readonly IMongoCollection<BsonDocument> _collection;
	private readonly string _collectionName;
	private volatile bool _indexed;

	public MongoDbSagaTimeoutStore(IMongoClient client, MongoDbSagaOptions options, ITenantContext tenantContext)
		: base(tenantContext, Target(options), TimeSpan.FromSeconds(options?.TimeoutLeaseSeconds ?? 0))
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_collectionName = options!.TimeoutCollectionName;
		_database = _client.GetDatabase(options.DatabaseName);
		_collection = _database.GetCollection<BsonDocument>(_collectionName);
	}

	private static string Target(MongoDbSagaOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		options.Validate();
		return "mongodb:" + options.DatabaseName + "." + options.TimeoutCollectionName;
	}

	/// <inheritdoc />
	protected override async Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken)
	{
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		// One round trip returns the scope (if any) together with the server clock.
		var pipeline = new[]
		{
			new BsonDocument("$documents", new BsonArray { new BsonDocument() }),
			new BsonDocument("$lookup", new BsonDocument
			{
				{ "from", _collectionName },
				{ "pipeline", new BsonArray { new BsonDocument("$match", new BsonDocument("_id", Id(tenantId, sagaKey))) } },
				{ "as", "scope" },
			}),
			new BsonDocument("$project", new BsonDocument { { "now", "$$NOW" }, { "scope", 1 } }),
		};
		var row = await (await _database.AggregateAsync<BsonDocument>(pipeline, cancellationToken: cancellationToken).ConfigureAwait(false))
			.SingleAsync(cancellationToken).ConfigureAwait(false);
		var now = new DateTimeOffset(row["now"].ToUniversalTime());
		var scope = row["scope"].AsBsonArray;
		if (scope.Count == 0) { return new ScopeRead(null, null, now); }
		var stored = scope[0].AsBsonDocument;
		return new ScopeRead(SagaTimeoutScopeJsonContext.Deserialize(stored["doc"].AsString), stored["version"].AsInt64, now);
	}

	/// <inheritdoc />
	protected override async Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken)
	{
		var id = Id(document.TenantId, document.SagaKey);
		if (expectedVersion is long version)
		{
			var replaced = await _collection.ReplaceOneAsync(
				new BsonDocument { { "_id", id }, { "version", version } },
				Row(id, document, index, version + 1),
				cancellationToken: cancellationToken).ConfigureAwait(false);
			return replaced.MatchedCount == 1;
		}

		try
		{
			await _collection.InsertOneAsync(Row(id, document, index, 1), cancellationToken: cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
		{
			return false;
		}
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken)
	{
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		// The lease branch is judged by $$NOW on the server, never by this host's clock.
		var filter = new BsonDocument("$or", new BsonArray
		{
			new BsonDocument("claimableDue", new BsonDocument("$lte", asOf.UtcDateTime)),
			new BsonDocument
			{
				{ "leaseExpiry", new BsonDocument("$exists", true) },
				{ "$expr", new BsonDocument("$lte", new BsonArray { "$leaseExpiry", "$$NOW" }) },
			},
		});
		var rows = await _collection.Find(filter).Project(new BsonDocument { { "tenantId", 1 }, { "sagaKey", 1 } })
			.Limit(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
		return rows.Select(row => (row["tenantId"].AsString, row["sagaKey"].AsString)).ToArray();
	}

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken) =>
		ReadAsync(new BsonDocument("minDue", new BsonDocument("$lte", asOf.UtcDateTime)), cancellationToken);

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey,
		CancellationToken cancellationToken)
	{
		var filter = new BsonDocument { { "tenantId", tenantId }, { "heldCount", new BsonDocument("$gt", 0) } };
		if (sagaKey is not null) { filter.Add("sagaKey", sagaKey); }
		return ReadAsync(filter, cancellationToken);
	}

	/// <inheritdoc />
	protected override async ValueTask ValidateStorageAsync(CancellationToken cancellationToken)
	{
		// MongoDB creates collections on first write; the store's own indexes are its storage contract.
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);
		_ = await _database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<IReadOnlyList<SagaTimeoutScopeDocument>> ReadAsync(BsonDocument filter, CancellationToken cancellationToken)
	{
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);
		var rows = await _collection.Find(filter).Project(new BsonDocument("doc", 1)).ToListAsync(cancellationToken).ConfigureAwait(false);
		return rows.Select(row => SagaTimeoutScopeJsonContext.Deserialize(row["doc"].AsString)).ToArray();
	}

	private static BsonDocument Id(string tenantId, string sagaKey) => new() { { "t", tenantId }, { "s", sagaKey } };

	private static BsonDocument Row(BsonDocument id, SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index, long version)
	{
		var row = new BsonDocument
		{
			{ "_id", id },
			{ "tenantId", document.TenantId },
			{ "sagaKey", document.SagaKey },
			{ "version", version },
			{ "heldCount", index.HeldCount },
			{ "doc", SagaTimeoutScopeJsonContext.SerializeToString(document) },
		};

		// Absent rather than null, so a lease comparison against $$NOW never matches a scope with no lease.
		if (index.MinDue is { } minDue) { row.Add("minDue", minDue.UtcDateTime); }
		if (index.ClaimableDue is { } claimable) { row.Add("claimableDue", claimable.UtcDateTime); }
		if (index.LeaseExpiry is { } lease) { row.Add("leaseExpiry", lease.UtcDateTime); }
		return row;
	}

	private async Task EnsureIndexesAsync(CancellationToken cancellationToken)
	{
		// Index creation is idempotent on the server, so concurrent first callers racing here is harmless.
		if (_indexed) { return; }
		var keys = Builders<BsonDocument>.IndexKeys;
		_ = await _collection.Indexes.CreateManyAsync(
			[
				new CreateIndexModel<BsonDocument>(keys.Ascending("claimableDue"), new CreateIndexOptions { Name = "ix_claimable_due", Sparse = true }),
				new CreateIndexModel<BsonDocument>(keys.Ascending("leaseExpiry"), new CreateIndexOptions { Name = "ix_lease_expiry", Sparse = true }),
				new CreateIndexModel<BsonDocument>(keys.Ascending("minDue"), new CreateIndexOptions { Name = "ix_min_due", Sparse = true }),
				new CreateIndexModel<BsonDocument>(keys.Ascending("tenantId").Ascending("heldCount"), new CreateIndexOptions { Name = "ix_tenant_held" }),
			],
			cancellationToken).ConfigureAwait(false);
		_indexed = true;
	}
}
