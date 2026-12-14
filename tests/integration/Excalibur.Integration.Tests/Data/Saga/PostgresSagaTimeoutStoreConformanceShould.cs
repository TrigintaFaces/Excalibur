// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Postgres;
using Excalibur.Testing.Conformance;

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
public sealed class PostgresSagaTimeoutStoreConformanceShould(PostgresSagaStoreContainerFixture fixture)
	: SagaTimeoutStoreConformanceTestKit, IAsyncLifetime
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

	#region Kit arms — one attributed wrapper per arm; the kit itself carries no test attributes.

	/// <summary>SAFETY: the store never returns more than the batch size it was given.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue();

	/// <summary>LIVENESS: the store fills the batch when at least that many timeouts are due.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue();

	/// <summary>A claim is a lease: a second claimer never receives an already-claimed timeout.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout_Test() =>
		ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout();

	/// <summary>The lease holds under concurrency: each due timeout is claimed exactly once.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce_Test() =>
		ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce();

	/// <summary>A non-positive batch size is refused, not read as an unbounded drain.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize_Test() =>
		ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize();

	/// <summary>A timeout that is not yet due is never claimed.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue();

	/// <summary>A future timeout stays unclaimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset();

	/// <summary>An overdue timeout stays claimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset_Test() =>
		ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset();

	/// <summary>Renewing the current claim leaves it leased and retirable by that same claim.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable_Test() =>
		TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable();

	/// <summary>Renewal is conditional on the claim token, and refused once the timeout is retired.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne_Test() =>
		TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	#endregion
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
