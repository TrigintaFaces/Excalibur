// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.Outbox;
using Excalibur.EventSourcing.Queries;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Registers the outbox reconciler, which stages integration messages an append committed and a save
/// never managed to stage.
/// </summary>
public static class OutboxReconciliationServiceCollectionExtensions
{
	/// <summary>
	/// Adds the outbox reconciler to an event-sourcing registration.
	/// </summary>
	/// <param name="builder">The event-sourcing builder.</param>
	/// <param name="configure">Optional configuration.</param>
	/// <returns>The same builder, for chaining.</returns>
	/// <remarks>
	/// OPT-IN, deliberately. The reconciler reads the global event stream on a timer, which is work a
	/// consumer who publishes integration events by hand should not be made to pay for. It is also not
	/// available on every store: it needs a provider offering a global stream query, and the validator
	/// registered here refuses a host that asks for it without one rather than letting the service poll
	/// and find nothing.
	/// </remarks>
	public static IEventSourcingBuilder AddOutboxReconciliation(
		this IEventSourcingBuilder builder,
		Action<OutboxReconciliationOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddOptions<OutboxReconciliationOptions>().ValidateOnStart();
		if (configure is not null)
		{
			_ = builder.Services.Configure(configure);
		}

		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<
			IValidateOptions<OutboxReconciliationOptions>, OutboxReconciliationWiringValidator>());

		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<
			Microsoft.Extensions.Hosting.IHostedService, OutboxReconciliationService>());

		return builder;
	}
}

/// <summary>
/// Refuses, at startup, a host that asked for outbox reconciliation without the capabilities it needs.
/// </summary>
/// <remarks>
/// <para>
/// A reconciler missing either capability does not fail loudly on its own: it would bind its
/// subscription, poll, resolve nothing it can stage, and advance or stall silently — a host reporting
/// healthy while every owed integration message stays owed. That is the same silence the reconciler
/// exists to remove, so it is refused before the host starts, naming the capability and the remedy.
/// </para>
/// <para>
/// The two capabilities are checked for different reasons. A global stream query is how the reconciler
/// ENUMERATES candidates, and only some providers offer one. An outbox store offering
/// <see cref="IOutboxPreparer"/> is how it STAGES them; the service's constructor refuses that one too,
/// but a constructor throw surfaces as a hosted-service start failure rather than as an options
/// validation message, so it is named here where the remedy can be read.
/// </para>
/// </remarks>
internal sealed class OutboxReconciliationWiringValidator(IServiceProvider services)
	: IValidateOptions<OutboxReconciliationOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, OutboxReconciliationOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		if (services.GetService<IGlobalStreamQuery>() is null)
		{
			failures.Add(
				"Outbox reconciliation requires a provider offering IGlobalStreamQuery, and none is registered. " +
				"The in-memory, SQL Server, PostgreSQL, Oracle and SQLite event stores register one; a store " +
				"that does not cannot enumerate the events a reconciler would recover. Remove " +
				"AddOutboxReconciliation(), or use a provider that offers the global stream.");
		}

		var outboxStore = services.GetService<IOutboxStore>();
		if (outboxStore is null)
		{
			failures.Add(
				"Outbox reconciliation requires a registered IOutboxStore to stage recovered messages into, " +
				"and none is registered. Register an outbox store, or remove AddOutboxReconciliation().");
		}
		else if (outboxStore.GetService(typeof(IOutboxPreparer)) is not IOutboxPreparer)
		{
			failures.Add(
				$"Outbox reconciliation stages through IOutboxPreparer, which '{outboxStore.GetType().Name}' " +
				"does not offer. The SQL Server and in-memory stores offer it once you add " +
				"services.AddOutboxMetadataSerialization(...). A change-feed outbox stages nothing by this " +
				"path, so remove AddOutboxReconciliation() beside one.");
		}

		if (options.BatchSize <= 0)
		{
			failures.Add($"{nameof(OutboxReconciliationOptions.BatchSize)} must be positive; it is {options.BatchSize}.");
		}

		if (options.AdmissionWindow <= TimeSpan.Zero)
		{
			failures.Add(
				$"{nameof(OutboxReconciliationOptions.AdmissionWindow)} must be positive; it is {options.AdmissionWindow}. " +
				"A non-positive window produces a deadline at or below the clock, which every store refuses as expired.");
		}

		if (string.IsNullOrWhiteSpace(options.SubscriptionName))
		{
			failures.Add($"{nameof(OutboxReconciliationOptions.SubscriptionName)} must be a non-empty name.");
		}

		return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
	}
}
