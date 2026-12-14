// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>Captures one endpoint's configuration and transfers its private clients to one manager.</summary>
internal static class KafkaDeadLetterManagerFactory
{
	internal static KafkaDeadLetterQueueManager Create(IServiceProvider services, string name)
	{
		var registration = services.GetRequiredKeyedService<KafkaDeadLetterRegistration>(name);
		var optionsName = registration.OptionsName;
		var connection = services.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(optionsName);
		var publishing = services.GetRequiredService<IOptionsMonitor<KafkaCloudEventOptions>>().Get(optionsName);
		var options = Snapshot(services.GetRequiredService<IOptionsMonitor<KafkaDeadLetterOptions>>().Get(optionsName));
		var retry = Snapshot(services.GetRequiredService<IOptions<KafkaRetryOptions>>().Value);
		var producerLogger = services.GetRequiredService<ILogger<KafkaDeadLetterProducer>>();
		var consumerLogger = services.GetRequiredService<ILogger<KafkaDeadLetterConsumer>>();
		var managerLogger = services.GetRequiredService<ILogger<KafkaDeadLetterQueueManager>>();
		var clients = services.GetRequiredService<KafkaDeadLetterClientFactory>();

		var validation = new KafkaDeadLetterOptionsValidator().Validate(optionsName, options);
		if (validation.Failed)
		{
			throw new OptionsValidationException(optionsName, typeof(KafkaDeadLetterOptions), validation.Failures);
		}

		// Finish both native configurations and every retained scalar before the first native callback.
		// Neither the manager nor its private wrappers retain an options-monitor value supplied by the host.
		var sourceTopic = string.IsNullOrWhiteSpace(connection.Topic) ? "default" : connection.Topic;
		var producerConfig = KafkaDeadLetterProducerFactory.BuildConfig(connection, publishing);
		var consumerConfig = KafkaDeadLetterConsumer.BuildConfig(connection, options);
		KafkaDeadLetterProducer? producer = null;
		KafkaDeadLetterConsumer? consumer = null;
		try
		{
			producer = KafkaDeadLetterProducerFactory.CreateOwned(producerConfig, options, producerLogger, clients.CreateProducer);
			consumer = new KafkaDeadLetterConsumer(consumerConfig, options, consumerLogger, clients.CreateConsumerBuilder);
			return new KafkaDeadLetterQueueManager(producer, consumer, options, sourceTopic, retry,
				managerLogger, ownsProducer: true, isLegacyUnnamed: registration.IsLegacyUnnamed);
		}
		catch
		{
			// Until the manager returns successfully, these locals own every returned resource.
			// Each rollback is independent and cannot replace the original construction failure.
			try
			{
				consumer?.Dispose();
			}
			catch (Exception)
			{
			}
			try
			{
				producer?.Dispose();
			}
			catch (Exception)
			{
			}
			throw;
		}
	}

	private static KafkaDeadLetterOptions Snapshot(KafkaDeadLetterOptions options) => new()
	{
		TopicSuffix = options.TopicSuffix,
		ConsumerGroupId = options.ConsumerGroupId,
		MaxDeliveryAttempts = options.MaxDeliveryAttempts,
		MessageRetentionPeriod = options.MessageRetentionPeriod,
		IncludeStackTrace = options.IncludeStackTrace,
		ProduceTimeout = options.ProduceTimeout,
		ConsumeTimeout = options.ConsumeTimeout,
		MaxTrackedRecords = options.MaxTrackedRecords,
		MaxRetainedBytes = options.MaxRetainedBytes,
		MaxRetainedRecordBytes = options.MaxRetainedRecordBytes,
		AutoCreateTopics = options.AutoCreateTopics,
		TopicPartitions = options.TopicPartitions,
		TopicReplicationFactor = options.TopicReplicationFactor,
	};

	private static KafkaRetryOptions Snapshot(KafkaRetryOptions options) => new()
	{
		MaxRetryAttempts = options.MaxRetryAttempts,
		RetryDelay = options.RetryDelay,
		UseExponentialBackoff = options.UseExponentialBackoff,
		BackoffMultiplier = options.BackoffMultiplier,
		MaxRetryDelay = options.MaxRetryDelay,
		UseJitter = options.UseJitter,
	};
}
