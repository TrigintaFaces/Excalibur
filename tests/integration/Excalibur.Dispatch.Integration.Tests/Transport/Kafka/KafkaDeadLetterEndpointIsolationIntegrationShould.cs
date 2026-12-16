// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Two actual brokers with identical topic names make an endpoint mix-up observable.</summary>
[Collection(ContainerCollections.Kafka)]
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterEndpointIsolationIntegrationShould(KafkaContainerFixture fixture)
{
	[Fact]
	public async Task IsolateNamedCopiesReceiptsAdministrationAndShutdownAcrossTwoBrokers()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "The first real Kafka broker is required.");
		// This contract needs a genuinely different cluster, not two names on the shared fixture.
		// Reuse the pinned fixture's startup/cleanup policy for the second, locally owned broker.
		await using var second = new KafkaContainerFixture();
		await second.InitializeAsync();
		second.DockerAvailable.ShouldBeTrue(second.InitializationError ?? "The second real Kafka broker is required.");
		var result = await KafkaDeadLetterEndpointIsolationExercise.RunAsync(
			fixture.BootstrapServers, second.BootstrapServers, TestContext.Current.CancellationToken);
		Console.WriteLine($"PASS Kafka dead-letter endpoint isolation: brokers=2, checks={result.Checks}");
	}
}
