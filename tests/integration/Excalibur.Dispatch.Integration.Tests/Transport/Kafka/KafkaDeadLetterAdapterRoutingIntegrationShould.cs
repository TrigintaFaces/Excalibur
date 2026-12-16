// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

[Collection(ContainerCollections.Kafka)]
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterAdapterRoutingIntegrationShould(KafkaContainerFixture fixture)
{
	[Fact]
	public async Task RoutePoisonAndExplicitRejectionToEachResolvedManagersBroker()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "The first actual broker is required.");
		await using var second = new KafkaContainerFixture();
		await second.InitializeAsync();
		second.DockerAvailable.ShouldBeTrue(second.InitializationError ?? "The second actual broker is required.");
		var routed = await KafkaDeadLetterAdapterRoutingExercise.RunAsync(
			fixture.BootstrapServers, second.BootstrapServers, TestContext.Current.CancellationToken);
		routed.ShouldBe(4);
		Console.WriteLine("PASS Kafka dead-letter direct-adapter routing: brokers=2, routedRecords=4");
	}
}
