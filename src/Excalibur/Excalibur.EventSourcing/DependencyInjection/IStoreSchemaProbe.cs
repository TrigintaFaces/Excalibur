// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing;

/// <summary>What a start-up report names: the table, the columns it must carry, and where its DDL ships.</summary>
/// <param name="Store">What the table backs, named as a consumer configures it — "event store", "snapshot store".</param>
/// <param name="Table">The table exactly as the store's statements address it.</param>
/// <param name="Columns">
/// Every column the store's statements bind, in the provider's own spelling. One list per store, read off the
/// statements it emits, so a report names the whole delta rather than the first column that happens to be
/// missed. The list is the provider's — nothing here knows any schema.
/// </param>
/// <param name="Script">The shipped script that declares the table.</param>
internal sealed record StoreSchemaRequirement(
	string Store,
	string Table,
	IReadOnlyList<string> Columns,
	string Script);

/// <summary>What a relational store's catalog says about the table its statements address.</summary>
/// <param name="TableExists">Whether the catalog shows the table to this connection.</param>
/// <param name="MissingColumns">
/// The required columns the catalog does not show on that table. Empty when the table is absent, because an
/// absent table is missing no columns — that is a different finding with a different remedy.
/// </param>
internal sealed record StoreSchemaState(bool TableExists, IReadOnlyList<string> MissingColumns)
{
	/// <summary>The table exists and carries every required column.</summary>
	internal static StoreSchemaState Ready { get; } = new(true, []);

	/// <summary>The catalog shows no such table.</summary>
	internal static StoreSchemaState Absent { get; } = new(false, []);
}

/// <summary>
/// A relational store that can read, from the database catalog, whether the table its statements address
/// exists and carries every column those statements bind.
/// </summary>
/// <remarks>
/// <para>
/// One catalog query, asked once at host start-up, on a cold path. This capability adds no per-append and no
/// per-message cost, and none would be acceptable: a schema is a deployment fact settled once, not a property
/// to re-establish on the path of every write.
/// </para>
/// <para>
/// A failure to ask at all — the database cannot be reached, the catalog cannot be read — is thrown as the
/// provider's own exception. The caller treats that as undetermined rather than as a verdict, because an
/// unreachable database says nothing about the schema.
/// </para>
/// <para>
/// Resolved from the store through <see cref="IServiceProvider.GetService"/>, so a decorator that forwards
/// capabilities is probed, and a store that cannot verify its own schema answers <see langword="null"/> —
/// which is the truthful answer rather than a silent success.
/// </para>
/// </remarks>
internal interface IStoreSchemaProbe
{
	/// <summary>Gets what this store requires of its table.</summary>
	StoreSchemaRequirement SchemaRequirement { get; }

	/// <summary>Reads the table's state from the catalog.</summary>
	/// <param name="cancellationToken">A token to observe while awaiting the query.</param>
	/// <returns>The state the catalog reports.</returns>
	ValueTask<StoreSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken);
}

/// <summary>Locates one registered store's schema probe at start-up.</summary>
/// <param name="resolve">
/// Returns the probe, or <see langword="null"/> when the registered store offers none — a document store, an
/// in-memory store, or a relational store reached through a decorator that denies the capability.
/// </param>
internal sealed class StoreSchemaProbeSource(Func<IServiceProvider, IStoreSchemaProbe?> resolve)
{
	/// <summary>Resolves the probe from <paramref name="services"/>.</summary>
	/// <param name="services">The start-up service provider.</param>
	/// <returns>The probe, or <see langword="null"/>.</returns>
	public IStoreSchemaProbe? Resolve(IServiceProvider services) => resolve(services);
}
