// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Startup-time guard that fails loud at <see cref="IHost.StartAsync"/> when event sourcing is wired with
/// a built-in JSON event serializer but <em>no</em> event types have been
/// registered — a configuration in which every aggregate load/replay throws
/// <c>UnknownEventTypeException</c> at runtime because the secure default serializer rejects unregistered
/// types.
/// </summary>
/// <remarks>
/// <para>
/// The secure default (the serializer rejecting unregistered types) is intentional and stays. This guard
/// only converts a certain, silent runtime brick into an honest startup failure that names the fix —
/// registration is build-time-frozen (the only registration path is the DI-config-time
/// <c>AddEventTypes*</c> / <c>RegisterEventTypes*</c> helpers; there is no supported runtime path), so an
/// empty registry at host start can never become non-empty later and the fail-fast can never
/// false-positive.
/// </para>
/// <para>
/// The guard inspects the actual serializer's registry, including manual composition. Populated
/// registries, custom resolution contracts and explicit reflection scanning remain accepted.
/// The guard itself uses no reflection or assembly scanning.
/// </para>
/// </remarks>
internal sealed class EventTypeRegistrationValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	public EventTypeRegistrationValidator(IServiceProvider services)
	{
		_services = services ?? throw new ArgumentNullException(nameof(services));
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		// A separately registered DI registry may differ from the registry a manually constructed
		// serializer actually uses. Custom serializers and registries own their resolution contract.
		var requiresRegistration = _services.GetService<IEventSerializer>() switch
		{
			JsonEventSerializer serializer => serializer.RequiresEventTypeRegistration,
			AotJsonEventSerializer serializer => serializer.RequiresEventTypeRegistration,
			_ => false,
		};
		if (requiresRegistration)
		{
			throw new InvalidOperationException(
				"Excalibur event sourcing is registered with a built-in JSON event serializer, which "
				+ "rejects unregistered event types for security, but no event types have been registered. "
				+ "Every aggregate load/replay would fail at runtime. Register your event types at startup — "
				+ "for example services.AddEventTypes<MyEvent>() or AddEventSourcing(es => es.RegisterEventTypes<MyEvent>()). "
				+ "Reflection-enabled applications may also use RegisterEventTypesFromAssembly. "
				+ "Register types in the registry used by the actual serializer before host startup.");
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
