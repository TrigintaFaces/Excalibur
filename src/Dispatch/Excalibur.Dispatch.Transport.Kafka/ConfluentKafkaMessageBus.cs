// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Kafka message bus that produces messages in Confluent wire format with Schema Registry integration.
/// </summary>
/// <remarks>
/// <para>
/// This message bus serializes messages using <see cref="IConfluentFormatSerializer"/>,
/// which prepends the 5-byte Confluent wire format header (magic byte + schema ID).
/// </para>
/// <para>
/// Headers preserved:
/// </para>
/// <list type="bullet">
///   <item><description><c>correlation-id</c>: From IMessageContext.CorrelationId</description></item>
///   <item><description><c>traceparent</c>: From Activity.Current.Id (W3C Trace Context)</description></item>
/// </list>
/// </remarks>
internal sealed partial class ConfluentKafkaMessageBus : IMessageBus, IAsyncDisposable
{
	private readonly IProducer<string, byte[]> _producer;

	// Intentional bespoke-interop deviation (NOT the event canonical STJ contract): the Kafka wire format is
	// dictated by the Confluent Schema Registry (Avro / Protobuf / JSON-Schema with the registry's magic-byte
	// framing + schema id), so serialization is delegated to the registry-aware Confluent serializer rather
	// than System.Text.Json. Forcing the canonical STJ contract here would break Confluent-ecosystem interop.
	private readonly IConfluentFormatSerializer _serializer;
	private readonly bool _publishCloudEvent;
	private readonly string _topic;
	private readonly ILogger<ConfluentKafkaMessageBus> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="ConfluentKafkaMessageBus"/> class.
	/// </summary>
	/// <param name="producer">The Kafka producer.</param>
	/// <param name="serializer">The Confluent format serializer.</param>
	/// <param name="options">The Kafka options.</param>
	/// <param name="logger">The logger instance.</param>
	public ConfluentKafkaMessageBus(
		IProducer<string, byte[]> producer,
		IConfluentFormatSerializer serializer,
		IOptions<KafkaOptions> options,
		ILogger<ConfluentKafkaMessageBus> logger)
	{
		_producer = producer ?? throw new ArgumentNullException(nameof(producer));
		_serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
		ArgumentNullException.ThrowIfNull(options);
		_topic = options.Value.Topic;
		_publishCloudEvent = options.Value.PublishCloudEventAttributes;
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.Kafka, _topic, context.MessageId);

		var actionType = action.GetType();
		LogPublishingMessage("Action", actionType.Name, _topic);

		var payload = await _serializer.SerializeAsync(_topic, action, actionType, cancellationToken).ConfigureAwait(false);
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = CreateMessage(context, payload, actionType);

		_ = await _producer.ProduceAsync(_topic, message, cancellationToken).ConfigureAwait(false);

		LogPublishedMessage("Action", actionType.Name, _topic, payload.Length);

		return MessageResult.Success();
	}

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.Kafka, _topic, context.MessageId);

		var eventType = evt.GetType();
		LogPublishingMessage("Event", eventType.Name, _topic);

		var payload = await _serializer.SerializeAsync(_topic, evt, eventType, cancellationToken).ConfigureAwait(false);
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = CreateMessage(context, payload, eventType);

		_ = await _producer.ProduceAsync(_topic, message, cancellationToken).ConfigureAwait(false);

		LogPublishedMessage("Event", eventType.Name, _topic, payload.Length);

		return MessageResult.Success();
	}

	/// <inheritdoc/>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.Kafka, _topic, context.MessageId);

		var docType = doc.GetType();
		LogPublishingMessage("Document", docType.Name, _topic);

		var payload = await _serializer.SerializeAsync(_topic, doc, docType, cancellationToken).ConfigureAwait(false);
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		var message = CreateMessage(context, payload, docType);

		_ = await _producer.ProduceAsync(_topic, message, cancellationToken).ConfigureAwait(false);

		LogPublishedMessage("Document", docType.Name, _topic, payload.Length);

		return MessageResult.Success();
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		_ = _producer.Flush(TimeSpan.FromSeconds(5));
		_producer.Dispose();
		return ValueTask.CompletedTask;
	}

	private Message<string, byte[]> CreateMessage(IMessageContext context, byte[] payload, Type messageClrType)
	{
		var headers = BuildHeaders(context);
		KafkaMessageBus.AddReceiverHeaders(headers, messageClrType, context, _topic, _publishCloudEvent);

		return new Message<string, byte[]>
		{
			Key = context.CorrelationId ?? string.Empty,
			Value = payload,
			Headers = headers
		};
	}

	private static Headers BuildHeaders(IMessageContext context)
	{
		var headers = new Headers();

		// Correlation ID header
		if (!string.IsNullOrEmpty(context.CorrelationId))
		{
			headers.Add(OutboxHeaderNames.CorrelationId, Encoding.UTF8.GetBytes(context.CorrelationId));
		}

		// W3C Trace Context header
		if (Activity.Current?.Id is { } traceParent)
		{
			headers.Add("traceparent", Encoding.UTF8.GetBytes(traceParent));
		}

		return headers;
	}

	// Source-generated logging methods
	[LoggerMessage(KafkaEventId.PublishingMessage, LogLevel.Debug,
		"Publishing {MessageKind} {MessageType} to topic {Topic}")]
	private partial void LogPublishingMessage(string messageKind, string messageType, string topic);

	[LoggerMessage(KafkaEventId.MessagePublishedWithSize, LogLevel.Information,
		"Published {MessageKind} {MessageType} to topic {Topic} ({PayloadBytes} bytes)")]
	private partial void LogPublishedMessage(string messageKind, string messageType, string topic, int payloadBytes);
}
