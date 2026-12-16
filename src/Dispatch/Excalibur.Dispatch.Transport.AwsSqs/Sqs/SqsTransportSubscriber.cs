// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport.AwsSqs;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Aws;

/// <summary>
/// AWS SQS implementation of <see cref="ITransportSubscriber"/>.
/// Uses <see cref="IAmazonSQS"/> with long-polling in a continuous loop for push-based message delivery.
/// </summary>
/// <remarks>
/// <para>
/// Message settlement is determined by the <see cref="MessageAction"/> returned from the handler:
/// <list type="bullet">
/// <item><see cref="MessageAction.Acknowledge"/> deletes the message from the queue.</item>
/// <item><see cref="MessageAction.Reject"/> is the dead-letter outcome: with a dead-letter queue configured the
/// message is left for SQS redrive to move there; without one it is deleted.</item>
/// <item><see cref="MessageAction.Requeue"/> changes visibility timeout to 0 for immediate redelivery.</item>
/// </list>
/// Settlement is applied per receive batch using <c>DeleteMessageBatch</c> and
/// <c>ChangeMessageVisibilityBatch</c> so a full long-poll batch costs at most two settlement
/// API calls instead of one call per message.
/// </para>
/// <para>
/// When the visibility-timeout heartbeat is enabled, the subscriber extends the in-flight message's
/// visibility while a long-running handler executes, preventing redelivery before the handler completes.
/// </para>
/// <para>
/// Provider-specific data stored in <see cref="TransportReceivedMessage.ProviderData"/>:
/// <c>"aws.receipt_handle"</c> and <c>"aws.message_id"</c>.
/// </para>
/// </remarks>
internal sealed partial class SqsTransportSubscriber : ITransportSubscriber
{
	/// <summary>The largest visibility timeout AWS SQS accepts, in seconds (12 hours).</summary>
	private const int MaxVisibilityTimeoutSeconds = 43200;

	// CA2213: DI-injected service - lifetime managed by DI container.
	[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
		Justification = "AWS SDK client is injected via DI and owned by the container.")]
	private readonly IAmazonSQS _sqsClient;

	private readonly string _queueUrl;
	private readonly AwsSqsVisibilityHeartbeatOptions _heartbeat;
	private readonly int _waitTimeSeconds;
	private readonly int? _visibilityTimeoutSeconds;
	private readonly int? _maxPayloadBytes;

	private readonly bool _hasDeadLetterQueue;
	private readonly ILogger _logger;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqsTransportSubscriber"/> class.
	/// </summary>
	/// <param name="sqsClient">The AWS SQS client.</param>
	/// <param name="source">The logical source name for this subscriber.</param>
	/// <param name="queueUrl">The SQS queue URL to consume from.</param>
	/// <param name="heartbeatOptions">The in-flight visibility-timeout heartbeat options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="maxPayloadBytes">
	/// The maximum inbound-payload length, in bytes, enforced before the body is materialized;
	/// <see langword="null"/> opts out of the size limit. Defaults to the SQS provider ceiling (256 KiB).
	/// </param>
	/// <param name="waitTimeSeconds">
	/// The long-poll wait time, in seconds (0-20), applied to every receive call.
	/// </param>
	/// <param name="visibilityTimeoutSeconds">
	/// The visibility timeout, in seconds, applied to received messages, or <see langword="null"/> to
	/// leave the queue's own default in force.
	/// </param>
	/// <param name="hasDeadLetterQueue">
	/// <see langword="true"/> when a dead-letter queue is configured for this queue. It decides how an
	/// oversized poison payload is settled -- see <see cref="SqsPoisonPayloadSettlement"/>. It defaults to
	/// <see langword="false"/> so that a caller who has not said otherwise keeps the loop-breaking
	/// behaviour; the registration supplies the real value.
	/// </param>
	public SqsTransportSubscriber(
		IAmazonSQS sqsClient,
		string source,
		string queueUrl,
		AwsSqsVisibilityHeartbeatOptions heartbeatOptions,
		ILogger<SqsTransportSubscriber> logger,
		int? maxPayloadBytes = AwsSqsTransportAdapterOptions.SqsMaxPayloadBytes,
		int waitTimeSeconds = 20,
		int? visibilityTimeoutSeconds = null,
		bool hasDeadLetterQueue = false)
	{
		_sqsClient = sqsClient ?? throw new ArgumentNullException(nameof(sqsClient));
		Source = source ?? throw new ArgumentNullException(nameof(source));
		_queueUrl = queueUrl ?? throw new ArgumentNullException(nameof(queueUrl));
		_heartbeat = heartbeatOptions ?? throw new ArgumentNullException(nameof(heartbeatOptions));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_maxPayloadBytes = maxPayloadBytes;
		_hasDeadLetterQueue = hasDeadLetterQueue;
		_waitTimeSeconds = Math.Clamp(waitTimeSeconds, 0, 20);
		_visibilityTimeoutSeconds = visibilityTimeoutSeconds is { } visibility
			? Math.Clamp(visibility, 0, MaxVisibilityTimeoutSeconds)
			: null;

		// Enforce the heartbeat cross-property invariants at the consumption point, independent of how the
		// options were configured. The builder's ConfigureVisibilityHeartbeat only runs Validate() when the
		// consumer calls it; a heartbeat enabled via any other path would otherwise reach the run loop
		// unchecked. These options are builder-configured (not IOptions-registered), so this ctor — not
		// ValidateOnStart — is the invariant-enforcing seam. Validate() is a no-op when the heartbeat is disabled.
		_heartbeat.Validate();
	}

	/// <inheritdoc />
	public string Source { get; }

	/// <inheritdoc />
	public async Task SubscribeAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);

		LogSubscriptionStarted(Source);

		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				var request = new ReceiveMessageRequest
				{
					QueueUrl = _queueUrl,
					MaxNumberOfMessages = 10,
					WaitTimeSeconds = _waitTimeSeconds,
					MessageAttributeNames = ["All"],
					MessageSystemAttributeNames = ["All"],
				};

				if (_visibilityTimeoutSeconds is { } visibilityTimeout)
				{
					request.VisibilityTimeout = visibilityTimeout;
				}

				var response = await _sqsClient.ReceiveMessageAsync(request, cancellationToken)
					.ConfigureAwait(false);

				if (response.Messages is null || response.Messages.Count == 0)
				{
					continue;
				}

				// Collect settlement actions for the whole receive batch, then apply them with at most
				// one DeleteMessageBatch + one ChangeMessageVisibilityBatch call.
				var deleteEntries = new List<DeleteMessageBatchRequestEntry>();
				var requeueEntries = new List<ChangeMessageVisibilityBatchRequestEntry>();

				for (var i = 0; i < response.Messages.Count; i++)
				{
					var sqsMessage = response.Messages[i];
					var entryId = i.ToString(CultureInfo.InvariantCulture);

					TransportReceivedMessage received;
					try
					{
						received = ConvertToReceivedMessage(sqsMessage);
					}
					catch (PayloadTooLargeException ex)
					{
						// Oversized poison message. Never deserialize the body - but whether it is deleted
						// depends on whether a dead-letter queue exists to catch it.
						//
						// THIS BRANCH USED TO DELETE UNCONDITIONALLY, and its comment claimed "SQS routes
						// to the DLQ via the redrive policy". It does not: deleting REMOVES the message,
						// while redrive is driven by the receive count of a message that becomes visible
						// again. The pull receiver carried the identical mistake, which is the divergence
						// SqsPoisonPayloadSettlement now prevents by stating the decision once.
						LogPayloadTooLargeRejected(Source, Encoding.UTF8.GetByteCount(sqsMessage.Body ?? string.Empty), ex);

						if (SqsPoisonPayloadSettlement.ShouldDelete(_hasDeadLetterQueue))
						{
							// No dead-letter queue: nothing would catch a redriven message, so leaving it
							// is an endless loop that stalls the subscription. Dropping is the fail-safe.
							deleteEntries.Add(new DeleteMessageBatchRequestEntry
							{
								Id = entryId,
								ReceiptHandle = sqsMessage.ReceiptHandle,
							});
						}

						// With a dead-letter queue configured, the message is simply not settled here: the
						// visibility timeout expires, the receive count advances, and SQS redrives it.
						continue;
					}

					LogMessageReceived(received.DeliveryId, Source);

					try
					{
						var action = await InvokeHandlerAsync(
							handler, received, sqsMessage.ReceiptHandle, cancellationToken).ConfigureAwait(false);
						if (action is null)
						{
							// The visibility lock was lost while the handler ran: the message is visible to other
							// consumers, so settling it through this lapsed delivery could delete it from under
							// the consumer that now holds it. It is left for that consumer.
							continue;
						}

						switch (action)
						{
							case MessageAction.Acknowledge:
								deleteEntries.Add(new DeleteMessageBatchRequestEntry
								{
									Id = entryId,
									ReceiptHandle = sqsMessage.ReceiptHandle,
								});
								LogMessageAcknowledged(received.DeliveryId, Source);
								break;

							case MessageAction.Reject:
								// Deleting would destroy the copy a dead-letter queue exists to keep; leaving the
								// message lets redrive move it there. Without a DLQ it is discarded.
								if (SqsPoisonPayloadSettlement.ShouldDelete(_hasDeadLetterQueue))
								{
									deleteEntries.Add(new DeleteMessageBatchRequestEntry
									{
										Id = entryId,
										ReceiptHandle = sqsMessage.ReceiptHandle,
									});
									LogMessageRejected(received.DeliveryId, Source, "discarded: no dead-letter queue is configured");
								}
								else
								{
									LogMessageRejected(received.DeliveryId, Source, "left for redrive to the dead-letter queue");
								}

								break;

							case MessageAction.Requeue:
								requeueEntries.Add(new ChangeMessageVisibilityBatchRequestEntry
								{
									Id = entryId,
									ReceiptHandle = sqsMessage.ReceiptHandle,
									VisibilityTimeout = SqsTransportReceiver.RequeueVisibilitySeconds(received.DeliveryCount),
								});
								LogMessageRequeued(received.DeliveryId, Source);
								break;
						}
					}
					catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						LogError(received.DeliveryId, Source, ex);

						// Visible again after the redelivery backoff, not at once.
						requeueEntries.Add(new ChangeMessageVisibilityBatchRequestEntry
						{
							Id = entryId,
							ReceiptHandle = sqsMessage.ReceiptHandle,
							VisibilityTimeout = SqsTransportReceiver.RequeueVisibilitySeconds(received.DeliveryCount),
						});
					}
				}

				await SettleBatchAsync(deleteEntries, requeueEntries, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			// Expected on cancellation — fall through to stop
		}

		LogSubscriptionStopped(Source);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IAmazonSQS))
		{
			return _sqsClient;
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

	/// <summary>
	/// Invokes the handler, optionally running a visibility-timeout heartbeat alongside it so a
	/// long-running handler does not have its message redelivered before it completes.
	/// </summary>
	/// <returns>
	/// The handler's decision, or <see langword="null"/> when the heartbeat stopped while the handler ran: the
	/// handler's token was cancelled and the message must not be settled through this delivery.
	/// </returns>
	private async Task<MessageAction?> InvokeHandlerAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		TransportReceivedMessage received,
		string receiptHandle,
		CancellationToken cancellationToken)
	{
		if (!_heartbeat.Enabled)
		{
			return await handler(received, cancellationToken).ConfigureAwait(false);
		}

		using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		using var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var heartbeatTask = RunVisibilityHeartbeatAsync(received.DeliveryId, receiptHandle, handlerCts, heartbeatCts.Token);

		try
		{
			var action = await handler(received, handlerCts.Token).ConfigureAwait(false);
			return handlerCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested ? null : action;
		}
		catch (OperationCanceledException) when (handlerCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			return null;
		}
		finally
		{
			await heartbeatCts.CancelAsync().ConfigureAwait(false);
			try
			{
				await heartbeatTask.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// Expected: the heartbeat loop is cancelled once the handler settles.
			}
		}
	}

	/// <summary>
	/// Periodically extends the in-flight message's visibility timeout until the handler settles,
	/// cancellation is requested, or the configured maximum extension budget is exhausted.
	/// </summary>
	/// <remarks>
	/// When the heartbeat stops for any reason other than the handler settling -- an extension fails, or the
	/// extension budget is spent -- the lock will lapse while the handler runs, so the handler's token is
	/// cancelled. Cancellation is cooperative; the caller also declines to settle the delivery.
	/// </remarks>
	private async Task RunVisibilityHeartbeatAsync(
		string messageId,
		string receiptHandle,
		CancellationTokenSource handlerCts,
		CancellationToken cancellationToken)
	{
		var visibilitySeconds = (int)Math.Clamp(
			_heartbeat.VisibilityTimeout.TotalSeconds, 0, MaxVisibilityTimeoutSeconds);
		var deadline = DateTimeOffset.UtcNow + _heartbeat.MaxExtension;

		while (!cancellationToken.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
		{
			await Task.Delay(_heartbeat.Interval, cancellationToken).ConfigureAwait(false);

			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}

			try
			{
				await _sqsClient.ChangeMessageVisibilityAsync(
					new ChangeMessageVisibilityRequest
					{
						QueueUrl = _queueUrl,
						ReceiptHandle = receiptHandle,
						VisibilityTimeout = visibilitySeconds,
					},
					cancellationToken).ConfigureAwait(false);
				LogVisibilityExtended(messageId, Source, visibilitySeconds);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex)
			{
				// The lock can no longer be held, so the message will be redelivered to another consumer.
				LogVisibilityExtendFailed(messageId, Source, ex);
				await handlerCts.CancelAsync().ConfigureAwait(false);
				return;
			}
		}

		if (!cancellationToken.IsCancellationRequested)
		{
			// The extension budget is spent: the lock lapses with the last extension.
			LogVisibilityBudgetExhausted(messageId, Source);
			await handlerCts.CancelAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Applies the collected settlement actions for a receive batch using batch SQS operations.
	/// </summary>
	private async Task SettleBatchAsync(
		List<DeleteMessageBatchRequestEntry> deleteEntries,
		List<ChangeMessageVisibilityBatchRequestEntry> requeueEntries,
		CancellationToken cancellationToken)
	{
		if (deleteEntries.Count > 0)
		{
			try
			{
				var deleteResponse = await _sqsClient.DeleteMessageBatchAsync(
					new DeleteMessageBatchRequest { QueueUrl = _queueUrl, Entries = deleteEntries },
					cancellationToken).ConfigureAwait(false);

				if (deleteResponse.Failed is { Count: > 0 })
				{
					foreach (var failure in deleteResponse.Failed)
					{
						LogBatchDeleteFailed(failure.Id, failure.Code, Source);
					}
				}
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				LogBatchDeleteError(Source, ex);
			}
		}

		if (requeueEntries.Count > 0)
		{
			try
			{
				_ = await _sqsClient.ChangeMessageVisibilityBatchAsync(
					new ChangeMessageVisibilityBatchRequest { QueueUrl = _queueUrl, Entries = requeueEntries },
					cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				LogBatchVisibilityError(Source, ex);
			}
		}
	}

	private TransportReceivedMessage ConvertToReceivedMessage(Message sqsMessage)
	{
		// Defense-in-depth DoS guard: reject an oversized payload BEFORE materializing the body
		// (Encoding.UTF8.GetBytes below). The raw SQS wire length is the UTF-8 byte count of the message
		// Body string; GetByteCount measures without allocating. Fail-closed — throws
		// PayloadTooLargeException, which the subscribe loop catches to delete the poison message.
		PayloadSizeGuard.EnsureWithinLimit(Encoding.UTF8.GetByteCount(sqsMessage.Body ?? string.Empty), _maxPayloadBytes);

		var properties = new Dictionary<string, object>(StringComparer.Ordinal);

		if (sqsMessage.MessageAttributes is { Count: > 0 })
		{
			foreach (var attr in sqsMessage.MessageAttributes)
			{
				properties[attr.Key] = attr.Value.StringValue ?? string.Empty;
			}
		}

		// Add SQS system attributes
		if (sqsMessage.Attributes is { Count: > 0 })
		{
			foreach (var attr in sqsMessage.Attributes)
			{
				properties[$"sqs.{attr.Key}"] = attr.Value;
			}
		}

		var contentType = properties.TryGetValue("content-type", out var ct) ? ct as string : null;
		var correlationId = properties.TryGetValue(OutboxHeaderNames.CorrelationId, out var cid) ? cid as string : null;
		var messageType = properties.TryGetValue("message-type", out var mt) ? mt as string : null;

		// Determine delivery count from ApproximateReceiveCount
		var deliveryCount = 1;
		if (sqsMessage.Attributes?.TryGetValue("ApproximateReceiveCount", out var receiveCountStr) == true &&
			int.TryParse(receiveCountStr, out var receiveCount))
		{
			deliveryCount = receiveCount;
		}

		// Determine enqueued time from SentTimestamp
		var enqueuedAt = DateTimeOffset.UtcNow;
		if (sqsMessage.Attributes?.TryGetValue("SentTimestamp", out var sentTimestampStr) == true &&
			long.TryParse(sentTimestampStr, out var sentTimestampMs))
		{
			enqueuedAt = DateTimeOffset.FromUnixTimeMilliseconds(sentTimestampMs);
		}

		return new TransportReceivedMessage
		{
			DeliveryId = sqsMessage.MessageId,
			// The producer's id when it sent one; otherwise the SQS message id, which every redelivery keeps.
			MessageId = properties.TryGetValue("message-id", out var producerId) && producerId is string { Length: > 0 } pid
				? pid
				: sqsMessage.MessageId,
			Body = AwsSqsMessageBodyCodec.DecodeBody(sqsMessage, _maxPayloadBytes),
			ContentType = contentType,
			MessageType = messageType,
			CorrelationId = correlationId,
			DeliveryCount = deliveryCount,
			EnqueuedAt = enqueuedAt,
			Source = _queueUrl,
			MessageGroupId = sqsMessage.Attributes?.TryGetValue("MessageGroupId", out var groupId) == true ? groupId : null,
			Properties = properties,
			ProviderData = new Dictionary<string, object>
			{
				["aws.receipt_handle"] = sqsMessage.ReceiptHandle,
				["aws.message_id"] = sqsMessage.MessageId,
			},
		};
	}

	[LoggerMessage(AwsSqsEventId.TransportSubscriberStarted, LogLevel.Information,
		"SQS transport subscriber: subscription started for {Source}")]
	private partial void LogSubscriptionStarted(string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberMessageReceived, LogLevel.Debug,
		"SQS transport subscriber: message {MessageId} received from {Source}")]
	private partial void LogMessageReceived(string messageId, string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberMessageAcknowledged, LogLevel.Debug,
		"SQS transport subscriber: message {MessageId} acknowledged from {Source}")]
	private partial void LogMessageAcknowledged(string messageId, string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberMessageRejected, LogLevel.Warning,
		"SQS transport subscriber: message {MessageId} rejected from {Source}; {Disposition}")]
	private partial void LogMessageRejected(string messageId, string source, string disposition);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberMessageRequeued, LogLevel.Debug,
		"SQS transport subscriber: message {MessageId} requeued from {Source}")]
	private partial void LogMessageRequeued(string messageId, string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberError, LogLevel.Error,
		"SQS transport subscriber: error processing message {MessageId} from {Source}")]
	private partial void LogError(string messageId, string source, Exception exception);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberBatchDeleteFailed, LogLevel.Warning,
		"SQS transport subscriber: batch delete failed for entry {EntryId} ({Code}) from {Source}")]
	private partial void LogBatchDeleteFailed(string entryId, string code, string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberBatchDeleteError, LogLevel.Error,
		"SQS transport subscriber: batch delete error for {Source}")]
	private partial void LogBatchDeleteError(string source, Exception exception);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberBatchVisibilityError, LogLevel.Error,
		"SQS transport subscriber: batch visibility change error for {Source}")]
	private partial void LogBatchVisibilityError(string source, Exception exception);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberVisibilityExtended, LogLevel.Debug,
		"SQS transport subscriber: extended visibility of message {MessageId} from {Source} by {Seconds}s")]
	private partial void LogVisibilityExtended(string messageId, string source, int seconds);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberVisibilityExtendFailed, LogLevel.Warning,
		"SQS transport subscriber: failed to extend visibility of message {MessageId} from {Source}")]
	private partial void LogVisibilityExtendFailed(string messageId, string source, Exception exception);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberVisibilityBudgetExhausted, LogLevel.Warning,
		"SQS transport subscriber: the visibility extension budget for message {MessageId} from {Source} is spent; the handler is cancelled and the message is left for redelivery")]
	private partial void LogVisibilityBudgetExhausted(string messageId, string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberStopped, LogLevel.Information,
		"SQS transport subscriber: subscription stopped for {Source}")]
	private partial void LogSubscriptionStopped(string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberDisposed, LogLevel.Debug,
		"SQS transport subscriber disposed for {Source}")]
	private partial void LogDisposed(string source);

	[LoggerMessage(AwsSqsEventId.TransportSubscriberPayloadTooLarge, LogLevel.Warning,
		"SQS transport subscriber: rejected an oversized inbound payload ({PayloadBytes} bytes) from {Source} before materialization (deleted; dead-lettered if a redrive policy is configured)")]
	private partial void LogPayloadTooLargeRejected(string source, int payloadBytes, Exception exception);
}
