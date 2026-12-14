// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.GooglePubSub;
using Excalibur.Dispatch.Transport.GooglePubSub.Internal;

using Google.Cloud.PubSub.V1;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Google;

/// <summary>
/// Google Cloud Pub/Sub implementation of <see cref="ITransportReceiver"/>.
/// Uses <see cref="SubscriberServiceApiClient"/> for native message consumption via <c>PullAsync</c>.
/// </summary>
/// <remarks>
/// Acknowledgment uses the ack ID stored in
/// <see cref="TransportReceivedMessage.ProviderData"/> as <c>"pubsub.ack_id"</c>.
/// </remarks>
internal sealed partial class PubSubTransportReceiver : ITransportReceiver
{
	/// <summary>
	/// The default maximum inbound-payload length (10 MiB) applied when a consumer does not configure
	/// one. Matches Pub/Sub's own maximum message size so a legitimately-sized message is never rejected.
	/// </summary>
	private const int DefaultMaxPayloadBytes = 10 * 1024 * 1024;

	private readonly ISubscriberApiClientSeam _client;
	private readonly int _maxMessages;
	private readonly TimeSpan _requestTimeout;
	private readonly int? _maxPayloadBytes;
	private readonly bool _hasDeadLetterPolicy;
	private readonly ILogger _logger;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="PubSubTransportReceiver"/> class.
	/// </summary>
	/// <param name="client">The Pub/Sub subscriber service API client.</param>
	/// <param name="subscriptionName">The fully qualified subscription name.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxMessages">Maximum messages per pull request.</param>
	/// <param name="requestTimeout">Optional request timeout.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound payload length, in bytes, enforced before the body is materialized;
	/// <see langword="null"/> opts out of the size limit. Defaults to 10 MiB (Pub/Sub's message ceiling).
	/// </param>
	/// <param name="hasDeadLetterPolicy">
	/// <see langword="true"/> when a native dead-letter topic is configured for the subscription; governs
	/// how an oversized poison payload is settled (dead-letter/Nack vs drop/Ack). Defaults to
	/// <see langword="false"/>.
	/// </param>
	public PubSubTransportReceiver(
		SubscriberServiceApiClient client,
		string subscriptionName,
		ILogger<PubSubTransportReceiver> logger,
		int maxMessages = 10,
		TimeSpan requestTimeout = default,
		int? maxPayloadBytes = DefaultMaxPayloadBytes,
		bool hasDeadLetterPolicy = false)
		: this(new SubscriberApiClientAdapter(client ?? throw new ArgumentNullException(nameof(client))),
			subscriptionName, logger, maxMessages, requestTimeout, maxPayloadBytes, hasDeadLetterPolicy)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PubSubTransportReceiver"/> class
	/// using a pre-built subscriber adapter. Used by tests to substitute the
	/// SDK via the <see cref="ISubscriberApiClientSeam"/> seam.
	/// </summary>
	internal PubSubTransportReceiver(
		ISubscriberApiClientSeam client,
		string subscriptionName,
		ILogger<PubSubTransportReceiver> logger,
		int maxMessages = 10,
		TimeSpan requestTimeout = default,
		int? maxPayloadBytes = DefaultMaxPayloadBytes,
		bool hasDeadLetterPolicy = false)
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		Source = subscriptionName ?? throw new ArgumentNullException(nameof(subscriptionName));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_maxMessages = maxMessages > 0 ? maxMessages : 10;
		_requestTimeout = requestTimeout;
		_maxPayloadBytes = maxPayloadBytes;
		_hasDeadLetterPolicy = hasDeadLetterPolicy;
	}

	/// <inheritdoc />
	public string Source { get; }

	/// <inheritdoc />
	public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
	{
		try
		{
			var requested = maxMessages <= 0 ? 1 : maxMessages;
			var maxToPull = Math.Min(requested, _maxMessages);

			var request = new PullRequest
			{
				Subscription = Source,
				MaxMessages = maxToPull,
			};

			// Bound the pull by the configured request timeout. Without it a pull that never returns hangs
			// the receive loop for as long as the caller's token stays live. The timeout is linked to that
			// token so caller cancellation still propagates, and a zero timeout — the default when none is
			// configured — leaves the pull governed by the caller's token alone, as it was before.
			using var pullCts = _requestTimeout > TimeSpan.Zero
				? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
				: null;
			pullCts?.CancelAfter(_requestTimeout);

			var response = await _client.PullAsync(request, pullCts?.Token ?? cancellationToken)
				.ConfigureAwait(false);

			if (response.ReceivedMessages.Count == 0)
			{
				return [];
			}

			var messages = new List<TransportReceivedMessage>(response.ReceivedMessages.Count);
			foreach (var receivedMessage in response.ReceivedMessages)
			{
				TransportReceivedMessage received;
				try
				{
					received = ConvertToReceivedMessage(receivedMessage);
				}
				catch (PayloadTooLargeException ex)
				{
					// Poison-message guard: an oversized payload can never be processed. Settle via the
					// single shared decision (identical to the streaming subscriber's surface):
					//  - dead-letter policy declared -> NACK (ack deadline 0). A DLQ only routes a message
					//    that exhausts its delivery attempts (nack / deadline-expiry), never an acked one,
					//    so nacking lets it dead-letter after MaxDeliveryAttempts (diagnostic copy kept).
					//  - no dead-letter policy -> ACK to DROP it. A permanent nack with no DLQ to catch the
					//    message would redeliver forever and wedge the subscription; dropping the
					//    unprocessable payload is the fail-safe (liveness over an un-routable poison message).
					// Continue the batch either way so one poison message never aborts the whole pull.
					LogPayloadTooLargeRejected(Source, receivedMessage.Message.Data.Length, ex);
					using var settleCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
					if (PoisonPayloadSettlement.ShouldDeadLetter(_hasDeadLetterPolicy))
					{
						await _client.ModifyAckDeadlineAsync(Source, [receivedMessage.AckId], 0, settleCts.Token)
							.ConfigureAwait(false);
					}
					else
					{
						await _client.AcknowledgeAsync(Source, [receivedMessage.AckId], settleCts.Token)
							.ConfigureAwait(false);
					}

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
			var ackId = GetAckId(message);
			// Ack must complete even during shutdown to prevent redelivery;
			// use dedicated timeout instead of caller's cancellation token
			using var ackCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await _client.AcknowledgeAsync(Source, [ackId], ackCts.Token)
				.ConfigureAwait(false);
			LogMessageAcknowledged(message.DeliveryId, Source);
		}
		catch (TransportSettlementException)
		{
			throw;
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
			var ackId = GetAckId(message);
			// Reject must complete even during shutdown to prevent redelivery;
			// use dedicated timeout instead of caller's cancellation token
			using var rejectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			if (requeue)
			{
				// Set ack deadline to 0 so message becomes available for redelivery immediately
				await _client.ModifyAckDeadlineAsync(Source, [ackId], 0, rejectCts.Token)
					.ConfigureAwait(false);
				LogMessageRejectedRequeue(message.DeliveryId, Source, reason ?? "no reason");
			}
			else if (PoisonPayloadSettlement.ShouldDeadLetter(_hasDeadLetterPolicy))
			{
				// A dead-letter policy only routes a message that exhausts its delivery attempts, never an
				// acknowledged one, so the dead-letter outcome is a nack.
				await _client.ModifyAckDeadlineAsync(Source, [ackId], 0, rejectCts.Token)
					.ConfigureAwait(false);
				LogMessageRejected(message.DeliveryId, Source, reason ?? "no reason", "nacked for the dead-letter policy");
			}
			else
			{
				// No dead-letter policy: a nack would redeliver it forever, so it is discarded.
				await _client.AcknowledgeAsync(Source, [ackId], rejectCts.Token)
					.ConfigureAwait(false);
				LogMessageRejected(message.DeliveryId, Source, reason ?? "no reason", "discarded: no dead-letter policy is configured");
			}
		}
		catch (TransportSettlementException)
		{
			throw;
		}
		catch (Exception ex)
		{
			LogRejectError(message.DeliveryId, Source, ex);
			throw CreateSettlementException("reject", message, ex);
		}
	}

	private static TransportSettlementException CreateSettlementException(string operation, TransportReceivedMessage message, Exception cause) =>
		new($"Failed to {operation} Pub/Sub message '{message.DeliveryId}'.", cause)
		{
			TransportName = "GooglePubSub",
			RedeliveryExpectation = TransportRedeliveryExpectation.Unspecified,
			Retryability = SettlementRetryability.Unspecified,
		};

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(TransportReceiverCapabilities))
		{
			// Pub/Sub reports a delivery attempt only on a subscription with a dead-letter policy.
			return new TransportReceiverCapabilities { HasDeadLetterDestination = _hasDeadLetterPolicy, ReportsDeliveryCount = _hasDeadLetterPolicy };
		}

		if (serviceType == typeof(ISubscriberApiClientSeam))
		{
			return _client;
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

	private TransportReceivedMessage ConvertToReceivedMessage(ReceivedMessage receivedMessage)
	{
		var pubsubMessage = receivedMessage.Message;

		// Defense-in-depth DoS guard: reject an oversized payload BEFORE materializing the body
		// (pubsubMessage.Data.Memory below). The raw wire length is the ByteString length — no
		// deserialization needed. Fail-closed: throws PayloadTooLargeException, which the receive
		// loop catches to drop the poison message; never truncated or silently passed.
		PayloadSizeGuard.EnsureWithinLimit(pubsubMessage.Data.Length, _maxPayloadBytes);

		// Decompress when the producer said it compressed. The CloudEvents encoder for this transport
		// compresses outbound bodies over a threshold and records the algorithm in an attribute, so a
		// receive path that skipped this step handed the deserializer compressed bytes and failed on
		// every message a consumer had opted into compressing. The same limit applies again to the
		// decompressed output: the check above bounds what arrived on the wire, and the expansion ratio
		// is the producer's to choose.
		var body = GooglePubSubMessageBodyCodec.TryDecodeBody(
			pubsubMessage,
			_maxPayloadBytes,
			out var decodedBody,
			out _)
			? decodedBody.Memory
			: pubsubMessage.Data.Memory;

		var attributes = pubsubMessage.Attributes;

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);
		foreach (var attr in attributes)
		{
			properties[attr.Key] = attr.Value;
		}

		// The server-assigned id, which every redelivery of a publish keeps, else the producer's id. Only those identify
		// the message across a redelivery; the Guid below stands in for Id alone and is never a message id.
		var stableId = !string.IsNullOrWhiteSpace(pubsubMessage.MessageId)
			? pubsubMessage.MessageId
			: attributes.TryGetValue("message-id", out var mid) && !string.IsNullOrWhiteSpace(mid) ? mid : null;
		var messageId = stableId ?? Guid.NewGuid().ToString("N");

		var contentType = attributes.TryGetValue("content-type", out var ct) ? ct : null;
		var correlationId = attributes.TryGetValue(OutboxHeaderNames.CorrelationId, out var cid) ? cid : null;
		var messageType = attributes.TryGetValue("message-type", out var mt) ? mt : null;
		var subject = attributes.TryGetValue("subject", out var subj) ? subj : null;
		var orderingKey = string.IsNullOrWhiteSpace(pubsubMessage.OrderingKey) ? null : pubsubMessage.OrderingKey;

		var enqueuedAt = pubsubMessage.PublishTime is not null
			? pubsubMessage.PublishTime.ToDateTimeOffset()
			: DateTimeOffset.UtcNow;

		return new TransportReceivedMessage
		{
			DeliveryId = messageId,
			MessageId = stableId,
			Body = body,
			ContentType = contentType,
			MessageType = messageType,
			CorrelationId = correlationId,
			Subject = subject,
			DeliveryCount = receivedMessage.DeliveryAttempt,
			EnqueuedAt = enqueuedAt,
			Source = Source,
			MessageGroupId = orderingKey,
			PartitionKey = orderingKey,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				["pubsub.ack_id"] = receivedMessage.AckId,
				["pubsub.message_id"] = pubsubMessage.MessageId,
			},
		};
	}

	private static string GetAckId(TransportReceivedMessage message)
	{
		if (message.ProviderData.TryGetValue("pubsub.ack_id", out var ackId) && ackId is string ackIdStr)
		{
			return ackIdStr;
		}

		throw new TransportSettlementException("Message does not contain a Pub/Sub ack ID in ProviderData.")
		{
			TransportName = "GooglePubSub",
			RedeliveryExpectation = TransportRedeliveryExpectation.Unspecified,
			Retryability = SettlementRetryability.Permanent,
		};
	}

	[LoggerMessage(GooglePubSubEventId.TransportReceiverMessageReceived, LogLevel.Debug,
		"Pub/Sub transport receiver: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverReceiveError, LogLevel.Error,
		"Pub/Sub transport receiver: failed to receive messages from {Source}")]
	private partial void LogReceiveError(string source, Exception exception);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverMessageAcknowledged, LogLevel.Debug,
		"Pub/Sub transport receiver: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverAcknowledgeError, LogLevel.Error,
		"Pub/Sub transport receiver: failed to acknowledge message {MessageId} from {Source}")]
	private partial void LogAcknowledgeError(string messageId, string source, Exception exception);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverMessageRejected, LogLevel.Warning,
		"Pub/Sub transport receiver: message {MessageId} rejected from {Source}: {Reason}; {Disposition}")]
	private partial void LogMessageRejected(string messageId, string source, string reason, string disposition);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverMessageRejectedRequeue, LogLevel.Debug,
		"Pub/Sub transport receiver: message {MessageId} rejected (requeue) from {Source}: {Reason}")]
	private partial void LogMessageRejectedRequeue(string messageId, string source, string reason);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverRejectError, LogLevel.Error,
		"Pub/Sub transport receiver: failed to reject message {MessageId} from {Source}")]
	private partial void LogRejectError(string messageId, string source, Exception exception);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverDisposed, LogLevel.Debug,
		"Pub/Sub transport receiver disposed for {Source}")]
	private partial void LogDisposed(string source);

	[LoggerMessage(GooglePubSubEventId.TransportReceiverPayloadTooLarge, LogLevel.Warning,
		"Pub/Sub transport receiver: rejected an oversized inbound payload ({PayloadBytes} bytes) from {Source} before materialization (dead-lettered if configured).")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);
}
