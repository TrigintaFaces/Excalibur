// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Dispatch.Configuration;

/// <summary>
/// Fails start-up when an outbox store is registered and a registered service writes through
/// <see cref="IOutboxWriter"/>, but no dispatch pipeline seats the outbox staging stage.
/// </summary>
/// <remarks>
/// <para>
/// Without the stage, the writer has nowhere to hold the message and throws on the handler's first write,
/// so the consumer learns at request time what the composition already says at deploy time.
/// </para>
/// <para>
/// An outbox store with no such writer is a supported shape: event-sourcing repositories write to the store
/// directly and need no pipeline stage. The check therefore fires only when a registered implementation
/// type takes <see cref="IOutboxWriter"/> or <see cref="IScheduledOutboxWriter"/> in a public constructor.
/// A service that obtains the writer from the container at run time, or is registered through a factory,
/// is not visible to this check.
/// </para>
/// <para>
/// It runs once at start-up. When its preconditions hold it composes the dispatch pipelines, which the
/// first dispatch would do anyway.
/// </para>
/// </remarks>
internal sealed class OutboxStagingPresenceValidator(IServiceCollection services, IServiceProvider serviceProvider)
	: IHostedService, IStartupPrerequisiteValidator
{
	/// <inheritdoc />
	public void Validate()
	{
		if (!HasDescriptorFor(typeof(IOutboxStore)) && !HasDescriptorFor(typeof(IOutboxStagingCapability)))
		{
			return;
		}

		var writer = FindOutboxWriterConsumer();
		if (writer is null || DispatchBuilder.ComposesMiddleware(serviceProvider, typeof(OutboxStagingMiddleware)))
		{
			return;
		}

		throw new InvalidOperationException(
			$"'{writer.FullName}' writes to the outbox through {nameof(IOutboxWriter)} and an outbox store is " +
			"registered, but no dispatch pipeline seats the outbox staging stage, so its first write would throw. " +
			"Call UseOutbox() on the dispatch builder, or add OutboxStagingMiddleware to the pipeline the handler " +
			"runs on. An outbox written only by event-sourcing repositories needs no stage and is not affected.");
	}

	/// <inheritdoc />
	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	private bool HasDescriptorFor(Type serviceType)
	{
		foreach (var descriptor in services)
		{
			if (descriptor.ServiceType == serviceType)
			{
				return true;
			}
		}

		return false;
	}

	private Type? FindOutboxWriterConsumer()
	{
		foreach (var descriptor in services)
		{
			// The keyed-safe accessor carries [DynamicallyAccessedMembers(PublicConstructors)], so reading
			// the constructors is trim- and AOT-safe.
			var implementationType = descriptor.GetImplementationType();
			if (implementationType is null)
			{
				continue;
			}

			foreach (var constructor in implementationType.GetConstructors())
			{
				foreach (var parameter in constructor.GetParameters())
				{
					if (parameter.ParameterType == typeof(IOutboxWriter)
						|| parameter.ParameterType == typeof(IScheduledOutboxWriter))
					{
						return implementationType;
					}
				}
			}
		}

		return null;
	}
}
