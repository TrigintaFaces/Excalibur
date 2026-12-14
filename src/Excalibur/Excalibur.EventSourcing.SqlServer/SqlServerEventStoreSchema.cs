// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.SqlServer;

/// <summary>
/// What the SQL Server event store requires of its table: the columns the table must carry for this
/// package's statements and constraints to hold.
/// </summary>
/// <remarks>
/// <para>
/// This list is the start-up check's whole knowledge of the schema. It is deliberately the column names and
/// nothing more: not widths, not nullability, not collations, not the indexes. A column list is answerable
/// from the catalog in one round trip and names a delta an operator can act on.
/// </para>
/// <para>
/// The four persisted computed columns are listed with the rest. No statement binds them directly, but the
/// stream and identity uniqueness constraints are declared over them, so a table without them cannot carry
/// the optimistic-concurrency guarantee the store depends on — their absence is a correctness fault rather
/// than a missing convenience.
/// </para>
/// <para>
/// The global-position counter table the same script provisions is equally load-bearing on the append path,
/// but it carries two columns that have never changed and its absence is loud: the first append fails naming
/// the object. The fault this check exists for is the quiet one — a table that is present, so nothing
/// complains, and missing a column every statement binds.
/// </para>
/// </remarks>
internal static class SqlServerEventStoreSchema
{
	/// <summary>The shipped script that declares the table.</summary>
	internal const string Script = "scripts/001_CreateEventStoreSchema.sql";

	/// <summary>Every column the event table must carry.</summary>
	internal static readonly string[] EventColumns =
	[
		"Position",
		"EventId",
		"EventIdLength",
		"BatchFirstPosition",
		"BatchEventCount",
		"AppendKind",
		"AggregateId",
		"AggregateIdLength",
		"AggregateType",
		"AggregateTypeLength",
		"EventType",
		"EventData",
		"Metadata",
		"Version",
		"Timestamp",
		"ArchivedAt",
		"TenantId",
		"TenantIdLength",
	];
}
