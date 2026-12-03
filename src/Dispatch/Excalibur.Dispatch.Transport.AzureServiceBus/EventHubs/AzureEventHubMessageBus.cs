// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.AzureServiceBus;
using Excalibur.Dispatch.Transport.AzureServiceBus.Internal;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Azure;

/// <summary>
/// Azure Event Hubs implementation of the message bus for publishing dispatch actions, events, and documents.
/// </summary>
/// <param name="producer"> The Azure Event Hub producer client for sending messages. </param>
/// <param name="serializer"> Payload serializer for message body serialization with pluggable format support. </param>
/// <param name="logger"> The logger instance for diagnostic information. </param>
/// <param name="eventHubName"> The Event Hub published to; it is the source of the CloudEvent each event carries. </param>
/// <param name="publishCloudEventAttributes"> Whether each event is also a binary-mode CloudEvent under the AMQP binding. </param>
/// <param name="cloudEventBridge"> Optional envelope-to-CloudEvent bridge; when supplied with <paramref name="cloudEventEncoder"/>, every publish is emitted as a CloudEvent instead of the native envelope format. </param>
/// <param name="cloudEventEncoder"> Optional CloudEvents encoder for <see cref="EventData"/>. </param>
/// <remarks>
/// <para>
/// This message bus uses <see cref="IPayloadSerializer"/> for message body serialization,
/// which prepends a magic byte to identify the serializer format. This enables:
/// </para>
/// <list type="bullet">
///   <item>Automatic format detection during deserialization</item>
///   <item>Seamless migration between serializers</item>
///   <item>Multi-format support within the same event hub</item>
/// </list>
/// <para>
/// See the pluggable serialization architecture documentation for details.
/// </para>
/// </remarks>
internal sealed partial class AzureEventHubMessageBus(
	IEventHubProducer producer,
	IPayloadSerializer serializer,
	ILogger<AzureEventHubMessageBus> logger,
	string eventHubName,
	bool publishCloudEventAttributes = true,
	IEnvelopeCloudEventBridge? cloudEventBridge = null,
	ICloudEventEncoder<EventData>? cloudEventEncoder = null) : IMessageBus, IAsyncDisposable
{

	/// <summary>
	/// Publishes a dispatch action to the Event Hub.
	/// </summary>
	/// <param name="action"> The dispatch action to publish. </param>
	/// <param name="context"> The message context containing correlation and tracing information. </param>
	/// <param name="cancellationToken"> The cancellation token to observe. </param>
	/// <returns> A success result once the transport has accepted the message. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when action or context is null. </exception>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(action, context, LogSendingAction, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		LogSendingAction(action.GetType().Name);

		await SendCoreAsync(action, context, cancellationToken).ConfigureAwait(false);

		return MessageResult.Success();
	}

	/// <summary>
	/// Publishes a dispatch event to the Event Hub.
	/// </summary>
	/// <param name="evt"> The dispatch event to publish. </param>
	/// <param name="context"> The message context containing correlation and tracing information. </param>
	/// <param name="cancellationToken"> The cancellation token to observe. </param>
	/// <returns> A success result once the transport has accepted the message. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when evt or context is null. </exception>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(evt, context, LogPublishingEvent, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		LogPublishingEvent(evt.GetType().Name);

		await SendCoreAsync(evt, context, cancellationToken).ConfigureAwait(false);

		return MessageResult.Success();
	}

	/// <summary>
	/// Publishes a dispatch document to the Event Hub.
	/// </summary>
	/// <param name="doc"> The dispatch document to publish. </param>
	/// <param name="context"> The message context containing correlation and tracing information. </param>
	/// <param name="cancellationToken"> The cancellation token to observe. </param>
	/// <returns> A success result once the transport has accepted the message. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when doc or context is null. </exception>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(doc, context, LogSendingDocument, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		LogSendingDocument(doc.GetType().Name);

		await SendCoreAsync(doc, context, cancellationToken).ConfigureAwait(false);

		return MessageResult.Success();
	}

	/// <summary>
	/// Asynchronously disposes the message bus resources.
	/// </summary>
	/// <returns> A task representing the asynchronous disposal operation. </returns>
	public ValueTask DisposeAsync() => producer.DisposeAsync();

	private async Task SendCoreAsync(object messageObj, IMessageContext context, CancellationToken cancellationToken)
	{
		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(messageObj, messageObj.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		ReadOnlyMemory<byte> body = payload;

		using var batch = await producer.CreateBatchAsync(cancellationToken).ConfigureAwait(false);
		var evt = new EventData(body);
		if (context.CorrelationId != null)
		{
			evt.Properties[OutboxHeaderNames.CorrelationId] = context.CorrelationId;
		}

		var traceParent = context.GetTraceParent();
		if (!string.IsNullOrEmpty(traceParent))
		{
			evt.Properties["traceparent"] = traceParent;
		}

		// What the receiving side reads on a path that is not a CloudEvent: the message type and id, and every
		// propagated item as a property of its own name, as the CloudEvents path carries each one as an extension
		// attribute. A signature travels as propagated items.
		foreach (var item in context.GetPropagatedItems())
		{
			evt.Properties[item.Key] = item.Value;
		}

		evt.MessageId = OutboundTransportHeaders.MessageIdOf(context);
		evt.ContentType = OutboundCloudEventAttributes.DataContentTypeOf(context);
		var messageType = messageObj is IDispatchMessage dispatchMessage
			? OutboundTransportHeaders.MessageTypeOf(dispatchMessage, context)
			: messageObj.GetType().FullName ?? messageObj.GetType().Name;
		evt.Properties[OutboundTransportHeaders.MessageType] = messageType;
		if (publishCloudEventAttributes)
		{
			// By default the event is also a binary-mode CloudEvent under the AMQP binding, whose id is the message id.
			OutboundCloudEventAttributes.Write(
				CloudEventBinding.Amqp10, context, evt.MessageId, messageType, eventHubName, hasNativeContentType: true,
				evt.Properties, static (p, name, value) => p[name] = value);
		}

		// The result is load-bearing: a rejected event leaves the batch EMPTY, so sending it would
		// report success while publishing nothing. Discarding this is silent message loss. The
		// CloudEvent path below refuses the same condition, and the two must not disagree.
		if (!batch.TryAdd(evt))
		{
			throw new InvalidOperationException(
				$"A message of type '{messageObj.GetType().Name}' exceeds the Event Hubs batch size limit "
				+ "and cannot be published. Reduce the payload, or publish it through a transport without "
				+ "this limit.");
		}

		await producer.SendAsync(batch, cancellationToken).ConfigureAwait(false);
	}

	private static MessageEnvelope CreateEnvelope(IDispatchMessage message, IMessageContext context)
	{
		// The declared name, not the CLR FullName -- mirrors the other transports' CreateEnvelope for
		// the same reason (it becomes the outgoing CloudEvent type attribute).
		var messageClrType = message.GetType();
		var messageName = context.GetMessageType() ?? MessageNameHelper.GetName(messageClrType);

		var envelope = new MessageEnvelope(message)
		{
			MessageId = context.MessageId ?? Uuid7Extensions.GenerateString(),
			ExternalId = context.GetExternalId(),
			UserId = context.GetUserId(),
			CorrelationId = context.CorrelationId,
			CausationId = context.CausationId,
			TraceParent = context.GetTraceParent(),
			TenantId = context.GetTenantId(),
			MessageType = messageName,
			ContentType = context.GetContentType() ?? "application/json",
			DeliveryCount = context.GetDeliveryCount(),
			ReceivedTimestampUtc = context.GetReceivedTimestampUtc() ?? DateTimeOffset.UtcNow,
			SentTimestampUtc = context.GetSentTimestampUtc(),
		};

		// Only the values the application marked for propagation. Items is request-local: this envelope
		// becomes a CloudEvent on a broker, often read by a system we did not write.
		foreach (var item in context.GetPropagatedItems())
		{
			envelope.SetItem(item.Key, item.Value);
		}

		return envelope;
	}

	private async Task PublishWithCloudEventsAsync(
		IDispatchMessage message,
		IMessageContext context,
		Action<string> logAction,
		CancellationToken cancellationToken)
	{
		var envelope = CreateEnvelope(message, context);
		EventData eventData;
		try
		{
			eventData = await CloudEventPayloadProtection.ToTransportAsync<EventData>(
					cloudEventBridge!, cloudEventEncoder!, envelope, context, cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			envelope.Dispose();
		}

		using var batch = await producer.CreateBatchAsync(cancellationToken).ConfigureAwait(false);
		if (!batch.TryAdd(eventData))
		{
			throw new InvalidOperationException(
				$"CloudEvent for '{message.GetType().Name}' exceeds the Event Hubs batch size limit.");
		}

		await producer.SendAsync(batch, cancellationToken).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			logAction(message.GetType().Name);
		}
	}

	// Source-generated logging methods
	[LoggerMessage(AzureServiceBusEventId.EventHubsActionSent, LogLevel.Information,
		"Sending action via Azure Event Hub: {Action}")]
	private partial void LogSendingAction(string action);

	[LoggerMessage(AzureServiceBusEventId.EventHubsEventSent, LogLevel.Information,
		"Publishing event via Azure Event Hub: {Event}")]
	private partial void LogPublishingEvent(string @event);

	[LoggerMessage(AzureServiceBusEventId.EventHubsDocumentSent, LogLevel.Information,
		"Sending document via Azure Event Hub: {Doc}")]
	private partial void LogSendingDocument(string doc);
}
