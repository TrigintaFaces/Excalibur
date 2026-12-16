// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.EventSourcing;

/// <summary>
/// ISP sub-interface for projection stores that support optimized distinct value queries.
/// </summary>
/// <remarks>
/// <para>
/// A store MAY implement this interface to offer native distinct-value extraction
/// (<c>SELECT DISTINCT</c> in SQL, an aggregation pipeline in MongoDB, a terms aggregation in a
/// search engine), avoiding the fallback below. No in-box store implements it today, so unless you
/// supply your own, expect the fallback.
/// </para>
/// <para>
/// THE FALLBACK LOADS EVERY MATCHING PROJECTION INTO MEMORY, so its cost grows with the number of
/// rows the filters admit, not with the number of distinct values returned. On a large projection
/// set, scope the call with filters or maintain the distinct set yourself.
/// </para>
/// <para>
/// Consumers use the extension method <see cref="ProjectionStoreExtensions.DistinctValuesAsync{TProjection}"/>
/// which automatically detects and uses this interface when available:
/// <code>
/// var statuses = await store.DistinctValuesAsync("Status", null, ct);
/// // Returns: ["Active", "Completed", "Cancelled"]
/// </code>
/// </para>
/// </remarks>
/// <typeparam name="TProjection">The projection type. Must be a reference type.</typeparam>
public interface IDistinctValuesProjectionStore<TProjection> : IProjectionStore<TProjection>
	where TProjection : class
{
	/// <summary>
	/// Gets the distinct values of a specified property across all projections
	/// matching the given filters, using a provider-native query.
	/// </summary>
	/// <param name="propertyName">The property name to extract distinct values from.</param>
	/// <param name="filters">
	/// Optional dictionary-based filter conditions to scope the distinct values.
	/// Pass <c>null</c> for no filtering.
	/// </param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A read-only list of distinct values for the specified property.</returns>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	Task<IReadOnlyList<object>> DistinctValuesAsync(
		string propertyName,
		IDictionary<string, object>? filters,
		CancellationToken cancellationToken);
}
