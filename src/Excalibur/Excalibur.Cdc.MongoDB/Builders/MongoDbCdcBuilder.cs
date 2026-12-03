// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using MongoDB.Driver;

namespace Excalibur.Cdc.MongoDB;

/// <summary>
/// Internal implementation of the MongoDB CDC builder.
/// </summary>
public sealed class MongoDbCdcBuilder
{
	private readonly MongoDbCdcOptions _options;

	internal MongoDbCdcBuilder(MongoDbCdcOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <summary>Gets the state store configure callback.</summary>
	internal Action<ICdcStateStoreBuilder>? StateStoreConfigure { get; private set; }

	/// <summary>Gets the source BindConfiguration section path.</summary>
	internal string? SourceBindConfigurationPath { get; private set; }

	/// <summary>Gets the pre-configured client instance.</summary>
	internal IMongoClient? ClientInstance { get; private set; }

	/// <summary>Gets the client factory.</summary>
	internal Func<IServiceProvider, IMongoClient>? ClientFactoryFunc { get; private set; }

	/// <summary>
	/// Sets the MongoDB connection string for the CDC source.
	/// </summary>
	/// <param name="connectionString">The MongoDB connection string.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder ConnectionString(string connectionString)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		_options.Connection.ConnectionString = connectionString;
		ClientInstance = null;
		ClientFactoryFunc = null;
		return this;
	}

	/// <summary>
	/// Sets a pre-configured <see cref="IMongoClient"/> instance for the CDC source.
	/// </summary>
	/// <param name="client">The MongoDB client.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder Client(IMongoClient client)
	{
		ArgumentNullException.ThrowIfNull(client);
		ClientInstance = client;
		_options.Connection.ConnectionString = null!;
		ClientFactoryFunc = null;
		return this;
	}

	/// <summary>
	/// Sets a factory that resolves an <see cref="IMongoClient"/> from DI.
	/// </summary>
	/// <param name="clientFactory">A factory returning an <see cref="IMongoClient"/>.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder ClientFactory(Func<IServiceProvider, IMongoClient> clientFactory)
	{
		ArgumentNullException.ThrowIfNull(clientFactory);
		ClientFactoryFunc = clientFactory;
		_options.Connection.ConnectionString = null!;
		ClientInstance = null;
		return this;
	}

	/// <summary>
	/// Sets the database name for CDC processing.
	/// </summary>
	/// <param name="databaseName">The database name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder DatabaseName(string databaseName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
		_options.DatabaseName = databaseName;
		return this;
	}

	/// <summary>
	/// Sets the collection names to watch for changes.
	/// </summary>
	/// <param name="collectionNames">The collection names to watch.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder CollectionNames(params string[] collectionNames)
	{
		ArgumentNullException.ThrowIfNull(collectionNames);
		_options.CollectionNames = collectionNames;
		return this;
	}

	/// <summary>
	/// Sets the unique processor identifier for this CDC instance.
	/// </summary>
	/// <param name="processorId">The processor identifier.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder ProcessorId(string processorId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(processorId);
		_options.ProcessorId = processorId;
		return this;
	}

	/// <summary>Sets the number of changes to process in a single batch.</summary>
	public MongoDbCdcBuilder BatchSize(int batchSize)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		_options.BatchSize = batchSize;
		return this;
	}

	/// <summary>Sets the interval between reconnection attempts.</summary>
	public MongoDbCdcBuilder ReconnectInterval(TimeSpan interval)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
		_options.ReconnectInterval = interval;
		return this;
	}

	/// <summary>Configures a separate connection for CDC state persistence.</summary>
	public MongoDbCdcBuilder WithStateStore(Action<ICdcStateStoreBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(configure);
		StateStoreConfigure = configure;
		return this;
	}

	/// <summary>
	/// Binds MongoDB CDC source options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.
	/// </summary>
	/// <param name="sectionPath">The configuration section path (e.g., "Cdc:MongoDB").</param>
	/// <returns>The builder for fluent chaining.</returns>
	public MongoDbCdcBuilder BindConfiguration(string sectionPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
		SourceBindConfigurationPath = sectionPath;
		return this;
	}
}
