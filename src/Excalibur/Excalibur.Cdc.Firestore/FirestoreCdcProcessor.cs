// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

using Excalibur.Cdc.Diagnostics;
using Excalibur.Dispatch;

using Google.Cloud.Firestore;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.Firestore;

/// <summary>
/// Processes Firestore CDC events using Realtime Listeners.
/// </summary>
/// <remarks>
/// <para>
/// This processor uses Firestore's push-based Realtime Listeners to capture
/// document changes. Position is tracked synthetically using document UpdateTime
/// and DocumentId for deterministic ordering.
/// </para>
/// <para>
/// Use <see cref="StartAsync"/>. <see cref="ProcessBatchAsync"/> is refused on this provider: Firestore
/// has no change log, and a manual batch over current documents cannot advance a checkpoint without
/// skipping changes.
/// </para>
/// </remarks>
[SuppressMessage(
	"Maintainability",
	"CA1506:Avoid excessive class coupling",
	Justification = "CDC processors inherently couple with many SDK and abstraction types.")]
public sealed partial class FirestoreCdcProcessor : IFirestoreCdcProcessor
{
	private readonly FirestoreDb _db;
	private readonly FirestoreCdcOptions _options;
	private readonly IFirestoreCdcStateStore _stateStore;
	private readonly ILogger<FirestoreCdcProcessor> _logger;
	private readonly Channel<FirestoreDataChangeEvent> _channel;
	private readonly Lock _positionLock = new();

	private FirestoreChangeListener? _listener;
	private FirestoreCdcPosition _currentPosition;

	/// <summary>
	/// The position a caller has durably CONFIRMED, which is what <see cref="GetCurrentPositionAsync" />
	/// publishes. Distinct from <c>_currentPosition</c>, which the listener advances to the last change it
	/// handed to a handler.
	/// </summary>
	private FirestoreCdcPosition _confirmedPosition;
	private volatile bool _isRunning;
	private volatile bool _disposed;

	// optional fatal-handoff. A fatal (non-retryable) error stops the processor loudly instead of
	// silently propagating a raw exception. _onFatalError receives the in-flight event for a
	// per-event fatal, or null for a connection/listener-level fatal.
	private readonly CdcFatalErrorHandler<FirestoreDataChangeEvent>? _onFatalError;
	private readonly IMessageFailureClassifier? _failureClassifier;
	private FirestoreDataChangeEvent? _inFlightEvent;

	/// <summary>
	/// Initializes a new instance of the <see cref="FirestoreCdcProcessor"/> class.
	/// </summary>
	/// <param name="db">The Firestore database.</param>
	/// <param name="options">The CDC options.</param>
	/// <param name="stateStore">The state store for position persistence.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="fatalErrorOptions">
	/// Optional fatal-error handling. When omitted (or its handler is <see langword="null"/>), a fatal
	/// error rethrows and stops the processor (fail-loud — never a silent infinite retry).
	/// </param>
	/// <param name="failureClassifier">
	/// Optional shared classifier deciding whether a processing error is fatal (non-retryable) or
	/// transient. When omitted, a conservative built-in fallback is used.
	/// </param>
	public FirestoreCdcProcessor(
		FirestoreDb db,
		IOptions<FirestoreCdcOptions> options,
		IFirestoreCdcStateStore stateStore,
		ILogger<FirestoreCdcProcessor> logger,
		IOptions<CdcFatalErrorOptions<FirestoreDataChangeEvent>>? fatalErrorOptions = null,
		IMessageFailureClassifier? failureClassifier = null)
	{
		ArgumentNullException.ThrowIfNull(db);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(stateStore);
		ArgumentNullException.ThrowIfNull(logger);

		var resolvedOptions = options.Value;
		resolvedOptions.Validate();

		_db = db;
		_options = resolvedOptions;
		_stateStore = stateStore;
		_logger = logger;
		_onFatalError = fatalErrorOptions?.Value.OnFatalError;
		_failureClassifier = failureClassifier;
		_currentPosition = FirestoreCdcPosition.Beginning(resolvedOptions.CollectionPath);

		_channel = Channel.CreateBounded<FirestoreDataChangeEvent>(
			new BoundedChannelOptions(_options.ChannelCapacity)
			{
				FullMode = BoundedChannelFullMode.Wait,
				SingleReader = true,
				SingleWriter = true,
			});
	}

	/// <inheritdoc/>
	public async Task StartAsync(
		Func<FirestoreDataChangeEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(eventHandler);

		await InitializePositionAsync(cancellationToken).ConfigureAwait(false);

		LogStarting(_options.ProcessorName, _options.CollectionPath);

		_isRunning = true;

		// Start the listener
		StartListener();

		// Process events from the channel
		try
		{
			await ProcessEventsAsync(eventHandler, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			await StopListenerAsync().ConfigureAwait(false);
			_isRunning = false;
		}
	}

	/// <inheritdoc/>
	public Task<int> ProcessBatchAsync(
		Func<FirestoreDataChangeEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(eventHandler);

		// REFUSED, deliberately. This provider observes current documents against a watermark, and no
		// manual traversal it ships makes that sound: paging in
		// document-id order while the watermark orders by update time reported a positive count, never
		// advanced the stored position, and passed over documents its own position had moved beyond, with no
		// error. A sound one needs every page read at one instant and costs a full collection scan per
		// call. Until that exists the call says so instead of appearing to work.
		return Task.FromException<int>(new NotSupportedException(
			$"The Firestore change processor does not support manual batches. Use {nameof(StartAsync)}, which "
			+ "follows the collection through a real-time listener and confirms each change after its handler "
			+ "returns. A manual batch over Firestore cannot advance a checkpoint without skipping changes."));
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Publishes the position a caller has durably CONFIRMED, or the resume point, never one this processor
	/// has only handed to a handler. The listener confirms each change itself after its handler returns, so
	/// this is the position a restart resumes from.
	/// </remarks>
	public Task<FirestoreCdcPosition> GetCurrentPositionAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		lock (_positionLock)
		{
			return Task.FromResult(_confirmedPosition);
		}
	}

	/// <inheritdoc/>
	public async Task ConfirmPositionAsync(
		FirestoreCdcPosition position,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(position);

		LogConfirmingPosition(_options.ProcessorName);

		var outcome = await _stateStore.SavePositionAsync(
			_options.ProcessorName,
			position,
			cancellationToken).ConfigureAwait(false);

		// AFTER the durable write, never before, AND only when the store says it took THIS position. A failed
		// save must leave the published position where it was, or the next caller reads back a confirmation
		// that does not exist in the store -- and that is just as true of a save that returned without writing
		// as of one that threw. Advanced is tested BY NAME so Unknown (the value a default produces) and any
		// outcome added later both fall on the safe side: redelivery, which the handler must already tolerate.
		if (outcome != CdcPositionSaveOutcome.Advanced)
		{
			LogCheckpointNotAdvanced(_options.ProcessorName, outcome.ToString());
			return;
		}

		lock (_positionLock)
		{
			_confirmedPosition = position;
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
		_isRunning = false;

		await StopListenerAsync().ConfigureAwait(false);
		_channel.Writer.Complete();
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_isRunning = false;

		// Do not block on async StopAsync — callers should use DisposeAsync for proper cleanup.
		// Setting _isRunning = false and _disposed = true signals the listener to stop.
		_channel.Writer.Complete();
	}

	private async Task InitializePositionAsync(CancellationToken cancellationToken)
	{
		// WRITTEN UNDER THE LOCK. These assignments used to run unsynchronised while the handler loop read
		// and wrote _currentPosition under _positionLock, and a concurrently running listener writes it too,
		// so an initialisation racing either one was a lost update.
		//
		// THE SAVED CHECKPOINT WINS. StartPosition says where a NEW consumer begins; applied on every start it
		// would discard the checkpoint, and a StartPosition of "now" would then filter out every change made
		// between the last confirm and the restart, for good.
		var savedPosition = await _stateStore.GetPositionAsync(
			_options.ProcessorName,
			cancellationToken).ConfigureAwait(false);

		if (savedPosition is not null)
		{
			LogResumingFromPosition(_options.ProcessorName);

			lock (_positionLock)
			{
				_currentPosition = savedPosition;
				_confirmedPosition = savedPosition;
			}
		}
		else if (_options.StartPosition is not null)
		{
			lock (_positionLock)
			{
				_currentPosition = _options.StartPosition;
				_confirmedPosition = _options.StartPosition;
			}
		}
		else
		{
			LogStartingFromBeginning(_options.ProcessorName);
			var beginning = FirestoreCdcPosition.Beginning(_options.CollectionPath);

			lock (_positionLock)
			{
				_currentPosition = beginning;
				_confirmedPosition = beginning;
			}
		}
	}

	private void StartListener()
	{
		var query = BuildListenerQuery();

		// The SDK's asynchronous listen overload is what lets the snapshot handler WAIT for channel
		// capacity. The synchronous overload would force either a dropped change or a blocked callback
		// thread, and the first of those is the defect this replaced.
		_listener = query.Listen(
			async (snapshot, cancellationToken) =>
			{
				try
				{
					await ProcessSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					// Shutdown, not a fault. Whatever was not written stays unwritten and, because the
					// position only advances behind a handled event, stays un-checkpointed with it.
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Error processing Firestore snapshot for CDC processor {ProcessorName}", _options.ProcessorName);
				}
			});
	}

	private async Task StopListenerAsync()
	{
		LogStopping(_options.ProcessorName);

		if (_listener is not null)
		{
			await _listener.StopAsync().ConfigureAwait(false);
			_listener = null;
		}
	}

	// What names a document in the checkpoint order and in the change handed to the handler. Within one
	// collection the id is unique. Across a collection group it is not: two documents with the same id
	// under different parents, written in one commit, would tie on (update time, id), and the second would
	// never be delivered once the first was confirmed. The full path is unique, so the group uses it.
	private string DocumentKey(DocumentSnapshot document) =>
		_options.UseCollectionGroup ? document.Reference.Path : document.Id;

	private Query BuildListenerQuery()
	{
		Query query;

		if (_options.UseCollectionGroup)
		{
			query = _db.CollectionGroup(_options.CollectionPath);
		}
		else
		{
			query = _db.Collection(_options.CollectionPath);
		}

		// The listener query orders by document id; ProcessSnapshotAsync separately orders observed
		// changes by update time and document key before handing them to the processing channel.
		query = query.OrderBy(FieldPath.DocumentId);

		return query;
	}

	/// <summary>
	/// Hands every change in a snapshot to the processing channel, waiting when the channel is full.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This waits rather than dropping, and that is the whole point.</b> The channel is bounded with
	/// <see cref="BoundedChannelFullMode.Wait"/>, but a non-blocking write does not wait — it reports
	/// failure the instant the channel is full. Treating that as an error abandoned the rest of the
	/// snapshot, and Firestore does not re-deliver it: those changes were gone, the consumer was told
	/// nothing, and a later change moved the stored position past them. Waiting applies backpressure to
	/// the listener instead, which is what a bounded channel is for.
	/// </para>
	/// <para>
	/// The position is deliberately NOT advanced here. It moves only once an event has been read from the
	/// channel and handled, so a checkpoint continues to mean every change before it was delivered.
	/// </para>
	/// </remarks>
	/// <param name="snapshot">The snapshot to process.</param>
	/// <param name="cancellationToken">Cancelled on shutdown; stops waiting for channel capacity.</param>
	private async Task ProcessSnapshotAsync(QuerySnapshot snapshot, CancellationToken cancellationToken)
	{
		if (!_isRunning || _disposed)
		{
			return;
		}

		// Hand changes over in (update time, document id) order, the order the checkpoint compares. A snapshot
		// lists them in document-id order; confirming a later-stamped change first and then crashing would
		// leave every earlier-stamped change of the snapshot behind the checkpoint, filtered out for good.
		var changes = snapshot.Changes
			.OrderBy(static c => c.Document.UpdateTime?.ToDateTimeOffset() ?? DateTimeOffset.MaxValue)
			.ThenBy(c => DocumentKey(c.Document), StringComparer.Ordinal)
			.ToList();
		if (changes.Count == 0)
		{
			return;
		}

		LogReceivedChanges(_options.ProcessorName, changes.Count);

		foreach (var change in changes)
		{
			var docSnapshot = change.Document;
			var docUpdateTime = docSnapshot.UpdateTime?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow;
			var docId = DocumentKey(docSnapshot);

			// Skip already processed documents
			if (!_currentPosition.IsAfterPosition(docUpdateTime, docId))
			{
				continue;
			}

			var newPosition = _currentPosition.WithDocument(docUpdateTime, docId);

			var changeType = change.ChangeType switch
			{
				DocumentChange.Type.Added => FirestoreDataChangeType.Added,
				DocumentChange.Type.Modified => FirestoreDataChangeType.Modified,
				DocumentChange.Type.Removed => FirestoreDataChangeType.Removed,
				_ => FirestoreDataChangeType.Modified,
			};

			FirestoreDataChangeEvent changeEvent;

			if (changeType == FirestoreDataChangeType.Removed)
			{
				changeEvent = FirestoreDataChangeEvent.CreateRemoved(
					newPosition,
					_options.CollectionPath,
					docId,
					DateTimeOffset.UtcNow);
			}
			else if (changeType == FirestoreDataChangeType.Added)
			{
				changeEvent = FirestoreDataChangeEvent.CreateAdded(
					newPosition,
					_options.CollectionPath,
					docId,
					docSnapshot.Exists ? docSnapshot.ToDictionary() : null,
					DateTimeOffset.UtcNow,
					docUpdateTime,
					docSnapshot.CreateTime?.ToDateTimeOffset());
			}
			else
			{
				changeEvent = FirestoreDataChangeEvent.CreateModified(
					newPosition,
					_options.CollectionPath,
					docId,
					docSnapshot.Exists ? docSnapshot.ToDictionary() : null,
					DateTimeOffset.UtcNow,
					docUpdateTime,
					docSnapshot.CreateTime?.ToDateTimeOffset());
			}

			await _channel.Writer.WriteAsync(changeEvent, cancellationToken).ConfigureAwait(false);
		}
	}

	private async Task ProcessEventsAsync(
		Func<FirestoreDataChangeEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken)
	{
		using var pollActivity = CdcActivitySource.StartPollActivity("Firestore");

		while (!cancellationToken.IsCancellationRequested && _isRunning)
		{
			try
			{
				var hasEvent = await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
				if (!hasEvent)
				{
					break;
				}

				var batchCount = 0;

				while (_channel.Reader.TryRead(out var changeEvent))
				{
					LogProcessingChange(changeEvent.ChangeType.ToString(), changeEvent.DocumentId);

					try
					{
						// Track the in-flight event so a fatal raised by the handler is attributed to it. The
						// durable checkpoint advance (ConfirmPositionAsync) is per-event and runs ONLY after a
						// successful handoff, so a handler throw skips it — the failed event's position is never
						// durably confirmed (at-least-once; re-delivered on restart).
						_inFlightEvent = changeEvent;
						await eventHandler(changeEvent, cancellationToken).ConfigureAwait(false);
						_inFlightEvent = null;
						batchCount++;

						// Update position
						lock (_positionLock)
						{
							_currentPosition = changeEvent.Position;
						}

						// Auto-confirm position after each successful event
						await ConfirmPositionAsync(changeEvent.Position, cancellationToken).ConfigureAwait(false);
					}
					catch (Exception ex) when (CdcFatalGuard.Decide(ex, _failureClassifier).Stop)
					{
						// a fatal (non-retryable) error — stop loud. ConfirmPositionAsync did NOT run for
						// this event (the throw is before it on the success path), so the durable checkpoint is
						// never advanced past the failing change.
						LogProcessingError(_options.ProcessorName, changeEvent.DocumentId, ex);
						LogFatalError(ex);

						if (_onFatalError is not null)
						{
							// In-flight event for a per-event fatal; null for a listener/connection-level fatal.
							await _onFatalError(ex, _inFlightEvent).ConfigureAwait(false);
							return; // handler took over → terminal; stop the consumer loop (no reconnect).
						}

						throw; // default: fail-loud — propagate and stop.
					}
					catch (Exception ex)
					{
						LogProcessingError(_options.ProcessorName, changeEvent.DocumentId, ex);
						_inFlightEvent = null;
						throw;
					}
				}

				if (batchCount > 0)
				{
					using var batchActivity = CdcActivitySource.StartProcessBatchActivity("Firestore", batchCount);
				}
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (ChannelClosedException)
			{
				break;
			}
		}
	}
}
