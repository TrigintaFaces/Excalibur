// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CosmosDb;

namespace Excalibur.Data.CosmosDb.Tests.ChangeFeed;

[Trait("Category", "Unit")]
[Trait("Component", "ChangeFeed")]
[Trait("Pattern", "Conformance")]
public sealed class InMemoryChangeFeedCheckpointStoreConformanceShould : ChangeFeedCheckpointStoreConformanceTestKit
{
	// Process-local storage: every participant shares the one instance.
	private readonly InMemoryChangeFeedCheckpointStore _store = new();

	protected override IChangeFeedCheckpointStore CreateStore() => _store;

	// In-process operations take nanoseconds: one race rarely overlaps, so repeat it.
	protected override int ConcurrencyRounds => 2000;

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
