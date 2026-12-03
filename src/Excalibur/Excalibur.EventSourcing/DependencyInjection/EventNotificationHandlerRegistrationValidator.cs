// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Refuses to start a host in which a notification handler was registered without the typed dispatcher the broker
/// delivers through, so such a handler is never silently skipped.
/// </summary>
/// <remarks>
/// The broker delivers each event through a dispatcher closed over its event type at registration, which needs no
/// reflection. A handler added to the container directly, rather than through
/// <c>AddEventNotificationHandler&lt;TEvent, THandler&gt;()</c>, a projection, or the assembly scan, has no such
/// dispatcher. This check reads only the service descriptors, so it costs nothing per event.
/// </remarks>
internal sealed class EventNotificationHandlerRegistrationValidator(IServiceCollection services)
	: IHostedService, IStartupPrerequisiteValidator
{
	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	public void Validate()
	{
		var dispatched = new HashSet<Type>();
		var handled = new List<Type>();

		foreach (var descriptor in services)
		{
			var serviceType = descriptor.ServiceType;
			if (serviceType == typeof(IEventNotificationDispatch))
			{
				if (descriptor.GetImplementationType() is { IsGenericType: true } dispatch
					&& dispatch.GetGenericTypeDefinition() == typeof(EventNotificationDispatch<>))
				{
					_ = dispatched.Add(dispatch.GetGenericArguments()[0]);
				}
				else if (descriptor.GetImplementationInstance() is IEventNotificationDispatch instance)
				{
					_ = dispatched.Add(instance.EventType);
				}
			}
			else if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(IEventNotificationHandler<>))
			{
				handled.Add(serviceType.GetGenericArguments()[0]);
			}
		}

		foreach (var eventType in handled)
		{
			if (!dispatched.Contains(eventType))
			{
				throw new InvalidOperationException(
					$"An IEventNotificationHandler<{eventType.Name}> is registered without the typed dispatcher the "
					+ "event notification broker delivers through, so it would never run. Register it with "
					+ $"AddEventSourcing(es => es.AddEventNotificationHandler<{eventType.Name}, YourHandler>()) "
					+ "instead of adding it to the service collection directly.");
			}
		}
	}
}
