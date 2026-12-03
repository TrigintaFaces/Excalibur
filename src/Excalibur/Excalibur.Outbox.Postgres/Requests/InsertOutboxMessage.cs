// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Represents a data request to insert a new outbox message into the Postgres database.
/// </summary>
public sealed class InsertOutboxMessage : DataRequest<int>
{
	private readonly string? _notificationChannel;

	/// <summary>
	/// Initializes a new instance of the <see cref="InsertOutboxMessage"/> class.
	/// </summary>
	/// <param name="messageId">The unique identifier of the message.</param>
	/// <param name="messageType">The type of the message.</param>
	/// <param name="messageMetadata">The metadata associated with the message.</param>
	/// <param name="messageBody">The serialized body content of the message as raw bytes (persisted to a <c>bytea</c> column).</param>
	/// <param name="createdAt">The time the message was created; persisted to <c>occurred_on</c> so the caller's created-at survives the stage→reload round-trip (rather than being overwritten with the database server clock).</param>
	/// <param name="tenantId">The tenant identifier the message was produced under, or <see langword="null"/> when no tenant scope applies.</param>
	/// <param name="destination">The delivery destination the message is routed to, or <see langword="null"/> when none was carried.</param>
	/// <param name="correlationId">The correlation identifier for distributed tracing, or <see langword="null"/> when none was carried.</param>
	/// <param name="causationId">The causation identifier linking to the triggering message, or <see langword="null"/> when none was carried.</param>
	/// <param name="priority">The delivery priority (higher values indicate higher priority); <c>0</c> when none was specified.</param>
	/// <param name="scheduledAt">The time before which the message must not be delivered, or <see langword="null"/> when it is deliverable immediately.</param>
	/// <param name="partitionKey">The partition key preserving ordered delivery within a partition, or <see langword="null"/> when none was carried.</param>
	/// <param name="groupKey">The logical grouping key, or <see langword="null"/> when none was carried.</param>
	/// <param name="sequenceNumber">The strictly-increasing per-partition sequence number enforcing ascending in-partition delivery order; <c>0</c> when none was carried.</param>
	/// <param name="targetTransports">The comma-separated set of target transports, or <see langword="null"/> when none was carried.</param>
	/// <param name="isMultiTransport"><see langword="true"/> when the message targets multiple transports; otherwise <see langword="false"/>.</param>
	/// <param name="outboxTableName">The name of the outbox table.</param>
	/// <param name="sqlTimeOutSeconds">The SQL command timeout in seconds.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <remarks>
	/// This framework request binds its fixed primitive input and output schema without runtime emit.
	/// Replacing a known parameter value is observed at execution; custom parameter metadata, templates
	/// and output callbacks are not an extension contract. Custom IDataRequest implementations are unchanged.
	/// </remarks>
	public InsertOutboxMessage(
		string messageId,
		string messageType,
		string messageMetadata,
		byte[] messageBody,
		DateTimeOffset createdAt,
		string? tenantId,
		string? destination,
		string? correlationId,
		string? causationId,
		int priority,
		DateTimeOffset? scheduledAt,
		string? partitionKey,
		string? groupKey,
		long sequenceNumber,
		string? targetTransports,
		bool isMultiTransport,
		string outboxTableName,
		int sqlTimeOutSeconds,
		CancellationToken cancellationToken)
		: this(messageId, messageType, messageMetadata, messageBody, createdAt, tenantId, destination, correlationId,
			causationId, priority, scheduledAt, partitionKey, groupKey, sequenceNumber, targetTransports,
			isMultiTransport, outboxTableName, sqlTimeOutSeconds, notificationChannel: null, cancellationToken)
	{
	}

	/// <summary>
	/// Initializes a new instance that also notifies <paramref name="notificationChannel"/> in the same
	/// statement batch, so the notification is delivered when the staging transaction commits and never when
	/// it rolls back.
	/// </summary>
	internal InsertOutboxMessage(
		string messageId,
		string messageType,
		string messageMetadata,
		byte[] messageBody,
		DateTimeOffset createdAt,
		string? tenantId,
		string? destination,
		string? correlationId,
		string? causationId,
		int priority,
		DateTimeOffset? scheduledAt,
		string? partitionKey,
		string? groupKey,
		long sequenceNumber,
		string? targetTransports,
		bool isMultiTransport,
		string outboxTableName,
		int sqlTimeOutSeconds,
		string? notificationChannel,
		CancellationToken cancellationToken)
	{
		_notificationChannel = notificationChannel;

		// The tenant term is supplied by the caller and stamped into the row below, so the
		// declaration and the INSERT agree. FromStoredValue (not Scoped) is total: it maps null,
		// empty and the reserved sentinel alike onto the untenanted partition, which is this
		// column's contract and keeps an untenanted stage from throwing.
		var tenantPartition = KeyedTenantPartition.FromStoredValue(tenantId);

		// correlation_id/causation_id/priority/scheduled_at plus the routing fields
		// (partition_key/group_key/sequence_number/target_transports/is_multi_transport) are dedicated columns
		// (not folded into the metadata blob) so every consumer-supplied field survives the stage→reload
		// round-trip, matching what SqlServer persists. occurred_on binds the caller's created-at (@CreatedAt),
		// NOT the server clock (NOW()), so created-at aligns with SqlServer, which preserves it. Npgsql binds by
		// name, so parameter order is not load-bearing. is_multi_transport is a native BOOLEAN (Postgres, unlike
		// Oracle, has one).
		var sql = $"""
		   INSERT INTO {outboxTableName} (message_id, message_type, message_metadata, message_body, tenant_id, destination, correlation_id, causation_id, priority, scheduled_at, partition_key, group_key, sequence_number, target_transports, is_multi_transport, occurred_on, attempts, dispatcher_id, dispatcher_timeout)
		           VALUES (@MessageId, @MessageType, @MessageMetadata, @MessageBody, @TenantId, @Destination, @CorrelationId, @CausationId, @Priority, @ScheduledAt, @PartitionKey, @GroupKey, @SequenceNumber, @TargetTransports, @IsMultiTransport, @CreatedAt, 0, NULL, NULL);
		   """;
		if (notificationChannel is not null)
		{
			// The channel is a bound parameter, never interpolated. Postgres delivers the notification on commit
			// and folds identical notifications within one transaction into one.
			sql += "\nSELECT pg_notify(@NotificationChannel, '');";
		}

		var parameters = new DynamicParameters();
		parameters.Add("MessageId", messageId, direction: ParameterDirection.Input);
		parameters.Add("MessageType", messageType, direction: ParameterDirection.Input);
		parameters.Add("MessageMetadata", messageMetadata, direction: ParameterDirection.Input);
		parameters.Add("MessageBody", messageBody, direction: ParameterDirection.Input);
		// Bind the PARTITION's term, never the raw argument. The partition is total -- null, empty and the
		// reserved sentinel all resolve to the untenanted term -- so an untenanted stage binds a concrete
		// value rather than NULL, and the column can be NOT NULL. Binding `tenantId` here instead would
		// reject every untenanted write the moment the column became total, and would let the declared
		// disposition and the value actually stored disagree. One local feeds both, so they cannot.
		parameters.Add("TenantId", tenantPartition.TenantId, direction: ParameterDirection.Input);
		parameters.Add("Destination", destination, direction: ParameterDirection.Input);
		parameters.Add("CorrelationId", correlationId, direction: ParameterDirection.Input);
		parameters.Add("CausationId", causationId, direction: ParameterDirection.Input);
		parameters.Add("Priority", priority, direction: ParameterDirection.Input);
		// Bind scheduled_at AND occurred_on (created-at) with an EXPLICIT timestamptz type. Passing a CLR DateTime
		// (even Kind=Utc) makes Dapper infer DbType.DateTime, which Npgsql maps to timestamp WITHOUT time zone, so
		// a session-timezone conversion shifts the value by the host's local UTC offset on reload.
		// TimestampTzParameter binds the original DateTimeOffset as a true timestamptz, preserving the exact
		// instant across the round-trip.
		parameters.Add("ScheduledAt", new TimestampTzParameter(scheduledAt));
		parameters.Add("PartitionKey", partitionKey, direction: ParameterDirection.Input);
		parameters.Add("GroupKey", groupKey, direction: ParameterDirection.Input);
		parameters.Add("SequenceNumber", sequenceNumber, direction: ParameterDirection.Input);
		parameters.Add("TargetTransports", targetTransports, direction: ParameterDirection.Input);
		parameters.Add("IsMultiTransport", isMultiTransport, direction: ParameterDirection.Input);
		parameters.Add("CreatedAt", new TimestampTzParameter(createdAt));
		if (notificationChannel is not null)
		{
			parameters.Add("NotificationChannel", notificationChannel, direction: ParameterDirection.Input);
		}

		Command = CreateCommand(sql, (DynamicParameters?)parameters, commandTimeout: sqlTimeOutSeconds, cancellationToken: cancellationToken);
		ResolveAsync = async conn => await StaticDbCommand.ExecuteAsync(conn, Command, Bind).ConfigureAwait(false);
	}

	internal Task<int> ExecuteInTransactionAsync(IDbConnection connection, IDbTransaction transaction) =>
		StaticDbCommand.ExecuteAsync(connection,
			new CommandDefinition(Command.CommandText, Command.Parameters, transaction, Command.CommandTimeout,
				Command.CommandType, Command.Flags, Command.CancellationToken), Bind);

	private void Bind(System.Data.Common.DbCommand command)
	{
		StaticDbCommand.AddParameter(command, "MessageId", StaticDbCommand.Input<string>(Parameters, "MessageId"), DbType.String);
		StaticDbCommand.AddParameter(command, "MessageType", StaticDbCommand.Input<string>(Parameters, "MessageType"), DbType.String);
		StaticDbCommand.AddParameter(command, "MessageMetadata", StaticDbCommand.Input<string>(Parameters, "MessageMetadata"), DbType.String);
		StaticDbCommand.AddParameter(command, "MessageBody", StaticDbCommand.RequiredInput<byte[]>(Parameters, "MessageBody"), DbType.Binary);
		StaticDbCommand.AddParameter(command, "TenantId", StaticDbCommand.Input<string>(Parameters, "TenantId"), DbType.String);
		StaticDbCommand.AddNullableStringParameter(command, "Destination", StaticDbCommand.Input<string?>(Parameters, "Destination"));
		StaticDbCommand.AddNullableStringParameter(command, "CorrelationId", StaticDbCommand.Input<string?>(Parameters, "CorrelationId"));
		StaticDbCommand.AddNullableStringParameter(command, "CausationId", StaticDbCommand.Input<string?>(Parameters, "CausationId"));
		StaticDbCommand.AddParameter(command, "Priority", StaticDbCommand.Input<int>(Parameters, "Priority"), DbType.Int32);
		StaticDbCommand.RequiredInput<TimestampTzParameter>(Parameters, "ScheduledAt").AddParameter(command, "ScheduledAt");
		StaticDbCommand.AddNullableStringParameter(command, "PartitionKey", StaticDbCommand.Input<string?>(Parameters, "PartitionKey"));
		StaticDbCommand.AddNullableStringParameter(command, "GroupKey", StaticDbCommand.Input<string?>(Parameters, "GroupKey"));
		StaticDbCommand.AddParameter(command, "SequenceNumber", StaticDbCommand.Input<long>(Parameters, "SequenceNumber"), DbType.Int64);
		StaticDbCommand.AddNullableStringParameter(command, "TargetTransports", StaticDbCommand.Input<string?>(Parameters, "TargetTransports"));
		StaticDbCommand.AddParameter(command, "IsMultiTransport", StaticDbCommand.Input<bool>(Parameters, "IsMultiTransport"), DbType.Boolean);
		StaticDbCommand.RequiredInput<TimestampTzParameter>(Parameters, "CreatedAt").AddParameter(command, "CreatedAt");
		if (_notificationChannel is not null)
		{
			StaticDbCommand.AddParameter(command, "NotificationChannel", _notificationChannel, DbType.String);
		}
	}
}
