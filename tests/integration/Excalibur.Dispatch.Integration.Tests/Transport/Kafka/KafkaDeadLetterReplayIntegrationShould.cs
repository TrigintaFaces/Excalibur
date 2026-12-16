// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Actual Kafka controls for the public DLQ manager's prefix and replay contract.</summary>
[Collection(ContainerCollections.Kafka)]
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterReplayIntegrationShould(KafkaContainerFixture fixture)
{
	[Fact]
	public async Task PreserveAnOmittedRecordThenCloseItsGapOnTheSameManager()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for source custody evidence.");
		await KafkaDeadLetterReplayExercise.SelectedGapAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task ReplayDiscardedAndMutatedDtosWithoutRestartingTheManager()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for replay evidence.");
		await KafkaDeadLetterReplayExercise.SameManagerReplayAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task PublishAndCommitAReorderedCompletePrefix()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for progress evidence.");
		await KafkaDeadLetterReplayExercise.ReorderedSuccessAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task ReplayUnsettledRecordsAfterRecreatingThePublicManagerWithTheSameGroup()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for group replay evidence.");
		await KafkaDeadLetterReplayExercise.FreshGroupReplayAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}

	[Theory]
	[InlineData("malformed")]
	[InlineData("oversize")]
	public async Task RetainFaultedRecordsUntilExplicitPurgeAndConfirmTheFreshGroupCursor(string shape)
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for raw purge evidence.");
		await KafkaDeadLetterReplayExercise.FaultAndRawPurgeAsync(fixture.BootstrapServers, shape, TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task AdvanceAcrossRealTransactionControlRecordGaps()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for sparse offset evidence.");
		await KafkaDeadLetterReplayExercise.SparseCommittedOffsetsAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task RecoverFromAFullCacheAndPollIntervalEvictionOnTheSameManager()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for tenure recovery evidence.");
		await KafkaDeadLetterReplayExercise.FullCapacityEvictionRecoveryAsync(fixture.BootstrapServers, TestContext.Current.CancellationToken);
	}
}
