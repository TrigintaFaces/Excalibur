// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.CosmosDb;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Testing.Conformance;

using Microsoft.Azure.Cosmos;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>Both Cosmos DB timeout-store suites share one emulator.</summary>
[CollectionDefinition(Name)]
public sealed class CosmosDbSagaTimeoutStoreCollection : ICollectionFixture<CosmosDbSagaStoreContainerFixture>
{
	/// <summary>The collection name.</summary>
	public const string Name = "CosmosDbSagaTimeoutStore";
}

/// <summary>
/// Binds the Cosmos DB durable saga timeout store, resolved through <c>UseCosmosDb</c>, to the shared claim kit
/// against the Cosmos DB Linux emulator. Never skipped: an unavailable emulator fails the arm.
/// </summary>
[Collection(CosmosDbSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
[Trait("Pattern", "STORE")]
public sealed class CosmosDbSagaTimeoutStoreConformanceShould(CosmosDbSagaStoreContainerFixture fixture)
	: SagaTimeoutStoreConformanceTestKit, IAsyncLifetime
{
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override async Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.EnsureAvailable();
		await CosmosDbSagaTimeoutStoreDurableConformanceShould.ResetAsync(fixture).ConfigureAwait(false);
		var services = new ServiceCollection();
		CosmosDbSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return _provider.GetRequiredService<ISagaTimeoutStore>();
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
		await CosmosDbSagaTimeoutStoreDurableConformanceShould.ResetAsync(fixture).ConfigureAwait(false);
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
/// Binds the Cosmos DB durable saga timeout store to the durable kit (holds, timer recovery, leases judged by
/// the service clock) against the Cosmos DB Linux emulator.
/// </summary>
[Collection(CosmosDbSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
[Trait("Pattern", "STORE")]
public sealed class CosmosDbSagaTimeoutStoreDurableConformanceShould(CosmosDbSagaStoreContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase
{
	private const string SagaContainer = "sagas_timeout_conformance";
	private const string TimeoutContainer = "saga_timeout_scopes_conformance";

	internal static void Register(IServiceCollection services, CosmosDbSagaStoreContainerFixture fixture, int leaseSeconds,
		Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseCosmosDb(cosmos => cosmos.Client(fixture.Client).DatabaseName(fixture.DatabaseName).ContainerName(SagaContainer));
			configureSaga(saga);
		}));
		services.PostConfigure<CosmosDbSagaOptions>(options =>
		{
			options.TimeoutContainerName = TimeoutContainer;
			options.TimeoutLeaseSeconds = leaseSeconds;
		});
	}

	internal static async Task ResetAsync(CosmosDbSagaStoreContainerFixture fixture)
	{
		var database = fixture.Client.GetDatabase(fixture.DatabaseName);
		foreach (var name in new[] { SagaContainer, TimeoutContainer })
		{
			try { _ = await database.GetContainer(name).DeleteContainerAsync().ConfigureAwait(false); }
			catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound) { }
		}
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override Task InitializeStorageAsync()
	{
		fixture.EnsureAvailable();
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => ResetAsync(fixture);

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey)
	{
		var container = fixture.Client.GetDatabase(fixture.DatabaseName).GetContainer(TimeoutContainer);
		var id = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(tenantId)) + "."
			+ System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(sagaKey));
		using var read = await container.ReadItemStreamAsync(id, new PartitionKey(id)).ConfigureAwait(false);
		read.IsSuccessStatusCode.ShouldBeTrue();
		var item = System.Text.Json.Nodes.JsonNode.Parse(read.Content)!.AsObject();
		item["doc"] = "{\"Timers\":5}";
		using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(item.ToJsonString()));
		using var replaced = await container.ReplaceItemStreamAsync(body, id, new PartitionKey(id)).ConfigureAwait(false);
		replaced.IsSuccessStatusCode.ShouldBeTrue();
	}
}
