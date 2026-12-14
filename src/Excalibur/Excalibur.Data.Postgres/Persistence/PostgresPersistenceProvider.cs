// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Data.Common;

using Dapper;

using Excalibur.Data.Persistence;
using Excalibur.Data.Resilience;
using Excalibur.Dispatch.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Polly;
using Polly.Retry;

namespace Excalibur.Data.Postgres.Persistence;

/// <summary>
/// Postgres implementation of the SQL persistence provider that focuses on DataRequest execution while providing Postgres-specific
/// optimizations and infrastructure concerns like retry policies, metrics collection, and connection management.
/// </summary>
/// <remarks>
/// This is the single Postgres persistence provider. Health monitoring, transaction lifecycle and
/// connection description are optional capabilities on it, reached through
/// <see cref="IPersistenceProvider.GetService"/> with <c>typeof(IPersistenceProviderHealth)</c>,
/// <c>typeof(IPersistenceProviderTransaction)</c> or <c>typeof(IPersistenceProviderConnection)</c>.
/// </remarks>
public class PostgresPersistenceProvider : ISqlPersistenceProvider, IPersistenceProviderHealth, IPersistenceProviderTransaction, IPersistenceProviderConnection, IDataRequestExecutor
{
	private readonly PostgresPersistenceOptions _options;
	private readonly ILogger<PostgresPersistenceProvider> _logger;
	private readonly PostgresPersistenceMetrics _metrics;
	private readonly AsyncRetryPolicy _retryPolicy;
	private readonly SemaphoreSlim _initializationGate = new(1, 1);
	private volatile bool _initialized;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresPersistenceProvider" /> class.
	/// </summary>
	/// <param name="options"> The persistence options. </param>
	/// <param name="logger"> The logger for diagnostic output. </param>
	/// <param name="metrics"> The metrics collector. </param>
	/// <param name="retryPolicy"> The DataRequest retry policy (optional). </param>
	public PostgresPersistenceProvider(
		IOptions<PostgresPersistenceOptions> options,
		ILogger<PostgresPersistenceProvider> logger,
		PostgresPersistenceMetrics metrics,
		IDataRequestRetryPolicy? retryPolicy = null)
	{
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));

		Name = string.IsNullOrWhiteSpace(_options.Name) ? "postgres" : _options.Name;

		// Validate options on construction
		_options.Validate();

		// Configure retry policy for transient failures
		_retryPolicy = Policy
			.Handle<NpgsqlException>(ex => ex.IsTransient)
			.Or<DbException>()
			.Or<TimeoutException>()
			.WaitAndRetryAsync(
				_options.Resilience.MaxRetryAttempts,
				retryAttempt => TimeSpan.FromMilliseconds(_options.Resilience.RetryDelayMilliseconds * Math.Pow(2, retryAttempt - 1)),
				onRetry: (exception, timespan, retryCount, context) => _logger.LogWarning(
					exception,
					"Transient failure during database operation. Retry {RetryCount}/{MaxRetries} after {Delay}ms",
					retryCount, _options.Resilience.MaxRetryAttempts, timespan.TotalMilliseconds));

		// Create or use provided DataRequest retry policy
		RetryPolicy = retryPolicy ?? new PostgresDataRequestRetryPolicy(_options, _logger);

		_logger.LogInformation(
			"Postgres persistence provider initialized with connection pooling={PoolingEnabled}, max pool size={MaxPoolSize}",
			_options.Pooling.EnableConnectionPooling, _options.Pooling.MaxPoolSize);
	}

	/// <inheritdoc />
	/// <remarks>
	/// The consumer-configured instance name, taken from the options and defaulting to
	/// <c>"postgres"</c>. This identifies which configured instance answered; the engine
	/// identity is reported separately under the <c>Provider</c> metrics key.
	/// </remarks>
	public string Name { get; }

	/// <inheritdoc />
	public string ProviderType => "SQL";

	/// <inheritdoc />
	public string DatabaseType => "Postgres";

	/// <inheritdoc />
	public string DatabaseVersion { get; private set; } = "Unknown";

	/// <inheritdoc />
	public bool IsAvailable { get; private set; }

	/// <inheritdoc />
	public string ConnectionString => _options.ConnectionString;

	/// <inheritdoc />
	public IDataRequestRetryPolicy RetryPolicy { get; }

	/// <inheritdoc />
	public bool SupportsBulkOperations => true;

	/// <inheritdoc />
	public bool SupportsStoredProcedures => true;

	/// <inheritdoc />
	public IDbConnection CreateConnection()
	{
		ThrowIfDisposed();

		var connectionString = _options.BuildConnectionString();
		var connection = new NpgsqlConnection(connectionString);

		_logger.LogDebug("Created new Postgres connection");
		return connection;
	}

	/// <inheritdoc />
	public async Task<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		var stopwatch = ValueStopwatch.StartNew();

		NpgsqlConnection? connection = null;
		try
		{
			var connectionString = _options.BuildConnectionString();
			connection = new NpgsqlConnection(connectionString);

			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

			var elapsed = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordConnectionAcquisition(elapsed);

			_logger.LogDebug("Created and opened Postgres connection in {ElapsedMs}ms", elapsed);

			return connection;
		}
		catch (Exception ex)
		{
			connection?.Dispose();
			_metrics.RecordConnectionError(ex.GetType().Name);
			_logger.LogError(ex, "Failed to create Postgres connection");
			throw;
		}
	}

	/// <inheritdoc />
	public async Task<IEnumerable<object>> ExecuteBatchAsync(
		IEnumerable<IDataRequest<IDbConnection, object>> requests,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(requests);

		var requestList = requests.ToList();

		return await _retryPolicy.ExecuteAsync(async () => await PostgresPersistenceMetrics.MeasureOperationAsync(
			async () =>
			{
				await using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false) as NpgsqlConnection
											 ?? throw new InvalidOperationException("Connection must be NpgsqlConnection");

				await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

				try
				{
					var results = new List<object>();

					foreach (var request in requestList)
					{
						// Execute the DataRequest within the transaction context
						var result = await request.ResolveAsync(connection).ConfigureAwait(false);
						results.Add(result);
					}

					await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

					_logger.LogDebug(
						"Executed batch of {RequestCount} DataRequests successfully",
						requestList.Count);

					return (IEnumerable<object>)results;
				}
				catch
				{
					await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
					throw;
				}
			},
			duration => _metrics.RecordCommand(duration, requestList.Count,
				new KeyValuePair<string, object?>("operation", "execute_batch"),
				new KeyValuePair<string, object?>("batch_size", requestList.Count))).ConfigureAwait(false)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<IEnumerable<object>> ExecuteBatchInTransactionAsync(
		IEnumerable<IDataRequest<IDbConnection, object>> requests,
		ITransactionScope transactionScope,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(requests);
		ArgumentNullException.ThrowIfNull(transactionScope);

		var requestList = requests.ToList();

		// Enlist this provider in the transaction
		await transactionScope.EnlistProviderAsync(this, cancellationToken).ConfigureAwait(false);

		return await _retryPolicy.ExecuteAsync(async () => await PostgresPersistenceMetrics.MeasureOperationAsync(
			async () =>
			{
				// Connection lifecycle passes to the transaction scope at enlistment: the scope BEGAN its
				// transaction on this connection, so disposing it here completes that transaction and
				// discards every write the caller has not committed yet. The scope owns disposal, not this
				// method. Matches SqlServerPersistenceProvider, which has always done it this way.
#pragma warning disable CA2000
				var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
				await transactionScope.EnlistConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA2000

				var results = new List<object>();

				foreach (var request in requestList)
				{
					var result = await request.ResolveAsync(connection).ConfigureAwait(false);
					results.Add(result);
				}

				_logger.LogDebug(
					"Executed batch of {RequestCount} DataRequests in transaction successfully",
					requestList.Count);

				return (IEnumerable<object>)results;
			},
			duration => _metrics.RecordCommand(duration, requestList.Count,
				new KeyValuePair<string, object?>("operation", "execute_batch_transaction"),
				new KeyValuePair<string, object?>("batch_size", requestList.Count))).ConfigureAwait(false)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteBulkAsync<TResult>(
		IDataRequest<IDbConnection, TResult> bulkRequest,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(bulkRequest);

		return await _retryPolicy.ExecuteAsync(async () => await PostgresPersistenceMetrics.MeasureOperationAsync(
			async () =>
			{
				await using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false) as NpgsqlConnection
											 ?? throw new InvalidOperationException("Connection must be NpgsqlConnection");

				// Execute the bulk DataRequest with Postgres-specific optimizations
				var result = await bulkRequest.ResolveAsync(connection).ConfigureAwait(false);

				_logger.LogDebug("Executed bulk DataRequest successfully");

				return result;
			},
			duration => _metrics.RecordCommand(duration, 1,
				new KeyValuePair<string, object?>("operation", "execute_bulk"))).ConfigureAwait(false)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteStoredProcedureAsync<TResult>(
		IDataRequest<IDbConnection, TResult> storedProcedureRequest,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(storedProcedureRequest);

		return await _retryPolicy.ExecuteAsync(async () => await PostgresPersistenceMetrics.MeasureOperationAsync(
			async () =>
			{
				using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);

				// Execute the stored procedure DataRequest
				var result = await storedProcedureRequest.ResolveAsync(connection).ConfigureAwait(false);

				_logger.LogDebug("Executed stored procedure DataRequest successfully");

				return result;
			},
			duration => _metrics.RecordCommand(duration, 1,
				new KeyValuePair<string, object?>("operation", "execute_stored_procedure"))).ConfigureAwait(false)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<IDictionary<string, object>> GetDatabaseStatisticsAsync(CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		var stats = new Dictionary<string, object>(StringComparer.Ordinal);

		try
		{
			await using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false) as NpgsqlConnection
										 ?? throw new InvalidOperationException("Connection must be NpgsqlConnection");

			// Get version
			stats["version"] = connection.PostgreSqlVersion.ToString();
			stats["server_version"] = connection.ServerVersion;

			// Get database size
			const string sizeQuery = "SELECT pg_database_size(current_database())";
			var dbSize = await connection.ExecuteScalarAsync<long>(sizeQuery).ConfigureAwait(false);
			stats["database_size_bytes"] = dbSize;

			// Get connection stats
			const string connStatsQuery = """
			                               SELECT
			                               COUNT(*) as total,
			                               COUNT(*) FILTER (WHERE state = 'active') as active,
			                               COUNT(*) FILTER (WHERE state = 'idle') as idle
			                               FROM pg_stat_activity
			                               WHERE datname = current_database()
			                              """;

			var connStats = await connection.QuerySingleAsync<ConnectionStatsDto>(connStatsQuery).ConfigureAwait(false);
			stats["total_connections"] = connStats.total;
			stats["active_connections"] = connStats.active;
			stats["idle_connections"] = connStats.idle;

			// Get cache hit ratio
			const string cacheQuery = """
			                           SELECT
			                           ROUND(100.0 * sum(heap_blks_hit) / NULLIF(sum(heap_blks_hit) + sum(heap_blks_read), 0), 2) as cache_hit_ratio
			                           FROM pg_statio_user_tables
			                          """;

			var cacheHitRatio = await connection.ExecuteScalarAsync<decimal?>(cacheQuery).ConfigureAwait(false) ?? 0;
			stats["cache_hit_ratio"] = cacheHitRatio;

			// Add metrics if available
			if (_metrics != null)
			{
				foreach (var metric in _metrics.GetCurrentMetrics())
				{
					stats[$"metric_{metric.Key}"] = metric.Value;
				}
			}

			// Note: NpgsqlConnection.GetPoolStatistics() was removed in Npgsql 7+ Pool statistics are now available through different mechanisms
			if (_options.Pooling.EnableConnectionPooling)
			{
				stats["pool_enabled"] = true;
				stats["pool_max_size"] = _options.Pooling.MaxPoolSize;
				stats["pool_min_size"] = _options.Pooling.MinPoolSize;
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to get database statistics");
			stats["error"] = ex.Message;
		}

		return stats;
	}

	/// <summary>
	/// Reads the schema of a single table: its identity and the ordered column metadata backing it.
	/// </summary>
	/// <param name="tableName">The table to describe. Required.</param>
	/// <param name="schemaName">The schema the table lives in, or <see langword="null"/> for the provider default.</param>
	/// <param name="cancellationToken">Cancels the read.</param>
	/// <returns>A dictionary carrying the table's identity and its column metadata.</returns>
	/// <remarks>
	/// <b>This call fails closed.</b> It never returns a value describing a table it could not read: an
	/// absent table raises <see cref="Excalibur.Data.ResourceNotFoundException"/>, and any other failure --
	/// an unreachable server, a permission denial -- propagates. A returned dictionary therefore means the
	/// table exists and was described, with no key a caller must probe to discover otherwise.
	/// </remarks>
	/// <exception cref="System.ArgumentException"><paramref name="tableName"/> is null, empty, or whitespace.</exception>
	/// <exception cref="Excalibur.Data.ResourceNotFoundException">The named table does not exist.</exception>
	public async Task<IDictionary<string, object>> GetSchemaInfoAsync(
		string tableName,
		string? schemaName,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

		var schemaInfo = new Dictionary<string, object>(StringComparer.Ordinal);

		try
		{
			using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);

			// Use default schema if not specified
			var effectiveSchema = schemaName ?? "public";

			// Get table information
			const string tableInfoQuery = """
			                               SELECT
			                               table_type,
			                               is_insertable_into,
			                               is_typed
			                               FROM information_schema.tables
			                               WHERE table_name = @TableName
			                               AND table_schema = @SchemaName
			                              """;

			var tableInfo = await connection.QuerySingleOrDefaultAsync<TableInfoDto>(
				tableInfoQuery,
				new { TableName = tableName, SchemaName = effectiveSchema }).ConfigureAwait(false);

			// Fail closed: a missing table is a not-found, not a success. Returning a success-shaped
			// dictionary carrying an "error" key lets a caller that does not know to probe for that key
			// receive a value, no exception, and conclude the call succeeded against a table that is absent.
			tableInfo = tableInfo ?? throw new ResourceNotFoundException("Table", $"{effectiveSchema}.{tableName}");

			schemaInfo["table_name"] = tableName;
			schemaInfo["schema_name"] = effectiveSchema;
			schemaInfo["table_type"] = tableInfo.table_type;
			schemaInfo["is_insertable"] = tableInfo.is_insertable_into;

			// Get column information
			const string columnsQuery = """
			                             SELECT
			                             column_name,
			                             data_type,
			                             is_nullable,
			                             column_default,
			                             character_maximum_length,
			                             numeric_precision,
			                             numeric_scale,
			                             ordinal_position
			                             FROM information_schema.columns
			                             WHERE table_name = @TableName
			                             AND table_schema = @SchemaName
			                             ORDER BY ordinal_position
			                            """;

			var columns = await connection.QueryAsync<ColumnInfoDto>(
				columnsQuery,
				new { TableName = tableName, SchemaName = effectiveSchema }).ConfigureAwait(false);

			schemaInfo["columns"] = columns.ToList();

			// Get index information
			const string indexQuery = """
			                           SELECT
			                           i.relname as index_name,
			                           ix.indisunique as is_unique,
			                           ix.indisprimary as is_primary,
			                           array_agg(a.attname ORDER BY a.attnum) as column_names
			                           FROM pg_class t
			                           JOIN pg_index ix ON t.oid = ix.indrelid
			                           JOIN pg_class i ON i.oid = ix.indexrelid
			                           JOIN pg_attribute a ON t.oid = a.attrelid
			                           JOIN pg_namespace n ON n.oid = t.relnamespace
			                           WHERE t.relname = @TableName
			                           AND n.nspname = @SchemaName
			                           AND a.attnum = ANY(ix.indkey)
			                           GROUP BY i.relname, ix.indisunique, ix.indisprimary
			                          """;

			var indexes = await connection.QueryAsync<IndexInfoDto>(
				indexQuery,
				new { TableName = tableName, SchemaName = effectiveSchema }).ConfigureAwait(false);

			schemaInfo["indexes"] = indexes
				.Select(index => new
				{
					index.index_name,
					index.is_unique,
					index.is_primary,
					column_names = index.ColumnNames,
				})
				.ToList();

			// Get constraints
			const string constraintsQuery = """
			                                 SELECT
			                                 tc.constraint_name,
			                                 tc.constraint_type,
			                                 kcu.column_name,
			                                 ccu.table_name as foreign_table_name,
			                                 ccu.column_name as foreign_column_name
			                                 FROM information_schema.table_constraints tc
			                                 LEFT JOIN information_schema.key_column_usage kcu
			                                 ON tc.constraint_name = kcu.constraint_name
			                                 AND tc.table_schema = kcu.table_schema
			                                 LEFT JOIN information_schema.constraint_column_usage ccu
			                                 ON tc.constraint_name = ccu.constraint_name
			                                 AND tc.table_schema = ccu.table_schema
			                                 WHERE tc.table_name = @TableName
			                                 AND tc.table_schema = @SchemaName
			                                """;

			var constraints = await connection.QueryAsync<ConstraintInfoDto>(
				constraintsQuery,
				new { TableName = tableName, SchemaName = effectiveSchema }).ConfigureAwait(false);

			schemaInfo["constraints"] = constraints.ToList();

			_logger.LogDebug(
				"Retrieved schema information for table {Schema}.{Table}",
				effectiveSchema, tableName);
		}
		catch (ResourceNotFoundException)
		{
			// An absent table is an expected outcome of a probe, not a fault: it propagates unchanged and
			// is not logged at Error, which would turn every negative probe into an operator alert.
			throw;
		}
		catch (Exception ex)
		{
			// Fail closed on EVERY OTHER failure too, not only the missing table. Recording the message under an
			// "error" key and returning normally produced a dictionary shaped exactly like a success: a
			// caller that did not know to probe for that key received a value, no exception, and read an
			// unreachable server or a permission denial as a schema it could act on. There is no shape a
			// success-carrying dictionary can take that says "this failed" to a caller that is not already
			// looking for it, so the failure is raised instead of encoded.
			_logger.LogError(ex, "Failed to get schema information for table {Schema}.{Table}",
				schemaName ?? "public", tableName);
			throw;
		}

		return schemaInfo;
	}

	/// <inheritdoc />
	public bool ValidateRequest<TResult>(IDataRequest<IDbConnection, TResult> request)
	{
		ArgumentNullException.ThrowIfNull(request);

		try
		{
			// Basic validation checks for Postgres compatibility
			var command = request.Command;

			// Check if command text is provided
			if (string.IsNullOrWhiteSpace(command.CommandText))
			{
				_logger.LogWarning("DataRequest validation failed: CommandText is null or empty");
				return false;
			}

			// Check for Postgres-specific command types that might not be supported
			var commandText = command.CommandText.Trim().ToUpperInvariant();

			// Postgres specific validations
			if (commandText.Contains("EXEC ", StringComparison.Ordinal) || commandText.Contains("EXECUTE ", StringComparison.Ordinal))
			{
				// This might be SQL Server syntax - warn but don't fail
				_logger.LogWarning("DataRequest contains EXEC/EXECUTE which may not be Postgres compatible");
			}

			// Check for SQL Server specific syntax that won't work in Postgres
			if (commandText.Contains('[', StringComparison.Ordinal) && commandText.Contains(']', StringComparison.Ordinal))
			{
				_logger.LogWarning("DataRequest contains SQL Server bracket notation which is not Postgres compatible");
				return false;
			}

			// Check if parameters are compatible
			if (request.Parameters != null)
			{
				foreach (var param in request.Parameters.ParameterNames)
				{
					var paramValue = request.Parameters.Get<object>(param);
					if (paramValue != null && !IsPostgresCompatibleType(paramValue.GetType()))
					{
						_logger.LogWarning(
							"DataRequest parameter '{ParameterName}' has type '{Type}' which may not be Postgres compatible",
							param, paramValue.GetType().Name);
					}
				}
			}

			// Check if ResolveAsync function is provided
			if (request.ResolveAsync == null)
			{
				_logger.LogWarning("DataRequest validation failed: ResolveAsync function is null");
				return false;
			}

			_logger.LogDebug(
				"DataRequest validation passed for command starting with: {CommandPrefix}",
				commandText.Length > 50 ? commandText[..50] + "..." : commandText);

			return true;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error during DataRequest validation");
			return false;
		}
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteAsync<TResult>(
		IDataRequest<IDbConnection, TResult> request,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(request);

		return await _retryPolicy.ExecuteAsync(async () =>
		{
			using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
			return await request.ResolveAsync(connection).ConfigureAwait(false);
		}).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteInTransactionAsync<TResult>(
		IDataRequest<IDbConnection, TResult> request,
		ITransactionScope transactionScope,
		CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(transactionScope);

		// Enlist this provider in the transaction
		await transactionScope.EnlistProviderAsync(this, cancellationToken).ConfigureAwait(false);

		return await _retryPolicy.ExecuteAsync(async () =>
		{
			// Connection lifecycle passes to the transaction scope at enlistment: the scope BEGAN its
			// transaction on this connection, so disposing it here completes that transaction and discards
			// every write the caller has not committed yet. The scope owns disposal, not this method.
#pragma warning disable CA2000
			var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
			await transactionScope.EnlistConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA2000

			return await request.ResolveAsync(connection).ConfigureAwait(false);
		}).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<TResult> ExecuteInTransactionAsync<TConnection, TResult>(
		IDataRequest<TConnection, TResult> request,
		ITransactionScope transactionScope,
		CancellationToken cancellationToken)
		where TConnection : IDisposable
	{
		ThrowIfDisposed();

		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(transactionScope);

		// Enlist this provider in the transaction
		await transactionScope.EnlistProviderAsync(this, cancellationToken).ConfigureAwait(false);

		return await _retryPolicy.ExecuteAsync(async () =>
		{
			// Connection lifecycle passes to the transaction scope at enlistment: the scope BEGAN its
			// transaction on this connection, so disposing it here completes that transaction and discards
			// every write the caller has not committed yet. The scope owns disposal, not this method.
#pragma warning disable CA2000
			var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
			await transactionScope.EnlistConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA2000

			return await request.ResolveAsync((TConnection)connection).ConfigureAwait(false);
		}).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IPersistenceProviderHealth))
		{
			return this;
		}

		if (serviceType == typeof(IDataRequestExecutor))
		{
			return this;
		}

		if (serviceType == typeof(IPersistenceProviderConnection))
		{
			return this;
		}

		if (serviceType == typeof(IPersistenceProviderTransaction))
		{
			return this;
		}

		return null;
	}

	/// <inheritdoc />
	public ITransactionScope CreateTransactionScope(
		IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
		TimeSpan? timeout = null)
	{
		ThrowIfDisposed();

		var transactionScope = new PostgresTransactionScope(
			isolationLevel,
			_logger as ILogger<PostgresTransactionScope> ??
			new NullLogger<PostgresTransactionScope>());

		// Set timeout if provided
		if (timeout.HasValue)
		{
			transactionScope.Timeout = timeout.Value;
		}

		return transactionScope;
	}

	/// <inheritdoc />
	public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		try
		{
			await using var connection = await CreateConnectionAsync(cancellationToken).ConfigureAwait(false) as NpgsqlConnection;

			if (connection == null)
			{
				return false;
			}

			// Execute a simple query to verify connectivity
			var result = await connection.ExecuteScalarAsync<int>("SELECT 1").ConfigureAwait(false);

			IsAvailable = result == 1;

			if (IsAvailable)
			{
				// Update database version while we have a connection
				DatabaseVersion = $"{connection.PostgreSqlVersion} ({connection.ServerVersion})";
				_logger.LogInformation("Postgres connection test successful. Version: {Version}", DatabaseVersion);
			}

			return IsAvailable;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Postgres connection test failed");
			IsAvailable = false;
			return false;
		}
	}

	/// <inheritdoc />
	public async Task<IDictionary<string, object>> GetMetricsAsync(CancellationToken cancellationToken)
	{
		var metrics = new Dictionary<string, object>
			(StringComparer.Ordinal)
		{
			// PascalCase, matching every other persistence provider: this dictionary is compared with an
			// ordinal comparer, so "provider" and "Provider" are different keys. "Provider" is the stable
			// engine identity -- a fixed literal -- and "Name" the consumer-configured instance name, which
			// is what distinguishes two instances of the same engine.
			["Provider"] = "Postgres",
			["Name"] = Name,
			["ProviderType"] = ProviderType,
			["DatabaseType"] = DatabaseType,
			["DatabaseVersion"] = DatabaseVersion,
			["IsAvailable"] = IsAvailable,
			["IsInitialized"] = _initialized,
		};

		if (_metrics != null)
		{
			foreach (var metric in _metrics.GetCurrentMetrics())
			{
				metrics[metric.Key] = metric.Value;
			}
		}

		// Get real-time statistics if available
		if (IsAvailable)
		{
			try
			{
				var dbStats = await GetDatabaseStatisticsAsync(cancellationToken).ConfigureAwait(false);
				foreach (var stat in dbStats)
				{
					metrics[$"db_{stat.Key}"] = stat.Value;
				}
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "Failed to get database statistics for metrics");
			}
		}

		return metrics;
	}
	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// An optional eager warm-up, not a precondition. Every operation opens its own connection, and the
	/// options are validated in the constructor, so nothing an operation does depends on this having run:
	/// the provider answers as soon as it is constructed, the way its SQL Server and MySQL siblings do.
	/// </para>
	/// <para>
	/// What it adds is a startup connection test that populates the reported database version and latches
	/// availability, and a fail-fast for a host that would rather learn at startup than on first use. It is
	/// idempotent: a second call is a no-op.
	/// </para>
	/// <para>
	/// Requiring it was the defect. A host whose database was briefly unreachable at startup could never
	/// recover -- the hosted-service initializer logs that failure and lets the application start, so the
	/// provider stayed permanently unusable for the life of the process -- and a consumer resolving the
	/// provider outside a host, as a serverless entry point does, had no supported way to run it at all.
	/// </para>
	/// </remarks>
	public async Task InitializeAsync(CancellationToken cancellationToken)
	{
		ThrowIfDisposed();

		if (_initialized)
		{
			_logger.LogWarning("Postgres persistence provider already initialized");
			return;
		}

		// Two hosts calling InitializeAsync together would both read false above and both provision.
		// The gate serialises them; the re-check inside is what makes the second one a no-op.
		await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_ = _initializationGate.Release();
		}
	}

	private async Task InitializeCoreAsync(CancellationToken cancellationToken)
	{
		if (_initialized)
		{
			_logger.LogWarning("Postgres persistence provider already initialized");
			return;
		}

		// Configuration is whatever the constructor was given. This method used to accept an
		// IPersistenceOptions and copy it over _options when it was a DIFFERENT PostgresPersistenceOptions
		// instance — guarded by ReferenceEquals, so it did nothing when the instance matched. The only
		// caller in the repository, PostgresPersistenceInitializer, resolved the options from DI and
		// therefore passed the SAME instance the constructor got, so the copy never ran. It was reachable
		// only by a consumer calling this themselves with a second options object.
		_options.Validate();

		// Test the connection
		var isConnected = await TestConnectionAsync(cancellationToken).ConfigureAwait(false);

		if (!isConnected)
		{
			throw new InvalidOperationException("Failed to initialize Postgres persistence provider: connection test failed");
		}

		_initialized = true;

		var builder = new NpgsqlConnectionStringBuilder(_options.ConnectionString);
		_logger.LogInformation(
			"Postgres persistence provider initialized successfully. Database: {Database}, Version: {Version}",
			builder.Database,
			DatabaseVersion);
	}

	/// <inheritdoc />
	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		await DisposeCoreAsync().ConfigureAwait(false);
		Dispose(disposing: false);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Disposes the provider.
	/// </summary>
	/// <param name="disposing"> True if disposing managed resources. </param>
	protected virtual void Dispose(bool disposing)
	{
		if (_disposed)
		{
			return;
		}

		if (disposing)
		{
			_metrics?.Dispose();

			// Clear connection pools if pooling is enabled
			if (_options.Pooling.EnableConnectionPooling)
			{
				try
				{
					NpgsqlConnection.ClearAllPools();
					_logger.LogDebug("Cleared all Postgres connection pools");
				}
				catch (Exception ex)
				{
					_logger.LogWarning(ex, "Error clearing connection pools");
				}
			}

			_initializationGate.Dispose();
		}

		_disposed = true;

		// IsAvailable is latched by the health probe, so disposal must clear it here as well as on the
		// async path -- otherwise a synchronously-disposed provider keeps reporting the last good probe.
		IsAvailable = false;
	}

	/// <summary>
	/// Asynchronously disposes the provider.
	/// </summary>
	protected virtual ValueTask DisposeCoreAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_metrics?.Dispose();

		// Clear connection pools if pooling is enabled
		if (_options.Pooling.EnableConnectionPooling)
		{
			try
			{
				NpgsqlConnection.ClearAllPools();
				_logger.LogDebug("Cleared all Postgres connection pools");
			}
			catch (Exception ex)
			{
				_logger.LogWarning(ex, "Error clearing connection pools");
			}
		}

		_initializationGate.Dispose();

		_disposed = true;
		return ValueTask.CompletedTask;
	}

	/// <summary>
	/// Checks if a type is compatible with Postgres data types.
	/// </summary>
	/// <param name="type"> The type to check. </param>
	/// <returns> True if the type is compatible with Postgres; otherwise, false. </returns>
	private static bool IsPostgresCompatibleType(Type type)
	{
		// Handle nullable types
		var underlyingType = Nullable.GetUnderlyingType(type) ?? type;

		// Basic .NET types that map well to Postgres
		if (underlyingType.IsPrimitive ||
			underlyingType == typeof(string) ||
			underlyingType == typeof(decimal) ||
			underlyingType == typeof(DateTime) ||
			underlyingType == typeof(DateTimeOffset) ||
			underlyingType == typeof(TimeSpan) ||
			underlyingType == typeof(Guid) ||
			underlyingType == typeof(byte[]))
		{
			return true;
		}

		// Postgres specific types
		if (underlyingType.Namespace?.StartsWith("NpgsqlTypes", StringComparison.Ordinal) == true)
		{
			return true;
		}

		// Arrays of compatible types
		if (underlyingType.IsArray)
		{
			var elementType = underlyingType.GetElementType();
			return elementType != null && IsPostgresCompatibleType(elementType);
		}

		// Collections and other complex types might need special handling
		if (underlyingType is { IsClass: true, IsSealed: false })
		{
			// Dynamic objects and custom classes might work but warn
			return true;
		}

		return false;
	}

	private static void CopyOptions(PostgresPersistenceOptions source, PostgresPersistenceOptions target)
	{
		// IPersistenceOptions-mandated properties
		target.ConnectionString = source.ConnectionString;
		target.ConnectionTimeout = source.ConnectionTimeout;
		target.CommandTimeout = source.CommandTimeout;
		target.Resilience.MaxRetryAttempts = source.Resilience.MaxRetryAttempts;
		target.Resilience.RetryDelayMilliseconds = source.Resilience.RetryDelayMilliseconds;
		target.Pooling.EnableConnectionPooling = source.Pooling.EnableConnectionPooling;
		target.Pooling.MaxPoolSize = source.Pooling.MaxPoolSize;
		target.Pooling.MinPoolSize = source.Pooling.MinPoolSize;
		target.EnableDetailedLogging = source.EnableDetailedLogging;
		target.EnableMetrics = source.EnableMetrics;
		target.ProviderSpecificOptions = new Dictionary<string, object>(source.ProviderSpecificOptions, StringComparer.Ordinal);

		// Connection sub-options
		target.Connection.ApplicationName = source.Connection.ApplicationName;
		target.Connection.DefaultDatabase = source.Connection.DefaultDatabase;
		target.Connection.ConnectionIdleLifetime = source.Connection.ConnectionIdleLifetime;
		target.Connection.ConnectionPruningInterval = source.Connection.ConnectionPruningInterval;
		target.Connection.EnableTcpKeepAlive = source.Connection.EnableTcpKeepAlive;
		target.Connection.TcpKeepAliveTime = source.Connection.TcpKeepAliveTime;
		target.Connection.TcpKeepAliveInterval = source.Connection.TcpKeepAliveInterval;
		target.Connection.IncludeErrorDetail = source.Connection.IncludeErrorDetail;
		target.Connection.SocketReceiveBufferSize = source.Connection.SocketReceiveBufferSize;
		target.Connection.SocketSendBufferSize = source.Connection.SocketSendBufferSize;

		// Statement sub-options
		target.Statements.EnablePreparedStatementCaching = source.Statements.EnablePreparedStatementCaching;
		target.Statements.MaxPreparedStatements = source.Statements.MaxPreparedStatements;
		target.Statements.EnableAutoPrepare = source.Statements.EnableAutoPrepare;
		target.Statements.AutoPrepareMinUsages = source.Statements.AutoPrepareMinUsages;
	}

	private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);


	#region Dapper Query DTOs

	/// <summary>
	/// DTO for connection statistics from pg_stat_activity used in <see cref="GetDatabaseStatisticsAsync"/>.
	/// </summary>
	private sealed record ConnectionStatsDto(long total, long active, long idle);

	/// <summary>
	/// DTO for table information from information_schema.tables used in <see cref="GetSchemaInfoAsync"/>.
	/// </summary>
	private sealed record TableInfoDto(string table_type, string is_insertable_into, string is_typed);

	/// <summary>
	/// DTO for column information from information_schema.columns used in <see cref="GetSchemaInfoAsync"/>.
	/// </summary>
	private sealed record ColumnInfoDto(
		string column_name,
		string data_type,
		string is_nullable,
		string? column_default,
		int? character_maximum_length,
		int? numeric_precision,
		int? numeric_scale,
		int ordinal_position);

	/// <summary>
	/// DTO for index information from pg_index/pg_class used in <see cref="GetSchemaInfoAsync"/>.
	/// </summary>
	/// <remarks>
	/// <paramref name="column_names"/> is declared as <see cref="Array"/>, not <c>string[]</c>, because that
	/// is the type the data reader reports for the <c>array_agg</c> column and the type Dapper matches a
	/// constructor against. Declared as <c>string[]</c>, no constructor matched, so every index read threw
	/// during materialization - which went unnoticed because the caller caught it and recorded the message
	/// in the result dictionary, so the call returned a schema with columns and no indexes and no error a
	/// caller would see. It is projected to <c>string[]</c> at the read site.
	/// </remarks>
	private sealed record IndexInfoDto(string index_name, bool is_unique, bool is_primary, Array column_names)
	{
		/// <summary>The index's column names, in index order.</summary>
		public string[] ColumnNames => [.. column_names.Cast<object>().Select(value => value.ToString() ?? string.Empty)];
	}

	/// <summary>
	/// DTO for constraint information from information_schema.table_constraints used in <see cref="GetSchemaInfoAsync"/>.
	/// </summary>
	private sealed record ConstraintInfoDto(
		string constraint_name,
		string constraint_type,
		string? column_name,
		string? foreign_table_name,
		string? foreign_column_name);

	#endregion Dapper Query DTOs
}
