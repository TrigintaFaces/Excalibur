// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// Internal implementation of the Kafka consumer builder.
/// </summary>
public sealed class KafkaConsumerBuilder
{
	private readonly KafkaConsumerOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="KafkaConsumerBuilder"/> class.
	/// </summary>
	/// <param name="options">The consumer options to configure.</param>
	internal KafkaConsumerBuilder(KafkaConsumerOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <inheritdoc/>
	public KafkaConsumerBuilder GroupId(string groupId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
		_options.GroupId = groupId;
		return this;
	}

	/// <inheritdoc/>
	public KafkaConsumerBuilder AutoOffsetReset(KafkaOffsetReset offsetReset)
	{
		_options.AutoOffsetReset = offsetReset;
		return this;
	}

	/// <inheritdoc/>
	public KafkaConsumerBuilder EnableAutoCommit(bool enable = true)
	{
		_options.EnableAutoCommit = enable;
		return this;
	}

	/// <summary>Sets the auto-commit interval when auto-commit is enabled.</summary>
	public KafkaConsumerBuilder AutoCommitInterval(TimeSpan interval)
	{
		if (interval <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(interval), "Auto-commit interval must be positive.");
		}

		_options.AutoCommitInterval = interval;
		return this;
	}

	/// <inheritdoc/>
	public KafkaConsumerBuilder SessionTimeout(TimeSpan timeout)
	{
		if (timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(timeout), "Session timeout must be positive.");
		}

		_options.SessionTimeout = timeout;
		return this;
	}

	/// <summary>Sets the maximum poll interval before consumer failure.</summary>
	public KafkaConsumerBuilder MaxPollInterval(TimeSpan interval)
	{
		if (interval <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(interval), "Max poll interval must be positive.");
		}

		_options.MaxPollInterval = interval;
		return this;
	}

	/// <summary>Sets the maximum messages to fetch in a single poll.</summary>
	public KafkaConsumerBuilder MaxBatchSize(int maxMessages)
	{
		if (maxMessages <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(maxMessages), "Max batch size must be greater than zero.");
		}

		_options.MaxBatchSize = maxMessages;
		return this;
	}

	/// <inheritdoc/>
	public KafkaConsumerBuilder WithConfig(string key, string value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(key);
		_options.AdditionalConfig[key] = value;
		return this;
	}
}
