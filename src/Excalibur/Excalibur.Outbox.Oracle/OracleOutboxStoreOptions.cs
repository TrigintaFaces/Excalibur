// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

using DispatchOutboxOptions = Excalibur.Dispatch.Options.Delivery.OutboxDeliveryOptions;

namespace Excalibur.Outbox.Oracle;

/// <summary>
/// Configuration options for Oracle-based outbox message storage.
/// </summary>
public sealed class OracleOutboxStoreOptions : DispatchOutboxOptions
{
	/// <summary>
	/// Gets or sets the schema name for outbox tables.
	/// </summary>
	/// <value>The schema name. Empty (the default) uses the connection's default schema.</value>
	public string SchemaName { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the name of the database table used for storing outbox messages.
	/// </summary>
	/// <value>The table name for outbox messages. Defaults to "OUTBOX".</value>
	[Required]
	public string OutboxTableName { get; set; } = "OUTBOX";

	/// <summary>
	/// Gets or sets the name of the database table used for storing failed outbox messages.
	/// </summary>
	/// <value>The table name for dead letter outbox messages. Defaults to "OUTBOX_DEAD_LETTERS".</value>
	[Required]
	public string DeadLetterTableName { get; set; } = "OUTBOX_DEAD_LETTERS";

	/// <summary>
	/// Gets the fully qualified name for the outbox table.
	/// </summary>
	/// <value>The qualified table name (unquoted; Oracle folds unquoted identifiers to upper case).</value>
	public string QualifiedOutboxTableName =>
			string.IsNullOrWhiteSpace(SchemaName) ? OutboxTableName : $"{SchemaName}.{OutboxTableName}";

	/// <summary>
	/// Gets the fully qualified name for the dead letter table.
	/// </summary>
	/// <value>The qualified table name (unquoted; Oracle folds unquoted identifiers to upper case).</value>
	public string QualifiedDeadLetterTableName =>
			string.IsNullOrWhiteSpace(SchemaName) ? DeadLetterTableName : $"{SchemaName}.{DeadLetterTableName}";

	/// <summary>
	/// Gets or sets the name of the table that holds the leadership-fencing high-water mark.
	/// </summary>
	/// <value>
	/// The fence control-table name. Defaults to "OUTBOX_FENCE". This dedicated single-row-per-scope control
	/// table stores the fencing high-water mark durably, independent of the outbox rows themselves, so the
	/// high-water survives the delete-on-sent drain (unlike a live-row <c>MAX(fencing_token)</c>, which would
	/// reset once the winning rows are deleted).
	/// </value>
	[Required]
	public string FenceTableName { get; set; } = "OUTBOX_FENCE";

	/// <summary>
	/// Gets the fully qualified name for the fence control table.
	/// </summary>
	/// <value>The qualified table name (unquoted; Oracle folds unquoted identifiers to upper case).</value>
	public string QualifiedFenceTableName =>
			string.IsNullOrWhiteSpace(SchemaName) ? FenceTableName : $"{SchemaName}.{FenceTableName}";

	/// <summary>
	/// Gets or sets the timeout duration (in seconds) for message reservation operations.
	/// </summary>
	/// <value>The reservation timeout in seconds for outbox message processing. Defaults to 300 (5 minutes).</value>
	[Range(1, int.MaxValue)]
	public int ReservationTimeout { get; set; } = 300;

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
	/// from <see cref="ReservationTimeout"/> (the reservation window), and MUST exceed the outbox polling
	/// interval (default 5 s) — the default satisfies that for the default polling interval.
	/// </summary>
	/// <value>The failure-backoff floor in seconds. Defaults to 30 (uniform across the outbox family).</value>
	[Range(1, int.MaxValue)]
	public int FailureBackoffFloorSeconds { get; set; } = 30;
}
