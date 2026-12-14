// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Outbox.Oracle.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Oracle.ManagedDataAccess.Client;

using OutboxMessage = Excalibur.Outbox.OutboxMessage;

namespace Excalibur.Outbox.Oracle;

/// <summary>
/// Oracle implementation of the outbox store for message persistence and processing.
/// </summary>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Store class coordinates the Dapper request set, outbox message mapping, and leadership-fencing control-table CAS by design (parity with SqlServerOutboxStore).")]
public sealed partial class OracleOutboxStore : IOutboxStore, IOutboxPayloadTransformStore, IFencedOutboxStore, IFencedClaimScopedOutboxStore, IFencedDeadLetterableOutboxStore, IFencedOutboxStoreDiagnostics, IOutboxStoreCapabilities, IOutboxStoreAdmin, IDeadLetterableOutboxStore, IBackoffSchedulableOutboxStore, ITransactionalOutboxWriter, IDisposable, ITenantPartitionedStore, IClaimScopedOutboxStore, IClaimScopedDeadLetterableOutboxStore, IOutboxClaimLease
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

	private readonly IDb _db;
	private readonly OracleWorkerConnectionSource? _workerConnections;
	private readonly bool _ownsStagingDb;

	private readonly TimeProvider _timeProvider;

	/// <inheritdoc />
	/// <remarks>
	/// The Oracle outbox deletes a message the instant it is marked sent (<see cref="MarkSentAsync(string, CancellationToken)"/>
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

	private readonly OracleOutboxStoreOptions _options;
	private readonly ILogger<OracleOutboxStore> _logger;
	private readonly OracleOutboxStoreMetrics _metrics;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="OracleOutboxStore"/> class. The constructor is
	/// <see langword="internal"/>: consumers register the store via <c>UseOracle()</c> on the outbox builder and resolve it
	/// through its public interfaces; the framework's own DI factory is the only constructor caller.
	/// </summary>
	/// <param name="db"> Database connection interface. </param>
	/// <param name="options"> Configuration options for the Oracle outbox store. </param>
	/// <param name="logger"> Logger for diagnostic output. </param>
	/// <param name="metrics"> Metrics collector for performance monitoring. </param>
	/// <param name="timeProvider">
	/// The dispatcher-side clock. It is used for exactly one thing: converting a caller's absolute
	/// next-attempt instant into the delay it represents, so the delay can be re-anchored on the database's
	/// <c>SYSTIMESTAMP</c>. Both operands of that subtraction come from this one clock, so the dispatcher's
	/// offset from the database cancels and no dispatcher clock reaches the persisted gate. Defaults to
	/// <see cref="TimeProvider.System"/>.
	/// <para>
	/// It is deliberately NOT the clock any claim, lease, or floor comparison reads — those are all decided on
	/// the database's clock. Injecting it here is what lets a test drive this dispatcher's clock arbitrarily
	/// far from the database's and observe that the gate does not move.
	/// </para>
	/// </param>
	/// <param name="workerConnections">Exclusive worker connection source; null permits borrowed staging/direct operations only.</param>
	/// <param name="ownsStagingDb">Whether this store owns its private staging lifecycle.</param>
	internal OracleOutboxStore(
		IDb db,
		IOptions<OracleOutboxStoreOptions> options,
		ILogger<OracleOutboxStore> logger,
		OracleOutboxStoreMetrics? metrics = null,
		TimeProvider? timeProvider = null,
		OracleWorkerConnectionSource? workerConnections = null, bool ownsStagingDb = false)
	{
		_db = db ?? throw new ArgumentNullException(nameof(db));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_metrics = metrics ?? new OracleOutboxStoreMetrics();
		_timeProvider = timeProvider ?? TimeProvider.System;
		_workerConnections = workerConnections;
		_ownsStagingDb = ownsStagingDb;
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

		LogSaveMessages(outboxMessages.Count);

		var stopwatch = ValueStopwatch.StartNew();
		try
		{
			// Process messages individually for transaction isolation
			foreach (var message in outboxMessages)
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
						message.MessageId,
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
						cancellationToken);

					_ = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
				}
				catch (OracleException ex) when (ex.Number == 1)
				{
					throw new InvalidOperationException(
						$"Outbox message '{message.MessageId}' already exists.",
						ex);
				}
				// The IDb resolve layer (DbConnectionExtensions.ResolveAsync) wraps any non-ApiException in an
				// OperationFailedException, so the underlying ORA-00001 unique violation arrives wrapped rather
				// than as a bare OracleException. Unwrap it so a duplicate MessageId surfaces as the uniform
				// InvalidOperationException the IOutboxStore contract specifies (parity with SqlServer/Postgres).
				catch (OperationFailedException ex)
					when (ex.InnerException is OracleException { Number: 1 } inner)
				{
					throw new InvalidOperationException(
						$"Outbox message '{message.MessageId}' already exists.",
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
				transaction: null,
				cancellationToken,
				_options.EnforcePartitionOrder);

			var result = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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

			return await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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

			return await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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

			return await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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
		ArgumentNullException.ThrowIfNull(transaction);

		if (transaction is not OracleTransaction)
		{
			throw new ArgumentException(
				$"Expected OracleTransaction but received {transaction.GetType().Name}. " +
				"The Oracle outbox store requires an OracleTransaction for transactional staging.",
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
				cancellationToken);

			// Execute using the externally provided transaction's connection
			_ = await req.ExecuteInTransactionAsync(connection, transaction).ConfigureAwait(false);

			_logger.LogDebug("Staged outbox message {MessageId} within external transaction", message.Id);
		}
		catch (OracleException ex) when (ex.Number == 1)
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

		// Reject an empty/whitespace MessageId on the stage path: Oracle folds an empty string to NULL, which
		// defeats the message_id unique key and leaves the row unmarkable (the empty-string=NULL class the
		// Inbox/Saga stores guard against). The message id is load-bearing identity, so fail fast here.
		var contextMessageId = context.MessageId;
		ArgumentException.ThrowIfNullOrWhiteSpace(contextMessageId);

		// Create OutboundMessage from IDispatchMessage and context. Serialize the RUNTIME type (not the
		// IDispatchMessage compile-time type, which would drop every derived member) via the canonical event
		// contract so the payload round-trips byte-for-byte with the default serializer on read.
		var serializedPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
			message, message.GetType(), EventSerializationDefaults.Canonical);
		var headers = new Dictionary<string, object>
			(StringComparer.Ordinal)
		{
			["MessageId"] = contextMessageId,
			["CorrelationId"] = context.CorrelationId ?? string.Empty,
			["CausationId"] = context.CausationId ?? string.Empty,
			["MessageType"] = message.GetType().Name,
			["Timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
		};

		// Uniform construction via the single context->message factory so TenantId/Correlation/Causation
		// are never dropped on a convenience path. The propagated TenantId is persisted to the
		// outbox table's tenant_id column on both the direct (InsertOutboxMessage) and scheduled
		// (ScheduleOutboxMessage) paths and read back on reserve/get-scheduled.
		// Derive the routing destination from the message context — falling back to the
		// namespace-qualified type name (FullName, not the bare Name: two message types with the same
		// short name in different namespaces must not collapse to one destination) rather than a
		// hardcoded "default", so a consumer's configured destination is persisted and honored on dispatch.
		var destination = context.GetDestination() ?? message.GetType().FullName ?? message.GetType().Name;
		var outboundMessage = OutboundMessage.FromContext(
			message.GetType().Name,
			serializedPayload,
			destination,
			context,
			headers);
		// Reuse the pre-serialization validated identity even if a consumer getter changes context.
		outboundMessage.Id = contextMessageId;
		if (transformPayload is not null)
		{
			// Canonical serialization owns fresh input bytes; the callback borrows them during invocation.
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
		return await ClaimOwnedAsync(batchSize, null, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Converts reserved <see cref="IOutboxMessage"/> rows into <see cref="OutboundMessage"/> instances,
	/// rehydrating the metadata header blob and the concrete routing fields. A row that fails conversion is
	/// logged and skipped.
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

				// CorrelationId/CausationId plus the routing fields (PartitionKey/GroupKey/TargetTransports/
				// IsMultiTransport) are read from the concrete OutboxMessage (populated by the reserve SELECT's
				// dedicated columns); the IOutboxMessage contract does not expose them. Headers round-trip via
				// the metadata blob (deserialized above).
				var contextual = msg as OutboxMessage;
				var outboundMessage = new OutboundMessage(
					msg.MessageType,
					msg.MessageBody,
					msg.Destination ?? string.Empty, // round-tripped from the persisted destination column
					headers)
				{
					Id = msg.MessageId,
					TenantId = msg.TenantId,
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
					DeliveryCount = (msg as OutboxMessage)?.DeliveryCount ?? 0,
					LastError = msg.LastError,

					// The CLAIM IDENTITY the reservation just stamped. The statement already selected
					// dispatcher_id back, and this mapping dropped it -- so every message Oracle handed the
					// drain carried a null claim, and every completion scoped to that claim was unreachable.
					// The drain passes this value straight through as the claim term, so losing it here does
					// not degrade the completion to a weaker guard; it degrades it to no guard at all on the
					// claim-scoped route, and to an unusable one on the fenced route, which refuses a null.
					// Postgres and SQL Server both carry it forward; Oracle was the only store that did not.
					DispatcherId = msg.DispatcherId,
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

		// For Oracle implementation, we delete the message when it's sent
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
	/// The delete-on-sent Oracle outbox deletes the winning rows on mark-sent, so a live-row
	/// <c>MAX(fencing_token)</c> cannot survive the drain. The fencing high-water is therefore kept in a
	/// dedicated single-row-per-scope control table (<see cref="OracleOutboxStoreOptions.FenceTableName"/>)
	/// and enforced by an atomic <c>MERGE</c> compare-and-swap before the claim runs. A stale token yields
	/// zero claimable rows — a set-based, non-throwing signal — while the high-water advances monotonically
	/// to the maximum of its current value and the presented token.
	/// </remarks>
	public async ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(
		int batchSize,
		long fencingToken,
		CancellationToken cancellationToken)
	{
		return await ClaimOwnedAsync(batchSize, fencingToken, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Enforces the fencing high-water and deletes the row in a SINGLE PL/SQL block (fence compare-and-swap
	/// folded with the delete under the fence row lock), so no fresher leader can advance the high-water
	/// between the fence check and the delete. A superseded (stale) token is refused fail-closed, nothing is
	/// deleted, and the refusal is REPORTED in the return value.
	/// </remarks>
	public async ValueTask<OutboxCompletionOutcome> MarkSentAsync(string messageId, long fencingToken, CancellationToken cancellationToken)
	{
		if (_workerConnections is not null)
		{
			return await CompleteOwnedAsync(messageId, OracleClaimTransition.Sent, null, 0, null,
				null, fencingToken, cancellationToken, requireClaim: false).ConfigureAwait(false);
		}

		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var request = new FencedDeleteOutboxMessage(
			messageId,
			_options.QualifiedOutboxTableName,
			fencingToken,
			_options.QualifiedFenceTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await _db.Connection.ResolveAsync(request).ConfigureAwait(false);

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
		// MessageNotFound is the accurate report. Claiming AlreadyTerminal from a block that never observed a
		// terminal row would describe a decision this store did not make, which is what the classifier's own
		// contract forbids.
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
		if (_workerConnections is not null)
		{
			return await GetOwnedHighWaterAsync(cancellationToken).ConfigureAwait(false);
		}
		var request = new GetOutboxFenceHighWaterRequest(
			_options.QualifiedFenceTableName,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		return await _db.Connection.ResolveAsync(request).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task ResetFencingHighWaterAsync(long newHighWater, bool force, CancellationToken cancellationToken)
	{
		if (_workerConnections is not null)
		{
			await ResetOwnedHighWaterAsync(newHighWater, force, cancellationToken).ConfigureAwait(false);
			return;
		}
		var request = new ResetOutboxFenceHighWaterRequest(
			_options.QualifiedFenceTableName,
			_options.QualifiedOutboxTableName,
			newHighWater,
			force,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var applied = await _db.Connection.ResolveAsync(request).ConfigureAwait(false);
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
	/// The Oracle outbox uses a separate dead-letter table as its terminal state rather than a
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
			var updated = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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
	public async ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(retryCount);

		// Record the failure on the main-table row: set the authoritative retry count and the last error so a
		// sub-ceiling failure is trackable by GetFailedMessages / GetStatistics without a status column
		// (design-preserving). Dead-lettering remains the terminal move only at the retry ceiling.
		// Presenting this dispatcher's identity restricts the unreserve to a message this caller actually holds
		// (or one nobody holds). Reporting a failure against a lease another dispatcher has since taken is a
		// no-op rather than a silent theft of its reservation — see SetOutboxMessageFailed for why an
		// unconditional unreserve is a double-delivery bug.
		var failReq = new SetOutboxMessageFailed(
			messageId,
			retryCount,
			errorMessage,
			ProcessDispatcherId,
			_options.FailureBackoffFloorSeconds,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		_ = await _db.Connection.ResolveAsync(failReq).ConfigureAwait(false);

		// The message stays a RETRIEVABLE failed message (error_message set); the dead-letter transition at the
		// retry ceiling is the OutboxProcessor's job (RouteToDeadLetterQueueAsync, attempts >= MaxAttempts), NOT
		// the store's — matching the InMemory reference contract (Liskov: one load-bearing postcondition per
		// family; parity with the Postgres outbox).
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
		ValidateAuthority(authority);
		return await CompleteOwnedAsync(messageId, OracleClaimTransition.Failed, errorMessage, retryCount, nextAttemptAt,
			authority.ClaimIdentity, authority.FencingToken, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async ValueTask<OutboxCompletionOutcome> MarkDeadLetteredAsync(
		string messageId,
		string reason,
		int attemptCount,
		long fencingToken,
		CancellationToken cancellationToken)
	{
		if (_workerConnections is not null)
		{
			return await CompleteOwnedAsync(messageId, OracleClaimTransition.DeadLetter, reason, attemptCount, null,
				null, fencingToken, cancellationToken, requireClaim: false).ConfigureAwait(false);
		}

		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(reason);
		ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

		// Refused before the block, for the reason above, and it matters more here: on this member an
		// accepted stale token MOVES the row out of the outbox table, which is not recoverable by retrying.
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fencingToken);

		var request = new Requests.FencedMarkMessageDeadLettered(
			messageId,
			reason,
			attemptCount,
			fencingToken,
			_options.QualifiedOutboxTableName,
			_options.QualifiedDeadLetterTableName,
			_options.QualifiedFenceTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		var result = await _db.Connection.ResolveAsync(request).ConfigureAwait(false);

		// GREATEST(existing, token) == token exactly when the token was accepted. A strictly greater stored
		// high-water means a successor advanced past it, so the block moved nothing.
		if (result.HighWaterToken != fencingToken)
		{
			return OutboxCompletionOutcome.FenceRefused;
		}

		// No ClaimLost arm: this member carries no claim term, so it cannot have been the claim that
		// refused. A zero row count here means the row was already gone -- returning ClaimLost would be
		// reporting a decision this statement never made.
		return result.DeletedCount > 0
			? OutboxCompletionOutcome.Applied
			: OutboxCompletionOutcome.MessageNotFound;
	}


	/// <summary>
	/// Marks a message as failed and records an exponential-backoff schedule so it is not re-claimed for retry
	/// until <paramref name="nextAttemptAt"/> has elapsed (the Oracle half of the outbox mark-failed-with-backoff path).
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
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(retryCount);

		// Increment attempts, persist next_attempt_at, and free the reservation in one atomic statement so the
		// reservation claim re-evaluates the message -- gated by next_attempt_at, so the computed backoff delay
		// genuinely throttles re-delivery rather than the coarse reservation timeout.
		// Presenting this dispatcher's identity restricts the unreserve to a message this caller actually
		// holds (or one nobody holds) — see SetOutboxMessageBackoff for why an unconditional unreserve is a
		// double-delivery bug on this path too, not just the mark-failed one.
		// The caller's schedule crosses the wire as a DELAY, never as an instant. The caller computed the
		// instant on this dispatcher's clock and the claim predicate reads the stored gate back on the
		// DATABASE's, so persisting the instant compared two machines that need not agree — and a dispatcher
		// running ahead of the database then withheld a message for the whole skew after its backoff had
		// genuinely elapsed. Subtracting here puts both operands on one clock, so the offset cancels; the
		// request re-anchors the surviving duration on SYSTIMESTAMP.
		var nextAttemptDelaySeconds = (nextAttemptAt - _timeProvider.GetUtcNow()).TotalSeconds;

		var req = new SetOutboxMessageBackoff(
			messageId,
			nextAttemptDelaySeconds,
			ProcessDispatcherId,
			// The floor travels with the computed schedule rather than being displaced by it — see the request
			// for why binding the caller's schedule alone made the preferred path ignore a configured floor.
			_options.FailureBackoffFloorSeconds,
			_options.QualifiedOutboxTableName,
			DbTimeouts.RegularTimeoutSeconds,
			cancellationToken);

		_ = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);

		// The message stays a RETRIEVABLE failed message; the dead-letter transition at the retry ceiling is the
		// OutboxProcessor's job (RouteToDeadLetterQueueAsync), NOT the store's — matching the InMemory reference.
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
			// Read failed-but-retryable messages from the MAIN table (a recorded error + attempts within the
			// ceiling), NOT the terminal dead-letter table — a message failed below MaxAttempts stays in the
			// main table with its error, so the dead-letter read made sub-ceiling failures invisible.
			var req = new GetFailedOutboxMessages(
				_options.QualifiedOutboxTableName,
				maxRetries,
				olderThan,
				batchSize,
				offset: 0,
				DbTimeouts.RegularTimeoutSeconds,
				cancellationToken);

			var records = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);

			var messages = records.Select(static r => new OutboundMessage
			{
				Id = r.MessageId,
				// THE RECORD'S TENANT IS PART OF THE RECORD. This admin read spans tenants, so the row's own
				// tenant is the only thing that says which partition each message belongs to. Dropping it
				// here did two things: an encrypted message could not be decrypted, because the tenant is
				// bound as additional authenticated data and the value it must be checked against was gone;
				// and republishing a message obtained from this list re-emitted it with NO tenant, silently,
				// which is an isolation defect independent of encryption.
				//
				// Normalised through the total store-read conversion rather than assigned raw: the contract
				// on this property is that a drained message NEVER carries null, and that untenanted is the
				// reserved sentinel VALUE rather than an absence. The row type defaults this column to an
				// empty string, so a raw assignment would introduce a second spelling of "no tenant" -- and a
				// second spelling is a fold, which is a place two paths can disagree about which partition a
				// message belongs to.
				TenantId = KeyedTenantPartition.FromStoredValue(r.TenantId).TenantId,

				MessageType = r.MessageType,
				Payload = r.MessageBody,
				CreatedAt = r.OccurredOn,
				RetryCount = r.Attempts,
				LastError = r.ErrorMessage,
				Priority = r.Priority,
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

			var result = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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

			_ = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
		}
		catch (OracleException ex) when (ex.Number == 1)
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
		// Oracle implementation automatically deletes sent messages via MarkSentAsync So there are no sent messages to clean up in the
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

			var statistics = await _db.Connection.ResolveAsync(req).ConfigureAwait(false);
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

		if (_ownsStagingDb && _db is IDisposable ownedDb) { ownedDb.Dispose(); }
		_metrics?.Dispose();
		_disposed = true;
	}

	// Source-generated logging methods
	[LoggerMessage(OutboxOracleEventId.OutboxSaveMessages, LogLevel.Debug,
		"Saving {MessageCount} outbox messages")]
	private partial void LogSaveMessages(int messageCount);

	[LoggerMessage(OutboxOracleEventId.OutboxReserveMessages, LogLevel.Debug,
		"Reserving up to {BatchSize} outbox messages for dispatcher {DispatcherId}")]
	private partial void LogReserveMessages(string dispatcherId, int batchSize);


	[LoggerMessage(OutboxOracleEventId.OutboxDeleteRecord, LogLevel.Debug,
		"Deleting outbox record {MessageId}")]
	private partial void LogDeleteRecord(string messageId);

	[LoggerMessage(OutboxOracleEventId.OutboxIncreaseAttempts, LogLevel.Debug,
		"Increasing attempts for outbox message {MessageId}")]
	private partial void LogIncreaseAttempts(string messageId);

	[LoggerMessage(OutboxOracleEventId.OutboxMoveToDeadLetter, LogLevel.Debug,
		"Moving outbox message {MessageId} to dead letter table")]
	private partial void LogMoveToDeadLetter(string messageId);

	[LoggerMessage(OutboxOracleEventId.OutboxBatchOperation, LogLevel.Debug,
		"Processing batch operation for {MessageCount} messages")]
	private partial void LogBatchOperation(int messageCount);

	[LoggerMessage(OutboxOracleEventId.OutboxOperationCompleted, LogLevel.Information,
		"Outbox operation {Operation} completed in {Duration:F2}ms")]
	private partial void LogOperationCompleted(double duration, string operation);

	[LoggerMessage(OutboxOracleEventId.OutboxConvertMessageFailed, LogLevel.Warning,
		"Failed to convert reserved message {MessageId} to OutboundMessage")]
	private partial void LogConvertMessageFailed(string messageId, Exception ex);

	[LoggerMessage(OutboxOracleEventId.OutboxGetFailedMessagesNotSupported, LogLevel.Debug,
		"Querying dead letter table for failed messages with maxRetries={MaxRetries}, batchSize={BatchSize}")]
	private partial void LogGetFailedMessages(int maxRetries, int batchSize);

	[LoggerMessage(OutboxOracleEventId.OutboxGetScheduledMessagesNotSupported, LogLevel.Debug,
		"Retrieving scheduled outbox messages with batchSize={BatchSize}")]
	private partial void LogGetScheduledMessages(int batchSize);

	[LoggerMessage(OutboxOracleEventId.OutboxCleanupSentMessagesNotNeeded, LogLevel.Debug,
		"CleanupAllTenantsSentMessagesAsync called but Oracle implementation automatically deletes sent messages")]
	private partial void LogCleanupSentMessagesNotNeeded();

	[LoggerMessage(OutboxOracleEventId.OutboxGetStatisticsBasic, LogLevel.Debug,
		"Retrieving outbox statistics from database")]
	private partial void LogGetStatistics();

	[LoggerMessage(OutboxOracleEventId.OutboxGetStatisticsBasic + 1, LogLevel.Debug,
		"Scheduling outbox message {MessageId} for delivery at {ScheduledAt}")]
	private partial void LogScheduleMessage(string messageId, DateTimeOffset scheduledAt);
}
