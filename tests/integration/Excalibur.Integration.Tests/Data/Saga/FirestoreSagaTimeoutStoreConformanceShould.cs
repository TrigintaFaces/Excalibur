// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Firestore;
using Excalibur.Testing.Conformance;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>Both Firestore timeout-store suites share one emulator.</summary>
[CollectionDefinition(Name)]
public sealed class FirestoreSagaTimeoutStoreCollection : ICollectionFixture<FirestoreSagaStoreContainerFixture>
{
	/// <summary>The collection name.</summary>
	public const string Name = "FirestoreSagaTimeoutStore";
}

/// <summary>
/// Binds the Firestore durable saga timeout store, resolved through <c>UseFirestore</c>, to the shared claim
/// kit against the Firestore emulator. Never skipped: an unavailable emulator fails the arm.
/// </summary>
[Collection(FirestoreSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Firestore")]
[Trait("Pattern", "STORE")]
public sealed class FirestoreSagaTimeoutStoreConformanceShould(FirestoreSagaStoreContainerFixture fixture)
	: SagaTimeoutStoreConformanceTestKit, IAsyncLifetime
{
	private readonly string _suffix = Guid.NewGuid().ToString("N");
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Firestore emulator must be available - real-infra conformance is never skipped.");
		var services = new ServiceCollection();
		FirestoreSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, _suffix, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return Task.FromResult(_provider.GetRequiredService<ISagaTimeoutStore>());
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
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
/// Binds the Firestore durable saga timeout store to the durable kit (holds, timer recovery, leases judged on
/// the server's read time) against the Firestore emulator.
/// </summary>
[Collection(FirestoreSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Firestore")]
[Trait("Pattern", "STORE")]
public sealed class FirestoreSagaTimeoutStoreDurableConformanceShould(FirestoreSagaStoreContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase
{
	// Private collections per arm: an arm can never start against another arm's data.
	private readonly string _suffix = Guid.NewGuid().ToString("N");

	internal static void Register(IServiceCollection services, FirestoreSagaStoreContainerFixture fixture, string suffix,
		int leaseSeconds, Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseFirestore(firestore => firestore.ProjectId(fixture.ProjectId).EmulatorHost(fixture.EmulatorEndpoint)
				.CollectionName("sagas_" + suffix));
			configureSaga(saga);
		}));
		services.PostConfigure<FirestoreSagaOptions>(options =>
		{
			options.TimeoutCollectionName = "saga_timeouts_" + suffix;
			options.TimeoutLeaseSeconds = leaseSeconds;
		});
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, _suffix, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Firestore emulator must be available - real-infra conformance is never skipped.");
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => Task.CompletedTask;

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey)
	{
		var id = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(tenantId)) + "."
			+ System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(sagaKey));
		_ = await fixture.Db.Collection("saga_timeouts_" + _suffix).Document(id)
			.UpdateAsync("doc", "{\"Timers\":5}").ConfigureAwait(false);
	}
}
