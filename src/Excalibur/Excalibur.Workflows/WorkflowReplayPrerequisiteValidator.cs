// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Workflows;

/// <summary>
/// Refuses at startup when workflows are registered on an event store that cannot replay a journal.
/// </summary>
/// <remarks>
/// <para>
/// A workflow is its journal: <c>WorkflowExecutor.LoadHistoryAsync</c> rebuilds every instance from the
/// stored events before it decides what to run next, and it reads them through
/// <see cref="IEventStoreStreamReader"/>. An event store that does not expose that capability cannot
/// replay, so it cannot run workflows at all.
/// </para>
/// <para>
/// <b>Without this check the refusal lands on the consumer's FIRST WORKFLOW instead.</b>
/// <c>AddWorkflows()</c> succeeded, registration looked complete, and the capability was probed only
/// inside <c>LoadHistoryAsync</c> — so the first <c>StartAsync</c> threw
/// <see cref="NotSupportedException"/> at runtime. That is the worst moment to learn it: the consumer has
/// already deployed, and the error names an interface rather than the registration that would supply it.
/// The SQL Server, PostgreSQL, SQLite, in-memory, MongoDB, Cosmos DB and Firestore stores implement the
/// reader; the other providers do not, so this is reachable by ordinary configuration rather than by misuse.
/// </para>
/// <para>
/// The probe asks the STORE, not the container, because that is the question the executor asks:
/// <see cref="IEventStore"/> is an <see cref="IServiceProvider"/> and capability discovery is its
/// designed mechanism. Asking the container instead would answer a different question — a decorator can
/// expose the reader that its inner store supplies without any separate registration, and a registration
/// can exist for a store that is not the one workflows will use.
/// </para>
/// <para>
/// It resolves the NON-KEYED <see cref="IEventStore"/>, because that is the one
/// <c>WorkflowExecutor</c>'s constructor takes. The keyed <c>"default"</c> store is a different
/// registration, and a host may have both; validating that one would let a capable <c>"default"</c>
/// clear this gate for an incapable store workflows actually use.
/// </para>
/// <para>
/// An absent event store is NOT this validator's refusal to make.
/// <c>EventSourcingPrerequisiteValidator</c> owns that message, and emitting a second one for the same
/// misconfiguration would tell the consumer to fix two things when there is one thing wrong.
/// </para>
/// <para>
/// Registered as BOTH a hosted service and a startup prerequisite validator, matching every sibling
/// validator in this package and in event sourcing. The second registration is the load-bearing one for
/// a host that runs no hosted services: such a host invokes the startup gate explicitly, so the refusal
/// still precedes the first workflow rather than arriving during it.
/// </para>
/// </remarks>
internal sealed class WorkflowReplayPrerequisiteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	/// <summary>
	/// Initializes a new instance of the <see cref="WorkflowReplayPrerequisiteValidator"/> class.
	/// </summary>
	/// <param name="services">The root service provider used to resolve the selected event store.</param>
	/// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
	public WorkflowReplayPrerequisiteValidator(IServiceProvider services) =>
		_services = services ?? throw new ArgumentNullException(nameof(services));

	/// <inheritdoc />
	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	/// <summary>
	/// Verifies that the selected event store can replay a workflow journal.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The selected event store does not expose <see cref="IEventStoreStreamReader"/>, so no workflow
	/// could ever start.
	/// </exception>
	public void Validate()
	{
		// Resolve the SAME store the executor injects: WorkflowExecutor's constructor takes a plain,
		// non-keyed IEventStore. Probing the keyed "default" store instead would validate a DIFFERENT
		// registration -- a host can register both, and a capable "default" would then clear a gate for
		// an incapable store that workflows actually use. The first version of this validator did exactly
		// that, and its arms encoded the same mistake, so they passed while checking the wrong store.
		var store = _services.GetService<IEventStore>();
		if (store is null)
		{
			// Not ours to report. See the remarks: event sourcing owns the absent-store refusal.
			return;
		}

		if (store.GetService(typeof(IEventStoreStreamReader)) is IEventStoreStreamReader)
		{
			return;
		}

		throw new InvalidOperationException(
			"Workflows are registered, but the selected event store cannot replay a workflow journal: it "
			+ $"does not expose {nameof(IEventStoreStreamReader)}. A workflow IS its journal — every "
			+ "instance is rebuilt from stored events before the next step is chosen — so no workflow "
			+ "could start on this store. Register a replay-capable provider: SQL Server, PostgreSQL, "
			+ "SQLite, MongoDB, Cosmos DB, Firestore or the in-memory store (for example "
			+ "AddExcaliburEventSourcing(b => b.UseSqlServer(...))). The other providers do not supply a "
			+ "stream reader, so they cannot host workflows. This is refused at startup rather than on your first workflow, which is where it "
			+ "surfaced before.");
	}
}
