// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Diagnostics;
using Excalibur.Dispatch.Transport.GooglePubSub;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;

using Google.Cloud.PubSub.V1;
using Google.Protobuf;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Google;

/// <summary>
/// Google Cloud Pub/Sub implementation of the message bus for publishing dispatch actions, events, and documents.
/// </summary>
/// <param name="client"> The internal publisher seam over the Google Pub/Sub high-level client. </param>
/// <param name="serializer"> Payload serializer for message body serialization with pluggable format support. </param>
/// <param name="options"> The Pub/Sub specific configuration options. </param>
/// <param name="logger"> The logger instance for diagnostic information. </param>
/// <param name="cloudEventBridge"> Optional envelope-to-CloudEvent bridge; when supplied with <paramref name="cloudEventEncoder"/>, every publish is emitted as a CloudEvent instead of the native envelope format. </param>
/// <param name="cloudEventEncoder"> Optional CloudEvents encoder for <see cref="PubsubMessage"/>. </param>
/// <remarks>
/// <para>
/// This message bus uses <see cref="IPayloadSerializer"/> for message body serialization,
/// which prepends a magic byte to identify the serializer format. This enables:
/// </para>
/// <list type="bullet">
///   <item>Automatic format detection during deserialization</item>
///   <item>Seamless migration between serializers</item>
///   <item>Multi-format support within the same topic</item>
/// </list>
/// <para>
/// See the pluggable serialization architecture documentation for details.
/// </para>
/// </remarks>
internal sealed partial class GooglePubSubMessageBus(
	ITopicPublisherClientSeam client,
	IPayloadSerializer serializer,
	GooglePubSubOptions options,
	ILogger<GooglePubSubMessageBus> logger,
	IEnvelopeCloudEventBridge? cloudEventBridge = null,
	ICloudEventEncoder<PubsubMessage>? cloudEventEncoder = null) : IMessageBus
{
	// Retain options for future use (e.g., topic routing, message attribute configuration).
	private readonly GooglePubSubOptions _options = options;

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);

		cancellationToken.ThrowIfCancellationRequested();

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.GooglePubSub, _options.Connection.TopicId, context.MessageId);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(action, context, LogSentAction, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization.
		// Write the serialized bytes directly to the binary Data field — base64 would inflate the
		// payload ~33% with no benefit (Data is already a binary field, and the consume side reads
		// raw bytes via PubsubMessage.Data, keeping producer↔consumer encoding symmetric).
		var payload = serializer.SerializeObject(action, action.GetType());

		var traceParent = context.GetTraceParent();
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = new PubsubMessage { Data = ByteString.CopyFrom(payload) };
		if (!string.IsNullOrEmpty(traceParent))
		{
			message.Attributes["traceparent"] = traceParent;
		}

		AddReceiverAttributes(message, action, context);
		_ = await client.PublishAsync(message).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogSentAction(action.GetType().Name);
		}

		return MessageResult.Success();
	}

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);

		cancellationToken.ThrowIfCancellationRequested();

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.GooglePubSub, _options.Connection.TopicId, context.MessageId);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(evt, context, LogPublishedEvent, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization.
		// Write the serialized bytes directly to the binary Data field — base64 would inflate the
		// payload ~33% with no benefit (Data is already a binary field, and the consume side reads
		// raw bytes via PubsubMessage.Data, keeping producer↔consumer encoding symmetric).
		var payload = serializer.SerializeObject(evt, evt.GetType());

		var traceParent = context.GetTraceParent();
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = new PubsubMessage { Data = ByteString.CopyFrom(payload) };
		if (!string.IsNullOrEmpty(traceParent))
		{
			message.Attributes["traceparent"] = traceParent;
		}

		AddReceiverAttributes(message, evt, context);
		_ = await client.PublishAsync(message).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogPublishedEvent(evt.GetType().Name);
		}

		return MessageResult.Success();
	}

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);

		cancellationToken.ThrowIfCancellationRequested();

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.GooglePubSub, _options.Connection.TopicId, context.MessageId);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(doc, context, LogSentDocument, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization.
		// Write the serialized bytes directly to the binary Data field — base64 would inflate the
		// payload ~33% with no benefit (Data is already a binary field, and the consume side reads
		// raw bytes via PubsubMessage.Data, keeping producer↔consumer encoding symmetric).
		var payload = serializer.SerializeObject(doc, doc.GetType());

		var traceParent = context.GetTraceParent();
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = new PubsubMessage { Data = ByteString.CopyFrom(payload) };
		if (!string.IsNullOrEmpty(traceParent))
		{
			message.Attributes["traceparent"] = traceParent;
		}

		AddReceiverAttributes(message, doc, context);
		_ = await client.PublishAsync(message).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogSentDocument(doc.GetType().Name);
		}

		return MessageResult.Success();
	}

	// The default (non-CloudEvents) path carries what the receiving side reads: the message type the inbound pump
	// resolves the handler from, the producer's message id, and every propagated item as an attribute of its own
	// name, as the CloudEvents path carries each one as an extension attribute. A signature travels as propagated
	// items, so a path that dropped them sent every signed message unsigned.
	private void AddReceiverAttributes(PubsubMessage message, IDispatchMessage dispatchMessage, IMessageContext context)
	{
		foreach (var item in context.GetPropagatedItems())
		{
			message.Attributes[item.Key] = item.Value;
		}

		var messageType = OutboundTransportHeaders.MessageTypeOf(dispatchMessage, context);
		var messageId = OutboundTransportHeaders.MessageIdOf(context);
		message.Attributes[OutboundTransportHeaders.MessageType] = messageType;
		message.Attributes[OutboundTransportHeaders.MessageId] = messageId;
		message.Attributes[OutboundTransportHeaders.ContentType] = OutboundCloudEventAttributes.DataContentTypeOf(context);
		if (_options.PublishCloudEventAttributes)
		{
			// By default the message is also a binary-mode CloudEvent under the Pub/Sub binding (ce- attributes, the
			// content-type attribute as datacontenttype), whose id is the message id.
			OutboundCloudEventAttributes.Write(
				CloudEventBinding.GooglePubSub, context, messageId, messageType, _options.Connection.TopicName, hasNativeContentType: true,
				message.Attributes, static (a, name, value) => a[name] = value);
		}
	}

	private static MessageEnvelope CreateEnvelope(IDispatchMessage message, IMessageContext context)
	{
		// The declared name, not the CLR FullName -- mirrors the sibling transports' CreateEnvelope
		// for the same reason (it becomes the outgoing CloudEvent type attribute).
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
		try
		{
			var transportMessage = await CloudEventPayloadProtection.ToTransportAsync<PubsubMessage>(
					cloudEventBridge!, cloudEventEncoder!, envelope, context, cancellationToken)
				.ConfigureAwait(false);

			_ = await client.PublishAsync(transportMessage).ConfigureAwait(false);
		}
		finally
		{
			envelope.Dispose();
		}

		if (logger.IsEnabled(LogLevel.Information))
		{
			logAction(message.GetType().Name);
		}
	}

	// Source-generated logging methods
	[LoggerMessage(GooglePubSubEventId.SentAction, LogLevel.Information,
		"Sent action via PubSub: {Action}")]
	private partial void LogSentAction(string action);

	[LoggerMessage(GooglePubSubEventId.PublishedEvent, LogLevel.Information,
		"Published event via PubSub: {Event}")]
	private partial void LogPublishedEvent(string @event);

	[LoggerMessage(GooglePubSubEventId.SentDocument, LogLevel.Information,
		"Sent document via PubSub: {Doc}")]
	private partial void LogSentDocument(string doc);
}
