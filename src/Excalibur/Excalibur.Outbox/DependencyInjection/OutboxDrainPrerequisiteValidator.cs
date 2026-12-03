// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.Outbox;
using Excalibur.Outbox.Partitioning;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.Outbox.DependencyInjection;

/// <summary>
/// Refuses host start when the polling worker is registered and what it would drive is missing or cannot be
/// constructed.
/// </summary>
/// <remarks>
/// The worker drives a registered <see cref="IOutboxPublisher"/>, or otherwise an
/// <see cref="IOutboxProcessor"/>; its partitioned mode drives the processor only. Without one of those it
/// starts, fails to resolve the processor on every poll and publishes nothing while the process stays up.
/// The probe asks the container whether the services are registered and constructs neither of them, so a
/// scoped or transient processor is seen without being activated. A container that cannot answer that
/// question is not refused.
/// <para>
/// The framework's default processor additionally needs a dead-letter queue. When that processor is the one the
/// worker would drive and no <c>IDeadLetterQueue</c> is registered, start is refused with the message the
/// processor itself would throw on every poll.
/// </para>
/// </remarks>
internal sealed class OutboxDrainPrerequisiteValidator(IServiceProvider services) : IHostedService, IStartupPrerequisiteValidator
{
	internal const string NothingToDriveMessage =
		"AddOutboxHostedService() registered the outbox background worker, but nothing it can drive is registered: "
		+ "the worker needs an IOutboxProcessor (or, when not partitioned, an IOutboxPublisher), and without one it "
		+ "would start and publish nothing. Register the outbox with "
		+ "services.AddExcalibur(x => x.AddOutbox(o => o.UseSqlServer(...).EnableBackgroundProcessing())) "
		+ "(or another store provider's Use method), which registers the processor and the worker together, "
		+ "or register your own IOutboxProcessor or IOutboxPublisher.";

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		if (services.GetService<IServiceProviderIsService>() is not { } registered
			|| !services.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value.Enabled)
		{
			return;
		}

		// The same two facts OutboxBackgroundService.Create and ExecuteAsync branch on: the partitioned loops
		// drive the processor, and so does the single loop when no publisher is registered.
		var drivesProcessor = registered.IsService(typeof(IOutboxPartitioner))
			|| !registered.IsService(typeof(IOutboxPublisher));
		if (!drivesProcessor)
		{
			return;
		}

		if (!registered.IsService(typeof(IOutboxProcessor)))
		{
			throw new InvalidOperationException(NothingToDriveMessage);
		}

		// The framework's own processor cannot be constructed without a dead-letter queue. A consumer's processor
		// may need none, so this speaks only when the framework's is the one the container will hand out.
		if (services.GetService<DefaultOutboxProcessorRegistration>() is { IsEffective: true }
			&& !registered.IsService(typeof(Excalibur.Dispatch.ErrorHandling.IDeadLetterQueue)))
		{
			throw new InvalidOperationException(OutboxServiceCollectionExtensions.MissingDeadLetterQueueMessage);
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Records which descriptor is the framework's default outbox processor, so a start-up check can ask whether the
/// container will hand that one out (the last registration wins) without constructing a processor.
/// </summary>
internal sealed class DefaultOutboxProcessorRegistration(IServiceCollection services, ServiceDescriptor descriptor)
{
	internal bool IsEffective =>
		ReferenceEquals(
			services.LastOrDefault(static d => d.ServiceType == typeof(IOutboxProcessor) && !d.IsKeyedService),
			descriptor);
}
