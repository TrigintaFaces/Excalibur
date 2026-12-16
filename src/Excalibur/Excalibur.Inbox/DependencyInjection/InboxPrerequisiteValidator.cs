// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Inbox.DependencyInjection;

/// <summary>
/// Startup-time prerequisite validator that fails loud at <see cref="IHost.StartAsync"/>
/// if the consumer called <c>AddInbox(...)</c> without registering a concrete
/// <see cref="IInboxStore"/> provider (e.g., by omitting <c>.UseSqlServer(...)</c>,
/// <c>.UsePostgres(...)</c>, <c>.UseInMemory()</c>, or a consumer-supplied store), or
/// registered a store that cannot atomically claim (<see cref="IClaimableInboxStore"/>) —
/// which would silently degrade the exactly-once concurrent-duplicate guard to a racy
/// check-then-act.
/// </summary>
/// <remarks>
/// <para>
/// minimal-wiring validators must fail at host
/// start, not at first message deduplication. Registering this as an <see cref="IHostedService"/>
/// places the probe in the host's startup pipeline ahead of any domain workload.
/// </para>
/// <para>
/// AOT-safe: the probe uses <c>IServiceProvider.GetKeyedService&lt;IInboxStore&gt;("default")</c>
/// — no reflection, no assembly scanning.
/// </para>
/// </remarks>
internal sealed class InboxPrerequisiteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	public InboxPrerequisiteValidator(IServiceProvider services)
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
		var store = _services.GetKeyedService<IInboxStore>("default")
			?? throw new InvalidOperationException(
				"Excalibur inbox is missing the required IInboxStore implementation. " +
				"Call a provider extension inside AddInbox(...) — for example " +
				"i => i.UseSqlServer(sql => sql.ConnectionString(...)), " +
				"i => i.UsePostgres(...), or i => i.UseInMemory() — before host startup.");

		// Fail-closed capability gate: the inbox admits exactly one of N concurrent duplicate deliveries by
		// atomically CLAIMING a message before the handler runs. A store that cannot claim atomically would
		// silently fall back to a non-atomic check-then-act, under which concurrent duplicates both execute the
		// handler — so a non-claimable store must FAIL TO START here, not throw NotSupportedException at first
		// deduplication. Probe the EFFECTIVE capability (IInboxStoreCapabilities) so a decorator that statically
		// declares IClaimableInboxStore while wrapping a non-claimable inner is still rejected — matching the
		// delivery-path IdempotencyClaimCapabilityValidator so both AddInbox and AddDelivery fail fast identically.
		var supportsClaim = store is IInboxStoreCapabilities capabilities
			? capabilities.SupportsClaim
			: store is IClaimableInboxStore;

		if (!supportsClaim)
		{
			throw new InvalidOperationException(
				$"The registered Excalibur inbox store '{store.GetType().FullName}' does not support atomic claiming " +
				$"({nameof(IClaimableInboxStore)}). The inbox admits exactly one of N concurrent duplicate deliveries by " +
				"atomically claiming a message before the handler runs; without the capability it would degrade to a " +
				"non-atomic check-then-act under which concurrent duplicates can both execute the handler. Register an " +
				"inbox store that supports atomic claiming (the in-memory, SQL Server, and PostgreSQL inbox stores do), " +
				"or implement IClaimableInboxStore on your custom inbox store.");
		}

		ValidateSomethingDrainsTheInbox(store);
	}

	/// <summary>
	/// Reports a registered inbox that nothing drains, because the store and the drain live in separate
	/// packages and a consumer who installed only the store has no reason to look in the other one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The split is deliberate — it is how dependency weight is kept off a store-only consumer — so the
	/// defect is the SILENCE, not the split. <see cref="IInboxProcessor"/> is the seam this package can
	/// observe: its contract is in the abstractions package while every implementation of it lives in
	/// <c>Excalibur.Outbox</c>, which is also where the hosted service that runs it is registered.
	/// </para>
	/// <para>
	/// <b>Whether a missing drain is fatal depends on the store's PROTOCOL, not on the registration call,
	/// and that is the whole of this method's logic.</b> On the claim protocol <c>TryClaim</c> is refused
	/// for an entry in any state — <c>Failed</c> included — and retry is reached only by the estate-wide
	/// drain, so a claim-only store with no drain strands every failed message permanently and refuses
	/// each later redelivery against the surviving row. Nothing the host does recovers it, so that
	/// configuration is refused. Where the store declares the lease protocol, acquisition re-admits a
	/// <c>Failed</c> entry, so a redelivery retries the handler on its own: deduplication is intact and
	/// what is missing is the PROACTIVE drain and dead-lettering at the attempt ceiling. That is a real
	/// cost and a legitimate choice, so it is reported and not refused.
	/// </para>
	/// <para>
	/// Both messages name the method AND the package. A consumer who installed only this package cannot
	/// act on an error naming <c>AddInboxHostedService</c> alone: that symbol exists in nothing they
	/// reference, so the remedy reads as a typo rather than as an instruction.
	/// </para>
	/// </remarks>
	private void ValidateSomethingDrainsTheInbox(IInboxStore store)
	{
		if (_services.GetService<IInboxProcessor>() is not null || _services.GetService<IInbox>() is not null)
		{
			return;
		}

		var supportsLease = store is IInboxStoreCapabilities capabilities
			? capabilities.SupportsLeasedClaim
			: store is ILeasedInboxStore;

		const string Remedy =
			"Call AddInboxHostedService() to seat the drain. It is in the Excalibur.Outbox package, not this "
			+ "one: the inbox store and the drain ship separately so a consumer who only needs "
			+ "deduplication does not take the drain's dependencies, which means a host that wants the "
			+ "accept-now-process-later path has to add that package explicitly.";

		if (!supportsLease)
		{
			throw new InvalidOperationException(
				$"The Excalibur inbox is registered with the store '{store.GetType().FullName}', which supports "
				+ "atomic claiming but not leasing, and nothing drains it. On the claim protocol a claim is "
				+ "refused for an entry in any state, a failed entry included, and retry is reached only by the "
				+ "drain -- so with no drain a message whose handler fails is stranded permanently and every "
				+ "later redelivery of it is refused against the row left behind. " + Remedy);
		}

		LogNothingDrainsTheInbox(store.GetType().FullName ?? store.GetType().Name, Remedy);
	}

	private void LogNothingDrainsTheInbox(string storeType, string remedy)
	{
		var logger = _services.GetService<ILoggerFactory>()?.CreateLogger<InboxPrerequisiteValidator>();

		logger?.LogWarning(
			"The Excalibur inbox is registered with the store {StoreType} and nothing drains it. "
			+ "Deduplication works, and because this store leases, a redelivery still retries a message whose "
			+ "handler failed. What is absent is the drain: no failed entry is retried proactively, and none is "
			+ "dead-lettered when it reaches the attempt ceiling, so a message whose handler keeps failing is "
			+ "retried only as often as the transport redelivers it. {Remedy}",
			storeType,
			remedy);
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
