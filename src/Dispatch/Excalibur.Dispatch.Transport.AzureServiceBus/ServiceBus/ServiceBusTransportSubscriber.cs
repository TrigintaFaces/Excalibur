// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Messaging.ServiceBus;

using Excalibur.Dispatch.Transport.AzureServiceBus;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Azure;

/// <summary>
/// Azure Service Bus implementation of <see cref="ITransportSubscriber"/>.
/// Uses <see cref="ServiceBusProcessor"/> for native push-based message delivery.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="ServiceBusProcessor"/> provides a push-based consumption model where Azure Service Bus
/// delivers messages to registered handlers. This maps directly to the <see cref="ITransportSubscriber"/>
/// pattern — the handler callback is invoked for each received message.
/// </para>
/// <para>
/// Message settlement is determined by the <see cref="MessageAction"/> returned from the handler:
/// <list type="bullet">
/// <item><see cref="MessageAction.Acknowledge"/> completes the message.</item>
/// <item><see cref="MessageAction.Reject"/> dead-letters the message.</item>
/// <item><see cref="MessageAction.Requeue"/> abandons the message for redelivery.</item>
/// </list>
/// </para>
/// </remarks>
internal sealed partial class ServiceBusTransportSubscriber : ITransportSubscriber
{
	/// <summary>
	/// The default maximum inbound-payload length (256 KiB), the Azure Service Bus standard-tier
	/// message ceiling, applied when a consumer does not configure one.
	/// </summary>
	private const int DefaultMaxPayloadBytes = 256 * 1024;

	private readonly IServiceBusProcessorSeam _processor;
	private readonly ILogger _logger;
	private readonly int? _maxPayloadBytes;
	private Func<ProcessMessageEventArgs, Task>? _messageHandler;
	private Func<ProcessErrorEventArgs, Task>? _errorHandler;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="ServiceBusTransportSubscriber"/> class.
	/// Wraps the SDK processor in a <see cref="ServiceBusProcessorAdapter"/>.
	/// </summary>
	/// <param name="processor">The Azure Service Bus processor.</param>
	/// <param name="source">The source queue or subscription name.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound-payload length in bytes enforced before body materialization, or
	/// <see langword="null"/> to opt out (unbounded). Defaults to 256 KiB.
	/// </param>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
		Justification = "Adapter is stored in _processor field and disposed via DisposeAsync.")]
	public ServiceBusTransportSubscriber(
		ServiceBusProcessor processor,
		string source,
		ILogger<ServiceBusTransportSubscriber> logger,
		int? maxPayloadBytes = DefaultMaxPayloadBytes)
		: this(CreateAdapter(processor), source, logger, maxPayloadBytes)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ServiceBusTransportSubscriber"/>
	/// class using a pre-built adapter. Used by tests to substitute the SDK via
	/// the <see cref="IServiceBusProcessorSeam"/> seam.
	/// </summary>
	/// <param name="processor">The Service Bus processor adapter.</param>
	/// <param name="source">The source queue or subscription name.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound-payload length in bytes enforced before body materialization, or
	/// <see langword="null"/> to opt out (unbounded). Defaults to 256 KiB.
	/// </param>
	internal ServiceBusTransportSubscriber(
		IServiceBusProcessorSeam processor,
		string source,
		ILogger<ServiceBusTransportSubscriber> logger,
		int? maxPayloadBytes = DefaultMaxPayloadBytes)
	{
		_processor = processor ?? throw new ArgumentNullException(nameof(processor));
		Source = source ?? throw new ArgumentNullException(nameof(source));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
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

		// Deregister previous handlers to prevent duplicate invocations on re-subscribe
		if (_messageHandler is not null)
		{
			_processor.ProcessMessageAsync -= _messageHandler;
			_processor.ProcessErrorAsync -= _errorHandler;
		}

		_messageHandler = async args =>
		{
			TransportReceivedMessage received;
			try
			{
				received = ConvertToReceivedMessage(args.Message);
			}
			catch (PayloadTooLargeException ex)
			{
				// Oversized poison message: dead-letter (no requeue) before it can loop, without
				// deserializing the body. Left abandoned it would be redelivered until its max
				// delivery count, stalling the entity.
				LogPayloadTooLargeRejected(Source, args.Message.Body.ToMemory().Length, ex);
				await args.DeadLetterMessageAsync(
						args.Message,
						deadLetterReason: "PayloadTooLarge",
						deadLetterErrorDescription: ex.Message,
						cancellationToken: args.CancellationToken)
					.ConfigureAwait(false);
				return;
			}

			LogMessageReceived(received.DeliveryId, Source);

			try
			{
				var action = await handler(received, args.CancellationToken).ConfigureAwait(false);

				switch (action)
				{
					case MessageAction.Acknowledge:
						await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
						LogMessageAcknowledged(received.DeliveryId, Source);
						break;

					case MessageAction.Reject:
						await args.DeadLetterMessageAsync(args.Message, "Rejected by handler", cancellationToken: args.CancellationToken)
							.ConfigureAwait(false);
						LogMessageRejected(received.DeliveryId, Source);
						break;

					case MessageAction.Requeue:
						await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken)
							.ConfigureAwait(false);
						LogMessageRequeued(received.DeliveryId, Source);
						break;
				}
			}
			catch (Exception ex)
			{
				LogError(received.DeliveryId, Source, ex);
				// Abandon so the message becomes visible again for retry
				await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken)
					.ConfigureAwait(false);
			}
		};

		_errorHandler = args =>
		{
			LogError(args.Identifier, Source, args.Exception);
			return Task.CompletedTask;
		};

		_processor.ProcessMessageAsync += _messageHandler;
		_processor.ProcessErrorAsync += _errorHandler;

		await _processor.StartProcessingAsync(cancellationToken).ConfigureAwait(false);
		LogSubscriptionStarted(Source);

		try
		{
			// Block until cancellation is requested
			await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			// Expected on cancellation — fall through to stop
		}
		finally
		{
			await _processor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
			LogSubscriptionStopped(Source);
		}
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IServiceBusProcessorSeam))
		{
			return _processor;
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
		await _processor.DisposeAsync().ConfigureAwait(false);
		LogDisposed(Source);
		GC.SuppressFinalize(this);
	}

	private static IServiceBusProcessorSeam CreateAdapter(ServiceBusProcessor processor)
	{
		ArgumentNullException.ThrowIfNull(processor);
		return new ServiceBusProcessorAdapter(processor);
	}

	private TransportReceivedMessage ConvertToReceivedMessage(ServiceBusReceivedMessage sbMessage)
	{
		// Defense-in-depth DoS guard: reject an oversized payload BEFORE materializing the body
		// (sbMessage.Body.ToMemory() below). Fail-closed — throws PayloadTooLargeException, which the
		// subscription handler catches to dead-letter the poison message (no requeue); never dropped.
		PayloadSizeGuard.EnsureWithinLimit(sbMessage.Body.ToMemory().Length, _maxPayloadBytes);

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (var prop in sbMessage.ApplicationProperties)
		{
			properties[prop.Key] = prop.Value;
		}

		var messageType = properties.TryGetValue("message-type", out var mt) ? mt as string : null;

		return new TransportReceivedMessage
		{
			DeliveryId = sbMessage.MessageId,
			// Set by the sender and unchanged on redelivery, so it is the key a redelivery is recognised by.
			MessageId = string.IsNullOrEmpty(sbMessage.MessageId) ? null : sbMessage.MessageId,
			Body = sbMessage.Body.ToMemory(),
			ContentType = sbMessage.ContentType,
			MessageType = messageType,
			CorrelationId = sbMessage.CorrelationId,
			Subject = sbMessage.Subject,
			DeliveryCount = sbMessage.DeliveryCount,
			EnqueuedAt = sbMessage.EnqueuedTime,
			Source = Source,
			PartitionKey = sbMessage.PartitionKey,
			MessageGroupId = sbMessage.SessionId,
			LockExpiresAt = sbMessage.LockedUntil,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				["azure.lock_token"] = sbMessage.LockToken,
				[TransportOrderingMetadata.AzureServiceBusSequenceKey] = sbMessage.SequenceNumber,
			},
		};
	}

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberStarted, LogLevel.Information,
		"Service Bus transport subscriber: subscription started for {Source}")]
	private partial void LogSubscriptionStarted(string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberMessageReceived, LogLevel.Debug,
		"Service Bus transport subscriber: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberMessageAcknowledged, LogLevel.Debug,
		"Service Bus transport subscriber: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberMessageRejected, LogLevel.Warning,
		"Service Bus transport subscriber: message {MessageId} rejected (dead-lettered) from {Source}")]
	private partial void LogMessageRejected(string messageId, string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberMessageRequeued, LogLevel.Debug,
		"Service Bus transport subscriber: message {MessageId} requeued (abandoned) from {Source}")]
	private partial void LogMessageRequeued(string messageId, string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberError, LogLevel.Error,
		"Service Bus transport subscriber: error processing message {MessageId} from {Source}")]
	private partial void LogError(string messageId, string source, Exception exception);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberStopped, LogLevel.Information,
		"Service Bus transport subscriber: subscription stopped for {Source}")]
	private partial void LogSubscriptionStopped(string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberDisposed, LogLevel.Debug,
		"Service Bus transport subscriber disposed for {Source}")]
	private partial void LogDisposed(string source);

	[LoggerMessage(AzureServiceBusEventId.TransportSubscriberPayloadTooLarge, LogLevel.Warning,
		"Service Bus transport subscriber: rejected oversized payload ({PayloadBytes} bytes) from {Source}, dead-lettered before materialization.")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);
}
