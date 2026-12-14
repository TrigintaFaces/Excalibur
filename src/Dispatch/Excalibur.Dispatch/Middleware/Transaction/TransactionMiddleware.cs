// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Transactions;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using DispatchTransactionOptions = Excalibur.Dispatch.Options.Middleware.TransactionOptions;

namespace Excalibur.Dispatch.Middleware.Transaction;

/// <summary>
/// Middleware responsible for managing transactional boundaries around message processing to ensure ACID properties and consistency across
/// multiple resources.
/// </summary>
/// <remarks>
/// This middleware wraps message processing in a transaction scope to ensure that all operations within the handler execute as a single
/// atomic unit. It supports:
/// <list type="bullet">
/// <item> Database transaction management </item>
/// <item> Distributed transaction coordination </item>
/// <item> Configurable transaction isolation levels </item>
/// <item> Automatic rollback on exceptions </item>
/// <item> Integration with outbox patterns for consistent event publishing </item>
/// </list>
/// Applies to Actions only. An Event's atomicity with the producer's state change is provided by outbox staging
/// inside the producer's transaction -- see <c> OutboxStagingMiddleware </c>, which applies to all message kinds --
/// not by enrolling event handlers in the producer's transaction. Enrolling them would extend the transaction across
/// handler execution and make a subscriber's failure roll back the producer's command.
/// </remarks>
[AppliesTo(MessageKinds.Action)]
public sealed partial class TransactionMiddleware : IDispatchMiddleware
{
	private const int MaxCacheEntries = 1024;
	private static readonly ConcurrentDictionary<Type, TransactionTypeMetadata> TransactionTypeMetadataCache = new();
	private static readonly Func<ILogger, string, bool, string, double, IDisposable?> TransactionLogScope =
		LoggerMessage.DefineScope<string, bool, string, double>(
			"MessageType:{MessageType} TransactionEnabled:{TransactionEnabled} IsolationLevel:{IsolationLevel} TransactionTimeout:{TransactionTimeout}");

	private readonly DispatchTransactionOptions _options;

	private readonly ITransactionService _transactionService;

	private readonly ILogger<TransactionMiddleware> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="TransactionMiddleware"/> class.
	/// Creates a new transaction middleware instance.
	/// </summary>
	/// <param name="options"> Configuration options for transaction management. </param>
	/// <param name="transactionService"> Service for managing transaction lifecycle. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	public TransactionMiddleware(
		IOptions<DispatchTransactionOptions> options,
		ITransactionService transactionService,
		ILogger<TransactionMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(transactionService);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_transactionService = transactionService;
		_logger = logger;
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

	/// <inheritdoc />
	/// <remarks>
	/// Applies to Actions only. An Event's atomicity with the producer's state change is provided by outbox staging
	/// inside the producer's transaction -- see <c> OutboxStagingMiddleware </c>, which applies to all message kinds
	/// -- not by enrolling event handlers in the producer's transaction. Enrolling them would extend the transaction
	/// across handler execution and make a subscriber's failure roll back the producer's command.
	/// </remarks>
	public MessageKinds ApplicableMessageKinds => MessageKinds.Action;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// Skip transaction management if disabled
		if (!_options.Enabled)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Check if message requires transaction
		if (!RequiresTransaction(message))
		{
			LogMessageTypeDoesNotRequireTransaction(message.GetType().Name);

			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Determine transaction configuration
		var transactionConfig = DetermineTransactionConfiguration(message, context);

		// Set up logging scope
		using var logScope = CreateTransactionLoggingScope(message, transactionConfig);

		// Set up OpenTelemetry activity tags
		SetTransactionActivityTags(message, transactionConfig);

		LogStartingTransactionWithIsolationLevel(message.GetType().Name, transactionConfig.IsolationLevel);

		// Begin transaction
		var transaction = await _transactionService.BeginTransactionAsync(transactionConfig, cancellationToken)
			.ConfigureAwait(false);

		try
		{
			// Set transaction in context for downstream middleware and handlers
			SetTransactionContext(context, transaction);

			using (transaction)
			{
				// Continue pipeline execution within transaction
				var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

				// Check if the result indicates success
				if (IsSuccessResult(result))
				{
					// Commit transaction on success
					await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

					LogTransactionCommittedSuccessfully(message.GetType().Name);
				}
				else
				{
					// Rollback transaction on failure
					await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

					LogTransactionRolledBackUnsuccessfulResult(message.GetType().Name);
				}

				return result;
			}
		}
		catch (Exception ex)
		{
			try
			{
				// Rollback transaction on exception
				await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

				LogTransactionRolledBackException(message.GetType().Name, ex);
			}
			catch (Exception rollbackEx)
			{
				LogErrorDuringTransactionRollback(message.GetType().Name, rollbackEx);
			}

			throw;
		}
	}

	/// <summary>
	/// Determines if a message result indicates success.
	/// </summary>
	private static bool IsSuccessResult(IMessageResult result)
	{
		// Check common success indicators This would be extended based on your IMessageResult implementation
		if (result is { Succeeded: true })
		{
			return true;
		}

		// Check for specific result types that indicate success
		return result.GetType().Name.Contains("Success", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Sets transaction context in the message context for downstream access.
	/// </summary>
	private static void SetTransactionContext(IMessageContext context, ITransaction transaction)
	{
		context.SetItem("Transaction", transaction);
		context.SetItem("TransactionId", transaction.Id);
	}

	/// <summary>
	/// Sets OpenTelemetry activity tags for transaction tracing.
	/// </summary>
	private static void SetTransactionActivityTags(
		IDispatchMessage message,
		TransactionConfiguration config)
	{
		var activity = Activity.Current;
		if (activity == null)
		{
			return;
		}

		_ = activity.SetTag("transaction.message_type", message.GetType().Name);
		_ = activity.SetTag("transaction.isolation_level", config.IsolationLevel.ToString());
		_ = activity.SetTag("transaction.timeout_seconds", config.Timeout.TotalSeconds);
		_ = activity.SetTag("transaction.distributed", config.EnableDistributedTransactions);
	}

	// Source-generated logging methods
	[LoggerMessage(MiddlewareEventId.TransactionMiddlewareExecuting, LogLevel.Debug,
		"Message type {MessageType} does not require transaction")]
	private partial void LogMessageTypeDoesNotRequireTransaction(string messageType);

	[LoggerMessage(MiddlewareEventId.TransactionStarted, LogLevel.Debug,
		"Starting transaction for message {MessageType} with isolation level {IsolationLevel}")]
	private partial void LogStartingTransactionWithIsolationLevel(string messageType, IsolationLevel isolationLevel);

	[LoggerMessage(MiddlewareEventId.TransactionCommitted, LogLevel.Debug,
		"Transaction committed successfully for message {MessageType}")]
	private partial void LogTransactionCommittedSuccessfully(string messageType);

	[LoggerMessage(MiddlewareEventId.TransactionRolledBack, LogLevel.Warning,
		"Transaction rolled back due to unsuccessful result for message {MessageType}")]
	private partial void LogTransactionRolledBackUnsuccessfulResult(string messageType);

	[LoggerMessage(MiddlewareEventId.TransactionRolledBack + 1, LogLevel.Error,
		"Transaction rolled back due to exception during message processing for {MessageType}")]
	private partial void LogTransactionRolledBackException(string messageType, Exception ex);

	[LoggerMessage(MiddlewareEventId.TransactionRolledBack + 2, LogLevel.Error,
		"Error occurred during transaction rollback for message {MessageType}")]
	private partial void LogErrorDuringTransactionRollback(string messageType, Exception ex);

	/// <summary>
	/// Determines if a message requires transaction management.
	/// </summary>
	private bool RequiresTransaction(IDispatchMessage message)
	{
		var messageType = message.GetType();
		var metadata = GetTransactionTypeMetadata(messageType);

		// Check for explicit bypass attributes
		if (metadata.HasNoTransactionAttribute)
		{
			return false;
		}

		// Check if message type is in the bypass list
		if (_options.BypassTransactionForTypes?.Contains(messageType.Name) == true)
		{
			return false;
		}

		// Check for explicit transaction requirement
		if (metadata.HasRequireTransactionAttribute)
		{
			return true;
		}

		// Default: require transaction for actions if enabled
		return _options.RequireTransactionByDefault;
	}

	/// <summary>
	/// Determines the transaction configuration for a message.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter",
		Justification = "Context parameter reserved for future context-based transaction configuration logic")]
	private TransactionConfiguration DetermineTransactionConfiguration(
		IDispatchMessage message,
		IMessageContext context)
	{
		// Check for message-specific transaction attributes
		var metadata = GetTransactionTypeMetadata(message.GetType());
		var transactionAttr = metadata.TransactionAttribute;

		var isolationLevel = transactionAttr?.IsolationLevel ?? _options.DefaultIsolationLevel;
		var timeout = transactionAttr?.TimeoutSeconds > 0
			? TimeSpan.FromSeconds(transactionAttr.TimeoutSeconds)
			: _options.DefaultTimeout;

		// The attribute decides how this message relates to a transaction already in progress. Required is
		// the default BECAUSE it enlists: a consumer who opens their own scope around several dispatches
		// gets one atomic unit, which is the only mechanism that spans messages.
		var scopeOption = transactionAttr?.ScopeOption ?? TransactionScopeOption.Required;

		return new TransactionConfiguration(
			isolationLevel, timeout, _options.EnableDistributedTransactions, scopeOption);
	}

	private static TransactionTypeMetadata GetTransactionTypeMetadata(Type messageType)
	{
		if (TransactionTypeMetadataCache.TryGetValue(messageType, out var cached))
		{
			return cached;
		}

		var hasNoTransactionAttribute = messageType.GetCustomAttributes(typeof(NoTransactionAttribute), inherit: true).Length != 0;
		var hasRequireTransactionAttribute = messageType.GetCustomAttributes(typeof(RequireTransactionAttribute), inherit: true).Length != 0;
		var transactionAttributes = messageType.GetCustomAttributes(typeof(TransactionAttribute), inherit: true);
		var transactionAttribute = transactionAttributes.Length == 0
			? null
			: transactionAttributes[0] as TransactionAttribute;

		var metadata = new TransactionTypeMetadata(
			hasNoTransactionAttribute,
			hasRequireTransactionAttribute,
			transactionAttribute);

		// Bounded cache: skip caching when full to prevent unbounded memory growth
		if (TransactionTypeMetadataCache.Count < MaxCacheEntries)
		{
			TransactionTypeMetadataCache.TryAdd(messageType, metadata);
		}

		return metadata;
	}

	/// <summary>
	/// Creates a logging scope with transaction context.
	/// </summary>
	private IDisposable? CreateTransactionLoggingScope(
		IDispatchMessage message,
		TransactionConfiguration config)
	{
		return TransactionLogScope(
			_logger,
			message.GetType().Name,
			true,
			config.IsolationLevel.ToString(),
			config.Timeout.TotalSeconds);
	}

	private readonly record struct TransactionTypeMetadata(
		bool HasNoTransactionAttribute,
		bool HasRequireTransactionAttribute,
		TransactionAttribute? TransactionAttribute);
}
