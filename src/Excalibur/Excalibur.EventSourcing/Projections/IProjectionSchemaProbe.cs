// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>What a relational projection store's catalog says about its configured table.</summary>
/// <remarks>The numeric values are the contract with each provider's probe query, which returns one of them.</remarks>
internal enum ProjectionTableState
{
	/// <summary>The catalog shows no such table to this connection.</summary>
	TableAbsent = 0,

	/// <summary>The table exists and has no position column.</summary>
	PositionColumnMissing = 1,

	/// <summary>The table exists and carries the position column.</summary>
	Ready = 2,
}

/// <summary>What a start-up report names: the table, the column it must carry, and where its declaration ships.</summary>
/// <param name="Table">The table exactly as the store's statements address it.</param>
/// <param name="Column">The position column.</param>
/// <param name="Declaration">The column's declaration in this provider's dialect.</param>
/// <param name="Script">The shipped script that declares it.</param>
internal sealed record ProjectionSchemaRequirement(string Table, string Column, string Declaration, string Script);

/// <summary>
/// A relational projection store that can read, from the database catalog, whether its configured table
/// carries the position column every one of its statements binds.
/// </summary>
/// <remarks>
/// One catalog query, asked once at host start-up. A failure to ask at all -- the database cannot be
/// reached -- is thrown as the provider's own exception; the caller treats it as undetermined.
/// </remarks>
internal interface IProjectionSchemaProbe
{
	/// <summary>Gets what this store requires of its table.</summary>
	ProjectionSchemaRequirement SchemaRequirement { get; }

	/// <summary>Reads the table's state from the catalog.</summary>
	/// <param name="cancellationToken">A token to observe while awaiting the query.</param>
	/// <returns>The state the catalog reports.</returns>
	ValueTask<ProjectionTableState> ProbeSchemaAsync(CancellationToken cancellationToken);
}

/// <summary>Locates one registered projection store's probe inside a start-up scope.</summary>
/// <param name="resolve">Returns the probe, or <see langword="null"/> when the registered store offers none.</param>
internal sealed class ProjectionSchemaProbeSource(Func<IServiceProvider, IProjectionSchemaProbe?> resolve)
{
	/// <summary>Resolves the probe from <paramref name="services"/>.</summary>
	/// <param name="services">The start-up scope.</param>
	/// <returns>The probe, or <see langword="null"/>.</returns>
	public IProjectionSchemaProbe? Resolve(IServiceProvider services) => resolve(services);
}
