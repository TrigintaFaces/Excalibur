// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// RabbitMQ implementation of <see cref="ITransportSubscriber"/>.
/// Uses RabbitMQ.Client v7's <see cref="AsyncEventingBasicConsumer"/> with <c>BasicConsumeAsync</c>
/// for native push-based message delivery.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="AsyncEventingBasicConsumer"/> provides a push-based consumption model where RabbitMQ
/// delivers messages to registered event handlers. This maps directly to the <see cref="ITransportSubscriber"/>
/// pattern -- the handler callback is invoked for each received message.
/// </para>
/// <para>
/// Message settlement is determined by the <see cref="MessageAction"/> returned from the handler:
/// <list type="bullet">
/// <item><see cref="MessageAction.Acknowledge"/> calls <c>BasicAckAsync</c>.</item>
/// <item><see cref="MessageAction.Reject"/> calls <c>BasicNackAsync(requeue: false)</c>.</item>
/// <item><see cref="MessageAction.Requeue"/> calls <c>BasicNackAsync(requeue: true)</c>.</item>
/// </list>
/// </para>
/// </remarks>
internal sealed partial class RabbitMqTransportSubscriber : ITransportSubscriber
{
	// CA2213: DI-injected channel is owned by the container.
	[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
		Justification = "RabbitMQ channel is injected via DI and owned by the container.")]
	private readonly IChannel _channel;

	private readonly string _queueName;
	private readonly ushort _prefetchCount;
	private readonly bool _prefetchGlobal;
	private readonly int? _maxPayloadBytes;
	private readonly ILogger _logger;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="RabbitMqTransportSubscriber"/> class.
	/// </summary>
	/// <param name="channel">The RabbitMQ channel.</param>
	/// <param name="source">The source identifier (queue name).</param>
	/// <param name="queueName">The queue name to consume from.</param>
	/// <param name="logger">The logger instance.</param>
	public RabbitMqTransportSubscriber(
		IChannel channel,
		string source,
		string queueName,
		ILogger<RabbitMqTransportSubscriber> logger)
		: this(channel, source, queueName, logger, prefetchCount: 0, prefetchGlobal: false)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="RabbitMqTransportSubscriber"/> class.
	/// </summary>
	/// <param name="channel">The RabbitMQ channel.</param>
	/// <param name="source">The source identifier (queue name).</param>
	/// <param name="queueName">The queue name to consume from.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="prefetchCount">Optional QoS prefetch count applied before subscription.</param>
	/// <param name="prefetchGlobal">Whether QoS is applied globally to the channel.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound payload length, in bytes, enforced before the body is materialized;
	/// <see langword="null"/> opts out of the size limit.
	/// </param>
	public RabbitMqTransportSubscriber(
		IChannel channel,
		string source,
		string queueName,
		ILogger<RabbitMqTransportSubscriber> logger,
		ushort prefetchCount,
		bool prefetchGlobal,
		int? maxPayloadBytes = PayloadSizeGuard.DefaultMaxPayloadBytes)
	{
		_channel = channel ?? throw new ArgumentNullException(nameof(channel));
		Source = source ?? throw new ArgumentNullException(nameof(source));
		_queueName = queueName ?? throw new ArgumentNullException(nameof(queueName));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_prefetchCount = prefetchCount;
		_prefetchGlobal = prefetchGlobal;
		_maxPayloadBytes = maxPayloadBytes;
	}

	/// <inheritdoc />
	public string Source { get; }

	/// <inheritdoc />
	public async Task SubscribeAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);

		if (_prefetchCount > 0)
		{
			await _channel.BasicQosAsync(
				prefetchSize: 0,
				prefetchCount: _prefetchCount,
				global: _prefetchGlobal,
				cancellationToken: cancellationToken).ConfigureAwait(false);
		}

		// Use a separate CTS for in-flight message processing so that handlers can
		// complete ack/nack even after the subscription token is cancelled.
		using var messageProcessingCts = new CancellationTokenSource();

		var consumer = new AsyncEventingBasicConsumer(_channel);

		consumer.ReceivedAsync += async (_, args) =>
		{
			TransportReceivedMessage received;
			try
			{
				received = ConvertToReceivedMessage(args);
			}
			catch (PayloadTooLargeException ex)
			{
				// Oversized poison message: reject to the DLX (no requeue) before it can loop.
				LogPayloadTooLargeRejected(Source, args.Body.Length, ex);
				await _channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: false, CancellationToken.None)
					.ConfigureAwait(false);
				return;
			}

			LogMessageReceived(received.DeliveryId, Source);

			try
			{
				var action = await handler(received, messageProcessingCts.Token).ConfigureAwait(false);

				switch (action)
				{
					case MessageAction.Acknowledge:
						await _channel.BasicAckAsync(args.DeliveryTag, multiple: false, messageProcessingCts.Token)
							.ConfigureAwait(false);
						LogMessageAcknowledged(received.DeliveryId, Source);
						break;

					case MessageAction.Reject:
						await _channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: false, messageProcessingCts.Token)
							.ConfigureAwait(false);
						LogMessageRejected(received.DeliveryId, Source);
						break;

					case MessageAction.Requeue:
						await _channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, messageProcessingCts.Token)
							.ConfigureAwait(false);
						LogMessageRequeued(received.DeliveryId, Source);
						break;
				}
			}
			catch (Exception ex)
			{
				LogError(received.DeliveryId, Source, ex);
				// Nack with requeue so the message becomes visible again for retry
				try
				{
					await _channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, CancellationToken.None)
						.ConfigureAwait(false);
				}
				catch (Exception nackEx)
				{
					LogError(received.DeliveryId, Source, nackEx);
				}
			}
		};

		// A channel the broker closes with a channel-level exception (403, 404, 405 or 406) is never reopened, not
		// even by the client's automatic recovery, so it delivers nothing more. The subscription then ends with an
		// error instead of waiting for ever, so the failure is visible and a reconnect decorator, which restarts a
		// subscription when it ends, can restart it. A connection loss is left to automatic recovery, which restores
		// the channel and its consumer.
		var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Task OnChannelShutdownAsync(object sender, ShutdownEventArgs args)
		{
			if (args.Initiator == ShutdownInitiator.Peer && args.ReplyCode is 403 or 404 or 405 or 406)
			{
				_ = closed.TrySetException(new InvalidOperationException(
					$"The RabbitMQ channel for '{_queueName}' was closed (initiator {args.Initiator}): {args.ReplyCode} {args.ReplyText}. The subscription has ended."));
			}

			return Task.CompletedTask;
		}

		_channel.ChannelShutdownAsync += OnChannelShutdownAsync;

		var consumerTag = await _channel.BasicConsumeAsync(
			_queueName,
			autoAck: false,
			consumer: consumer,
			cancellationToken: cancellationToken).ConfigureAwait(false);

		LogSubscriptionStarted(Source);

		try
		{
			// Until cancellation, or until the broker closes the channel.
			var cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
			if (await Task.WhenAny(cancelled, closed.Task).ConfigureAwait(false) == closed.Task)
			{
				await closed.Task.ConfigureAwait(false);
			}

			await cancelled.ConfigureAwait(false);
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			// Expected on cancellation -- fall through to stop
		}
		finally
		{
			_channel.ChannelShutdownAsync -= OnChannelShutdownAsync;

			// Cancel in-flight message processing after a grace period
			// to allow current handlers to complete ack/nack
			await messageProcessingCts.CancelAsync().ConfigureAwait(false);

			try
			{
				await _channel.BasicCancelAsync(consumerTag, noWait: false, CancellationToken.None)
					.ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				LogError("N/A", Source, ex);
			}

			LogSubscriptionStopped(Source);
		}
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IChannel))
		{
			return _channel;
		}

		return null;
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_disposed = true;
		LogDisposed(Source);
		GC.SuppressFinalize(this);
		return ValueTask.CompletedTask;
	}

	private TransportReceivedMessage ConvertToReceivedMessage(BasicDeliverEventArgs args)
	{
		// Defense-in-depth DoS guard: reject an oversized payload BEFORE materializing the body
		// (args.Body.ToArray() below). Fail-closed — throws PayloadTooLargeException, which the
		// subscription loop catches to nack the poison message (no requeue); never truncated/dropped.
		PayloadSizeGuard.EnsureWithinLimit(args.Body.Length, _maxPayloadBytes);

		var receiptHandle = $"rabbitmq:{args.DeliveryTag}";

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		if (args.BasicProperties.Headers is not null)
		{
			foreach (var header in args.BasicProperties.Headers)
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
			DeliveryId = args.BasicProperties.MessageId ?? receiptHandle,
			MessageId = RabbitMqDeliveryIdentity.MessageId(args.BasicProperties),
			Body = args.Body.ToArray(),
			ContentType = args.BasicProperties.ContentType,
			MessageType = args.BasicProperties.Type,
			CorrelationId = args.BasicProperties.CorrelationId,
			Subject = properties.TryGetValue("subject", out var subj) ? subj as string : null,
			DeliveryCount = RabbitMqDeliveryIdentity.DeliveryCount(args.BasicProperties, args.Redelivered),
			EnqueuedAt = args.BasicProperties.Timestamp.UnixTime > 0
				? DateTimeOffset.FromUnixTimeSeconds(args.BasicProperties.Timestamp.UnixTime)
				: DateTimeOffset.UtcNow,
			Source = Source,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				["rabbitmq.delivery_tag"] = args.DeliveryTag,
				["rabbitmq.exchange"] = args.Exchange,
				["rabbitmq.routing_key"] = args.RoutingKey,
				["rabbitmq.receipt_handle"] = receiptHandle,
			},
		};
	}

	[LoggerMessage(RabbitMqEventId.TransportSubscriberStarted, LogLevel.Information,
		"RabbitMQ transport subscriber: subscription started for {Source}")]
	private partial void LogSubscriptionStarted(string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberMessageReceived, LogLevel.Debug,
		"RabbitMQ transport subscriber: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberMessageAcknowledged, LogLevel.Debug,
		"RabbitMQ transport subscriber: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberMessageRejected, LogLevel.Warning,
		"RabbitMQ transport subscriber: message {MessageId} rejected from {Source}")]
	private partial void LogMessageRejected(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberMessageRequeued, LogLevel.Debug,
		"RabbitMQ transport subscriber: message {MessageId} requeued from {Source}")]
	private partial void LogMessageRequeued(string messageId, string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberError, LogLevel.Error,
		"RabbitMQ transport subscriber: error processing message {MessageId} from {Source}")]
	private partial void LogError(string messageId, string source, Exception exception);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberStopped, LogLevel.Information,
		"RabbitMQ transport subscriber: subscription stopped for {Source}")]
	private partial void LogSubscriptionStopped(string source);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberPayloadTooLarge, LogLevel.Warning,
		"RabbitMQ transport subscriber: rejected an oversized inbound payload ({PayloadBytes} bytes) from {Source} before materialization")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);

	[LoggerMessage(RabbitMqEventId.TransportSubscriberDisposed, LogLevel.Debug,
		"RabbitMQ transport subscriber disposed for {Source}")]
	private partial void LogDisposed(string source);
}
