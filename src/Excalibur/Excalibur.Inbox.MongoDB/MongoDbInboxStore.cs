// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Data.MongoDB.Diagnostics;
using Excalibur.Dispatch;

using Excalibur.Inbox.Observability;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Driver;

namespace Excalibur.Inbox.MongoDB;

/// <summary>
/// MongoDB-based implementation of <see cref="IInboxStore"/>.
/// </summary>
/// <remarks>
/// Uses InsertOneAsync with unique index on (messageId, handlerType) for atomic first-writer-wins semantics.
/// The tenant is a component of the composite dedup identity, so the write/dedup/claim paths and keyed reads
/// are isolated by construction — two tenants carrying the same message id never dedup against each other.
/// Detects write conflicts by the driver's duplicate-key error category, so an insert that loses a race
/// is reported as an already-present entry rather than as a failure.
/// <para>
/// The <see cref="IInboxStoreAdmin"/> operator surface (<c>GetAllEntries</c>, <c>GetFailedEntries</c>,
/// <c>GetStatistics</c>, <c>Cleanup</c>) queries <c>Filter.Empty</c> and is <b>estate-wide by design</b>:
/// it serves operators and background services (dashboards, retention, retry processors), not the
/// per-tenant request path. A message handler depends on <see cref="IInboxStore"/>, which does not expose
/// these methods, so a per-tenant caller cannot reach a cross-tenant read or delete. This estate-wide scan
/// is a deliberate global, not an oversight — matching <c>SqlServerInboxStore</c>.
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1506:AvoidExcessiveClassCoupling",
	Justification = "Large provider store; the tenant-isolation additions (ITenantContext + TenantScope) are the minimal necessary for the P0 cross-tenant dedup-key fix, and the remaining coupling is inherent to the MongoDB driver surface and the multi-interface inbox contract.")]
public sealed partial class MongoDbInboxStore : IInboxStore, IProcessingTrackingInboxStore, IClaimableInboxStore, ILeasedInboxStore, IScopedTransactionalInboxStore, IInboxStoreCapabilities, IInboxStoreAdmin, IAsyncDisposable
{
	private readonly MongoDbInboxOptions _options;
	private readonly ILogger<MongoDbInboxStore> _logger;

	// Ambient tenant context. When active, the tenant is composed INTO the unique _id (via ScopedId) so two
	// tenants' identical (messageId, handlerType) can never collide on the dedup key, and is stamped on write.
	// When null / no resolved tenant (non-multi-tenant), keys and rows are byte-identical to the un-scoped form.
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);


	private readonly bool _ownsClient;
	private IMongoClient? _client;
	private IMongoDatabase? _database;
	private IMongoCollection<MongoDbInboxDocument>? _collection;
	// Serialises first-time initialisation. Without it two concurrent first callers race:
	// one assigns the client and is still assigning the collection when the other observes a
	// non-null client, skips the whole block, and dereferences a collection that is still null.
	// That is a NullReferenceException a few instructions wide, so it is intermittent and
	// load-dependent -- it was observed in CI on two different stores in a single run.
	private readonly SemaphoreSlim _initLock = new(1, 1);

	// volatile: the fast path reads this outside the lock.
	private volatile bool _initialized;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbInboxStore"/> class.
	/// </summary>
	/// <param name="options">The MongoDB inbox options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public MongoDbInboxStore(
		IOptions<MongoDbInboxOptions> options,
		ILogger<MongoDbInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_options.Validate();
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_ownsClient = true;
		LogDeduplicationWindow();
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbInboxStore"/> class with an existing client.
	/// </summary>
	/// <param name="client">An existing MongoDB client.</param>
	/// <param name="options">The MongoDB inbox options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public MongoDbInboxStore(
		IMongoClient client,
		IOptions<MongoDbInboxOptions> options,
		ILogger<MongoDbInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;
		_options = options.Value;
		_options.Validate();
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_database = client.GetDatabase(_options.DatabaseName);
		_collection = _database.GetCollection<MongoDbInboxDocument>(_options.CollectionName);
		LogDeduplicationWindow();
	}

	/// <summary>
	/// States the deduplication window once, at construction.
	/// </summary>
	/// <remarks>
	/// The processed mark is what makes a redelivery a duplicate, so a mark that has EXPIRED cannot
	/// suppress anything: a redelivery arriving after this window is indistinguishable from a first
	/// delivery and the handler runs again, reporting success. Nothing reports the moment a mark expires,
	/// which is why the window is disclosed at start-up instead. The store is a singleton, so this runs
	/// once per process and costs nothing per message.
	/// </remarks>
	private void LogDeduplicationWindow()
	{
		if (_options.DefaultTtlSeconds <= 0)
		{
			_logger.LogInformation(
				"MongoDB inbox deduplication marks never expire (DefaultTtlSeconds = {Ttl}), so the duplicate "
				+ "window is unbounded and marks accumulate until something removes them.",
				_options.DefaultTtlSeconds);
			return;
		}

		_logger.LogInformation(
			"MongoDB inbox deduplication marks expire after {Window} (DefaultTtlSeconds = {Ttl}). A "
			+ "redelivery arriving later than this re-runs the handler and reports success. Raise it above "
			+ "the longest dead-letter replay, broker redrive or consumer-group offset reset you operate, or "
			+ "set 0 to disable expiry.",
			TimeSpan.FromSeconds(_options.DefaultTtlSeconds),
			_options.DefaultTtlSeconds);
	}

	// Composes the tenant INTO the unique _id when multi-tenancy is active (byte-identical when None), so the
	// dedup/claim key — and thus every keyed read/write/claim — is tenant-isolated by construction.
	private string ScopedId(string messageId, string handlerType)
	{
		var scope = CurrentTenantScope;
		return MongoDbInboxDocument.CreateId(messageId, handlerType, scope.TenantId);
	}

	// The tenant to stamp on a written row: the ambient tenant when scoped, else the supplied fallback
	// (the entry's own tenant, or null for the minimal claim/mark documents) — byte-identical when non-MT.
	private string? StampTenant(string? fallback = null)
	{
		var scope = CurrentTenantScope;
		return scope.TenantId;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry> CreateEntryAsync(
		string messageId,
		string handlerType,
		string messageType,
		byte[] payload,
		IDictionary<string, object> metadata,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
		ArgumentNullException.ThrowIfNull(payload);
		ArgumentNullException.ThrowIfNull(metadata);

		using var activity = InboxActivitySource.StartCreateEntryActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var entry = new InboxEntry(messageId, handlerType, messageType, payload, metadata);
		// The ambient tenant is REQUIRED by FromInboxEntry, so the unique _id it returns is already
		// tenant-scoped from construction -- there is no tenant-less document to accidentally persist.
		var document = MongoDbInboxDocument.FromInboxEntry(entry, CurrentTenantScope.TenantId);

		try
		{
			await _collection!.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
			LogCreatedEntry(_logger, messageId, handlerType, null);
			return entry;
		}
		catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
		{
			throw new InvalidOperationException(
				$"Inbox entry already exists for message '{messageId}' and handler '{handlerType}'.", ex);
		}
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var id = ScopedId(messageId, handlerType);
		// ONE conditional update, not a read followed by a write. The terminal check has to be part of
		// the write's own predicate: as a separate read, two callers both observe a non-terminal entry
		// and both proceed to finalize it.
		var idOnly = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);
		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			idOnly,
			Builders<MongoDbInboxDocument>.Filter.Ne(d => d.Status, (int)InboxStatus.Processed));

		var update = Builders<MongoDbInboxDocument>.Update
			.Set(d => d.Status, (int)InboxStatus.Processed)
			.Set(d => d.RecoveryDisposition, 0)
			.Set(d => d.ProcessedAt, DateTimeOffset.UtcNow)
			.Set(d => d.LastError, null);

		var result = await _collection!.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);

		if (result.MatchedCount == 0)
		{
			// The decision was atomic; only telling the two failure causes apart needs a second read,
			// and only on the path that is already failing.
			var existing = await _collection!.Find(idOnly).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

			throw new InvalidOperationException(
				existing is null
					? $"Inbox entry not found for message '{messageId}' and handler '{handlerType}'."
					: $"Inbox entry already processed for message '{messageId}' and handler '{handlerType}'.");
		}

		LogProcessedEntry(_logger, messageId, handlerType, null);
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessingAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var id = ScopedId(messageId, handlerType);
		var idOnly = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);

		// Processed is absorbing: the predicate refuses rather than demoting a finalized entry back to
		// Processing, which would re-admit the message and run the handler again. It sits on the write
		// itself, so a concurrent finalize between the existence read below and the update is also
		// refused. The existence read stays separate because a refusal and an absent document are the
		// same matched count, and only absence is an error here.
		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			idOnly,
			Builders<MongoDbInboxDocument>.Filter.Ne(d => d.Status, (int)InboxStatus.Processed));

		_ = await _collection!.Find(idOnly).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
			?? throw new InvalidOperationException(
				$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");

		var update = Builders<MongoDbInboxDocument>.Update
			.Set(d => d.Status, (int)InboxStatus.Processing)
			.Set(d => d.RecoveryDisposition, 0)
			.Set(d => d.LastAttemptAt, DateTimeOffset.UtcNow);

		_ = await _collection!.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);

		_logger.LogDebug("Marked inbox entry as processing for message {MessageId} and handler {HandlerType}", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Create a minimal document for first-writer-wins
		var document = new MongoDbInboxDocument
		{
			Id = ScopedId(messageId, handlerType),
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			TenantId = StampTenant(),
			Status = (int)InboxStatus.Processed,
			ProcessedAt = DateTimeOffset.UtcNow,
			ReceivedAt = DateTimeOffset.UtcNow
		};

		try
		{
			await _collection!.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
			LogTryMarkProcessedSuccess(_logger, messageId, handlerType, null);
			return true;
		}
		catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
		{
			LogTryMarkProcessedDuplicate(_logger, messageId, handlerType, null);
			return false;
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Atomic first-writer-wins claim into the NON-TERMINAL Processing state. The unique _id
		// (messageId+handlerType) makes InsertOneAsync fail with a duplicate-key error on conflict
		// (already claimed/processed) => not claimed. Finalized via MarkProcessedAsync, removed via ReleaseAsync.
		var document = new MongoDbInboxDocument
		{
			Id = ScopedId(messageId, handlerType),
			MessageId = messageId,
			HandlerType = handlerType,
			MessageType = "Unknown",
			TenantId = StampTenant(),
			Status = (int)InboxStatus.Processing,
			ReceivedAt = DateTimeOffset.UtcNow,
			LastAttemptAt = DateTimeOffset.UtcNow
		};

		try
		{
			await _collection!.InsertOneAsync(document, cancellationToken: cancellationToken).ConfigureAwait(false);
			_logger.LogDebug("Claimed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
			return true;
		}
		catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
		{
			_logger.LogDebug("Claim denied (already claimed/processed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
			return false;
		}
	}

	/// <inheritdoc/>
	public async ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken) =>
		(await AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, default, false, cancellationToken).ConfigureAwait(false))?.Token;

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
		return AcquireLeaseAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, false, cancellationToken);
	}

	private async ValueTask<InboxRetryLease?> AcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int? maxAttempts,
		DateTimeOffset lastAttemptBefore,
		bool recovery,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

		var tenant = CurrentTenantScope.TenantId;
		var id = MongoDbInboxDocument.CreateId(messageId, handlerType, tenant);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Ordinary delivery may create an identity. Retry inventory is only a hint: a deleted entry must
		// stay deleted. MongoDB does not allow $expr in upserts, so only ordinary delivery seeds first.
		if (!maxAttempts.HasValue && !recovery)
		{
			var seed = Builders<MongoDbInboxDocument>.Update
				.SetOnInsert(d => d.MessageId, messageId)
				.SetOnInsert(d => d.HandlerType, handlerType)
				.SetOnInsert(d => d.MessageType, "Unknown")
				.SetOnInsert(d => d.TenantId, tenant)
				.SetOnInsert(d => d.Status, (int)InboxStatus.Received)
				.SetOnInsert(d => d.ReceivedAt, DateTimeOffset.UtcNow)
				.SetOnInsert(d => d.RetryCount, 0);
			try
			{
				_ = await _collection!.UpdateOneAsync(
					Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id), seed,
					new UpdateOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
			}
			catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
			{
				// Another creator inserted the identity; the conditional claim still decides admission.
			}
		}

		var states = new BsonArray
		{
			new BsonDocument("status", (int)InboxStatus.Failed),
			new BsonDocument
			{
				{ "status", (int)InboxStatus.Processing },
				// Legacy deadline-only leases remain exclusive until expiry; lease-less claims never expire.
				{ "leaseExpiresAt", new BsonDocument("$type", "date") },
				{ "$expr", new BsonDocument("$lt", new BsonArray { "$leaseExpiresAt", "$$NOW" }) }
			}
		};
		if (!maxAttempts.HasValue && !recovery)
		{
			states.Add(new BsonDocument("status", (int)InboxStatus.Received));
		}

		FilterDefinition<MongoDbInboxDocument> filter = new BsonDocument { { "_id", id }, { "$or", states } };
		if (maxAttempts.HasValue || recovery)
		{
			var builder = Builders<MongoDbInboxDocument>.Filter;
			filter &= (recovery ? NoRecoveryDisposition() : builder.Lt(d => d.RetryCount, maxAttempts!.Value))
				& (builder.Eq(d => d.LastAttemptAt, null) | StoredInstantBefore("lastAttemptAt", lastAttemptBefore));
		}

		var token = Guid.NewGuid().ToString("N");
		PipelineDefinition<MongoDbInboxDocument, MongoDbInboxDocument> pipeline = new BsonDocument[]
		{
			new("$set", new BsonDocument
			{
				{ "status", (int)InboxStatus.Processing },
				{ "recoveryDisposition", 0 },
				{ "leaseExpiresAt", new BsonDocument("$add", new BsonArray { "$$NOW", (long)leaseDuration.TotalMilliseconds }) },
				{ "leaseToken", token }
			})
		};

		// Both ownership and the retry count come from this atomic transition's post-image. A later read
		// could observe a successor. The random identity is independent of the server-written deadline.
		var claimed = await _collection!.FindOneAndUpdateAsync(
			filter, Builders<MongoDbInboxDocument>.Update.Pipeline(pipeline),
			new FindOneAndUpdateOptions<MongoDbInboxDocument> { IsUpsert = false, ReturnDocument = ReturnDocument.After },
			cancellationToken).ConfigureAwait(false);
		return claimed is null ? null : new InboxRetryLease(new LeaseToken(claimed.LeaseToken!), claimed.RetryCount);
	}

	/// <inheritdoc/>
	public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Atomic conditional delete: remove the non-terminal claim only (status != Processed) so a
		// concurrently-finalized entry is never deleted. No-op if already removed or never claimed.
		var id = ScopedId(messageId, handlerType);
		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id),
			Builders<MongoDbInboxDocument>.Filter.Ne(d => d.Status, (int)InboxStatus.Processed));

		_ = await _collection!.DeleteOneAsync(filter, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartExistsActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var id = ScopedId(messageId, handlerType);
		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id),
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Status, (int)InboxStatus.Processed));

		var count = await _collection!.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
		return count > 0;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var id = ScopedId(messageId, handlerType);
		var filter = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);

		var document = await _collection!.Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
		return document?.ToInboxEntry();
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// The attempt count is advanced by the statement, not by a number computed from an earlier read:
		// this overload increments in place, so a count read and re-written around the write could not
		// lose an attempt recorded in the window. The tenant-scoped overload below sets the count exactly
		// instead, which is that overload's contract rather than a variation on this one.
		return await MarkFailedCoreAsync(
			ScopedId(messageId, handlerType),
			messageId,
			handlerType,
			errorMessage,
			new BsonDocument("$add", new BsonArray { "$retryCount", 1 }),
			cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// THE TENANT IS THE CALLER'S, NOT THE AMBIENT ONE. A caller reading the estate-wide drain sees
		// entries from every partition, so an _id composed from ambient context would address a different
		// partition than the read that produced the entry, with nothing in either signature to say so.
		var id = MongoDbInboxDocument.CreateId(messageId, handlerType, tenant.TenantId);

		// Set the retry count EXACTLY (no increment) so a transient short-circuit leaves the entry
		// re-admittable without consuming a delivery attempt.
		return await MarkFailedCoreAsync(
			id,
			messageId,
			handlerType,
			errorMessage,
			new BsonInt32(retryCount),
			cancellationToken).ConfigureAwait(false);
	}

	// The one statement both mark-failed overloads decide from. They differ only in which document the
	// _id addresses and in how the attempt count moves; the guard, the classification and the atomicity
	// argument are identical, so they are stated once rather than twice.
	private async ValueTask<InboxMarkFailedOutcome> MarkFailedCoreAsync(
		string id,
		string messageId,
		string handlerType,
		string errorMessage,
		BsonValue retryCount,
		CancellationToken cancellationToken)
	{
		var idOnly = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);

		// THE GUARD SITS IN THE UPDATE, NOT IN THE FILTER, AND THAT PLACEMENT IS THE WHOLE POINT.
		//
		// Processed is absorbing: the document must not be demoted to Failed, which would re-admit it to the
		// drain and run its handler again over side effects already committed. A filter-side
		// "status != processed" enforces that, but it also makes a refused terminal document and an absent
		// one produce the identical null result, so the caller cannot tell "already done" from "not there"
		// -- the two diagnoses whose next steps are opposite. That is exactly why the existence read that
		// used to sit here, and threw, could not classify anything: it observed the document before the
		// write rather than as part of it.
		//
		// An aggregation-pipeline update moves the guard onto the write. The filter matches on _id alone, so
		// findAndModify's own return decides existence; each $set expression reads the document as it was
		// when the stage began, so the refused branch assigns every field its own value and the document is
		// left unchanged. ReturnDocument.Before hands back the pre-image, whose status separates the two
		// non-applied cases -- all inside one atomic document operation, with nothing read back afterwards.
		var processed = (int)InboxStatus.Processed;
		var guardedSet = new BsonDocument("$set", new BsonDocument
		{
			{ "status", Conditional("status", processed, new BsonInt32((int)InboxStatus.Failed)) },
			{ "recoveryDisposition", Conditional("recoveryDisposition", processed, new BsonInt32(0)) },
			{ "lastError", Conditional("lastError", processed, new BsonString(errorMessage)) },
			{ "retryCount", Conditional("retryCount", processed, retryCount) },
			{ "lastAttemptAt", Conditional("lastAttemptAt", processed, new BsonDateTime(DateTime.UtcNow)) },
			{ "leaseExpiresAt", Conditional("leaseExpiresAt", processed, BsonNull.Value) }
		});

		var update = Builders<MongoDbInboxDocument>.Update.Pipeline(
			PipelineDefinition<MongoDbInboxDocument, MongoDbInboxDocument>.Create(guardedSet));

		var before = await _collection!.FindOneAndUpdateAsync(
			idOnly,
			update,
			new FindOneAndUpdateOptions<MongoDbInboxDocument> { ReturnDocument = ReturnDocument.Before },
			cancellationToken).ConfigureAwait(false);

		if (before is null)
		{
			// REPORTED, NOT THROWN. This used to raise InvalidOperationException while the SQL stores
			// affected zero rows in silence, so no caller could be written correct against both. The call
			// is issued from inside a drain's failure handling, where an exception abandons every other
			// entry the caller still holds -- a refusal on one entry must cost that entry only.
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (before.Status == processed)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		LogFailedEntry(_logger, messageId, handlerType, errorMessage, null);

		return InboxMarkFailedOutcome.Applied;
	}

	// One field of the guarded $set above: keep the field's existing value when the document is already in
	// the terminal processed state, otherwise take the new one. Written once rather than five times so the
	// guard cannot be stated differently on one field than on the others -- a single field taking the new
	// value on the refused branch is a partial demotion, which is worse than a full one because the
	// document then describes a state it was never in.
	private static BsonDocument Conditional(string field, int processedStatus, BsonValue whenNotProcessed) =>
		new("$cond", new BsonArray
		{
			new BsonDocument("$eq", new BsonArray { "$status", processedStatus }),
			"$" + field,
			whenNotProcessed
		});

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filterBuilder = Builders<MongoDbInboxDocument>.Filter;

		// The drain's re-admission predicate. A Failed document is retryable, and so is a Processing
		// document whose lease has run out: that is a processor that died holding the entry, and admitting
		// it is the only way it ever reaches a terminal state. Without the expired-lease arm, leasing the
		// drain would move a document to Processing and never select it again -- trading a duplicate
		// dispatch for a permanently stranded entry, which is the worse failure.
		//
		// Expiry is compared against the SERVER clock ('$$NOW'), never an app-side clock, for the same
		// reason the lease CAS is: competing processors must not decide expiry with skewed local clocks.
		// The '$type: date' guard is load-bearing -- a claim taken through the lease-less overload carries
		// a null leaseExpiresAt, which means "no expiry", never "expired", and must not be admitted here.
		var expiredLease = new BsonDocument
		{
			{ "status", (int)InboxStatus.Processing },
			{ "leaseExpiresAt", new BsonDocument("$type", "date") },
			{ "$expr", new BsonDocument("$lt", new BsonArray { "$leaseExpiresAt", "$$NOW" }) }
		};

		var filter = filterBuilder.And(
			filterBuilder.Or(
				filterBuilder.Eq(d => d.Status, (int)InboxStatus.Failed),
				new BsonDocumentFilterDefinition<MongoDbInboxDocument>(expiredLease)),
			filterBuilder.Lt(d => d.RetryCount, maxRetries));

		if (olderThan.HasValue)
		{
			filter = filterBuilder.And(filter, StoredInstantBefore("lastAttemptAt", olderThan.Value));
		}

		var documents = await _collection!
			.Find(filter)
			.Limit(batchSize)
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		return documents.Select(d => d.ToInboxEntry());
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var documents = await _collection!
			.Find(Builders<MongoDbInboxDocument>.Filter.Empty)
			.ToListAsync(cancellationToken)
			.ConfigureAwait(false);

		return documents.Select(d => d.ToInboxEntry());
	}

	/// <inheritdoc/>
	public async ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<MongoDbInboxDocument>.Filter;

		var total = await _collection!.CountDocumentsAsync(filter.Empty, cancellationToken: cancellationToken).ConfigureAwait(false);
		var processed = await _collection!
			.CountDocumentsAsync(filter.Eq(d => d.Status, (int)InboxStatus.Processed), cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		var failed = await _collection!
			.CountDocumentsAsync(filter.Eq(d => d.Status, (int)InboxStatus.Failed), cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		var pending = await _collection!.CountDocumentsAsync(
			filter.Or(
				filter.Eq(d => d.Status, (int)InboxStatus.Received),
				filter.Eq(d => d.Status, (int)InboxStatus.Processing)),
			cancellationToken: cancellationToken).ConfigureAwait(false);

		return new InboxStatistics
		{
			TotalEntries = (int)total,
			ProcessedEntries = (int)processed,
			FailedEntries = (int)failed,
			PendingEntries = (int)pending
		};
	}

	/// <inheritdoc/>
	public async ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartCleanupActivity();

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Status, (int)InboxStatus.Processed),
			StoredInstantBefore("processedAt", olderThan));

		var result = await _collection!.DeleteManyAsync(filter, cancellationToken).ConfigureAwait(false);

		LogCleanedUpEntries(_logger, (int)result.DeletedCount, null);
		return (int)result.DeletedCount;
	}

	/// <inheritdoc/>
	/// <remarks>The MongoDB store implements <see cref="IClaimableInboxStore"/> directly.</remarks>
	public bool SupportsClaim => true;

	/// <inheritdoc/>
	public bool SupportsLeasedClaim => true;

	/// <inheritdoc/>
	/// <remarks>The MongoDB store implements <see cref="IProcessingTrackingInboxStore"/> directly.</remarks>
	public bool SupportsProcessingTracking => true;

	/// <inheritdoc/>
	/// <remarks>
	/// Transactional (exactly-once) processing requires a MongoDB multi-document transaction, which is only
	/// available on a replica-set (or sharded) deployment. The capability is therefore opt-in through
	/// <see cref="MongoDbInboxOptions.EnableTransactions"/> so the store never falsely advertises atomicity on a
	/// standalone server; when disabled callers fall back to the at-least-once idempotent claim protocol.
	/// </remarks>
	public bool SupportsTransactional => _options.EnableTransactions;

	/// <inheritdoc />
	/// <remarks>
	/// This store's only transactional seam is the scoped one, so this tracks
	/// <see cref="SupportsTransactional"/> exactly. A caller reading the union flag and casting to
	/// <see cref="ITransactionalInboxStore"/> would fail; this is the flag it can act on.
	/// </remarks>
	public bool SupportsScopedTransactional => _options.EnableTransactions;

	/// <inheritdoc/>
	/// <remarks>This store records no per-entry next-attempt time.</remarks>
	public bool SupportsBackoffScheduling => false;

	/// <inheritdoc/>
	public async ValueTask<bool> TryProcessTransactionallyAsync(
		string messageId,
		string handlerType,
		Func<IInboxTransactionScope, CancellationToken, ValueTask> handler,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(handler);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		using var session = await _client!.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
		session.StartTransaction();

		try
		{
			// Duplicate check inside the session (transactional read): a message already marked processed is a
			// duplicate — abort the (empty) transaction and report false so the handler does not run again.
			if (await IsProcessedInSessionAsync(session, messageId, handlerType, cancellationToken).ConfigureAwait(false))
			{
				await session.AbortTransactionAsync(cancellationToken).ConfigureAwait(false);
				LogTryMarkProcessedDuplicate(_logger, messageId, handlerType, null);
				return false;
			}

			// Run the handler; any writes it issues on this session enlist in the same transaction.
			await handler(new MongoInboxTransactionScope(session), cancellationToken).ConfigureAwait(false);

			// Mark processed within the SAME session so the processed-mark commits atomically with the handler's
			// enlisted writes.
			await MarkProcessedInSessionAsync(session, messageId, handlerType, cancellationToken).ConfigureAwait(false);

			await session.CommitTransactionAsync(cancellationToken).ConfigureAwait(false);

			LogProcessedEntry(_logger, messageId, handlerType, null);
			return true;
		}
		catch
		{
			// Roll the whole transaction back — nothing is marked processed and the message is redelivered.
			// Abort with a non-cancelled token so cancellation does not skip the rollback.
			await session.AbortTransactionAsync(CancellationToken.None).ConfigureAwait(false);
			throw;
		}
	}

	private async Task<bool> IsProcessedInSessionAsync(
		IClientSessionHandle session,
		string messageId,
		string handlerType,
		CancellationToken cancellationToken)
	{
		var id = ScopedId(messageId, handlerType);
		var idFilter = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);

		var existing = await _collection!
			.Find(session, idFilter)
			.FirstOrDefaultAsync(cancellationToken)
			.ConfigureAwait(false);

		return existing is not null && existing.Status == (int)InboxStatus.Processed;
	}

	private async Task MarkProcessedInSessionAsync(
		IClientSessionHandle session,
		string messageId,
		string handlerType,
		CancellationToken cancellationToken)
	{
		var id = ScopedId(messageId, handlerType);
		var idFilter = Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id);
		var now = DateTimeOffset.UtcNow;

		// Upsert so the mark lands whether or not a prior Received/Processing entry existed.
		var update = Builders<MongoDbInboxDocument>.Update
			.SetOnInsert(d => d.MessageId, messageId)
			.SetOnInsert(d => d.HandlerType, handlerType)
			.SetOnInsert(d => d.MessageType, "Unknown")
			.SetOnInsert(d => d.ReceivedAt, now)
			.Set(d => d.Status, (int)InboxStatus.Processed)
			.Set(d => d.RecoveryDisposition, 0)
			.Set(d => d.ProcessedAt, now)
			.Set(d => d.LastError, null);

		_ = await _collection!.UpdateOneAsync(
			session,
			idFilter,
			update,
			new UpdateOptions { IsUpsert = true },
			cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_disposed = true;

		// Disposed AFTER _disposed is set, and the ordering is the whole point. _disposed is what
		// stops a caller reaching WaitAsync/Release, so destroying the semaphore first creates an
		// interval where the guard is gone but callers are still admitted. In that interval an
		// in-flight initialiser's Release() throws ObjectDisposedException from its finally --
		// replacing whatever the try produced, including the real diagnostic -- and any caller
		// already blocked in WaitAsync is never signalled at all.
		//
		// The earlier comment here claimed disposing first meant "a throw later still frees the
		// handle". That was backwards: it does not protect against a later throw, it maximises the
		// window in which the initialiser's Release is guaranteed to throw. try/finally is what
		// frees a handle on a throw.
		_initLock?.Dispose();

		if (_ownsClient && _client is IDisposable disposableClient)
		{
			disposableClient.Dispose();
		}

		return ValueTask.CompletedTask;
	}

	[LoggerMessage(DataMongoDbEventId.InboxStored, LogLevel.Debug,
		"Created inbox entry for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogCreatedEntry(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataMongoDbEventId.InboxMarkedComplete, LogLevel.Debug,
		"Marked inbox entry as processed for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogProcessedEntry(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataMongoDbEventId.InboxFirstProcessor, LogLevel.Debug,
		"TryMarkAsProcessed succeeded for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogTryMarkProcessedSuccess(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataMongoDbEventId.InboxAlreadyProcessed, LogLevel.Debug,
		"TryMarkAsProcessed detected duplicate for message '{MessageId}' and handler '{HandlerType}'")]
	private static partial void LogTryMarkProcessedDuplicate(ILogger logger, string messageId, string handlerType, Exception? exception);

	[LoggerMessage(DataMongoDbEventId.InboxMarkedFailed, LogLevel.Warning,
		"Marked inbox entry as failed for message '{MessageId}' and handler '{HandlerType}': {ErrorMessage}")]
	private static partial void LogFailedEntry(ILogger logger, string messageId, string handlerType, string errorMessage,
		Exception? exception);

	[LoggerMessage(DataMongoDbEventId.InboxCleanedUp, LogLevel.Information, "Cleaned up {Count} inbox entries")]
	private static partial void LogCleanedUpEntries(ILogger logger, int count, Exception? exception);

	/// <summary>
	/// Matches entries whose instant field — in either durable shape — precedes <paramref name="value"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Instants on this document are stored as BSON dates. An entry written by a previously published
	/// version of this package is on disk in the driver's default shape for a
	/// <see cref="DateTimeOffset"/> — a <c>{ DateTime, Ticks, Offset }</c> sub-document — and nothing
	/// rewrites it. Query operators are type-bracketed, so <c>processedAt &lt; date</c> does not match a
	/// sub-document: it does not compare wrongly, it does not match at all.
	/// </para>
	/// <para>
	/// Left bare, that hides every pre-upgrade entry from the two queries that bound this collection's
	/// growth. A processed entry is never reaped by <see cref="CleanupAllTenantsProcessedEntriesAsync"/>
	/// and — because a TTL index likewise ignores a field that is not a date — is not expired by the TTL
	/// index declared over the same field either, so it is retained indefinitely. A failed entry is never
	/// returned by <see cref="GetAllTenantsFailedEntriesAsync"/>, so it is never re-admitted for retry. The second
	/// branch reads the date out of the sub-document, so those entries are found.
	/// </para>
	/// <para>
	/// A field that is absent or null matches neither branch, which is the same exclusion the plain
	/// comparison performed. The sub-document branch compares the <c>DateTime</c> member, which carries
	/// millisecond precision; sub-millisecond ordering within a legacy entry is not recoverable from it,
	/// and is immaterial to a retention cutoff measured in hours or days.
	/// </para>
	/// </remarks>
	/// <param name="field">The document element name.</param>
	/// <param name="value">The exclusive upper bound.</param>
	/// <returns>A filter matching either stored shape.</returns>
	private static FilterDefinition<MongoDbInboxDocument> StoredInstantBefore(string field, DateTimeOffset value)
	{
		var bound = new BsonDateTime(value.UtcDateTime);

		return new BsonDocument("$or", new BsonArray
		{
			new BsonDocument(field, new BsonDocument("$lt", bound)),
			new BsonDocument(field + ".DateTime", new BsonDocument("$lt", bound)),
		});
	}

	private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
	{
		if (_initialized)
		{
			return;
		}


		await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Re-check under the lock: the winner of the race above completed initialisation
			// while this caller was waiting, and repeating the work would be wrong as well as wasteful.
			if (_initialized)
			{
				return;
			}
			if (_client == null)
			{
				var settings = MongoClientSettings.FromConnectionString(_options.ConnectionString);
				settings.ServerSelectionTimeout = TimeSpan.FromSeconds(_options.ServerSelectionTimeoutSeconds);
				settings.ConnectTimeout = TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds);
				settings.MaxConnectionPoolSize = _options.MaxPoolSize;

				if (_options.UseSsl)
				{
					settings.UseTls = true;
				}

				_client = new MongoClient(settings);
				_database = _client.GetDatabase(_options.DatabaseName);
				_collection = _database.GetCollection<MongoDbInboxDocument>(_options.CollectionName);
			}

			// Create indexes
			var indexBuilder = Builders<MongoDbInboxDocument>.IndexKeys;

			// Index on handlerType for handler-specific queries
			var handlerIndex = new CreateIndexModel<MongoDbInboxDocument>(
				indexBuilder.Ascending(d => d.HandlerType));

			// Index on status for filtered queries
			var statusIndex = new CreateIndexModel<MongoDbInboxDocument>(
				indexBuilder.Ascending(d => d.Status));

			// TTL index on ProcessedAt for automatic cleanup
			if (_options.DefaultTtlSeconds > 0)
			{
				var ttlIndex = new CreateIndexModel<MongoDbInboxDocument>(
					indexBuilder.Ascending(d => d.ProcessedAt),
					new CreateIndexOptions { ExpireAfter = TimeSpan.FromSeconds(_options.DefaultTtlSeconds) });

				_ = await _collection!.Indexes.CreateOneAsync(ttlIndex, cancellationToken: cancellationToken).ConfigureAwait(false);
			}

			_ = await _collection!.Indexes.CreateManyAsync([handlerIndex, statusIndex], cancellationToken).ConfigureAwait(false);

			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> CompleteAsync(string messageId, string handlerType, LeaseToken lease, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Not fenced by the term: the handler's effects happened whoever holds the lease now, so the processed
		// mark is recorded by whoever finishes and never undone. Clearing the lease leaves a successor no term
		// its own failure could match.
		var id = ScopedId(messageId, handlerType);
		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id),
			Builders<MongoDbInboxDocument>.Filter.Ne(d => d.Status, (int)InboxStatus.Processed));

		var update = Builders<MongoDbInboxDocument>.Update
			.Set(d => d.Status, (int)InboxStatus.Processed)
			.Set(d => d.RecoveryDisposition, 0)
			.Set(d => d.ProcessedAt, DateTimeOffset.UtcNow)
			.Set(d => d.LastError, null)
			.Set(d => d.LeaseExpiresAt, null)
			.Unset(d => d.LeaseToken);

		var result = await _collection!.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);

		if (result.MatchedCount == 0)
		{
			// Already processed by another delivery, or no entry: report whether the mark now stands.
			return await _collection.CountDocumentsAsync(
				Builders<MongoDbInboxDocument>.Filter.And(
					Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id),
					Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Status, (int)InboxStatus.Processed)),
				cancellationToken: cancellationToken).ConfigureAwait(false) > 0;
		}

		LogProcessedEntry(_logger, messageId, handlerType, null);

		return true;
	}

	/// <inheritdoc/>
	public ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken) =>
		FailLeaseAsync(messageId, handlerType, lease, errorMessage, null, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
	{
		if (nextAttemptAt.HasValue)
		{
			throw new NotSupportedException("This inbox store does not persist per-entry retry schedules.");
		}

		return FailLeaseAsync(messageId, handlerType, lease.Token, errorMessage, lease.RetryCount, cancellationToken);
	}

	private async ValueTask<bool> FailLeaseAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		int? expectedRetryCount,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		if (string.IsNullOrEmpty(lease.Value))
		{
			return false;
		}


		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		var id = ScopedId(messageId, handlerType);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var filter = Builders<MongoDbInboxDocument>.Filter.And(
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Id, id),
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.Status, (int)InboxStatus.Processing),
			Builders<MongoDbInboxDocument>.Filter.Eq(d => d.LeaseToken, lease.Value));

		if (expectedRetryCount.HasValue)
		{
			filter &= Builders<MongoDbInboxDocument>.Filter.Eq(d => d.RetryCount, expectedRetryCount.Value);
		}

		var update = Builders<MongoDbInboxDocument>.Update
			.Set(d => d.Status, (int)InboxStatus.Failed)
			.Set(d => d.RecoveryDisposition, 0)
			.Set(d => d.LastError, errorMessage)
			.Set(d => d.LastAttemptAt, DateTimeOffset.UtcNow)
			.Set(d => d.LeaseExpiresAt, null)
			.Unset(d => d.LeaseToken)
			.Inc(d => d.RetryCount, 1);

		var result = await _collection!.UpdateOneAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);

		if (result.MatchedCount == 0)
		{
			_logger.LogDebug("Lease-fenced fail rejected (term lapsed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
			return false;
		}

		LogFailedEntry(_logger, messageId, handlerType, errorMessage, null);

		return true;
	}

}
