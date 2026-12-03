// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Orchestration;
using Excalibur.Saga.SqlServer;
using Excalibur.Saga.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Saga.Tests.DependencyInjection;

/// <summary>
/// A host that keeps saga state in a store that survives a restart, and its timeouts in one that does
/// not, is refused at startup unless it says it accepts that.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect these arms bind.</b> Registering timeout delivery registers the in-memory timeout store
/// unless another one is already registered. Nothing objected when the saga store beside it was durable,
/// so after a restart every pending timeout was gone while the saga state still waited for it.
/// </para>
/// <para>
/// <b>Every arm goes through the production registration methods and the built container</b>, and runs
/// the startup gates the way a host-less consumer does. No validator is constructed by hand.
/// </para>
/// <para>
/// <b>Non-vacuity.</b> A gate that refused everything would satisfy the two refusal arms, so four arms
/// assert that a legal composition still starts: in-memory with in-memory, the same behind a store
/// decorator, durable with durable, and the explicit opt-out.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Saga.DependencyInjection")]
public sealed class SagaTimeoutStorePrerequisiteShould
{
	private const string ConnectionString = "Server=localhost;Database=TestDb;Trusted_Connection=True;";

	[Fact]
	public void RefuseADurableSagaStoreWithTheInMemoryTimeoutStore()
	{
		var services = NewServices();
		_ = services.AddKeyedSingleton<ISagaStore>("default", new DurableSagaStore());
		_ = services.AddSagaTimeoutDelivery();
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ISagaTimeoutStore>().ShouldBeOfType<InMemorySagaTimeoutStore>(
			"fixture premise: nothing else registered a timeout store, so the in-memory default won");

		var refusal = Should.Throw<InvalidOperationException>(() => provider.ValidateStartupGates());

		refusal.Message.ShouldContain("in-memory timeout store", Case.Insensitive, "the message must name what is wrong");
		refusal.Message.ShouldContain("lost", Case.Insensitive, "the message must state the consequence");
		refusal.Message.ShouldContain("restart", Case.Insensitive, "the message must state the consequence");
		refusal.Message.ShouldContain("durable timeout store", Case.Insensitive, "the message must name the first remedy");
		refusal.Message.ShouldContain(
			nameof(SagaTimeoutOptions.AllowVolatileTimeoutStore), Case.Sensitive, "the message must name the opt-out");
	}

	// The in-memory default is registered only when no timeout store exists yet, so registering timeout
	// delivery BEFORE a provider that ships a durable timeout store leaves the in-memory one in place.
	[Fact]
	public void RefuseSqlServerSagas_WhenTimeoutDeliveryWasRegisteredBeforeTheProvider()
	{
		var services = NewServices();
		_ = new SagaBuilder(services).WithTimeouts().UseSqlServer(sql => sql.ConnectionString(ConnectionString));
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ISagaTimeoutStore>().ShouldBeOfType<InMemorySagaTimeoutStore>(
			"fixture premise: the provider's timeout store did not replace the default registered before it");

		_ = Should.Throw<InvalidOperationException>(() => provider.ValidateStartupGates());
	}

	[Fact]
	public async Task StartWithTheInMemorySagaStoreAndTheInMemoryTimeoutStore()
	{
		var services = NewServices();
		_ = services.AddInMemorySagaStore();
		_ = services.AddSagaTimeoutDelivery();
		await using var provider = services.BuildServiceProvider();

		// A whole start, in registration order, as the host performs it.
		var hosted = provider.GetServices<IHostedService>().ToList();
		foreach (var service in hosted)
		{
			await service.StartAsync(CancellationToken.None);
		}

		foreach (var service in hosted)
		{
			await service.StopAsync(CancellationToken.None);
		}

		_ = provider.ValidateStartupGates();
	}

	[Fact]
	public void StartWithTheInMemorySagaStoreBehindADecorator()
	{
		var services = NewServices();
		_ = services.AddInMemorySagaStore();
		services.DecorateKeyedStores<ISagaStore>(static (inner, _) => new PassThroughSagaStore(inner)).ShouldBeTrue();
		_ = services.AddSagaTimeoutDelivery();
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredKeyedService<ISagaStore>("default").ShouldBeOfType<PassThroughSagaStore>(
			"fixture premise: the store the host resolves is the decorator, not the in-memory store itself");

		_ = provider.ValidateStartupGates();
	}

	[Fact]
	public void StartWithADurableSagaStoreAndADurableTimeoutStore()
	{
		var services = NewServices();
		_ = new SagaBuilder(services).UseSqlServer(sql => sql.ConnectionString(ConnectionString)).WithTimeouts();
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ISagaTimeoutStore>().ShouldBeOfType<SqlServerSagaTimeoutStore>(
			"fixture premise: the provider registered first, so its durable timeout store won");

		_ = provider.ValidateStartupGates();
	}

	[Fact]
	public void StartWithTheInMemoryTimeoutStore_WhenTheHostAcceptsIt()
	{
		var services = NewServices();
		_ = services.AddKeyedSingleton<ISagaStore>("default", new DurableSagaStore());
		_ = services.AddSagaTimeoutDelivery(options => options.AllowVolatileTimeoutStore = true);
		using var provider = services.BuildServiceProvider();

		_ = provider.ValidateStartupGates();
	}

	// The refusal has to happen before the pump claims anything, and hosted services start in
	// registration order.
	[Fact]
	public void RunTheCheckBeforeTimeoutDeliveryStarts()
	{
		var services = NewServices();
		_ = services.AddInMemorySagaStore();
		_ = services.AddSagaTimeoutDelivery();
		using var provider = services.BuildServiceProvider();

		var hosted = provider.GetServices<IHostedService>().ToList();
		var check = hosted.FindIndex(service => service is IStartupPrerequisiteValidator validator
			&& validator.GetType().Name.Contains("Timeout", StringComparison.Ordinal));
		var delivery = hosted.FindIndex(service => service is Excalibur.Saga.Services.SagaTimeoutDeliveryService);

		check.ShouldBeGreaterThanOrEqualTo(0, "the timeout store check must be a hosted service, so a host runs it at start");
		delivery.ShouldBeGreaterThan(check, "a pump that starts first can deliver before the host is refused");
	}

	private static ServiceCollection NewServices()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
		_ = services.AddSingleton(A.Fake<IDispatcher>());
		_ = services.AddExcaliburSaga();
		return services;
	}

	private sealed class SagaBuilder(IServiceCollection services) : ISagaBuilder
	{
		public IServiceCollection Services { get; } = services;
	}

	// Stands for any saga store that is not the in-memory one: a provider package's, or a consumer's own.
	private sealed class DurableSagaStore : ISagaStore
	{
		public Task<TSagaState?> LoadAsync<TSagaState>(Guid sagaId, CancellationToken cancellationToken)
			where TSagaState : SagaState => Task.FromResult<TSagaState?>(null);

		public Task SaveAsync<TSagaState>(TSagaState sagaState, CancellationToken cancellationToken)
			where TSagaState : SagaState => Task.CompletedTask;
	}

	private sealed class PassThroughSagaStore(ISagaStore inner) : ISagaStore
	{
		public Task<TSagaState?> LoadAsync<TSagaState>(Guid sagaId, CancellationToken cancellationToken)
			where TSagaState : SagaState => inner.LoadAsync<TSagaState>(sagaId, cancellationToken);

		public Task SaveAsync<TSagaState>(TSagaState sagaState, CancellationToken cancellationToken)
			where TSagaState : SagaState => inner.SaveAsync(sagaState, cancellationToken);
	}
}
