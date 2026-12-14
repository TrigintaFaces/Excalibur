// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Dapper;

using Excalibur.Data;
using Excalibur.Data.Observability;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Metadata;
using Excalibur.Dispatch.Serialization;
using Excalibur.Inbox.SqlServer;
using Excalibur.Outbox.SqlServer.Requests;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Outbox.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IOutboxStore" /> with per-transport delivery tracking.
/// </summary>
/// <remarks>
/// <para>
/// This implementation provides reliable message storage and delivery tracking for the transactional outbox pattern. It supports both
/// single-transport and multi-transport scenarios.
/// </para>
/// <para>
/// Multi-transport support allows messages to be published to multiple transports (e.g., RabbitMQ and Kafka) with independent delivery
/// tracking for each transport.
/// </para>
/// <para> This class supports two constructor patterns:
/// <list type="bullet">
/// <item>
/// <description> Simple: Options-based for most users </description>
/// </item>
/// <item>
/// <description> Advanced: Connection factory for multi-database, pooling, or IDb integration </description>
/// </item>
/// </list>
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Store class implements multiple ISP sub-interfaces (IMultiTransportOutboxStore, IOutboxStoreAdmin, IOutboxStoreBatch, ITransactionalOutboxWriter) by design.")]
public sealed partial class SqlServerOutboxStore : IOutboxPayloadTransformStore, IMultiTransportOutboxStore, IClaimScopedOutboxStore, IClaimScopedDeadLetterableOutboxStore, IFencedOutboxStore, IFencedClaimScopedOutboxStore, IFencedDeadLetterableOutboxStore, IFencedOutboxStoreDiagnostics, IMultiTransportOutboxStoreAdmin, IOutboxStoreAdmin, IOutboxStoreBatch, IDeadLetterableOutboxStore, IBackoffSchedulableOutboxStore, ITransactionalOutboxWriter, ITenantPartitionedStore, IOutboxClaimLease
{
	/// <inheritdoc />
	TimeSpan IOutboxClaimLease.ClaimLease => TimeSpan.FromSeconds(_options.Processing.LeaseTimeoutSeconds);

	private readonly Func<SqlConnection> _connectionFactory;
	private readonly SqlServerOutboxOptions _options;
	private readonly SqlServerOutboxSchemaProbe _schemaProbe;
	private readonly SqlServerInboxOptions? _inboxOptions;
	private readonly SqlServerInboxSchema? _inboxSchema;
	private readonly ILogger<SqlServerOutboxStore> _logger;
	private readonly IPayloadSerializer? _payloadSerializer;
	private readonly JsonSerializerOptions? _legacyJsonOptions;
	private readonly Func<OutboundMessage, OutboxMessage> _convertMessage;
	private readonly Func<IDictionary<string, object>, string> _serializeMetadata;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class.
	/// </summary>
	/// <param name="options"> The configuration options. </param>
	/// <param name="logger"> The logger instance. </param>
	/// <remarks>
	/// This is the simple constructor for most users. Use the overload that takes a
	/// <see cref="Func{TResult}" /> connection factory together with a <see cref="SqlServerOutboxOptions" />
	/// for advanced scenarios like multi-database setups or custom connection pooling.
	/// </remarks>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		IOptions<SqlServerOutboxOptions> options,
		ILogger<SqlServerOutboxStore> logger)
		: this(options, payloadSerializer: null, inboxOptions: null, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class with inbox options for transactional completion.
	/// </summary>
	/// <param name="options"> The configuration options. </param>
	/// <param name="inboxOptions">
	/// Optional inbox configuration for transactional outbox+inbox completion. When provided and connection strings match, enables
	/// effectively-once processing via <see cref="TryMarkSentAndReceivedAsync" />. Delivery remains at-least-once.
	/// </param>
	/// <param name="logger"> The logger instance. </param>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		IOptions<SqlServerOutboxOptions> options,
		IOptions<SqlServerInboxOptions>? inboxOptions,
		ILogger<SqlServerOutboxStore> logger)
		: this(options, payloadSerializer: null, inboxOptions, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class with pluggable serialization.
	/// </summary>
	/// <param name="options"> The configuration options. </param>
	/// <param name="payloadSerializer">
	/// The payload serializer for message serialization. If null, falls back to System.Text.Json for backward compatibility.
	/// </param>
	/// <param name="inboxOptions">
	/// Optional inbox configuration for transactional outbox+inbox completion. When provided and connection strings match, enables
	/// effectively-once processing via <see cref="TryMarkSentAndReceivedAsync" />. Delivery remains at-least-once.
	/// </param>
	/// <param name="logger"> The logger instance. </param>
	/// <param name="requireInboxTenant">The captured inbox deployment mode.</param>
	/// <remarks>
	/// This is the simple constructor for most users; use the connection-factory overload for advanced scenarios
	/// like multi-database setups or custom connection pooling.
	/// </remarks>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		IOptions<SqlServerOutboxOptions> options,
		IPayloadSerializer? payloadSerializer,
		IOptions<SqlServerInboxOptions>? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		bool requireInboxTenant = false)
		: this(
			CreateConnectionFactory((options ?? throw new ArgumentNullException(nameof(options))).Value),
			options.Value,
			payloadSerializer,
			inboxOptions?.Value,
			logger, requireInboxTenant)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class with a connection factory.
	/// </summary>
	/// <param name="connectionFactory">
	/// A factory function that creates <see cref="SqlConnection" /> instances. The caller is responsible for ensuring the factory returns
	/// properly configured connections.
	/// </param>
	/// <param name="options"> The configuration options (used for table names, timeouts, etc.). </param>
	/// <param name="logger"> The logger instance. </param>
	/// <remarks>
	/// <para> This is the advanced constructor for scenarios that need custom connection management: </para>
	/// <list type="bullet">
	/// <item>
	/// <description> Multi-database setups with marker interfaces (e.g., IDomainDb, IOutboxDb) </description>
	/// </item>
	/// <item>
	/// <description> Custom connection pooling </description>
	/// </item>
	/// <item>
	/// <description> Integration with <see cref="IDb" /> abstraction </description>
	/// </item>
	/// </list>
	/// <para> Example with IDb:
	/// <code>
	///new SqlServerOutboxStore(
	///() =&gt; (SqlConnection)outboxDb.Connection,
	///options,
	///logger);
	/// </code>
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		ILogger<SqlServerOutboxStore> logger)
		: this(connectionFactory, options, payloadSerializer: null, inboxOptions: null, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class with a connection factory and pluggable serialization.
	/// </summary>
	/// <param name="connectionFactory">
	/// A factory function that creates <see cref="SqlConnection" /> instances. The caller is responsible for ensuring the factory returns
	/// properly configured connections.
	/// </param>
	/// <param name="options"> The configuration options (used for table names, timeouts, etc.). </param>
	/// <param name="payloadSerializer">
	/// The payload serializer for message serialization. If null, falls back to System.Text.Json for backward compatibility.
	/// </param>
	/// <param name="logger"> The logger instance. </param>
	/// <remarks>
	/// <para> This is the advanced constructor for scenarios that need custom connection management. </para>
	/// <para>
	/// Tenant isolation is enforced on the write/stage path: each message carries and persists its own
	/// <c>TenantId</c>, and the drain hands that value back so a handler re-establishes the owning partition
	/// before the message is handled. This store reads no ambient tenant context and no read consults one.
	/// The drain and the mark-by-Id path address the globally-unique outbox <c>Id</c>; the statistics read is
	/// an estate-wide operator report that takes no tenant argument and counts the whole table.
	/// </para>
	/// <para>
	/// Retention is the one remaining unscoped path, and it is global for a different reason than the drain:
	/// it matches rows by age rather than by id, so the by-id justification above does not extend to it. It is
	/// an administrative estate-wide sweep, and <see cref="CleanupAllTenantsSentMessagesAsync"/> carries that
	/// scope in its name rather than inheriting an exemption written for a different shape.
	/// </para>
	/// <para> To enable transactional outbox+inbox completion, use the overload that accepts <see cref="SqlServerInboxOptions" />. </para>
	/// </remarks>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		IPayloadSerializer? payloadSerializer,
		ILogger<SqlServerOutboxStore> logger)
		: this(connectionFactory, options, payloadSerializer, inboxOptions: null, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerOutboxStore" /> class with a connection factory, pluggable serialization, and
	/// inbox options for transactional completion.
	/// </summary>
	/// <param name="connectionFactory">
	/// A factory function that creates <see cref="SqlConnection" /> instances. The caller is responsible for ensuring the factory returns
	/// properly configured connections.
	/// </param>
	/// <param name="options"> The configuration options (used for table names, timeouts, etc.). </param>
	/// <param name="payloadSerializer">
	/// The payload serializer for message serialization. If null, falls back to System.Text.Json for backward compatibility.
	/// </param>
	/// <param name="inboxOptions">
	/// Optional inbox configuration for transactional outbox+inbox completion. When provided and connection strings match, enables
	/// effectively-once processing via <see cref="TryMarkSentAndReceivedAsync" />. Delivery remains at-least-once.
	/// </param>
	/// <param name="logger"> The logger instance. </param>
	/// <param name="requireInboxTenant">The captured inbox deployment mode.</param>
	/// <remarks>
	/// <para> This is the advanced constructor for scenarios that need custom connection management: </para>
	/// <list type="bullet">
	/// <item>
	/// <description> Multi-database setups with marker interfaces (e.g., IDomainDb, IOutboxDb) </description>
	/// </item>
	/// <item>
	/// <description> Custom connection pooling </description>
	/// </item>
	/// <item>
	/// <description> Integration with <see cref="IDb" /> abstraction </description>
	/// </item>
	/// </list>
	/// <para> Example with IDb:
	/// <code>
	///new SqlServerOutboxStore(
	///() =&gt; (SqlConnection)outboxDb.Connection,
	///options,
	///payloadSerializer,
	///inboxOptions,
	///logger);
	/// </code>
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Legacy outbox metadata serialization uses reflection. Use an explicit OutboxMetadataSerialization registration overload.")]
	[RequiresDynamicCode("Legacy outbox metadata serialization may require runtime code generation. Use an explicit OutboxMetadataSerialization registration overload.")]
	internal SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		IPayloadSerializer? payloadSerializer,
		SqlServerInboxOptions? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		bool requireInboxTenant = false)
		: this(connectionFactory, options, payloadSerializer, inboxOptions, logger,
			OutboxMessage.FromOutboundMessage, SerializeLegacyMetadata, PrepareLegacyJsonOptions(), requireInboxTenant)
	{
	}

	internal SqlServerOutboxStore(
		IOptions<SqlServerOutboxOptions> options,
		IPayloadSerializer? payloadSerializer,
		IOptions<SqlServerInboxOptions>? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		OutboxMetadataSerialization metadataSerialization,
		bool requireInboxTenant = false)
		: this(CreateConnectionFactory((options ?? throw new ArgumentNullException(nameof(options))).Value),
			options.Value, payloadSerializer, inboxOptions?.Value, logger, metadataSerialization, requireInboxTenant)
	{
	}

	internal SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		IPayloadSerializer? payloadSerializer,
		SqlServerInboxOptions? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		OutboxMetadataSerialization metadataSerialization,
		bool requireInboxTenant = false)
		: this(connectionFactory, options, payloadSerializer, inboxOptions, logger,
			(metadataSerialization ?? throw new ArgumentNullException(nameof(metadataSerialization))).CreateWriter(), requireInboxTenant)
	{
	}

	private SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		IPayloadSerializer? payloadSerializer,
		SqlServerInboxOptions? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		OutboxMetadataWriter writer,
		bool requireInboxTenant)
		: this(connectionFactory, options, payloadSerializer, inboxOptions, logger,
			writer.FromOutboundMessage, writer.Serialize, legacyJsonOptions: null, requireInboxTenant)
	{
	}

	private SqlServerOutboxStore(
		Func<SqlConnection> connectionFactory,
		SqlServerOutboxOptions options,
		IPayloadSerializer? payloadSerializer,
		SqlServerInboxOptions? inboxOptions,
		ILogger<SqlServerOutboxStore> logger,
		Func<OutboundMessage, OutboxMessage> convertMessage,
		Func<IDictionary<string, object>, string> serializeMetadata,
		JsonSerializerOptions? legacyJsonOptions,
		bool requireInboxTenant)
	{
		ArgumentNullException.ThrowIfNull(connectionFactory);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);
		_connectionFactory = connectionFactory;
		_options = options;

		// Built here, from the same connection factory and the same qualified name this store's statements
		// use, so the capability cannot be advertised for a store wired against another table.
		_schemaProbe = new SqlServerOutboxSchemaProbe(
			connectionFactory,
			new OutboxSchemaRequirement(
				options.Tables.QualifiedOutboxTableName,
				SqlServerOutboxSchema.MessageColumns,
				SqlServerOutboxSchema.Script));
		_inboxOptions = inboxOptions is null ? null : new SqlServerInboxOptions
		{
			ConnectionString = inboxOptions.ConnectionString,
			SchemaName = inboxOptions.SchemaName,
			TableName = inboxOptions.TableName,
			CommandTimeoutSeconds = inboxOptions.CommandTimeoutSeconds
		};
		_inboxSchema = _inboxOptions is null ? null : new SqlServerInboxSchema(
			_inboxOptions.QualifiedTableName, _inboxOptions.CommandTimeoutSeconds, requireInboxTenant);
		_payloadSerializer = payloadSerializer;
		_logger = logger;
		_convertMessage = convertMessage;
		_serializeMetadata = serializeMetadata;
		_legacyJsonOptions = legacyJsonOptions;
	}

	[RequiresUnreferencedCode("The legacy JSON path discovers arbitrary consumer metadata.")]
	[RequiresDynamicCode("The legacy JSON path may require runtime code generation.")]
	private static JsonSerializerOptions PrepareLegacyJsonOptions()
	{
		if (!JsonSerializer.IsReflectionEnabledByDefault)
		{
			throw new InvalidOperationException(
				"JSON reflection is disabled. Select the SQL Server outbox registration overload with an explicit OutboxMetadataSerialization configuration.");
		}

		return EventSerializationDefaults.Canonical;
	}

	[RequiresUnreferencedCode("The legacy metadata writer discovers arbitrary consumer metadata.")]
	[RequiresDynamicCode("The legacy metadata writer may require runtime code generation.")]
	private static string SerializeLegacyMetadata(IDictionary<string, object> metadata) =>
		JsonSerializer.Serialize(metadata, PrepareLegacyJsonOptions());

	/// <inheritdoc />
	public async ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		var outboxMessage = _convertMessage(message);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Insert main message
			await InsertMessageAsync(connection, transaction, outboxMessage, cancellationToken).ConfigureAwait(false);

			// Insert transport delivery records if multi-transport
			if (message.IsMultiTransport && message.TransportDeliveries.Count > 0)
			{
				foreach (var delivery in message.TransportDeliveries)
				{
					await InsertTransportDeliveryAsync(connection, transaction, delivery, message.TenantId, cancellationToken).ConfigureAwait(false);
				}
			}

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

			_logger.LogDebug("Staged outbox message {MessageId} of type {MessageType}",
				message.Id, message.MessageType);
		}
		catch (Exception ex) when (TryGetDuplicateKeyViolation(ex, out var duplicateEx))
		{
			result = WriteStoreTelemetry.Results.Conflict;
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.OutboxStore,
				WriteStoreTelemetry.Providers.SqlServer,
				"stage",
				message.Id,
				message.CorrelationId,
				message.CausationId);
			_logger.LogWarning(
				duplicateEx,
				"Duplicate outbox message detected for {MessageId}",
				message.Id);
			throw new InvalidOperationException(
				$"Outbox message '{message.Id}' already exists.",
				ex);
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.OutboxStore,
				WriteStoreTelemetry.Providers.SqlServer,
				"stage",
				message.Id,
				message.CorrelationId,
				message.CausationId);
			_logger.LogError(ex, "Failed to stage outbox message {MessageId}", message.Id);
			throw;
		}
		finally
		{
			RecordOperation("stage", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	[RequiresUnreferencedCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		EnqueueCoreAsync(message, context, transformPayload: null, transformRequested: false, cancellationToken);

	[RequiresUnreferencedCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	ValueTask IOutboxPayloadTransformStore.EnqueueWithPayloadTransformAsync(
		IDispatchMessage message, IMessageContext context,
		Func<ReadOnlyMemory<byte>, string?, CancellationToken, ValueTask<byte[]>> transformPayload,
		CancellationToken cancellationToken) =>
		EnqueueCoreAsync(message, context, transformPayload, transformRequested: true, cancellationToken);

	[RequiresUnreferencedCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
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

		var stopwatch = ValueStopwatch.StartNew();
		var outboundMessage = PrepareEnqueueMessage(message, context);
		if (transformRequested)
		{
			// A configured serializer may own/reuse its returned buffer. The borrowed callback input
			// must remain stable while the callback awaits, independently of that serializer's buffer.
			outboundMessage.Payload = (byte[])outboundMessage.Payload.Clone();
		}

		var result = WriteStoreTelemetry.Results.Success;
		try
		{
			if (transformPayload is not null)
			{
				var transformed = await transformPayload(outboundMessage.Payload, outboundMessage.TenantId, cancellationToken).ConfigureAwait(false)
					?? throw new InvalidOperationException("transformPayload returned a null payload; the message was not enqueued.");
				outboundMessage.Payload = (byte[])transformed.Clone();
				cancellationToken.ThrowIfCancellationRequested();
			}
			await StageMessageAsync(outboundMessage, cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("enqueue", result, stopwatch.Elapsed);
		}
	}

	[RequiresUnreferencedCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Outbox stores serialize the message payload reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	private OutboundMessage PrepareEnqueueMessage(IDispatchMessage message, IMessageContext context)
	{
		// Derive the routing destination from the message context — falling back to the message
		// type name rather than a hardcoded "default", so a consumer's configured destination is persisted
		// and honored on dispatch (identical fix to the Postgres provider).
		var messageTypeName = message.GetType().FullName ?? message.GetType().Name;
		return OutboundMessage.FromContext(
			messageTypeName,
			SerializePayload(message),
			context.ExtractMetadata().GetDestination() ?? messageTypeName,
			context);
	}

	/// <inheritdoc />
	public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken) =>
		GetUnsentMessagesCoreAsync(batchSize, fencingToken: null, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// Leadership fencing is durable: the high-water mark lives in the dedicated <c>OutboxFence</c> control
	/// table, which cleanup never touches, so a superseded leader's stale token is still rejected after a
	/// cleanup has purged the sent, token-bearing rows. The per-message lease independently prevents two
	/// processors from claiming the same row.
	/// </remarks>
	public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, long fencingToken, CancellationToken cancellationToken) =>
		GetUnsentMessagesCoreAsync(batchSize, fencingToken, cancellationToken);

	private async ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesCoreAsync(
		int batchSize,
		long? fencingToken,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			// Scope authority and row acquisition share one owned transaction; returned rows are
			// buffered and committed before any envelope can be handed to delivery code.
			var rows = await ClaimRowsAsync(connection, batchSize, fencingToken, cancellationToken).ConfigureAwait(false);

			var messages = new List<OutboundMessage>();

			foreach (var row in rows)
			{
				var message = MapRowToMessage(row);

				// Load transport deliveries for multi-transport messages
				if (message.IsMultiTransport)
				{
					var deliveries = await GetTransportDeliveriesInternalAsync(connection, message.Id, cancellationToken)
						.ConfigureAwait(false);
					foreach (var delivery in deliveries)
					{
						message.TransportDeliveries.Add(delivery);
					}
				}

				messages.Add(message);
			}

			return messages;
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_unsent", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken)
	{
		// The unfenced member reports by THROWING, and that asymmetry is the contract rather than an
		// oversight: IOutboxStore.MarkSentAsync returns void, so it has nowhere to put an outcome, and a
		// caller on this path presented no token and therefore cannot be a superseded tenure. The refusals
		// reachable here are a missing row and an already-terminal one, both of which this member has always
		// raised. Translating them back from the shared core keeps that behaviour byte-identical.
		var outcome = await MarkSentCoreAsync(messageId, fencingToken: null, cancellationToken).ConfigureAwait(false);
		if (outcome is not OutboxCompletionOutcome.Applied)
		{
			throw new InvalidOperationException(
				outcome is OutboxCompletionOutcome.MessageNotFound
					? $"Message {messageId} not found."
					: $"Message {messageId} was already sent or dead-lettered.");
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Leadership fencing is durable: the high-water mark lives in the dedicated <c>OutboxFence</c> control
	/// table, which cleanup never touches, so a superseded leader's stale token is still refused after a
	/// cleanup has purged the sent, token-bearing rows. The per-message lease independently prevents two
	/// processors from marking the same row.
	/// </remarks>
	public ValueTask<OutboxCompletionOutcome> MarkSentAsync(string messageId, long fencingToken, CancellationToken cancellationToken) =>
		MarkSentCoreAsync(messageId, fencingToken, cancellationToken);

	private async ValueTask<OutboxCompletionOutcome> MarkSentCoreAsync(string messageId, long? fencingToken, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		try
		{
			// Token-only completion deliberately retains its weaker claim contract, but its fence
			// authority and actual state transition still share one real owned transaction.
			var outcome = await CompleteClaimAsync(messageId, null, fencingToken,
				SqlServerClaimTransition.Sent, null, 0, null, cancellationToken).ConfigureAwait(false);

			result = outcome switch
			{
				OutboxCompletionOutcome.Applied => WriteStoreTelemetry.Results.Success,
				OutboxCompletionOutcome.FenceRefused => WriteStoreTelemetry.Results.Conflict,
				_ => WriteStoreTelemetry.Results.NotFound,
			};

			if (outcome is OutboxCompletionOutcome.Applied)
			{
				_logger.LogDebug("Marked message {MessageId} as sent", messageId);
			}

			return outcome;
		}
		catch
		{
			if (result is not (WriteStoreTelemetry.Results.NotFound or WriteStoreTelemetry.Results.Conflict))
			{
				result = WriteStoreTelemetry.Results.Failure;
			}

			throw;
		}
		finally
		{
			RecordOperation("mark_sent", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc/>
	public async Task<long?> GetFencingHighWaterAsync(CancellationToken cancellationToken)
	{
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var request = new Requests.GetOutboxFenceHighWaterRequest(
			_options.Tables.QualifiedFenceTableName,
			_options.Tables.QualifiedOutboxTableName,
			_options.Processing.CommandTimeoutSeconds,
			cancellationToken);

		return await connection.ResolveAsync(request).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task ResetFencingHighWaterAsync(long newHighWater, bool force, CancellationToken cancellationToken)
	{
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var request = new Requests.ResetOutboxFenceHighWaterRequest(
			_options.Tables.QualifiedFenceTableName,
			_options.Tables.QualifiedOutboxTableName,
			newHighWater,
			force,
			_options.Processing.CommandTimeoutSeconds,
			cancellationToken);

		var applied = await connection.ResolveAsync(request).ConfigureAwait(false);
		if (!applied)
		{
			var current = await GetFencingHighWaterAsync(cancellationToken).ConfigureAwait(false);
			throw new InvalidOperationException(
				$"Refusing to lower the fencing high-water mark from {current} to {newHighWater} without " +
				"force: true. Lowering it re-admits a leader whose token is now below the (lowered) " +
				"high-water, which is the split-brain the fence exists to prevent.");
		}
	}

	/// <inheritdoc />
	public async ValueTask MarkBatchSentAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken)
	{
		if (messageIds.Count == 0)
		{
			return;
		}

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var sql = $"""
				UPDATE {_options.Tables.QualifiedOutboxTableName}
				SET Status = 2, SentAt = @SentAt, LastError = NULL, LeasedAt = NULL, LeasedBy = NULL
				WHERE Id IN @Ids AND Status NOT IN (2, 5)
				""";

			var sentAt = DateTimeOffset.UtcNow;
			var batchCommand = new CommandDefinition(sql + SqlServerAffectedRows.Capture, commandTimeout: _options.Processing.CommandTimeoutSeconds,
				cancellationToken: cancellationToken);
			var affected = await StaticDbCommand.ExecuteOutputsAsync(connection, batchCommand, command =>
			{
				SqlServerOutboxIdList.Bind(command, messageIds);
				StaticDbCommand.AddParameter(command, "SentAt", sentAt, DbType.DateTimeOffset);
				SqlServerAffectedRows.Bind(command);
			}, command => SqlServerAffectedRows.Read(command)).ConfigureAwait(false);

			_logger.LogDebug("Batch marked {Count}/{Total} messages as sent", affected, messageIds.Count);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_batch_sent", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask MarkBatchFailedAsync(IReadOnlyList<string> messageIds, string reason, int retryCount, CancellationToken cancellationToken)
	{
		if (messageIds.Count == 0)
		{
			return;
		}

		ArgumentNullException.ThrowIfNull(reason);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			// Composed from the same request the single-message path uses, so this path carries the ownership
			// guard, the not-already-sent guard and the visibility floor it previously lacked. Writing its own
			// statement is what let the three diverge: a batch could mark failed a message a peer held, revert a
			// DELIVERED message to Failed and re-deliver it, and free the lease with no lower bound on the next
			// claim — the retry hot-loop the floor exists to prevent.
			var affected = await connection.ResolveAsync(
					new Requests.MarkBatchFailedRequest(
						_options.Tables.QualifiedOutboxTableName,
						messageIds,
						reason,
						retryCount,
						_options.ProcessorId,
						_options.Processing.FailureBackoffFloorSeconds,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Fewer rows than ids is now an expected outcome rather than an anomaly: the guards deliberately skip
			// messages this processor no longer owns and messages already delivered.
			if (affected < messageIds.Count)
			{
				_logger.LogWarning(
					"Batch marked {Count}/{Total} messages as failed: {Reason}. {Skipped} were skipped because they " +
					"are already delivered or are held by another processor.",
					affected, messageIds.Count, reason, messageIds.Count - affected);
			}
			else
			{
				_logger.LogWarning("Batch marked {Count}/{Total} messages as failed: {Reason}", affected, messageIds.Count, reason);
			}
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_batch_failed", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para> This SQL Server implementation performs atomic transactional completion when:
	/// <list type="bullet">
	/// <item>
	/// <description> Inbox options are configured via constructor </description>
	/// </item>
	/// <item>
	/// <description> Outbox and inbox connection strings match (same database) </description>
	/// </item>
	/// </list>
	/// </para>
	/// <para> When these conditions are met, the method uses a local SQL Server transaction to:
	/// <list type="number">
	/// <item>
	/// <description> Mark the outbox message as sent (UPDATE) </description>
	/// </item>
	/// <item>
	/// <description> Insert the inbox entry for deduplication (INSERT) </description>
	/// </item>
	/// </list>
	/// Both operations succeed or fail together, so a redelivered message is skipped rather than reprocessed (effectively-once processing).
	/// Delivery itself remains at-least-once; handlers must be idempotent.
	/// </para>
	/// </remarks>
	public async ValueTask<bool> TryMarkSentAndReceivedAsync(
		string messageId,
		InboxEntry inboxEntry,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(inboxEntry);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		// Check if same-database transactional completion is possible
		if (!CanUseTransactionalCompletion())
		{
			_logger.LogDebug(
				"Transactional completion not available for message {MessageId}: inbox options not configured or different database",
				messageId);
			RecordOperation("mark_sent_and_received", result, stopwatch.Elapsed);
			return false;
		}

		// Explicit handoff owns the incoming key. Freeze all SQL values before any await.
		ArgumentNullException.ThrowIfNull(inboxEntry.Payload);
		ArgumentNullException.ThrowIfNull(inboxEntry.Metadata);
		var inboxValues = new
				{
					inboxEntry.MessageId,
					inboxEntry.HandlerType,
					inboxEntry.MessageType,
					Payload = inboxEntry.Payload.ToArray(),
					Metadata = SerializeMetadataForInbox(inboxEntry.Metadata),
					inboxEntry.ReceivedAt,
					ProcessedAt = inboxEntry.ProcessedAt ?? DateTimeOffset.UtcNow,
					Status = (int)inboxEntry.Status,
					inboxEntry.RetryCount,
					inboxEntry.CorrelationId,
					inboxEntry.TenantId,
					inboxEntry.Source
				};
		ArgumentException.ThrowIfNullOrWhiteSpace(inboxValues.MessageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(inboxValues.HandlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(inboxValues.MessageType);

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Use ReadCommitted isolation level
		await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
			IsolationLevel.ReadCommitted,
			cancellationToken).ConfigureAwait(false);

		try
		{
			var hasTenantColumn = await _inboxSchema!.EnsureAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
			_inboxSchema.VerifyEntryTenant(hasTenantColumn, inboxValues.TenantId);
			var tenantColumn = hasTenantColumn ? ", TenantId" : string.Empty;
			var tenantValue = hasTenantColumn ? ", @TenantId" : string.Empty;

			// Step 1: Mark outbox message as sent
			var markSentSql = $"""
			                   UPDATE {_options.Tables.QualifiedOutboxTableName}
			                   SET Status = 2, SentAt = @SentAt, LastError = NULL, LeasedAt = NULL, LeasedBy = NULL
			                   WHERE Id = @MessageId
			                   AND Status NOT IN (2, 5)
			                   """;

			var markSentValues = new { MessageId = messageId, SentAt = DateTimeOffset.UtcNow };

			var markSentCommand = new CommandDefinition(
				markSentSql + SqlServerAffectedRows.Capture,
				markSentValues,
				transaction,
				_options.Processing.CommandTimeoutSeconds,
				cancellationToken: cancellationToken);

			var affected = await StaticDbCommand.ExecuteOutputsAsync(connection, markSentCommand, dbCommand =>
			{
				StaticDbCommand.AddParameter(dbCommand, "MessageId", markSentValues.MessageId, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "SentAt", markSentValues.SentAt, DbType.DateTimeOffset);
				SqlServerAffectedRows.Bind(dbCommand);
			}, dbCommand => SqlServerAffectedRows.Read(dbCommand)).ConfigureAwait(false);
			if (affected != 1)
			{
				result = WriteStoreTelemetry.Results.NotFound;
				throw new InvalidOperationException($"Message {messageId} not found, already sent, or dead-lettered.");
			}

			// Step 2: Insert inbox entry for deduplication
			var insertInboxSql = $"""
			                      INSERT INTO {_inboxOptions!.QualifiedTableName}
			                          (MessageId, HandlerType, MessageType, Payload, Metadata, ReceivedAt, ProcessedAt, Status, RecoveryDisposition, RetryCount, CorrelationId, Source{tenantColumn})
			                      VALUES
			                          (@MessageId, @HandlerType, @MessageType, @Payload, @Metadata, @ReceivedAt, @ProcessedAt, @Status, 0, @RetryCount, @CorrelationId, @Source{tenantValue})
			                      """;



			var insertInboxCommand = new CommandDefinition(
				insertInboxSql,
				inboxValues,
				transaction,
				_options.Processing.CommandTimeoutSeconds,
				cancellationToken: cancellationToken);

			_ = await StaticDbCommand.ExecuteAsync(connection, insertInboxCommand, dbCommand =>
			{
				StaticDbCommand.AddParameter(dbCommand, "MessageId", inboxValues.MessageId, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "HandlerType", inboxValues.HandlerType, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "MessageType", inboxValues.MessageType, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "Payload", inboxValues.Payload, DbType.Binary);
				StaticDbCommand.AddParameter(dbCommand, "Metadata", inboxValues.Metadata, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "ReceivedAt", inboxValues.ReceivedAt, DbType.DateTimeOffset);
				StaticDbCommand.AddParameter(dbCommand, "ProcessedAt", inboxValues.ProcessedAt, DbType.DateTimeOffset);
				StaticDbCommand.AddParameter(dbCommand, "Status", inboxValues.Status, DbType.Int32);
				StaticDbCommand.AddParameter(dbCommand, "RetryCount", inboxValues.RetryCount, DbType.Int32);
				StaticDbCommand.AddNullableStringParameter(dbCommand, "CorrelationId", inboxValues.CorrelationId);
				if (hasTenantColumn)
				{
					StaticDbCommand.AddParameter(dbCommand, "TenantId", inboxValues.TenantId!, DbType.String);
				}
				StaticDbCommand.AddNullableStringParameter(dbCommand, "Source", inboxValues.Source);
			}).ConfigureAwait(false);

			// Commit both operations atomically
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

			_logger.LogDebug(
				"Transactional completion succeeded for message {MessageId} with inbox entry for handler {HandlerType}",
				messageId,
				inboxValues.HandlerType);

			return true;
		}
		catch (SqlException ex) when (ex.Number is 2627 or 2601) // Unique constraint violation on inbox
		{
			await TryRollbackCompletionAsync().ConfigureAwait(false);
			result = WriteStoreTelemetry.Results.Conflict;
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.OutboxStore,
				WriteStoreTelemetry.Providers.SqlServer,
				"mark_sent_and_received",
				messageId,
				inboxValues.CorrelationId);
			_logger.LogWarning(
				"Transactional completion failed for message {MessageId}: inbox entry already exists for handler {HandlerType}",
				messageId,
				inboxValues.HandlerType);
			throw new InvalidOperationException(
				$"Inbox entry already exists for message '{messageId}' and handler '{inboxValues.HandlerType}'.", ex);
		}
		catch (Exception ex)
		{
			await TryRollbackCompletionAsync().ConfigureAwait(false);
			if (result != WriteStoreTelemetry.Results.NotFound)
			{
				result = WriteStoreTelemetry.Results.Failure;
			}
			using var scope = WriteStoreTelemetry.BeginLogScope(
				_logger,
				WriteStoreTelemetry.Stores.OutboxStore,
				WriteStoreTelemetry.Providers.SqlServer,
				"mark_sent_and_received",
				messageId,
				inboxValues.CorrelationId);
			_logger.LogError(ex, "Transactional completion failed for message {MessageId}", messageId);
			throw;
		}
		finally
		{
			RecordOperation("mark_sent_and_received", result, stopwatch.Elapsed);
		}

		async Task TryRollbackCompletionAsync()
		{
			// Cleanup owns its own bounded token: caller cancellation must not prevent rollback or
			// replace the original refusal, SQL failure or cancellation with a cleanup exception.
			try
			{
				// SQL command timeouts permit int.MaxValue seconds; timer budgets do not. Cleanup
				// remains finite even when the operation's timeout is very large or unlimited.
				var cleanupSeconds = Math.Clamp(_options.Processing.CommandTimeoutSeconds, 1, 30);
				using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(cleanupSeconds));
				await transaction.RollbackAsync(cleanupCts.Token).ConfigureAwait(false);
			}
			catch (Exception rollbackException)
			{
				_logger.LogWarning(rollbackException,
					"Rollback failed after transactional completion failed for message {MessageId}; preserving the original exception.", messageId);
			}
		}
	}

	/// <inheritdoc />
	public async ValueTask MarkFailedAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(errorMessage);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var rowsAffected = await connection.ResolveAsync(
					new Requests.MarkMessageFailedRequest(
						_options.Tables.QualifiedOutboxTableName,
						messageId,
						errorMessage,
						retryCount,
						_options.ProcessorId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken,
						floorSeconds: _options.Processing.FailureBackoffFloorSeconds))
				.ConfigureAwait(false);

			// See the sibling overload: no rows means this attempt no longer owns the message, or the message
			// was already delivered. Reporting it as a completed transition would hide exactly the case an
			// operator is trying to explain.
			if (rowsAffected == 0)
			{
				await ExplainUnmatchedFailedMarkAsync(connection, messageId, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				_logger.LogWarning("Marked message {MessageId} as failed: {Error}", messageId, errorMessage);
			}
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_failed", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask MarkFailedWithBackoffAsync(
		string messageId,
		string errorMessage,
		int retryCount,
		DateTimeOffset nextAttemptAt,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(errorMessage);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var rowsAffected = await connection.ResolveAsync(
					new Requests.MarkMessageFailedRequest(
						_options.Tables.QualifiedOutboxTableName,
						messageId,
						errorMessage,
						retryCount,
						_options.ProcessorId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken,
						nextAttemptAt,
						// The floor travels with the computed schedule rather than being displaced by it. The
						// backoff calculator yields around a second at the first attempt, so binding the caller's
						// instant alone made this — the path the processor PREFERS whenever the capability is
						// present — ignore a configured floor entirely, and made the capability weaken the very
						// guarantee it exists to strengthen.
						floorSeconds: _options.Processing.FailureBackoffFloorSeconds))
				.ConfigureAwait(false);

			// A zero-row mark is NOT a success. The statement is guarded on ownership and on the message not
			// already being Sent, so no rows means either a peer re-claimed this message or it was delivered
			// while this attempt was in flight. Logging the success line regardless would assert a state
			// transition that did not happen, and this path is precisely where an operator looks to explain
			// a redelivery.
			if (rowsAffected == 0)
			{
				await ExplainUnmatchedFailedMarkAsync(connection, messageId, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				_logger.LogWarning(
					"Marked message {MessageId} as failed with backoff (next attempt at {NextAttemptAt:O}): {Error}",
					messageId, nextAttemptAt, errorMessage);
			}
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_failed_with_backoff", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask<OutboxCompletionOutcome> MarkDeadLetteredAsync(string messageId, string reason, int attemptCount, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentNullException.ThrowIfNull(reason);
		ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var mutation = await connection.ResolveAsync(
					new Requests.MarkMessageDeadLetteredRequest(
						_options.Tables.QualifiedOutboxTableName,
						messageId,
						reason,
						attemptCount,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Zero rows has TWO causes and they need different words. The statement guards on
			// `Status NOT IN (2, 5)` as well as the primary key, so a refusal means either no such row or a
			// row that is already sent or dead-lettered. The batch reports both, because an operator reading
			// this log to explain a redelivery is badly served by being told the row does not exist when it
			// does and someone else finished it.
			if (mutation.UpdatedCount > 0)
			{
				_logger.LogWarning(
					"Marked message {MessageId} as dead-lettered (terminal): {Reason}", messageId, reason);
				return OutboxCompletionOutcome.Applied;
			}

			if (mutation.IsTerminal)
			{
				_logger.LogError(
					"MarkDeadLettered for message {MessageId} was refused because the row is already sent or "
					+ "already dead-lettered. The message was NOT dead-lettered again: {Reason}",
					messageId, reason);
				return OutboxCompletionOutcome.AlreadyTerminal;
			}

			if (!mutation.RowExists)
			{
				_logger.LogError(
					"MarkDeadLettered for message {MessageId} matched no rows because no message with that "
					+ "identifier exists in the outbox. The message was NOT dead-lettered: {Reason}",
					messageId, reason);
				return OutboxCompletionOutcome.MessageNotFound;
			}

			// The row is present, not terminal, and still refused the guarded update. Nothing in this
			// statement can produce that, so report it rather than inventing a classification for it.
			_logger.LogError(
				"MarkDeadLettered for message {MessageId} applied to no rows while the row is present and "
				+ "not terminal. The message was NOT dead-lettered: {Reason}",
				messageId, reason);
			return OutboxCompletionOutcome.Unknown;
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_dead_lettered", result, stopwatch.Elapsed);
		}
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

		// BOTH COMPONENTS ARE VALIDATED. OutboxWriteAuthority is a struct, so its default cannot be
		// intercepted by any constructor and reaches here carrying a zero token -- and a zero token is
		// ACCEPTED by the fence on a scope with no recorded mark, because the MERGE creates that mark from
		// the presented value and it then equals itself. Without this check the only thing refusing a
		// defaulted authority would be the claim term failing for an unrelated reason, which is one guard
		// doing the other's job by accident rather than a guard that holds.
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(authority.FencingToken);
		ArgumentException.ThrowIfNullOrWhiteSpace(authority.ClaimIdentity);

		return await CompleteClaimAsync(messageId, authority.ClaimIdentity, authority.FencingToken,
			SqlServerClaimTransition.Failed, errorMessage, retryCount, nextAttemptAt, cancellationToken).ConfigureAwait(false);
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

		// A zero or negative token is refused before it reaches the statement, for the reason above -- and
		// it matters more here, because on this member an accepted stale token destroys a row rather than
		// leaving a retriable one. A leadership tenure always mints a strictly positive token, so nothing
		// legitimate is rejected.
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fencingToken);

		return await CompleteClaimAsync(messageId, null, fencingToken,
			SqlServerClaimTransition.DeadLettered, reason, attemptCount, null, cancellationToken).ConfigureAwait(false);
	}


	/// <inheritdoc />
	public async ValueTask<IEnumerable<OutboundMessage>> GetAllTenantsFailedMessagesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var rows = await connection.ResolveAsync(
					new Requests.GetFailedMessagesRequest(
						_options.Tables.QualifiedOutboxTableName,
						maxRetries,
						olderThan,
						batchSize,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			return rows.Select(MapRowToMessage);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_failed", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask<IEnumerable<OutboundMessage>> GetAllTenantsScheduledMessagesAsync(
		DateTimeOffset scheduledBefore,
		int batchSize,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			var rows = await connection.ResolveAsync(
					new Requests.GetScheduledMessagesRequest(
						_options.Tables.QualifiedOutboxTableName,
						scheduledBefore,
						batchSize,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			return rows.Select(MapRowToMessage);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_scheduled", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask<int> CleanupAllTenantsSentMessagesAsync(
		DateTimeOffset olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await CleanupExpiredPreparedSubmissionsAsync(connection, transaction, batchSize, cancellationToken).ConfigureAwait(false);

			// Delete transport deliveries first
			_ = await connection.ResolveAsync(
					new Requests.CleanupTransportDeliveriesRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Tables.QualifiedTransportsTableName,
						olderThan,
						batchSize,
						transaction,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Then delete messages
			var deleted = await connection.ResolveAsync(
					new Requests.CleanupSentMessagesRequest(
						_options.Tables.QualifiedOutboxTableName,
						olderThan,
						batchSize,
						transaction,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

			_logger.LogInformation("Cleaned up {Count} sent messages older than {OlderThan}", deleted, olderThan);

			return deleted;
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			throw;
		}
		finally
		{
			RecordOperation("cleanup_sent", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async ValueTask<OutboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			return await connection.ResolveAsync(
					new Requests.GetOutboxStatisticsRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_stats", result, stopwatch.Elapsed);
		}
	}

	private static Func<SqlConnection> CreateConnectionFactory(SqlServerOutboxOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);

		// Apply ApplicationName for connection pool isolation
		var connectionString = options.ConnectionString;
		if (!string.IsNullOrWhiteSpace(options.ApplicationName))
		{
			var builder = new SqlConnectionStringBuilder(connectionString)
			{
				ApplicationName = options.ApplicationName,
			};
			connectionString = builder.ConnectionString;
		}

		return () => new SqlConnection(connectionString);
	}

	private static void RecordOperation(string operation, string result, TimeSpan duration)
	{
		WriteStoreTelemetry.RecordOperation(
			WriteStoreTelemetry.Stores.OutboxStore,
			WriteStoreTelemetry.Providers.SqlServer,
			operation,
			result,
			duration);
	}

	/// <summary>
	/// Determines whether transactional outbox+inbox completion is available.
	/// </summary>
	/// <returns> <see langword="true" /> if inbox options are configured and connection strings match; otherwise, <see langword="false" />. </returns>
	private bool CanUseTransactionalCompletion()
	{
		if (_inboxOptions is null)
		{
			return false;
		}

		// Compare connection strings to detect same-database scenario Use case-insensitive comparison as connection string keys are case-insensitive
		return string.Equals(
			_options.ConnectionString,
			_inboxOptions.ConnectionString,
			StringComparison.OrdinalIgnoreCase);
	}

	private string SerializeMetadataForInbox(IDictionary<string, object> metadata) => _serializeMetadata(metadata);

	#region Per-Transport Methods

	/// <summary>
	/// Marks a specific transport delivery as sent.
	/// </summary>
	/// <param name="messageId"> The message ID. </param>
	/// <param name="transportName"> The transport name. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	public async Task MarkTransportSentAsync(
		string messageId,
		string transportName,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await connection.ResolveAsync(
					new Requests.MarkTransportSentRequest(
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						transportName,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Update aggregate status
			_ = await connection.ResolveAsync(
					new Requests.UpdateAggregateStatusRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			_logger.LogDebug("Marked transport {TransportName} as sent for message {MessageId}", transportName, messageId);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_transport_sent", result, stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Marks a specific transport delivery as failed.
	/// </summary>
	/// <param name="messageId"> The message ID. </param>
	/// <param name="transportName"> The transport name. </param>
	/// <param name="errorMessage"> The error message. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	public async Task MarkTransportFailedAsync(
		string messageId,
		string transportName,
		string errorMessage,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);
		ArgumentNullException.ThrowIfNull(errorMessage);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await connection.ResolveAsync(
					new Requests.MarkTransportFailedRequest(
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						transportName,
						errorMessage,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Update aggregate status
			_ = await connection.ResolveAsync(
					new Requests.UpdateAggregateStatusRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			_logger.LogWarning("Marked transport {TransportName} as failed for message {MessageId}: {Error}",
				transportName, messageId, errorMessage);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_transport_failed", result, stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Gets pending transport deliveries for a specific transport.
	/// </summary>
	/// <param name="transportName"> The transport name. </param>
	/// <param name="batchSize"> Maximum number of deliveries to retrieve. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> Collection of pending transport deliveries with their parent messages. </returns>
	public async Task<IEnumerable<(OutboundMessage Message, OutboundMessageTransport Transport)>> GetPendingTransportDeliveriesAsync(
		string transportName,
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		var sql = $"""
		           SELECT TOP (@BatchSize)
		           	m.Id, m.MessageType, m.Payload, m.Headers, m.Destination, m.CreatedAt, m.ScheduledAt, m.SentAt,
		           	m.Status, m.RetryCount, m.LastError, m.LastAttemptAt, m.CorrelationId, m.CausationId,
		           	m.TenantId, m.Priority, m.TargetTransports, m.IsMultiTransport,
		           	m.PartitionKey, m.GroupKey, m.SequenceNumber,
		           	t.Id AS TransportId, t.MessageId, t.TransportName, t.Destination AS TransportDestination,
		           	t.Status AS TransportStatus, t.CreatedAt AS TransportCreatedAt, t.AttemptedAt, t.SentAt AS TransportSentAt,
		           	t.RetryCount AS TransportRetryCount, t.LastError AS TransportLastError, t.TransportMetadata
		           FROM {_options.Tables.QualifiedOutboxTableName} m
		           INNER JOIN {_options.Tables.QualifiedTransportsTableName} t ON m.Id = t.MessageId
		           WHERE t.TransportName = @TransportName
		           	AND t.Status IN (0, 3) -- Pending, Failed
		           	AND t.RetryCount < @MaxRetries
		           ORDER BY m.PartitionKey, m.SequenceNumber ASC, m.Priority DESC, m.CreatedAt ASC
		           """;

		await using var connection = _connectionFactory();

		var command = new CommandDefinition(
			sql,
			new Dictionary<string, object?> { ["TransportName"] = transportName, ["BatchSize"] = batchSize, ["MaxRetries"] = _options.Processing.MaxRetryCount },
			commandTimeout: _options.Processing.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		try
		{
			var results = new List<(OutboundMessage, OutboundMessageTransport)>();

			var rows = await StaticDbCommand.QueryAsync(connection, command, dbCommand =>
			{
				var values = (Dictionary<string, object?>)command.Parameters!;
				StaticDbCommand.AddParameter(dbCommand, "TransportName", values["TransportName"], DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "BatchSize", values["BatchSize"], DbType.Int32);
				StaticDbCommand.AddParameter(dbCommand, "MaxRetries", values["MaxRetries"], DbType.Int32);
			}, ReadJoinedTransportRows).ConfigureAwait(false);

			foreach (var (messageRow, transportRow) in rows)
			{
				var message = MapRowToMessage(messageRow);
				var transport = MapRowToTransport(transportRow);
				results.Add((message, transport));
			}

			return results;
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_pending_transports", result, stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Stages a message with multiple transport delivery records atomically.
	/// </summary>
	/// <param name="message"> The outbound message to stage. </param>
	/// <param name="transports"> The transport delivery records to create. </param>
	/// <param name="cancellationToken"> Token to monitor for cancellation requests. </param>
	public async Task StageMessageWithTransportsAsync(
		OutboundMessage message,
		IEnumerable<OutboundMessageTransport> transports,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(transports);
		var outboxMessage = _convertMessage(message);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var transportsList = transports.ToList();
		await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await InsertMessageAsync(connection, transaction, outboxMessage, cancellationToken).ConfigureAwait(false);

			foreach (var transport in transportsList)
			{
				await InsertTransportDeliveryAsync(connection, transaction, transport, message.TenantId, cancellationToken).ConfigureAwait(false);
			}

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

			_logger.LogDebug("Staged message {MessageId} with {TransportCount} transports", message.Id, transportsList.Count);
		}
		catch (Exception ex) when (TryGetDuplicateKeyViolation(ex, out var duplicateEx))
		{
			result = WriteStoreTelemetry.Results.Conflict;
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			_logger.LogWarning(duplicateEx, "Duplicate outbox message detected for {MessageId}", message.Id);
			throw new InvalidOperationException($"Outbox message '{message.Id}' already exists.", ex);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			throw;
		}
		finally
		{
			RecordOperation("stage_with_transports", result, stopwatch.Elapsed);
		}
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

		if (transaction is not SqlTransaction sqlTransaction)
		{
			throw new ArgumentException(
				$"Expected SqlTransaction but received {transaction.GetType().Name}. " +
				"The SQL Server outbox store requires a SqlTransaction for transactional staging.",
				nameof(transaction));
		}

		var connection = sqlTransaction.Connection
			?? throw new InvalidOperationException("The transaction's connection is null or has been disposed.");
		var outboxMessage = _convertMessage(message);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		try
		{
			await InsertMessageAsync(connection, sqlTransaction, outboxMessage, cancellationToken).ConfigureAwait(false);

			if (message.IsMultiTransport && message.TransportDeliveries.Count > 0)
			{
				foreach (var delivery in message.TransportDeliveries)
				{
					await InsertTransportDeliveryAsync(connection, sqlTransaction, delivery, message.TenantId, cancellationToken).ConfigureAwait(false);
				}
			}

			_logger.LogDebug("Staged outbox message {MessageId} within external transaction", message.Id);
		}
		catch (Exception ex) when (TryGetDuplicateKeyViolation(ex, out var duplicateEx))
		{
			result = WriteStoreTelemetry.Results.Conflict;
			_logger.LogWarning(duplicateEx, "Duplicate outbox message detected for {MessageId}", message.Id);
			throw new InvalidOperationException($"Outbox message '{message.Id}' already exists.", ex);
		}
		catch (Exception ex)
		{
			result = WriteStoreTelemetry.Results.Failure;
			_logger.LogError(ex, "Failed to stage outbox message {MessageId} within external transaction", message.Id);
			throw;
		}
		finally
		{
			RecordOperation("stage_transactional", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// This read IS confined to <paramref name="tenantId"/>. The tenant is bound as an explicit SQL
	/// predicate, evaluated by the server, never inferred from ambient state -- this store reads no ambient
	/// tenant context, so <paramref name="tenantId"/> is trusted as supplied rather than checked against
	/// anything: it is a confinement the caller opts into, not an authorization boundary this store
	/// enforces. A caller supplying another tenant's <paramref name="messageId"/> matches zero rows.
	/// The estate-wide read the delivery drain needs is a separate, explicitly named operation on
	/// <see cref="IMultiTransportOutboxStoreAdmin"/>, not reachable through this method.
	/// </remarks>
	public async Task<IEnumerable<OutboundMessageTransport>> GetTransportDeliveriesAsync(
		string messageId,
		string? tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			return await connection.ResolveAsync(
					new Requests.GetTenantScopedTransportDeliveriesRequest(
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						KeyedTenantPartition.FromStoredValue(tenantId),
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_transports", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// This read is <strong>not confined to a tenant</strong>. It selects the delivery rows belonging to the
	/// message named by <paramref name="messageId"/>, whichever tenant owns that message. The delivery drain
	/// is cross-tenant by design and this read backs its per-transport decisions, so confining it to an
	/// ambient tenant would return nothing for every tenanted message and stall multi-transport delivery.
	/// Reserved for the drain and other estate-wide operator paths; a tenant-facing consumer read is
	/// <see cref="GetTransportDeliveriesAsync(string, string?, CancellationToken)"/>.
	/// </remarks>
	public async Task<IEnumerable<OutboundMessageTransport>> GetAllTenantsTransportDeliveriesAsync(
		string messageId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			return await GetTransportDeliveriesInternalAsync(connection, messageId, cancellationToken)
				.ConfigureAwait(false);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_transports_all_tenants", result, stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Marks a specific transport delivery as skipped.
	/// </summary>
	/// <param name="messageId"> The message ID. </param>
	/// <param name="transportName"> The transport name. </param>
	/// <param name="reason"> Optional reason for skipping. </param>
	/// <param name="cancellationToken"> Token to monitor for cancellation requests. </param>
	public async Task MarkTransportSkippedAsync(
		string messageId,
		string transportName,
		string? reason,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await connection.ResolveAsync(
					new Requests.MarkTransportSkippedRequest(
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						transportName,
						reason,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			// Update aggregate status
			_ = await connection.ResolveAsync(
					new Requests.UpdateAggregateStatusRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			_logger.LogDebug("Marked transport {TransportName} as skipped for message {MessageId}: {Reason}",
				transportName, messageId, reason ?? "No reason provided");
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("mark_transport_skipped", result, stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Gets failed transport deliveries that are eligible for retry.
	/// </summary>
	/// <param name="transportName"> The transport name to query. </param>
	/// <param name="maxRetries"> Maximum number of retry attempts to consider. </param>
	/// <param name="olderThan"> Only return deliveries that failed before this timestamp. </param>
	/// <param name="batchSize"> Maximum number of deliveries to retrieve. </param>
	/// <param name="cancellationToken"> Token to monitor for cancellation requests. </param>
	/// <returns> Collection of failed transport deliveries eligible for retry. </returns>
	public async Task<IEnumerable<(OutboundMessage Message, OutboundMessageTransport Transport)>> GetFailedTransportDeliveriesAsync(
		string transportName,
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(transportName);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		var sql = $"""
		           SELECT TOP (@BatchSize)
		           	m.Id, m.MessageType, m.Payload, m.Headers, m.Destination, m.CreatedAt, m.ScheduledAt, m.SentAt,
		           	m.Status, m.RetryCount, m.LastError, m.LastAttemptAt, m.CorrelationId, m.CausationId,
		           	m.TenantId, m.Priority, m.TargetTransports, m.IsMultiTransport,
		           	m.PartitionKey, m.GroupKey, m.SequenceNumber,
		           	t.Id AS TransportId, t.MessageId, t.TransportName, t.Destination AS TransportDestination,
		           	t.Status AS TransportStatus, t.CreatedAt AS TransportCreatedAt, t.AttemptedAt, t.SentAt AS TransportSentAt,
		           	t.RetryCount AS TransportRetryCount, t.LastError AS TransportLastError, t.TransportMetadata
		           FROM {_options.Tables.QualifiedOutboxTableName} m
		           INNER JOIN {_options.Tables.QualifiedTransportsTableName} t ON m.Id = t.MessageId
		           WHERE t.TransportName = @TransportName
		           	AND t.Status = 3 -- Failed
		           	AND t.RetryCount < @MaxRetries
		           	AND (@OlderThan IS NULL OR t.AttemptedAt < @OlderThan)
		           ORDER BY t.RetryCount ASC, t.AttemptedAt ASC
		           """;

		await using var connection = _connectionFactory();

		var command = new CommandDefinition(
			sql,
			new Dictionary<string, object?> { ["TransportName"] = transportName, ["MaxRetries"] = maxRetries, ["OlderThan"] = olderThan, ["BatchSize"] = batchSize },
			commandTimeout: _options.Processing.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		try
		{
			var results = new List<(OutboundMessage, OutboundMessageTransport)>();

			var rows = await StaticDbCommand.QueryAsync(connection, command, dbCommand =>
			{
				var values = (Dictionary<string, object?>)command.Parameters!;
				StaticDbCommand.AddParameter(dbCommand, "TransportName", values["TransportName"], DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "BatchSize", values["BatchSize"], DbType.Int32);
				StaticDbCommand.AddParameter(dbCommand, "MaxRetries", values["MaxRetries"], DbType.Int32);
				StaticDbCommand.AddParameter(dbCommand, "OlderThan", values["OlderThan"], DbType.DateTimeOffset);
			}, ReadJoinedTransportRows).ConfigureAwait(false);

			foreach (var (messageRow, transportRow) in rows)
			{
				var message = MapRowToMessage(messageRow);
				var transport = MapRowToTransport(transportRow);
				results.Add((message, transport));
			}

			return results;
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_failed_transports", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async Task UpdateAggregateStatusAsync(
		string messageId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await connection.ResolveAsync(
					new Requests.UpdateAggregateStatusRequest(
						_options.Tables.QualifiedOutboxTableName,
						_options.Tables.QualifiedTransportsTableName,
						messageId,
						_options.Processing.CommandTimeoutSeconds,
						cancellationToken))
				.ConfigureAwait(false);

			_logger.LogDebug("Updated aggregate status for message {MessageId}", messageId);
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("update_aggregate_status", result, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public async Task<TransportDeliveryStatistics> GetTransportStatisticsAsync(
		string? transportName,
		CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();
		var result = WriteStoreTelemetry.Results.Success;

		var sql = transportName == null
			? $"""
			   SELECT
			   	SUM(CASE WHEN Status = 0 THEN 1 ELSE 0 END) AS PendingCount,
			   	SUM(CASE WHEN Status = 2 THEN 1 ELSE 0 END) AS SentCount,
			   	SUM(CASE WHEN Status = 3 THEN 1 ELSE 0 END) AS FailedCount,
			   	SUM(CASE WHEN Status = 4 THEN 1 ELSE 0 END) AS SkippedCount,
			   	MIN(CASE WHEN Status = 0 THEN CreatedAt END) AS OldestPendingCreatedAt
			   FROM {_options.Tables.QualifiedTransportsTableName}
			   """
			: $"""
			   SELECT
			   	SUM(CASE WHEN Status = 0 THEN 1 ELSE 0 END) AS PendingCount,
			   	SUM(CASE WHEN Status = 2 THEN 1 ELSE 0 END) AS SentCount,
			   	SUM(CASE WHEN Status = 3 THEN 1 ELSE 0 END) AS FailedCount,
			   	SUM(CASE WHEN Status = 4 THEN 1 ELSE 0 END) AS SkippedCount,
			   	MIN(CASE WHEN Status = 0 THEN CreatedAt END) AS OldestPendingCreatedAt
			   FROM {_options.Tables.QualifiedTransportsTableName}
			   WHERE TransportName = @TransportName
			   """;

		await using var connection = _connectionFactory();

		var command = new CommandDefinition(
			sql,
			new { TransportName = transportName },
			commandTimeout: _options.Processing.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		try
		{
			var row = await StaticDbCommand.SingleOrDefaultAsync(connection, command, dbCommand =>
			{
				if (transportName is not null)
				{
					StaticDbCommand.AddParameter(dbCommand, "TransportName", transportName, DbType.String);
				}
			}, static reader => new TransportStatisticsRow
			{
				PendingCount = StaticDbValue.Int32(reader, 0),
				SentCount = StaticDbValue.Int32(reader, 1),
				FailedCount = StaticDbValue.Int32(reader, 2),
				SkippedCount = StaticDbValue.Int32(reader, 3),
				OldestPendingCreatedAt = StaticDbValue.DateTimeOffset(reader, 4),
			}).ConfigureAwait(false);

			return new TransportDeliveryStatistics
			{
				PendingCount = row?.PendingCount ?? 0,
				SentCount = row?.SentCount ?? 0,
				FailedCount = row?.FailedCount ?? 0,
				SkippedCount = row?.SkippedCount ?? 0,
				OldestPendingAge = row?.OldestPendingCreatedAt != null
					? DateTimeOffset.UtcNow - row.OldestPendingCreatedAt
					: null,
				TransportName = transportName
			};
		}
		catch
		{
			result = WriteStoreTelemetry.Results.Failure;
			throw;
		}
		finally
		{
			RecordOperation("get_transport_stats", result, stopwatch.Elapsed);
		}
	}

	#endregion Per-Transport Methods

	#region Private Methods

	/// <summary>
	/// Checks if a byte value is a valid serializer ID (1-254).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Legacy detection heuristic: JSON payloads typically start with '{' (0x7B) or '[' (0x5B), which are in the valid range. However, IDs
	/// 1-4 are reserved for built-in serializers, and IDs 5-199 are framework reserved. Custom IDs are 200-254.
	/// </para>
	/// <para>
	/// Since legacy JSON payloads start with 0x7B (123) or 0x5B (91), and these fall within the framework reserved range (5-199), we need
	/// to check if the ID is actually registered. For simplicity, we only consider bytes 1-4 as definite magic bytes (built-in serializers).
	/// </para>
	/// </remarks>
	private static bool IsValidSerializerId(byte id)
	{
		// Built-in serializer IDs: 1=MemoryPack, 2=SystemTextJson, 3=MessagePack, 4=Protobuf For legacy detection, we only trust the first
		// 4 IDs as definite magic bytes. JSON typically starts with '{' (0x7B=123) or '[' (0x5B=91), which would fall in the framework
		// reserved range and be misidentified without this check.
		return id is (>= 1 and <= 4) or (>= 200 and <= 254);
	}

	private static (Requests.OutboxMessageRow, TransportDeliveryRow) ReadJoinedTransportRows(System.Data.Common.DbDataReader reader) =>
		(Requests.SqlServerOutboxRowReader.Read(reader, includeDispatcher: false), new TransportDeliveryRow
		{
			TransportId = StaticDbValue.String(reader, 21),
			MessageId = StaticDbValue.String(reader, 22) ?? string.Empty,
			TransportName = StaticDbValue.String(reader, 23) ?? string.Empty,
			TransportDestination = StaticDbValue.String(reader, 24),
			TransportStatus = reader.IsDBNull(25) ? null : StaticDbValue.Int32(reader, 25),
			TransportCreatedAt = StaticDbValue.DateTimeOffset(reader, 26),
			AttemptedAt = StaticDbValue.DateTimeOffset(reader, 27),
			TransportSentAt = StaticDbValue.DateTimeOffset(reader, 28),
			TransportRetryCount = reader.IsDBNull(29) ? null : StaticDbValue.Int32(reader, 29),
			TransportLastError = StaticDbValue.String(reader, 30),
			TransportMetadata = StaticDbValue.String(reader, 31),
		});

	private static OutboundMessageTransport MapRowToTransport(TransportDeliveryRow row)
	{
		return new OutboundMessageTransport
		{
			Id = row.Id ?? row.TransportId ?? string.Empty,
			MessageId = row.MessageId,
			TransportName = row.TransportName,
			Destination = row.Destination ?? row.TransportDestination,
			Status = (TransportDeliveryStatus)(row.Status ?? row.TransportStatus ?? 0),
			CreatedAt = row.CreatedAt ?? row.TransportCreatedAt ?? DateTimeOffset.UtcNow,
			AttemptedAt = row.AttemptedAt,
			SentAt = row.SentAt ?? row.TransportSentAt,
			RetryCount = row.RetryCount ?? row.TransportRetryCount ?? 0,
			LastError = row.LastError ?? row.TransportLastError,
			TransportMetadata = row.TransportMetadata
		};
	}

	/// <summary>
	/// Serializes a message payload using the configured serializer or fallback to System.Text.Json.
	/// </summary>
	/// <typeparam name="T"> The message type. </typeparam>
	/// <param name="message"> The message to serialize. </param>
	/// <returns> The serialized payload bytes with magic byte header (if using IPayloadSerializer). </returns>
	[RequiresUnreferencedCode("Payload convenience may use the legacy reflection serializer when no codec is registered.")]
	[RequiresDynamicCode("The legacy payload serializer may require runtime code generation.")]
	private byte[] SerializePayload<T>(T message)
	{
		ArgumentNullException.ThrowIfNull(message);

		if (_payloadSerializer != null)
		{
			// Use the actual runtime type for serialization to support binary serializers (MemoryPack, MessagePack) which require concrete
			// types, not interfaces
			var runtimeType = message.GetType();
			return _payloadSerializer.SerializeObject(message, runtimeType);
		}

		// Fallback to System.Text.Json for backward compatibility
		return JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), _legacyJsonOptions ?? PrepareLegacyJsonOptions());
	}

	/// <summary>
	/// Deserializes a message payload using the configured serializer with legacy detection.
	/// </summary>
	/// <typeparam name="T"> The target message type. </typeparam>
	/// <param name="payload"> The serialized payload bytes. </param>
	/// <returns> The deserialized message. </returns>
	/// <remarks>
	/// <para>
	/// This method supports both new payloads with magic byte headers and legacy payloads without magic bytes. Legacy detection works as follows:
	/// </para>
	/// <list type="bullet">
	/// <item> If the first byte is a valid serializer ID (1-254), use IPayloadSerializer </item>
	/// <item> Otherwise, assume System.Text.Json legacy format (no magic byte) </item>
	/// </list>
	/// </remarks>
	[RequiresUnreferencedCode("Legacy payload detection may require reflection metadata.")]
	[RequiresDynamicCode("The legacy payload serializer may require runtime code generation.")]
	private T DeserializePayload<T>(byte[] payload)
	{
		ArgumentNullException.ThrowIfNull(payload);

		if (payload.Length == 0)
		{
			throw new InvalidOperationException("Cannot deserialize empty payload.");
		}

		if (_payloadSerializer != null)
		{
			// Check if payload has a valid magic byte
			var firstByte = payload[0];
			if (IsValidSerializerId(firstByte))
			{
				return _payloadSerializer.Deserialize<T>(payload);
			}

			// Legacy detection: No valid magic byte, assume System.Text.Json
			_logger.LogDebug(
				"Detected legacy payload without magic byte (first byte: 0x{FirstByte:X2}). " +
				"Using System.Text.Json fallback.",
				firstByte);
		}

		// Fallback to System.Text.Json for legacy payloads
		return JsonSerializer.Deserialize<T>(payload, _legacyJsonOptions ?? PrepareLegacyJsonOptions())
			   ?? throw new InvalidOperationException($"Deserialization returned null for type {typeof(T).Name}.");
	}

	/// <summary>
	/// Determines whether <paramref name="exception"/> represents a SQL Server unique-constraint /
	/// duplicate-key violation (error <c>2627</c> or <c>2601</c>), whether it surfaces directly as a
	/// <see cref="SqlException"/> or is wrapped by the data-request layer — <c>ResolveAsync</c> rethrows
	/// the underlying <see cref="SqlException"/> as the inner exception of an
	/// <c>OperationFailedException</c>. This lets every stage entry point honor the cross-provider
	/// contract of throwing <see cref="InvalidOperationException"/> on a duplicate stage, matching the
	/// in-memory, MongoDB, and PostgreSQL stores.
	/// </summary>
	private static bool TryGetDuplicateKeyViolation(Exception exception, [NotNullWhen(true)] out SqlException? sqlException)
	{
		sqlException = exception as SqlException ?? exception.InnerException as SqlException;
		if (sqlException is { Number: 2627 or 2601 })
		{
			return true;
		}

		sqlException = null;
		return false;
	}

	private async Task InsertMessageAsync(
		SqlConnection connection,
		SqlTransaction transaction,
		OutboxMessage message,
		CancellationToken cancellationToken)
	{
		_ = await connection.ResolveAsync(
				new Requests.InsertOutboxMessageRequest(
					_options.Tables.QualifiedOutboxTableName,
					message,
					transaction,
					_options.Processing.CommandTimeoutSeconds,
					cancellationToken))
			.ConfigureAwait(false);
	}

	private async Task InsertTransportDeliveryAsync(
		SqlConnection connection,
		SqlTransaction transaction,
		OutboundMessageTransport delivery,
		string? tenantId,
		CancellationToken cancellationToken)
	{
		_ = await connection.ResolveAsync(
				new Requests.InsertTransportDeliveryRequest(
					_options.Tables.QualifiedTransportsTableName,
					delivery,
					tenantId,
					transaction,
					_options.Processing.CommandTimeoutSeconds,
					cancellationToken))
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Reports why a mark-failed matched no rows, by reading back the row the statement addressed.
	/// </summary>
	/// <param name="connection">The open connection the mark was issued on.</param>
	/// <param name="messageId">The message the mark addressed.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <remarks>
	/// The statement is guarded on three independent conditions - the row existing, its status not already
	/// being sent, and this processor still holding the lease - so a zero-row result has three distinct causes
	/// and only one of them is routine. Reporting them as one line hid the case that matters: no row with that
	/// identifier exists at all, which means the failure was recorded nowhere and no retry will be scheduled.
	/// </remarks>
	private async Task ExplainUnmatchedFailedMarkAsync(
		SqlConnection connection,
		string messageId,
		CancellationToken cancellationToken)
	{
		// Read back after the fact: this reports the state the row is in now, not necessarily the state that
		// caused the mark to miss. That is enough to separate a missing row - which is a defect - from a lease
		// hand-off, which is routine, and that is the distinction the single warning could not express.
		var statusCommand = new CommandDefinition(
			$"SELECT Status FROM {_options.Tables.QualifiedOutboxTableName} WHERE Id = @MessageId",
			new { MessageId = messageId },
			commandTimeout: _options.Processing.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);
		var status = await StaticDbCommand.SingleOrDefaultAsync(connection, statusCommand,
			command => StaticDbCommand.AddParameter(command, "MessageId", messageId, DbType.String),
			static reader => reader.IsDBNull(0) ? (int?)null : StaticDbValue.Int32(reader, 0)).ConfigureAwait(false);

		if (status is null)
		{
			_logger.LogError(
				"MarkFailed for message {MessageId} matched no rows because no message with that identifier "
				+ "exists in the outbox. The failure was not recorded and no retry will be scheduled.",
				messageId);
		}
		else if (status == (int)OutboxStatus.Sent)
		{
			_logger.LogInformation(
				"MarkFailed for message {MessageId} matched no rows because the message is already delivered. "
				+ "Delivered is terminal and was deliberately left intact; no state change was made.",
				messageId);
		}
		else
		{
			_logger.LogWarning(
				"MarkFailed for message {MessageId} matched no rows because another processor now holds the "
				+ "lease. This attempt no longer owns the message and made no state change.",
				messageId);
		}
	}

	private async Task<IEnumerable<OutboundMessageTransport>> GetTransportDeliveriesInternalAsync(
		SqlConnection connection,
		string messageId,
		CancellationToken cancellationToken)
	{
		return await connection.ResolveAsync(
				new Requests.GetTransportDeliveriesRequest(
					_options.Tables.QualifiedTransportsTableName,
					messageId,
					_options.Processing.CommandTimeoutSeconds,
					cancellationToken))
			.ConfigureAwait(false);
	}

	private OutboundMessage MapRowToMessage(Requests.OutboxMessageRow row)
	{
		var message = new OutboundMessage
		{
			Id = row.Id,
			MessageType = row.MessageType,
			Payload = row.Payload,
			Headers = OutboxHeaderJsonReader.Deserialize(row.Headers),
			Destination = row.Destination,
			CreatedAt = row.CreatedAt,
			ScheduledAt = row.ScheduledAt,
			SentAt = row.SentAt,
			Status = (OutboxStatus)row.Status,
			RetryCount = row.RetryCount,
			DeliveryCount = row.DeliveryCount,
			LastError = row.LastError,
			LastAttemptAt = row.LastAttemptAt,
			CorrelationId = row.CorrelationId,
			CausationId = row.CausationId,
			TenantId = row.TenantId,
			Priority = row.Priority,
			TargetTransports = row.TargetTransports,
			IsMultiTransport = row.IsMultiTransport,
			PartitionKey = row.PartitionKey,
			GroupKey = row.GroupKey,
			SequenceNumber = row.SequenceNumber,
			DispatcherId = row.DispatcherId
		};

		return message;
	}

	#endregion Private Methods

	#region Row Types

	private sealed class TransportDeliveryRow
	{
		// Direct query columns
		public string? Id { get; set; }

		public string MessageId { get; set; } = string.Empty;
		public string TransportName { get; set; } = string.Empty;
		public string? Destination { get; set; }
		public int? Status { get; set; }
		public DateTimeOffset? CreatedAt { get; set; }
		public DateTimeOffset? AttemptedAt { get; set; }
		public DateTimeOffset? SentAt { get; set; }
		public int? RetryCount { get; set; }
		public string? LastError { get; set; }
		public string? TransportMetadata { get; set; }

		// Aliased columns from join query
		public string? TransportId { get; set; }

		public string? TransportDestination { get; set; }
		public int? TransportStatus { get; set; }
		public DateTimeOffset? TransportCreatedAt { get; set; }
		public DateTimeOffset? TransportSentAt { get; set; }
		public int? TransportRetryCount { get; set; }
		public string? TransportLastError { get; set; }
	}

	private sealed class TransportStatisticsRow
	{
		public int PendingCount { get; set; }
		public int SentCount { get; set; }
		public int FailedCount { get; set; }
		public int SkippedCount { get; set; }
		public DateTimeOffset? OldestPendingCreatedAt { get; set; }
	}

	#endregion Row Types
}
