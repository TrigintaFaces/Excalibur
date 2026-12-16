// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>Builds the private, nontransactional writer whose confirmation permits source settlement.</summary>
internal static class KafkaDeadLetterProducerFactory
{
	internal static KafkaDeadLetterProducer CreateOwned(
		IOptions<KafkaOptions> kafkaOptions,
		IOptions<KafkaCloudEventOptions> producerOptions,
		IOptions<KafkaDeadLetterOptions> deadLetterOptions,
		ILogger<KafkaDeadLetterProducer> logger,
		Func<ProducerConfig, IProducer<string, byte[]>>? buildProducer = null)
	{
		ArgumentNullException.ThrowIfNull(kafkaOptions);
		ArgumentNullException.ThrowIfNull(producerOptions);
		ArgumentNullException.ThrowIfNull(deadLetterOptions);
		ArgumentNullException.ThrowIfNull(logger);

		// IOptions.Value can execute consumer code. Read each once, before acquiring a native resource.
		var connection = kafkaOptions.Value;
		var publishing = producerOptions.Value;
		var deadLetter = deadLetterOptions.Value;
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(publishing);
		ArgumentNullException.ThrowIfNull(deadLetter);
		var validation = new KafkaDeadLetterOptionsValidator().Validate(Microsoft.Extensions.Options.Options.DefaultName, deadLetter);
		if (validation.Failed)
		{
			throw new OptionsValidationException(Microsoft.Extensions.Options.Options.DefaultName, typeof(KafkaDeadLetterOptions), validation.Failures);
		}

		var config = BuildConfig(connection, publishing);
		return CreateOwned(config, deadLetter, logger, buildProducer ?? BuildProducer);
	}

	internal static KafkaDeadLetterProducer CreateOwned(
		ProducerConfig config,
		KafkaDeadLetterOptions deadLetter,
		ILogger<KafkaDeadLetterProducer> logger,
		Func<ProducerConfig, IProducer<string, byte[]>> buildProducer)
	{
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(deadLetter);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(buildProducer);
		IProducer<string, byte[]>? producer = null;
		try
		{
			producer = buildProducer(config)
				?? throw new InvalidOperationException("The Kafka dead-letter producer factory returned no client.");
			return new KafkaDeadLetterProducer(producer, deadLetter, logger, ownsProducer: true);
		}
		catch
		{
			try
			{
				producer?.Dispose();
			}
			catch (Exception)
			{
				// Rollback must preserve the original construction failure.
			}
			throw;
		}
	}

	internal static ProducerConfig BuildConfig(KafkaOptions connection, KafkaCloudEventOptions publishing)
	{
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(publishing);
		var inherited = KafkaProducerConfigBuilder.Build(connection, publishing);
		// Confluent Config constructors can alias a supplied dictionary. Own the copy before changing it.
		var settings = inherited.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
		_ = settings.Remove("transactional.id");
		// Confluent.Kafka 2.14 rejects this key even when false; its default reports every outcome.
		_ = settings.Remove("delivery.report.only.error");
		settings["acks"] = "-1";
		settings["request.required.acks"] = "-1";
		return new ProducerConfig(settings)
		{
			EnableBackgroundPoll = true,
			EnableDeliveryReports = true,
			DeliveryReportFields = "status",
		};
	}

	private static IProducer<string, byte[]> BuildProducer(ProducerConfig config) =>
		new ProducerBuilder<string, byte[]>(config).Build();
}
