// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Outbox.Postgres.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

using OutboxMessage = Excalibur.Outbox.OutboxMessage;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Postgres implementation of the outbox store for message persistence and processing.
/// </summary>
/// <remarks>
/// Tenant isolation is enforced on the write/stage path (each message carries and persists its own
/// <c>tenant_id</c>) and on tenant-facing queries; the drain/mark-by-Id path (mark-sent, increment-attempts,
/// backoff, dead-letter, delete) is cross-tenant infrastructure and stays global (it addresses the
/// globally-unique outbox <c>message_id</c>). The store reads no ambient tenant context — fail-closed enforcement
/// is provided by the multi-tenancy composition.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Store class coordinates the Dapper request set, outbox message mapping, tenant scoping, and leadership-fencing control-table CAS by design (parity with SqlServerOutboxStore).")]
public sealed partial class PostgresOutboxStore : IOutboxStore, IOutboxPayloadTransformStore, IClaimScopedOutboxStore, IClaimScopedDeadLetterableOutboxStore, IFencedClaimScopedOutboxStore, IFencedDeadLetterableOutboxStore, IFencedOutboxStore, IFencedOutboxStoreDiagnostics, IOutboxStoreCapabilities, IOutboxStoreAdmin, IDeadLetterableOutboxStore, IBackoffSchedulableOutboxStore, ITransactionalOutboxWriter, IDisposable, ITenantPartitionedStore, IOutboxClaimLease
{
	/// <inheritdoc />
	TimeSpan IOutboxClaimLease.ClaimLease => TimeSpan.FromSeconds(_options.ReservationTimeout);

	// The two sentences a caller needs: what is actually unsafe, and what is not. Held as constants
	// because the same requirement is stated on three members, and a hand-copied fourth is how the set
	// comes to disagree with itself -- which is how the previous wording survived being wrong.
	//
	// The previous text claimed "payload AND METADATA". The metadata half was false: message metadata is
	// read through a source-generated context and this store serializes none of it. It also prescribed
	// "ensure all serialized types are annotated with DynamicallyAccessedMembers", which is advice about
	// the trimmer rather than an alternative path a caller can move to -- so the annotation disclosed a
	// hazard while naming no remedy, which trains a caller to suppress the diagnostic. After that
	// suppression the analyzer can no longer report the violations that ARE actionable.
	private const string PayloadTrimRequirement =
		"This store serializes the message payload using the message's runtime type, so a type the trimmer removed cannot be recovered. Message metadata is NOT affected: it is read through a source-generated context and this store serializes none of it. There is no ahead-of-time-safe alternative entry point on this store.";

	private const string PayloadAotRequirement =
		"This store serializes the message payload using the message's runtime type, which requires dynamic code generation. Message metadata is NOT affected: it is read through a source-generated context and this store serializes none of it. There is no ahead-of-time-safe alternative entry point on this store.";

	private readonly IDb? _db;
	private readonly NpgsqlDataSource? _dataSource;

	/// <inheritdoc />
	/// <remarks>
	/// The Postgres outbox deletes a message the instant it is marked sent (<see cref="MarkSentAsync(string, CancellationToken)"/>
	/// issues a DELETE), so there is no terminal sent row to count and cleanup is a no-op.
	/// </remarks>
	public bool SupportsSentTracking => false;

	/// <summary>
	/// Gets the identity this process presents when it reserves outbox messages.
	/// </summary>
	/// <remarks>
	/// Reserving a message and later reporting it failed must present the SAME identity, or the mark-failed
	/// reservation guard cannot recognise the caller as the lease holder. Deriving it once here — rather than
	/// rebuilding the string at each call site — is what makes that agreement structural: the two paths cannot
	/// drift apart, because there is only one expression.
	/// </remarks>
	private static string ProcessDispatcherId { get; } = $"dispatcher-{Environment.MachineName}-{Environment.ProcessId}";

	private readonly PostgresOutboxStoreOptions _options;
	private readonly ILogger<PostgresOutboxStore> _logger;
	/// <inheritdoc/>
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType == typeof(IOutboxSchemaProbe)
			? SchemaProbe
			: serviceType.IsInstanceOfType(this) ? this : null;
	}

	/// <summary>
	/// Gets the start-up schema check for this store's message table, built from this store's own connection
	/// settings and the same qualified name its statements use — so the capability cannot be advertised for a
	/// store wired against another table.
	/// </summary>
	private PostgresOutboxSchemaProbe SchemaProbe => new(
		CreateDedicatedConnection,
		new OutboxSchemaRequirement(
			_options.QualifiedOutboxTableName,
			PostgresOutboxSchema.MessageColumns,
			PostgresOutboxSchema.Script));
	private readonly PostgresOutboxStoreMetrics _metrics;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresOutboxStore"/> class. The constructor is
	/// <see langword="internal"/>: consumers register the store via <c>AddPostgresOutboxStore()</c> and resolve it
	/// through its public interfaces; the framework's own DI factory is the only constructor caller.
	/// </summary>
	/// <param name="db"> Database connection interface. </param>
	/// <param name="options"> Configuration options for the Postgres outbox store. </param>
	/// <param name="logger"> Logger for diagnostic output. </param>
	/// <param name="metrics"> Metrics collector for performance monitoring. </param>
	internal PostgresOutboxStore(
		IDb db,
		IOptions<PostgresOutboxStoreOptions> options,
		ILogger<PostgresOutboxStore> logger,
		PostgresOutboxStoreMetrics? metrics = null)
	{
		_db = db ?? throw new ArgumentNullException(nameof(db));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_metrics = metrics ?? new PostgresOutboxStoreMetrics();
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresOutboxStore"/> class that opens a pooled connection
	/// from <paramref name="dataSource"/> for each operation, so concurrent staging and draining never share one.
	/// </summary>
	/// <param name="dataSource"> The pool every operation takes its connection from. </param>
	/// <param name="options"> Configuration options for the Postgres outbox store. </param>
	/// <param name="logger"> Logger for diagnostic output. </param>
	/// <param name="metrics"> Metrics collector for performance monitoring. </param>
	internal PostgresOutboxStore(
		NpgsqlDataSource dataSource,
		IOptions<PostgresOutboxStoreOptions> options,
		ILogger<PostgresOutboxStore> logger,
		PostgresOutboxStoreMetrics? metrics = null)
	{
		_dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_metrics = metrics ?? new PostgresOutboxStoreMetrics();
	}

	/// <summary>Creates a closed connection with this store's connection settings, for a dedicated listener.</summary>
	internal NpgsqlConnection CreateDedicatedConnection() =>
		_dataSource is not null
			? _dataSource.CreateConnection()
			: _db!.Connection is NpgsqlConnection connection
			? (NpgsqlConnection)((ICloneable)connection).Clone() // carries the credentials, which ConnectionString drops once opened
			: throw new InvalidOperationException("The Postgres outbox store's connection is not an NpgsqlConnection.");

	// One statement per call. With a data source each call takes its own pooled connection: an Npgsql connection
	// runs one command at a time, so a shared one fails as soon as a stage overlaps the drain. A consumer-supplied
	// IDb is used as given, because its connection may carry the consumer's own transaction.
	private async Task<TModel> ExecuteAsync<TModel>(IDataRequest<IDbConnection, TModel> request, CancellationToken cancellationToken)
	{
		if (_dataSource is null)
		{
			return await _db!.Connection.ResolveAsync(request).ConfigureAwait(false);
		}

		await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ResolveAsync(request).ConfigureAwait(false);
	}

	/// <summary>
	/// Saves multiple outbox messages to the database.
	/// </summary>
	/// <param name="outboxMessages"> Collection of outbox messages to save. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Number of messages successfully saved. </returns>
	public async Task<int> SaveMessagesAsync(ICollection<IOutboxMessage> outboxMessages, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(outboxMessages);

		if (outboxMessages.Count == 0)
		{
			return 0;
		}

		// Validate every producer identity before the first accepting write. This does not change
		// the existing per-message database transaction or partial-failure behavior.
		var admittedMessages = new List<(IOutboxMessage Message, string MessageId)>(outboxMessages.Count);
		foreach (var message in outboxMessages)
		{
			ArgumentNullException.ThrowIfNull(message);
			var messageId = message.MessageId;
			ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
			admittedMessages.Add((message, messageId));
		}

		LogSaveMessages(outboxMessages.Count);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			// Process messages individually for transaction isolation
			foreach (var (message, messageId) in admittedMessages)
			{
				try
				{
					// CorrelationId/CausationId plus the routing fields (PartitionKey/GroupKey/TargetTransports/
					// IsMultiTransport) are first-class on the concrete OutboxMessage (the canonical
					// FromOutboundMessage seam) but not on the IOutboxMessage contract; read them off the concrete
					// type when present so the stage→reload round-trip preserves every consumer-supplied field
					// (null/false for other IOutboxMessage shapes, which never carried them).
					var contextual = message as OutboxMessage;
					var req = new InsertOutboxMessage(
						messageId,
						message.MessageType,
						message.MessageMetadata,
						message.MessageBody,
						message.CreatedAt,
						message.TenantId,
						message.Destination,
						contextual?.CorrelationId,
						contextual?.CausationId,
						message.Priority,
						message.ScheduledAt,
						contextual?.PartitionKey,
						contextual?.GroupKey,
						contextual?.SequenceNumber ?? 0L,
						contextual?.TargetTransports,
						contextual?.IsMultiTransport ?? false,
						_options.QualifiedOutboxTableName,
						DbTimeouts.RegularTimeoutSeconds,
						_options.NotificationChannel,
						cancellationToken);

					_ = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
				}
				catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
				{
					throw new InvalidOperationException(
						$"Outbox message '{messageId}' already exists.",
						ex);
				}
				// The IDb resolve layer (DbConnectionExtensions.ResolveAsync) wraps any non-ApiException in an
				// OperationFailedException, so the underlying unique-violation arrives wrapped rather than as a bare
				// PostgresException. Unwrap it so a duplicate MessageId surfaces as the uniform
				// InvalidOperationException the IOutboxStore contract specifies (parity with SqlServer), not the
				// provider-internal OperationFailedException.
				catch (OperationFailedException ex)
					when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } inner)
				{
					throw new InvalidOperationException(
						$"Outbox message '{messageId}' already exists.",
						inner);
				}
			}

			return outboxMessages.Count;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordSaveMessages(durationMs, outboxMessages.Count);
			LogOperationCompleted(durationMs, "SaveMessages");
		}
	}

	/// <summary>
	/// Reserves a batch of outbox messages for processing by a specific dispatcher.
	/// </summary>
	/// <param name="dispatcherId"> Identifier of the dispatcher reserving messages. </param>
	/// <param name="batchSize"> Maximum number of messages to reserve. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Collection of reserved outbox messages. </returns>
	public async Task<IEnumerable<IOutboxMessage>> ReserveOutboxMessagesAsync(
		string dispatcherId,
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dispatcherId);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

		LogReserveMessages(dispatcherId, batchSize);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new ReserveOutboxMessages(
				dispatcherId,
				batchSize,
				_options.ReservationTimeout,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				_options.EnforcePartitionOrder,
				cancellationToken);

			var result = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
			return result;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordReserveMessages(durationMs, 0); // Count determined post-execution
			LogOperationCompleted(durationMs, "ReserveMessages");
		}
	}

	/// <summary>
	/// Deletes a specific outbox record by message ID.
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message to delete. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns>
	/// The number of records deleted. The caller requires EXACTLY ONE and refuses anything else: this is
	/// not a 0-or-1 return, because the statement addresses the row by id and a table whose key does not
	/// make the id unique can match more than one.
	/// </returns>
	public async Task<int> DeleteOutboxRecord(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		LogDeleteRecord(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new DeleteOutboxMessage(
				messageId,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			return await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordDeleteRecord(durationMs);
			LogOperationCompleted(durationMs, "DeleteRecord");
		}
	}

	/// <summary>
	/// Increments the attempt count for a specific outbox message.
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message to update. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Number of records updated (0 or 1). </returns>
	public async Task<int> IncreaseAttempts(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		LogIncreaseAttempts(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new IncrementOutboxMessageAttempts(
				messageId,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			return await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordIncreaseAttempts(durationMs);
			LogOperationCompleted(durationMs, "IncreaseAttempts");
		}
	}

	/// <summary>
	/// Moves a specific outbox message to the dead letter table.
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message to move. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Number of records moved (0 or 1). </returns>
	public async Task<int> MoveToDeadLetter(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		LogMoveToDeadLetter(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new MoveOutboxMessageToDeadLetter(
				messageId,
				_options.QualifiedOutboxTableName,
				_options.QualifiedDeadLetterTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			return await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordMoveToDeadLetter(durationMs);
			LogOperationCompleted(durationMs, "MoveToDeadLetter");
		}
	}

	/// <summary>
	/// Deletes multiple outbox records in a batch operation.
	/// </summary>
	/// <param name="messageIds"> Collection of message IDs to delete. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Total number of records deleted. </returns>
	public async Task<int> DeleteOutboxRecordsBatchAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messageIds);

		var messageIdList = messageIds.ToList();
		if (messageIdList.Count == 0)
		{
			return 0;
		}

		LogBatchOperation(messageIdList.Count);

		var stopwatch = ValueStopwatch.StartNew();
		var totalDeleted = 0;

		try
		{
			// Process each deletion individually to maintain transaction integrity
			foreach (var messageId in messageIdList)
			{
				totalDeleted += await DeleteOutboxRecord(messageId, cancellationToken).ConfigureAwait(false);
			}

			return totalDeleted;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordBatchDelete(durationMs, totalDeleted);
			LogOperationCompleted(durationMs, "BatchDelete");
		}
	}

	/// <summary>
	/// Increases attempt counts for multiple outbox messages in a batch operation.
	/// </summary>
	/// <param name="messageIds"> Collection of message IDs to update. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Total number of records updated. </returns>
	public async Task<int> IncreaseAttemptsBatchAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messageIds);

		var messageIdList = messageIds.ToList();
		if (messageIdList.Count == 0)
		{
			return 0;
		}

		LogBatchOperation(messageIdList.Count);

		var stopwatch = ValueStopwatch.StartNew();
		var totalUpdated = 0;

		try
		{
			// Process each update individually to maintain transaction integrity
			foreach (var messageId in messageIdList)
			{
				totalUpdated += await IncreaseAttempts(messageId, cancellationToken).ConfigureAwait(false);
			}

			return totalUpdated;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordBatchIncreaseAttempts(durationMs, totalUpdated);
			LogOperationCompleted(durationMs, "BatchIncreaseAttempts");
		}
	}

	/// <summary>
	/// Moves multiple outbox messages to the dead letter table in a batch operation.
	/// </summary>
	/// <param name="messageIds"> Collection of message IDs to move. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Total number of records moved. </returns>
	public async Task<int> MoveToDeadLetterBatchAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messageIds);

		var messageIdList = messageIds.ToList();
		if (messageIdList.Count == 0)
		{
			return 0;
		}

		LogBatchOperation(messageIdList.Count);

		var stopwatch = ValueStopwatch.StartNew();
		var totalMoved = 0;

		try
		{
			// Process each move individually to maintain transaction integrity
			foreach (var messageId in messageIdList)
			{
				totalMoved += await MoveToDeadLetter(messageId, cancellationToken).ConfigureAwait(false);
			}

			return totalMoved;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordBatchMoveToDeadLetter(durationMs, totalMoved);
			LogOperationCompleted(durationMs, "BatchMoveToDeadLetter");
		}
	}

	/// <summary>
	/// Stages a message for outbound delivery using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="message"> Message to stage for delivery. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	public async ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);

		// Canonical conversion (OutboxMessage.FromOutboundMessage) so no stage path can silently drop a persisted
		// field — TenantId in particular, which the bare ctor omits.
		var outboxMessage = OutboxMessage.FromOutboundMessage(message);

		_ = await SaveMessagesAsync(new[] { outboxMessage }, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Stages a message within an externally owned transaction. The caller is responsible
	/// for committing or rolling back the transaction. This enables atomic consistency
	/// between event store appends and outbox writes in event sourcing scenarios.
	/// </remarks>
	public async ValueTask StageMessageAsync(
		OutboundMessage message,
		System.Data.IDbTransaction transaction,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);
		ArgumentNullException.ThrowIfNull(transaction);

		if (transaction is not Npgsql.NpgsqlTransaction)
		{
			throw new ArgumentException(
				$"Expected NpgsqlTransaction but received {transaction.GetType().Name}. " +
				"The Postgres outbox store requires an NpgsqlTransaction for transactional staging.",
				nameof(transaction));
		}

		var connection = transaction.Connection
			?? throw new InvalidOperationException("The transaction's connection is null or has been disposed.");

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			// Same single conversion seam as the non-transactional path so TenantId can't be dropped here either.
			var outboxMsg = OutboxMessage.FromOutboundMessage(message);

			var req = new InsertOutboxMessage(
				outboxMsg.MessageId,
				outboxMsg.MessageType,
				outboxMsg.MessageMetadata,
				outboxMsg.MessageBody,
				outboxMsg.CreatedAt,
				outboxMsg.TenantId,
				outboxMsg.Destination,
				outboxMsg.CorrelationId,
				outboxMsg.CausationId,
				outboxMsg.Priority,
				outboxMsg.ScheduledAt,
				outboxMsg.PartitionKey,
				outboxMsg.GroupKey,
				outboxMsg.SequenceNumber,
				outboxMsg.TargetTransports,
				outboxMsg.IsMultiTransport,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				_options.NotificationChannel,
				cancellationToken);

			// Execute using the externally provided transaction's connection
			_ = await req.ExecuteInTransactionAsync(connection, transaction).ConfigureAwait(false);

			_logger.LogDebug("Staged outbox message {MessageId} within external transaction", message.Id);
		}
		catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
		{
			_logger.LogWarning(ex, "Duplicate outbox message detected for {MessageId}", message.Id);
			throw new InvalidOperationException($"Outbox message '{message.Id}' already exists.", ex);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to stage outbox message {MessageId} within external transaction", message.Id);
			throw;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordSaveMessages(durationMs, 1);
			LogOperationCompleted(durationMs, "StageTransactional");
		}
	}

	/// <summary>
	/// Enqueues a dispatch message for outbound delivery using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="message"> Dispatch message to enqueue. </param>
	/// <param name="context"> Message context with metadata. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	[RequiresUnreferencedCode(PayloadTrimRequirement)]
	[RequiresDynamicCode(PayloadAotRequirement)]
	public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		EnqueueCoreAsync(message, context, transformPayload: null, transformRequested: false, cancellationToken);

	[RequiresUnreferencedCode(PayloadTrimRequirement)]
	[RequiresDynamicCode(PayloadAotRequirement)]
	ValueTask IOutboxPayloadTransformStore.EnqueueWithPayloadTransformAsync(
		IDispatchMessage message, IMessageContext context,
		Func<ReadOnlyMemory<byte>, string?, CancellationToken, ValueTask<byte[]>> transformPayload,
		CancellationToken cancellationToken) =>
		EnqueueCoreAsync(message, context, transformPayload, transformRequested: true, cancellationToken);

	[RequiresUnreferencedCode(PayloadTrimRequirement)]
	[RequiresDynamicCode(PayloadAotRequirement)]
	private async ValueTask EnqueueCoreAsync(
		IDispatchMessage message, IMessageContext context,
		Func<ReadOnlyMemory<byte>, string?, CancellationToken, ValueTask<byte[]>>? transformPayload,
		bool transformRequested, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		if (transformRequested)
		{
			ArgumentNullException.ThrowIfNull(transformPayload);
			cancellationToken.ThrowIfCancellationRequested();
		}

		// Absence keeps the constructor's minted identity; a nonblank opaque identity is preserved
		// exactly. Capture once before any consumer serialization getter can change the context.
		var contextMessageId = context.MessageId;
		if (contextMessageId is { Length: > 0 })
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(contextMessageId);
		}

		// Preserve this provider's runtime canonical JSON, short message type and five framing keys.
		var messageType = message.GetType();
		var serializedPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
			message, messageType, EventSerializationDefaults.Canonical);
		var headers = new Dictionary<string, object>
			(StringComparer.Ordinal)
		{
			["MessageId"] = contextMessageId ?? string.Empty,
			["CorrelationId"] = context.CorrelationId ?? string.Empty,
			["CausationId"] = context.CausationId ?? string.Empty,
			["MessageType"] = messageType.Name,
			["Timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
		};

		// Read the existing routing property directly: ExtractMetadata also validates an unrelated
		// context identity and would reject the supported empty-ID/minted-ID convenience path.
		var destination = context.GetDestination() ?? messageType.FullName ?? messageType.Name;
		var outboundMessage = OutboundMessage.FromContext(
			messageType.Name,
			serializedPayload,
			destination,
			context,
			headers);
		if (!string.IsNullOrEmpty(contextMessageId))
		{
			outboundMessage.Id = contextMessageId;
		}

		if (transformPayload is not null)
		{
			// Canonical serialization returned a fresh provider-owned buffer, stable for this borrowed
			// callback invocation. Copy only the callback-owned result before any database access.
			var transformed = await transformPayload(outboundMessage.Payload, outboundMessage.TenantId, cancellationToken).ConfigureAwait(false)
				?? throw new InvalidOperationException("transformPayload returned a null payload; the message was not enqueued.");
			outboundMessage.Payload = (byte[])transformed.Clone();
			cancellationToken.ThrowIfCancellationRequested();
		}

		await StageMessageAsync(outboundMessage, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Gets unsent messages from the outbox using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="batchSize"> Maximum number of messages to retrieve. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Collection of unsent outbound messages. </returns>
	public async ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

		// Use a fixed dispatcher ID for this interface method - in practice this would need proper session management
		var dispatcherId = ProcessDispatcherId;
		var reservedMessages = await ReserveOutboxMessagesAsync(dispatcherId, batchSize, cancellationToken).ConfigureAwait(false);

		return ConvertReservedToOutbound(reservedMessages);
	}

	/// <summary>
	/// Converts reserved <see cref="IOutboxMessage"/> rows into <see cref="OutboundMessage"/> instances,
	/// rehydrating the metadata header blob. A row that fails conversion is logged and skipped.
	/// </summary>
	private List<OutboundMessage> ConvertReservedToOutbound(IEnumerable<IOutboxMessage> reservedMessages)
	{
		// Convert IOutboxMessage to OutboundMessage
		var outboundMessages = new List<OutboundMessage>();
		foreach (var msg in reservedMessages)
		{
			try
			{
				var headers = string.IsNullOrEmpty(msg.MessageMetadata)
					? []
					: Excalibur.Dispatch.Outbox.OutboxHeaderJson.Deserialize(msg.MessageMetadata) ??
					  [];

				// CorrelationId/CausationId + the routing fields (PartitionKey/GroupKey/TargetTransports/
				// IsMultiTransport) are first-class on the concrete OutboxMessage the reserve RETURNING
				// hydrates, but not on the IOutboxMessage contract; read them off the concrete type so every
				// consumer-supplied field survives the reload (null/false for other IOutboxMessage shapes).
				var contextual = msg as OutboxMessage;
				var outboundMessage = new OutboundMessage(
					msg.MessageType,
					msg.MessageBody,
					msg.Destination ?? string.Empty, // round-tripped from the persisted destination column
					headers)
				{
					Id = msg.MessageId,
					TenantId = msg.TenantId,
					// The claim stamp the reserve statement RETURNINGs. It is the caller's only evidence of WHICH
					// claim handed it this message, and without it every completion the caller reports is
					// indistinguishable from one reported by a superseded claim of the same processor.
					DispatcherId = msg.DispatcherId,
					CorrelationId = contextual?.CorrelationId,
					CausationId = contextual?.CausationId,
					Priority = msg.Priority,
					ScheduledAt = msg.ScheduledAt,
					PartitionKey = contextual?.PartitionKey,
					GroupKey = contextual?.GroupKey,
					SequenceNumber = contextual?.SequenceNumber ?? 0,
					TargetTransports = contextual?.TargetTransports,
					IsMultiTransport = contextual?.IsMultiTransport ?? false,
					// Preserve the persisted created-at (occurred_on) end-to-end: the OutboundMessage ctor
					// re-stamps CreatedAt to UtcNow, so the drain reload must restore it or the caller's
					// timestamp (and its ordering/audit fidelity) is lost on the consumer path.
					CreatedAt = msg.CreatedAt,
					// Same reason, and the consequence is worse than a lost timestamp: the ctor defaults the
					// count to zero, so a reload that does not restore it hands every drain a message that
					// has never been tried. The retry ceiling is compared against this value, so an
					// unrestored count is a message that can never dead-letter and retries for ever.
					RetryCount = msg.Attempts,
					DeliveryCount = contextual?.DeliveryCount ?? 0,
					LastError = msg.LastError,
				};

				outboundMessages.Add(outboundMessage);
			}
			catch (Exception ex)
			{
				LogConvertMessageFailed(msg.MessageId, ex);
			}
		}

		return outboundMessages;
	}

	/// <summary>
	/// Marks a message as sent using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message to mark as sent. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	public async ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		// For Postgres implementation, we delete the message when it's sent
		var deleted = await DeleteOutboxRecord(messageId, cancellationToken).ConfigureAwait(false);

		// NOT `== 0`, AND THE DIFFERENCE IS A LOST MESSAGE. This path DELETES the row, and it addresses it
		// by value -- WHERE message_id = @MessageId -- while the claim that handed this message to a
		// transport addressed its row POSITIONALLY, inside a locked CTE. Those two agree only while the id
		// is a key, and the only thing making it one is a primary key in a script the consumer applies BY
		// HAND. Under a composite key -- (message_id, tenant_id), which the shipped dead-letter table
		// itself uses -- a second row can share the id, and `== 0` passes a rowcount of two: both rows are
		// deleted, one of them never dispatched, with no dead-letter copy and no row left to explain it.
		//
		// Refusing anything other than exactly one row is what SQL Server's completion already does
		// (`IF @Changed <> 1 THROW`). This makes the three providers agree, and it converts a silent
		// unrecoverable loss into a loud refusal with the claim still intact -- the message stays
		// claimable and is redelivered, which at-least-once already permits.
		if (deleted != 1)
		{
			throw new InvalidOperationException(
				$"Message {messageId} was not completed. Either it does not exist or was already sent, or "
				+ "more than one row shares that id -- which this store refuses rather than resolving, "
				+ "because a completion addresses the row by id and deleting every match would remove a "
				+ "message that was never dispatched. NOTHING WAS DELETED in either case and the claim is "
				+ "intact, so the message stays claimable. If your outbox table is keyed on more than "
				+ "message_id, key it on message_id alone: this store requires the id to address one row.");
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// The delete-on-sent Postgres outbox deletes the winning rows on mark-sent, so a live-row
	/// <c>MAX(fencing_token)</c> cannot survive the drain. The fencing high-water is therefore kept in a
	/// dedicated single-row-per-scope control table (<see cref="PostgresOutboxStoreOptions.FenceTableName"/>)
	/// and enforced by an atomic <c>INSERT … ON CONFLICT DO UPDATE … RETURNING</c> compare-and-swap before
	/// the claim runs. A stale token yields zero claimable rows — a set-based, non-throwing signal — while
	/// the high-water advances monotonically to the maximum of its current value and the presented token.
	/// </remarks>
	public async ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(
		int batchSize,
		long fencingToken,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

		// The fence-CAS and the claim are folded into ONE atomic statement (the FencedReserveOutboxMessages
		// wCTE): the fence INSERT … ON CONFLICT DO UPDATE takes the per-scope fence row lock and advances the
		// high-water, and the SKIP-LOCKED claim is gated on the fence returning EXACTLY the presented token —
		// all under the fence row lock held through the single statement's implicit transaction. A fresher
		// leader cannot advance the high-water between this caller's fence check and its reservation (the
		// check-then-act window is closed by construction). A superseded (stale) token makes the gate false
		// for every row, so the claim yields a set-based empty result — it MUST NOT throw here
		// (IFencedOutboxStore claim contract). No explicit BeginTransaction is held on the shared
		// _db.Connection (which would monopolize/poison it for the rest of the drain).
		var dispatcherId = ProcessDispatcherId;
		var request = new FencedReserveOutboxMessages(
			dispatcherId,
			batchSize,
			_options.ReservationTimeout,
			fencingToken,
			_options.QualifiedOutboxTableName,
			_options.QualifiedFenceTableName,
			DbTimeouts.RegularTimeoutSeconds,
			_options.EnforcePartitionOrder,
			cancellationToken);

		var batch = await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
		if (batch.HighWater > fencingToken)
		{
			ReportClaimFenceRefusal(fencingToken, batch.HighWater);
		}

		return ConvertReservedToOutbound(batch.Messages);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Enforces the fencing high-water and deletes the row in a SINGLE atomic statement (fence
	/// compare-and-swap folded with the delete under the fence row lock), so no fresher leader can advance
	/// the high-water between the fence check and the delete. A superseded (stale) token is refused
	/// fail-closed, nothing is deleted, and the refusal is REPORTED in the return value.
	/// </remarks>
	public async ValueTask<OutboxCompletionOutcome> MarkSentAsync(string messageId, long fencingToken, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var request = new FencedDeleteOutboxMessage(
			messageId,
			_options.QualifiedOutboxTableName,
			fencingToken,
			_options.QualifiedFenceTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);

		// CLASSIFIED, NOT THROWN, by the same classifier the fenced failure and dead-letter paths on this
		// store already use. It judges the fence FIRST, which is the load-bearing part: GREATEST(existing,
		// token) == token exactly when the token was >= the previous high-water (accepted), and a strictly
		// greater stored high-water means a successor already advanced past this token. Reading the deleted
		// count first would report a not-found for a superseded tenure, telling the caller to carry on with
		// the rest of its batch -- exactly the wrong instruction, because every remaining write it would
		// make is unfenced.
		//
		// rowExists and isTerminal are both false BY CONSTRUCTION on this store, not as a shortcut. Mark-sent
		// here DELETES the row, so a terminal message leaves nothing behind: the row genuinely is absent and
		// MessageNotFound is the accurate report. Claiming AlreadyTerminal from a statement that never
		// observed a terminal row would describe a decision this store did not make, which is what the
		// classifier's own contract forbids.
		return FencedCompletionClassifier.Classify(
			result.HighWaterToken,
			fencingToken,
			result.DeletedCount > 0 ? 1 : 0,
			rowExists: false,
			isTerminal: false);
	}

	/// <inheritdoc/>
	public async Task<long?> GetFencingHighWaterAsync(CancellationToken cancellationToken)
	{
		var request = new GetOutboxFenceHighWaterRequest(
			_options.QualifiedFenceTableName,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		return await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task ResetFencingHighWaterAsync(long newHighWater, bool force, CancellationToken cancellationToken)
	{
		var request = new ResetOutboxFenceHighWaterRequest(
			_options.QualifiedFenceTableName,
			_options.QualifiedOutboxTableName,
			newHighWater,
			force,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var applied = await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
		if (!applied)
		{
			var current = await GetFencingHighWaterAsync(cancellationToken).ConfigureAwait(false);
			throw new InvalidOperationException(
				$"Refusing to lower the fencing high-water mark from {current} to {newHighWater} without " +
				"force: true. Lowering it re-admits a leader whose token is now below the (lowered) " +
				"high-water, which is the split-brain the fence exists to prevent.");
		}
	}

	/// <summary>
	/// Durably transitions the specified message to the terminal dead-lettered state.
	/// </summary>
	/// <remarks>
	/// The Postgres outbox uses a separate dead-letter table as its terminal state rather than a
	/// status column. This method moves the message into the dead-letter table with the supplied
	/// <paramref name="reason"/> as the error message and deletes it from the main outbox table,
	/// making it structurally non-claimable by any delivery predicate.
	/// </remarks>
	/// <param name="messageId"> Unique identifier of the message to dead-letter. </param>
	/// <param name="reason"> Human-readable reason the message was dead-lettered. </param>
	/// <param name="attemptCount">Absolute observed send count; the archive preserves the greater stored count.</param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A value task representing the asynchronous operation. </returns>
	public async ValueTask<OutboxCompletionOutcome> MarkDeadLetteredAsync(string messageId, string reason, int attemptCount, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(reason);
		ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

		_logger.LogWarning("Dead-lettering outbox message {MessageId}: {Reason}", messageId, reason);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new MarkMessageDeadLetteredRequest(
				messageId,
				reason,
				attemptCount,
				_options.QualifiedOutboxTableName,
				_options.QualifiedDeadLetterTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			// This provider MOVES the row: the dead-letter insert and the outbox delete are one statement,
			// so a completed dead-letter leaves no row behind. 'Already terminal' and 'no such row' are the
			// same observable here, so the weaker of the two is the only honest report.
			var updated = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
			return updated > 0
				? OutboxCompletionOutcome.Applied
				: OutboxCompletionOutcome.MessageNotFound;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordMoveToDeadLetter(durationMs);
			LogOperationCompleted(durationMs, "MarkDeadLettered");
		}
	}

	/// <summary>
	/// Marks a message as failed using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message to mark as failed. </param>
	/// <param name="errorMessage"> Error message describing the failure. </param>
	/// <param name="retryCount"> Current retry count for the message. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	/// <remarks>
	/// The base member cannot verify a claim -- it is handed a message id and nothing else -- so it presents
	/// this PROCESS identity, which two cycles of one process share. Callers that hold a claim use the
	/// <see cref="IClaimScopedOutboxStore"/> overload; this one remains for callers that never claimed.
	/// </remarks>
	public async ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken)
	{
		// The unscoped route presents no claim, so the ownership term is absent from the statement and the
		// outcome can only be Applied or MessageNotFound. Discarding it here is not the silent-refusal shape:
		// there is no refusal this member is capable of producing, and the member it would be reported on
		// is shipped and returns nothing.
		_ = await MarkFailedCoreAsync(messageId, errorMessage, retryCount, claimIdentity: null, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public ValueTask<OutboxCompletionOutcome> MarkFailedAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		return CompleteAcquisitionAsync(messageId, claimIdentity, null, PostgresClaimTransition.Failed,
			errorMessage, retryCount, null, cancellationToken);
	}

	private async ValueTask<OutboxCompletionOutcome> MarkFailedCoreAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		string? claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(retryCount);

		// Persist the failure on the row (authoritative retry count + last error) so a sub-ceiling failure is
		// observable via GetAllTenantsFailedMessagesAsync/GetStatistics BEFORE it dead-letters — the delete-on-sent
		// design's failed-state signal (error_message IS NOT NULL), matching the Oracle outbox. This replaces
		// the bare attempt-increment, which recorded no error and left the failure invisible until the ceiling.
		// Presenting this dispatcher's identity restricts the unreserve to a message this caller actually holds
		// (or one nobody holds). Reporting a failure against a lease another dispatcher has since taken is a
		// no-op rather than a silent theft of its reservation — see SetOutboxMessageFailed for why an
		// unconditional unreserve is a double-delivery bug.
		var req = new SetOutboxMessageFailed(
			messageId,
			retryCount,
			errorMessage,
			claimIdentity,
			ProcessDispatcherId + ':',
			_options.FailureBackoffFloorSeconds,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);

		// The message stays a RETRIEVABLE failed message (error_message set); the dead-letter transition at the
		// retry ceiling is the OutboxProcessor's job (RouteToDeadLetterQueueAsync, attempts >= MaxAttempts), NOT
		// the store's — matching the InMemory reference contract (one load-bearing postcondition per family).
		return Classify(result);
	}

	/// <inheritdoc />
	public async ValueTask<OutboxCompletionOutcome> MarkFailedAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		DateTimeOffset? nextAttemptAt,
		OutboxWriteAuthority authority,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(retryCount);

		// BOTH COMPONENTS ARE VALIDATED, and the token check is not defensive noise. A struct's default
		// cannot be intercepted by any constructor, so default(OutboxWriteAuthority) reaches here carrying a
		// zero token -- and a zero token is ACCEPTED by the fence on a scope with no recorded mark, because
		// the statement creates that mark from the presented value and it then equals it. Without this the
		// only thing refusing a defaulted authority would be the claim term failing for an unrelated reason,
		// which is one guard doing the other's job by accident rather than a guard that holds.
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(authority.FencingToken);
		ArgumentException.ThrowIfNullOrWhiteSpace(authority.ClaimIdentity);

		// The schedule travels as a DELAY rather than an instant so the statement re-anchors it on the
		// server clock, matching the unfenced backoff path; null means no computed schedule at all, which is
		// a different write rather than a zero delay.
		return await CompleteAcquisitionAsync(messageId, authority.ClaimIdentity, authority.FencingToken,
			PostgresClaimTransition.Failed, errorMessage, retryCount, nextAttemptAt, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async ValueTask<OutboxCompletionOutcome> MarkDeadLetteredAsync(
		string messageId,
		string reason,
		int attemptCount,
		long fencingToken,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(reason);
		ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

		// A zero or negative token is refused before it reaches the statement. On a scope with no recorded
		// mark the fence creates that mark FROM the presented value, so a zero would compare equal to itself
		// and be accepted -- and on this member an accepted stale token destroys a row. A leadership tenure
		// always mints a strictly positive token, so nothing legitimate is rejected here.
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fencingToken);

		var req = new FencedMarkMessageDeadLettered(
			messageId,
			reason,
			attemptCount,
			fencingToken,
			_options.QualifiedOutboxTableName,
			_options.QualifiedDeadLetterTableName,
			_options.QualifiedFenceTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);

		// ClaimLost is unreachable here: this member carries no claim term, so the store cannot have decided
		// it. Classify collapses the no-rows-but-row-present case onto ClaimLost, which would be a decision
		// this statement never made -- hence its own classification rather than the shared one.
		return result.HighWaterToken != fencingToken
			? OutboxCompletionOutcome.FenceRefused
			: result.UpdatedCount > 0
				? OutboxCompletionOutcome.Applied
				: OutboxCompletionOutcome.MessageNotFound;
	}


	/// <summary>
	/// Reads the outcome out of the single row the guarded statement returned.
	/// </summary>
	/// <remarks>
	/// <b>Zero rows has two causes and only ONE of them is a refusal</b>, which is why the statement returns
	/// the row's existence alongside the count rather than a bare rowcount. The row still being there means
	/// the ownership term is what failed: another cycle holds this claim. The row being gone means a terminal
	/// transition removed it (this store deletes on terminal) or it was never staged. A bare rowcount cannot
	/// tell those apart, so it would have to guess — and guessing "no-op" is how a superseded caller is told
	/// its write succeeded.
	/// <para>
	/// Both facts come from the SAME statement, so the classification describes the window the mutation ran
	/// in. Re-reading the row afterwards would compare a value captured outside that window, and would be
	/// wrong exactly when the refusal is real.
	/// </para>
	/// </remarks>
	private static OutboxCompletionOutcome Classify(ClaimMutationResult result) =>
		result.UpdatedCount > 0
			? OutboxCompletionOutcome.Applied
			: result.RowExists
				? OutboxCompletionOutcome.ClaimLost
				: OutboxCompletionOutcome.MessageNotFound;

	/// <summary>
	/// Marks a message as failed and records an exponential-backoff schedule so it is not re-claimed for retry
	/// until <paramref name="nextAttemptAt"/> has elapsed (the Postgres half of the outbox mark-failed-with-backoff path).
	/// </summary>
	/// <param name="messageId"> Unique identifier of the message that failed. </param>
	/// <param name="errorMessage"> Error message describing the failure. </param>
	/// <param name="retryCount"> Current retry attempt count. </param>
	/// <param name="nextAttemptAt"> Absolute time before which the message must not be re-claimed. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	public async ValueTask MarkFailedWithBackoffAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		DateTimeOffset nextAttemptAt,
		CancellationToken cancellationToken)
	{
		// Unscoped: no claim presented, so no ownership term and no refusal to report. See MarkFailedAsync.
		_ = await MarkFailedWithBackoffCoreAsync(
				messageId, errorMessage, retryCount, nextAttemptAt, claimIdentity: null, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public ValueTask<OutboxCompletionOutcome> MarkFailedWithBackoffAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		DateTimeOffset nextAttemptAt,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		return CompleteAcquisitionAsync(messageId, claimIdentity, null, PostgresClaimTransition.Failed,
			errorMessage, retryCount, nextAttemptAt, cancellationToken);
	}

	private async ValueTask<OutboxCompletionOutcome> MarkFailedWithBackoffCoreAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		DateTimeOffset nextAttemptAt,
		string? claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(retryCount);

		// Increment attempts, persist next_attempt_at, and free the reservation in one atomic statement so the
		// reservation claim re-evaluates the message -- gated by next_attempt_at, so the computed backoff delay
		// genuinely throttles re-delivery rather than the coarse reservation timeout.
		// Presenting this dispatcher's identity restricts the unreserve to a message this caller actually
		// holds (or one nobody holds) — see SetOutboxMessageBackoff for why an unconditional unreserve is a
		// double-delivery bug on this path too, not just the mark-failed one.
		var req = new SetOutboxMessageBackoff(
			messageId,
			nextAttemptAt,
			// The failure text is recorded on this path too: on a delete-on-sent table error_message IS the
			// failed-state signal the failed-message queries and statistics select on, so a backoff write that
			// omitted it left a real delivery failure recorded nowhere until the message dead-lettered.
			errorMessage,
			// Null on the IBackoffSchedulableOutboxStore route, which carries no claim; the claim-scoped
			// overload supplies one. Presenting the PROCESS identity instead would match nothing once the
			// reserve mints a composite -- the silent no-op this seam exists to prevent.
			claimIdentity,
			ProcessDispatcherId + ':',
			// The floor travels with the computed schedule rather than being displaced by it — see the request
			// for why binding the caller's instant alone made the preferred path ignore a configured floor.
			_options.FailureBackoffFloorSeconds,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);

		// The message stays a RETRIEVABLE failed message; the dead-letter transition at the retry ceiling is the
		// OutboxProcessor's job (RouteToDeadLetterQueueAsync), NOT the store's — matching the InMemory reference.
		// Same two causes, same discrimination as the plain completion -- see Classify.
		return Classify(result);
	}

	/// <summary>
	/// Gets failed messages using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="maxRetries"> Maximum number of retries to filter by. </param>
	/// <param name="olderThan"> Optional timestamp to filter messages older than this time. </param>
	/// <param name="batchSize"> Maximum number of messages to retrieve. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Collection of failed outbound messages. </returns>
	public async ValueTask<IEnumerable<OutboundMessage>> GetAllTenantsFailedMessagesAsync(int maxRetries, DateTimeOffset? olderThan,
		int batchSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

		LogGetFailedMessages(maxRetries, batchSize);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			// Read failed-but-retryable messages from the MAIN table (error_message IS NOT NULL, attempts within
			// the ceiling), not the terminal dead-letter table — so a sub-ceiling failure is observable here
			// before it dead-letters (delete-on-sent failed-state semantics, Oracle-parity).
			var req = new GetFailedOutboxMessages(
				_options.QualifiedOutboxTableName,
				maxRetries,
				olderThan,
				batchSize,
				offset: 0,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			var records = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);

			var messages = records.Select(static r => new OutboundMessage
			{
				Id = r.MessageId,
				// THE RECORD'S TENANT IS PART OF THE RECORD. This admin read spans tenants, so the row's own
				// tenant is the only thing that says which partition each message belongs to. Dropping it
				// here did two things: an encrypted message could not be decrypted, because the tenant is
				// bound as additional authenticated data and the value it must be checked against was
				// gone; and republishing a message obtained from this list re-emitted it with NO tenant,
				// silently, which is an isolation defect independent of encryption.
				//
				// Normalised through the total store-read conversion rather than assigned raw: the
				// contract on this property is that a drained message NEVER carries null, and that
				// untenanted is the reserved sentinel VALUE rather than an absence. The row type defaults
				// this column to an empty string, so a raw assignment would introduce a second spelling of
				// "no tenant" -- and a second spelling is a fold, which is a place two paths can disagree
				// about which partition a message belongs to.
				TenantId = KeyedTenantPartition.FromStoredValue(r.TenantId).TenantId,

				MessageType = r.MessageType,
				Payload = r.MessageBody,
				CreatedAt = r.OccurredOn,
				RetryCount = r.Attempts,
				LastError = r.ErrorMessage,
				Status = OutboxStatus.Failed,
			}).ToList();

			return messages;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			_metrics.RecordSaveMessages(durationMs, batchSize);
			LogOperationCompleted(durationMs, "GetFailedMessages");
		}
	}

	/// <summary>
	/// Gets scheduled messages using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="scheduledBefore"> Timestamp to filter messages scheduled before this time. </param>
	/// <param name="batchSize"> Maximum number of messages to retrieve. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Collection of scheduled outbound messages. </returns>
	public async ValueTask<IEnumerable<OutboundMessage>> GetAllTenantsScheduledMessagesAsync(DateTimeOffset scheduledBefore, int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

		LogGetScheduledMessages(batchSize);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new GetScheduledOutboxMessages(
				scheduledBefore,
				batchSize,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			var result = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
			return result;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			LogOperationCompleted(durationMs, "GetScheduledMessages");
		}
	}

	/// <summary>
	/// Schedules a message for future delivery at the specified time.
	/// </summary>
	/// <param name="message"> The outbox message to schedule. </param>
	/// <param name="scheduledAt"> The time at which the message should be delivered. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> A task representing the asynchronous schedule operation. </returns>
	public async Task ScheduleMessageAsync(
		OutboxMessage message,
		DateTimeOffset scheduledAt,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);

		LogScheduleMessage(message.MessageId, scheduledAt);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new ScheduleOutboxMessage(
				message.MessageId,
				message.MessageType,
				message.MessageMetadata,
				message.MessageBody,
				message.TenantId,
				message.Destination,
				scheduledAt,
				_options.QualifiedOutboxTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			_ = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
		}
		catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
		{
			throw new InvalidOperationException(
				$"Outbox message '{message.MessageId}' already exists.",
				ex);
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			LogOperationCompleted(durationMs, "ScheduleMessage");
		}
	}

	/// <summary>
	/// Cleans up sent messages using the standard IOutboxStore interface.
	/// </summary>
	/// <param name="olderThan"> Timestamp to filter messages older than this time for cleanup. </param>
	/// <param name="batchSize"> Maximum number of messages to clean up in one operation. </param>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Number of messages cleaned up. </returns>
	public ValueTask<int> CleanupAllTenantsSentMessagesAsync(DateTimeOffset olderThan, int batchSize, CancellationToken cancellationToken)
	{
		// Postgres implementation automatically deletes sent messages via MarkSentAsync So there are no sent messages to clean up in the
		// outbox table
		LogCleanupSentMessagesNotNeeded();
		return new ValueTask<int>(0);
	}

	/// <summary>
	/// Gets outbox statistics using actual database queries against the outbox and dead letter tables.
	/// </summary>
	/// <param name="cancellationToken"> Cancellation token for the operation. </param>
	/// <returns> Statistics about the outbox store including message counts and oldest pending age. </returns>
	public async ValueTask<OutboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		LogGetStatistics();

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			var req = new GetOutboxStatistics(
				_options.QualifiedOutboxTableName,
				_options.QualifiedDeadLetterTableName,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			var statistics = await ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
			return statistics;
		}
		finally
		{
			var durationMs = stopwatch.Elapsed.TotalMilliseconds;
			LogOperationCompleted(durationMs, "GetStatistics");
		}
	}

	/// <summary>
	/// Disposes the outbox store and releases associated resources.
	/// </summary>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_metrics?.Dispose();
		_disposed = true;
	}

	// Source-generated logging methods
	[LoggerMessage(OutboxPostgresEventId.OutboxSaveMessages, LogLevel.Debug,
		"Saving {MessageCount} outbox messages")]
	private partial void LogSaveMessages(int messageCount);

	[LoggerMessage(OutboxPostgresEventId.OutboxReserveMessages, LogLevel.Debug,
		"Reserving up to {BatchSize} outbox messages for dispatcher {DispatcherId}")]
	private partial void LogReserveMessages(string dispatcherId, int batchSize);


	[LoggerMessage(OutboxPostgresEventId.OutboxDeleteRecord, LogLevel.Debug,
		"Deleting outbox record {MessageId}")]
	private partial void LogDeleteRecord(string messageId);

	[LoggerMessage(OutboxPostgresEventId.OutboxIncreaseAttempts, LogLevel.Debug,
		"Increasing attempts for outbox message {MessageId}")]
	private partial void LogIncreaseAttempts(string messageId);

	[LoggerMessage(OutboxPostgresEventId.OutboxMoveToDeadLetter, LogLevel.Debug,
		"Moving outbox message {MessageId} to dead letter table")]
	private partial void LogMoveToDeadLetter(string messageId);

	[LoggerMessage(OutboxPostgresEventId.OutboxBatchOperation, LogLevel.Debug,
		"Processing batch operation for {MessageCount} messages")]
	private partial void LogBatchOperation(int messageCount);

	[LoggerMessage(OutboxPostgresEventId.OutboxOperationCompleted, LogLevel.Information,
		"Outbox operation {Operation} completed in {Duration:F2}ms")]
	private partial void LogOperationCompleted(double duration, string operation);

	[LoggerMessage(OutboxPostgresEventId.OutboxConvertMessageFailed, LogLevel.Warning,
		"Failed to convert reserved message {MessageId} to OutboundMessage")]
	private partial void LogConvertMessageFailed(string messageId, Exception ex);

	[LoggerMessage(OutboxPostgresEventId.OutboxGetFailedMessagesNotSupported, LogLevel.Debug,
		"Querying dead letter table for failed messages with maxRetries={MaxRetries}, batchSize={BatchSize}")]
	private partial void LogGetFailedMessages(int maxRetries, int batchSize);

	[LoggerMessage(OutboxPostgresEventId.OutboxGetScheduledMessagesNotSupported, LogLevel.Debug,
		"Retrieving scheduled outbox messages with batchSize={BatchSize}")]
	private partial void LogGetScheduledMessages(int batchSize);

	[LoggerMessage(OutboxPostgresEventId.OutboxCleanupSentMessagesNotNeeded, LogLevel.Debug,
		"CleanupAllTenantsSentMessagesAsync called but Postgres implementation automatically deletes sent messages")]
	private partial void LogCleanupSentMessagesNotNeeded();

	[LoggerMessage(OutboxPostgresEventId.OutboxGetStatisticsBasic, LogLevel.Debug,
		"Retrieving outbox statistics from database")]
	private partial void LogGetStatistics();

	[LoggerMessage(OutboxPostgresEventId.OutboxGetStatisticsBasic + 1, LogLevel.Debug,
		"Scheduling outbox message {MessageId} for delivery at {ScheduledAt}")]
	private partial void LogScheduleMessage(string messageId, DateTimeOffset scheduledAt);
}
