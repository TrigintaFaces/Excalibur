// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Excalibur.Cdc.MongoDB;

/// <summary>
/// MongoDB implementation of <see cref="IMongoDbCdcStateStore"/> using a state collection.
/// </summary>
public sealed class MongoDbCdcStateStore : IMongoDbCdcStateStore
{
	/// <summary>
	/// MongoDB's duplicate-key write-error code. This store's UNIQUE index on
	/// (ProcessorId, Namespace) is what makes it reachable: under that index two processors upserting
	/// the same key concurrently can surface a duplicate key instead of one winning silently.
	/// </summary>
	private const int DuplicateKeyErrorCode = 11000;

	/// <summary>
	/// Whether a MongoDB write-error code is the concurrent-upsert race rather than a fault.
	/// </summary>
	/// <param name="errorCode">The code the driver reported, or <see langword="null"/> if absent.</param>
	/// <returns><see langword="true"/> when the write lost a race; otherwise <see langword="false"/>.</returns>
	/// <remarks>
	/// Internal and taking the CODE rather than the exception so the classification can be asserted
	/// without constructing a driver exception. Only duplicate key qualifies, and only because this
	/// store creates (ProcessorId, Namespace) as a UNIQUE index. WriteConflict (112) is excluded: a
	/// single-document upsert is atomic and this store never opens a session, so it cannot arise.
	/// A null code is not contention -- an absent code says nothing, and guessing would retry forever.
	/// </remarks>
	internal static bool IsConcurrentWriteConflict(int? errorCode) =>
		errorCode == DuplicateKeyErrorCode;

	private readonly IMongoCollection<CdcStateDocument> _collection;
	private readonly SemaphoreSlim _indexLock = new(1, 1);
	private volatile bool _indexesCreated;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbCdcStateStore"/> class with an existing client and options.
	/// </summary>
	/// <param name="client">The MongoDB client.</param>
	/// <param name="options">The CDC state store options.</param>
	public MongoDbCdcStateStore(
		IMongoClient client,
		IOptions<MongoDbCdcStateStoreOptions> options)
		: this(client, options?.Value ?? throw new ArgumentNullException(nameof(options)))
	{
	}

	private MongoDbCdcStateStore(IMongoClient client, MongoDbCdcStateStoreOptions options)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);

		options.Validate();

		var database = client.GetDatabase(options.DatabaseName);
		_collection = database.GetCollection<CdcStateDocument>(options.CollectionName);

		// Index creation is deferred to first async operation via SemaphoreSlim guard.
		// Unlike Lazy<Task>, this pattern retries on fault instead of caching exceptions.
	}

	/// <summary>
	/// Ensures indexes are created before first data operation.
	/// Uses SemaphoreSlim guard with volatile flag to retry on fault instead of caching exceptions.
	/// </summary>
	private async Task EnsureIndexesAsync(CancellationToken cancellationToken)
	{
		if (_indexesCreated)
		{
			return;
		}

		await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!_indexesCreated)
			{
				await CreateIndexesAsync().ConfigureAwait(false);
				_indexesCreated = true;
			}
		}
		finally
		{
			_indexLock.Release();
		}
	}

	/// <inheritdoc/>
	public async Task<MongoDbCdcPosition> GetLastPositionAsync(
		string processorId,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<CdcStateDocument>.Filter.And(
			Builders<CdcStateDocument>.Filter.Eq(x => x.ProcessorId, processorId),
			Builders<CdcStateDocument>.Filter.Eq(x => x.Namespace, null));

		var document = await _collection
			.Find(filter)
			.FirstOrDefaultAsync(cancellationToken)
			.ConfigureAwait(false);

		return MongoDbCdcPosition.FromString(document?.ResumeToken);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The checkpoint never moves backwards. A resume token whose <c>_data</c> sorts before the stored one
	/// is not written, and this overload returns normally, because the stored position is already later; the
	/// <see cref="ICdcStateStore"/> overload reports that case as <see cref="CdcPositionSaveOutcome.RefusedAsStale"/>.
	/// </remarks>
	public async Task SavePositionAsync(
		string processorId,
		MongoDbCdcPosition position,
		CancellationToken cancellationToken) =>
		_ = await SaveMonotonicAsync(processorId, position, cancellationToken).ConfigureAwait(false);

	/// <summary>
	/// Writes the checkpoint only if it does not sort before the stored one, deciding that in the server's
	/// filter so no read can race the write.
	/// </summary>
	/// <remarks>
	/// The order key is the resume token's hex-encoded <c>_data</c> string (MongoDB 4.2 and later), which is a
	/// key-string encoding whose byte order is event order, so an ordinal string comparison is the server's own
	/// order. A filter that excludes a later stored token makes the upsert attempt an insert, which the UNIQUE
	/// (ProcessorId, Namespace) index rejects as a duplicate key; that key is then re-read to tell a stale save
	/// from a first-write race. A token with no string <c>_data</c> has no order key and is written
	/// unconditionally.
	/// </remarks>
	private async Task<CdcPositionSaveOutcome> SaveMonotonicAsync(
		string processorId,
		MongoDbCdcPosition position,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var update = Builders<CdcStateDocument>.Update
			.Set(x => x.ResumeToken, position.TokenString)
			.Set(x => x.UpdatedAt, DateTimeOffset.UtcNow);

		return await WriteIfNotBehindAsync(processorId, null, OrderKeyOf(position), update, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// The single conditional write behind <see cref="SavePositionAsync"/> and <see cref="SaveStateAsync"/>:
	/// applies <paramref name="update"/> to the (processor, namespace) document unless its stored order key sorts
	/// after <paramref name="orderKey"/>.
	/// </summary>
	private async Task<CdcPositionSaveOutcome> WriteIfNotBehindAsync(
		string processorId,
		string? @namespace,
		string? orderKey,
		UpdateDefinition<CdcStateDocument> update,
		CancellationToken cancellationToken)
	{
		var keyFilter = Builders<CdcStateDocument>.Filter.And(
			Builders<CdcStateDocument>.Filter.Eq(x => x.ProcessorId, processorId),
			Builders<CdcStateDocument>.Filter.Eq(x => x.Namespace, @namespace));

		var filter = orderKey is null
			? keyFilter
			: keyFilter & Builders<CdcStateDocument>.Filter.Or(
				Builders<CdcStateDocument>.Filter.Exists(x => x.OrderKey, exists: false),
				Builders<CdcStateDocument>.Filter.Lte(x => x.OrderKey, orderKey));

		update = update
			.SetOnInsert(x => x.ProcessorId, processorId)
			.SetOnInsert(x => x.Namespace, @namespace);
		update = orderKey is null ? update.Unset(x => x.OrderKey) : update.Set(x => x.OrderKey, orderKey);

		try
		{
			_ = await _collection
				.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken)
				.ConfigureAwait(false);
			return CdcPositionSaveOutcome.Advanced;
		}
		catch (MongoWriteException write)
			when (orderKey is not null && IsConcurrentWriteConflict(write.WriteError?.Code))
		{
			var stored = await _collection.Find(keyFilter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
			if (stored?.OrderKey is { } storedKey && string.CompareOrdinal(storedKey, orderKey) > 0)
			{
				return CdcPositionSaveOutcome.RefusedAsStale;
			}

			throw;
		}
	}

	private static string? OrderKeyOf(MongoDbCdcPosition position) =>
		position.ResumeToken is { } token
		&& token.TryGetValue("_data", out var data)
		&& data.IsString
			? data.AsString
			: null;

	/// <inheritdoc/>
	public async Task<IReadOnlyList<MongoDbCdcStateEntry>> GetAllStatesAsync(
		string processorId,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<CdcStateDocument>.Filter.Eq(x => x.ProcessorId, processorId);

		var documents = await _collection
			.Find(filter)
			.SortBy(x => x.Namespace)
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		return documents.Select(d => new MongoDbCdcStateEntry
		{
			ProcessorId = d.ProcessorId,
			Namespace = d.Namespace,
			ResumeToken = d.ResumeToken ?? string.Empty,
			LastEventTime = d.LastEventTime,
			UpdatedAt = d.UpdatedAt,
			EventCount = d.EventCount,
		}).ToList();
	}

	/// <inheritdoc/>
	public async Task SaveStateAsync(
		MongoDbCdcStateEntry entry,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(entry);
		ArgumentException.ThrowIfNullOrWhiteSpace(entry.ProcessorId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var update = Builders<CdcStateDocument>.Update
			.Set(x => x.ResumeToken, entry.ResumeToken)
			.Set(x => x.LastEventTime, entry.LastEventTime)
			.Set(x => x.UpdatedAt, DateTimeOffset.UtcNow)
			.Inc(x => x.EventCount, entry.EventCount);

		// The same monotonic guard as SavePositionAsync: an entry carrying an earlier resume token than the one
		// stored for its namespace is not written, and its event count is not added.
		_ = await WriteIfNotBehindAsync(
			entry.ProcessorId,
			entry.Namespace,
			OrderKeyOf(MongoDbCdcPosition.FromString(entry.ResumeToken)),
			update,
			cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task ClearStateAsync(
		string processorId,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<CdcStateDocument>.Filter.Eq(x => x.ProcessorId, processorId);

		_ = await _collection
			.DeleteManyAsync(filter, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc/>
	async Task<ChangePosition?> ICdcStateStore.GetPositionAsync(string consumerId, CancellationToken cancellationToken)
	{
		var position = await GetLastPositionAsync(consumerId, cancellationToken).ConfigureAwait(false);
		return position.IsValid ? position.ToChangePosition() : null;
	}

	/// <inheritdoc/>
	async Task<CdcPositionSaveOutcome> ICdcStateStore.SavePositionAsync(string consumerId, ChangePosition position, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(position);
		var mongoPosition = MongoDbCdcPosition.FromChangePosition(position);

		try
		{
			return await SaveMonotonicAsync(consumerId, mongoPosition, cancellationToken).ConfigureAwait(false);
		}
		catch (MongoWriteException write)
			when (IsConcurrentWriteConflict(write.WriteError?.Code))
		{
			// CONTENTION, NOT A CALLER ERROR, and it reaches here only because this store creates
			// (ProcessorId, Namespace) as a UNIQUE index. Under that index two processors upserting the
			// same key concurrently can surface a duplicate-key error instead of one of them winning
			// silently. Nothing was decided and the position did not move, which is exactly Contended.
			//
			// Returning it rather than throwing is the contract: ICdcStateStore.SavePositionAsync answers
			// with CdcPositionSaveOutcome, so a consumer who had to catch MongoWriteException to handle a
			// declined checkpoint would need a reference to the driver to use this interface at all --
			// and no two providers threw the same type, so there was no portable catch to write.
			//
			// WriteConflict (112) is deliberately NOT mapped: a single-document upsert is atomic and this
			// store never opens a session, so it cannot arise here. Mapping an error that cannot happen
			// would be a guess dressed as a guarantee.
			return CdcPositionSaveOutcome.Contended;
		}
	}

	/// <inheritdoc/>
	async Task<bool> ICdcStateStore.DeletePositionAsync(string consumerId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(consumerId);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		// Scope to the generic checkpoint document (Namespace == null, matching Get/GetAll) and report
		// whether a document actually existed, per the ICdcStateStore contract: deleting a non-existent
		// checkpoint returns false.
		var filter = Builders<CdcStateDocument>.Filter.And(
			Builders<CdcStateDocument>.Filter.Eq(x => x.ProcessorId, consumerId),
			Builders<CdcStateDocument>.Filter.Eq(x => x.Namespace, null));

		var result = await _collection.DeleteManyAsync(filter, cancellationToken).ConfigureAwait(false);
		return result.DeletedCount > 0;
	}

	/// <inheritdoc/>
	async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> ICdcStateStore.GetAllPositionsAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		await EnsureIndexesAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<CdcStateDocument>.Filter.Eq(x => x.Namespace, null);
		var documents = await _collection.Find(filter).ToListAsync(cancellationToken).ConfigureAwait(false);

		foreach (var doc in documents)
		{
			var position = MongoDbCdcPosition.FromString(doc.ResumeToken);
			if (position.IsValid)
			{
				yield return (doc.ProcessorId, position.ToChangePosition());
			}
		}
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_indexLock.Dispose();
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_disposed = true;
		return ValueTask.CompletedTask;
	}

	private async Task CreateIndexesAsync()
	{
		var indexKeys = Builders<CdcStateDocument>.IndexKeys
			.Ascending(x => x.ProcessorId)
			.Ascending(x => x.Namespace);

		var indexOptions = new CreateIndexOptions { Unique = true };

		_ = await _collection.Indexes
			.CreateOneAsync(new CreateIndexModel<CdcStateDocument>(indexKeys, indexOptions))
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Internal document model for CDC state storage.
	/// </summary>
	[BsonIgnoreExtraElements]
	private sealed class CdcStateDocument
	{
		[BsonId]
		[BsonRepresentation(BsonType.ObjectId)]
		public string? Id { get; set; }

		[BsonElement("processor_id")] public string ProcessorId { get; set; } = string.Empty;

		[BsonElement("namespace")] public string? Namespace { get; set; }

		[BsonElement("resume_token")] public string? ResumeToken { get; set; }

		[BsonElement("order_key")] public string? OrderKey { get; set; }

		[BsonElement("last_event_time")] [BsonRepresentation(BsonType.DateTime)] public DateTimeOffset? LastEventTime { get; set; }

		[BsonElement("updated_at")] [BsonRepresentation(BsonType.DateTime)] public DateTimeOffset UpdatedAt { get; set; }

		[BsonElement("event_count")] public long EventCount { get; set; }
	}
}
