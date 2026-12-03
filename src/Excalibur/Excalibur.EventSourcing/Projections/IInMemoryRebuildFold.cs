// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// A projection the rebuild can fold in memory without the durable path, reached without naming its type's
/// parameterless-constructor constraint.
/// </summary>
internal interface IInMemoryRebuildFold
{
	/// <summary>Replays the whole stream into <paramref name="store"/> in memory, writing once at the end.</summary>
	[RequiresUnreferencedCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
	[RequiresDynamicCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
	Task ReplayInMemoryAsync(ProjectionRebuildService service, IServiceProvider services, object store, ProjectionMode mode,
		Queries.IGlobalStreamQuery query, CancellationToken cancellationToken);

	/// <summary>
	/// Resolves a projection registered only as a <c>MultiStreamProjection&lt;T&gt;</c> service. Such a type has a
	/// public parameterless constructor by construction; any other type has no such registration.
	/// </summary>
	[RequiresUnreferencedCode("Closes MultiStreamProjection<T> over the requested projection type at run time.")]
	[RequiresDynamicCode("Closes MultiStreamProjection<T> over the requested projection type at run time.")]
	internal static IInMemoryRebuildFold? Resolve<TProjection>(IServiceProvider services)
		where TProjection : class =>
		typeof(TProjection).GetConstructor(Type.EmptyTypes) is null
			? null
			: services.GetService(typeof(MultiStreamProjection<>).MakeGenericType(typeof(TProjection))) as IInMemoryRebuildFold;
}
