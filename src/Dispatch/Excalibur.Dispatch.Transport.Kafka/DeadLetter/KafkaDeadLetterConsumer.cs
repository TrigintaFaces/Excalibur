// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Consumes messages from Kafka dead letter topics for inspection and reprocessing.
/// </summary>
/// <remarks>
/// <para>
/// Uses a dedicated consumer group (<see cref="KafkaDeadLetterOptions.ConsumerGroupId"/>) separate
/// from the main application consumer group. Messages are consumed from DLQ topics and converted to
/// <see cref="DeadLetterMessage"/> instances with metadata extracted from Kafka headers.
/// </para>
/// </remarks>
internal sealed partial class KafkaDeadLetterConsumer : IDisposable
{
	private readonly IConsumer<string, byte[]> _consumer;
	private readonly KafkaDeadLetterOptions _dlqOptions;
	private readonly ILogger<KafkaDeadLetterConsumer> _logger;
	private string? _subscribedTopic;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaDeadLetterConsumer"/> class.
	/// </summary>
	/// <param name="kafkaOptions"> The Kafka connection options. </param>
	/// <param name="dlqOptions"> The dead letter queue configuration options. </param>
	/// <param name="logger"> The logger instance. </param>
	public KafkaDeadLetterConsumer(
		IOptions<KafkaOptions> kafkaOptions,
		IOptions<KafkaDeadLetterOptions> dlqOptions,
		ILogger<KafkaDeadLetterConsumer> logger)
	{
		ArgumentNullException.ThrowIfNull(kafkaOptions);
		_dlqOptions = GetValidatedOptions(dlqOptions);
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_limits = new ReplayLimits(_dlqOptions);
		var config = BuildConfig(kafkaOptions.Value, _dlqOptions);
		_consumer = BuildConsumer(config, static value => new ConsumerBuilder<string, byte[]>(value));
		LogStartedOrRollback();
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaDeadLetterConsumer"/> class around an
	/// already-constructed consumer.
	/// </summary>
	/// <param name="consumer"> The Kafka consumer this instance owns and disposes. </param>
	/// <param name="dlqOptions"> The dead letter queue configuration options. </param>
	/// <param name="logger"> The logger instance. </param>
	/// <remarks>
	/// Exists so a test can drive this class without a broker. The public constructor builds a live
	/// librdkafka consumer as a side effect of construction, which means merely NEWING THIS TYPE opens
	/// network connections -- and against an absent broker those connections retry on background threads
	/// for the life of the process. Under a parallel test run that accumulates handles until the native
	/// library aborts the host AFTER every test has passed, so the failure surfaces as an exit code with
	/// no failing test attached to it.
	///
	/// It also makes the assertions honest. A "returns no messages" test that runs against no broker at
	/// all passes for the wrong reason: it cannot distinguish a correctly-drained topic from a consumer
	/// that never connected. Handing in the consumer lets the test state which one it is.
	/// </remarks>
	internal KafkaDeadLetterConsumer(
		IConsumer<string, byte[]> consumer,
		IOptions<KafkaDeadLetterOptions> dlqOptions,
		ILogger<KafkaDeadLetterConsumer> logger)
	{
		ArgumentNullException.ThrowIfNull(consumer);
		_dlqOptions = GetValidatedOptions(dlqOptions);
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_limits = new ReplayLimits(_dlqOptions);
		_consumer = consumer;
		try
		{
			OnPartitionsAssigned(_consumer.Assignment);
			LogConsumerStarted(_logger, _dlqOptions.ConsumerGroupId);
		}
		catch
		{
			CleanupNative(unsubscribe: false);
			throw;
		}
	}

	internal KafkaDeadLetterConsumer(
		ConsumerConfig config,
		KafkaDeadLetterOptions options,
		ILogger<KafkaDeadLetterConsumer> logger,
		Func<ConsumerConfig, ConsumerBuilder<string, byte[]>> createBuilder)
	{
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(createBuilder);
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_dlqOptions = GetValidatedOptions(Microsoft.Extensions.Options.Options.Create(options));
		_limits = new ReplayLimits(_dlqOptions);
		_consumer = BuildConsumer(config, createBuilder);
		LogStartedOrRollback();
	}

	internal static ConsumerConfig BuildConfig(KafkaOptions connection, KafkaDeadLetterOptions options)
	{
		var config = KafkaConsumerConfigBuilder.Build(connection);
		config.GroupId = options.ConsumerGroupId;
		config.AutoOffsetReset = AutoOffsetReset.Earliest;
		config.EnableAutoCommit = false;
		config.EnableAutoOffsetStore = false;
		return config;
	}

	private IConsumer<string, byte[]> BuildConsumer(
		ConsumerConfig config,
		Func<ConsumerConfig, ConsumerBuilder<string, byte[]>> createBuilder)
	{
		var builder = createBuilder(config)
			?? throw new InvalidOperationException("The Kafka dead-letter consumer factory returned no builder.");
		return builder
			.SetPartitionsAssignedHandler((_, partitions) => OnPartitionsAssigned(partitions))
			.SetPartitionsRevokedHandler((_, partitions) => OnPartitionsRevoked(
				partitions.Select(static partition => partition.TopicPartition).ToArray(), lost: false))
			.SetPartitionsLostHandler((_, partitions) => OnPartitionsRevoked(
				partitions.Select(static partition => partition.TopicPartition).ToArray(), lost: true))
			.Build() ?? throw new InvalidOperationException("The Kafka dead-letter consumer builder returned no client.");
	}

	private void LogStartedOrRollback()
	{
		try
		{
			LogConsumerStarted(_logger, _dlqOptions.ConsumerGroupId);
		}
		catch
		{
			CleanupNative(unsubscribe: false);
			throw;
		}
	}

	/// <summary>
	/// Reads up to <paramref name="maxMessages"/> from the specified dead letter topic without accepting
	/// removal of any returned record.
	/// </summary>
	/// <remarks>
	/// Reading may retry a previously earned commit, but never earns one: the group's committed position
	/// moves only after the caller reports ownership through <see cref="CommitProcessed"/>. A dead letter queue is the last copy
	/// of a message, so a caller that throws, crashes or discards the returned list must see those messages
	/// again on the next read rather than lose them. Committing here would advance the group past every
	/// message returned before the caller had done anything with any of them.
	/// </remarks>
	/// <param name="dlqTopic"> The dead letter topic to consume from. </param>
	/// <param name="maxMessages"> The maximum number of messages to consume. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> A list of dead letter messages with metadata. </returns>
	public IReadOnlyList<DeadLetterMessage> Consume(
		string dlqTopic,
		int maxMessages,
		CancellationToken cancellationToken)
	{
		var messages = ReadSnapshots(dlqTopic, maxMessages, cancellationToken);
		LogMessagesRetrieved(_logger, messages.Count, dlqTopic);

		return messages;
	}

	/// <summary>
	/// Advances the committed position past the messages the caller has taken ownership of.
	/// </summary>
	/// <remarks>
	/// Only current issued receipts can authorize removal. Each partition advances through its terminal
	/// prefix, stopping before any observed record still owed. Arbitrary coordinate metadata is not authority.
	/// </remarks>
	/// <param name="processed"> The messages the caller has persisted or acted on. </param>
	public void CommitProcessed(IEnumerable<DeadLetterMessage> processed)
	{
		ArgumentNullException.ThrowIfNull(processed);

		var receipts = processed.Select(CaptureReceipt).ToArray();
		foreach (var receipt in receipts)
		{
			MarkTerminal(receipt);
		}
		if (CommitPending() is { } error)
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
		}
	}

	private static bool TryGetPosition(DeadLetterMessage message, out TopicPartition topicPartition, out long offset)
	{
		topicPartition = null!;
		offset = 0;

		if (message is null
			|| !message.Metadata.TryGetValue("kafka_topic", out var topic)
			|| !message.Metadata.TryGetValue("kafka_partition", out var partition)
			|| !message.Metadata.TryGetValue("kafka_offset", out var rawOffset)
			|| !int.TryParse(partition, CultureInfo.InvariantCulture, out var partitionValue)
			|| !long.TryParse(rawOffset, CultureInfo.InvariantCulture, out offset))
		{
			return false;
		}

		topicPartition = new TopicPartition(topic, new Partition(partitionValue));
		return true;
	}

	/// <summary>
	/// Peeks at messages in the specified dead letter topic without accepting their removal.
	/// This is a non-destructive read intended for statistics and inspection.
	/// </summary>
	/// <param name="dlqTopic"> The dead letter topic to peek from. </param>
	/// <param name="maxMessages"> The maximum number of messages to peek. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> A list of dead letter messages with metadata. </returns>
	public IReadOnlyList<DeadLetterMessage> Peek(
		string dlqTopic,
		int maxMessages,
		CancellationToken cancellationToken)
	{
		var messages = ReadSnapshots(dlqTopic, maxMessages, cancellationToken);
		LogMessagesPeeked(_logger, messages.Count, dlqTopic);

		return messages;
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		Exception? unsubscribeError = null;
		Exception? closeError;
		Exception? disposeError;
		lock (_progress.OperationGate)
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			_retiring = true;
			InvalidateRecords(_order.Select(static record => record.Receipt.Partition).Distinct().ToArray(), retainSnapshots: false);
			ReleaseNative(_consumer, _subscribedTopic is not null, out unsubscribeError, out closeError, out disposeError);
			_subscribedTopic = null;
		}

		// Arbitrary logger callbacks run after the native-operation gate has been released.
		ReportCleanupErrors(unsubscribeError, closeError, disposeError);
		if (unsubscribeError is null && closeError is null && disposeError is null)
		{
			try
			{
				LogConsumerStopped(_logger, _dlqOptions.ConsumerGroupId);
			}
			catch (Exception)
			{
				// Completed cleanup must not prevent DI from disposing remaining services.
			}
		}
	}

	private static void ReleaseNative(IConsumer<string, byte[]> consumer, bool unsubscribe,
		out Exception? unsubscribeError, out Exception? closeError, out Exception? disposeError)
	{
		unsubscribeError = null;
		closeError = null;
		disposeError = null;
		if (unsubscribe)
		{
			try
			{
				consumer.Unsubscribe();
			}
			catch (Exception exception)
			{
				unsubscribeError = exception;
			}
		}
		try
		{
			consumer.Close();
		}
		catch (Exception exception)
		{
			closeError = exception;
		}
		try
		{
			consumer.Dispose();
		}
		catch (Exception exception)
		{
			disposeError = exception;
		}
	}

	private void CleanupNative(bool unsubscribe)
	{
		ReleaseNative(_consumer, unsubscribe, out var unsubscribeError, out var closeError, out var disposeError);
		ReportCleanupErrors(unsubscribeError, closeError, disposeError);
	}

	private void ReportCleanupErrors(Exception? unsubscribeError, Exception? closeError, Exception? disposeError)
	{
		ReportCleanupError(unsubscribeError, "unsubscribe");
		ReportCleanupError(closeError, "close");
		ReportCleanupError(disposeError, "dispose");
	}

	private void ReportCleanupError(Exception? exception, string operation)
	{
		if (exception is null)
		{
			return;
		}
		try
		{
			LogCleanupFailed(_logger, exception, _dlqOptions.ConsumerGroupId, operation);
		}
		catch (Exception)
		{
			// Both IsEnabled and Log are consumer callbacks; preserve construction failures and DI cleanup.
		}
	}

	[LoggerMessage(KafkaEventId.DlqConsumerCleanupFailed, LogLevel.Error,
		"Kafka DLQ consumer cleanup '{Operation}' failed for group '{ConsumerGroupId}'")]
	internal static partial void LogCleanupFailed(ILogger logger, Exception exception, string consumerGroupId, string operation);

	[LoggerMessage(KafkaEventId.DlqRetrieveFailed, LogLevel.Error,
			"Failed to retrieve dead letter messages from topic '{DlqTopic}'")]
	internal static partial void LogRetrieveFailed(ILogger logger, Exception exception, string dlqTopic);

	/// <summary>
	/// Converts a Kafka consume result into a <see cref="DeadLetterMessage"/>.
	/// </summary>
	private static DeadLetterMessage ConvertToDeadLetterMessage(global::Confluent.Kafka.ConsumeResult<string, byte[]> result)
	{
		var headers = result.Message.Headers;

		var transportMessage = new TransportMessage
		{
			// The partition key was used here as the Id, and the very next line labels that same value a
			// PARTITION KEY -- which is what it is. It is the entity id by Kafka convention, so every
			// dead-lettered message for one entity carried the same identifier, while this property is
			// documented as the unique identifier of the message. The topic/partition/offset triple is
			// distinct per record, so it is the honest identifier for a record read off a DLQ topic.
			// The partition key itself stays where it belongs, in Properties.
			Id = $"{result.Topic}:{result.Partition.Value}:{result.Offset.Value}",
			Body = result.Message.Value,
			Properties = { [TransportTelemetryConstants.PropertyKeys.PartitionKey] = result.Message.Key, },
		};

		// Extract DLQ metadata from headers
		var reason = GetHeaderValue(headers, "dlq_reason") ?? "Unknown";
		var movedAt = GetHeaderValue(headers, "dlq_moved_at");
		var attemptCount = GetHeaderValue(headers, "dlq_attempt_count");
		var originalTopic = GetHeaderValue(headers, "dlq_original_topic");

		var dlqMessage = new DeadLetterMessage
		{
			OriginalMessage = transportMessage,
			Reason = reason,
			OriginalSource = originalTopic,
			DeadLetteredAt = movedAt is not null
				? DateTimeOffset.Parse(movedAt, System.Globalization.CultureInfo.InvariantCulture)
				: result.Message.Timestamp.UtcDateTime,
			DeliveryAttempts = attemptCount is not null
				? int.Parse(attemptCount, System.Globalization.CultureInfo.InvariantCulture)
				: 0,
		};

		// Extract non-DLQ headers as metadata
		if (headers is { Count: > 0 })
		{
			foreach (var header in headers)
			{
				// A null-valued header (legal in Kafka) has nothing to record, and decoding it would throw.
				if (header.Key.StartsWith("dlq_", StringComparison.Ordinal) && header.GetValueBytes() is { } value)
				{
					dlqMessage.Metadata[header.Key] = Encoding.UTF8.GetString(value);
				}
			}
		}

		// Store Kafka-specific offset info for tracking
		dlqMessage.Metadata["kafka_topic"] = result.Topic;
		dlqMessage.Metadata["kafka_partition"] = result.Partition.Value.ToString();
		dlqMessage.Metadata["kafka_offset"] = result.Offset.Value.ToString();

		return dlqMessage;
	}

	private static string? GetHeaderValue(Headers headers, string key)
	{
		if (headers is null)
		{
			return null;
		}

		if (headers.TryGetLastBytes(key, out var bytes))
		{
			return Encoding.UTF8.GetString(bytes);
		}

		return null;
	}

	[LoggerMessage(KafkaEventId.DlqConsumerStarted, LogLevel.Information,
			"Kafka DLQ consumer started with group '{ConsumerGroupId}'")]
	private static partial void LogConsumerStarted(ILogger logger, string consumerGroupId);

	[LoggerMessage(KafkaEventId.DlqConsumerStopped, LogLevel.Information,
			"Kafka DLQ consumer stopped for group '{ConsumerGroupId}'")]
	private static partial void LogConsumerStopped(ILogger logger, string consumerGroupId);

	[LoggerMessage(KafkaEventId.DlqMessagesRetrieved, LogLevel.Information,
			"Retrieved {Count} dead letter messages from topic '{DlqTopic}'")]
	private static partial void LogMessagesRetrieved(ILogger logger, int count, string dlqTopic);

	[LoggerMessage(KafkaEventId.DlqMessagesPeeked, LogLevel.Debug,
			"Peeked {Count} dead letter messages from topic '{DlqTopic}' (non-destructive)")]
	private static partial void LogMessagesPeeked(ILogger logger, int count, string dlqTopic);

	[LoggerMessage(KafkaEventId.DlqTopicSubscribed, LogLevel.Debug,
			"Kafka DLQ consumer subscribed to topic '{DlqTopic}'")]
	private static partial void LogTopicSubscribed(ILogger logger, string dlqTopic);

	/// <summary>
	/// Ensures the consumer is subscribed to the specified topic, subscribing only
	/// when the topic changes or on first call to avoid unnecessary consumer group rebalancing.
	/// </summary>
	private bool EnsureSubscribed(string dlqTopic)
	{
		if (string.Equals(_subscribedTopic, dlqTopic, StringComparison.Ordinal))
		{
			return false;
		}

		_consumer.Subscribe(dlqTopic);
		_subscribedTopic = dlqTopic;
		return true;
	}

	private void LogObservedSubscription(string topic, bool operationCompleted)
	{
		try
		{
			LogTopicSubscribed(_logger, topic);
		}
		catch (Exception) when (!operationCompleted)
		{
			// Diagnostics after gate release must preserve an existing read/purge/cancellation failure.
		}
	}
}
