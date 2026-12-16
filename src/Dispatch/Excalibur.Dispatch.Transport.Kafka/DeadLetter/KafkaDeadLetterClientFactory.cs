// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>Creates private native clients without registering disposable client aliases.</summary>
internal sealed class KafkaDeadLetterClientFactory
{
	private readonly Func<ProducerConfig, IProducer<string, byte[]>> _createProducer;
	private readonly Func<ConsumerConfig, ConsumerBuilder<string, byte[]>> _createConsumerBuilder;

	internal KafkaDeadLetterClientFactory()
		: this(static config => new ProducerBuilder<string, byte[]>(config).Build(),
			static config => new ConsumerBuilder<string, byte[]>(config))
	{
	}

	internal KafkaDeadLetterClientFactory(
		Func<ProducerConfig, IProducer<string, byte[]>> createProducer,
		Func<ConsumerConfig, ConsumerBuilder<string, byte[]>> createConsumerBuilder)
	{
		_createProducer = createProducer ?? throw new ArgumentNullException(nameof(createProducer));
		_createConsumerBuilder = createConsumerBuilder ?? throw new ArgumentNullException(nameof(createConsumerBuilder));
	}

	internal IProducer<string, byte[]> CreateProducer(ProducerConfig config) =>
		_createProducer(config) ?? throw new InvalidOperationException("The Kafka dead-letter producer factory returned no client.");

	internal ConsumerBuilder<string, byte[]> CreateConsumerBuilder(ConsumerConfig config) =>
		_createConsumerBuilder(config) ?? throw new InvalidOperationException("The Kafka dead-letter consumer factory returned no builder.");
}
