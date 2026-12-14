// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Declares that a host must deliver its outbox, so that a host which cannot is refused at start-up
/// instead of staging messages nothing will ever publish.
/// </summary>
public static class OutboxDeliveryRequirementServiceCollectionExtensions
{
	/// <summary>
	/// Requires that this host have an outbox delivery mechanism, refusing start-up when it does not.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="message">
	/// The text shown when the requirement is unmet. It must name the public registration the consumer
	/// should add, because a caller-agnostic message would point at the wrong entry point.
	/// </param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException">Thrown when <paramref name="message"/> is <see langword="null"/>, empty or whitespace.</exception>
	/// <remarks>
	/// <para>
	/// Call this from the same registration that wires delivery, never on its own. The requirement and the
	/// wiring it attests are then one act, so a host cannot carry a truthful-looking assertion that it
	/// delivers while the mechanism is absent — which is the failure this check exists to catch, and the
	/// shape it would otherwise reproduce.
	/// </para>
	/// <para>
	/// Satisfied by either delivery mechanism: the claim-based background drain, or a change-feed
	/// subscription over the outbox. Running both is a separate error and is refused separately.
	/// </para>
	/// <para>
	/// A stage-only host is legitimate — one process stages while another drains, or a serverless host
	/// triggers <c>IOutboxProcessor</c> on its own schedule — and such a host simply does not call this.
	/// Nothing in the container distinguishes a deliberate stage-only host from a broken one, which is why
	/// the requirement is asserted rather than inferred.
	/// </para>
	/// </remarks>
	public static IServiceCollection RequireOutboxDelivery(this IServiceCollection services, string message)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(message);

		services.TryAddSingleton(new OutboxDeliveryRequirement(message));
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, OutboxDeliveryPrerequisiteValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, OutboxDeliveryPrerequisiteValidator>());

		return services;
	}
}
