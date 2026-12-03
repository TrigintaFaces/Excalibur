// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Internal implementation of the Kafka producer builder.
/// </summary>
public sealed class KafkaProducerBuilder
{
	private readonly KafkaProducerOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaProducerBuilder"/> class.
	/// </summary>
	/// <param name="options">The producer options to configure.</param>
	internal KafkaProducerBuilder(KafkaProducerOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <inheritdoc/>
	public KafkaProducerBuilder ClientId(string clientId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
		_options.ClientId = clientId;
		return this;
	}

	/// <inheritdoc/>
	public KafkaProducerBuilder Acks(KafkaAckLevel acks)
	{
		_options.Acks = acks;
		return this;
	}

	/// <inheritdoc/>
	public KafkaProducerBuilder EnableIdempotence(bool enable = true)
	{
		_options.EnableIdempotence = enable;
		return this;
	}

	/// <inheritdoc/>
	public KafkaProducerBuilder CompressionType(KafkaCompressionType compressionType)
	{
		_options.CompressionType = compressionType;
		return this;
	}

	/// <summary>Enables transactional messaging.</summary>
	public KafkaProducerBuilder EnableTransactions(string transactionalId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(transactionalId);
		_options.EnableTransactions = true;
		_options.TransactionalId = transactionalId;
		return this;
	}

	/// <summary>Sets the max time to wait for a batch to fill before sending.</summary>
	public KafkaProducerBuilder LingerMs(TimeSpan linger)
	{
		if (linger < TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(linger), "Linger time cannot be negative.");
		}

		_options.LingerMs = linger;
		return this;
	}

	/// <summary>Sets the maximum batch size in bytes.</summary>
	public KafkaProducerBuilder BatchSize(int batchSize)
	{
		if (batchSize <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be greater than zero.");
		}

		_options.BatchSize = batchSize;
		return this;
	}

	/// <inheritdoc/>
	public KafkaProducerBuilder WithConfig(string key, string value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(key);
		_options.AdditionalConfig[key] = value;
		return this;
	}
}
