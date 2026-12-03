// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

using Excalibur.EventSourcing.Decorators;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// The projection store an in-place rebuild folds through: identical to the configured store, except that every
/// positioned advance carries the rebuild's fencing token, and every write that a fence cannot cover is refused.
/// </summary>
/// <remarks>
/// <para>
/// The rebuild reuses the live apply path, which writes through
/// <see cref="IPositionedProjectionStore{TProjection}.UpsertAtPositionAsync(string, TProjection, long?, long, CancellationToken)"/>.
/// The positioned view this store hands out routes that call to the fenced overload instead, so the live path itself
/// is unchanged and pays nothing.
/// </para>
/// <para>
/// It wraps a store, so it declares no positioned capability of its own: the capability is mediated, and offered
/// only when the wrapped store provides it.
/// </para>
/// </remarks>
internal sealed class RebuildFencedProjectionStore<TProjection>(IProjectionStore<TProjection> store, long fencingToken)
	: IProjectionStore<TProjection>
	where TProjection : class
{
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IProjectionStore<TProjection>))
		{
			return this;
		}

		var service = store.GetService(serviceType);
		return service switch
		{
			IPositionedProjectionStore<TProjection> positioned when serviceType == typeof(IPositionedProjectionStore<TProjection>) =>
				new FencedPositionedView(this, positioned, fencingToken),
			IAotProjectionStore<TProjection> generated => new FencedGeneratedStore(generated, fencingToken),
			_ => service,
		};
	}

	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<TProjection?> GetByIdAsync(string id, CancellationToken cancellationToken) => store.GetByIdAsync(id, cancellationToken);

	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task UpsertAsync(string id, TProjection projection, CancellationToken cancellationToken) =>
		throw Unfenced(nameof(UpsertAsync));

	public Task DeleteAsync(string id, CancellationToken cancellationToken) => throw Unfenced(nameof(DeleteAsync));

	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<IReadOnlyList<TProjection>> QueryAsync(IDictionary<string, object>? filters, QueryOptions? options,
		CancellationToken cancellationToken) => store.QueryAsync(filters, options, cancellationToken);

	public Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken cancellationToken) =>
		store.CountAsync(filters, cancellationToken);

	// Every write a rebuild makes is a positioned advance. Any other write would bypass the fence, so it is not offered.
	private static InvalidOperationException Unfenced(string operation) =>
		new($"A rebuild writes only positioned advances, which are fenced; '{operation}' is not available while folding a rebuild.");

	/// <summary>The wrapped store's positioned capability, with its advance fenced.</summary>
	private sealed class FencedPositionedView(
		RebuildFencedProjectionStore<TProjection> outer,
		IPositionedProjectionStore<TProjection> positioned,
		long fencingToken)
		: ProjectionStoreCapabilityView<TProjection>(outer), IPositionedProjectionStore<TProjection>
	{
		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection projection, long? expectedPosition,
			long newPosition, CancellationToken cancellationToken) =>
			positioned.UpsertAtPositionAsync(id, projection, expectedPosition, newPosition, fencingToken, cancellationToken);

		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection projection, long? expectedPosition,
			long newPosition, long fencingToken, CancellationToken cancellationToken) =>
			positioned.UpsertAtPositionAsync(id, projection, expectedPosition, newPosition, fencingToken, cancellationToken);

		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsync(string id,
			CancellationToken cancellationToken) => positioned.GetWithPositionAsync(id, cancellationToken);

		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task UpsertUnnumberedAsync(string id, TProjection projection, CancellationToken cancellationToken) =>
			throw Unfenced(nameof(UpsertUnnumberedAsync));

		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task<ProjectionRefoldResult> RefoldAtPositionAsync(string id, TProjection projection, long atPosition,
			CancellationToken cancellationToken) => throw Unfenced(nameof(RefoldAtPositionAsync));

		[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
		public Task<ProjectionRebuildResult> RebuildAtPositionAsync(string id, TProjection projection, long newPosition,
			CancellationToken cancellationToken) => throw Unfenced(nameof(RebuildAtPositionAsync));

		public Task<bool> ClearAsync(long? fencingToken, CancellationToken cancellationToken) => throw Unfenced(nameof(ClearAsync));

		public Task<long?> GetRebuildFenceAsync(CancellationToken cancellationToken) => positioned.GetRebuildFenceAsync(cancellationToken);
	}

	/// <summary>The generated-metadata view of the store, with its positioned advance fenced the same way.</summary>
	private sealed class FencedGeneratedStore(IAotProjectionStore<TProjection> inner, long fencingToken) : IAotProjectionStore<TProjection>
	{
		public JsonTypeInfo<TProjection> TypeInfo => inner.TypeInfo;

		public Task<TProjection?> GetByIdAsync(string id, CancellationToken cancellationToken) => inner.GetByIdAsync(id, cancellationToken);

		public Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsync(string id,
			CancellationToken cancellationToken) => inner.GetWithPositionAsync(id, cancellationToken);

		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection projection, long? expectedPosition,
			long newPosition, CancellationToken cancellationToken) =>
			inner.UpsertAtPositionAsync(id, projection, expectedPosition, newPosition, fencingToken, cancellationToken);

		public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection projection, long? expectedPosition,
			long newPosition, long fencingToken, CancellationToken cancellationToken) =>
			inner.UpsertAtPositionAsync(id, projection, expectedPosition, newPosition, fencingToken, cancellationToken);

		public Task<ProjectionRefoldResult> RefoldAtPositionAsync(string id, TProjection projection, long atPosition,
			CancellationToken cancellationToken) => throw Unfenced(nameof(RefoldAtPositionAsync));

		public Task UpsertUnnumberedAsync(string id, TProjection projection, CancellationToken cancellationToken) =>
			throw Unfenced(nameof(UpsertUnnumberedAsync));
	}
}

/// <summary>
/// The service provider a rebuild hands the live apply path: the rebuild's own scope, except that the projection
/// store resolves to its <see cref="RebuildFencedProjectionStore{TProjection}"/>.
/// </summary>
internal sealed class RebuildFencedServices<TProjection>(IServiceProvider inner, RebuildFencedProjectionStore<TProjection> store)
	: IServiceProvider, IKeyedServiceProvider
	where TProjection : class
{
	public object? GetService(Type serviceType) =>
		serviceType == typeof(IProjectionStore<TProjection>) ? store : inner.GetService(serviceType);

	public object? GetKeyedService(Type serviceType, object? serviceKey) =>
		(inner as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey);

	public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
		(inner as IKeyedServiceProvider)?.GetRequiredKeyedService(serviceType, serviceKey)
		?? throw new InvalidOperationException($"No keyed service for type '{serviceType}' is registered.");
}
