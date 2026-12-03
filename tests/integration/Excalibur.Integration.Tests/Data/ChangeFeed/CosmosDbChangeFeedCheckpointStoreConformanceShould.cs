// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CosmosDb;
using Excalibur.Data.CosmosDb.Tests.ChangeFeed;
using Excalibur.Integration.Tests.Data.Saga;

using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Fluent;

namespace Excalibur.Integration.Tests.Data.ChangeFeed;

/// <summary>
/// Derives the change-feed checkpoint conformance kit for the durable Cosmos DB store, against the real
/// emulator. Optimistic concurrency is decided by the service, so no mock can establish these arms.
/// </summary>
/// <remarks>
/// The client uses the SDK's DEFAULT serializer, the common production configuration, and every
/// participant is a new store instance over the same container: the ETag a writer competes on is always
/// read from the service, never carried in the instance.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "ChangeFeed")]
[Trait("Pattern", "Conformance")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbChangeFeedCheckpointStoreConformanceShould
	: ChangeFeedCheckpointStoreConformanceTestKit, IClassFixture<CosmosDbSagaStoreContainerFixture>, IAsyncLifetime
{
	private readonly CosmosDbSagaStoreContainerFixture _fixture;
	private CosmosClient? _client;
	private Container? _container;

	public CosmosDbChangeFeedCheckpointStoreConformanceShould(CosmosDbSagaStoreContainerFixture fixture) =>
		_fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		// Throws when the emulator is absent: an arm that returned early would report a pass.
		_fixture.EnsureAvailable();

		_client = new CosmosClientBuilder(_fixture.ConnectionString)
			.WithConnectionModeGateway()
			.WithHttpClientFactory(() => _fixture.EmulatorHttpClient)
			.Build();
		_container = (await _client.GetDatabase(_fixture.DatabaseName).CreateContainerIfNotExistsAsync(
			new ContainerProperties($"changefeed-checkpoints-{Guid.NewGuid():N}", "/subscriptionId"))
			.ConfigureAwait(false)).Container;
	}

	public ValueTask DisposeAsync()
	{
		_client?.Dispose();
		return ValueTask.CompletedTask;
	}

	protected override IChangeFeedCheckpointStore CreateStore() => new CosmosDbChangeFeedCheckpointStore(_container!);

	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() =>
		ConformanceSuite_ShouldWireEveryArm();

	[Fact]
	public Task Advance_FromNoCheckpoint_ShouldBeAcceptedAndPersist_Test() =>
		Advance_FromNoCheckpoint_ShouldBeAcceptedAndPersist();

	[Fact]
	public Task Advance_WithMatchingExpectedToken_ShouldBeAcceptedAndPersist_Test() =>
		Advance_WithMatchingExpectedToken_ShouldBeAcceptedAndPersist();

	[Fact]
	public Task Advance_WithStaleExpectedToken_ShouldBeSupersededAndChangeNothing_Test() =>
		Advance_WithStaleExpectedToken_ShouldBeSupersededAndChangeNothing();

	[Fact]
	public Task Advance_ExpectingNoCheckpoint_WhenOneExists_ShouldBeSuperseded_Test() =>
		Advance_ExpectingNoCheckpoint_WhenOneExists_ShouldBeSuperseded();

	[Fact]
	public Task Advance_ExpectingAToken_WhenNoneIsStored_ShouldBeSupersededAndStoreNothing_Test() =>
		Advance_ExpectingAToken_WhenNoneIsStored_ShouldBeSupersededAndStoreNothing();

	[Fact]
	public Task Advance_ToTheExpectedToken_ShouldBeAcceptedAndLeaveItUnchanged_Test() =>
		Advance_ToTheExpectedToken_ShouldBeAcceptedAndLeaveItUnchanged();

	[Fact]
	public Task Advance_WithExpectedTokenDifferingOnlyInCase_ShouldBeSuperseded_Test() =>
		Advance_WithExpectedTokenDifferingOnlyInCase_ShouldBeSuperseded();

	[Fact]
	public Task Advance_WithEmptyExpectedToken_ShouldBeRejectedAndStoreNothing_Test() =>
		Advance_WithEmptyExpectedToken_ShouldBeRejectedAndStoreNothing();

	[Fact]
	public Task Load_ForAnUnknownSubscription_ShouldReturnNull_Test() =>
		Load_ForAnUnknownSubscription_ShouldReturnNull();

	[Fact]
	public Task Advance_ForOneSubscription_ShouldNotAffectAnother_Test() =>
		Advance_ForOneSubscription_ShouldNotAffectAnother();

	[Fact]
	public Task Advance_ThenLoad_ShouldRoundTripAnArbitraryTokenExactly_Test() =>
		Advance_ThenLoad_ShouldRoundTripAnArbitraryTokenExactly();

	[Fact]
	public Task ConcurrentAdvances_FromTheSameToken_ShouldAcceptExactlyOne_Test() =>
		ConcurrentAdvances_FromTheSameToken_ShouldAcceptExactlyOne();

	[Fact]
	public Task ConcurrentAdvances_FromNoCheckpoint_ShouldAcceptExactlyOne_Test() =>
		ConcurrentAdvances_FromNoCheckpoint_ShouldAcceptExactlyOne();
}
