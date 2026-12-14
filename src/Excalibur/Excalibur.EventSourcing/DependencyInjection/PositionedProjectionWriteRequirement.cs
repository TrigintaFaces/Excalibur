// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Checks one projection type's store for the positioned-write capability.
/// </summary>
/// <remarks>
/// Closed over the projection type at registration, so the check needs no reflection and stays
/// AOT-safe. A non-generic interface lets the validator enumerate every registered projection without
/// knowing any of their types.
/// </remarks>
internal interface IPositionedProjectionProbe
{
	/// <summary>The exact projection type whose resolved store is probed.</summary>
	Type ProjectionType { get; }

	/// <summary>The projection type this probe covers, for the failure message.</summary>
	string ProjectionTypeName { get; }

	/// <summary>
	/// Whether the store this projection resolves to presents the positioned capability.
	/// </summary>
	/// <param name="services">The provider, resolved exactly as the apply path resolves it.</param>
	/// <returns><see langword="true"/> when the capability is reachable.</returns>
	bool IsPositioned(IServiceProvider services);

	/// <summary>Waits for the store's configured query visibility, including replayed or skipped folds.</summary>
	Task EnsureVisibleAsync(IServiceProvider services, CancellationToken cancellationToken);

	/// <summary>
	/// Whether the store this projection resolves to presents a read-visibility barrier.
	/// </summary>
	/// <param name="services">The provider, resolved exactly as the apply path resolves it.</param>
	/// <returns><see langword="true"/> when a barrier is reachable.</returns>
	/// <remarks>
	/// Asked at composition time so the refusal names every projection at once. It answers for the
	/// tenant ambient at the moment it is called, which is why it does not replace the per-call check:
	/// a sharded store re-resolves its capabilities per call, so the set this sees can grow afterwards.
	/// </remarks>
	bool HasVisibilityBarrier(IServiceProvider services);

	/// <summary>Gets the provider's configured target identity within the consumer subscription scope.</summary>
	string? GetDestinationIdentity(IServiceProvider services);

	/// <summary>Gets the actual destination cluster configuration, when available.</summary>
	string? GetDestinationScope(IServiceProvider services) => null;

    ValueTask<string?> GetDestinationScopeAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetDestinationScope(services));
}

/// <inheritdoc />
internal sealed class PositionedProjectionProbe<TProjection> : IPositionedProjectionProbe
	where TProjection : class
{
	/// <inheritdoc />
	public Type ProjectionType => typeof(TProjection);

	/// <inheritdoc />
	public string ProjectionTypeName => typeof(TProjection).Name;

	/// <inheritdoc />
	public bool IsPositioned(IServiceProvider services)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Resolved the way the APPLY PATH resolves it, decorators included. Checking the raw
		// registration instead would pass while the chain silently drops the capability -- the
		// decorator chain is precisely the thing that can drop it.
		var store = services.GetService<IProjectionStore<TProjection>>();
		return store is not null && PositionedProjectionWriter<TProjection>.Resolve(store) is not null;
	}
	/// <inheritdoc />
	public string? GetDestinationIdentity(IServiceProvider services)
	{
		var store = services.GetRequiredService<IProjectionStore<TProjection>>();
		if (store.GetService(typeof(IProjectionDestinationIdentity)) is not IProjectionDestinationIdentity destination)
		{
			return null;
		}
		var identity = destination.Identity;
		if (string.IsNullOrWhiteSpace(identity))
		{
			throw new InvalidOperationException($"Projection '{ProjectionTypeName}' advertised an empty destination identity.");
		}
		return identity;
	}

	public string? GetDestinationScope(IServiceProvider services)
	{
		var store = services.GetRequiredService<IProjectionStore<TProjection>>();
		return ProjectionTenantValidation.Scope(store, (store.GetService(typeof(IProjectionDestinationScope)) as IProjectionDestinationScope)?.Scope);
	}

    public async ValueTask<string?> GetDestinationScopeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<IProjectionStore<TProjection>>();
        return services.GetService<ProjectionCapacity>() is { } capacity
            ? ProjectionTenantValidation.Scope(store, await capacity.ReadScopeAsync(store, cancellationToken).ConfigureAwait(false))
            : store.GetService(typeof(IAsyncProjectionDestinationScope)) is IAsyncProjectionDestinationScope scope
            ? ProjectionTenantValidation.Scope(store, await scope.GetScopeAsync(cancellationToken).ConfigureAwait(false))
            : ProjectionTenantValidation.Scope(store, (store.GetService(typeof(IProjectionDestinationScope)) as IProjectionDestinationScope)?.Scope);
    }

	/// <inheritdoc />
	public bool HasVisibilityBarrier(IServiceProvider services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var store = services.GetService<IProjectionStore<TProjection>>();
		return store?.GetService(typeof(IProjectionVisibilityBarrier)) is IProjectionVisibilityBarrier;
	}

	/// <inheritdoc />
	public Task EnsureVisibleAsync(IServiceProvider services, CancellationToken cancellationToken)
	{
		var store = services.GetRequiredService<IProjectionStore<TProjection>>();
		if (store.GetService(typeof(IProjectionVisibilityBarrier)) is not IProjectionVisibilityBarrier barrier)
		{
			// ABSENCE IS NOT AN ABSENT WAIT -- IT IS AN UNMET PRECONDITION, and whether that is a defect
			// is the CONSUMER'S statement rather than the store's. A store option says what the store can
			// do; only the registration says what this projection path requires. So the two cases are
			// separated here instead of being collapsed into one completed task:
			//
			//   declared required  -> refuse. The caller is about to acknowledge a page -- advance the
			//                         checkpoint -- over folds that are committed but not yet observable
			//                         at the surface the consumer queries. Nothing downstream ever learns,
			//                         which is what makes it the silent class rather than merely a bug.
			//   not declared       -> proceed. This is the ONLY correct answer for an immediately
			//                         consistent store, where a committed write is already readable by the
			//                         primary-key read the apply path performs and there is no window to
			//                         close. Refusing here would refuse every relational, document and
			//                         in-memory host in the product.
			//
			// Deliberately NOT inferred from the store: a store that cannot name the write-set it made
			// visible cannot be trusted to answer this, and a value a store can assert for free is not a
			// guarantee. See the sibling gate on the positioned-write axis in this file, which refuses the
			// same class of absence -- that axis is required by the apply path itself, this one by the
			// consumer, and that is the whole difference between them.
			return services.GetService<ProjectionVisibilityRequirement>() is null
				? Task.CompletedTask
				: Task.FromException(VisibilityUnavailable());
		}
        return services.GetService<ProjectionCapacity>() is { } capacity
            ? capacity.ExecuteStoreAsync(store, ProjectionCapacityKind.Write, async token =>
                { await barrier.EnsureVisibleAsync(token).ConfigureAwait(false); return true; }, cancellationToken).AsTask()
            : barrier.EnsureVisibleAsync(cancellationToken);
	}

	private InvalidOperationException VisibilityUnavailable() =>
		new($"Projection '{ProjectionTypeName}' is registered as requiring a read-visibility barrier, but "
			+ "the store it resolves to presents none, so this process cannot establish that the folds it "
			+ "just committed are observable to a reader. Acknowledging the page would advance the "
			+ "checkpoint over writes a consumer cannot yet see, and nothing downstream would report it. "
			+ "The page is therefore not acknowledged and will be redelivered. Either use a store that "
			+ "provides the barrier -- a search-backed store exposes one once its write-visibility or "
			+ "checkpoint-visibility option is enabled -- or stop declaring the requirement for this "
			+ "projection, which accepts that a reader may lag the checkpoint.");
}

/// <summary>
/// Marks that registered projections must be able to establish read visibility before a page is
/// acknowledged.
/// </summary>
/// <remarks>
/// <para>
/// Presence of this registration is the consumer's declaration, and absence is not a weaker version of
/// it. An immediately consistent store satisfies read-your-writes already, so most hosts neither need
/// this nor should pay for it; a store with an asynchronous refresh window does not, and there the
/// declaration converts a silent acknowledgement into a refusal that names what to change.
/// </para>
/// <para>
/// Declared by registration rather than by an option defaulting to on, so a host that says nothing keeps
/// the behaviour it already had.
/// </para>
/// </remarks>
internal sealed class ProjectionVisibilityRequirement;

/// <summary>
/// Additional opt-in startup guard that probes registered projection stores for positioned writes.
/// </summary>
/// <remarks>
/// <para>
/// This guard supplies extra startup coverage for consumers and custom processing paths that request it.
/// The built-in persisted asynchronous processor independently requires positioned stores during startup
/// and each apply invocation. Omitting this optional guard does not permit that processor to fall back
/// to unconditional writes. Ephemeral projections persist no rows and have a different processing path.
/// </para>
/// <para>
/// The probe asks the resolved store, including decorators, for its capability. A raw provider registration
/// is insufficient evidence when a decorator can hide the capability the apply path would receive.
/// A successful probe establishes capability availability, not correctness of the provider's atomic writes.
/// </para>
/// </remarks>
internal sealed class PositionedProjectionWriteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	public PositionedProjectionWriteValidator(IServiceProvider services) =>
		_services = services ?? throw new ArgumentNullException(nameof(services));

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	public void Validate()
	{
		var unpositioned = new List<string>();
		var unobservable = new List<string>();

		// VISIBILITY IS CHECKED HERE **AS WELL AS** PER CALL, and neither check covers the other's
		// population -- which is why both exist rather than one replacing the other.
		//
		//   this check   quantifies over every REGISTERED projection, before any page is acknowledged, so
		//                a misconfigured host is refused at startup naming all of them at once instead of
		//                faulting one page at a time.
		//   the per-call check  quantifies over the store resolved FOR THIS CALL. A sharded store
		//                re-resolves its capabilities from ambient tenant state, so a tenant onboarded
		//                after startup can route to a shard this check never saw. A startup-only guard
		//                over a set that grows afterwards does not give a weak guarantee; it gives the
		//                APPEARANCE of one.
		var visibilityRequired = _services.GetService<ProjectionVisibilityRequirement>() is not null;

		foreach (var probe in _services.GetServices<IPositionedProjectionProbe>())
		{
			if (!probe.IsPositioned(_services))
			{
				unpositioned.Add(probe.ProjectionTypeName);
			}

			if (visibilityRequired && !probe.HasVisibilityBarrier(_services))
			{
				unobservable.Add(probe.ProjectionTypeName);
			}
		}

		if (unobservable.Count > 0)
		{
			throw new InvalidOperationException(
				"A read-visibility barrier is required, but these projections resolve to a store that "
				+ "presents none: "
				+ string.Join(", ", unobservable)
				+ ". A processor acknowledging a page advances its checkpoint over folds it has committed, "
				+ "so without the barrier a reader can be told a position is applied while the writes "
				+ "below it are not yet observable -- and nothing downstream reports the difference. Use a "
				+ "store that provides the barrier, or stop requiring it for these projections, which "
				+ "accepts that a reader may lag the checkpoint.");
		}

		if (unpositioned.Count == 0)
		{
			return;
		}

		throw new InvalidOperationException(
			"Position-conditional projection writes are required, but these projections resolve to a store "
			+ "that does not provide them: "
			+ string.Join(", ", unpositioned)
			+ ". Without the capability the apply path writes unconditionally, so an event re-delivered "
			+ "after a restart or a reconnect is folded into the projection a second time — an "
			+ "accumulating projection double-counts silently and without bound, and nothing downstream "
			+ "can detect it. Use a provider that exposes positioned writes through the complete decorator "
			+ "chain. The built-in persisted asynchronous processor always requires this capability; "
			+ "disabling this additional startup guard is not an opt-out for that processor.");
	}
}
