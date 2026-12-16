// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch.Projections;

/// <summary>
/// Defines types of migration step operations.
/// </summary>
/// <remarks>
/// Every member names an operation the migration handler performs. The numbering is not contiguous:
/// values 3, 4 and 6 were reserved for document transformation, integrity validation and index
/// deletion, none of which was built. They are not members, so a plan cannot ask for them.
/// </remarks>
public enum StepOperationType
{
	/// <summary>
	/// Create a new index.
	/// </summary>
	CreateIndex = 0,

	/// <summary>
	/// Update index mapping.
	/// </summary>
	UpdateMapping = 1,

	/// <summary>
	/// Reindex documents.
	/// </summary>
	Reindex = 2,

	/// <summary>
	/// Switch alias.
	/// </summary>
	SwitchAlias = 5,

	/// <summary>
	/// Create backup.
	/// </summary>
	Backup = 7,
}
