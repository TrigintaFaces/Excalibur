// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

using Excalibur.Data.CloudNative;
using Excalibur.Data.Firestore;
using Excalibur.Data.Observability;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.EventSourcing.Observability;

using Google.Cloud.Firestore;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Excalibur.Data;

namespace Excalibur.EventSourcing.Firestore;

/// <summary>
/// Google Cloud Firestore implementation of the event store.
/// </summary>
[SuppressMessage(
	"Maintainability",
	"CA1506:Avoid excessive class coupling",
	Justification = "Event store implementations inherently couple with many SDK and abstraction types.")]
public sealed partial class FirestoreEventStore : IEventStore, ICloudNativeProviderInfo,
	ICloudNativeEventStoreChangeFeed, IAsyncDisposable
{
	/// <summary>
	/// The leading segment every stream identifier this store writes carries, ahead of the owning tenant.
	/// </summary>
	/// <remarks>
	/// Declared once and consumed by both the key builder and the legacy-document probe, so the shape the
	/// store writes and the shape it refuses to read cannot drift apart.
	/// </remarks>
	private const string TenantKeyPrefix = "t:";

	/// <summary>
	/// Exclusive upper bound of the tenant-prefixed key range, used by the legacy-document probe.
	/// </summary>
	/// <remarks>
	/// <c>':'</c> is U+003A and <c>';'</c> is U+003B, so every identifier beginning with
	/// <see cref="TenantKeyPrefix"/> sorts inside <c>["t:", "t;")</c> and every identifier outside that
	/// range lacks the prefix. Expressing the probe as two range reads keeps it served by the automatic
	/// single-field index on <c>streamId</c> rather than by a collection scan.
	/// </remarks>
	private const string TenantKeyPrefixUpperBound = "t;";

	private readonly FirestoreEventStoreOptions _options;
	private readonly ILogger<FirestoreEventStore> _logger;
	private readonly ITenantContext _tenantContext;
	private readonly SemaphoreSlim _initLock = new(1, 1);

	private FirestoreDb? _db;
	private volatile bool _initialized;

	// Set only once the legacy-document probe has come back clean. Separate from _initialized because the
	// probe is deliberately NOT on the initialisation path: it runs on the first read that comes back empty,
	// which is the first moment an unaddressable document could be mistaken for an absent one. (The
	// injection constructor sets _initialized in its body anyway, so initialisation is not a path here.)
	private volatile bool _legacyDocumentsProbed;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="FirestoreEventStore" /> class.
	/// </summary>
	/// <param name="options"> The event store options. </param>
	/// <param name="logger"> The logger instance. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions events by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public FirestoreEventStore(
		IOptions<FirestoreEventStoreOptions> options,
		ILogger<FirestoreEventStore> logger,
		ITenantContext tenantContext)
	{
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="FirestoreEventStore" /> class with an existing database.
	/// </summary>
	/// <param name="db"> The Firestore database. </param>
	/// <param name="options"> The event store options. </param>
	/// <param name="logger"> The logger instance. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions events by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	// Both public constructors accept an ITenantContext, so DI construction would otherwise depend on which
	// of the OTHER parameters happen to be registered. This one is the injection constructor: the shipped
	// registration always registers a FirestoreDb.
	[ActivatorUtilitiesConstructor]
	public FirestoreEventStore(
		FirestoreDb db,
		IOptions<FirestoreEventStoreOptions> options,
		ILogger<FirestoreEventStore> logger,
		ITenantContext tenantContext)
	{
		_db = db ?? throw new ArgumentNullException(nameof(db));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_initialized = true;
	}

	/// <inheritdoc />
	public CloudPersistenceProviderType CloudProvider => CloudPersistenceProviderType.Firestore;

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

	/// <summary>
	/// Gets the Firestore database instance.
	/// </summary>
	internal FirestoreDb? Database => _db;

	/// <summary>
	/// Initializes the Firestore client.
	/// </summary>
	/// <param name="cancellationToken"> Cancellation token. </param>
	public async Task InitializeAsync(CancellationToken cancellationToken)
	{
		if (_initialized)
		{
			return;
		}

		await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (_initialized)
			{
				return;
			}

			LogInitializing(_options.EventsCollectionName);
			_options.Validate();

			_db = await CreateDatabaseAsync().ConfigureAwait(false);
			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

	/// <inheritdoc />
	internal async Task<CloudEventLoadResult> LoadAsync(
		string aggregateId,
		string aggregateType,
		IPartitionKey partitionKey,
		IConsistencyOptions? consistencyOptions,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(partitionKey);
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var streamId = BuildStreamId(aggregateType, aggregateId);

		using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType);

		try
		{
			var events = new List<CloudStoredEvent>();
			var query = _db!.Collection(_options.EventsCollectionName)
				.WhereEqualTo("streamId", streamId)
				.OrderBy("version");

			var snapshot = await query.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

			foreach (var doc in snapshot.Documents)
			{
				var cloudEvent = ToCloudStoredEvent(doc);
				events.Add(cloudEvent);
			}

			if (events.Count == 0)
			{
				// An empty result is the ambiguous one: either this aggregate was never written, or it was
				// written under the untenanted key shape and is unaddressable now. Refuse before reporting
				// emptiness to a caller who would read it as a new aggregate.
				await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			}

			LogLoadedEvents(streamId, events.Count);

			_ = (activity?.SetTag(EventSourcingTags.EventCount, events.Count));
			activity.SetOperationResult(EventSourcingTagValues.Success);

			return new CloudEventLoadResult(events, 0, null);
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"load");
			_logger.LogError(ex, "Error loading events for stream {StreamId}", streamId);
			throw;
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"load",
				result,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	internal async Task<CloudEventLoadResult> LoadFromVersionAsync(
		string aggregateId,
		string aggregateType,
		IPartitionKey partitionKey,
		long fromVersion,
		IConsistencyOptions? consistencyOptions,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(partitionKey);
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var streamId = BuildStreamId(aggregateType, aggregateId);

		using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType, fromVersion);

		try
		{
			var events = new List<CloudStoredEvent>();
			var query = _db!.Collection(_options.EventsCollectionName)
				.WhereEqualTo("streamId", streamId)
				.WhereGreaterThan("version", fromVersion)
				.OrderBy("version");

			var snapshot = await query.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

			foreach (var doc in snapshot.Documents)
			{
				var cloudEvent = ToCloudStoredEvent(doc);
				events.Add(cloudEvent);
			}

			_ = (activity?.SetTag(EventSourcingTags.EventCount, events.Count));
			activity.SetOperationResult(EventSourcingTagValues.Success);

			return new CloudEventLoadResult(events, 0, null);
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"load_from_version");
			_logger.LogError(ex, "Error loading events from version for stream {StreamId}", streamId);
			throw;
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"load_from_version",
				result,
				stopwatch.Elapsed);
		}
	}

	// Internal fault-injection boundary, the same role as the commit seams on the relational stores:
	// a test receives the real transaction as a delegate and may run it, skip it, and then throw.
	internal Func<Func<CancellationToken, Task>, CancellationToken, Task>? RunAppendTransactionInterceptor { get; init; }

	/// <inheritdoc />
	/// <remarks>
	/// An append commits as a single Firestore transaction, so it is all-or-nothing. Firestore caps a
	/// transaction at 500 operations and offers no larger atomic primitive, so an append of more events
	/// than <see cref="FirestoreEventStoreOptions.MaxBatchSize"/> (500 by default, and never more) is
	/// rejected with <see cref="EventBatchTooLargeException"/> before anything is written, rather than
	/// partially committed. Callers split the append into batches of at most that many events.
	/// </remarks>
	/// <exception cref="EventBatchTooLargeException">
	/// <paramref name="events"/> contains more events than this store can append atomically.
	/// </exception>
	/// <inheritdoc/>
	internal async Task<CloudAppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IPartitionKey partitionKey,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(partitionKey);
		ArgumentNullException.ThrowIfNull(events);
		var stopwatch = ValueStopwatch.StartNew();
		var operationResult = WriteStoreTelemetry.Results.Success;
		var streamId = BuildStreamId(aggregateType, aggregateId);
        var eventsList = events.ToList();
        var eventIds = new string[eventsList.Count];
        var uniqueIds = eventsList.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < eventsList.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(eventsList[i]);
            eventIds[i] = eventsList[i].EventId;
            if (uniqueIds is not null && !uniqueIds.Add(eventIds[i]))
            {
                throw new ArgumentException("An append batch must contain distinct event identifiers.", nameof(events));
            }
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -1);
        _ = checked(expectedVersion + eventsList.Count);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var messageId = ExtractEventId(eventIds);
		if (eventsList.Count == 0)
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"append",
				operationResult,
				stopwatch.Elapsed);
			return CloudAppendResult.CreateSuccess(expectedVersion, 0);
		}

        // This provider bounds each atomic append by MaxBatchSize. Size and service limits
        // can reject a smaller batch too; never split a caller's append into partial commits.
		if (eventsList.Count > _options.MaxBatchSize)
		{
			throw new EventBatchTooLargeException(
				nameof(events),
				eventsList.Count,
				_options.MaxBatchSize,
				$"Firestore atomic append is limited to {_options.MaxBatchSize} events per call; split the batch into appends of at most {_options.MaxBatchSize} events.");
		}

		LogAppendingEvents(streamId, eventsList.Count);

		if (expectedVersion < 0)
		{
			// Appending at the head of a stream asserts the stream does not exist. Unlike the other
			// providers this store proves that inside the transaction by keyed reads rather than through
			// GetCurrentVersionAsync, so the assertion has to be guarded here, or an unmigrated collection
			// would start a second, disjoint history at version 0 without any read having come back empty.
			//
			// Outside the try deliberately: the general catch below flattens an exception into a failed
			// result, and this refusal must reach the caller as a refusal.
			await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
		}

		using var activity = EventSourcingActivitySource.StartAppendActivity(
			aggregateId, aggregateType, eventsList.Count, expectedVersion);

		// Declared outside the try because the terminal handler needs it: whether a commit was ever
		// handed to the driver is the only thing that distinguishes "nothing was written" from "we
		// cannot tell", and a catch cannot see a variable scoped to the try.
		var dispatched = false;

		try
		{
			// Use transaction for optimistic concurrency
			var newVersion = expectedVersion;
			var conflictDetected = false;
			var alreadyCommittedByUs = false;
			var uncertainOutcome = false;

			// DISPATCHED THE MOMENT THE DRIVER IS CALLED, not at a commit we can see. RunTransactionAsync
			// commits INTERNALLY, so from this line on a commit may have reached the server, and no fault
			// afterwards can establish non-commit. The flag is local rather than taken from the commit
			// boundary because this method is public on ICloudNativeEventStore and cannot carry one.
			dispatched = true;

			// Routed through the interceptor so a test can place a fault on either side of a REAL
			// transaction. Without it the Unknown arm is reachable in production and unreachable in a
			// test, which is the shape of a guarantee nothing binds.
			async Task RunAppendTransactionAsync(CancellationToken token) =>
				await _db!.RunTransactionAsync(async transaction =>
			{
				// Reset per attempt: Firestore re-runs this callback when the transaction conflicts, and a
				// verdict left over from a failed attempt would outlive the attempt that produced it,
				// reporting a conflict the retry disproved -- so a successful write looks like a failure and
				// the caller retries work that already landed.
				conflictDetected = false;
				alreadyCommittedByUs = false;
				uncertainOutcome = false;
                newVersion = expectedVersion;

                // Only retries need every original slot. Fresh admission reads the first slot
                // and predecessor; Create rejects an occupied later slot atomically.
                var firstRef = _db!.Collection(_options.EventsCollectionName).Document($"{streamId}:{expectedVersion + 1}");
                var firstRead = await transaction.GetAllSnapshotsAsync([firstRef], AppendWitnessFields, token).ConfigureAwait(false);
                if (firstRead.Count != 1)
                {
                    uncertainOutcome = true;
                    return;
                }
                if (firstRead[0].Exists)
                {
                    if (!firstRead[0].Reference.Equals(firstRef)
                        || !MatchesStoredStream(firstRead[0], streamId, aggregateId, aggregateType, expectedVersion + 1))
                    {
                        throw new InvalidOperationException("The occupied append slot does not belong to the expected stream and version.");
                    }
                    var references = Enumerable.Range(0, eventIds.Length)
                        .Select(i => _db!.Collection(_options.EventsCollectionName).Document($"{streamId}:{expectedVersion + i + 1}"))
                        .ToArray();
                    var snapshots = new List<DocumentSnapshot>(eventIds.Length) { firstRead[0] };
                    if (eventIds.Length > 1)
                    {
                        snapshots.AddRange(await transaction.GetAllSnapshotsAsync(references.Skip(1), AppendWitnessFields, token).ConfigureAwait(false));
                    }
                    if (snapshots.Count != references.Length)
                    {
                        uncertainOutcome = true;
                        return;
                    }
                    // A known different original batch cannot become this operation merely by
                    // omitting its missing members. Missing metadata alone is not that proof.
                    var differentBatch = snapshots.Any(snapshot => snapshot.Exists
                        && snapshot.TryGetValue<long>("batchExpectedVersion", out var originalExpected)
                        && snapshot.TryGetValue<long>("batchEventCount", out var originalCount)
                        && (originalExpected != expectedVersion || originalCount != eventIds.Length));
                    if (differentBatch)
                    {
                        conflictDetected = true;
                        return;
                    }
                    if (snapshots.Any(static snapshot => !snapshot.Exists))
                    {
                        uncertainOutcome = true;
                        return;
                    }
                    for (var i = 0; i < snapshots.Count; i++)
                    {
                        var snapshot = snapshots[i];
                        if (!snapshot.Reference.Equals(references[i])
                            || !MatchesStoredStream(snapshot, streamId, aggregateId, aggregateType, expectedVersion + i + 1)
                            || string.IsNullOrWhiteSpace(eventIds[i])
                            || !snapshot.TryGetValue<string>("eventId", out var id) || !string.Equals(id, eventIds[i], StringComparison.Ordinal)
                            || !snapshot.TryGetValue<long>("batchExpectedVersion", out var originalExpected) || originalExpected != expectedVersion
                            || !snapshot.TryGetValue<long>("batchEventCount", out var originalCount) || originalCount != eventIds.Length)
                        {
                            conflictDetected = true;
                            return;
                        }
                    }
                    alreadyCommittedByUs = true;
                    newVersion = expectedVersion + eventIds.Length;
                    return;
                }

				if (expectedVersion >= 0)
				{
					var expectedRef = _db!.Collection(_options.EventsCollectionName)
						.Document($"{streamId}:{expectedVersion}");
					var expectedSnapshot = await transaction.GetSnapshotAsync(expectedRef, token)
						.ConfigureAwait(false);

					if (!expectedSnapshot.Exists)
					{
						conflictDetected = true;
						return;
					}
                    if (!MatchesStoredStream(expectedSnapshot, streamId, aggregateId, aggregateType, expectedVersion))
                    {
                        throw new InvalidOperationException("The predecessor does not belong to the expected stream and version.");
                    }
				}

				// Append events
				var version = expectedVersion;
				foreach (var evt in eventsList)
				{
					version++;
					var docId = $"{streamId}:{version}";
					var docRef = _db!.Collection(_options.EventsCollectionName).Document(docId);

					var data = new Dictionary<string, object>
					{
						["eventId"] = eventIds[(int)(version - expectedVersion - 1)],
                        ["batchExpectedVersion"] = expectedVersion,
                        ["batchEventCount"] = eventIds.Length,
						["streamId"] = streamId,
						["aggregateId"] = aggregateId,
						["aggregateType"] = aggregateType,
						["eventType"] = evt.EventType,
						["version"] = version,
						["timestamp"] = evt.OccurredAt.ToString("O"),
						["eventData"] = Convert.ToBase64String(evt.Data.Span)
					};

					if (evt.Metadata is { } metadata)
					{
						data["metadata"] = Convert.ToBase64String(metadata.Span);
					}

					transaction.Create(docRef, data);
				}

				newVersion = version;
			}, cancellationToken: token).ConfigureAwait(false);

			if (RunAppendTransactionInterceptor is { } intercept)
			{
				await intercept(RunAppendTransactionAsync, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				await RunAppendTransactionAsync(cancellationToken).ConfigureAwait(false);
			}

            if (uncertainOutcome)
            {
                operationResult = WriteStoreTelemetry.Results.Failure;
                activity.SetOperationResult(EventSourcingTagValues.Failure);
                return CloudAppendResult.CreateUnknown("The complete original append witness is unavailable.", 0, MessageFailureKind.Permanent);
            }

			if (alreadyCommittedByUs)
			{
				LogConcurrencyConflict(
					streamId,
					$"A prior attempt of this append committed and its acknowledgement was lost; reporting success "
						+ $"at version {newVersion} from the durable documents rather than a concurrency conflict.");
				activity.SetOperationResult(EventSourcingTagValues.Success);
				operationResult = WriteStoreTelemetry.Results.Success;

				// ALREADY-COMMITTED, NOT PLAIN SUCCESS, and the distinction is the whole reason the outcome
				// exists. The detection above is complete -- it asks by event identity whether OUR OWN earlier
				// attempt committed -- and this line then reported it with the factory that means 'this call
				// wrote these events'. Both are Success, so no caller branching on Success could tell them
				// apart, which is exactly why this survived: the conformance arm asserted only Success until it
				// was strengthened to assert the outcome, and it reddened on this line the first time it ran.
				//
				// It matters to a caller because the recognised outcome is what drives the erased-stream
				// republication refusal: a retry whose events were since erased must not be re-published as a
				// fresh append. Reporting Committed tells that caller a new append happened when none did.
				return CloudAppendResult.CreateAlreadyCommitted(newVersion, 0);
			}

            if (conflictDetected)
            {
                operationResult = WriteStoreTelemetry.Results.Conflict;
                activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
                long? actual = null;
                try { actual = await GetCurrentVersionForStreamAsync(streamId, cancellationToken).ConfigureAwait(false); }
                catch (RpcException) { /* The transaction already established the failed precondition. */ }
                return CloudAppendResult.CreateConcurrencyConflict(expectedVersion, actual, 0);
            }

			_ = (activity?.SetTag(EventSourcingTags.Version, newVersion));
			activity.SetOperationResult(EventSourcingTagValues.Success);
			operationResult = WriteStoreTelemetry.Results.Success;
			return CloudAppendResult.CreateSuccess(newVersion, 0);
		}
		// NARROW BY DESIGN. This catches only the faults the provider's own driver raises, which is a
		// closed set the driver defines -- not every exception, filtered down to those that must escape.
		// The difference matters the first time something new appears: an exclusion list is wrong by
		// default and silently converts the newcomer into an ordinary append failure, which is how a
		// cancelled append came to be reported as a store fault and retried inside a cancelled scope.
		// Everything else -- cancellation, an event type the configured resolver does not declare, a
		// programming error -- propagates, because a returned failure means "this could succeed if you
		// try again" and none of those can.
		catch (RpcException ex)
		{
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);
			operationResult = WriteStoreTelemetry.Results.Failure;
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"append",
				messageId,
				correlationId: null);
			_logger.LogError(ex, "Error appending events to stream {StreamId}", streamId);
			// Failed states that nothing was written. Once RunTransactionAsync has been called the driver
			// may have committed internally, so only the un-dispatched case can support that claim; the
			// rest is Unknown. This REPLACES the earlier mapping that keyed on the retry classification at
			// the IEventStore adapter -- that was a proxy for "the driver retried this code", a property
			// of the client library that nothing here reads, and it also left a post-commit PERMANENT
			// fault reporting Failed. The flag is the fact the proxy was standing in for.
			return dispatched
				? CloudAppendResult.CreateUnknown(ex.Message, 0, ClassifyAppendFailure(ex))
				: CloudAppendResult.CreateFailure(ex.Message, 0, ClassifyAppendFailure(ex));
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.Firestore,
				"append",
				operationResult,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async Task<IChangeFeedSubscription<CloudStoredEvent>> SubscribeToChangesAsync(
		IChangeFeedOptions? options,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var subscription = new FirestoreEventStoreListenerSubscription(
			_db!,
			_options,
			_logger);

		return subscription;
	}

	/// <inheritdoc />
	internal async Task<long> GetCurrentVersionAsync(
		string aggregateId,
		string aggregateType,
		IPartitionKey partitionKey,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(partitionKey);
        var streamId = BuildStreamId(aggregateType, aggregateId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await GetCurrentVersionForStreamAsync(streamId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> GetCurrentVersionForStreamAsync(string streamId, CancellationToken cancellationToken)
    {

		var query = _db!.Collection(_options.EventsCollectionName)
			.WhereEqualTo("streamId", streamId)
			.OrderByDescending("version")
			.Limit(1);

		var snapshot = await query.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

		if (snapshot.Count == 0)
		{
			// Reached from the conflict-reporting paths of AppendAsync, and by callers deciding whether an
			// aggregate exists at all.
			await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			return -1;
		}

		return snapshot.Documents[0].GetValue<long>("version");
	}

	#region IEventStore Explicit Implementation

	/// <inheritdoc />
	async ValueTask<IReadOnlyList<StoredEvent>> IEventStore.LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		var partitionKey = new PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await LoadAsync(aggregateId, aggregateType, partitionKey, null, cancellationToken)
			.ConfigureAwait(false);
		return result.Events.Select(ToStoredEvent).ToList();
	}

	/// <inheritdoc />
	async ValueTask<IReadOnlyList<StoredEvent>> IEventStore.LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		var partitionKey = new PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await LoadFromVersionAsync(aggregateId, aggregateType, partitionKey, fromVersion, null, cancellationToken)
			.ConfigureAwait(false);
		return result.Events.Select(ToStoredEvent).ToList();
	}

	/// <inheritdoc />
	async ValueTask<AppendResult> IEventStore.AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
		var partitionKey = new PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await AppendAsync(aggregateId, aggregateType, partitionKey, events, expectedVersion, cancellationToken)
			.ConfigureAwait(false);

		if (result.Success)
		{
			// Firestore has no store-wide global sequence across documents/streams; global ordering is
			// unsupported for this provider, so no global first-event position is reported.
			// A successful CloudAppendResult always states the version it advanced the stream to.
			//
			// CARRY THE OUTCOME ACROSS, do not flatten it to success. This store has no committed-append
			// identity probe today, so the first arm is unreachable from here — it is written anyway so
			// that adding one later cannot silently lose the state at this hop, which is exactly the
			// codomain gap the outcome discriminator exists to close.
			return result.Outcome == CloudAppendOutcome.AlreadyCommitted
				? AppendResult.CreateAlreadyCommitted(result.NextExpectedVersion!.Value, firstEventPosition: null, lastEventPosition: null)
				: AppendResult.CreateSuccess(result.NextExpectedVersion!.Value, firstEventPosition: null, lastEventPosition: null);
		}

		if (result.IsConcurrencyConflict)
		{
			// A concurrency conflict states the version it MEASURED, or nothing. Carry the null across
			// rather than dereferencing: the store may have detected the conflict without reading a
			// version, and a caller that gets null reloads instead of trusting a number nobody took.
			return AppendResult.CreateConcurrencyConflict(expectedVersion, result.NextExpectedVersion);
		}

		// Unknown is carried across unchanged. The store decides it, not this adapter.
		//
		// SUPERSEDED, quoted so anyone who absorbed it recognises it: this branch also matched
		// "result.FailureKind == MessageFailureKind.Transient", on the argument that a retryable status is
		// exactly the set where non-commit cannot be established. That argument was wrong in two ways.
		// The retry set it appealed to belongs to the DRIVER -- RunTransactionAsync is called with no
		// TransactionOptions, so the codes and attempt count are library defaults nothing here reads --
		// while the kind is OUR classification, so the test was a proxy for a fact it never measured.
		// And it left the complementary hole open: a PERMANENT fault arriving after a commit had already
		// landed still reported Failed. The store now records whether a commit was handed to the driver
		// at all, which is the fact the proxy was standing in for, so this adapter needs no inference.
		if (result.Outcome == CloudAppendOutcome.Unknown)
		{
			return AppendResult.CreateUnknown(result.ErrorMessage ?? "Append outcome could not be established.");
		}

		return AppendResult.CreateFailure(result.ErrorMessage ?? "Unknown error");
	}

	#endregion IEventStore Explicit Implementation

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_initLock?.Dispose();

		await ValueTask.CompletedTask.ConfigureAwait(false);
	}

	/// <summary>
	/// Composes the stream identifier, with the owning tenant as its leading segment. Every Firestore
	/// document id this store writes is this value plus the event's version.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The tenant is part of the stream's IDENTITY rather than a filter applied to it. A filter would scope
	/// reads while leaving two tenants sharing one document set and one version sequence, so the second
	/// tenant to use an aggregate identifier would be told it has a concurrency conflict on a stream it
	/// never wrote. Composing the key gives each tenant its own documents and its own version sequence, and
	/// makes a cross-tenant read unaddressable rather than merely filtered out.
	/// </para>
	/// <para>
	/// The tenant term is total (never null, never empty): a host with no tenancy resolves the framework
	/// single-tenant default, and a genuinely untenanted row resolves the reserved untenanted sentinel. So
	/// every key carries a tenant segment and none can be produced without one.
	/// </para>
	/// <para>
	/// The constant leading segment also keeps the composed document id clear of Firestore's reserved id
	/// shape (an id may not match <c>__.*__</c>), which the untenanted sentinel would otherwise sit inside.
	/// </para>
	/// </remarks>
	private string BuildStreamId(string aggregateType, string aggregateId)
		=> TenantScopedKey.Compose(
			TenantScope.FromContext(_tenantContext).TenantId, aggregateType, aggregateId);

	/// <summary>
	/// Classifies an append fault by its gRPC status code: known throttling/availability statuses are
	/// transient, everything else is treated as permanent.
	/// </summary>
	/// <remarks>
	/// Same transient status set as <c>Excalibur.Data.Firestore.FirestoreRetryPolicy.IsTransientStatusCode</c>
	/// (the shared Firestore provider's own retry classification), so this store's append-failure
	/// classification agrees with the same package's other retry decisions rather than re-deriving one.
	/// </remarks>
	private static MessageFailureKind ClassifyAppendFailure(RpcException exception) =>
		exception.StatusCode switch
		{
			StatusCode.Unavailable => MessageFailureKind.Transient,
			StatusCode.DeadlineExceeded => MessageFailureKind.Transient,
			StatusCode.Aborted => MessageFailureKind.Transient,
			StatusCode.ResourceExhausted => MessageFailureKind.Transient,
			StatusCode.Internal => MessageFailureKind.Transient,
			_ => MessageFailureKind.Permanent,
		};

    private static readonly FieldMask AppendWitnessFields = new("streamId", "aggregateId", "aggregateType",
        "eventId", "version", "batchExpectedVersion", "batchEventCount");

    private static bool MatchesStoredStream(DocumentSnapshot snapshot, string streamId, string aggregateId, string aggregateType, long version) =>
        snapshot.TryGetValue<string>("streamId", out var storedStream) && string.Equals(storedStream, streamId, StringComparison.Ordinal)
        && snapshot.TryGetValue<string>("aggregateId", out var storedId) && string.Equals(storedId, aggregateId, StringComparison.Ordinal)
        && snapshot.TryGetValue<string>("aggregateType", out var storedType) && string.Equals(storedType, aggregateType, StringComparison.Ordinal)
        && snapshot.TryGetValue<long>("version", out var storedVersion) && storedVersion == version;

	private static string? ExtractEventId(IEnumerable<string> eventIds)
	{
		foreach (var eventId in eventIds)
		{
			if (!string.IsNullOrWhiteSpace(eventId))
			{
				return eventId;
			}
		}

		return null;
	}

	private static StoredEvent ToStoredEvent(CloudStoredEvent cloudEvent)
	{
		var parts = global::Excalibur.Dispatch.SegmentedKey.Split(cloudEvent.PartitionKeyValue, 4);
		if (!string.Equals(parts[0], "t", StringComparison.Ordinal)
			|| string.IsNullOrWhiteSpace(parts[1])
			|| !string.Equals(parts[2], cloudEvent.AggregateType, StringComparison.Ordinal)
			|| !string.Equals(parts[3], cloudEvent.AggregateId, StringComparison.Ordinal))
		{
			throw new InvalidOperationException("Stored event partition ownership does not match its stream.");
		}

		return new StoredEvent(
			cloudEvent.EventId,
			cloudEvent.AggregateId,
			cloudEvent.AggregateType,
			cloudEvent.EventType,
			cloudEvent.EventData,
			cloudEvent.Metadata,
			cloudEvent.Version,
			cloudEvent.Timestamp)
		{
			TenantId = parts[1],
		};
	}

	private static CloudStoredEvent ToCloudStoredEvent(DocumentSnapshot doc)
	{
		var streamId = doc.GetValue<string>("streamId");

		return new CloudStoredEvent
		{
			EventId = doc.GetValue<string>("eventId"),
			AggregateId = doc.GetValue<string>("aggregateId"),
			AggregateType = doc.GetValue<string>("aggregateType"),
			EventType = doc.GetValue<string>("eventType"),
			Version = doc.GetValue<long>("version"),
			Timestamp = DateTimeOffset.Parse(doc.GetValue<string>("timestamp"), CultureInfo.InvariantCulture),
			EventData = Convert.FromBase64String(doc.GetValue<string>("eventData")),
			Metadata = doc.ContainsField("metadata") && doc.GetValue<string?>("metadata") != null
				? Convert.FromBase64String(doc.GetValue<string>("metadata"))
				: null,
			PartitionKeyValue = streamId,
			DocumentId = doc.Id
		};
	}

	private async Task<FirestoreDb> CreateDatabaseAsync()
	{
		if (!string.IsNullOrWhiteSpace(_options.EmulatorHost))
		{
			// Point this client at the emulator directly. The process-wide FIRESTORE_EMULATOR_HOST
			// variable is first-write-wins, so routing through it lets a second store silently talk to
			// another store's emulator. Endpoint and EmulatorDetection.EmulatorOnly are mutually
			// exclusive -- setting both throws -- so an explicit endpoint with insecure credentials is
			// the combination that reaches an emulator per instance.
			return await new FirestoreDbBuilder
			{
				ProjectId = _options.ProjectId ?? "test-project",
				Endpoint = _options.EmulatorHost,
				ChannelCredentials = ChannelCredentials.Insecure,
			}.BuildAsync().ConfigureAwait(false);
		}

		FirestoreDbBuilder builder;

		if (!string.IsNullOrWhiteSpace(_options.CredentialsJson))
		{
#pragma warning disable CS0618 // Obsolete CredentialsPath/JsonCredentials -- no replacement available yet
			builder = new FirestoreDbBuilder { ProjectId = _options.ProjectId, JsonCredentials = _options.CredentialsJson };
#pragma warning restore CS0618
		}
		else if (!string.IsNullOrWhiteSpace(_options.CredentialsPath))
		{
#pragma warning disable CS0618
			builder = new FirestoreDbBuilder { ProjectId = _options.ProjectId, CredentialsPath = _options.CredentialsPath };
#pragma warning restore CS0618
		}
		else
		{
			builder = new FirestoreDbBuilder { ProjectId = _options.ProjectId };
		}

		return await builder.BuildAsync().ConfigureAwait(false);
	}

	private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
	{
		if (!_initialized)
		{
			await InitializeAsync(cancellationToken).ConfigureAwait(false);
		}

		if (_db == null)
		{
			throw new InvalidOperationException("Firestore event store has not been initialized.");
		}
	}

	/// <summary>
	/// Verifies, at most once per store instance, that an empty read from the events collection means the
	/// stream is genuinely absent rather than merely unaddressable.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Called from every point at which this store is about to act on the ABSENCE of documents, and from
	/// nowhere else. A read that returns documents proves the collection is addressable and needs no probe;
	/// only silence is ambiguous, and only silence is checked.
	/// </para>
	/// <para>
	/// Deliberately not on the initialisation path, nor on the entry to every operation. Probing there would
	/// spend two range reads on every process start - on every serverless cold start, forever - to detect a
	/// condition that can only hold across a one-time upgrade, and would make the store unusable without a
	/// live collection even for operations that never read one. Here it costs nothing at startup, nothing on
	/// a read that finds documents, and at most one probe per store instance.
	/// </para>
	/// <para>
	/// Unsynchronised: two concurrent first-empty-reads may both probe. The probe reads and modifies
	/// nothing, so a duplicate costs one extra pair of range reads and nothing else - cheaper than
	/// serialising every empty read behind a lock. The flag is set only once the probe has come back clean,
	/// so a collection that holds legacy documents refuses every call rather than only the first.
	/// </para>
	/// </remarks>
	/// <param name="cancellationToken">Cancellation token.</param>
	private async Task EnsureEmptyReadIsTrustworthyAsync(CancellationToken cancellationToken)
	{
		if (_legacyDocumentsProbed)
		{
			return;
		}

		await RefuseLegacyUntenantedDocumentsAsync(cancellationToken).ConfigureAwait(false);
		_legacyDocumentsProbed = true;
	}

	/// <summary>
	/// Refuses when the events collection still holds a document written under the untenanted stream
	/// identifier of an earlier release. Called only through
	/// <see cref="EnsureEmptyReadIsTrustworthyAsync"/>, which decides when it runs.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Such a document is unaddressable under the current key shape, and the failure that follows is the
	/// worst one available: a load returns an EMPTY STREAM rather than an error, so the caller sees a new
	/// aggregate, appends at version 0, and ends holding two disjoint histories under one identity. Refusing
	/// converts that silence into a failure while every event is still intact.
	/// </para>
	/// <para>
	/// Nothing is modified. Which tenant owns an existing untenanted document is a question about the
	/// deployment rather than about the data, so it cannot be decided here; the message states the
	/// procedure instead.
	/// </para>
	/// <para>
	/// Two range reads rather than one, because Firestore has no negated prefix operator: the identifiers
	/// that lack the prefix are exactly those sorting below <see cref="TenantKeyPrefix"/> and those sorting
	/// at or above <see cref="TenantKeyPrefixUpperBound"/>. Each is limited to a single document.
	/// </para>
	/// </remarks>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <exception cref="InvalidOperationException">
	/// The collection holds at least one event document whose stream identifier carries no tenant segment.
	/// </exception>
	private async Task RefuseLegacyUntenantedDocumentsAsync(CancellationToken cancellationToken)
	{
		var collection = _db!.Collection(_options.EventsCollectionName);

		Query[] probes =
		[
			collection.WhereLessThan("streamId", TenantKeyPrefix).Limit(1),
			collection.WhereGreaterThanOrEqualTo("streamId", TenantKeyPrefixUpperBound).Limit(1)
		];

		foreach (var probe in probes)
		{
			var snapshot = await probe.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

			if (snapshot.Count == 0)
			{
				continue;
			}

			var legacyStreamId = snapshot.Documents[0].TryGetValue<string>("streamId", out var value)
				? value
				: "(unreadable)";

			throw new InvalidOperationException(
				$"Events collection '{_options.EventsCollectionName}' holds at least one event document " +
				$"whose stream identifier ('{legacyStreamId}') carries no tenant segment, so it was " +
				$"written by a release that stored streams without one. Those documents are unaddressable " +
				$"under the current key shape: a load of the aggregate they belong to would return an " +
				$"empty stream, and the caller would then append a second, disjoint history under the " +
				$"same identity. Nothing has been modified. Stop writers, export every event document " +
				$"preserving version order within each stream, re-key each one by prefixing " +
				$"'{TenantKeyPrefix}<tenantId>:' with the tenant that owns the aggregate, re-import, and " +
				$"start the application again.");
		}
	}
}
