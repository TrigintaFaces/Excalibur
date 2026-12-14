// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.SqlServer;

/// <summary>
/// What the SQL Server snapshot store requires of its table: the columns the table must carry for this
/// package's statements and constraints to hold.
/// </summary>
/// <remarks>
/// <para>
/// A stale snapshot table is the quieter of the two relational faults in this package and not the smaller
/// one. A snapshot read that fails is recoverable — the aggregate replays its stream — but a snapshot save
/// that fails surfaces on an append the caller believed had already succeeded.
/// </para>
/// <para>
/// The persisted computed length columns are listed with the rest. No statement binds them directly, but the
/// table's uniqueness is declared over them, so a table without them cannot hold the guarantee the store
/// depends on.
/// </para>
/// </remarks>
internal static class SqlServerSnapshotStoreSchema
{
	/// <summary>The shipped script that declares the table.</summary>
	internal const string Script = "scripts/002_CreateSnapshotSchema.sql";

	/// <summary>Every column the snapshot table must carry.</summary>
	internal static readonly string[] SnapshotColumns =
	[
		"SnapshotId",
		"AggregateId",
		"AggregateIdLength",
		"AggregateType",
		"AggregateTypeLength",
		"Version",
		"Data",
		"Metadata",
		"CreatedAt",
		"TenantId",
		"TenantIdLength",
	];
}
