// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text;
using System.Text.Json;

using Amazon.EventBridge;
using Amazon.EventBridge.Model;

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.AwsSqs;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Aws;

/// <summary>
/// AWS EventBridge implementation of the message bus for publishing dispatch actions, events, and documents.
/// </summary>
/// <param name="client"> The AWS EventBridge client for publishing events. </param>
/// <param name="serializer"> Payload serializer for message body serialization with pluggable format support. </param>
/// <param name="options"> The EventBridge specific configuration options. </param>
/// <param name="logger"> The logger instance for diagnostic information. </param>
/// <param name="cloudEventBridge"> Optional envelope-to-CloudEvent bridge; when supplied with <paramref name="cloudEventEncoder"/>, every publish is emitted as a CloudEvent instead of the native envelope format. </param>
/// <param name="cloudEventEncoder"> Optional CloudEvents encoder for <see cref="PutEventsRequestEntry"/>. </param>
/// <remarks>
/// <para>
/// This message bus uses <see cref="IPayloadSerializer"/> for message body serialization,
/// which prepends a magic byte to identify the serializer format. This enables:
/// </para>
/// <list type="bullet">
///   <item>Automatic format detection during deserialization</item>
///   <item>Seamless migration between serializers</item>
///   <item>Multi-format support within the same event bus</item>
/// </list>
/// <para>
/// See the pluggable serialization architecture documentation for details.
/// </para>
/// </remarks>
internal sealed partial class AwsEventBridgeMessageBus(
	IAmazonEventBridge client,
	IPayloadSerializer serializer,
	AwsEventBridgeOptions options,
	ILogger<AwsEventBridgeMessageBus> logger,
	IEnvelopeCloudEventBridge? cloudEventBridge = null,
	ICloudEventEncoder<PutEventsRequestEntry>? cloudEventEncoder = null) : IMessageBus, IAsyncDisposable
{
	private readonly string _busName = options.EventBusName;
	private readonly SemaphoreSlim _archiveLock = new(1, 1);
	private readonly bool _ownsClient = true;
	private int _archiveState;
	private int _disposed;

	internal AwsEventBridgeMessageBus(IAmazonEventBridge client, IPayloadSerializer serializer,
		AwsEventBridgeOptions options, ILogger<AwsEventBridgeMessageBus> logger, bool ownsClient,
		IEnvelopeCloudEventBridge? cloudEventBridge = null, ICloudEventEncoder<PutEventsRequestEntry>? cloudEventEncoder = null)
		: this(client, serializer, options, logger, cloudEventBridge, cloudEventEncoder)
	{
		_ownsClient = ownsClient;
	}

	public async ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);
		ValidateRetryOwnership(action, context, cancellationToken);

		await EnsureArchiveAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(action, context, LogPublishedAction, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(action, action.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		RefuseUntravellableItems(context);
		var body = CreateNativeDetail(payload);

		var entry = new PutEventsRequestEntry
		{
			EventBusName = _busName,
			Source = ResolveSource(context),
			DetailType = ResolveDetailType(context, action.GetType().Name),
			Detail = body,
			TraceHeader = context.GetTraceParent(),
		};

		await PublishEntryAsync(entry, cancellationToken).ConfigureAwait(false);

		LogPublishedAction(action.GetType().Name);

		return MessageResult.Success();
	}

	public async ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);
		ValidateRetryOwnership(evt, context, cancellationToken);

		await EnsureArchiveAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(evt, context, LogPublishedEvent, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(evt, evt.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		RefuseUntravellableItems(context);
		var body = CreateNativeDetail(payload);

		var entry = new PutEventsRequestEntry
		{
			EventBusName = _busName,
			Source = ResolveSource(context),
			DetailType = ResolveDetailType(context, evt.GetType().Name),
			Detail = body,
			TraceHeader = context.GetTraceParent(),
		};

		await PublishEntryAsync(entry, cancellationToken).ConfigureAwait(false);

		LogPublishedEvent(evt.GetType().Name);

		return MessageResult.Success();
	}

	public async ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);
		ValidateRetryOwnership(doc, context, cancellationToken);

		await EnsureArchiveAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(doc, context, LogSentDocument, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(doc, doc.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);
		RefuseUntravellableItems(context);
		var body = CreateNativeDetail(payload);

		var entry = new PutEventsRequestEntry
		{
			EventBusName = _busName,
			Source = ResolveSource(context),
			DetailType = ResolveDetailType(context, doc.GetType().Name),
			Detail = body,
			TraceHeader = context.GetTraceParent(),
		};

		await PublishEntryAsync(entry, cancellationToken).ConfigureAwait(false);

		LogSentDocument(doc.GetType().Name);

		return MessageResult.Success();
	}

	public ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			_archiveLock.Dispose();
			if (_ownsClient) { client.Dispose(); }
		}
		return ValueTask.CompletedTask;
	}

	private void ValidateRetryOwnership(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!RetryOwnershipScope.Owns(message, context)) { return; }
		try
		{
			var config = client.Config;
			cancellationToken.ThrowIfCancellationRequested();
			if (config is null || config.MaxErrorRetry != 0 || config.MaxStaleConnectionRetries != 0)
			{
				throw new ConfigurationException("Owned EventBridge sends require readable SDK configuration with MaxErrorRetry=0 and MaxStaleConnectionRetries=0. Configure the caller-supplied send client before registration.");
			}
		}
		catch (ConfigurationException)
		{
			cancellationToken.ThrowIfCancellationRequested();
			throw;
		}
		catch (Exception error)
		{
			cancellationToken.ThrowIfCancellationRequested();
			throw new ConfigurationException("Owned EventBridge sends require readable SDK retry configuration.", error);
		}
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
		try
		{
			var entry = await CloudEventPayloadProtection.ToTransportAsync<PutEventsRequestEntry>(
					cloudEventBridge!, cloudEventEncoder!, envelope, context, cancellationToken)
				.ConfigureAwait(false);

			// The bridge fills the entry from the CloudEvents options, whose EventBusName defaults to the
			// literal "default" -- a different option object from the one the three native publish paths
			// read. Nothing copies one into the other, so without this line a consumer who configured a bus
			// for the native path has every CloudEvents publish land on "default" instead, silently.
			entry.EventBusName = _busName;

			await PublishEntryAsync(entry, cancellationToken).ConfigureAwait(false);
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

	// An EventBridge entry has no per-message attribute channel on this path, so a propagated item -- a signature,
	// for one -- has nowhere to travel. Sending without it would deliver a signed message unsigned and say nothing;
	// refusing says so at the send. The CloudEvents path carries the items as extension attributes.
	private static void RefuseUntravellableItems(IMessageContext context)
	{
		if (context.GetPropagatedItems().Count > 0)
		{
			throw new InvalidOperationException(
				"The message carries propagated items (a message signature, for one), and an EventBridge entry sent "
				+ "without CloudEvents has no attribute that can carry them. Enable CloudEvents for EventBridge so they "
				+ "travel as extension attributes; the message was not sent.");
		}
	}

	private static string CreateNativeDetail(ReadOnlySpan<byte> payload)
	{
		// EventBridge requires a JSON object even when the pluggable serializer emits binary bytes.
		var buffer = new ArrayBufferWriter<byte>();
		using var writer = new Utf8JsonWriter(buffer);
		writer.WriteStartObject();
		writer.WriteBase64String("payload", payload);
		writer.WriteEndObject();
		writer.Flush();
		return Encoding.UTF8.GetString(buffer.WrittenSpan);
	}

	private async Task PublishEntryAsync(PutEventsRequestEntry entry, CancellationToken cancellationToken)
	{
		var response = await client.PutEventsAsync(new PutEventsRequest { Entries = [entry] }, cancellationToken).ConfigureAwait(false);
		if (response is null || response.Entries is not { Count: 1 }
			|| response.Entries[0] is not { } result)
		{
			throw new DispatchDeliveryUncertainException("EventBridge ingestion acceptance is unestablished: the acknowledgement is incomplete.");
		}

		if (response.FailedEntryCount == 0 && !string.IsNullOrWhiteSpace(result.EventId)
			&& string.IsNullOrEmpty(result.ErrorCode) && string.IsNullOrEmpty(result.ErrorMessage))
		{
			return;
		}

		var error = new AmazonEventBridgeException(result.ErrorMessage ?? "EventBridge did not acknowledge ingestion.")
		{
			ErrorCode = result.ErrorCode,
		};
		// A contradictory response is not evidence of a retryable rejection or successful ingestion.
		if (response.FailedEntryCount != 1 || !string.IsNullOrEmpty(result.EventId) || string.IsNullOrWhiteSpace(result.ErrorCode))
		{
			throw new DispatchDeliveryUncertainException("EventBridge ingestion acceptance is unestablished: the acknowledgement is inconsistent.", error);
		}

		if (result.ErrorCode is "InternalFailure" or "ThrottlingException")
		{
			KnownTransientFailureEvidence.Record(error);
		}

		throw result.ErrorCode switch
		{
			"InternalFailure" or "ThrottlingException" => error,
			"MalformedDetail" => new DispatchSerializationException(error.Message, error),
			"AccessDeniedException" or "InvalidAccountIdException" or "InvalidArgument" or "RedactionFailure"
				or "NotAuthorizedForSourceException" or "NotAuthorizedForDetailTypeException" => new ConfigurationException(error.Message, error),
			_ => new DispatchDeliveryUncertainException($"EventBridge ingestion acceptance is unestablished for error '{result.ErrorCode}'.", error),
		};
	}

	private string ResolveSource(IMessageContext context)
	{
		var source = context.GetSource();
		if (!string.IsNullOrWhiteSpace(source))
		{
			return source;
		}

		return string.IsNullOrWhiteSpace(options.DefaultSource) ? "dispatch" : options.DefaultSource;
	}

	private string ResolveDetailType(IMessageContext context, string fallbackType)
	{
		var messageType = context.GetMessageType();
		if (!string.IsNullOrWhiteSpace(messageType))
		{
			return messageType;
		}

		return string.IsNullOrWhiteSpace(options.DefaultDetailType) ? fallbackType : options.DefaultDetailType;
	}

	private async Task EnsureArchiveAsync(CancellationToken cancellationToken)
	{
		if (!options.EnableArchiving || Volatile.Read(ref _archiveState) != 0)
		{
			return;
		}

		await _archiveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Volatile.Read(ref _archiveState) != 0)
			{
				return;
			}

			var archiveName = string.IsNullOrWhiteSpace(options.ArchiveName)
				? $"{_busName}-dispatch-archive"
				: options.ArchiveName;

			try
			{
				var archive = await client.DescribeArchiveAsync(
						new DescribeArchiveRequest { ArchiveName = archiveName },
						cancellationToken)
					.ConfigureAwait(false);

				if (options.ArchiveRetentionDays > 0 &&
					archive.RetentionDays != options.ArchiveRetentionDays)
				{
					var updateRequest = new UpdateArchiveRequest
					{
						ArchiveName = archiveName,
						RetentionDays = options.ArchiveRetentionDays,
					};

					_ = await client.UpdateArchiveAsync(updateRequest, cancellationToken).ConfigureAwait(false);
				}
			}
			catch (ResourceNotFoundException)
			{
				var bus = await client.DescribeEventBusAsync(
						new DescribeEventBusRequest { Name = _busName },
						cancellationToken)
					.ConfigureAwait(false);

				var createRequest = new CreateArchiveRequest
				{
					ArchiveName = archiveName,
					EventSourceArn = bus.Arn,
					EventPattern = "{}",
					RetentionDays = options.ArchiveRetentionDays,
					Description = $"Dispatch archive for EventBridge bus '{_busName}'.",
				};

				_ = await client.CreateArchiveAsync(createRequest, cancellationToken).ConfigureAwait(false);
			}

			_ = Interlocked.Exchange(ref _archiveState, 1);
		}
		finally
		{
			_ = _archiveLock.Release();
		}
	}

	// Source-generated logging methods
	[LoggerMessage(AwsSqsEventId.EventBridgePublishedAction, LogLevel.Information,
		"Published action to EventBridge: {Action}")]
	private partial void LogPublishedAction(string action);

	[LoggerMessage(AwsSqsEventId.EventBridgePublishedEvent, LogLevel.Information,
		"Published event to EventBridge: {Event}")]
	private partial void LogPublishedEvent(string @event);

	[LoggerMessage(AwsSqsEventId.EventBridgeSentDocument, LogLevel.Information,
		"Sent document to EventBridge: {Doc}")]
	private partial void LogSentDocument(string doc);
}
