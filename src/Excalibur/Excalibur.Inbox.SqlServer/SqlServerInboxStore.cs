// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Dapper;

using Excalibur.Dispatch;

using Excalibur.Inbox.Observability;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Inbox.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IInboxStore"/> for idempotent message processing.
/// </summary>
/// <remarks>
/// <para>
/// This implementation provides reliable message deduplication and processing tracking using SQL Server.
/// Messages are keyed by a composite of (MessageId, HandlerType), allowing the same message to be
/// processed independently by multiple handlers.
/// </para>
/// <para>
/// The <see cref="TryMarkAsProcessedAsync"/> method provides atomic "first writer wins" semantics
/// using SQL Server's MERGE statement with UPDLOCK and HOLDLOCK hints for proper isolation.
/// </para>
/// </remarks>
public sealed partial class SqlServerInboxStore : IInboxStore, IProcessingTrackingInboxStore, IClaimableInboxStore, ILeasedInboxStore, IInboxStoreAdmin, IBackoffSchedulableInboxStore, ITransactionalInboxStore, IScopedTransactionalInboxStore, IInboxStoreCapabilities, IInboxSchemaValidator
{
	/// <inheritdoc/>
	public async ValueTask ValidateSchemaAsync(CancellationToken cancellationToken)
		=> await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	public bool SupportsClaim => true;

	/// <inheritdoc/>
	public bool SupportsLeasedClaim => true;

	/// <inheritdoc/>
	public bool SupportsProcessingTracking => true;

	/// <inheritdoc/>
	public bool SupportsTransactional => true;

	/// <inheritdoc />
	/// <remarks>This store implements both transactional seams, so it offers the scoped one too.</remarks>
	public bool SupportsScopedTransactional => true;

	/// <inheritdoc/>
	/// <remarks>This store implements IBackoffSchedulableInboxStore and persists NextAttemptAt.</remarks>
	public bool SupportsBackoffScheduling => true;

	private readonly Func<SqlConnection> _connectionFactory;
	private readonly SqlServerInboxOptions _options;
	private readonly ILogger<SqlServerInboxStore> _logger;

	/// <summary>
	/// Gets the tenant term bound to every inbox row, for both the write and the match.
	/// </summary>
	/// <remarks>
	/// Always a concrete, non-null term: an unscoped host resolves to the reserved untenanted sentinel
	/// rather than to <see langword="null"/>. Binding <c>TenantScope.TenantId</c> directly was the defect —
	/// an untenanted host wrote NULL into the tenant column and every later lookup used a bare
	/// <c>TenantId = @TenantId</c>, and <c>NULL = NULL</c> is never true in SQL. The row was written and
	/// then unreachable, so the entry stayed unprocessed forever and no error was raised on either side.
	/// <para>
	/// Routing every site through one property is what makes that inexpressible: there is no longer a
	/// per-call-site opportunity to bind the nullable scope value by hand.
	/// </para>
	/// </remarks>
	private string TenantTerm =>
		CurrentTenantPartition.TenantId;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);


	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerInboxStore"/> class.
	/// </summary>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) selects the deployment mode for the startup schema handshake.
	/// </param>
	// Deterministic DI construction: the advanced constructor below also accepts an ITenantContext, so
	// without this marker ActivatorUtilities' selection depends on which services happen to be
	// registered, and reports a missing dependency as a constructor ambiguity.
	[ActivatorUtilitiesConstructor]
	public SqlServerInboxStore(
		IOptions<SqlServerInboxOptions> options,
		ILogger<SqlServerInboxStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
		: this(CreateConnectionFactory(options!.Value), options.Value, logger, tenantContext, tenantContextOptions)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerInboxStore"/> class with a connection factory.
	/// </summary>
	/// <param name="connectionFactory">A factory function that creates <see cref="SqlConnection"/> instances.</param>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options; its <see cref="TenantContextOptions.RequireTenant"/> selects the deployment
	/// mode for the startup schema handshake.
	/// </param>
	public SqlServerInboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerInboxOptions options,
		ILogger<SqlServerInboxStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
	{
		ArgumentNullException.ThrowIfNull(connectionFactory);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_connectionFactory = connectionFactory;
		_options = new SqlServerInboxOptions
		{
			ConnectionString = options.ConnectionString,
			SchemaName = options.SchemaName,
			TableName = options.TableName,
			CommandTimeoutSeconds = options.CommandTimeoutSeconds,
			MaxRetryCount = options.MaxRetryCount
		};
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		// Deployment mode: multi-tenant iff the consumer opted in via AddMultiTenancy(), which sets
		// TenantContextOptions.RequireTenant. This is NOT "is an ITenantContext present" (the framework always
		// registers a single-tenant default). Drives the startup handshake's leak-check.
		ArgumentNullException.ThrowIfNull(tenantContextOptions);
		_schema = new SqlServerInboxSchema(_options.QualifiedTableName, _options.CommandTimeoutSeconds, tenantContextOptions.Value.RequireTenant);
	}

	private readonly SqlServerInboxSchema _schema;

	private async ValueTask<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
	{
		var connection = _connectionFactory();
		try
		{
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
			return connection;
		}
		catch
		{
			await connection.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	internal async ValueTask<bool> EnsureSchemaAsync(CancellationToken cancellationToken)
	{
		var verified = _schema.HasTenantColumn;
		if (verified is null)
		{
			await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
			verified = await _schema.EnsureAsync(connection, null, cancellationToken).ConfigureAwait(false);
		}
		var hasTenantColumn = verified.Value;
		// Operation identity is checked on cache hits as well as on the initial schema read.
		InboxSchemaContract.VerifyTenantAdmissible(_options.QualifiedTableName, hasTenantColumn, _tenantContext);
		return hasTenantColumn;
	}


	/// <inheritdoc/>
	public async ValueTask<InboxEntry> CreateEntryAsync(
		string messageId,
		string handlerType,
		string messageType,
		byte[] payload,
		IDictionary<string, object> metadata,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
		ArgumentNullException.ThrowIfNull(payload);
		ArgumentNullException.ThrowIfNull(metadata);

		using var activity = InboxActivitySource.StartCreateEntryActivity(messageId, handlerType);

		var entry = new InboxEntry(messageId, handlerType, messageType, payload, metadata);

		// Tenant scope derives ONLY from the ambient context, never the row's own value. Deployment mode
		// decides the shape: CurrentTenantScope => None — a non-multi-tenant deployment has no TenantId column,
		// so the column and parameter are omitted entirely (zero bloat). A registered ITenantContext =>
		// Scoped — the TenantId column is written and the tenant term rides every keyed path. A context that
		// resolves no tenant fails closed (throws) rather than reaching a predicate-less query.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantColumn = hasTenantColumn ? ", TenantId" : string.Empty;
		var tenantValue = hasTenantColumn ? ", @TenantId" : string.Empty;
		var persistedTenantId = hasTenantColumn ? TenantTerm : null;
		entry.TenantId = persistedTenantId;

		var sql = $"""
		           INSERT INTO {_options.QualifiedTableName}
		               (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, Status, RecoveryDisposition, RetryCount, CorrelationId, Source{tenantColumn})
		           VALUES
		               (@MessageId, @HandlerType, @MessageType, @Payload, @Metadata, @ReceivedAt, @Status, 0, @RetryCount, @CorrelationId, @Source{tenantValue})
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				entry.MessageId,
				entry.HandlerType,
				entry.MessageType,
				entry.Payload,
				Metadata = SerializeMetadata(entry.Metadata),
				entry.ReceivedAt,
				Status = (int)entry.Status,
				entry.RetryCount,
				entry.CorrelationId,
				TenantId = persistedTenantId,
				entry.Source
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		try
		{
			_ = await connection.ExecuteAsync(command).ConfigureAwait(false);
			_logger.LogDebug("Created inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
			return entry;
		}
		catch (SqlException ex) when (ex.Number is 2627 or 2601) // Unique constraint violation
		{
			throw new InvalidOperationException(
				$"Inbox entry already exists for message '{messageId}' and handler '{handlerType}'.", ex);
		}
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = @ProcessedStatus, RecoveryDisposition = 0, ProcessedAt = @ProcessedAt, LastAttemptAt = @ProcessedAt, LastError = NULL
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType AND Status != @ProcessedStatus{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				ProcessedStatus = (int)InboxStatus.Processed,
				ProcessedAt = DateTimeOffset.UtcNow,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var affected = await connection.ExecuteAsync(command).ConfigureAwait(false);

		if (affected == 0)
		{
			throw new InvalidOperationException(
				$"Inbox entry not found or already processed for message '{messageId}' and handler '{handlerType}'.");
		}

		_logger.LogDebug("Marked inbox entry as processed for message {MessageId} and handler {HandlerType}", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryProcessTransactionallyAsync(
		string messageId,
		string handlerType,
		Func<IDbTransaction, CancellationToken, ValueTask> handler,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(handler);

		// One connection + one LOCAL transaction (no MSDTC): the claim-check, the handler's writes, and the
		// processed-mark all run on THIS connection/transaction, so they commit or roll back atomically —
		// an exactly-once STATE TRANSITION on success (handler writes + processed-mark commit as one unit).
		// This is NOT exactly-once DELIVERY: on any throw everything rolls back, nothing is marked, and the
		// message redelivers for retry; a later duplicate is caught by the processed-check above, so delivery
		// is at-least-once and idempotent dedup makes processing effectively-once. Handler writes are atomic
		// with the mark ONLY when the handler routes them through the passed transaction (its Dapper calls
		// pass transaction: tx).
		// Tenant scoping on the claim/dedup path, by deployment mode. Multi-tenant (an ITenantContext is
		// registered) → the lock-check, the MERGE match key, and the synthesized INSERT all carry the resolved
		// TenantId (the triple), so two tenants sharing a message id can never dedup against each other. Non-MT
		// → CurrentTenantScope=None: no tenant predicate/fragments emitted and the MERGE keys on the pair. An
		// MT-active-but-unresolved context fails closed rather than reaching a predicate-less query.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var mergeSourceTenant = hasTenantColumn ? ", @TenantId AS TenantId" : string.Empty;
		var mergeOnTenant = hasTenantColumn ? " AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)" : string.Empty;
		var mergeInsertTenantCol = hasTenantColumn ? ", TenantId" : string.Empty;
		var mergeInsertTenantVal = hasTenantColumn ? ", source.TenantId" : string.Empty;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			// Serialize concurrent processors of the same (MessageId, HandlerType): UPDLOCK+HOLDLOCK holds a
			// key/range lock for the transaction, so a second caller blocks until this one commits/rolls back.
			var existingStatus = await connection.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
				$"SELECT Status FROM {_options.QualifiedTableName} WITH (UPDLOCK, HOLDLOCK) WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}",
				new { MessageId = messageId, HandlerType = handlerType, TenantId = TenantTerm },
				transaction: transaction,
				commandTimeout: _options.CommandTimeoutSeconds,
				cancellationToken: cancellationToken)).ConfigureAwait(false);

			if (existingStatus == (int)InboxStatus.Processed)
			{
				// Already processed by a prior committed transaction — a duplicate. Handler is NOT invoked.
				await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
				_logger.LogDebug("Duplicate — inbox message {MessageId}/{HandlerType} already processed; handler skipped", messageId, handlerType);
				return false;
			}

			// Run the handler INSIDE this transaction; its writes enlist by passing transaction: tx.
			await handler(transaction, cancellationToken).ConfigureAwait(false);

			// Mark processed on the SAME transaction (insert-or-update to Processed) — atomic with the handler's writes.
			var now = DateTimeOffset.UtcNow;
			_ = await connection.ExecuteAsync(new CommandDefinition(
				$$"""
				  MERGE {{_options.QualifiedTableName}} WITH (UPDLOCK, HOLDLOCK) AS target
				  USING (SELECT @MessageId AS MessageId, @HandlerType AS HandlerType{{mergeSourceTenant}}) AS source
				  ON target.MessageId = source.MessageId AND target.HandlerType = source.HandlerType{{mergeOnTenant}}
				  WHEN MATCHED THEN
				      UPDATE SET Status = @ProcessedStatus, RecoveryDisposition = 0, ProcessedAt = @Now, LastAttemptAt = @Now, LastError = NULL
				  WHEN NOT MATCHED THEN
				      INSERT (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt, Status, RecoveryDisposition, RetryCount{{mergeInsertTenantCol}})
				      VALUES (@MessageId, @HandlerType, '', 0x, '{}', @Now, @Now, @ProcessedStatus, 0, 0{{mergeInsertTenantVal}});
				  """,
				new { MessageId = messageId, HandlerType = handlerType, ProcessedStatus = (int)InboxStatus.Processed, Now = now, TenantId = TenantTerm },
				transaction: transaction,
				commandTimeout: _options.CommandTimeoutSeconds,
				cancellationToken: cancellationToken)).ConfigureAwait(false);

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			_logger.LogDebug("Transactionally processed inbox message {MessageId} for handler {HandlerType}", messageId, handlerType);
			return true;
		}
		catch
		{
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			throw;
		}
	}

	/// <inheritdoc cref="IScopedTransactionalInboxStore.TryProcessTransactionallyAsync" />
	/// <remarks>
	/// Wires the inbox middleware's scoped exactly-once-state-transition seam onto the relational implementation
	/// above: the active BCL <see cref="IDbTransaction"/> is wrapped in the opaque
	/// <see cref="IInboxTransactionScope"/> so a consumer handler enlists its own writes via
	/// <c>scope.AsSqlTransaction()</c>, committing atomically with the processed-mark. The same guarantees are
	/// inherited unchanged: an exactly-once state transition (handler writes and processed-mark commit as one)
	/// over at-least-once delivery with idempotent deduplication, and tenant scoping.
	/// </remarks>
	public ValueTask<bool> TryProcessTransactionallyAsync(
		string messageId,
		string handlerType,
		Func<IInboxTransactionScope, CancellationToken, ValueTask> handler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);

		return TryProcessTransactionallyAsync(
			messageId,
			handlerType,
			(tx, ct) => handler(new SqlInboxTransactionScope(tx), ct),
			cancellationToken);
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessingAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		// Durably persist the in-flight Processing status (and the LastAttemptAt stamp the stuck-processing
		// timeout reads) BEFORE handler execution, so a concurrent delivery observes Processing via
		// GetEntryAsync and is skipped by the at-most-once guard. Keyed by (MessageId, HandlerType); the
		// middleware only calls this for an entry it just found in a non-Processed state.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		// Processed is absorbing: refuse rather than demote a finalized entry back to Processing, which
		// would re-admit the message and run the handler again. The guard sits in SET rather than in
		// WHERE (where MarkFailedAsync carries it) because this method reports a missing row by throwing
		// off the affected count, and a WHERE-side guard would make a refused Processed entry
		// indistinguishable from an absent one. Guarding the assignment leaves affected = 0 meaning
		// exactly "no such row" while the transition is still evaluated atomically under the row lock.
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = CASE WHEN Status = @ProcessedStatus THEN Status ELSE @ProcessingStatus END,
		               RecoveryDisposition = CASE WHEN Status = @ProcessedStatus THEN RecoveryDisposition ELSE 0 END,
		               LastAttemptAt = CASE WHEN Status = @ProcessedStatus THEN LastAttemptAt ELSE @LastAttemptAt END
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				ProcessingStatus = (int)InboxStatus.Processing,
				ProcessedStatus = (int)InboxStatus.Processed,
				LastAttemptAt = DateTimeOffset.UtcNow,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var affected = await connection.ExecuteAsync(command).ConfigureAwait(false);

		if (affected == 0)
		{
			throw new InvalidOperationException(
				$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");
		}

		_logger.LogDebug("Marked inbox entry as processing for message {MessageId} and handler {HandlerType}", messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		// Atomic "first writer wins" using MERGE with UPDLOCK + HOLDLOCK. HOLDLOCK holds the key range for
		// the duration of the statement so a concurrent insert of the same key cannot slip between the match
		// and the write; UPDLOCK makes that range lock an UPDATE lock rather than a SHARED one. Both hints are
		// required: with HOLDLOCK alone two sessions upserting the same key each hold a shared range lock and
		// each need to convert it to exclusive for the write, so neither can proceed and the engine resolves
		// the cycle by killing one as a deadlock victim. UPDATE locks are not mutually compatible, so the
		// second session simply blocks until the first commits.
		// Returns 1 if this is a new insert (first processor), 0 if already exists
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var mergeSourceTenant = hasTenantColumn ? ", @TenantId AS TenantId" : string.Empty;
		var mergeOnTenant = hasTenantColumn ? " AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)" : string.Empty;
		var mergeInsertTenantCol = hasTenantColumn ? ", TenantId" : string.Empty;
		var mergeInsertTenantVal = hasTenantColumn ? ", source.TenantId" : string.Empty;
		var sql = $$"""
		            MERGE {{_options.QualifiedTableName}} WITH (UPDLOCK, HOLDLOCK) AS target
		            USING (SELECT @MessageId AS MessageId, @HandlerType AS HandlerType{{mergeSourceTenant}}) AS source
		            ON target.MessageId = source.MessageId AND target.HandlerType = source.HandlerType{{mergeOnTenant}}
		            WHEN NOT MATCHED THEN
		                INSERT (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt, Status, RecoveryDisposition, RetryCount{{mergeInsertTenantCol}})
		                VALUES (@MessageId, @HandlerType, '', 0x, '{}', @Now, @Now, @ProcessedStatus, 0, 0{{mergeInsertTenantVal}})
		            WHEN MATCHED AND target.Status = @ProcessedStatus THEN
		            	UPDATE SET MessageId = target.MessageId -- No-op update to satisfy MERGE syntax
		            OUTPUT $action AS Action;
		            """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				Now = DateTimeOffset.UtcNow,
				ProcessedStatus = (int)InboxStatus.Processed,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var action = await connection.QuerySingleOrDefaultAsync<string>(command).ConfigureAwait(false);
		var isFirstProcessor = action == "INSERT";

		if (isFirstProcessor)
		{
			_logger.LogDebug("First processor for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Duplicate detected for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return isFirstProcessor;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		// Atomic "first writer wins" claim into the NON-TERMINAL Processing state using MERGE with
		// UPDLOCK + HOLDLOCK (the pair, not either alone — see TryMarkAsProcessedAsync for why).
		// When NOT MATCHED a row is inserted ($action = INSERT -> claimed); when MATCHED no action is taken
		// (already claimed/processed -> OUTPUT yields no row -> claimed = false). Finalized via
		// MarkProcessedAsync, removed via ReleaseAsync.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var mergeSourceTenant = hasTenantColumn ? ", @TenantId AS TenantId" : string.Empty;
		var mergeOnTenant = hasTenantColumn ? " AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)" : string.Empty;
		var mergeInsertTenantCol = hasTenantColumn ? ", TenantId" : string.Empty;
		var mergeInsertTenantVal = hasTenantColumn ? ", source.TenantId" : string.Empty;
		var sql = $$"""
		            MERGE {{_options.QualifiedTableName}} WITH (UPDLOCK, HOLDLOCK) AS target
		            USING (SELECT @MessageId AS MessageId, @HandlerType AS HandlerType{{mergeSourceTenant}}) AS source
		            ON target.MessageId = source.MessageId AND target.HandlerType = source.HandlerType{{mergeOnTenant}}
		            WHEN NOT MATCHED THEN
		                INSERT (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt, Status, RecoveryDisposition, RetryCount{{mergeInsertTenantCol}})
		                VALUES (@MessageId, @HandlerType, '', 0x, '{}', @Now, NULL, @ProcessingStatus, 0, 0{{mergeInsertTenantVal}})
		            OUTPUT $action AS Action;
		            """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				Now = DateTimeOffset.UtcNow,
				ProcessingStatus = (int)InboxStatus.Processing,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var action = await connection.QuerySingleOrDefaultAsync<string>(command).ConfigureAwait(false);
		var claimed = action == "INSERT";

		if (claimed)
		{
			_logger.LogDebug("Claimed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Claim denied (already claimed/processed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return claimed;
	}

	/// <inheritdoc/>
	public async ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken)
		=> (await AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, default, false, cancellationToken).ConfigureAwait(false))?.Token;

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAttempts, 0);
		return AcquireLeaseAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, false, cancellationToken);
	}

	private async ValueTask<InboxRetryLease?> AcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int? maxAttempts,
		DateTimeOffset lastAttemptBefore,
		bool recovery,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

		// Retry inventory is advisory: all eligibility predicates and the receipt are resolved by this
		// single locked mutation. A fresh identity is independent of the server-clock expiry.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var mergeSourceTenant = hasTenantColumn ? ", @TenantId AS TenantId" : string.Empty;
		var mergeOnTenant = hasTenantColumn ? " AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)" : string.Empty;
		var mergeInsertTenantCol = hasTenantColumn ? ", TenantId" : string.Empty;
		var mergeInsertTenantVal = hasTenantColumn ? ", source.TenantId" : string.Empty;
		var insertClause = (maxAttempts.HasValue || recovery) ? string.Empty : $$"""
		            WHEN NOT MATCHED THEN
		                INSERT (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt, Status, RecoveryDisposition, RetryCount, LeaseExpiresAtUtc, LeaseToken{{mergeInsertTenantCol}})
		                VALUES (@MessageId, @HandlerType, '', 0x, '{}', SYSUTCDATETIME(), NULL, @ProcessingStatus, 0, 0, DATEADD(MILLISECOND, @LeaseMsRemainder, DATEADD(SECOND, @LeaseSeconds, SYSUTCDATETIME())), @LeaseToken{{mergeInsertTenantVal}})
		            """;
		var receivedPredicate = (maxAttempts.HasValue || recovery) ? string.Empty : "target.Status = @ReceivedStatus OR ";
		var retryPredicate = recovery
			? " AND target.RecoveryDisposition = 0 AND (target.LastAttemptAt IS NULL OR target.LastAttemptAt < @LastAttemptBefore) AND (target.NextAttemptAt IS NULL OR target.NextAttemptAt <= SYSUTCDATETIME())"
			: maxAttempts.HasValue
			? " AND target.RetryCount < @MaxAttempts AND (target.LastAttemptAt IS NULL OR target.LastAttemptAt < @LastAttemptBefore) AND (target.NextAttemptAt IS NULL OR target.NextAttemptAt <= SYSUTCDATETIME())"
			: string.Empty;

		// THE FAILED DISJUNCT TESTS THE LEASE, AND THAT TERM IS LOAD-BEARING RATHER THAN DEFENSIVE.
		// Without it a single write of Status = Failed admits a second processor while a lease holder is
		// still inside its handler, whatever that write left in the lease column -- so the
		// exactly-one-handler-in-flight property would rest on having enumerated every writer of Failed
		// and found each one clearing the term. That is a claim over a population; this is a property of
		// the admit step, which is the difference between "no writer does it today" and "no writer can".
		//
		// A Failed row CAN carry a live term here: MarkFailedWithBackoffAsync deliberately leaves the
		// lease column untouched, and its stated reason -- that it serves the non-lease claim and
		// processing-tracking paths, which never populate that column -- does not hold on this store,
		// because this store declares BOTH the lease protocol and backoff scheduling. So a caller may
		// acquire a lease and then schedule a backoff, and the row that results is exactly the state
		// this term now refuses.
		//
		// The refusal is bounded, not a strand: the entry becomes admissible again the moment the term
		// elapses. If the holder is still running, holding it out is the whole point; if it died, one
		// lease duration is what a lease is for. IS NULL is the ordinary case and must stay admissible --
		// every other Failed-writer clears the column, so dropping that half would strand every
		// legitimately failed entry instead of only re-admitting the dangerous one.
		var sql = $$"""
		            MERGE {{_options.QualifiedTableName}} WITH (UPDLOCK, HOLDLOCK) AS target
		            USING (SELECT @MessageId AS MessageId, @HandlerType AS HandlerType{{mergeSourceTenant}}) AS source
		            ON target.MessageId = source.MessageId AND target.HandlerType = source.HandlerType{{mergeOnTenant}}
		            {{insertClause}}
		            WHEN MATCHED AND ({{receivedPredicate}}(target.Status = @FailedStatus AND (target.LeaseExpiresAtUtc IS NULL OR target.LeaseExpiresAtUtc < SYSUTCDATETIME()))
		                OR (target.Status = @ProcessingStatus AND target.LeaseExpiresAtUtc < SYSUTCDATETIME())){{retryPredicate}} THEN
		                UPDATE SET Status = @ProcessingStatus, RecoveryDisposition = 0,
		            		LeaseExpiresAtUtc = DATEADD(MILLISECOND, @LeaseMsRemainder, DATEADD(SECOND, @LeaseSeconds, SYSUTCDATETIME())),
		                    LeaseToken = @LeaseToken,
		            		LastAttemptAt = SYSUTCDATETIME()
		            OUTPUT $action AS Action, inserted.LeaseToken AS Token, inserted.RetryCount AS RetryCount;
		            """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				TenantId = TenantTerm,
				// Split into whole seconds (int-seconds spans ~68 years, no overflow) + the sub-second
				// millisecond remainder, both applied server-side off SYSUTCDATETIME(). The prior single
				// (int)TotalMilliseconds overflowed past ~24.8 days into a negative DATEADD, writing an
				// already-expired lease (immediately reclaimable -> double-processing).
				LeaseSeconds = checked((int)(leaseDuration.Ticks / TimeSpan.TicksPerSecond)),
				LeaseMsRemainder = leaseDuration.Milliseconds,
				LeaseToken = Guid.NewGuid().ToString("N"),
				MaxAttempts = maxAttempts,
				LastAttemptBefore = lastAttemptBefore,
				ProcessingStatus = (int)InboxStatus.Processing,
				ReceivedStatus = (int)InboxStatus.Received,
				FailedStatus = (int)InboxStatus.Failed
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var row = await connection.QuerySingleOrDefaultAsync<LeaseAcquireRow>(command).ConfigureAwait(false);
		var claimed = row is { Action: "INSERT" or "UPDATE" };

		if (claimed)
		{
			_logger.LogDebug("Lease-claimed inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Lease-claim denied (live lease or processed) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return claimed ? new InboxRetryLease(new LeaseToken(row!.Token), row.RetryCount) : null;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> CompleteAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		// Not fenced by the term: the handler's effects happened whoever holds the lease now, so the processed
		// mark is recorded by whoever finishes and never undone. Clearing the lease leaves a successor no term
		// its own failure could match; an already-processed row keeps its first ProcessedAt.
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET ProcessedAt = CASE WHEN Status = @ProcessedStatus THEN ProcessedAt ELSE @ProcessedAt END,
		           	LastAttemptAt = CASE WHEN Status = @ProcessedStatus THEN LastAttemptAt ELSE @ProcessedAt END,
		               Status = @ProcessedStatus, RecoveryDisposition = 0, LastError = NULL, LeaseExpiresAtUtc = NULL, LeaseToken = NULL
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				ProcessedStatus = (int)InboxStatus.Processed,
				ProcessedAt = DateTimeOffset.UtcNow,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var affected = await connection.ExecuteAsync(command).ConfigureAwait(false);
		var completed = affected > 0;

		if (completed)
		{
			_logger.LogDebug("Completed leased inbox entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		else
		{
			_logger.LogDebug("Lease-complete found no entry for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return completed;
	}

	/// <inheritdoc/>
	public async ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken)
		=> await FailLeaseAsync(messageId, handlerType, lease, null, errorMessage, null, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	public ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
		=> FailLeaseAsync(messageId, handlerType, lease.Token, lease.RetryCount, errorMessage, nextAttemptAt, cancellationToken);

	private async ValueTask<bool> FailLeaseAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		int? expectedRetryCount,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var retryPredicate = expectedRetryCount.HasValue ? " AND Status = @ProcessingStatus AND RetryCount = @ExpectedRetryCount" : string.Empty;
		var scheduleAssignment = expectedRetryCount.HasValue ? ", NextAttemptAt = @NextAttemptAt" : string.Empty;
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = @FailedStatus, RecoveryDisposition = 0, LastError = @LastError, RetryCount = RetryCount + 1,
		               LastAttemptAt = @LastAttemptAt, LeaseExpiresAtUtc = NULL, LeaseToken = NULL{scheduleAssignment}
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType AND LeaseToken = @Lease
		               AND Status != @ProcessedStatus{tenantPredicate}{retryPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				FailedStatus = (int)InboxStatus.Failed,
				ProcessedStatus = (int)InboxStatus.Processed,
				LastError = errorMessage,
				LastAttemptAt = DateTimeOffset.UtcNow,
				Lease = lease.Value,
				ProcessingStatus = (int)InboxStatus.Processing,
				ExpectedRetryCount = expectedRetryCount,
				NextAttemptAt = nextAttemptAt,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var affected = await connection.ExecuteAsync(command).ConfigureAwait(false);
		var failed = affected > 0;

		if (failed)
		{
			_logger.LogWarning("Marked leased inbox entry as failed for message {MessageId} and handler {HandlerType}: {Error}",
				messageId, handlerType, errorMessage);
		}
		else
		{
			_logger.LogDebug("Lease-fail denied (stale term) for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}

		return failed;
	}

	/// <inheritdoc/>
	public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		// Remove the non-terminal claim so a redelivery can re-admit. Restricted to non-Processed rows so a
		// concurrently-finalized entry is never deleted. No-op if already removed or never claimed.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var sql = $"""
		           DELETE FROM {_options.QualifiedTableName}
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType AND Status != @ProcessedStatus{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { MessageId = messageId, HandlerType = handlerType, ProcessedStatus = (int)InboxStatus.Processed, TenantId = TenantTerm },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		_ = await connection.ExecuteAsync(command).ConfigureAwait(false);

		_logger.LogDebug("Released inbox claim for message {MessageId} and handler {HandlerType}",
			messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartExistsActivity(messageId, handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var sql = $"""
		           SELECT CASE WHEN EXISTS (
		           	SELECT 1 FROM {_options.QualifiedTableName}
		           	WHERE MessageId = @MessageId AND HandlerType = @HandlerType AND Status = @ProcessedStatus{tenantPredicate}
		           ) THEN 1 ELSE 0 END
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { MessageId = messageId, HandlerType = handlerType, ProcessedStatus = (int)InboxStatus.Processed, TenantId = TenantTerm },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		return await connection.QuerySingleAsync<bool>(command).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		var tenantSelectColumn = hasTenantColumn ? ", TenantId" : string.Empty;
		var sql = $"""
		           SELECT MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt,
		                  Status, RecoveryDisposition, LastError, RetryCount, LastAttemptAt, NextAttemptAt, CorrelationId, Source{tenantSelectColumn}
		           FROM {_options.QualifiedTableName}
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { MessageId = messageId, HandlerType = handlerType, TenantId = TenantTerm },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var row = await connection.QuerySingleOrDefaultAsync<InboxEntryRow>(command).ConfigureAwait(false);
		return row != null ? MapRowToEntry(row) : null;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;

		// THE GUARD SITS IN SET, NOT IN WHERE, AND THAT PLACEMENT IS THE WHOLE POINT.
		//
		// Processed is absorbing: the entry must not be demoted to Failed, which would re-admit it to the
		// drain and run its handler again over side effects already committed. A WHERE-side
		// "Status <> @ProcessedStatus" enforces that, but it also makes a refused terminal row and an absent
		// row emit the identical empty result, so the caller cannot tell "already done" from "not there" --
		// the two diagnoses whose next steps are opposite.
		//
		// Guarding the ASSIGNMENT instead leaves the key-only WHERE deciding existence and the CASE deciding
		// the transition, both inside one statement under one row lock. Every right-hand side reads the row
		// as it was before the statement, so the refused branch rewrites each column with its own value and
		// the row is left unchanged -- including RetryCount, which is incremented only on the applied branch,
		// and LeaseExpiresAtUtc, which is cleared only there because a failed entry has no holder. OUTPUT
		// inserted.Status then reports the resulting status: no row at all means absent; a resulting
		// Processed means refused, since nothing on this path ever WRITES Processed; anything else means
		// applied. One statement decides all three, so no classification is read from outside the window it
		// describes.
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = CASE WHEN Status = @ProcessedStatus THEN Status ELSE @FailedStatus END,
		               RecoveryDisposition = CASE WHEN Status = @ProcessedStatus THEN RecoveryDisposition ELSE 0 END,
		           	LastError = CASE WHEN Status = @ProcessedStatus THEN LastError ELSE @LastError END,
		           	RetryCount = CASE WHEN Status = @ProcessedStatus THEN RetryCount ELSE RetryCount + 1 END,
		           	LastAttemptAt = CASE WHEN Status = @ProcessedStatus THEN LastAttemptAt ELSE @LastAttemptAt END,
		               LeaseExpiresAtUtc = CASE WHEN Status = @ProcessedStatus THEN LeaseExpiresAtUtc ELSE NULL END,
		               LeaseToken = CASE WHEN Status = @ProcessedStatus THEN LeaseToken ELSE NULL END
		           OUTPUT inserted.Status
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				FailedStatus = (int)InboxStatus.Failed,
				ProcessedStatus = (int)InboxStatus.Processed,
				LastError = errorMessage,
				LastAttemptAt = DateTimeOffset.UtcNow,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var resultingStatus = await connection.ExecuteScalarAsync<int?>(command).ConfigureAwait(false);

		if (resultingStatus is null)
		{
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (resultingStatus == (int)InboxStatus.Processed)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		_logger.LogWarning("Marked inbox entry as failed for message {MessageId} and handler {HandlerType}: {Error}",
			messageId, handlerType, errorMessage);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		// THE TENANT IS THE CALLER'S, NOT THE AMBIENT ONE. Every other statement in this store binds
		// TenantTerm off the ambient context; this one binds what it was handed. A caller reading the
		// estate-wide drain sees entries from every partition, so a mark that silently re-derived the scope
		// would address a different population than the read that produced the entry, with nothing in
		// either signature to say so. KeyedTenantPartition has no "ambient" inhabitant, so this statement
		// cannot be reached without a partition having been named.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;

		// THE GUARD SITS IN SET, NOT IN WHERE, AND THAT PLACEMENT IS THE WHOLE POINT.
		//
		// Processed is absorbing: the entry must not be demoted to Failed, which would re-admit it to the
		// drain and run its handler again over side effects already committed. A WHERE-side
		// "Status <> @ProcessedStatus" enforces that, but it also makes a refused terminal row and an absent
		// row emit the identical empty result, so the caller cannot tell "already done" from "not there" --
		// the two diagnoses whose next steps are opposite.
		//
		// Guarding the ASSIGNMENT instead leaves the key-only WHERE deciding existence and the CASE deciding
		// the transition, both inside one statement under one row lock. Every right-hand side reads the row
		// as it was before the statement, so the refused branch rewrites each column with its own value and
		// the row is left unchanged -- including LeaseExpiresAtUtc, which is cleared only on the applied
		// branch because a failed entry has no holder. OUTPUT inserted.Status then reports the resulting
		// status: no row at all means absent; a resulting Processed means refused, since nothing on this
		// path ever WRITES Processed; anything else means applied. One statement decides all three, so no
		// classification is read from outside the window it describes.
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = CASE WHEN Status = @ProcessedStatus THEN Status ELSE @FailedStatus END,
		               RecoveryDisposition = CASE WHEN Status = @ProcessedStatus THEN RecoveryDisposition ELSE 0 END,
		           	LastError = CASE WHEN Status = @ProcessedStatus THEN LastError ELSE @LastError END,
		           	RetryCount = CASE WHEN Status = @ProcessedStatus THEN RetryCount ELSE @RetryCount END,
		           	LastAttemptAt = CASE WHEN Status = @ProcessedStatus THEN LastAttemptAt ELSE @LastAttemptAt END,
		               LeaseExpiresAtUtc = CASE WHEN Status = @ProcessedStatus THEN LeaseExpiresAtUtc ELSE NULL END,
		               LeaseToken = CASE WHEN Status = @ProcessedStatus THEN LeaseToken ELSE NULL END
		           OUTPUT inserted.Status
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				FailedStatus = (int)InboxStatus.Failed,
				ProcessedStatus = (int)InboxStatus.Processed,
				LastError = errorMessage,
				RetryCount = retryCount,
				LastAttemptAt = DateTimeOffset.UtcNow,
				TenantId = tenant.TenantId
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var resultingStatus = await connection.ExecuteScalarAsync<int?>(command).ConfigureAwait(false);

		if (resultingStatus is null)
		{
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (resultingStatus == (int)InboxStatus.Processed)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		_logger.LogWarning("Marked inbox entry as failed for message {MessageId} and handler {HandlerType}: {Error}",
			messageId, handlerType, errorMessage);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedWithBackoffAsync(
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		DateTimeOffset nextAttemptAt,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		// Set RetryCount EXACTLY (the processor passes the consumed attempt count it used to compute
		// nextAttemptAt) and persist the backoff schedule, so the re-admission claim (GetAllTenantsFailedEntriesAsync)
		// excludes this entry until nextAttemptAt has elapsed -- the inbox half of the retry-backoff contract,
		// mirroring SqlServerOutboxStore.MarkFailedWithBackoffAsync.
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantPredicate = hasTenantColumn ? " AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)" : string.Empty;
		// Processed is absorbing, as on the two MarkFailedAsync overloads above, and the guard sits in SET for
		// the same reason: a WHERE-side refusal is indistinguishable from an absent entry, and the two have
		// opposite diagnoses. On the refused branch every column is rewritten with its own value -- including
		// NextAttemptAt, so a completed entry is never given a retry schedule -- and OUTPUT inserted.Status
		// classifies all three outcomes from inside the statement that performed the write.
		var sql = $"""
		           UPDATE {_options.QualifiedTableName}
		           SET Status = CASE WHEN Status = @ProcessedStatus THEN Status ELSE @FailedStatus END,
		               RecoveryDisposition = CASE WHEN Status = @ProcessedStatus THEN RecoveryDisposition ELSE 0 END,
		           	LastError = CASE WHEN Status = @ProcessedStatus THEN LastError ELSE @LastError END,
		           	RetryCount = CASE WHEN Status = @ProcessedStatus THEN RetryCount ELSE @RetryCount END,
		           	LastAttemptAt = CASE WHEN Status = @ProcessedStatus THEN LastAttemptAt ELSE @LastAttemptAt END,
		           	NextAttemptAt = CASE WHEN Status = @ProcessedStatus THEN NextAttemptAt ELSE @NextAttemptAt END
		           OUTPUT inserted.Status
		           WHERE MessageId = @MessageId AND HandlerType = @HandlerType{tenantPredicate}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				MessageId = messageId,
				HandlerType = handlerType,
				FailedStatus = (int)InboxStatus.Failed,
				ProcessedStatus = (int)InboxStatus.Processed,
				LastError = errorMessage,
				RetryCount = retryCount,
				LastAttemptAt = DateTimeOffset.UtcNow,
				NextAttemptAt = nextAttemptAt,
				TenantId = TenantTerm
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var resultingStatus = await connection.ExecuteScalarAsync<int?>(command).ConfigureAwait(false);

		if (resultingStatus is null)
		{
			return InboxMarkFailedOutcome.EntryNotFound;
		}

		if (resultingStatus == (int)InboxStatus.Processed)
		{
			return InboxMarkFailedOutcome.AlreadyProcessed;
		}

		_logger.LogWarning(
			"Marked inbox entry as failed with backoff for message {MessageId} and handler {HandlerType} (next attempt at {NextAttemptAt:O}): {Error}",
			messageId, handlerType, nextAttemptAt, errorMessage);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantSelectColumn = hasTenantColumn ? ", TenantId" : string.Empty;
		var sql = $"""
		           SELECT TOP (@BatchSize)
		           	MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt,
		               Status, RecoveryDisposition, LastError, RetryCount, LastAttemptAt, NextAttemptAt, CorrelationId, Source{tenantSelectColumn}
		           FROM {_options.QualifiedTableName}
		           WHERE (Status = @FailedStatus
		           		OR (Status = @ProcessingStatus AND LeaseExpiresAtUtc IS NOT NULL AND LeaseExpiresAtUtc < SYSUTCDATETIME()))
		           	AND RetryCount < @MaxRetries
		           	AND (@OlderThan IS NULL OR LastAttemptAt < @OlderThan)
		           	AND (NextAttemptAt IS NULL OR NextAttemptAt <= @Now)
		           ORDER BY RetryCount ASC, LastAttemptAt ASC
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { BatchSize = batchSize, FailedStatus = (int)InboxStatus.Failed, ProcessingStatus = (int)InboxStatus.Processing, MaxRetries = maxRetries, OlderThan = olderThan, Now = DateTimeOffset.UtcNow },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var rows = await connection.QueryAsync<InboxEntryRow>(command).ConfigureAwait(false);
		return rows.Select(MapRowToEntry);
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken)
	{
		var hasTenantColumn = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
		var tenantSelectColumn = hasTenantColumn ? ", TenantId" : string.Empty;
		var sql = $"""
		           SELECT MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt,
		                  Status, RecoveryDisposition, LastError, RetryCount, LastAttemptAt, NextAttemptAt, CorrelationId, Source{tenantSelectColumn}
		           FROM {_options.QualifiedTableName}
		           ORDER BY ReceivedAt DESC
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var rows = await connection.QueryAsync<InboxEntryRow>(command).ConfigureAwait(false);
		return rows.Select(MapRowToEntry);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		var sql = $"""
		           SELECT
		           	COUNT(*) AS TotalEntries,
		           	SUM(CASE WHEN Status = @ProcessedStatus THEN 1 ELSE 0 END) AS ProcessedEntries,
		           	SUM(CASE WHEN Status = @FailedStatus THEN 1 ELSE 0 END) AS FailedEntries,
		           	SUM(CASE WHEN Status = @ReceivedStatus OR Status = @ProcessingStatus THEN 1 ELSE 0 END) AS PendingEntries
		           FROM {_options.QualifiedTableName}
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new
			{
				ProcessedStatus = (int)InboxStatus.Processed,
				FailedStatus = (int)InboxStatus.Failed,
				ReceivedStatus = (int)InboxStatus.Received,
				ProcessingStatus = (int)InboxStatus.Processing
			},
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		return await connection.QuerySingleAsync<InboxStatistics>(command).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartCleanupActivity();

		var sql = $"""
		           DELETE FROM {_options.QualifiedTableName}
		           WHERE Status = @ProcessedStatus AND ProcessedAt < @CutoffDate
		           """;

		await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

		var command = new CommandDefinition(
			sql,
			new { ProcessedStatus = (int)InboxStatus.Processed, CutoffDate = olderThan },
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var deleted = await connection.ExecuteAsync(command).ConfigureAwait(false);
		_logger.LogInformation("Cleaned up {Count} processed inbox entries older than {CutoffDate}", deleted, olderThan);

		return deleted;
	}

	private static Func<SqlConnection> CreateConnectionFactory(SqlServerInboxOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		var connectionString = options.ConnectionString;
		return () => new SqlConnection(connectionString);
	}

	#region Private Methods

	private static string SerializeMetadata(IDictionary<string, object> metadata) => SqlServerInboxMetadataJson.Serialize(metadata);

	private InboxEntry MapRowToEntry(InboxEntryRow row)
	{
		return new InboxEntry
		{
			MessageId = row.MessageId,
			HandlerType = row.HandlerType,
			MessageType = row.MessageType,
			Payload = row.Payload,
			Metadata = SqlServerInboxMetadataJson.Deserialize(row.Metadata),
			ReceivedAt = row.ReceivedAt,
			ProcessedAt = row.ProcessedAt,
			Status = (InboxStatus)row.Status,
			RecoveryDisposition = (InboxRecoveryDisposition)row.RecoveryDisposition,
			LastError = row.LastError,
			RetryCount = row.RetryCount,
			LastAttemptAt = row.LastAttemptAt,
			NextAttemptAt = row.NextAttemptAt,
			CorrelationId = row.CorrelationId,
			TenantId = row.TenantId,
			Source = row.Source
		};
	}

	#endregion Private Methods

	#region Row Types

	private sealed class InboxEntryRow
	{
		public string MessageId { get; set; } = string.Empty;
		public string HandlerType { get; set; } = string.Empty;
		public string MessageType { get; set; } = string.Empty;
		public byte[] Payload { get; set; } = [];
		public string? Metadata { get; set; }
		public DateTimeOffset ReceivedAt { get; set; }
		public DateTimeOffset? ProcessedAt { get; set; }
		public int Status { get; set; }
		public int RecoveryDisposition { get; set; }
		public string? LastError { get; set; }
		public int RetryCount { get; set; }
		public DateTimeOffset? LastAttemptAt { get; set; }
		public DateTimeOffset? NextAttemptAt { get; set; }
		public string? CorrelationId { get; set; }
		public string? TenantId { get; set; }
		public string? Source { get; set; }
	}

	/// <summary>Row shape for the <see cref="TryAcquireLeaseAsync"/> MERGE ... OUTPUT.</summary>
	private sealed class LeaseAcquireRow
	{
		public string Action { get; set; } = string.Empty;
		public string Token { get; set; } = string.Empty;
		public int RetryCount { get; set; }
	}

	#endregion Row Types
}
