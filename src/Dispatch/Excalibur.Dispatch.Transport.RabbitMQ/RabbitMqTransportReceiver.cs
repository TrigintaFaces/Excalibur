// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// RabbitMQ implementation of <see cref="ITransportReceiver"/>.
/// Uses RabbitMQ.Client v7's <see cref="IChannel"/> for native message consumption via <c>BasicGetAsync</c>.
/// </summary>
/// <remarks>
/// Acknowledgment and rejection use the delivery tag stored in
/// <see cref="TransportReceivedMessage.ProviderData"/> as <c>"rabbitmq.delivery_tag"</c>.
/// </remarks>
internal sealed partial class RabbitMqTransportReceiver : ITransportReceiver
{
	private const int DefaultMaxBatchSize = 50;
	private static readonly TimeSpan DefaultMaxBatchWait = TimeSpan.FromMilliseconds(500);
	private static readonly TimeSpan EmptyPollDelay = TimeSpan.FromMilliseconds(25);

	// CA2213: DI-injected channel is owned by the container.
	[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
		Justification = "RabbitMQ channel is injected via DI and owned by the container.")]
	private readonly bool _hasDeadLetterExchange;
	private readonly TimeProvider _timeProvider;
	private readonly Func<CancellationToken, Task<IChannel>>? _channelFactory;
	private readonly Func<IChannel, CancellationToken, Task>? _ensureTopology;
	private readonly SemaphoreSlim _channelGate = new(1, 1);
	private IChannel _channel;
	private long _channelGeneration;
	private volatile bool _topologyEnsured;

	private readonly string _queueName;
	private readonly ILogger _logger;
	private readonly int? _maxPayloadBytes;
	// A delivery tag means something only on the channel that issued it, so each receipt keeps its channel.
	private readonly ConcurrentDictionary<string, (IChannel Channel, ulong Tag)> _deliveryTagCache = new(StringComparer.Ordinal);

	/// <summary>
	/// Maximum unsettled messages tracked in the delivery tag cache.
	/// Prevents unbounded memory growth if messages are received but never settled.
	/// </summary>
	private const int MaxUnsettledMessages = 10_000;

	private readonly int _maxBatchSize;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="RabbitMqTransportReceiver"/> class.
	/// </summary>
	/// <param name="channel">The RabbitMQ channel.</param>
	/// <param name="source">The source identifier (queue name).</param>
	/// <param name="queueName">The queue name to consume from.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound-payload length in bytes enforced before body materialization, or
	/// <see langword="null"/> to opt out (unbounded). Defaults to 4 MiB.
	/// </param>
	/// <param name="hasDeadLetterExchange">
	/// Whether the queue is declared with a dead-letter exchange, so a nack without requeue keeps a copy.
	/// </param>
	/// <param name="timeProvider">The clock that paces a requeue. Defaults to the system clock.</param>
	/// <param name="channelFactory">
	/// Opens a replacement channel when the current one has closed: the broker closes a channel on a refused
	/// operation, such as polling a queue that does not exist yet. Without it a closed channel stays closed.
	/// </param>
	/// <param name="ensureTopology">Declares the transport's topology on the channel before the first poll.</param>
	public RabbitMqTransportReceiver(
		IChannel channel,
		string source,
		string queueName,
		ILogger<RabbitMqTransportReceiver> logger,
		int? maxPayloadBytes = PayloadSizeGuard.DefaultMaxPayloadBytes,
		bool hasDeadLetterExchange = false,
		TimeProvider? timeProvider = null,
		Func<CancellationToken, Task<IChannel>>? channelFactory = null,
		Func<IChannel, CancellationToken, Task>? ensureTopology = null)
	{
		_channelFactory = channelFactory;
		_ensureTopology = ensureTopology;
		_hasDeadLetterExchange = hasDeadLetterExchange;
		_timeProvider = timeProvider ?? TimeProvider.System;
		_channel = channel ?? throw new ArgumentNullException(nameof(channel));
		Source = source ?? throw new ArgumentNullException(nameof(source));
		_queueName = queueName ?? throw new ArgumentNullException(nameof(queueName));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_maxPayloadBytes = maxPayloadBytes;
		_maxBatchSize = DefaultMaxBatchSize;
	}

	/// <inheritdoc />
	public string Source { get; }

	/// <inheritdoc />
	public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
	{
		try
		{
			if (maxMessages <= 0)
			{
				return [];
			}

			var (channel, generation) = await GetOpenChannelAsync(cancellationToken).ConfigureAwait(false);
			var messages = new List<TransportReceivedMessage>();
			var boundedMaxMessages = Math.Min(maxMessages, _maxBatchSize);
			var waitDeadline = DateTimeOffset.UtcNow + DefaultMaxBatchWait;

			while (messages.Count < boundedMaxMessages && !cancellationToken.IsCancellationRequested)
			{
				var result = await channel.BasicGetAsync(_queueName, autoAck: false, cancellationToken)
					.ConfigureAwait(false);

				if (result == null)
				{
					if (messages.Count > 0 || DateTimeOffset.UtcNow >= waitDeadline)
					{
						break;
					}

					await Task.Delay(EmptyPollDelay, cancellationToken).ConfigureAwait(false);
					continue;
				}

				TransportReceivedMessage received;
				try
				{
					received = ConvertToReceivedMessage(result, channel, generation);
				}
				catch (PayloadTooLargeException ex)
				{
					// Poison-message guard: an oversized payload can never be processed and, left unsettled,
					// the broker would redeliver it forever — a poison loop that stalls the queue. Nack the
					// single offending message WITHOUT requeue (→ dead-letter exchange if configured) and
					// continue the batch, rather than letting the throw abort the batch and orphan the message.
					LogPayloadTooLargeRejected(Source, result.Body.Length, ex);
					using var nackCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
					await channel.BasicNackAsync(result.DeliveryTag, multiple: false, requeue: false, nackCts.Token)
						.ConfigureAwait(false);
					continue;
				}

				messages.Add(received);
				LogMessageReceived(received.DeliveryId, Source);
			}

			return messages;
		}
		catch (Exception ex)
		{
			LogReceiveError(Source, ex);
			throw;
		}
	}

	/// <inheritdoc />
	public async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);

		try
		{
			var receiptHandle = GetReceiptHandle(message);
			if (_deliveryTagCache.TryRemove(receiptHandle, out var delivery))
			{
				// Ack must complete even during shutdown to prevent redelivery;
				// use dedicated timeout instead of caller's cancellation token
				using var ackCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				await delivery.Channel.BasicAckAsync(delivery.Tag, multiple: false, ackCts.Token)
					.ConfigureAwait(false);
				LogMessageAcknowledged(message.DeliveryId, Source);
			}
			else
			{
				throw new InvalidOperationException(
					$"Message with receipt handle '{receiptHandle}' not found in delivery tag cache.");
			}
		}
		catch (Exception ex)
		{
			LogAcknowledgeError(message.DeliveryId, Source, ex);
			throw CreateSettlementException("acknowledge", message, ex);
		}
	}

	/// <inheritdoc />
	public async Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);

		try
		{
			var receiptHandle = GetReceiptHandle(message);
			if (_deliveryTagCache.TryRemove(receiptHandle, out var delivery))
			{
				// The receipt is owned from here, so a concurrent settlement of the same delivery is refused
				// while the requeue waits its backoff.
				if (requeue)
				{
					await PaceRequeueAsync(message, cancellationToken).ConfigureAwait(false);
				}

				// Reject must complete even during shutdown to prevent redelivery;
				// use dedicated timeout instead of caller's cancellation token
				using var rejectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				await delivery.Channel.BasicNackAsync(delivery.Tag, multiple: false, requeue: requeue, rejectCts.Token)
					.ConfigureAwait(false);

				if (requeue)
				{
					LogMessageRejectedRequeue(message.DeliveryId, Source, reason ?? "no reason");
				}
				else
				{
					LogMessageRejected(message.DeliveryId, Source, reason ?? "no reason");
				}
			}
			else
			{
				throw new InvalidOperationException(
					$"Message with receipt handle '{receiptHandle}' not found in delivery tag cache.");
			}
		}
		catch (Exception ex)
		{
			LogRejectError(message.DeliveryId, Source, ex);
			throw CreateSettlementException("reject", message, ex);
		}
	}

	private static TransportSettlementException CreateSettlementException(string operation, TransportReceivedMessage message, Exception cause) =>
		new($"Failed to {operation} RabbitMQ message '{message.DeliveryId}'.", cause)
		{
			TransportName = "RabbitMQ",
			RedeliveryExpectation = TransportRedeliveryExpectation.Unspecified,
			// Settlement claims remove the receipt before native I/O; this receipt cannot be retried.
			Retryability = SettlementRetryability.Permanent,
		};

	/// <summary>
	/// Waits the redelivery backoff before a requeue: the broker cannot delay a redelivery, so an immediate
	/// requeue replays a failing message at full speed. A cancelled caller ends the wait and the requeue
	/// proceeds at once, so the message is never left unsettled by the wait.
	/// </summary>
	private async Task PaceRequeueAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		try
		{
			await Task.Delay(RedeliveryBackoff.For(message.DeliveryCount), _timeProvider, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(TransportReceiverCapabilities))
		{
			// A nack without requeue reaches the dead-letter exchange only when one is configured. Only quorum queues count deliveries, so the count is not reliable on every queue.
			return new TransportReceiverCapabilities { HasDeadLetterDestination = _hasDeadLetterExchange, ReportsDeliveryCount = false, PacesRedelivery = true };
		}

		if (serviceType == typeof(IChannel))
		{
			return _channel;
		}

		return null;
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_deliveryTagCache.Clear();

		// A receiver given a factory opened its own channels and closes the current one; a channel passed in alone is
		// the caller's.
		if (_channelFactory is not null)
		{
			try
			{
				await _channel.DisposeAsync().ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				LogReceiveError(Source, ex);
			}
		}

		_channelGate.Dispose();
		LogDisposed(Source);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Returns an open channel, replacing one the broker closed, and declares the topology before the first poll.
	/// A delivery received on a replaced channel can no longer be settled: its tag belonged to that channel, and the
	/// broker redelivers it when the channel closes.
	/// </summary>
	private async Task<(IChannel Channel, long Generation)> GetOpenChannelAsync(CancellationToken cancellationToken)
	{
		if (_channel.IsOpen && _topologyEnsured)
		{
			return (_channel, Interlocked.Read(ref _channelGeneration));
		}

		await _channelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!_channel.IsOpen && _channelFactory is not null)
			{
				LogChannelReplaced(Source, _channel.CloseReason?.ReplyText ?? "closed");
				var replaced = _channel;
				_channel = await _channelFactory(cancellationToken).ConfigureAwait(false);
				_ = Interlocked.Increment(ref _channelGeneration);

				// This receiver opened it, so it closes it; its deliveries fail to settle and are redelivered.
				try
				{
					await replaced.DisposeAsync().ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					LogReceiveError(Source, ex);
				}
			}

			if (!_topologyEnsured && _ensureTopology is not null && _channel.IsOpen)
			{
				// A consumer-only service polls before anything has published, so the receiver declares its own
				// queue rather than finding it absent.
				await _ensureTopology(_channel, cancellationToken).ConfigureAwait(false);
			}

			_topologyEnsured = true;
			return (_channel, Interlocked.Read(ref _channelGeneration));
		}
		finally
		{
			_ = _channelGate.Release();
		}
	}

	private TransportReceivedMessage ConvertToReceivedMessage(BasicGetResult result, IChannel channel, long generation)
	{
		// Defense-in-depth DoS guard: reject an oversized payload BEFORE materializing the body
		// (result.Body.ToArray() below). Fail-closed — throws PayloadTooLargeException, which the receive
		// loop catches to nack the poison message (no requeue); it never truncates or silently drops.
		PayloadSizeGuard.EnsureWithinLimit(result.Body.Length, _maxPayloadBytes);

		// Tags restart on every channel, so the handle names the channel generation too.
		var receiptHandle = $"rabbitmq:{generation}:{result.DeliveryTag}";
		_deliveryTagCache[receiptHandle] = (channel, result.DeliveryTag);

		// Warn if unsettled message count is growing beyond expected bounds.
		// This cache is bounded by consumer behavior (settled on ack/reject),
		// but if messages are received and never settled, it leaks.
		if (_deliveryTagCache.Count > MaxUnsettledMessages)
		{
			LogDeliveryTagCacheOverflow(Source, _deliveryTagCache.Count);
		}

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		if (result.BasicProperties.Headers is not null)
		{
			foreach (var header in result.BasicProperties.Headers)
			{
				properties[header.Key] = header.Value switch
				{
					byte[] bytes => Encoding.UTF8.GetString(bytes),
					_ => header.Value?.ToString() ?? string.Empty,
				};
			}
		}

		return new TransportReceivedMessage
		{
			DeliveryId = result.BasicProperties.MessageId ?? receiptHandle,
			MessageId = RabbitMqDeliveryIdentity.MessageId(result.BasicProperties),
			Body = result.Body.ToArray(),
			ContentType = result.BasicProperties.ContentType,
			MessageType = result.BasicProperties.Type,
			CorrelationId = result.BasicProperties.CorrelationId,
			Subject = properties.TryGetValue("subject", out var subj) ? subj as string : null,
			DeliveryCount = RabbitMqDeliveryIdentity.DeliveryCount(result.BasicProperties, result.Redelivered),
			EnqueuedAt = result.BasicProperties.Timestamp.UnixTime > 0
				? DateTimeOffset.FromUnixTimeSeconds(result.BasicProperties.Timestamp.UnixTime)
				: DateTimeOffset.UtcNow,
			Source = Source,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				["rabbitmq.delivery_tag"] = result.DeliveryTag,
				["rabbitmq.exchange"] = result.Exchange,
				["rabbitmq.routing_key"] = result.RoutingKey,
				["rabbitmq.receipt_handle"] = receiptHandle,
			},
		};
	}

	private static string GetReceiptHandle(TransportReceivedMessage message)
	{
		if (message.ProviderData.TryGetValue("rabbitmq.receipt_handle", out var handle) && handle is string handleStr)
		{
			return handleStr;
		}

		throw new InvalidOperationException("Message does not contain a RabbitMQ receipt handle in ProviderData.");
	}

	[LoggerMessage(RabbitMqEventId.TransportReceiverMessageReceived, LogLevel.Debug,
		"RabbitMQ transport receiver: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportReceiverChannelReplaced, LogLevel.Warning,
		"RabbitMQ transport receiver for {Source}: the channel was closed ({Reason}); opened a new one. Deliveries received on the closed channel are redelivered by the broker.")]
	private partial void LogChannelReplaced(string source, string reason);

	[LoggerMessage(RabbitMqEventId.TransportReceiverReceiveError, LogLevel.Error,
		"RabbitMQ transport receiver: failed to receive messages from {Source}")]
	private partial void LogReceiveError(string source, Exception exception);

	[LoggerMessage(RabbitMqEventId.TransportReceiverMessageAcknowledged, LogLevel.Debug,
		"RabbitMQ transport receiver: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportReceiverAcknowledgeError, LogLevel.Error,
		"RabbitMQ transport receiver: failed to acknowledge message {MessageId} from {Source}")]
	private partial void LogAcknowledgeError(string messageId, string source, Exception exception);

	[LoggerMessage(RabbitMqEventId.TransportReceiverMessageRejected, LogLevel.Warning,
		"RabbitMQ transport receiver: message {MessageId} rejected from {Source}: {Reason}")]
	private partial void LogMessageRejected(string messageId, string source, string reason);

	[LoggerMessage(RabbitMqEventId.TransportReceiverMessageRejectedRequeue, LogLevel.Debug,
		"RabbitMQ transport receiver: message {MessageId} nacked (requeue) from {Source}: {Reason}")]
	private partial void LogMessageRejectedRequeue(string messageId, string source, string reason);

	[LoggerMessage(RabbitMqEventId.TransportReceiverRejectError, LogLevel.Error,
		"RabbitMQ transport receiver: failed to reject message {MessageId} from {Source}")]
	private partial void LogRejectError(string messageId, string source, Exception exception);

	[LoggerMessage(RabbitMqEventId.TransportReceiverDisposed, LogLevel.Debug,
		"RabbitMQ transport receiver disposed for {Source}")]
	private partial void LogDisposed(string source);

	[LoggerMessage(RabbitMqEventId.TransportReceiverDeliveryTagCacheOverflow, LogLevel.Warning,
		"RabbitMQ transport receiver: delivery tag cache for {Source} has {Count} unsettled entries exceeding expected bounds. Messages may not be getting acknowledged.")]
	private partial void LogDeliveryTagCacheOverflow(string source, int count);

	[LoggerMessage(RabbitMqEventId.TransportReceiverPayloadTooLarge, LogLevel.Warning,
		"RabbitMQ transport receiver: rejected oversized payload ({PayloadBytes} bytes) from {Source} without requeue (dead-lettered if configured).")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);
}
