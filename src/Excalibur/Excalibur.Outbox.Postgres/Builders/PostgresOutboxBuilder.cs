// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;

using Npgsql;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Internal implementation of the Postgres outbox builder.
/// </summary>
public sealed class PostgresOutboxBuilder
{
	private readonly PostgresOutboxStoreOptions _options;
	private readonly List<Action<PostgresOutboxStoreOptions>> _configurationOverrides = [];

	internal Action<PostgresOutboxStoreOptions>[] ConfigurationOverrides => [.. _configurationOverrides];

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresOutboxBuilder"/> class.
	/// </summary>
	/// <param name="options">The Postgres outbox options to configure.</param>
	internal PostgresOutboxBuilder(PostgresOutboxStoreOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <summary>
	/// Gets the configured connection string, if set via <see cref="ConnectionString"/>.
	/// </summary>
	internal string? ConfiguredConnectionString { get; private set; }

	/// <summary>
	/// Gets the configured IDb factory, if set via <see cref="ConnectionFactory"/>.
	/// </summary>
	internal Func<IServiceProvider, IDb>? ConfiguredDbFactory { get; private set; }

	internal bool FenceTableNameConfigured { get; private set; }

	internal string? ConnectionStringNameValue { get; private set; }
	internal string? BindConfigurationPath { get; private set; }
	internal NpgsqlDataSource? DataSourceInstance { get; private set; }
	internal Func<IServiceProvider, NpgsqlDataSource>? DataSourceFactoryFunc { get; private set; }

	/// <summary>
	/// Sets the connection string for the Postgres outbox database.
	/// </summary>
	/// <param name="connectionString">The Postgres connection string.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="connectionString"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This is the recommended way to provide a connection string for the outbox store.
	/// Mutually exclusive with <see cref="ConnectionFactory"/>. The last one set wins.
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder ConnectionString(string connectionString)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
		ConfiguredConnectionString = connectionString;
		ConfiguredDbFactory = null;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		DataSourceInstance = null;
		DataSourceFactoryFunc = null;
		return this;
	}

	/// <summary>
	/// Sets a factory function that provides an <see cref="Excalibur.Data.IDb"/> instance.
	/// </summary>
	/// <param name="dbFactory">A factory function that provides an <see cref="Excalibur.Data.IDb"/> instance.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="dbFactory"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Use this for advanced scenarios like multi-database setups,
	/// custom connection pooling, or IDb integration.
	/// Mutually exclusive with <see cref="ConnectionString"/>. The last one set wins.
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder ConnectionFactory(Func<IServiceProvider, IDb> dbFactory)
	{
		ArgumentNullException.ThrowIfNull(dbFactory);
		ConfiguredDbFactory = dbFactory;
		ConfiguredConnectionString = null;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		DataSourceInstance = null;
		DataSourceFactoryFunc = null;
		return this;
	}

	/// <summary>
	/// Sets the schema name for the outbox tables.
	/// </summary>
	/// <param name="schema">The schema name (e.g., "public", "messaging").</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="schema"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Default is "public". Use this to organize outbox tables in a specific schema.
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder SchemaName(string schema)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(schema);
		_options.SchemaName = schema;
		RecordOverride(options => options.SchemaName = schema);
		return this;
	}

	/// <summary>
	/// Sets the table name for storing outbox messages.
	/// </summary>
	/// <param name="tableName">The table name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="tableName"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Default is "outbox".
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder TableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.OutboxTableName = tableName;
		RecordOverride(options => options.OutboxTableName = tableName);
		return this;
	}

	/// <summary>
	/// Sets the table name for storing dead letter messages.
	/// </summary>
	/// <param name="tableName">The table name for dead letters.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="tableName"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Default is "outbox_dead_letters".
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder DeadLetterTableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.DeadLetterTableName = tableName;
		RecordOverride(options => options.DeadLetterTableName = tableName);
		return this;
	}

	/// <summary>
	/// Sets the name of the table that holds the leadership-fencing high-water mark.
	/// </summary>
	/// <param name="tableName">The fence control-table name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="tableName"/> is null, empty, or whitespace.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Default is "outbox_fence". The table is created in the schema set by <see cref="SchemaName"/>; a host
	/// that renames it must create the table under that name, because the packaged schema script uses the default.
	/// </para>
	/// </remarks>
	public PostgresOutboxBuilder FenceTableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.FenceTableName = tableName;
		FenceTableNameConfigured = true;
		RecordOverride(options => options.FenceTableName = tableName);
		return this;
	}

	/// <summary>Sets the command timeout for Postgres operations.</summary>
	public PostgresOutboxBuilder CommandTimeout(TimeSpan timeout)
	{
		if (timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Command timeout must be positive.");
		}

		// PostgresOutboxStoreOptions inherits from OutboxOptions which has BatchProcessing sub-options
		_options.BatchProcessing.BatchProcessingTimeout = timeout;
		RecordOverride(options => options.BatchProcessing.BatchProcessingTimeout = timeout);
		return this;
	}

	/// <summary>Sets the reservation timeout for message processing.</summary>
	public PostgresOutboxBuilder ReservationTimeout(TimeSpan timeout)
	{
		if (timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Reservation timeout must be positive.");
		}

		_options.ReservationTimeout = (int)timeout.TotalSeconds;
		RecordOverride(options => options.ReservationTimeout = (int)timeout.TotalSeconds);
		return this;
	}

	/// <summary>
	/// Wakes outbox drains through a PostgreSQL notification on <paramref name="channel"/> when a message is
	/// staged, instead of only on the polling interval. See <see cref="PostgresOutboxStoreOptions.NotificationChannel"/>.
	/// </summary>
	/// <param name="channel">The notification channel; a PostgreSQL identifier shared by every instance.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public PostgresOutboxBuilder NotificationChannel(string channel)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(channel);
		_options.NotificationChannel = channel;
		RecordOverride(options => options.NotificationChannel = channel);
		return this;
	}

	/// <summary>Sets the maximum delivery attempts before dead lettering.</summary>
	public PostgresOutboxBuilder MaxAttempts(int maxAttempts)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAttempts, 0);
		_options.MaxAttempts = maxAttempts;
		RecordOverride(options => options.MaxAttempts = maxAttempts);
		return this;
	}

	/// <summary>
	/// Resolves the connection string from <c>IConfiguration.GetConnectionString(name)</c>.
	/// </summary>
	/// <param name="name">The connection string name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public PostgresOutboxBuilder ConnectionStringName(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ConnectionStringNameValue = name;
		ConfiguredConnectionString = null;
		ConfiguredDbFactory = null;
		DataSourceInstance = null;
		DataSourceFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	/// <summary>
	/// Binds options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.
	/// </summary>
	/// <param name="sectionPath">The configuration section path.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public PostgresOutboxBuilder BindConfiguration(string sectionPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
		BindConfigurationPath = sectionPath;
		_configurationOverrides.Clear();
		ConfiguredConnectionString = null;
		ConfiguredDbFactory = null;
		DataSourceInstance = null;
		DataSourceFactoryFunc = null;
		ConnectionStringNameValue = null;
		return this;
	}

	/// <summary>
	/// Sets a pre-configured <see cref="Npgsql.NpgsqlDataSource"/> directly.
	/// </summary>
	/// <param name="dataSource">The Npgsql data source.</param>
	/// <remarks>The source is borrowed and remains owned by the caller.</remarks>
	/// <returns>The builder for fluent chaining.</returns>
	public PostgresOutboxBuilder DataSource(NpgsqlDataSource dataSource)
	{
		ArgumentNullException.ThrowIfNull(dataSource);
		DataSourceInstance = dataSource;
		ConfiguredConnectionString = null;
		ConfiguredDbFactory = null;
		DataSourceFactoryFunc = null;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		return this;
	}

	/// <summary>
	/// Sets a factory function that creates an <see cref="Npgsql.NpgsqlDataSource"/>.
	/// </summary>
	/// <param name="dataSourceFactory">
	/// A factory receiving <see cref="IServiceProvider"/> and returning an <see cref="Npgsql.NpgsqlDataSource"/>.
	/// </param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <remarks>
	/// The factory must create a source exclusively for this outbox registration. The container owns and
	/// disposes that source. Use <see cref="DataSource"/> to borrow a source shared with other services.
	/// </remarks>
	public PostgresOutboxBuilder DataSourceFactory(Func<IServiceProvider, NpgsqlDataSource> dataSourceFactory)
	{
		ArgumentNullException.ThrowIfNull(dataSourceFactory);
		DataSourceFactoryFunc = dataSourceFactory;
		ConfiguredConnectionString = null;
		ConfiguredDbFactory = null;
		DataSourceInstance = null;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		return this;
	}

	private void RecordOverride(Action<PostgresOutboxStoreOptions> configure)
	{
		if (BindConfigurationPath is not null)
		{
			_configurationOverrides.Add(configure);
		}
	}
}
