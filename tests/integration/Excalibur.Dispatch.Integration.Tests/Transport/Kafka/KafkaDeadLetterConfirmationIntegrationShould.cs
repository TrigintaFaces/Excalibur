// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Actual broker confirmation, independent of the business producer's transaction lifecycle.</summary>
[Collection(ContainerCollections.Kafka)]
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterConfirmationIntegrationShould(KafkaContainerFixture fixture)
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ConfirmCopiesAndReprocessingOutsideBusinessTransactionState(bool transactionalBusiness)
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "A real Kafka broker is required for copy confirmation evidence.");
		await KafkaDeadLetterConfirmationExercise.RunAsync(fixture.BootstrapServers, transactionalBusiness, TestContext.Current.CancellationToken);
	}
}
