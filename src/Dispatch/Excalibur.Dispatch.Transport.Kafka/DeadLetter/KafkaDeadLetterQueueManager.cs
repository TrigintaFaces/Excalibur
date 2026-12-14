// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Transport.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Kafka implementation of <see cref="IDeadLetterQueueManager"/> using topic-based dead letter queues.
/// </summary>
/// <remarks>
/// <para>
/// Dead letter messages are stored in dedicated Kafka topics following the naming convention
/// <c>{original-topic}.dead-letter</c>. A separate consumer group is used for DLQ processing
/// to avoid interfering with the main application consumer group.
/// </para>
/// <para>
/// Message metadata (reason, timestamp, attempt count, original topic) is stored as Kafka headers
/// for efficient retrieval without deserializing the message body.
/// </para>
/// </remarks>
internal sealed partial class KafkaDeadLetterQueueManager : IDeadLetterQueueManager, IDisposable
{
	private readonly KafkaDeadLetterProducer _producer;
	private readonly KafkaDeadLetterConsumer _consumer;
	private readonly KafkaDeadLetterOptions _options;
	private readonly KafkaRetryOptions _retryOptions;
	private readonly ILogger<KafkaDeadLetterQueueManager> _logger;
	private readonly string _defaultSourceTopic;
	private readonly bool _ownsProducer;
	private int _disposed;

	internal bool IsLegacyUnnamed { get; }

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaDeadLetterQueueManager"/> class.
	/// </summary>
	/// <param name="producer"> The DLQ producer for publishing failed messages. </param>
	/// <param name="consumer"> The DLQ consumer for reading dead letter messages. </param>
	/// <param name="dlqOptions"> The dead letter queue configuration options. </param>
	/// <param name="kafkaOptions"> The Kafka connection options. </param>
	/// <param name="retryOptions"> The Kafka retry/backoff options used to pace reprocessing. </param>
	/// <param name="logger"> The logger instance. </param>
	public KafkaDeadLetterQueueManager(
		KafkaDeadLetterProducer producer,
		KafkaDeadLetterConsumer consumer,
		IOptions<KafkaDeadLetterOptions> dlqOptions,
		IOptions<KafkaOptions> kafkaOptions,
		IOptions<KafkaRetryOptions> retryOptions,
		ILogger<KafkaDeadLetterQueueManager> logger)
	{
		_producer = producer ?? throw new ArgumentNullException(nameof(producer));
		_consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
		_options = dlqOptions?.Value ?? throw new ArgumentNullException(nameof(dlqOptions));
		var connection = kafkaOptions?.Value ?? throw new ArgumentNullException(nameof(kafkaOptions));
		_retryOptions = retryOptions?.Value ?? throw new ArgumentNullException(nameof(retryOptions));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_defaultSourceTopic = !string.IsNullOrWhiteSpace(connection.Topic)
			? connection.Topic
			: "default";

		LogManagerInitialized(_logger, _defaultSourceTopic);
	}

	internal KafkaDeadLetterQueueManager(
		KafkaDeadLetterProducer producer,
		KafkaDeadLetterConsumer consumer,
		KafkaDeadLetterOptions options,
		string sourceTopic,
		KafkaRetryOptions retryOptions,
		ILogger<KafkaDeadLetterQueueManager> logger,
		bool ownsProducer,
		bool isLegacyUnnamed)
	{
		_producer = producer ?? throw new ArgumentNullException(nameof(producer));
		_consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_defaultSourceTopic = sourceTopic ?? throw new ArgumentNullException(nameof(sourceTopic));
		_retryOptions = retryOptions ?? throw new ArgumentNullException(nameof(retryOptions));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_ownsProducer = ownsProducer;
		IsLegacyUnnamed = isLegacyUnnamed;
		LogManagerInitialized(_logger, _defaultSourceTopic);
	}

	/// <inheritdoc/>
	public async Task<string> MoveToDeadLetterAsync(
		TransportMessage message,
		string reason,
		Exception? exception,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);

		var sourceTopic = message.Properties.TryGetValue(
			TransportTelemetryConstants.Tags.Source, out var src)
			? src?.ToString() ?? _defaultSourceTopic
			: _defaultSourceTopic;

		try
		{
			return await _producer.ProduceAsync(
				message,
				sourceTopic,
				reason,
				deliveryAttempts: 0,
				cancellationToken,
				exception).ConfigureAwait(false);
		}
		catch (ProduceException<string, byte[]> ex)
		{
			try
			{
				KafkaDeadLetterProducer.LogMoveFailed(
					_logger, ex, message.Id, _options.GetDeadLetterTopicName(sourceTopic));
			}
			catch (Exception)
			{
				// Keep the original producer failure and its permanent/transient classification.
			}
			throw;
		}
	}

	/// <inheritdoc/>
	public Task<IReadOnlyList<DeadLetterMessage>> GetDeadLetterMessagesAsync(
		int maxMessages,
		CancellationToken cancellationToken)
	{
		var dlqTopic = _options.GetDeadLetterTopicName(_defaultSourceTopic);

		try
		{
			// Reading never earns a commit; recovery may retry an earlier accepted terminal prefix.
			// Merely returned messages stay owed until a caller explicitly accepts removal.
			var messages = _consumer.Consume(dlqTopic, maxMessages, cancellationToken);
			return Task.FromResult(messages);
		}
		catch (ConsumeException ex)
		{
			KafkaDeadLetterConsumer.LogRetrieveFailed(_logger, ex, dlqTopic);
			throw;
		}
	}

	/// <inheritdoc/>
	public async Task<ReprocessResult> ReprocessDeadLetterMessagesAsync(
		IEnumerable<DeadLetterMessage> messages,
		ReprocessOptions options,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messages);
		ArgumentNullException.ThrowIfNull(options);

		var sw = ValueStopwatch.StartNew();
		var result = new ReprocessResult();
		var messageList = messages as IList<DeadLetterMessage> ?? [.. messages];
		var maxMessages = options.MaxMessages ?? messageList.Count;
		var removeFromDlq = options.RemoveFromDlq;
		// Capture EVERY candidate before any callback/await: a filter for candidate 0 can mutate
		// candidate 1's metadata. Payload transformation remains the caller's separate operation.
		var candidates = messageList.Take(maxMessages)
			.Select(message => (Message: message, Receipt: _consumer.CaptureReceipt(message))).ToArray();
		var published = new List<(DeadLetterMessage Message, KafkaDeadLetterConsumer.Receipt? Receipt)>();
		Exception? commitError = null;

		try
		{
			foreach (var candidate in candidates)
			{
				var dlqMessage = candidate.Message;
				cancellationToken.ThrowIfCancellationRequested();

				// Apply filter
				if (options.MessageFilter is not null && !options.MessageFilter(dlqMessage))
				{
					result.SkippedCount++;
					LogMessageSkipped(_logger, dlqMessage.OriginalMessage.Id, "Filter excluded");
					continue;
				}

				var publishedCandidate = false;
				try
				{
					var messageToReprocess = dlqMessage.OriginalMessage;

					// Apply transformation
					if (options.MessageTransform is not null)
					{
						messageToReprocess = options.MessageTransform(messageToReprocess);
					}

					// Determine target topic
					var targetTopic = options.TargetQueue
									  ?? dlqMessage.OriginalSource
									  ?? _defaultSourceTopic;

					// Produce back to the original/target topic (bypasses DLQ suffix)
					await _producer.ProduceToOriginalTopicAsync(
						messageToReprocess,
						targetTopic,
						cancellationToken).ConfigureAwait(false);

					if (removeFromDlq)
					{
						_consumer.MarkTerminal(candidate.Receipt);
					}
					published.Add((dlqMessage, candidate.Receipt));
					publishedCandidate = true;
					LogMessageReprocessed(_logger, dlqMessage.OriginalMessage.Id, targetTopic);

					// Pace reprocessing. When the caller opts into a delay (ReprocessOptions.RetryDelay > 0)
					// and exponential backoff is enabled, escalate the delay using the message's recorded
					// delivery-attempt count so a struggling downstream is not overwhelmed. Otherwise fall
					// back to the flat caller-supplied delay (preserves prior behavior).
					var reprocessDelay = options.RetryDelay;
					if (reprocessDelay > TimeSpan.Zero && _retryOptions.UseExponentialBackoff)
					{
						var backoffAttempt = Math.Max(1, dlqMessage.DeliveryAttempts);

						// A calculator rather than the pure function, because jitter has to be sampled below
						// the capped delay. The old call randomised first and capped afterwards, which drove
						// the delay to exactly MaxRetryDelay once the ladder passed the ceiling -- removing
						// the decorrelation at the attempt counts where a backlog is actually being drained.
						// The jitter factor this used to pass is gone with the band it scaled.
						reprocessDelay = BackoffCalculatorFactory.Create(
							BackoffStrategy.Exponential,
							new BackoffParameters
							{
								BaseDelay = _retryOptions.RetryDelay,
								MaxDelay = _retryOptions.MaxRetryDelay,
								Multiplier = _retryOptions.BackoffMultiplier,
							},
							_retryOptions.UseJitter).CalculateDelay(backoffAttempt);
					}

					if (reprocessDelay > TimeSpan.Zero)
					{
						await Task.Delay(reprocessDelay, cancellationToken).ConfigureAwait(false);
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					// A later pacing/logging failure cannot count an already published candidate twice.
					if (publishedCandidate)
					{
						published.RemoveAt(published.Count - 1);
					}
					result.FailureCount++;
					result.Failures.Add(new ReprocessFailure { Message = dlqMessage, Reason = ex.Message, Exception = ex, });

					try
					{
						LogReprocessFailed(_logger, ex, dlqMessage.OriginalMessage.Id);
					}
					catch (Exception)
					{
						// Diagnostics cannot replace the operation's failure.
					}
				}
			}
		}
		finally
		{
			// This retries no publication and cannot replace an original callback/cancellation error.
			// Per-partition confirmations survive pruning, even when another constituent fails.
			commitError = _consumer.CommitPending();
		}

		foreach (var outcome in published)
		{
			if (!removeFromDlq || outcome.Receipt?.Confirmed == true)
			{
				result.SuccessCount++;
			}
			else
			{
				result.FailureCount++;
				result.Failures.Add(new ReprocessFailure
				{
					Message = outcome.Message,
					Reason = "The destination copy may exist; DLQ removal was not confirmed. Retrying can publish a duplicate.",
					Exception = commitError,
				});
			}
		}
		result.ProcessingTime = sw.Elapsed;

		return result;
	}

	/// <inheritdoc/>
	public Task<DeadLetterStatistics> GetStatisticsAsync(
		CancellationToken cancellationToken)
	{
		var dlqTopic = _options.GetDeadLetterTopicName(_defaultSourceTopic);

		// Peek samples retained records without accepting removal; recovery can retry an earned commit.
		var messages = _consumer.Peek(dlqTopic, maxMessages: 1000, cancellationToken);
		var now = DateTimeOffset.UtcNow;

		var stats = new DeadLetterStatistics { MessageCount = messages.Count, GeneratedAt = now, };

		if (messages.Count > 0)
		{
			stats.AverageDeliveryAttempts = messages.Average(m => m.DeliveryAttempts);
			stats.OldestMessageAge = now - messages.Min(m => m.DeadLetteredAt);
			stats.NewestMessageAge = now - messages.Max(m => m.DeadLetteredAt);

			foreach (var msg in messages)
			{
				// Reason breakdown
				if (!string.IsNullOrEmpty(msg.Reason))
				{
					stats.ReasonBreakdown.TryGetValue(msg.Reason, out var reasonCount);
					stats.ReasonBreakdown[msg.Reason] = reasonCount + 1;
				}

				// Source breakdown
				if (!string.IsNullOrEmpty(msg.OriginalSource))
				{
					stats.SourceBreakdown.TryGetValue(msg.OriginalSource, out var sourceCount);
					stats.SourceBreakdown[msg.OriginalSource] = sourceCount + 1;
				}

				// Message type breakdown
				var messageType = msg.OriginalMessage.ContentType ?? "unknown";
				stats.MessageTypeBreakdown.TryGetValue(messageType, out var typeCount);
				stats.MessageTypeBreakdown[messageType] = typeCount + 1;

				stats.SizeInBytes += msg.OriginalMessage.Body.Length;
			}
		}

		LogStatisticsRetrieved(_logger, stats.MessageCount, dlqTopic);

		return Task.FromResult(stats);
	}

	/// <inheritdoc/>
	public Task<int> PurgeAllTenantsDeadLetterQueueAsync(
		CancellationToken cancellationToken)
	{
		var dlqTopic = _options.GetDeadLetterTopicName(_defaultSourceTopic);

		try
		{
			// Explicit raw discard also covers malformed/oversized records and works at replay capacity.
			var purgedCount = _consumer.Purge(dlqTopic, cancellationToken);

			LogPurged(_logger, purgedCount, dlqTopic);

			return Task.FromResult(purgedCount);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			LogPurgeFailed(_logger, ex, dlqTopic);
			throw;
		}
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		try
		{
			_consumer.Dispose();
		}
		catch (Exception exception)
		{
			try
			{
				KafkaDeadLetterConsumer.LogCleanupFailed(_logger, exception, _options.ConsumerGroupId, "reader");
			}
			catch (Exception)
			{
				// Cleanup diagnostics must not interrupt the remaining owned or DI resources.
			}
		}
		finally
		{
			if (_ownsProducer)
			{
				_producer.Dispose();
			}
		}
	}

	[LoggerMessage(KafkaEventId.DlqManagerInitialized, LogLevel.Information,
		"Kafka DLQ manager initialized for source topic '{SourceTopic}'")]
	private static partial void LogManagerInitialized(ILogger logger, string sourceTopic);

	[LoggerMessage(KafkaEventId.DlqMessageReprocessed, LogLevel.Information,
		"Reprocessed DLQ message {MessageId} to topic '{TargetTopic}'")]
	private static partial void LogMessageReprocessed(ILogger logger, string messageId, string targetTopic);

	[LoggerMessage(KafkaEventId.DlqReprocessFailed, LogLevel.Error,
		"Failed to reprocess DLQ message {MessageId}")]
	private static partial void LogReprocessFailed(ILogger logger, Exception exception, string messageId);

	[LoggerMessage(KafkaEventId.DlqStatisticsRetrieved, LogLevel.Debug,
		"Retrieved DLQ statistics: {MessageCount} messages in topic '{DlqTopic}'")]
	private static partial void LogStatisticsRetrieved(ILogger logger, int messageCount, string dlqTopic);

	[LoggerMessage(KafkaEventId.DlqPurged, LogLevel.Warning,
		"Purged {Count} messages from DLQ topic '{DlqTopic}'")]
	private static partial void LogPurged(ILogger logger, int count, string dlqTopic);

	[LoggerMessage(KafkaEventId.DlqPurgeFailed, LogLevel.Error,
		"Failed to purge DLQ topic '{DlqTopic}'")]
	private static partial void LogPurgeFailed(ILogger logger, Exception exception, string dlqTopic);

	[LoggerMessage(KafkaEventId.DlqMessageSkipped, LogLevel.Debug,
		"Skipped DLQ message {MessageId}: {SkipReason}")]
	private static partial void LogMessageSkipped(ILogger logger, string messageId, string skipReason);
}
