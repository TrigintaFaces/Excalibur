// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBv2;

namespace Excalibur.Cdc.DynamoDb;

/// <summary>
/// Internal implementation of the DynamoDB CDC builder.
/// </summary>
public sealed class DynamoDbCdcBuilder
{
	private readonly DynamoDbCdcOptions _options;

	internal DynamoDbCdcBuilder(DynamoDbCdcOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <summary>Gets the state client factory if set via <see cref="WithStateStore(Func{IServiceProvider, IAmazonDynamoDB})"/>.</summary>
	internal Func<IServiceProvider, IAmazonDynamoDB>? StateClientFactory { get; private set; }

	/// <summary>Gets the state store configure callback.</summary>
	internal Action<ICdcStateStoreBuilder>? StateStoreConfigure { get; private set; }

	/// <summary>Gets the source BindConfiguration section path.</summary>
	internal string? SourceBindConfigurationPath { get; private set; }

	/// <summary>
	/// Sets the DynamoDB table name for CDC processing.
	/// </summary>
	/// <param name="tableName">The DynamoDB table name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public DynamoDbCdcBuilder TableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.TableName = tableName;
		return this;
	}

	/// <summary>
	/// Sets the DynamoDB stream ARN for CDC processing.
	/// </summary>
	/// <param name="streamArn">The stream ARN.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// <para>
	/// If not specified, the stream ARN is auto-discovered from the table.
	/// </para>
	/// </remarks>
	public DynamoDbCdcBuilder StreamArn(string streamArn)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(streamArn);
		_options.StreamArn = streamArn;
		return this;
	}

	/// <summary>
	/// Sets the unique processor name for this CDC instance.
	/// </summary>
	/// <param name="processorName">The processor name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public DynamoDbCdcBuilder ProcessorName(string processorName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);
		_options.ProcessorName = processorName;
		return this;
	}

	/// <summary>Sets the maximum number of records per batch.</summary>
	public DynamoDbCdcBuilder MaxBatchSize(int maxBatchSize)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
		_options.MaxBatchSize = maxBatchSize;
		return this;
	}

	/// <summary>Sets the interval between stream polls.</summary>
	public DynamoDbCdcBuilder PollInterval(TimeSpan interval)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
		_options.PollInterval = interval;
		return this;
	}

	/// <summary>Configures a separate DynamoDB client factory for state persistence.</summary>
	public DynamoDbCdcBuilder WithStateStore(Func<IServiceProvider, IAmazonDynamoDB> clientFactory)
	{
		ArgumentNullException.ThrowIfNull(clientFactory);
		StateClientFactory = clientFactory;
		return this;
	}

	/// <summary>
	/// Configures the state store with an explicit DynamoDB client factory and a nested
	/// state-store configuration callback.
	/// </summary>
	public DynamoDbCdcBuilder WithStateStore(
		Func<IServiceProvider, IAmazonDynamoDB> clientFactory,
		Action<ICdcStateStoreBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(clientFactory);
		ArgumentNullException.ThrowIfNull(configure);
		StateClientFactory = clientFactory;
		StateStoreConfigure = configure;
		return this;
	}

	/// <summary>
	/// Binds DynamoDB CDC source options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.
	/// </summary>
	/// <param name="sectionPath">The configuration section path (e.g., "Cdc:DynamoDb").</param>
	/// <returns>The builder for fluent chaining.</returns>
	public DynamoDbCdcBuilder BindConfiguration(string sectionPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
		SourceBindConfigurationPath = sectionPath;
		return this;
	}
}
