// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



using System.Data;

using Excalibur.Data.SqlServer.Diagnostics;
using Excalibur.Dispatch;
using Excalibur.Dispatch.LeaderElection;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.SqlServer;

/// <summary>
/// Processes CDC (Change Data Capture) events and delegates handling to registered data change handlers.
/// </summary>
public partial class DataChangeEventProcessor : CdcProcessor, IDataChangeEventProcessor
{
	private readonly IServiceProvider _serviceProvider;

	private readonly ILogger<DataChangeEventProcessor> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="DataChangeEventProcessor" /> class.
	/// </summary>
	/// <param name="appLifetime">
	/// An instance of <see cref="IHostApplicationLifetime" /> that allows the application to perform actions during the application's
	/// lifecycle events, such as startup, shutdown, or when the application is stopping. This parameter is used to gracefully manage
	/// tasks that need to respond to application lifecycle events.
	/// </param>
	/// <param name="dbConfig"> The database configuration for the CDC processor. </param>
	/// <param name="cdcRepository"> The CDC repository for querying change data. </param>
	/// <param name="stateStoreConnectionFactory"> The SQL connection for persisting CDC state. </param>
	/// <param name="stateStoreOptions"> The CDC state store options. </param>
	/// <param name="serviceProvider"> The service provider for dependency injection. </param>
	/// <param name="policyFactory"> The factory for creating data access policies. </param>
	/// <param name="timeProvider">
	/// The time provider used for the stale-position recovery backoff delay, so recovery retries are
	/// deterministically testable without wall-clock sleeps.
	/// </param>
	/// <param name="logger"> The logger for capturing diagnostics and operational logs. </param>
	/// <param name="fatalErrorOptions">
	/// Options containing an optional delegate that is invoked if a fatal error occurs during event processing.
	/// This allows the host application to react to unrecoverable conditions (e.g., log, shut down, alert).
	/// </param>
	public DataChangeEventProcessor(
			IHostApplicationLifetime appLifetime,
			IDatabaseOptions dbConfig,
			CdcRepository cdcRepository,
			Func<IDbConnection> stateStoreConnectionFactory,
			IOptions<SqlServerCdcStateStoreOptions>? stateStoreOptions,
			IServiceProvider serviceProvider,
			IDataAccessPolicyFactory policyFactory,
			TimeProvider timeProvider,
			ILogger<DataChangeEventProcessor> logger,
			IOptions<CdcFatalErrorOptions<DataChangeEvent>>? fatalErrorOptions = null)
			: base(appLifetime, dbConfig, cdcRepository, stateStoreConnectionFactory, stateStoreOptions, policyFactory, timeProvider, logger, fatalErrorOptions)
	{
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(logger);

		_serviceProvider = serviceProvider;
		_logger = logger;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="DataChangeEventProcessor"/> class with an optional
	/// idempotency filter for deduplicating replayed events.
	/// </summary>
	internal DataChangeEventProcessor(
			IHostApplicationLifetime appLifetime,
			IDatabaseOptions dbConfig,
			CdcRepository cdcRepository,
			Func<IDbConnection> stateStoreConnectionFactory,
			IOptions<SqlServerCdcStateStoreOptions>? stateStoreOptions,
			IServiceProvider serviceProvider,
			IDataAccessPolicyFactory policyFactory,
			TimeProvider timeProvider,
			ILogger<DataChangeEventProcessor> logger,
			IOptions<CdcFatalErrorOptions<DataChangeEvent>>? fatalErrorOptions,
			ICdcIdempotencyFilter? idempotencyFilter,
			ILeaderElection? leaderElection = null,
			IMessageFailureClassifier? failureClassifier = null)
			: base(appLifetime, dbConfig, cdcRepository, stateStoreConnectionFactory, stateStoreOptions, policyFactory, timeProvider, logger, fatalErrorOptions, idempotencyFilter, leaderElection, failureClassifier)
	{
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(logger);

		_serviceProvider = serviceProvider;
		_logger = logger;
	}

	/// <summary>
	/// Processes CDC changes by retrieving and handling data change events.
	/// </summary>
	/// <param name="cancellationToken"> A token to observe while waiting for the task to complete. </param>
	/// <returns> The total number of events processed. </returns>
	/// <remarks>
	/// The <see cref="IDataChangeHandler"/> instances for a call are resolved from a service scope created for that
	/// call and disposed when it returns, so a handler registered Scoped or Transient is a new instance on every call
	/// and is disposed with its scope, and a Singleton handler is the same instance every time.
	/// </remarks>
	public async Task<int> ProcessCdcChangesAsync(CancellationToken cancellationToken)
	{
		var scope = _serviceProvider.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			var handlers = BuildHandlerMap(scope.ServiceProvider);

			return await ProcessBatchAsync(
				(changeEvent, token) => HandleCdcDataChangeEventsAsync(handlers, changeEvent, token).AsTask(),
				cancellationToken).ConfigureAwait(false);
		}
	}

	private IDataChangeHandler GetHandler(IReadOnlyDictionary<string, IDataChangeHandler> map, string tableName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

		// Translate capture instance name to logical table name for handler lookup.
		// CDC rows carry the capture instance (e.g. "dbo_Customers") but handlers
		// register with logical table names (e.g. "dbo.Customers").
		var lookupName = _dbConfig.CaptureInstanceToTableNameMap.TryGetValue(tableName, out var logicalName)
			? logicalName
			: tableName;

		if (!map.TryGetValue(lookupName, out var handler))
		{
			throw new CdcMissingTableHandlerException(tableName);
		}

		return handler;
	}

	private static Dictionary<string, IDataChangeHandler> BuildHandlerMap(IServiceProvider serviceProvider)
	{
		var handlers = serviceProvider.GetServices<IDataChangeHandler>();
		var dict = new Dictionary<string, IDataChangeHandler>(StringComparer.OrdinalIgnoreCase);

		foreach (var handler in handlers)
		{
			foreach (var tableName in handler.TableNames)
			{
				if (dict.ContainsKey(tableName))
				{
					throw new CdcMultipleTableHandlerException(tableName);
				}

				dict[tableName] = handler;
			}
		}

		return dict;
	}

	/// <summary>
	/// Handles a collection of CDC data change event by invoking the appropriate handler.
	/// </summary>
	/// <param name="handlers"> The handlers resolved for this call, by table name. </param>
	/// <param name="changeEvent"> A <see cref="DataChangeEvent" /> instance to process. </param>
	/// <param name="cancellationToken"> A token to observe while waiting for the task to complete. </param>
	/// <returns> The number of events successfully processed. </returns>
	/// <exception cref="CdcMissingTableHandlerException">
	/// Thrown when no handler is found for a table, and <see cref="IDatabaseOptions.StopOnMissingTableHandler" /> is true.
	/// </exception>
	private async ValueTask HandleCdcDataChangeEventsAsync(
		IReadOnlyDictionary<string, IDataChangeHandler> handlers,
		DataChangeEvent changeEvent,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(changeEvent);

		try
		{
			var handler = GetHandler(handlers, changeEvent.TableName);

			await handler.HandleAsync(changeEvent, cancellationToken).ConfigureAwait(false);

			if (_logger.IsEnabled(LogLevel.Debug))
			{
				LogChangeEventProcessed(changeEvent.TableName);
			}
		}
		catch (CdcMissingTableHandlerException ex)
		{
			if (_logger.IsEnabled(LogLevel.Warning))
			{
				LogMissingTableHandler(changeEvent.TableName, ex);
			}

			if (_dbConfig.StopOnMissingTableHandler)
			{
				throw;
			}
		}
		catch (Exception ex)
		{
			if (_logger.IsEnabled(LogLevel.Error))
			{
				LogChangeEventError(changeEvent.TableName, ex);
			}

			throw;
		}
	}

	// Source-generated logging methods
	[LoggerMessage(DataSqlServerEventId.DataChangeEventProcessed, LogLevel.Debug,
		"Successfully processed change event for table '{TableName}'.")]
	private partial void LogChangeEventProcessed(string tableName);

	[LoggerMessage(DataSqlServerEventId.DataChangeMissingTableHandler, LogLevel.Warning,
		"No handler found for table '{TableName}'. Event skipped.")]
	private partial void LogMissingTableHandler(string tableName, Exception ex);

	[LoggerMessage(DataSqlServerEventId.DataChangeEventError, LogLevel.Error,
		"Unexpected error processing change event for table '{TableName}'.")]
	private partial void LogChangeEventError(string tableName, Exception ex);
}
