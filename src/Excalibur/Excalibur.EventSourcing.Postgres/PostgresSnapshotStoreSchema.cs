// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Postgres;

/// <summary>
/// What the PostgreSQL snapshot store requires of its table: the columns its statements bind, read off the
/// read, save and prune statements this package emits.
/// </summary>
/// <remarks>
/// A stale snapshot table is the quieter of the two relational faults in this package and not the smaller
/// one. A snapshot read that fails is recoverable — the aggregate replays its stream — but a snapshot save
/// that fails surfaces on an append the caller believed had already succeeded.
/// </remarks>
internal static class PostgresSnapshotStoreSchema
{
	/// <summary>The shipped script that declares the table.</summary>
	internal const string Script = "scripts/001_CreateSnapshotSchema.sql";

	/// <summary>Every column the snapshot table's read, save and prune statements bind.</summary>
	internal static readonly string[] SnapshotColumns =
	[
		"snapshot_id",
		"aggregate_id",
		"aggregate_type",
		"version",
		"data",
		"metadata",
		"created_at",
		"tenant_id",
	];
}
