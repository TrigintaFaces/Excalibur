// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Startup-time prerequisite validator that fails loud at <see cref="IHost.StartAsync"/>
/// if the consumer called <c>AddEventSourcing(...)</c> without registering a concrete
/// <see cref="IEventStore"/> provider (e.g., by omitting <c>.UseSqlServer(...)</c>,
/// <c>.UsePostgres(...)</c>, <c>.UseCosmosDb(...)</c>, or a consumer-supplied store).
/// </summary>
/// <remarks>
/// <para>
/// minimal-wiring validators must fail at host
/// start, not at first aggregate load. Registering this as an <see cref="IHostedService"/>
/// places the probe in the host's startup pipeline ahead of any domain workload.
/// </para>
/// <para>
/// AOT-safe: the probe uses <c>IServiceProvider.GetKeyedService&lt;IEventStore&gt;("default")</c>
/// — no reflection, no assembly scanning.
/// </para>
/// </remarks>
internal sealed class EventSourcingPrerequisiteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	public EventSourcingPrerequisiteValidator(IServiceProvider services)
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
		// TWO PROVIDERS MEANS THE RESOLVED GLOBAL READER BELONGS TO ONLY ONE OF THEM, and this is checked
		// HERE rather than in a projection validator on purpose -- the same reasoning the reverse-projection
		// check is registered on. The defect is a provider-COUNT problem and is independent of projection
		// mode, so a check living in the inline path would miss every host using async projections. This
		// validator is always registered by AddExcaliburEventSourcing, which is the only placement that
		// reaches every host.
		//
		// Every provider registers IGlobalStreamQuery with TryAdd -- correct, since a consumer may override
		// it -- so the FIRST registration wins and every later one is a silent no-op. A host that configures
		// two providers resolves a reader against the WRONG store, and if the survivor is the in-memory one
		// it reads an empty stream: nothing is processed, the lag read model computes head zero with no
		// checkpoints and truthfully reports a measured lag of nothing, and a dashboard renders that as
		// all-clear. Silence, not severity, is what makes it the catastrophic class.
		//
		// Asking whether an IGlobalStreamQuery is REGISTERED cannot see this -- a displacement satisfies it,
		// because there IS one and it is simply the wrong one. The provenance declarations are AddSingleton
		// rather than TryAdd precisely so they accumulate and the second provider is countable.
		var provenance = _services.GetServices<Queries.GlobalStreamReaderProvenance>().ToArray();
		if (provenance.Length > 1)
		{
			var names = string.Join(
				", ", provenance.Select(static p => p.ProviderName).Distinct(StringComparer.Ordinal));
			throw new InvalidOperationException(
				"More than one event-store provider is registered in this container (" + names + "), so the "
				+ "global-stream reader belongs to whichever registration ran FIRST and the others are silent "
				+ "no-ops. Projections would then read a different store from the one your events are written "
				+ "to -- and if the surviving reader is the in-memory one it reads an empty stream, so the host "
				+ "would process nothing while reporting a measured lag of zero and no checkpoints. Register "
				+ "exactly one event-store provider. To run two stores deliberately, use separate containers or "
				+ "separate hosts: one container has one global stream.");
		}

		// All providers register IEventStore as a keyed singleton (key = "default").
		// A non-keyed forwarding alias is also registered by AddExcaliburEventSourcing(),
		// but it depends on the keyed "default" — so we check keyed first.
		if (_services.GetKeyedService<IEventStore>("default") is null)
		{
			throw new InvalidOperationException(
				"Excalibur event sourcing is missing the required IEventStore implementation. " +
				"Call a provider extension inside AddEventSourcing(...) — for example " +
				"es => es.UseSqlServer(sql => sql.ConnectionString(...)), " +
				"es => es.UsePostgres(...), or es => es.UseCosmosDb(...) — before host startup.");
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
