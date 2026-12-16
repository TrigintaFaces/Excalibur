// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text.Json;

using Excalibur.Data.CloudNative;
using Excalibur.Data.CosmosDb;
using Excalibur.Data.Observability;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.EventSourcing.Observability;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Excalibur.Data;

namespace Excalibur.EventSourcing.CosmosDb;

/// <summary>
/// Azure Cosmos DB implementation of the cloud-native event store.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
	"Maintainability",
	"CA1506:Avoid excessive class coupling",
	Justification = "This store already sat at the coupling limit; CloudAppendResult.CreateFailure gaining a "
		+ "required MessageFailureKind parameter put it one type over. "
		+ "The type is unavoidable -- every append-failure path in this class must now supply it, there is no "
		+ "discretionary usage to remove. Refactoring the coupling itself is a separate concern from reporting "
		+ "the classification a failed append already has to report.")]
public sealed partial class CosmosDbEventStore : IEventStore, ICloudNativeProviderInfo,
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
	/// range lacks the prefix. Expressing the probe as a range keeps it served by the container's ordered
	/// index rather than by a scan.
	/// </remarks>
	private const string TenantKeyPrefixUpperBound = "t;";

	// Set only once the legacy-document probe has come back clean. Separate from _initialized because the
	// probe is deliberately NOT on the initialisation path: it runs on the first read that comes back
	// empty, which is the first moment an unaddressable document could be mistaken for an absent one.
	private volatile bool _legacyDocumentsProbed;

	private readonly CosmosClient _cosmosClient;
	private readonly IOptions<CosmosDbEventStoreOptions> _options;

	private readonly ILogger<CosmosDbEventStore> _logger;
	private readonly ITenantContext _tenantContext;
	private readonly IChangeFeedCheckpointStore? _checkpointStore;

	private Container? _container;
	// Serialises first-time initialisation. Without it concurrent first callers each run the
	// provisioning below, and where more than one field is assigned a second caller can observe
	// a partly-built state and dereference null. Same defect class as the MongoDB stores.
	private readonly SemaphoreSlim _initLock = new(1, 1);

	// volatile: read on the fast path outside the lock.
	private volatile bool _initialized;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="CosmosDbEventStore"/> class.
	/// </summary>
	/// <param name="cosmosClient">The Cosmos DB client.</param>
	/// <param name="options">The event store options.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions events by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="checkpointStore">
	/// Optional durable change-feed checkpoint store (DI-supplied; the registered
	/// <see cref="IChangeFeedCheckpointStore"/> — in-memory default or the durable Cosmos store when the
	/// consumer opts in). Flowed into the event-store change-feed subscription so continuation survives
	/// restarts. <see langword="null"/> only for manual construction without DI (in-memory-only).
	///
	/// </param>
	public CosmosDbEventStore(
		CosmosClient cosmosClient,
		IOptions<CosmosDbEventStoreOptions> options,
		ILogger<CosmosDbEventStore> logger,
		ITenantContext tenantContext,
		IChangeFeedCheckpointStore? checkpointStore = null)
	{
		_cosmosClient = cosmosClient ?? throw new ArgumentNullException(nameof(cosmosClient));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_checkpointStore = checkpointStore;
		var partitionValidation = CosmosDbEventStoreOptionsValidator.ValidatePartitionKeyPath(_options.Value);
		if (partitionValidation.Failed)
		{
			throw new OptionsValidationException(Options.DefaultName, typeof(CosmosDbEventStoreOptions), partitionValidation.Failures);
		}
	}

	/// <summary>
	/// Classifies an append fault by its Cosmos status code: known throttling/availability statuses are
	/// transient, everything else is treated as permanent.
	/// </summary>
	/// <remarks>
	/// Does NOT take a constructor-injected <see cref="IMessageFailureClassifier"/> the way the CDC
	/// processors do: this class already sits at the CA1506 class-coupling ceiling (tracked separately), so a new constructor dependency here trades one
	/// finding for another rather than fixing anything. Cosmos exceptions always carry a status code, which
	/// is a complete enough signal on its own -- unlike a generic exception TYPE, a status code the provider
	/// itself assigned is not an "unrecognised" case needing a second opinion.
	/// </remarks>
	private static MessageFailureKind ClassifyAppendFailure(HttpStatusCode? statusCode) =>
		IsTransientStatusCode(statusCode) ? MessageFailureKind.Transient : MessageFailureKind.Permanent;

	private static bool IsTransientStatusCode(HttpStatusCode? statusCode) =>
		statusCode is HttpStatusCode.RequestTimeout
			or HttpStatusCode.TooManyRequests
			or HttpStatusCode.InternalServerError
			or HttpStatusCode.ServiceUnavailable
			or HttpStatusCode.GatewayTimeout;

	/// <inheritdoc/>
	public CloudPersistenceProviderType CloudProvider => CloudPersistenceProviderType.CosmosDb;

	/// <inheritdoc/>
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

	/// <inheritdoc/>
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

		using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType);
		try
		{
			var streamId = BuildStreamId(aggregateType, aggregateId);
			var query = new QueryDefinition("SELECT * FROM c WHERE c.streamId = @streamId AND c.id != '__excalibur_stream_head_v1__' AND c.id != '__excalibur_store_protocol_v1__' ORDER BY c.version")
				.WithParameter("@streamId", streamId);

			var events = new List<CloudStoredEvent>();
			double totalRu = 0;
			string? sessionToken = null;

			var queryOptions = new QueryRequestOptions { PartitionKey = new Microsoft.Azure.Cosmos.PartitionKey(streamId) };

			using var iterator = _container!.GetItemQueryIterator<EventDocument>(query, requestOptions: queryOptions);

			while (iterator.HasMoreResults)
			{
				var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
				totalRu += response.RequestCharge;
				sessionToken = response.Headers.Session;

				foreach (var doc in response)
				{
					events.Add(ToCloudStoredEvent(doc));
				}
			}

			if (events.Count == 0)
			{
				// An empty result is the ambiguous one: either this aggregate was never written, or it was
				// written under the untenanted key shape and is unaddressable now. Refuse before reporting
				// emptiness to a caller who would read it as a new aggregate.
				await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
			}

			LogLoadingEvents(streamId, events.Count);

			_ = (activity?.SetTag(EventSourcingTags.EventCount, events.Count));
			activity.SetOperationResult(EventSourcingTagValues.Success);

			return new CloudEventLoadResult(events, totalRu, sessionToken);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			result = WriteStoreTelemetry.Results.Failure;
			activity.RecordException(ex);
			throw;
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.CosmosDb,
				"load",
				result,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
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

		using var activity = EventSourcingActivitySource.StartLoadActivity(aggregateId, aggregateType, fromVersion);

		try
		{
			var streamId = BuildStreamId(aggregateType, aggregateId);
			var query = new QueryDefinition(
					"SELECT * FROM c WHERE c.streamId = @streamId AND c.id != '__excalibur_stream_head_v1__' AND c.id != '__excalibur_store_protocol_v1__' AND c.version > @fromVersion ORDER BY c.version")
				.WithParameter("@streamId", streamId)
				.WithParameter("@fromVersion", fromVersion);

			var events = new List<CloudStoredEvent>();
			double totalRu = 0;
			string? sessionToken = null;

			var queryOptions = new QueryRequestOptions { PartitionKey = new Microsoft.Azure.Cosmos.PartitionKey(streamId) };

			using var iterator = _container!.GetItemQueryIterator<EventDocument>(query, requestOptions: queryOptions);

			while (iterator.HasMoreResults)
			{
				var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
				totalRu += response.RequestCharge;
				sessionToken = response.Headers.Session;

				foreach (var doc in response)
				{
					events.Add(ToCloudStoredEvent(doc));
				}
			}

			_ = (activity?.SetTag(EventSourcingTags.EventCount, events.Count));
			activity.SetOperationResult(EventSourcingTagValues.Success);

			return new CloudEventLoadResult(events, totalRu, sessionToken);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			result = WriteStoreTelemetry.Results.Failure;
			activity.RecordException(ex);
			throw;
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.CosmosDb,
				"load_from_version",
				result,
				stopwatch.Elapsed);
		}
	}

	// Internal fault-injection boundary, the same role as the commit seams on the relational stores:
	// a test receives the real write as a delegate and may run it, skip it, and then throw.
	internal Func<Func<CancellationToken, Task<CloudAppendResult>>, CancellationToken, Task<CloudAppendResult>>? AppendWriteInterceptor { get; init; }

	/// <inheritdoc/>
	/// <remarks>
	/// When transactional batching is enabled, an append commits as a single atomic Cosmos DB
	/// transactional batch within the stream's partition. Cosmos DB caps a transactional batch at 100
	/// operations. One operation updates the stream head, so an append of <b>more than 99 events</b> is
	/// rejected with <see cref="EventBatchTooLargeException"/> before anything is written, rather than
	/// committed as a sequence of batches that could leave a torn prefix behind. Callers split the append
	/// into batches of at most 99 events. There is no opt-out that accepts a larger append: one existed
	/// and was removed, because its only effect was to permit a torn prefix by configuration.
	/// </remarks>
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
		var result = WriteStoreTelemetry.Results.Success;
		var streamId = BuildStreamId(aggregateType, aggregateId);
        var eventList = events.ToList();
        var eventIds = new string[eventList.Count];
        var uniqueIds = eventList.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < eventList.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(eventList[i]);
            eventIds[i] = eventList[i].EventId;
            if (uniqueIds is not null && !uniqueIds.Add(eventIds[i]))
            {
                throw new ArgumentException("An append batch must contain distinct event identifiers.", nameof(events));
            }
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(checked(expectedVersion + eventList.Count), MaximumExactVersion);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var messageId = ExtractEventId(eventIds);
		if (eventList.Count == 0)
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.CosmosDb,
				"append",
				result,
				stopwatch.Elapsed);
			return CloudAppendResult.CreateSuccess(expectedVersion, 0);
		}

		// This provider's TransactionalBatch path supports at most 99 events per atomic append.
		// It is REFUSED here, before any write.
		//
		// There is deliberately no opt-out. A configuration flag that permits a >99 append by writing
		// the events one at a time buys throughput with silent, permanent corruption: a failure partway
		// leaves a prefix with no suffix, and no later read can distinguish that from a stream that was
		// simply never written further. The caller splits into appends of at most 99 events instead,
		// and the exception below carries both numbers so that split is mechanical rather than guesswork.
		if (eventList.Count > MaximumAppendEvents)
		{
			throw new EventBatchTooLargeException(
				nameof(events),
				eventList.Count,
				MaximumAppendEvents,
				$"Cosmos DB atomic append is limited to {MaximumAppendEvents} events per call; split the batch into appends of at most {MaximumAppendEvents} events.");
		}

		using var activity = EventSourcingActivitySource.StartAppendActivity(
			aggregateId, aggregateType, eventList.Count, expectedVersion);

		LogAppendingEvents(streamId, aggregateType);

		var pk = new Microsoft.Azure.Cosmos.PartitionKey(streamId);


		try
		{
            var appendResult = await AppendAuthoritativelyAsync(streamId, aggregateId, aggregateType,
                eventList, eventIds, expectedVersion, pk, cancellationToken).ConfigureAwait(false);

			if (appendResult.Success)
			{
				_ = (activity?.SetTag(EventSourcingTags.Version, appendResult.NextExpectedVersion));
				activity.SetOperationResult(EventSourcingTagValues.Success);
			}
			else if (appendResult.IsConcurrencyConflict)
			{

				LogConcurrencyConflict(streamId, expectedVersion);
				result = WriteStoreTelemetry.Results.Conflict;
				activity.SetOperationResult(EventSourcingTagValues.ConcurrencyConflict);
			}
			else
			{
				result = WriteStoreTelemetry.Results.Failure;
				activity.SetOperationResult(EventSourcingTagValues.Failure);
			}

			return appendResult;
		}
		catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
		{
			// An escaped conflict can follow a committed write whose response was lost.
			var committed = await ReadCommittedAppendOutcomeAsync(
				streamId, aggregateId, aggregateType, pk, expectedVersion, eventIds, cancellationToken).ConfigureAwait(false);

			if (committed is { } landed)
			{
				activity.SetOperationResult(landed.Success ? EventSourcingTagValues.Success : EventSourcingTagValues.Failure);

				// RECOGNISED, not written by this call — see the pre-check branch above.
				return landed;
			}

            return CloudAppendResult.CreateUnknown("The rejected append could not be reconciled.", ex.RequestCharge, ClassifyAppendFailure(ex.StatusCode));
		}
		// Only a provider fault normalizes to a failure result. Cancellation, and any programming error
		// (a null reference, a bad argument), propagates untouched: the caller asked to stop, or the code is
		// wrong. Neither is a store outcome, and neither should be retried by a resilience pipeline.
		catch (CosmosException ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.CosmosDb,
				"append",
				messageId,
				correlationId: null);
			_logger.LogError(ex, "Failed to append events to {AggregateType}/{AggregateId}", aggregateType, aggregateId);
			activity.RecordException(ex);
			activity.SetOperationResult(EventSourcingTagValues.Failure);

            // Admission may already have issued metadata or event writes. An escaped
            // provider exception cannot prove rollback; explicit rejected-batch outcomes
            // are returned by admission itself. Cancellation/programming errors propagate.
            return CloudAppendResult.CreateUnknown(ex.Message, ex.RequestCharge, ClassifyAppendFailure(ex.StatusCode));
		}
		finally
		{
			WriteStoreTelemetry.RecordOperation(
				WriteStoreTelemetry.Stores.EventStore,
				WriteStoreTelemetry.Providers.CosmosDb,
				"append",
				result,
				stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
	public async Task<IChangeFeedSubscription<CloudStoredEvent>> SubscribeToChangesAsync(
		IChangeFeedOptions? options,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var subscription = new CosmosDbEventStoreChangeFeedSubscription(
			_container!,
			_options.Value,
			_logger,
			_checkpointStore);

		return subscription;
	}
    /// <summary>Checks every original item; missing or unreadable evidence remains uncertain.</summary>
    private async Task<CloudAppendResult?> ReadCommittedAppendOutcomeAsync(
        string streamId, string aggregateId, string aggregateType, Microsoft.Azure.Cosmos.PartitionKey pk,
        long expectedVersion, string[] eventIds, CancellationToken cancellationToken, double admissionCharge = 0)
    {
        if (eventIds.Length == 0 || eventIds.Any(string.IsNullOrWhiteSpace)) { return null; }
        var items = new (string id, Microsoft.Azure.Cosmos.PartitionKey partitionKey)[eventIds.Length];
        for (var i = 0; i < items.Length; i++) { items[i] = ($"{streamId}:{expectedVersion + i + 1}", pk); }
        try
        {
            var response = await _container!.ReadManyItemsAsync<EventDocument>(items,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var rows = response.OrderBy(static row => row.Version).ToArray();
            if (rows.Length != eventIds.Length)
            {
                return CloudAppendResult.CreateUnknown("The complete original append is not visible; reconcile before retrying.",
                    admissionCharge + response.RequestCharge, ClassifyAppendFailure(HttpStatusCode.NotFound));
            }
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (!string.Equals(row.Id, items[i].id, StringComparison.Ordinal)
                    || !string.Equals(row.StreamId, streamId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
                    || !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal)
                    || !string.Equals(row.EventId, eventIds[i], StringComparison.Ordinal)
                    || row.Version != expectedVersion + i + 1
                    || row.BatchExpectedVersion != expectedVersion || row.BatchEventCount != eventIds.Length)
                {
                    return null;
                }
            }
            // ReadMany aggregates responses and may omit a session header. Obtain a token from
            // a validated point read of the final member before advertising read-your-writes.
            var last = await _container.ReadItemAsync<EventDocument>(items[^1].id, pk,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var final = last.Resource;
            if (final is null || !string.Equals(final.Id, items[^1].id, StringComparison.Ordinal)
                || !string.Equals(final.StreamId, streamId, StringComparison.Ordinal)
                || !string.Equals(final.AggregateId, aggregateId, StringComparison.Ordinal)
                || !string.Equals(final.AggregateType, aggregateType, StringComparison.Ordinal)
                || !string.Equals(final.EventId, eventIds[^1], StringComparison.Ordinal)
                || final.Version != expectedVersion + eventIds.Length
                || final.BatchExpectedVersion != expectedVersion || final.BatchEventCount != eventIds.Length)
            {
                return CloudAppendResult.CreateUnknown("The final append witness changed during reconciliation.",
                    admissionCharge + response.RequestCharge + last.RequestCharge, ClassifyAppendFailure(HttpStatusCode.Conflict));
            }
            return CloudAppendResult.CreateAlreadyCommitted(expectedVersion + eventIds.Length,
                admissionCharge + response.RequestCharge + last.RequestCharge, last.Headers.Session);
        }
        catch (CosmosException ex)
        {
            return CloudAppendResult.CreateUnknown("The original append witness could not be read: " + ex.Message,
                admissionCharge + ex.RequestCharge, ClassifyAppendFailure(ex.StatusCode));
        }
    }


	/// <inheritdoc/>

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
        return await GetCurrentVersionForStreamAsync(streamId, aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> GetCurrentVersionForStreamAsync(string streamId, string aggregateId, string aggregateType, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _container!.ReadItemAsync<EventDocument>(HeadDocumentId,
                new Microsoft.Azure.Cosmos.PartitionKey(streamId), cancellationToken: cancellationToken).ConfigureAwait(false);
            ValidateHead(response.Resource, streamId, aggregateId, aggregateType);
            return response.Resource.Version;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            await EnsureEmptyReadIsTrustworthyAsync(cancellationToken).ConfigureAwait(false);
            return -1;
        }
    }

	// IEventStore implementation
	/// <inheritdoc/>
	async ValueTask<IReadOnlyList<StoredEvent>> IEventStore.LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		var partitionKey = new Data.CloudNative.PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await LoadAsync(aggregateId, aggregateType, partitionKey, null, cancellationToken)
			.ConfigureAwait(false);
		return result.Events.Select(ToStoredEvent).ToList();
	}

	/// <inheritdoc/>
	async ValueTask<IReadOnlyList<StoredEvent>> IEventStore.LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		var partitionKey = new Data.CloudNative.PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await LoadFromVersionAsync(aggregateId, aggregateType, partitionKey, fromVersion, null, cancellationToken)
			.ConfigureAwait(false);
		return result.Events.Select(ToStoredEvent).ToList();
	}

	/// <inheritdoc/>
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
		var partitionKey = new Data.CloudNative.PartitionKey(BuildStreamId(aggregateType, aggregateId));
		var result = await AppendAsync(aggregateId, aggregateType, partitionKey, events, expectedVersion, cancellationToken)
			.ConfigureAwait(false);

		if (result.Success)
		{
			// Cosmos DB has no store-wide global sequence across partitions/streams; global ordering is
			// unsupported for this provider, so no global first-event position is reported.
			// A successful CloudAppendResult always states the version it advanced the stream to.
			//
			// CARRY THE OUTCOME ACROSS, do not flatten it to success. This hop is the only place the
			// recognised-retry state could be lost, and a caller that must not republish from live payloads
			// reads it on the far side.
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

		// A TRANSIENT fault joins Unknown here, and must: Failed means "Nothing was written", and this
		// store cannot establish that. The terminal fault handler is a single catch over the whole
		// provider call -- no attempt index, no phase -- so it cannot separate a fault that preceded the
		// commit from a commit that landed while its acknowledgement was lost. IEventStore permits the
		// Failed assertion only where non-commit is ESTABLISHED, and a retryable status is exactly the
		// set where it is not: the driver re-runs the callback on those, and the attempt that reaches
		// this line is the one that had no re-run left to probe with. Unknown is the outcome defined for
		// that state, and the only one a caller can act on -- reconcile, rather than retry an append that
		// may already be durable.
		//
		// This reads the classification the store already computed instead of re-deriving one. The kind is
		// a REQUIRED parameter on CloudAppendResult.CreateFailure so that no failure path can omit it, and
		// it was being discarded at this boundary -- the one place a consumer reads. Using it to DECLINE
		// certainty is the direction the contract allows: "retry classification does not establish commit
		// certainty" forbids inferring certainty FROM the kind, not refusing a certainty we do not have.
		if (result.Outcome == CloudAppendOutcome.Unknown)
		{
			return AppendResult.CreateUnknown(result.ErrorMessage ?? "Append outcome could not be established.");
		}

		return AppendResult.CreateFailure(result.ErrorMessage ?? "Unknown error");
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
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
		await Task.CompletedTask.ConfigureAwait(false);
	}



	private EventDocument CreateEventDocument(
		string streamId,
		string aggregateId,
		string aggregateType,
		EventData evt,
		long version, string eventId, long batchExpectedVersion, int batchEventCount)
	{
		return new EventDocument
		{
			Id = $"{streamId}:{version}",
			StreamId = streamId,
			EventId = eventId,
            BatchExpectedVersion = batchExpectedVersion,
            BatchEventCount = batchEventCount,
			AggregateId = aggregateId,
			AggregateType = aggregateType,
			EventType = evt.EventType,
			Version = version,
			Timestamp = evt.OccurredAt,
			EventData = EventDataBytes.Of(evt.Data),
			Metadata = EventDataBytes.Of(evt.Metadata),
		};
	}

	/// <summary>
	/// Composes the Cosmos partition key for one stream, with the owning tenant as its leading segment.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The tenant is part of the stream's IDENTITY rather than a filter applied to it. A filter would scope
	/// reads while leaving two tenants sharing one document set and one version sequence, so the second
	/// tenant to use an aggregate identifier would be told it has a concurrency conflict on a stream it
	/// never wrote. Composing the key gives each tenant its own logical partition, its own documents, and
	/// its own version sequence, and makes a cross-tenant read unaddressable rather than merely filtered.
	/// </para>
	/// <para>
	/// The tenant term is total (never null, never empty): a host with no tenancy resolves the framework
	/// single-tenant default, and a genuinely untenanted row resolves the reserved untenanted sentinel. So
	/// every key carries a tenant segment and none can be produced without one.
	/// </para>
	/// </remarks>
	private string BuildStreamId(string aggregateType, string aggregateId) =>
		TenantScopedKey.Compose(
			TenantScope.FromContext(_tenantContext).TenantId, aggregateType, aggregateId);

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

	private static CloudStoredEvent ToCloudStoredEvent(EventDocument doc) =>
		new()
		{
			EventId = doc.EventId,
			AggregateId = doc.AggregateId,
			AggregateType = doc.AggregateType,
			EventType = doc.EventType,
			Version = doc.Version,
			Timestamp = doc.Timestamp,
			EventData = doc.EventData,
			Metadata = doc.Metadata,
			PartitionKeyValue = doc.StreamId,
			DocumentId = doc.Id,
			ETag = doc.ETag
		};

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

	/// <summary>
	/// Refuses when the events container still holds a document written under the untenanted key shape of an
	/// earlier release. Called only through <see cref="EnsureEmptyReadIsTrustworthyAsync"/>, which decides
	/// when it runs.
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
	/// </remarks>
	/// <param name="container">The events container to probe.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <exception cref="InvalidOperationException">
	/// The container holds at least one event document whose stream identifier carries no tenant segment.
	/// </exception>
	private async Task RefuseLegacyUntenantedDocumentsAsync(
		Container container,
		CancellationToken cancellationToken)
	{
		// SELECT VALUE yields the identifier itself, so the probe reads the same whichever serializer the
		// consumer-supplied client is configured with.
		var query = new QueryDefinition(
				"SELECT TOP 1 VALUE c.streamId FROM c WHERE c.streamId < @prefix OR c.streamId >= @upperBound")
			.WithParameter("@prefix", TenantKeyPrefix)
			.WithParameter("@upperBound", TenantKeyPrefixUpperBound);

		using var iterator = container.GetItemQueryIterator<string>(
			query,
			requestOptions: new QueryRequestOptions { MaxItemCount = 1 });

		// A cross-partition query can return an empty page while later partitions still hold results, so
		// the pages are drained rather than sampled. TOP 1 bounds the total.
		while (iterator.HasMoreResults)
		{
			var page = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
			var legacyStreamId = page.FirstOrDefault();

			if (legacyStreamId is null)
			{
				continue;
			}

			throw new InvalidOperationException(
				$"Events container '{_options.Value.EventsContainerName}' holds at least one event " +
				$"document whose stream identifier ('{legacyStreamId}') carries no tenant segment, so it " +
				$"was written by a release that stored streams without one. Those documents are " +
				$"unaddressable under the current key shape: a load of the aggregate they belong to would " +
				$"return an empty stream, and the caller would then append a second, disjoint history " +
				$"under the same identity. Nothing has been modified. Stop writers, export every event " +
				$"document preserving version order within each stream, re-key each one by prefixing " +
				$"'{TenantKeyPrefix}<tenantId>:' with the tenant that owns the aggregate, re-import, and " +
				$"start the application again.");
		}
	}

	/// <summary>
	/// Verifies, at most once per store instance, that an empty read from the events container means the
	/// stream is genuinely absent rather than merely unaddressable.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Called from every point at which this store is about to act on the ABSENCE of documents, and from
	/// nowhere else. A read that returns rows proves the container is addressable and needs no probe; only
	/// silence is ambiguous, and only silence is checked.
	/// </para>
	/// <para>
	/// Deliberately not on the initialisation path. Probing there would spend a request on every process
	/// start - on every serverless cold start, forever - to detect a condition that can only hold across a
	/// one-time upgrade, and would make the store unconstructible without a live container. Here it costs
	/// nothing at startup, nothing on a read that finds data, and at most one request per store instance.
	/// </para>
	/// <para>
	/// Unsynchronised: two concurrent first-empty-reads may both probe. The probe reads and modifies
	/// nothing, so a duplicate costs one extra request and nothing else - cheaper than serialising every
	/// empty read behind a lock. The flag is set only once the probe has come back clean, so a container
	/// that holds legacy documents refuses every call rather than only the first.
	/// </para>
	/// </remarks>
	/// <param name="cancellationToken">Cancellation token.</param>
	private async Task EnsureEmptyReadIsTrustworthyAsync(CancellationToken cancellationToken)
	{
		if (_legacyDocumentsProbed)
		{
			return;
		}

		await RefuseLegacyUntenantedDocumentsAsync(_container!, cancellationToken).ConfigureAwait(false);
		_legacyDocumentsProbed = true;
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
			// Re-check inside the lock: the winner finished while this caller waited.
			if (_initialized)
			{
				return;
			}
			var database = _cosmosClient.GetDatabase(_options.Value.DatabaseName);
            var created = false;

			if (_options.Value.CreateContainerIfNotExists)
			{
				var containerProperties = new ContainerProperties(
					_options.Value.EventsContainerName,
					_options.Value.PartitionKeyPath);

				if (_options.Value.DefaultTimeToLiveSeconds > 0)
				{
					containerProperties.DefaultTimeToLive = _options.Value.DefaultTimeToLiveSeconds;
				}

				var response = await database.CreateContainerIfNotExistsAsync(
					containerProperties,
					ThroughputProperties.CreateManualThroughput(_options.Value.ContainerThroughput),
					cancellationToken: cancellationToken).ConfigureAwait(false);

				_container = response.Container;
                created = response.StatusCode == HttpStatusCode.Created;
			}
			else
			{
				_container = database.GetContainer(_options.Value.EventsContainerName);
			}

            await InitializeAdmissionProtocolAsync(created, cancellationToken).ConfigureAwait(false);
			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

}

/// <summary>
/// Internal document model for Cosmos DB event storage.
/// </summary>
internal sealed class EventDocument
{
    [System.Text.Json.Serialization.JsonPropertyName("documentKind")]
    [Newtonsoft.Json.JsonProperty("documentKind")]
    public string? DocumentKind { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("ttl")]
    [Newtonsoft.Json.JsonProperty("ttl", NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeToLive { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("batchExpectedVersion")]
    [Newtonsoft.Json.JsonProperty("batchExpectedVersion")]
    public long? BatchExpectedVersion { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("batchEventCount")]
    [Newtonsoft.Json.JsonProperty("batchEventCount")]
    public int? BatchEventCount { get; set; }

	/// <summary>
	/// Gets or sets the document ID.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("id")]
	[Newtonsoft.Json.JsonProperty("id")]
	public string Id { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the stream ID (partition key).
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("streamId")]
	[Newtonsoft.Json.JsonProperty("streamId")]
	public string StreamId { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the unique event ID.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("eventId")]
	[Newtonsoft.Json.JsonProperty("eventId")]
	public string EventId { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the aggregate ID.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("aggregateId")]
	[Newtonsoft.Json.JsonProperty("aggregateId")]
	public string AggregateId { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the aggregate type.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("aggregateType")]
	[Newtonsoft.Json.JsonProperty("aggregateType")]
	public string AggregateType { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the event type.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("eventType")]
	[Newtonsoft.Json.JsonProperty("eventType")]
	public string EventType { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the event version.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("version")]
	[Newtonsoft.Json.JsonProperty("version")]
	public long Version { get; set; }

	/// <summary>
	/// Gets or sets when the event occurred.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("timestamp")]
	[Newtonsoft.Json.JsonProperty("timestamp")]
	public DateTimeOffset Timestamp { get; set; }

	/// <summary>
	/// Gets or sets the serialized event data.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("eventData")]
	[Newtonsoft.Json.JsonProperty("eventData")]
	public byte[] EventData { get; set; } = [];

	/// <summary>
	/// Gets or sets the serialized metadata.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("metadata")]
	[Newtonsoft.Json.JsonProperty("metadata")]
	public byte[]? Metadata { get; set; }

	/// <summary>
	/// Gets or sets the ETag for concurrency control.
	/// </summary>
	[System.Text.Json.Serialization.JsonPropertyName("_etag")]
	[Newtonsoft.Json.JsonProperty("_etag")]
	public string? ETag { get; set; }
}
