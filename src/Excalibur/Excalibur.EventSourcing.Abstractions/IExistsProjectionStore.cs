// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.EventSourcing;

/// <summary>
/// ISP sub-interface for projection stores that support optimized existence checks.
/// </summary>
/// <remarks>
/// <para>
/// A store MAY implement this interface to offer a faster existence check than the
/// <see cref="IProjectionStore{TProjection}.GetByIdAsync"/> fallback — a relational store can
/// answer <c>SELECT TOP 1 1 WHERE Id = @id</c> without deserializing the projection at all. No
/// in-box store implements it today, so unless you supply your own, expect the fallback.
/// </para>
/// <para>
/// THE FALLBACK FETCHES AND DESERIALIZES THE WHOLE PROJECTION to answer a boolean. That is correct
/// but pays the full read cost, which matters on a hot existence check or a large projection.
/// </para>
/// <para>
/// Consumers use the extension method <see cref="ProjectionStoreExtensions.ExistsAsync{TProjection}"/>
/// which automatically detects and uses this interface when available:
/// <code>
/// bool exists = await store.ExistsAsync("order-123", ct);
/// </code>
/// </para>
/// </remarks>
/// <typeparam name="TProjection">The projection type. Must be a reference type.</typeparam>
public interface IExistsProjectionStore<TProjection> : IProjectionStore<TProjection>
	where TProjection : class
{
	/// <summary>
	/// Checks whether a projection with the specified identifier exists
	/// using a provider-optimized query that avoids full deserialization.
	/// </summary>
	/// <param name="id">The projection identifier to check.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>
	/// <see langword="true"/> if a projection with the specified <paramref name="id"/> exists;
	/// otherwise, <see langword="false"/>.
	/// </returns>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	Task<bool> ExistsAsync(string id, CancellationToken cancellationToken);
}
