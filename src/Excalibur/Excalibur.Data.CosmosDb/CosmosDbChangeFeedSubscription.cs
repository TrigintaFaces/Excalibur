// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Excalibur.Data.CloudNative;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

using CloudPartitionKey = Excalibur.Data.CloudNative.PartitionKey;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// Azure Cosmos DB implementation of change feed subscription.
/// </summary>
/// <typeparam name="TDocument">The document type.</typeparam>
public sealed partial class CosmosDbChangeFeedSubscription<
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TDocument>
	: IChangeFeedSubscription<TDocument>
	where TDocument : class
{
	private readonly Container _container;
	private readonly IChangeFeedOptions _options;
	private readonly ILogger _logger;
	private readonly ChangeFeedCheckpointCursor? _checkpoint;
	private readonly ChangeFeedCheckpointFailureTracker _checkpointFailures;

	// Guards _cts so a stop/start cycle can atomically retire the canceled source and install a fresh one
	// StopAsync cancels _cts, and a subsequent StartAsync must recreate it or every new
	// ReadChangesAsync would link a permanently-canceled token and yield-break immediately.
	private readonly System.Threading.Lock _ctsLock = new();
	private CancellationTokenSource _cts = new();

	private volatile bool _isActive;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="CosmosDbChangeFeedSubscription{TDocument}"/> class.
	/// </summary>
	/// <param name="container">The Cosmos DB container.</param>
	/// <param name="options">The change feed options.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="checkpointStore">
	/// Optional durable checkpoint store. When supplied, the continuation token is loaded on start and
	/// persisted after each batch so the subscription resumes across restarts instead of replaying from
	/// the configured start position. When <see langword="null"/> (default), behavior is unchanged
	/// (continuation is tracked in memory only).
	/// </param>
	public CosmosDbChangeFeedSubscription(
		Container container,
		IChangeFeedOptions options,
		ILogger logger,
		IChangeFeedCheckpointStore? checkpointStore = null)
	{
		_container = container ?? throw new ArgumentNullException(nameof(container));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		// A mocked/faked IChangeFeedOptions (e.g. a test double) does not honor the interface's default
		// implementation and reports 0 rather than the documented default of 10, so fall back explicitly
		// instead of trusting the interface value blindly.
		_checkpointFailures = new ChangeFeedCheckpointFailureTracker(
			_options.MaxConsecutiveCheckpointFailures > 0 ? _options.MaxConsecutiveCheckpointFailures : 10);

		// Stable, restart-invariant checkpoint key (NOT SubscriptionId, which carries a per-process Guid).
		// It names the logical reader: one database, one container, one document type. Two subscriptions
		// that differ in any of the three keep separate checkpoints; two that agree in all three are the
		// same reader, and the second to advance is superseded. Type.ToString() rather than FullName so a
		// generic document type's key does not carry its arguments' assembly versions.
		if (checkpointStore is not null)
		{
			_checkpoint = new ChangeFeedCheckpointCursor(
				checkpointStore, $"cf|{container.Database.Id}|{container.Id}|{typeof(TDocument)}");
		}

		SubscriptionId = $"cf-{container.Id}-{Guid.NewGuid():N}";
	}

	/// <inheritdoc/>
	public string SubscriptionId { get; }

	/// <inheritdoc/>
	public bool IsActive => _isActive && !_disposed;

	/// <inheritdoc/>
	public string? CurrentContinuationToken { get; private set; }

	/// <inheritdoc/>
	public bool IsCheckpointDegraded => _checkpointFailures.IsDegraded;

	/// <inheritdoc/>
	public TimeSpan? CheckpointLag => _checkpointFailures.CheckpointLag;

	/// <inheritdoc/>
	public Task StartAsync(CancellationToken cancellationToken)
	{
		if (_disposed)
		{
			throw new ObjectDisposedException(nameof(CosmosDbChangeFeedSubscription<>));
		}

		LogStarting(SubscriptionId);

		// Recreate the CTS if a prior StopAsync canceled it, so stop→start actually resumes.
		lock (_ctsLock)
		{
			if (_cts.IsCancellationRequested)
			{
				_cts.Dispose();
				_cts = new CancellationTokenSource();
			}
		}

		_isActive = true;
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		if (_disposed)
		{
			return;
		}

		LogStopping(SubscriptionId);
		_isActive = false;

		CancellationTokenSource cts;
		lock (_ctsLock)
		{
			cts = _cts;
		}

		await cts.CancelAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	/// <exception cref="ChangeFeedCheckpointSupersededException">
	/// Another reader of the same subscription advanced its checkpoint. This subscription has stopped; the
	/// page it had just delivered was probably also delivered by the other reader.
	/// </exception>
	public async IAsyncEnumerable<IChangeFeedEvent<TDocument>> ReadChangesAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		if (_disposed)
		{
			throw new ObjectDisposedException(nameof(CosmosDbChangeFeedSubscription<>));
		}

		CancellationTokenSource currentCts;
		lock (_ctsLock)
		{
			currentCts = _cts;
		}

		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, currentCts.Token);
		var linkedToken = linkedCts.Token;

		// Resume from the durable checkpoint (if a store is configured) before the first iterator, so a
		// restart continues where it left off instead of replaying from the configured start position.
		if (CurrentContinuationToken is null && _checkpoint is not null)
		{
			CurrentContinuationToken = await _checkpoint.LoadAsync(linkedToken).ConfigureAwait(false);
		}

		// Resolved ONCE. Re-resolving per iterator would move a Now start forward on every empty poll and
		// skip whatever was committed between the two polls; the position governs the first read only.
		var resolvedStart = ResolveStartFrom();
		var iterator = CreateChangeFeedIterator(resolvedStart);

		while (_isActive && !linkedToken.IsCancellationRequested)
		{
			if (!iterator.HasMoreResults)
			{
				// Wait before polling again
				try
				{
					await Task.Delay(_options.PollingInterval, linkedToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					yield break;
				}

				// Recreate iterator to continue from last position
				iterator = CreateChangeFeedIterator(resolvedStart);
				continue;
			}

			FeedResponse<TDocument>? response = null;
			try
			{
				response = await iterator.ReadNextAsync(linkedToken).ConfigureAwait(false);
			}
			catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotModified)
			{
				// No new changes, continue polling
				try
				{
					await Task.Delay(_options.PollingInterval, linkedToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
				{
					yield break;
				}

				continue;
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				yield break;
			}

			if (response == null || response.Count == 0)
			{
				continue;
			}

			LogReceivedBatch(SubscriptionId, response.Count);

			// Capture THIS page's "resume-after-this-page" continuation token before yielding. The durable
			// checkpoint is persisted only AFTER the consumer has processed (pulled) every document in the
			// page (post-yield, below) — never before — so a crash mid-page resumes from BEFORE the page
			// (at-least-once); persisting first would advance past unprocessed changes (at-most-once /
			// silent skip). / SA seam 17195.
			var pageContinuationToken = response.ContinuationToken;
			CurrentContinuationToken = pageContinuationToken;

			long sequenceNumber = 0;
			foreach (var document in response)
			{
				yield return new CosmosDbChangeFeedEvent<TDocument>(
					ChangeFeedEventType.Updated, // Cosmos DB change feed only reports creates and updates
					document,
					GetDocumentId(document),
					new CloudPartitionKey(GetPartitionKeyValue(document)),
					DateTimeOffset.UtcNow,
					response.ContinuationToken ?? string.Empty,
					sequenceNumber++);
			}

			// Persist AFTER the whole page has been yielded to (and processed by) the consumer, so progress
			// survives a restart without ever advancing past an unprocessed change. No-op when no store is
			// configured (in-memory-only, prior behavior).
			//
			// Fails open: a checkpoint-save failure is purely a resumption-optimization failure -- the
			// page's events were already yielded above, so it protects nothing here. The feed's
			// at-least-once guarantee already requires idempotent handlers, and losing this checkpoint only
			// widens a future restart's replay, it does not lose data. Tracked and escalated by
			// _checkpointFailures rather than left silent.
			var superseded = false;
			if (_checkpoint is not null && !string.IsNullOrEmpty(pageContinuationToken))
			{
				try
				{
					superseded = await _checkpoint.AdvanceAsync(pageContinuationToken, linkedToken).ConfigureAwait(false)
						== CheckpointAdvanceOutcome.Superseded;
					if (!superseded)
					{
						_checkpointFailures.RecordSuccess();
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					LogCheckpointSaveFailed(SubscriptionId, ex);
					if (_checkpointFailures.RecordFailure())
					{
						LogCheckpointDegraded(SubscriptionId, _checkpointFailures.ConsecutiveFailureCount);
					}
				}
			}

			// Another reader moved the checkpoint: this instance does not hold the current position, and
			// overwriting would move the stored token backwards. Stop rather than continue as the owner.
			if (superseded)
			{
				_isActive = false;
				CurrentContinuationToken = null;
				LogCheckpointSuperseded(SubscriptionId);
				throw _checkpoint!.CreateSupersededException(SubscriptionId);
			}
		}
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_isActive = false;

		CancellationTokenSource cts;
		lock (_ctsLock)
		{
			cts = _cts;
		}

		await cts.CancelAsync().ConfigureAwait(false);
		cts.Dispose();
	}

	private static string GetDocumentId(TDocument document)
	{
		var idProperty = typeof(TDocument).GetProperty("id") ?? typeof(TDocument).GetProperty("Id");
		return idProperty?.GetValue(document)?.ToString() ?? Guid.NewGuid().ToString();
	}

	private static string GetPartitionKeyValue(TDocument document)
	{
		// Try common partition key property names
		var pkProperty = typeof(TDocument).GetProperty("partitionKey")
						 ?? typeof(TDocument).GetProperty("PartitionKey")
						 ?? typeof(TDocument).GetProperty("tenantId")
						 ?? typeof(TDocument).GetProperty("TenantId")
						 ?? typeof(TDocument).GetProperty("id")
						 ?? typeof(TDocument).GetProperty("Id");

		return pkProperty?.GetValue(document)?.ToString() ?? string.Empty;
	}

	/// <summary>
	/// Translates the configured position into the SDK's start, with the durable checkpoint winning.
	/// </summary>
	/// <remarks>
	/// The checkpoint takes precedence over the position so a supplied position can never rewind a resuming
	/// subscription. Every declared position kind is translated; the final arm refuses rather than starting
	/// somewhere else, because a position this subscription cannot honour is the consumer's to resolve and
	/// quietly substituting one loses or duplicates data with nothing reporting it. That arm is reachable
	/// only for a kind added to <see cref="ChangeFeedPositionKind"/> without a case here, which is the
	/// mechanism by which the silent-substitution defect would return. Cost is per subscription start, not
	/// per change.
	/// </remarks>
	private ChangeFeedStartFrom ResolveStartFrom()
	{
		var position = _options.Position;
		return position.Kind switch
		{
			ChangeFeedPositionKind.Beginning => ChangeFeedStartFrom.Beginning(),
			ChangeFeedPositionKind.Now => ChangeFeedStartFrom.Time(DateTimeOffset.UtcNow.UtcDateTime),
			ChangeFeedPositionKind.Timestamp => ChangeFeedStartFrom.Time(position.Timestamp!.Value.UtcDateTime),
			ChangeFeedPositionKind.Continuation => ChangeFeedStartFrom.ContinuationToken(position.ContinuationToken!),
			_ => throw new NotSupportedException(
				$"{nameof(CosmosDbChangeFeedSubscription<>)} cannot start a change feed at position "
				+ $"'{position}'. It honours {nameof(ChangeFeedPositionKind.Beginning)}, "
				+ $"{nameof(ChangeFeedPositionKind.Now)}, {nameof(ChangeFeedPositionKind.Timestamp)} and "
				+ $"{nameof(ChangeFeedPositionKind.Continuation)}. Choose one of those, or a provider that "
				+ "honours this position; this subscription will not start somewhere else instead."),
		};
	}

	private FeedIterator<TDocument> CreateChangeFeedIterator(ChangeFeedStartFrom resolvedStart)
	{
		// The durable checkpoint wins over the configured position, so a supplied position can never rewind
		// a resuming subscription. Within a run the advancing token wins for the same reason.
		var startFrom = string.IsNullOrEmpty(CurrentContinuationToken)
			? resolvedStart
			: ChangeFeedStartFrom.ContinuationToken(CurrentContinuationToken);

		var requestOptions = new ChangeFeedRequestOptions { PageSizeHint = _options.MaxBatchSize };

		return _container.GetChangeFeedIterator<TDocument>(startFrom, ChangeFeedMode.Incremental, requestOptions);
	}
}

/// <summary>
/// Cosmos DB change feed event implementation.
/// </summary>
/// <typeparam name="TDocument">The document type.</typeparam>
public sealed class CosmosDbChangeFeedEvent<TDocument> : IChangeFeedEvent<TDocument>
{
	/// <summary>
	/// Initializes a new instance of the <see cref="CosmosDbChangeFeedEvent{TDocument}"/> class.
	/// </summary>
	public CosmosDbChangeFeedEvent(
		ChangeFeedEventType eventType,
		TDocument? document,
		string documentId,
		IPartitionKey partitionKey,
		DateTimeOffset timestamp,
		string continuationToken,
		long sequenceNumber)
	{
		EventType = eventType;
		Document = document;
		DocumentId = documentId;
		PartitionKey = partitionKey;
		Timestamp = timestamp;
		ContinuationToken = continuationToken;
		SequenceNumber = sequenceNumber;
	}

	/// <inheritdoc/>
	public ChangeFeedEventType EventType { get; }

	/// <inheritdoc/>
	public TDocument? Document { get; }

	/// <inheritdoc/>
	public string DocumentId { get; }

	/// <inheritdoc/>
	public IPartitionKey PartitionKey { get; }

	/// <inheritdoc/>
	public DateTimeOffset Timestamp { get; }

	/// <inheritdoc/>
	public string ContinuationToken { get; }

	/// <inheritdoc/>
	public long SequenceNumber { get; }
}
