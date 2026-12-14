// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// What the PostgreSQL outbox store requires of its message table: the columns this package's stage, claim,
/// completion, failure and dead-letter statements bind.
/// </summary>
/// <remarks>
/// <para>
/// This list is the start-up check's whole knowledge of the schema. It is deliberately the column names and
/// nothing more: not widths, not nullability, not the indexes.
/// </para>
/// <para>
/// The outbox is where a missing column is quietest, which is why the check is worth a start-up round trip.
/// A column missing from the stage statement fails loudly, inside the caller's transaction. A column missing
/// from the completion statement does not: the message is delivered and its row is never marked, so it is
/// delivered again on the next drain, indefinitely, and nothing downstream reports anything.
/// </para>
/// <para>
/// Only the message table is listed. The dead-letter and fence tables the same script provisions are reached
/// by capabilities a consumer may not have enabled, so requiring them would refuse a deployment that is
/// correct for what it uses.
/// </para>
/// </remarks>
internal static class PostgresOutboxSchema
{
	/// <summary>The shipped script that declares the table.</summary>
	internal const string Script = "scripts/001_CreateOutboxSchema.sql";

	/// <summary>Every column the message table's statements bind.</summary>
	internal static readonly string[] MessageColumns =
	[
		"message_id",
		"message_type",
		"message_metadata",
		"message_body",
		"tenant_id",
		"destination",
		"correlation_id",
		"causation_id",
		"priority",
		"scheduled_at",
		"partition_key",
		"group_key",
		"sequence_number",
		"target_transports",
		"is_multi_transport",
		"occurred_on",
		"attempts",
		"delivery_count",
		"error_message",
		"dispatcher_id",
		"dispatcher_timeout",
		"next_attempt_at",
	];
}
