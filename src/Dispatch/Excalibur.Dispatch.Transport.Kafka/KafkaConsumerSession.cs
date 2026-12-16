// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>The shared SDK boundary for one consumer, subscription, and contiguous settlement authority.</summary>
internal sealed partial class KafkaConsumerSession : IAsyncDisposable
{
	private readonly IConsumer<string, byte[]> _consumer;
	private readonly KafkaOffsetSettler _settler;
	private readonly KafkaReceiveLifetime _lifetime;
	private readonly ILogger _logger;
	private readonly string _source;
	private readonly string[] _topics;
	private readonly bool _requireTopics;
	private readonly bool _closeConsumer;
	private readonly bool _disposeConsumer;
	private readonly bool _singleTopicSubscription;
	private readonly Lock _lifecycleGate = new();
	private TaskCompletionSource? _closeCompletion;
	private TaskCompletionSource? _disposeCompletion;
	private bool _subscribed;

	public KafkaConsumerSession(
		IConsumer<string, byte[]> consumer,
		KafkaPartitionProgress progress,
		IReadOnlyList<string> topics,
		string source,
		ILogger logger,
		bool closeConsumer)
		: this(consumer, progress, topics, source, logger, requireTopics: true, closeConsumer: closeConsumer,
			disposeConsumer: false, singleTopicSubscription: false)
	{
	}

	private KafkaConsumerSession(
		IConsumer<string, byte[]> consumer,
		KafkaPartitionProgress progress,
		IReadOnlyList<string> topics,
		string source,
		ILogger logger,
		bool requireTopics,
		bool closeConsumer,
		bool disposeConsumer,
		bool singleTopicSubscription)
	{
		_consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
		Progress = progress ?? throw new ArgumentNullException(nameof(progress));
		_source = source ?? throw new ArgumentNullException(nameof(source));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		ArgumentNullException.ThrowIfNull(topics);
		_topics = [.. topics];
		_requireTopics = requireTopics;
		_closeConsumer = closeConsumer;
		_disposeConsumer = disposeConsumer;
		_singleTopicSubscription = singleTopicSubscription;
		_lifetime = new KafkaReceiveLifetime(logger, source);
		_settler = new KafkaOffsetSettler(consumer, progress, source, logger);
	}

	public KafkaPartitionProgress Progress { get; }

	public CancellationToken StoppingToken => _lifetime.StoppingToken;

	public static KafkaConsumerSession Borrow(
		IConsumer<string, byte[]> consumer, string source, ILogger logger,
		KafkaPartitionProgress? progress, IReadOnlyList<string>? topics) =>
		new(consumer, progress ?? new KafkaPartitionProgress(), topics ?? [], source, logger,
			requireTopics: false, closeConsumer: false, disposeConsumer: false, singleTopicSubscription: false);

	public static KafkaConsumerSession Own(
		IConsumer<string, byte[]> consumer, string source, ILogger logger, KafkaPartitionProgress? progress) =>
		new(consumer, progress ?? new KafkaPartitionProgress(), [source], source, logger,
			requireTopics: false, closeConsumer: true, disposeConsumer: true, singleTopicSubscription: true);

	public IDisposable EnterOperation() => _lifetime.Enter();

	public void EnsureSubscribed()
	{
		lock (Progress.OperationGate)
		{
			if (_subscribed)
			{
				return;
			}

			if (_topics.Length == 0)
			{
				if (_requireTopics)
				{
					throw new InvalidOperationException(
						"Kafka receiving requires a configured topic. Use MapTopic<T>(topic) or Configure<KafkaOptions>(transportName, options => options.Topic = topic).");
				}

				return;
			}

			if (_singleTopicSubscription)
			{
				_consumer.Subscribe(_topics[0]);
			}
			else
			{
				_consumer.Subscribe(_topics);
			}

			// A failed native initialization is retried by the next operation.
			_subscribed = true;
		}
	}

	public global::Confluent.Kafka.ConsumeResult<string, byte[]>? Consume(TimeSpan timeout)
	{
		lock (Progress.OperationGate)
		{
			return _consumer.Consume(timeout);
		}
	}

	public void Seek(TopicPartitionOffset position)
	{
		lock (Progress.OperationGate)
		{
			_consumer.Seek(position);
		}
	}

	public bool SettleTerminal(TopicPartition partition, long offset, long generation) =>
		_settler.SettleTerminal(partition, offset, generation);

	public object? GetService(Type serviceType) =>
		serviceType == typeof(IConsumer<string, byte[]>) ? _consumer : null;

	public Task CloseAsync()
	{
		var stopped = _lifetime.StopAsync();
		TaskCompletionSource completion;
		lock (_lifecycleGate)
		{
			if (_closeCompletion is not null)
			{
				return _closeCompletion.Task;
			}

			completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_closeCompletion = completion;
		}

		_ = CloseCoreAsync(stopped, completion);
		return completion.Task;
	}

	public ValueTask DisposeAsync()
	{
		_ = _lifetime.StopAsync();
		TaskCompletionSource completion;
		lock (_lifecycleGate)
		{
			if (_disposeCompletion is not null)
			{
				return new ValueTask(_disposeCompletion.Task);
			}

			completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_disposeCompletion = completion;
		}

		_ = DisposeCoreAsync(completion);
		return new ValueTask(completion.Task);
	}

	private async Task CloseCoreAsync(Task stopped, TaskCompletionSource completion)
	{
		try
		{
			await stopped.ConfigureAwait(false);
			if (_closeConsumer)
			{
				lock (Progress.OperationGate)
				{
					_consumer.Close();
				}
			}
		}
		catch (Exception exception)
		{
			ObserveCleanupFailure("close", exception);
		}
		finally
		{
			completion.TrySetResult();
		}
	}

	private async Task DisposeCoreAsync(TaskCompletionSource completion)
	{
		try
		{
			await _lifetime.DisposeAsync().ConfigureAwait(false);
			await CloseAsync().ConfigureAwait(false);
			if (_disposeConsumer)
			{
				lock (Progress.OperationGate)
				{
					_consumer.Dispose();
				}
			}
		}
		catch (Exception exception)
		{
			ObserveCleanupFailure("dispose", exception);
		}
		finally
		{
			completion.TrySetResult();
		}
	}

	private void ObserveCleanupFailure(string operation, Exception exception)
	{
		try
		{
			LogCleanupFailed(_logger, _source, operation, exception);
		}
		catch (Exception)
		{
			// Container cleanup must continue even when its logging provider has already failed.
		}
	}

	[LoggerMessage(KafkaEventId.SharedConsumerCloseFailed, LogLevel.Error,
		"Kafka consumer {Operation} failed for {Source}; remaining container cleanup will continue.")]
	private static partial void LogCleanupFailed(ILogger logger, string source, string operation, Exception exception);
}
