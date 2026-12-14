// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Outbox.DependencyInjection;

/// <summary>
/// Refuses host start when a caller declared that this host must deliver its outbox and no delivery
/// mechanism is registered.
/// </summary>
/// <remarks>
/// <para>
/// This is the mirror of <see cref="OutboxDrainPrerequisiteValidator"/>, which refuses a <em>drain with no
/// source</em>. The inverse — a <em>source with no drain</em> — is the quieter of the two and had no
/// refusal: staging succeeds, handlers return success, rows land durably in the outbox table, and nothing
/// ever publishes them. No exception is raised at any point, and nothing downstream learns, so the
/// condition is indistinguishable from a working outbox that happens to have nothing to send.
/// </para>
/// <para>
/// <strong>It is deliberately opt-in, and that is a scope decision rather than an oversight.</strong> A
/// stage-only host is a legitimate and documented configuration — a service that writes to the outbox while
/// a different process drains it, or a serverless host that triggers <c>IOutboxProcessor</c> itself. Nothing
/// in the container distinguishes such a host from a broken one, because the two register exactly the same
/// services. So the requirement is something a caller asserts: an entry point that <em>advertises</em>
/// delivery calls <see cref="OutboxDeliveryRequirementServiceCollectionExtensions.RequireOutboxDelivery"/>
/// from the same call that wires it, and this check then proves the wiring is actually present. A host that
/// never asserts the requirement is not refused.
/// </para>
/// <para>
/// Probing matches the sibling checks: the drain is observed through the marker registered beside it rather
/// than by resolving <c>IEnumerable&lt;IHostedService&gt;</c>, which would construct every hosted service in
/// the host merely to ask whether one was present. Nothing is constructed and no reflection is used.
/// </para>
/// </remarks>
internal sealed class OutboxDeliveryPrerequisiteValidator(IServiceProvider services)
	: IHostedService, IStartupPrerequisiteValidator
{
	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		if (services.GetService<OutboxDeliveryRequirement>() is not { } requirement)
		{
			return;
		}

		// Either mechanism satisfies the requirement. They are alternatives rather than layers -- running
		// both is refused separately by OutboxDeliveryExclusivity -- so the question here is only whether
		// the host has one of them at all.
		var drainRegistered = services.GetService<OutboxDrainMarker>() is not null;
		var feedRegistered = services.GetService<IChangeFeedSubscription<CloudOutboxMessage>>() is not null;

		if (drainRegistered || feedRegistered)
		{
			return;
		}

		throw new InvalidOperationException(requirement.Message);
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Records that a caller requires this host to deliver its outbox, and carries the message naming the
/// remedy when it does not.
/// </summary>
/// <param name="message">
/// The refusal text. Written by the caller because only the caller knows which public registration the
/// consumer should add, and a generic message would name the wrong entry point.
/// </param>
internal sealed class OutboxDeliveryRequirement(string message)
{
	internal string Message { get; } = message;
}
