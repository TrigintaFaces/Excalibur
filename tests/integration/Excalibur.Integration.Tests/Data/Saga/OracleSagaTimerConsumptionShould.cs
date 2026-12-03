// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Oracle;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Binds the Oracle saga and timeout stores, resolved through <c>UseOracle</c>, to the timer-consumption kit
/// against a live Oracle container provisioned from the shipped scripts.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Oracle")]
[Trait("Pattern", "STORE")]
public sealed class OracleSagaTimerConsumptionShould(OracleSagaTimeoutStoreContainerFixture fixture)
	: SagaTimerConsumptionConformanceTestBase, IClassFixture<OracleSagaTimeoutStoreContainerFixture>
{
	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseOracle(oracle => oracle.ConnectionString(fixture.ConnectionString));
			configureSaga(saga);
		}));
		services.PostConfigure<OracleSagaTimeoutStoreOptions>(options => options.LeaseTimeoutSeconds = leaseSeconds);
	}

	/// <inheritdoc/>
	protected override async Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Oracle container must be available - real-infra conformance is never skipped.");
		await fixture.EnsureRecoverySchemaAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => fixture.CleanupRecoveryAsync();

	/// <inheritdoc/>
	/// <remarks>The Oracle receiver keeps one row per timer in <c>DISPATCH.SAGATIMERRECOVERYTIMERS</c>.</remarks>
	protected override Task<int> CountRetainedTimerAuthorityAsync(ISagaTimeoutStore store, string tenantId, Guid sagaId) =>
		fixture.CountRecoveryTimerRowsAsync(sagaId);
}
