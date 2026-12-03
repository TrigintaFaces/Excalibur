// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Postgres;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Binds the Postgres durable saga timeout store, resolved through <c>UsePostgres</c>, to the shared claim
/// kit against a live PostgreSQL container. Never skipped: an unavailable container fails the arm.
/// </summary>
[Collection("PostgresSagaStore")]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Postgres")]
[Trait("Pattern", "STORE")]
public sealed class PostgresSagaTimeoutStoreConformanceShould(PostgresSagaStoreContainerFixture fixture) : SagaTimeoutStoreConformanceTestBase
{
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override async Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available - real-infra conformance is never skipped.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await fixture.CleanupTimeoutTableAsync().ConfigureAwait(false);
		var services = new ServiceCollection();
		PostgresSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return _provider.GetRequiredService<ISagaTimeoutStore>();
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
		await fixture.CleanupTimeoutTableAsync().ConfigureAwait(false);
	}
}

/// <summary>
/// Binds the Postgres durable saga timeout store to the durable kit (holds, timer recovery, leases on the
/// server clock) against a live PostgreSQL container.
/// </summary>
[Collection("PostgresSagaStore")]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Postgres")]
[Trait("Pattern", "STORE")]
public sealed class PostgresSagaTimeoutStoreDurableConformanceShould(PostgresSagaStoreContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase
{
	internal static void Register(IServiceCollection services, PostgresSagaStoreContainerFixture fixture, int leaseSeconds,
		Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UsePostgres(pg => pg.ConnectionString(fixture.ConnectionString).SchemaName(fixture.Schema).TableName(fixture.TableName));
			configureSaga(saga);
		}));
		services.PostConfigure<PostgresSagaOptions>(options => options.TimeoutLeaseSeconds = leaseSeconds);
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override async Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available - real-infra conformance is never skipped.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		await fixture.CleanupTimeoutTableAsync().ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey) =>
		(await fixture.CorruptTimeoutScopeAsync(tenantId, sagaKey).ConfigureAwait(false)).ShouldBe(1);
}
