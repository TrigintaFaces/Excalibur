// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Postgres;

/// <summary>
/// What the PostgreSQL event store requires of its tables: one column list per table, read off the
/// statements this package emits.
/// </summary>
/// <remarks>
/// <para>
/// These lists are the start-up check's whole knowledge of the schema. They are deliberately the columns the
/// statements <i>bind</i> and nothing more: not widths, not nullability, not the indexes. A column list can
/// be answered from the catalog in one round trip and names an actionable delta; a width mismatch cannot be
/// reported as a remedy an operator would act on, and an index is a performance property rather than a
/// correctness one.
/// </para>
/// <para>
/// The event table is the only one listed. The global-position counter table the same script provisions is
/// equally load-bearing on the append path, but it carries two columns that have never changed, and its
/// absence is loud — the first append fails naming the relation. The fault this check exists for is the
/// quiet one: a table that is present, so nothing complains, and missing a column every statement binds.
/// </para>
/// </remarks>
internal static class PostgresEventStoreSchema
{
	/// <summary>The shipped script that declares the table.</summary>
	internal const string Script = "scripts/002_CreateEventStoreSchema.sql";

	/// <summary>Every column the event table's read, append, erase and archive statements bind.</summary>
	internal static readonly string[] EventColumns =
	[
		"position",
		"batch_first_position",
		"batch_event_count",
		"append_kind",
		"event_id",
		"aggregate_id",
		"aggregate_type",
		"event_type",
		"event_data",
		"metadata",
		"version",
		"timestamp",
		"archived_at",
		"tenant_id",
	];
}
