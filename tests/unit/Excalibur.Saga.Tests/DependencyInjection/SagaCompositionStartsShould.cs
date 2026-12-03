// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Tests.Shared.Helpers;

namespace Excalibur.Saga.Tests.DependencyInjection;

/// <summary>
/// Locks that a saga composition starts on a host whose container validates its registrations, and that the
/// one thing it cannot default, the saga store, is refused by name.
/// </summary>
/// <remarks>
/// Two registrations used to stop such a host. <c>AddSaga</c> registered the saga type as a service,
/// although a saga is constructed over the state loaded for one event and can never be resolved; and
/// orchestration registered its coordinator by type, so a missing store surfaced as an unresolvable
/// service before the check that names the remedy could run.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
public sealed class SagaCompositionStartsShould
{
	/// <summary>SAFETY: a registered saga does not stop the host.</summary>
	[Fact]
	public async Task Start_with_a_saga_registered()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddExcaliburOrchestration();
			_ = services.AddInMemorySagaStore();
			_ = services.AddSaga<AotDualPathDispatchShould.TestOrderSaga, AotDualPathDispatchShould.TestOrderSagaState>();
		});

		await host.StartAsync(TestContext.Current.CancellationToken);
		await host.StopAsync(TestContext.Current.CancellationToken);
	}

	/// <summary>SAFETY: orchestration without a store is refused at start-up, naming the calls that supply one.</summary>
	[Fact]
	public async Task Refuse_orchestration_without_a_store_by_name()
	{
		using var host = StartupComposition.Build(services => services.AddExcaliburOrchestration());

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("no ISagaStore is registered");
		error.Message.ShouldContain("AddInMemorySagaStore");
	}

	/// <summary>LIVENESS: with a store chosen the host starts and the coordinator is the real one.</summary>
	[Fact]
	public async Task Start_orchestration_once_a_store_is_chosen()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddExcaliburOrchestration();
			_ = services.AddInMemorySagaStore();
		});

		await host.StartAsync(TestContext.Current.CancellationToken);

		host.Services.GetRequiredService<ISagaCoordinator>().ShouldBeOfType<SagaCoordinator>();
		await host.StopAsync(TestContext.Current.CancellationToken);
	}

	/// <summary>SAFETY: timeout delivery registered without a store is refused at start-up, naming the remedy.</summary>
	[Fact]
	public async Task Refuse_timeout_delivery_without_a_store_by_name()
	{
		using var host = StartupComposition.Build(services => services.AddSagaTimeoutDeliveryService(static _ => { }));

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("no ISagaTimeoutStore is");
		error.Message.ShouldContain("AddSagaTimeoutDelivery()");
	}

	/// <summary>LIVENESS: the same registration with a store constructs the delivery service.</summary>
	[Fact]
	public void Construct_timeout_delivery_once_a_store_is_registered()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddSingleton(A.Fake<Excalibur.Saga.Abstractions.ISagaTimeoutStore>());
			_ = services.AddSagaTimeoutDeliveryService(static _ => { });
		});

		// Constructed, not started: what a particular store must support to be pumped is checked on start
		// by a guard with arms of its own, and a stand-in store is not the subject here.
		host.Services.GetServices<IHostedService>()
			.OfType<Excalibur.Saga.Services.SagaTimeoutDeliveryService>()
			.ShouldHaveSingleItem();
	}

	/// <summary>
	/// SAFETY: no public registration method of the package registers a service the container cannot
	/// construct.
	/// </summary>
	[Fact]
	public void Start_or_be_refused_by_name_for_every_registration_method()
	{
		var rows = RegistrationProbe.Survey(typeof(SagaCoordinator).Assembly);

		rows.Where(static r => r.Outcome == RegistrationOutcome.CannotBeConstructed)
			.Select(static r => $"{r.Name}: {r.Detail}")
			.ShouldBeEmpty();

		rows.ShouldContain(static r => r.Name == "DispatchOrchestrationExtensions.AddExcaliburOrchestration()"
			&& r.Outcome == RegistrationOutcome.RefusedAtStartup);
		rows.ShouldContain(static r => r.Outcome == RegistrationOutcome.Starts);
	}
}
