// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Refuses a composition that registers projection handlers for a type nothing ever folds.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the REVERSE of every other projection check, and the direction is the whole point.</b> The
/// existing validators ask, for each <i>registered</i> projection, whether it has a store and handlers.
/// They enumerate probes, and every one of those probes is created inside the projection registration
/// itself — so the check is keyed on the very registration whose absence is the defect. A type with a
/// store, a configuration declaring a mode, and a full set of handlers, that was never passed to the
/// projection registration, produces no probe and is invisible to all of it.
/// </para>
/// <para>
/// <b>What that costs a consumer, measured in a real deployment.</b> Two read models each had a store
/// registered, a configuration, a handler, a repository, queries and a controller — and neither appeared
/// in any projection registration. Nothing was logged and nothing refused. The read side worked
/// perfectly against an index no fold ever wrote, so the screens were simply, permanently empty of
/// anything newer than the index's creation. It was found by a by-hand audit of comments, which is not a
/// control. This is the silent class: the failure is indistinguishable from "no data yet".
/// </para>
/// <para>
/// <b>Why it reads service descriptors rather than scanning assemblies.</b> A closed generic
/// registration makes the projection type part of the descriptor's own service type, so the set of
/// types that have handlers is already present in the collection as plain metadata. Reading it costs one
/// pass over a list that is a few hundred entries long, at startup, once — no assembly enumeration, no
/// activation, no constructed generics. An ambient-discovery version of this check would cost every
/// consumer cold-start time and would break trimming, for a question the descriptors already answer.
/// </para>
/// </remarks>
internal sealed class UnregisteredProjectionValidator : IStartupPrerequisiteValidator
{
	private readonly IServiceCollection _services;

	/// <summary>
	/// Initializes a new instance of the <see cref="UnregisteredProjectionValidator"/> class.
	/// </summary>
	/// <param name="services">The service collection, captured at registration time.</param>
	/// <remarks>
	/// It must be the COLLECTION and not a provider. The question is which registrations exist, and a
	/// built provider cannot be asked that — it can only be asked to resolve one, which is the forward
	/// direction that already has a check.
	/// </remarks>
	public UnregisteredProjectionValidator(IServiceCollection services) =>
		_services = services ?? throw new ArgumentNullException(nameof(services));

	/// <inheritdoc />
	public void Validate()
	{
		var unfolded = FindStoresWithNoProjectionRegistration(_services);

		if (unfolded.Count == 0)
		{
			return;
		}

		throw new InvalidOperationException(
			"These projections have event handlers registered but are not registered as projections, so "
			+ "nothing drives those handlers: "
			+ string.Join(", ", unfolded)
			+ ". A projection event handler is invoked only by the framework's fold, so a handler whose "
			+ "projection was never registered never runs: reads against that projection return whatever "
			+ "is already in its store, which is indistinguishable from having no data yet. Register each "
			+ "projection where you configure event sourcing, or remove its handlers if the type is not a "
			+ "projection. If you write the read model yourself and want no fold, you need no handler.");
	}

	/// <summary>
	/// Finds every projection with handlers registered that is absent from the projection registry.
	/// </summary>
	/// <param name="services">The service collection to inspect.</param>
	/// <returns>The names of the unfolded projection types, ordered, or an empty list.</returns>
	/// <remarks>
	/// Internal and static so the set can be asserted directly against a hand-built collection. The
	/// property that matters -- a handler without a registration is detected, and one WITH it is not
	/// -- is a property of this comparison, and it should not have to be reached through a host.
	/// </remarks>
	internal static IReadOnlyList<string> FindStoresWithNoProjectionRegistration(IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		var handlerProjections = new HashSet<string>(StringComparer.Ordinal);
		var registered = new HashSet<string>(StringComparer.Ordinal);

		for (var i = 0; i < services.Count; i++)
		{
			var serviceType = services[i].ServiceType;

			// KEYED ON THE HANDLER, NOT THE STORE, and the difference is the whole correctness of this
			// check. IProjectionStore<T> is a public read-model store: a consumer may resolve it and write
			// to it BY HAND, with no fold involved, and one of our own samples does exactly that. Keyed on
			// the store this check would refuse that host at startup -- a false positive that stops a
			// correct application from booting, which is worse than the silent defect it is chasing.
			//
			// A HANDLER has no such second reading. IProjectionEventHandler<TProjection, TEvent> exists to
			// be driven by the framework's fold and nothing else drives it, so a handler whose projection
			// was never registered is unambiguously wired to nothing.
			//
			// The projection type is the first argument of the closed generic, so reading it needs no
			// generic construction and no activation -- plain metadata already in the graph.
			if (serviceType.IsGenericType
				&& serviceType.GetGenericTypeDefinition() == typeof(IProjectionEventHandler<,>))
			{
				_ = handlerProjections.Add(serviceType.GetGenericArguments()[0].Name);
				continue;
			}

			// The registration probes carry a concrete instance, so the registered set is readable from
			// the collection too -- the comparison never needs a built provider.
			//
			// GetImplementationInstance() rather than the raw property: on a KEYED descriptor the raw
			// ImplementationInstance is null and the keyed instance lives on a different member, so reading
			// it directly silently skips every keyed registration. A keyed projection store would then look
			// unregistered and this requirement would refuse a correctly configured host.
			if (services[i].GetImplementationInstance() is IProjectionStoreProbe probe)
			{
				_ = registered.Add(probe.ProjectionTypeName);
			}
		}

		handlerProjections.ExceptWith(registered);

		var unfolded = handlerProjections.ToList();
		unfolded.Sort(StringComparer.Ordinal);

		return unfolded;
	}
}
