// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Subscriptions;

/// <summary>
/// Polling-based implementation of <see cref="IEventSubscription"/> that periodically
/// checks the event store for new events and delivers them to the registered handler.
/// </summary>
/// <remarks>
/// <para>
/// This implementation uses a configurable polling interval to detect new events.
/// Each polling run owns its stream, handler and cursor. Lifecycle operations cancel and join
/// the previous run before replacing it. Positions are process-local; delivery is at least once.
/// Lifecycle calls from polling or lifecycle callbacks (including their inherited execution contexts)
/// are rejected to prevent waiting on the caller itself. Stop and disposal wait for active store calls
/// and handlers to return; a non-cooperative callback can delay shutdown indefinitely.
/// Exceptions from the subscription logger's IsEnabled and Log callbacks are isolated from run
/// outcomes. Blocking callbacks and their side effects are not isolated; logger-factory creation
/// and scope callbacks are outside this guarantee.
/// </para>
/// <para>
/// For production systems with high throughput, consider provider-specific
/// implementations that use native change notification mechanisms (e.g.,
/// SQL Server Change Tracking, Cosmos DB Change Feed).
/// </para>
/// </remarks>
public sealed partial class EventStoreLiveSubscription : IEventSubscription, IAsyncDisposable
{
	private readonly IEventStore _eventStore;
	private readonly ITenantContext _tenantContext;
	private readonly StoredEventResolver _eventResolver;
	private readonly EventSubscriptionOptions _options;
	private readonly ILogger<EventStoreLiveSubscription> _logger;
	[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
		Justification = "The asynchronous-only lifecycle gate must remain usable by concurrent and repeated disposal. No AvailableWaitHandle is created; disposing it would race pending lifecycle callers.")]
	private readonly SemaphoreSlim _lifecycle = new(1, 1);
	private readonly AsyncLocal<bool> _executingOperation = new();
	private volatile bool _disposed;
	private PollingRun? _run;

	private sealed class PollingRun(
		IEventStoreStreamReader reader,
		KeyedTenantPartition tenant,
		int bufferSize,
		string streamId,
		string aggregateType,
		Func<IReadOnlyList<IDomainEvent>, Task> handler,
		long position,
		TimeSpan pollingInterval,
		int maxBatchSize,
		CancellationToken cancellationToken)
	{
		internal IEventStoreStreamReader Reader { get; } = reader;
		internal KeyedTenantPartition Tenant { get; } = tenant;
		internal int BufferSize { get; } = bufferSize;
		internal string StreamId { get; } = streamId;
		internal string AggregateType { get; } = aggregateType;
		internal Func<IReadOnlyList<IDomainEvent>, Task> Handler { get; } = handler;
		internal long Position { get; set; } = position;
		internal TimeSpan PollingInterval { get; } = pollingInterval;
		internal int MaxBatchSize { get; } = maxBatchSize;
		internal CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		internal Task Completion { get; set; } = Task.CompletedTask;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="EventStoreLiveSubscription"/> class.
	/// </summary>
	/// <param name="eventStore">The event store to poll for new events.</param>
	/// <param name="eventSerializer">The event serializer for deserializing stored events.</param>
	/// <param name="options">The subscription options.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="tenantContext">The tenant context governing the selected store. Its scope and the store must outlive the polling run.</param>
	/// <param name="upcastingPipeline">The pipeline every delivered versioned event is upcast through, or null to deliver events in their stored shape. Supply it when the host enables upcasting on replay, so a subscriber sees the shape aggregates and projections see.</param>
	public EventStoreLiveSubscription(
		IEventStore eventStore,
		IEventSerializer eventSerializer,
		EventSubscriptionOptions options,
		ILogger<EventStoreLiveSubscription> logger,
		ITenantContext tenantContext,
		IUpcastingPipeline? upcastingPipeline = null)
	{
		_eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_eventResolver = new StoredEventResolver(
			eventSerializer ?? throw new ArgumentNullException(nameof(eventSerializer)), upcastingPipeline);
		_options = options ?? throw new ArgumentNullException(nameof(options));
		ArgumentNullException.ThrowIfNull(logger);
		_logger = new SubscriptionLogger(logger);
	}

	// Keep diagnostics outside the run's outcome: a failure after installation must not report
	// failed startup, and a failure in an error log must not terminate the polling task.
	// The adapter preserves generated logging state without allocating a closure per log call.
	private sealed class SubscriptionLogger(ILogger<EventStoreLiveSubscription> inner) : ILogger<EventStoreLiveSubscription>
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

		public bool IsEnabled(LogLevel logLevel)
		{
			try { return inner.IsEnabled(logLevel); }
			catch (Exception) { return false; }
		}

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			try { inner.Log(logLevel, eventId, state, exception, formatter); }
			catch (Exception) { /* Do not report a diagnostic failure through the same logger. */ }
		}
	}

	/// <inheritdoc />
	public async Task SubscribeAsync(
		string streamId,
		string aggregateType,
		Func<IReadOnlyList<IDomainEvent>, Task> handler,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(handler);
		RefusePollingReentrancy();
		var tenant = KeyedTenantPartition.FromContext(_tenantContext);
		await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
		var previousOperation = _executingOperation.Value;
		_executingOperation.Value = true;
		try
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			var pollingInterval = _options.PollingInterval;
			var maxBatchSize = _options.MaxBatchSize;
			var bufferSize = _options.BufferSize;
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bufferSize, 0);
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollingInterval, TimeSpan.Zero);
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBatchSize, 0);
			var startMode = _options.StartPosition;
			var requestedPosition = _options.StartPositionValue;
			if (!Enum.IsDefined(startMode)) { throw new InvalidOperationException("The configured subscription start position is invalid."); }
			if (startMode == SubscriptionStartPosition.Position)
			{
				ArgumentOutOfRangeException.ThrowIfLessThan(requestedPosition, -1L);
			}
			var reader = _eventStore.GetService(typeof(IEventStoreStreamReader)) as IEventStoreStreamReader
				?? throw new NotSupportedException("Live subscriptions require IEventStoreStreamReader on the selected event store.");
			await StopRunAsync().ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			var startPosition = startMode switch
			{
				SubscriptionStartPosition.Beginning => -1L,
				SubscriptionStartPosition.Position => requestedPosition,
				_ => await reader.GetHeadAsync(tenant, streamId, aggregateType, cancellationToken).ConfigureAwait(false)
			};
			if (startPosition < -1) { throw new InvalidOperationException("The event store returned an invalid stream head."); }
			cancellationToken.ThrowIfCancellationRequested();
			var run = new PollingRun(reader, tenant, bufferSize, streamId, aggregateType, handler, startPosition, pollingInterval, maxBatchSize,
				cancellationToken);
			_run = run;
			run.Completion = PollForEventsAsync(run);
			LogSubscriptionStarted(streamId, startMode.ToString());
		}
		finally
		{
			_executingOperation.Value = previousOperation;
			_lifecycle.Release();
		}
	}

	/// <inheritdoc />
	public async Task UnsubscribeAsync(CancellationToken cancellationToken)
	{
		RefusePollingReentrancy();
		await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
		var previousOperation = _executingOperation.Value;
		_executingOperation.Value = true;
		try
		{
			// Once stop begins, join it even if the caller cancels. Returning before the callback
			// exits would falsely attest that delivery has stopped.
			await StopRunAsync().ConfigureAwait(false);
		}
		finally
		{
			_executingOperation.Value = previousOperation;
			_lifecycle.Release();
		}
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		RefusePollingReentrancy();
		await _lifecycle.WaitAsync().ConfigureAwait(false);
		var previousOperation = _executingOperation.Value;
		_executingOperation.Value = true;
		try
		{
			_disposed = true;
			await StopRunAsync().ConfigureAwait(false);
		}
		finally
		{
			// Keep the gate available for concurrent/idempotent disposal and late callers.
			_executingOperation.Value = previousOperation;
			_lifecycle.Release();
		}
	}

	internal void RefusePollingReentrancy()
	{
		if (_executingOperation.Value)
		{
			throw new InvalidOperationException("Subscription lifecycle operations cannot be invoked from its polling or lifecycle callbacks.");
		}
	}

	private async Task StopRunAsync()
	{
		var run = _run;
		if (run is null) { return; }
		_run = null;
		try
		{
			await run.Cancellation.CancelAsync().ConfigureAwait(false);
		}
		finally
		{
			try { await run.Completion.ConfigureAwait(false); }
			finally { run.Cancellation.Dispose(); }
		}
		LogSubscriptionStopped(run.StreamId);
	}

	private async Task PollForEventsAsync(PollingRun run)
	{
		var previousOperation = _executingOperation.Value;
		_executingOperation.Value = true;
		try
		{
			await PollRunAsync(run).ConfigureAwait(false);
		}
		finally
		{
			_executingOperation.Value = previousOperation;
		}
	}

	private async Task PollRunAsync(PollingRun run)
	{
		var cancellationToken = run.Cancellation.Token;
		while (!cancellationToken.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(run.PollingInterval, cancellationToken).ConfigureAwait(false);

				var lastPosition = run.Position;

				var events = await run.Reader.LoadPageAsync(
					run.Tenant,
					run.StreamId,
					run.AggregateType,
					lastPosition,
					run.BufferSize,
					cancellationToken).ConfigureAwait(false);

				cancellationToken.ThrowIfCancellationRequested();
				ValidatePage(run, events, lastPosition);
				if (events.Count == 0)
				{
					continue;
				}

				// Deserialize events, tracking which versions succeeded.
				// If deserialization fails for an event, we stop advancing
				// position at that point so the event is retried on next poll.
				var (domainEvents, lastSuccessfulVersion) = DeserializeEventsWithVersionTracking(events, lastPosition);

				// A batch can legitimately yield no deliverable events yet still have made progress -- every
				// event in it was an erased tombstone. Record the advanced position BEFORE returning, or the
				// next poll re-reads the same tombstones forever and the subscription is wedged just as surely
				// as if it had thrown. A batch that made no progress (the first event was poison) leaves
				// lastSuccessfulVersion at lastPosition, so nothing is skipped.
				if (domainEvents.Count == 0)
				{
					if (lastSuccessfulVersion > lastPosition)
					{
						run.Position = lastSuccessfulVersion;
					}

					continue;
				}

				// Deliver in batches
				for (var i = 0; i < domainEvents.Count; i += run.MaxBatchSize)
				{
					var batchSize = Math.Min(run.MaxBatchSize, domainEvents.Count - i);
					var batch = domainEvents.GetRange(i, batchSize);

					cancellationToken.ThrowIfCancellationRequested();
					await run.Handler(batch).ConfigureAwait(false);
				}

				// Update position only to the last successfully deserialized event version.
				// Events that failed deserialization are NOT skipped -- they will be retried.
				run.Position = lastSuccessfulVersion;

				LogEventsDelivered(run.StreamId, domainEvents.Count);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex)
			{
				LogPollingError(run.StreamId, ex);
				// Continue polling after transient errors
			}
		}
	}

	private static void ValidatePage(PollingRun run, IReadOnlyList<StoredEvent> events, long cursor)
	{
		if (events.Count > run.BufferSize)
		{
			throw new InvalidOperationException("The stream reader exceeded the requested page bound.");
		}
		foreach (var row in events)
		{
			if (row is null || cursor == long.MaxValue || row.Version != cursor + 1
				|| !string.Equals(row.TenantId, run.Tenant.TenantId, StringComparison.Ordinal)
				|| !string.Equals(row.AggregateId, run.StreamId, StringComparison.Ordinal)
				|| !string.Equals(row.AggregateType, run.AggregateType, StringComparison.Ordinal))
			{
				throw new InvalidOperationException("The stream reader returned a noncontiguous page or a different stream identity.");
			}
			cursor = row.Version;
		}
	}

	/// <summary>
	/// Deserializes stored events sequentially, stopping at the first deserialization failure.
	/// Returns the deserialized events and the version of the last successfully deserialized event.
	/// This ensures the subscription position only advances past events that were actually processed.
	/// </summary>
	private (List<IDomainEvent> Events, long LastVersion) DeserializeEventsWithVersionTracking(
		IReadOnlyList<StoredEvent> storedEvents,
		long currentPosition)
	{
		var results = new List<IDomainEvent>(storedEvents.Count);
		var lastVersion = currentPosition;

		foreach (var storedEvent in storedEvents)
		{
			// An erased (GDPR-tombstoned) event is a permanent, legitimate part of the stream: its type was
			// replaced with the reserved marker and its payload nulled, so no serializer can ever resolve it.
			// Recognize it STRUCTURALLY, before any deserialization attempt, deliver nothing for it, and
			// ADVANCE past it. Treating it as a deserialization failure stops the subscription permanently at
			// the first tombstone -- the position never advances, so every later poll re-reads the same event
			// -- which would make honouring an erasure request silently kill the subscription. Only the
			// reserved marker is skipped: every other deserialization failure still halts below, so genuine
			// corruption is never mistaken for erasure and is never silently skipped.
			if (ErasedEventMarker.IsErased(storedEvent.EventType))
			{
				LogErasedEventSkipped(storedEvent.EventId, storedEvent.Version);
				lastVersion = storedEvent.Version;
				continue;
			}

			try
			{
				var domainEvent = _eventResolver.Resolve(storedEvent)!;
				results.Add(domainEvent);
				lastVersion = storedEvent.Version;
			}
			catch (Exception ex)
			{
				LogDeserializationError(storedEvent.EventId, ex);
				// Stop processing at the first deserialization failure.
				// The position will NOT advance past this event, so it will be
				// retried on the next polling cycle.
				break;
			}
		}

		return (results, lastVersion);
	}

	#region Logging

	[LoggerMessage(EventSourcingEventId.SubscriptionStarted, LogLevel.Information,
		"Live subscription started for stream {StreamId} at position {StartPosition}")]
	private partial void LogSubscriptionStarted(string streamId, string startPosition);

	[LoggerMessage(EventSourcingEventId.SubscriptionStopped, LogLevel.Information,
		"Live subscription stopped for stream {StreamId}")]
	private partial void LogSubscriptionStopped(string streamId);

	[LoggerMessage(EventSourcingEventId.SubscriptionEventsDelivered, LogLevel.Debug,
		"Delivered {EventCount} events for stream {StreamId}")]
	private partial void LogEventsDelivered(string streamId, int eventCount);

	[LoggerMessage(EventSourcingEventId.ErasedEventSkipped, LogLevel.Debug,
		"Skipping erased (tombstoned) event {EventId} at version {Version}; advancing the subscription past it")]
	private partial void LogErasedEventSkipped(string eventId, long version);

	[LoggerMessage(EventSourcingEventId.SubscriptionPollingError, LogLevel.Error,
		"Error polling for events on stream {StreamId}")]
	private partial void LogPollingError(string streamId, Exception ex);

	[LoggerMessage(EventSourcingEventId.SubscriptionDeserializationFailed, LogLevel.Warning,
		"Failed to deserialize event {EventId}")]
	private partial void LogDeserializationError(string eventId, Exception ex);

	#endregion
}
