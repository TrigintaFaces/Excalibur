// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

namespace Excalibur.Outbox.SqlServer;

/// <summary>
/// Internal implementation of the SQL Server outbox builder.
/// </summary>
/// <remarks>
/// <para>
/// Connection overloads use <b>last-wins</b> semantics: each connection method
/// clears any previously configured connection state to prevent ambiguity.
/// </para>
/// <para>
/// Feature-specific methods (schema/table names) are additive and do not
/// clear connection state.
/// </para>
/// </remarks>
public sealed class SqlServerOutboxBuilder
{
	private readonly SqlServerOutboxOptions _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxBuilder"/> class.
	/// </summary>
	/// <param name="options">The SQL Server outbox options to configure.</param>
	internal SqlServerOutboxBuilder(SqlServerOutboxOptions options)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
	}

	/// <summary>
	/// Gets the connection factory, if configured via <see cref="ConnectionFactory"/>.
	/// </summary>
	internal Func<IServiceProvider, Func<SqlConnection>>? ConnectionFactoryFunc { get; private set; }

	/// <summary>
	/// Gets the connection string name for resolution from IConfiguration.
	/// </summary>
	internal string? ConnectionStringNameValue { get; private set; }

	/// <summary>
	/// Gets the BindConfiguration section path, if set.
	/// </summary>
	internal string? BindConfigurationPath { get; private set; }

	// --- Connection overloads (last-wins: each clears the others) ---

	/// <summary>
	/// Sets the SQL Server connection string.
	/// </summary>
	/// <param name="connectionString">The SQL Server connection string.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="connectionString"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder ConnectionString(string connectionString)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

		_options.ConnectionString = connectionString;
		ConnectionFactoryFunc = null;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		return this;
	}

	/// <summary>
	/// Sets a factory function that creates SQL connections.
	/// Use for Azure Managed Identity, Key Vault, or custom connection pooling.
	/// </summary>
	/// <param name="connectionFactory">
	/// A factory receiving <see cref="IServiceProvider"/> and returning a
	/// <c>Func&lt;SqlConnection&gt;</c> that creates connections on demand.
	/// </param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="connectionFactory"/> is null.
	/// </exception>
	public SqlServerOutboxBuilder ConnectionFactory(
		Func<IServiceProvider, Func<SqlConnection>> connectionFactory)
	{
		ArgumentNullException.ThrowIfNull(connectionFactory);

		ConnectionFactoryFunc = connectionFactory;
		_options.ConnectionString = string.Empty;
		ConnectionStringNameValue = null;
		BindConfigurationPath = null;
		return this;
	}

	/// <summary>
	/// Resolves the connection string from <c>IConfiguration.GetConnectionString(name)</c>
	/// at service resolution time.
	/// </summary>
	/// <param name="name">The connection string name in the <c>ConnectionStrings</c> section.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="name"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder ConnectionStringName(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		ConnectionStringNameValue = name;
		_options.ConnectionString = string.Empty;
		ConnectionFactoryFunc = null;
		BindConfigurationPath = null;
		return this;
	}

	/// <summary>
	/// Binds options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.
	/// </summary>
	/// <param name="sectionPath">The configuration section path (e.g., "Outbox:SqlServer").</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="sectionPath"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder BindConfiguration(string sectionPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);

		BindConfigurationPath = sectionPath;
		_options.ConnectionString = string.Empty;
		ConnectionFactoryFunc = null;
		ConnectionStringNameValue = null;
		return this;
	}

	// --- Feature-specific configuration ---

	/// <summary>
	/// Sets the schema name for the outbox tables. Default: "dbo".
	/// </summary>
	/// <param name="schema">The schema name (e.g., "dbo", "Messaging").</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="schema"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder SchemaName(string schema)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(schema);
		_options.Tables.SchemaName = schema;
		return this;
	}

	/// <summary>
	/// Sets the table name for storing outbox messages. Default: "OutboxMessages".
	/// </summary>
	/// <param name="tableName">The table name.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="tableName"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder TableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.Tables.OutboxTableName = tableName;
		return this;
	}

	/// <summary>
	/// Sets the table name for storing transport delivery records. Default: "OutboxMessageTransports".
	/// </summary>
	/// <param name="tableName">The table name for transport records.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentException">
	/// Thrown when <paramref name="tableName"/> is null or whitespace.
	/// </exception>
	public SqlServerOutboxBuilder TransportsTableName(string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		_options.Tables.TransportsTableName = tableName;
		return this;
	}

	/// <summary>
	/// Sets the command timeout for SQL operations.
	/// </summary>
	/// <param name="timeout">The command timeout. Must be positive.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public SqlServerOutboxBuilder CommandTimeout(TimeSpan timeout)
	{
		if (timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Command timeout must be positive.");
		}

		_options.Processing.CommandTimeoutSeconds = (int)timeout.TotalSeconds;
		return this;
	}

	/// <summary>
	/// Enables or disables row-level locking for concurrent access.
	/// </summary>
	/// <param name="enable">True to enable row-level locking.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public SqlServerOutboxBuilder UseRowLocking(bool enable = true)
	{
		_options.Processing.UseRowLocking = enable;
		return this;
	}

	/// <summary>
	/// Sets the default batch size for retrieving messages.
	/// </summary>
	/// <param name="size">The batch size. Must be greater than 0.</param>
	/// <returns>The builder for fluent chaining.</returns>
	public SqlServerOutboxBuilder DefaultBatchSize(int size)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(size, 0);
		_options.Processing.DefaultBatchSize = size;
		return this;
	}

	internal bool HealthChecksEnabled { get; private set; }
	internal string HealthCheckName { get; private set; } = "sqlserver-outbox";

	/// <summary>
	/// Enables SQL Server health checks for the outbox store.
	/// </summary>
	/// <remarks>
	/// The check queries the outbox store itself, so it distinguishes a reachable database from a
	/// usable outbox: a database that answers while the outbox table cannot serve the drain reports
	/// unhealthy. Because it issues a query, treat it as a READINESS check rather than a liveness one.
	/// </remarks>
	/// <param name="name">Optional health check name. Default: "sqlserver-outbox".</param>
	/// <returns>The builder for fluent chaining.</returns>
	public SqlServerOutboxBuilder EnableHealthChecks(string? name = null)
	{
		HealthChecksEnabled = true;
		if (!string.IsNullOrWhiteSpace(name))
		{
			HealthCheckName = name;
		}

		return this;
	}
}
