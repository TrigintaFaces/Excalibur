// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch;

/// <summary>
/// Configures schema evolution and migration settings.
/// </summary>
public sealed class SchemaEvolutionOptions
{
	/// <summary>
	/// Gets a value indicating whether schema evolution tracking is enabled.
	/// </summary>
	/// <remarks>
	/// Tracking is the schema-history and migration-history indices, not the ability to compare or migrate
	/// schemas. When <see langword="false"/> neither index is created, and a completed migration's result is
	/// not recorded — the migration itself still runs, and <c>CompareSchemaAsync</c>,
	/// <c>PlanMigrationAsync</c>, <c>ExecuteMigrationAsync</c>, <c>DryRunMigrationAsync</c> and
	/// <c>ValidateBackwardsCompatibilityAsync</c> are unaffected. The two operations that exist only to use
	/// those indices, <c>RegisterSchemaVersionAsync</c> and <c>GetSchemaHistoryAsync</c>, throw
	/// <see cref="InvalidOperationException"/> naming this option, because an empty history cannot be told
	/// apart from one in which nothing was ever registered.
	/// </remarks>
	/// <value>
	/// A value indicating whether schema evolution tracking is enabled.
	/// </value>
	public bool Enabled { get; init; } = true;

	/// <summary>
	/// Gets a value indicating whether to validate backwards compatibility.
	/// </summary>
	/// <value>
	/// A value indicating whether to validate backwards compatibility.
	/// </value>
	public bool ValidateBackwardsCompatibility { get; init; } = true;

	/// <summary>
	/// Gets a value indicating whether to allow breaking changes.
	/// </summary>
	/// <value>
	/// A value indicating whether to allow breaking changes.
	/// </value>
	public bool AllowBreakingChanges { get; init; }

	/// <summary>
	/// Gets the default migration strategy.
	/// </summary>
	/// <value>
	/// The default migration strategy.
	/// </value>
	public string DefaultMigrationStrategy { get; init; } = "AliasSwitch";

	/// <summary>
	/// Gets a value indicating whether a migration plan copies the source index before migrating it.
	/// </summary>
	/// <remarks>
	/// When <see langword="true"/>, <c>PlanMigrationAsync</c> puts a backup step first in every plan it
	/// produces. The step reindexes the source index into a sibling index named
	/// <c>{sourceIndex}-backup-{planId}</c>, so the copy costs the storage and the time of a full
	/// reindex, and the backup index is left in place for you to delete. The step is critical: a backup
	/// that Elasticsearch does not accept stops the migration instead of letting it run against a copy
	/// that was never taken. This is a copy under a new index name, not a snapshot repository.
	/// </remarks>
	/// <value>
	/// A value indicating whether a migration plan copies the source index before migrating it.
	/// </value>
	public bool AutoBackup { get; init; } = true;
}
