// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.SqlServer;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Binds the SQL Server saga and timeout stores, resolved through <c>UseSqlServer</c>, to the timer-consumption
/// kit against a live SQL Server container provisioned from the shipped scripts.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
public sealed class SqlServerSagaTimerConsumptionShould(SqlServerSagaTimeoutStoreContainerFixture fixture)
	: SagaTimerConsumptionConformanceTestBase, IClassFixture<SqlServerSagaTimeoutStoreContainerFixture>
{
	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseSqlServer(sql => sql.ConnectionString(fixture.ConnectionString));
			configureSaga(saga);
		}));
		services.PostConfigure<SqlServerSagaTimeoutStoreOptions>(options => options.LeaseTimeoutSeconds = leaseSeconds);
	}

	/// <inheritdoc/>
	protected override async Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available - real-infra conformance is never skipped.");
		await fixture.EnsureRecoverySchemaAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => fixture.CleanupRecoveryAsync();

	/// <inheritdoc/>
	/// <remarks>The SQL Server receiver keeps one row per timer in <c>dispatch.SagaTimerRecoveryTimers</c>.</remarks>
	protected override Task<int> CountRetainedTimerAuthorityAsync(ISagaTimeoutStore store, string tenantId, Guid sagaId) =>
		fixture.CountRecoveryTimerRowsAsync(sagaId);
}
