// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Outbox.SqlServer;

/// <summary>
/// Configuration options for SQL Server-based outbox message storage.
/// </summary>
public sealed class SqlServerOutboxOptions
{
	/// <summary>
	/// Gets or sets the connection string for the SQL Server database.
	/// </summary>
	[Required]
	public string ConnectionString { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the application name used for connection pool isolation.
	/// </summary>
	/// <remarks>
	/// <para>
	/// When set, this value is applied to the <c>Application Name</c> property of the
	/// connection string. ADO.NET creates separate connection pools for connections with
	/// different <c>Application Name</c> values, providing pool isolation between subsystems.
	/// </para>
	/// <para>
	/// For example, setting this to <c>"Excalibur.Outbox"</c> ensures the outbox uses a
	/// separate pool from the event store (<c>"Excalibur.EventStore"</c>) even when they
	/// share the same server and database.
	/// </para>
	/// </remarks>
	/// <value>The application name for pool isolation. Defaults to "Excalibur.Outbox".</value>
	public string ApplicationName { get; set; } = "Excalibur.Outbox";

	/// <summary>
	/// Gets or sets the processor identifier used for lease ownership.
	/// </summary>
	/// <value>The processor ID. Defaults to machine name + process ID.</value>
	public string ProcessorId { get; set; } = $"{Environment.MachineName}:{Environment.ProcessId}";

	/// <summary>
	/// Gets the table and schema naming options for the outbox tables.
	/// </summary>
	public SqlServerOutboxTableOptions Tables { get; } = new();

	/// <summary>
	/// Gets the processing options that control batching, retries, timeouts, and leasing.
	/// </summary>
	public SqlServerOutboxProcessingOptions Processing { get; } = new();
}

/// <summary>
/// Table and schema naming options for the SQL Server outbox tables.
/// </summary>
public sealed class SqlServerOutboxTableOptions
{
	/// <summary>
	/// Gets or sets the schema name for the outbox tables.
	/// </summary>
	/// <value>The schema name. Defaults to "dbo".</value>
	public string SchemaName { get; set; } = "dbo";

	/// <summary>
	/// Gets or sets the name of the database table used for storing outbox messages.
	/// </summary>
	/// <value>The table name for outbox messages. Defaults to "OutboxMessages".</value>
	public string OutboxTableName { get; set; } = "OutboxMessages";

	/// <summary>
	/// Gets or sets the name of the database table used for storing transport delivery records.
	/// </summary>
	/// <value>The table name for transport deliveries. Defaults to "OutboxMessageTransports".</value>
	public string TransportsTableName { get; set; } = "OutboxMessageTransports";

	/// <summary>
	/// Gets or sets the name of the durable leadership-fence control table.
	/// </summary>
	/// <value>
	/// The table name for the fence high-water control rows. Defaults to "OutboxFence". This table holds one
	/// row per outbox table (keyed by the qualified outbox table name) recording the highest leadership
	/// fencing token ever accepted. It is deliberately separate from the message table so routine cleanup —
	/// which deletes sent, token-bearing message rows — never lowers the recorded high-water.
	/// </value>
	public string FenceTableName { get; set; } = "OutboxFence";

	/// <summary>Gets or sets the immutable prepared-submission receipt table name.</summary>
	/// <value>Defaults to OutboxSubmissions. Receipt retention is independent of delivery-row cleanup.</value>
	public string SubmissionReceiptsTableName { get; set; } = "OutboxSubmissions";

	/// <summary>Gets the fully qualified prepared-submission receipt table name.</summary>
	public string QualifiedSubmissionReceiptsTableName => $"[{SchemaName}].[{SubmissionReceiptsTableName}]";

	/// <summary>
	/// Gets the fully qualified outbox table name.
	/// </summary>
	public string QualifiedOutboxTableName => $"[{SchemaName}].[{OutboxTableName}]";

	/// <summary>
	/// Gets the fully qualified leadership-fence control table name.
	/// </summary>
	public string QualifiedFenceTableName => $"[{SchemaName}].[{FenceTableName}]";

	/// <summary>
	/// Gets the fully qualified transports table name.
	/// </summary>
	public string QualifiedTransportsTableName => $"[{SchemaName}].[{TransportsTableName}]";
}

/// <summary>
/// Processing options that control batching, retries, timeouts, and leasing for the SQL Server outbox.
/// </summary>
public sealed class SqlServerOutboxProcessingOptions
{
	/// <summary>
	/// Gets or sets the command timeout in seconds for SQL operations.
	/// </summary>
	/// <value>The command timeout in seconds. Defaults to 30.</value>
	[Range(1, int.MaxValue)]
	public int CommandTimeoutSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets the default batch size for retrieving messages.
	/// </summary>
	/// <value>The default batch size. Defaults to 100.</value>
	[Range(1, int.MaxValue)]
	public int DefaultBatchSize { get; set; } = 100;

	/// <summary>
	/// Gets or sets the maximum number of retry attempts for failed messages.
	/// </summary>
	/// <value>The maximum retry count. Defaults to 3.</value>
	[Range(0, int.MaxValue)]
	public int MaxRetryCount { get; set; } = 3;

	/// <summary>
	/// Gets or sets the delay in minutes between retry attempts.
	/// </summary>
	/// <value>The retry delay in minutes. Defaults to 5.</value>
	[Range(1, int.MaxValue)]
	public int RetryDelayMinutes { get; set; } = 5;

	/// <summary>
	/// Gets or sets whether to use row-level locking for concurrent access.
	/// </summary>
	/// <value>True to enable row-level locking. Defaults to true.</value>
	public bool UseRowLocking { get; set; } = true;

	/// <summary>
	/// Gets or sets the lease timeout in seconds for message processing.
	/// When a processor claims messages, they are leased for this duration.
	/// If the processor fails to complete within this time, the messages
	/// become available for other processors to reclaim.
	/// </summary>
	/// <value>The lease timeout in seconds. Defaults to 120 (2 minutes).</value>
	[Range(10, 3600)]
	public int LeaseTimeoutSeconds { get; set; } = 120;

	/// <summary>
	/// Gets or sets a value indicating whether delivery is held to strict order within a partition key.
	/// </summary>
	/// <remarks>
	/// Off by default. When on, a message carrying a partition key is not claimed while an earlier undelivered
	/// message of the same tenant and key (by sequence number, then creation time) is still in the outbox, so
	/// sequence 2 is never published before sequence 1 even when sequence 1 is leased, backing off or scheduled.
	/// The cost is head-of-line blocking: one message in flight per key, and a key whose head keeps failing
	/// delivers nothing else until that head is sent or dead-lettered. Messages without a partition key are
	/// unaffected.
	/// </remarks>
	/// <value><see langword="true"/> to deliver each partition key strictly in order; defaults to <see langword="false"/>.</value>
	public bool EnforcePartitionOrder { get; set; }

	/// <summary>
	/// Gets or sets the failure-backoff floor F, in seconds: after <c>MarkFailedAsync</c> records a
	/// sub-ceiling failure, the message is not re-claimable by the drain until F has elapsed. This bounds the
	/// retry cadence of the plain (no fine-grained backoff) path so it cannot hot-loop the drain, while the
	/// message remains eventually re-claimable (at-least-once). F is a DEDICATED backoff floor, decoupled
	/// from <see cref="LeaseTimeoutSeconds"/> (the crash-recovery lease window), and MUST exceed the outbox
	/// polling interval (default 5 s) — the default satisfies that for the default polling interval.
	/// </summary>
	/// <value>The failure-backoff floor in seconds. Defaults to 30 (uniform across the outbox family).</value>
	[Range(1, 3600)]
	public int FailureBackoffFloorSeconds { get; set; } = 30;
}
