// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Runtime.CompilerServices;

using Excalibur.Data.CloudNative;
using Excalibur.Data.CosmosDb;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

using CloudPartitionKey = Excalibur.Data.CloudNative.PartitionKey;

namespace Excalibur.Outbox.CosmosDb;

/// <summary>
/// Cosmos DB change feed subscription for outbox messages.
/// </summary>
/// <remarks>
/// <para>
/// Delivers each unpublished message when its document is created, and again whenever the document is
/// written while still unpublished (for example when a failed send is recorded with
/// <c>IncrementRetryCountAsync</c>). A published message is not delivered.
/// </para>
/// <para>
/// This is a notification feed, not a delivery guarantee. On the default options it reads the container
/// from its start, so a message stored before the subscription started is delivered;
/// <see cref="ChangeFeedPosition.Now"/> skips the container's history instead and does not deliver
/// it. With a checkpoint store the saved position is resumed from in preference to the start position, and
/// the position saved is the last page handed to the caller, whether or not the caller sent those
/// messages. Without a checkpoint store nothing excludes a second subscription, and two subscriptions over
/// one container each deliver every message. A message whose send fails and whose document is not written
/// afterwards is not delivered again; <c>GetPendingAsync</c> finds it.
/// </para>
/// </remarks>
public sealed partial class CosmosDbOutboxChangeFeedSubscription : IChangeFeedSubscription<CloudOutboxMessage>
{
	private readonly Container _container;
	private readonly IChangeFeedOptions _options;
	private readonly ILogger _logger;
	private readonly ChangeFeedCheckpointCursor? _checkpoint;
	private readonly ChangeFeedCheckpointFailureTracker _checkpointFailures;
	private readonly CancellationTokenSource _cts = new();

	private bool _isActive;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="CosmosDbOutboxChangeFeedSubscription"/> class.
	/// </summary>
	/// <param name="container">The Cosmos DB container.</param>
	/// <param name="options">The change feed options.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="checkpointStore">
	/// Optional durable checkpoint store. When supplied, the continuation token is loaded on start and
	/// persisted after each batch so the subscription resumes across restarts instead of replaying from
	/// the configured start position. When <see langword="null"/> (default), behavior is unchanged
	/// (continuation tracked in memory only).
	/// </param>
	public CosmosDbOutboxChangeFeedSubscription(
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
		// It names the logical reader: the outbox feed of one container in one database.
		if (checkpointStore is not null)
		{
			_checkpoint = new ChangeFeedCheckpointCursor(
				checkpointStore, $"outbox-cf|{container.Database.Id}|{container.Id}");
		}

		SubscriptionId = $"outbox-cf-{Guid.NewGuid():N}";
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
			throw new ObjectDisposedException(nameof(CosmosDbOutboxChangeFeedSubscription));
		}

		LogStarting(SubscriptionId);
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
		await _cts.CancelAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	/// <exception cref="ChangeFeedCheckpointSupersededException">
	/// Another reader of the same subscription advanced its checkpoint. This subscription has stopped; the
	/// page it had just delivered was probably also delivered by the other reader.
	/// </exception>
	public async IAsyncEnumerable<IChangeFeedEvent<CloudOutboxMessage>> ReadChangesAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		if (_disposed)
		{
			throw new ObjectDisposedException(nameof(CosmosDbOutboxChangeFeedSubscription));
		}

		using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
		var linkedToken = linkedCts.Token;

		// Resume from the durable checkpoint (if configured) before the first iterator.
		if (CurrentContinuationToken is null && _checkpoint is not null)
		{
			CurrentContinuationToken = await _checkpoint.LoadAsync(linkedToken).ConfigureAwait(false);
		}

		// Resolved ONCE. Re-resolving per iterator would move a Now start forward on every empty poll and
		// skip messages staged between the two polls; the position governs the first read only.
		var resolvedStart = ResolveStartFrom();
		var iterator = CreateChangeFeedIterator(resolvedStart);

		while (_isActive && !linkedToken.IsCancellationRequested)
		{
			if (!iterator.HasMoreResults)
			{
				try
				{
					await Task.Delay(_options.PollingInterval, linkedToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					yield break;
				}

				iterator = CreateChangeFeedIterator(resolvedStart);
				continue;
			}

			FeedResponse<CosmosDbOutboxDocument>? response = null;
			try
			{
				response = await iterator.ReadNextAsync(linkedToken).ConfigureAwait(false);
			}
			catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotModified)
			{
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

			// Capture THIS page's "resume-after-this-page" continuation token before yielding; persist it
			// only AFTER the consumer has processed (pulled) the page (post-yield, below) — never before —
			// so a crash mid-page resumes from BEFORE the page (at-least-once), never advancing past
			// unprocessed changes. / SA seam 17195.
			var pageContinuationToken = response.ContinuationToken;
			CurrentContinuationToken = pageContinuationToken;

			long sequenceNumber = 0;
			foreach (var doc in response)
			{
				// Only yield unpublished messages for the outbox pattern
				if (doc.IsPublished)
				{
					continue;
				}

				var message = CosmosDbOutboxDocumentMap.FromDocument(doc);
				yield return new OutboxChangeFeedEvent(
					ChangeFeedEventType.Created,
					message,
					doc.Id,
					new CloudPartitionKey(doc.PartitionKey),
					DateTimeOffset.UtcNow,
					response.ContinuationToken ?? string.Empty,
					sequenceNumber++);
			}

			// Persist AFTER the whole page has been yielded to (and processed by) the consumer, so progress
			// survives a restart without ever advancing past an unprocessed change. No-op when no store is
			// configured (prior in-memory-only behavior).
			//
			// Fails open: a checkpoint-save failure is purely a resumption-optimization failure -- the
			// page's messages were already yielded above, so it protects nothing here. The feed's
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
		await _cts.CancelAsync().ConfigureAwait(false);
		_cts.Dispose();
	}

	/// <summary>
	/// Translates the configured position into the SDK's start, refusing a position it cannot honour.
	/// </summary>
	/// <remarks>
	/// Every declared position kind is translated; the final arm refuses rather than starting somewhere
	/// else. For an outbox that matters more than elsewhere: a position silently read as "now" skips
	/// messages that were already staged, and nothing downstream ever learns they were not delivered.
	/// The arm is reachable only for a kind added to <see cref="ChangeFeedPositionKind"/> with no case
	/// here. Cost is per subscription start, not per message.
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
				$"{nameof(CosmosDbOutboxChangeFeedSubscription)} cannot start the outbox change feed at "
				+ $"position '{position}'. It honours {nameof(ChangeFeedPositionKind.Beginning)}, "
				+ $"{nameof(ChangeFeedPositionKind.Now)}, {nameof(ChangeFeedPositionKind.Timestamp)} and "
				+ $"{nameof(ChangeFeedPositionKind.Continuation)}. Choose one of those; this subscription "
				+ "will not start somewhere else instead, because a start it picked for you would skip "
				+ "staged messages silently."),
		};
	}

	private FeedIterator<CosmosDbOutboxDocument> CreateChangeFeedIterator(ChangeFeedStartFrom resolvedStart)
	{
		// The durable checkpoint, and then the advancing token within a run, win over the configured
		// position so a supplied position can never rewind a resuming subscription.
		var startFrom = string.IsNullOrEmpty(CurrentContinuationToken)
			? resolvedStart
			: ChangeFeedStartFrom.ContinuationToken(CurrentContinuationToken);

		var requestOptions = new ChangeFeedRequestOptions { PageSizeHint = _options.MaxBatchSize };

		return _container.GetChangeFeedIterator<CosmosDbOutboxDocument>(startFrom, ChangeFeedMode.Incremental, requestOptions);
	}
}

/// <summary>
/// Change feed event for outbox messages.
/// </summary>
internal sealed class OutboxChangeFeedEvent : IChangeFeedEvent<CloudOutboxMessage>
{
	public OutboxChangeFeedEvent(
		ChangeFeedEventType eventType,
		CloudOutboxMessage? document,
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
	public CloudOutboxMessage? Document { get; }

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
