// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

internal sealed partial class RabbitMqTopologyInitializer
{
	private const string QuorumQueueType = "quorum";
	private const string QueueTypeKey = "x-queue-type";
	private const string DeadLetterExchangeKey = "x-dead-letter-exchange";
	private const string DeadLetterRoutingKey = "x-dead-letter-routing-key";
	private const string MessageTtlKey = "x-message-ttl";
	private const string MaxLengthKey = "x-max-length";
	private const string MaxLengthBytesKey = "x-max-length-bytes";

	private readonly RabbitMqOptions _options;
	private readonly RabbitMqCloudEventOptions? _cloudEventOptions;
	private readonly RabbitMQTopologyOptions? _topology;
	private readonly RabbitMQDeadLetterOptions? _deadLetter;
	private readonly ILogger<RabbitMqTopologyInitializer>? _logger;
	private int _initialized;

	public RabbitMqTopologyInitializer(
		RabbitMqOptions options,
		RabbitMqCloudEventOptions? cloudEventOptions,
		ILogger<RabbitMqTopologyInitializer>? logger = null,
		RabbitMQTopologyOptions? topology = null,
		RabbitMQDeadLetterOptions? deadLetter = null)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_cloudEventOptions = cloudEventOptions;
		_topology = topology;
		_deadLetter = deadLetter;
		_logger = logger;
	}

	public async Task EnsureInitializedAsync(IChannel channel, CancellationToken cancellationToken)
	{
		if (Interlocked.Exchange(ref _initialized, 1) == 1)
		{
			return;
		}

		ArgumentNullException.ThrowIfNull(channel);

		// The builder's topology is the source of truth for every name it declares. The default pair below covers the
		// host that configures none (CloudEvents-only), and skips any name the builder already declared: a second
		// declaration with other settings (exchange type, x-message-ttl) is refused by the broker with PRECONDITION_FAILED.
		var (declaredExchanges, declaredQueues) = await DeclareConfiguredTopologyAsync(channel, cancellationToken).ConfigureAwait(false);

		var exchangeName = ResolveExchangeName();
		var exchangeType = ResolveExchangeType();

		if (!string.IsNullOrWhiteSpace(exchangeName) && !declaredExchanges.Contains(exchangeName))
		{
			await channel
				.ExchangeDeclareAsync(
					exchange: exchangeName,
					type: exchangeType,
					durable: _cloudEventOptions?.Exchange.DurableExchanges ?? true,
					autoDelete: false,
					arguments: null,
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (_logger is not null)
			{
				LogExchangeDeclared(_logger, exchangeName, exchangeType);
			}
		}

		var queueName = ResolveQueueName();
		if (string.IsNullOrWhiteSpace(queueName))
		{
			return;
		}

		if (declaredQueues.Contains(queueName))
		{
			await BindDefaultPairAsync(channel, queueName, exchangeName, cancellationToken).ConfigureAwait(false);
			await EnsureDeadLetterExchangeAsync(channel, declaredExchanges, declaredQueues, cancellationToken).ConfigureAwait(false);
			return;
		}

		var queueArguments = BuildQueueArguments();

		_ = await channel
			.QueueDeclareAsync(
				queue: queueName,
				durable: _options.Queue.QueueDurable,
				exclusive: _options.Queue.QueueExclusive,
				autoDelete: _options.Queue.QueueAutoDelete,
				arguments: queueArguments,
				cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		if (_logger is not null)
		{
			LogQueueDeclared(_logger, queueName, _options.Queue.QueueDurable, _options.Queue.QueueAutoDelete);
		}

		await BindDefaultPairAsync(channel, queueName, exchangeName, cancellationToken).ConfigureAwait(false);
		await EnsureDeadLetterExchangeAsync(channel, declaredExchanges, declaredQueues, cancellationToken).ConfigureAwait(false);
	}

	private async Task BindDefaultPairAsync(IChannel channel, string queueName, string exchangeName, CancellationToken cancellationToken)
	{
		if (string.IsNullOrWhiteSpace(exchangeName))
		{
			return;
		}

		// A repeated binding with the same key is a no-op on the broker, so this is safe beside the builder's bindings.
		await channel
			.QueueBindAsync(
				queue: queueName,
				exchange: exchangeName,
				routingKey: _options.RoutingKey ?? string.Empty,
				arguments: null,
				cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		if (_logger is not null)
		{
			LogBindingCreated(_logger, queueName, exchangeName, _options.RoutingKey ?? string.Empty);
		}
	}

	[LoggerMessage(RabbitMqEventId.ExchangeDeclared, LogLevel.Information,
		"RabbitMQ exchange declared: {ExchangeName} ({ExchangeType})")]
	private static partial void LogExchangeDeclared(
		ILogger logger,
		string exchangeName,
		string exchangeType);

	[LoggerMessage(RabbitMqEventId.QueueDeclared, LogLevel.Information,
		"RabbitMQ queue declared: {QueueName} (Durable={Durable}, AutoDelete={AutoDelete})")]
	private static partial void LogQueueDeclared(
		ILogger logger,
		string queueName,
		bool durable,
		bool autoDelete);

	[LoggerMessage(RabbitMqEventId.BindingCreated, LogLevel.Information,
		"RabbitMQ binding created: Queue={QueueName}, Exchange={ExchangeName}, RoutingKey={RoutingKey}")]
	private static partial void LogBindingCreated(
		ILogger logger,
		string queueName,
		string exchangeName,
		string routingKey);

	/// <summary>
	/// Declares every exchange, queue and binding configured through the fluent builder. The default
	/// pair declared afterwards covers the CloudEvents-only host, which configures no explicit topology.
	/// </summary>
	private async Task<(HashSet<string> Exchanges, HashSet<string> Queues)> DeclareConfiguredTopologyAsync(
		IChannel channel, CancellationToken cancellationToken)
	{
		var exchanges = new HashSet<string>(StringComparer.Ordinal);
		var queues = new HashSet<string>(StringComparer.Ordinal);
		if (_topology is null)
		{
			return (exchanges, queues);
		}

		var consumedQueue = ResolveQueueName();

		foreach (var exchange in _topology.Exchanges)
		{
			if (string.IsNullOrWhiteSpace(exchange.Name) || !exchanges.Add(exchange.Name))
			{
				continue;
			}

			var exchangeType = MapExchangeType(exchange.Type);

			await channel
				.ExchangeDeclareAsync(
					exchange: exchange.Name,
					type: exchangeType,
					durable: exchange.Durable,
					autoDelete: exchange.AutoDelete,
					arguments: ToArguments(exchange.Arguments),
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (_logger is not null)
			{
				LogExchangeDeclared(_logger, exchange.Name, exchangeType);
			}
		}

		foreach (var queue in _topology.Queues)
		{
			if (string.IsNullOrWhiteSpace(queue.Name) || !queues.Add(queue.Name))
			{
				continue;
			}

			var arguments = BuildConfiguredQueueArguments(queue);
			if (string.Equals(queue.Name, consumedQueue, StringComparison.Ordinal))
			{
				// The queue the receiver consumes is declared here and not again below, so it carries the dead-letter
				// and queue-type arguments the default declaration would have given it. Without the dead-letter
				// exchange, a message rejected without requeue is dropped by the broker.
				AddConsumedQueueArguments(arguments);
			}

			_ = await channel
				.QueueDeclareAsync(
					queue: queue.Name,
					durable: queue.Durable,
					exclusive: queue.Exclusive,
					autoDelete: queue.AutoDelete,
					arguments: arguments,
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (_logger is not null)
			{
				LogQueueDeclared(_logger, queue.Name, queue.Durable, queue.AutoDelete);
			}
		}

		foreach (var binding in _topology.Bindings)
		{
			if (string.IsNullOrWhiteSpace(binding.Exchange) || string.IsNullOrWhiteSpace(binding.Queue))
			{
				continue;
			}

			await channel
				.QueueBindAsync(
					queue: binding.Queue,
					exchange: binding.Exchange,
					routingKey: binding.RoutingKey ?? string.Empty,
					arguments: ToArguments(binding.Arguments),
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (_logger is not null)
			{
				LogBindingCreated(_logger, binding.Queue, binding.Exchange, binding.RoutingKey ?? string.Empty);
			}
		}

		return (exchanges, queues);
	}

	/// <summary>
	/// Maps the queue-level limits onto the AMQP queue-declare argument table, alongside any arguments
	/// the caller supplied verbatim. A caller-supplied key always wins.
	/// </summary>
	private static Dictionary<string, object?> BuildConfiguredQueueArguments(RabbitMQQueueOptions queue)
	{
		var arguments = ToArguments(queue.Arguments) ?? new Dictionary<string, object?>(StringComparer.Ordinal);

		if (queue.MessageTtl is { } ttl && ttl > TimeSpan.Zero && !arguments.ContainsKey(MessageTtlKey))
		{
			arguments[MessageTtlKey] = (long)ttl.TotalMilliseconds;
		}

		if (queue.MaxLength is { } maxLength && maxLength > 0 && !arguments.ContainsKey(MaxLengthKey))
		{
			arguments[MaxLengthKey] = maxLength;
		}

		if (queue.MaxLengthBytes is { } maxLengthBytes && maxLengthBytes > 0 && !arguments.ContainsKey(MaxLengthBytesKey))
		{
			arguments[MaxLengthBytesKey] = maxLengthBytes;
		}

		return arguments;
	}

	private static Dictionary<string, object?>? ToArguments(Dictionary<string, object> source) =>
		source.Count == 0
			? null
			: source.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value, StringComparer.Ordinal);

	private static string MapExchangeType(RabbitMQExchangeType exchangeType) => exchangeType switch
	{
		RabbitMQExchangeType.Direct => ExchangeType.Direct,
		RabbitMQExchangeType.Fanout => ExchangeType.Fanout,
		RabbitMQExchangeType.Headers => ExchangeType.Headers,
		_ => ExchangeType.Topic,
	};

	private string ResolveExchangeName() =>
		!string.IsNullOrWhiteSpace(_options.Exchange)
			? _options.Exchange
			: _cloudEventOptions?.Exchange.DefaultExchange ?? string.Empty;

	private string ResolveQueueName() =>
		!string.IsNullOrWhiteSpace(_options.Queue.QueueName)
			? _options.Queue.QueueName
			: _cloudEventOptions?.DefaultQueue ?? string.Empty;

	private string ResolveExchangeType() =>
		MapExchangeType(_cloudEventOptions?.Exchange.ExchangeType ?? RabbitMQExchangeType.Topic);

	/// <summary>
	/// Adds the queue type and dead-letter arguments the consumed queue needs, whoever declares it. A key the caller
	/// already set is kept.
	/// </summary>
	private void AddConsumedQueueArguments(Dictionary<string, object?> arguments)
	{
		if (_cloudEventOptions?.UseQuorumQueues == true &&
			!arguments.ContainsKey(QueueTypeKey))
		{
			arguments[QueueTypeKey] = QuorumQueueType;
		}

		var deadLetterExchange = ResolveDeadLetterExchange();
		if (!string.IsNullOrWhiteSpace(deadLetterExchange) &&
			!arguments.ContainsKey(DeadLetterExchangeKey))
		{
			arguments[DeadLetterExchangeKey] = deadLetterExchange;
		}

		if (!string.IsNullOrWhiteSpace(_options.DeadLetter.DeadLetterRoutingKey) &&
			!arguments.ContainsKey(DeadLetterRoutingKey))
		{
			arguments[DeadLetterRoutingKey] = _options.DeadLetter.DeadLetterRoutingKey;
		}
	}

	private Dictionary<string, object?> BuildQueueArguments()
	{
		var arguments = new Dictionary<string, object?>(_options.Queue.QueueArguments, StringComparer.Ordinal);
		AddConsumedQueueArguments(arguments);

		if (_cloudEventOptions?.Exchange.MessageTtl is { } ttl &&
			ttl > TimeSpan.Zero &&
			!arguments.ContainsKey(MessageTtlKey))
		{
			arguments[MessageTtlKey] = (long)ttl.TotalMilliseconds;
		}

		return arguments;
	}

	private string? ResolveDeadLetterExchange()
	{
		if (_options.DeadLetter.EnableDeadLetterExchange && !string.IsNullOrWhiteSpace(_options.DeadLetter.DeadLetterExchange))
		{
			return _options.DeadLetter.DeadLetterExchange;
		}

		if (_cloudEventOptions?.DeadLetter.EnableDeadLetterExchange == true &&
			!string.IsNullOrWhiteSpace(_cloudEventOptions.DeadLetter.DeadLetterExchange))
		{
			return _cloudEventOptions.DeadLetter.DeadLetterExchange;
		}

		return null;
	}

	private async Task EnsureDeadLetterExchangeAsync(
		IChannel channel, HashSet<string> declaredExchanges, HashSet<string> declaredQueues, CancellationToken cancellationToken)
	{
		var deadLetterExchange = ResolveDeadLetterExchange();
		if (string.IsNullOrWhiteSpace(deadLetterExchange))
		{
			return;
		}

		// A dead-letter exchange or queue the builder declared is not declared again here, for the same reason as the
		// default pair: a second declaration with other settings is refused by the broker.
		if (!declaredExchanges.Contains(deadLetterExchange))
		{
			await DeclareDeadLetterExchangeAsync(channel, deadLetterExchange, cancellationToken).ConfigureAwait(false);
		}

		// A dead-letter exchange with no queue bound to it silently discards everything routed to it,
		// so the configured dead-letter queue is declared and bound in the same pass.
		var deadLetterQueue = _deadLetter?.Queue;
		if (string.IsNullOrWhiteSpace(deadLetterQueue))
		{
			return;
		}

		var deadLetterRoutingKey = _options.DeadLetter.DeadLetterRoutingKey
			?? _deadLetter?.RoutingKey
			?? string.Empty;

		if (!declaredQueues.Contains(deadLetterQueue))
		{
			_ = await channel
				.QueueDeclareAsync(
					queue: deadLetterQueue,
					durable: true,
					exclusive: false,
					autoDelete: false,
					arguments: null,
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (_logger is not null)
			{
				LogQueueDeclared(_logger, deadLetterQueue, durable: true, autoDelete: false);
			}
		}

		await channel
			.QueueBindAsync(
				queue: deadLetterQueue,
				exchange: deadLetterExchange,
				routingKey: deadLetterRoutingKey,
				arguments: null,
				cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		if (_logger is not null)
		{
			LogBindingCreated(_logger, deadLetterQueue, deadLetterExchange, deadLetterRoutingKey);
		}
	}

	private async Task DeclareDeadLetterExchangeAsync(IChannel channel, string deadLetterExchange, CancellationToken cancellationToken)
	{
		await channel
			.ExchangeDeclareAsync(
				exchange: deadLetterExchange,
				type: ExchangeType.Direct,
				durable: _cloudEventOptions?.Exchange.DurableExchanges ?? true,
				autoDelete: false,
				arguments: null,
				cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		if (_logger is not null)
		{
			LogExchangeDeclared(_logger, deadLetterExchange, ExchangeType.Direct);
		}
	}
}
