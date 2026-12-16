// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Fixtures;
using Tests.Shared.Infrastructure;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Actual public DI receive composition; an unavailable provider is a failed gate, not a skip.</summary>
[Collection(ContainerCollections.Kafka)]
[Trait("Category", "Integration")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaNamedReceiveIntegrationShould(KafkaContainerFixture fixture)
{
    [Fact]
    public async Task IsolateNamedReceiveProgressPoisonRejectAndShutdownAcrossTwoBrokers()
    {
        fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "The first real Kafka broker is required.");
        await using var second = new KafkaContainerFixture();
        await second.InitializeAsync();
        second.DockerAvailable.ShouldBeTrue(second.InitializationError ?? "The second real Kafka broker is required.");
        var count = await KafkaNamedReceiveExercise.RunIsolationAsync(
            fixture.BootstrapServers, second.BootstrapServers, TestContext.Current.CancellationToken);
        count.ShouldBe(KafkaNamedReceiveExercise.IsolationChecks);
        Console.WriteLine($"PASS Kafka named receive isolation: brokers=2, checks={count}");
    }

    [Fact]
    public async Task RefuseARawDefaultConsumerAliasBeforeItsOwningSessionIsResolved()
    {
        fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "The real Kafka broker is required.");
        // Alias refusal must precede broker connectivity for this second name. Its native slot deliberately
        // returns the first endpoint's already-created handle, so no second broker is needed for this arm.
        var count = await KafkaNamedReceiveExercise.RunDefaultAliasAsync(
            fixture.BootstrapServers, "127.0.0.1:1", TestContext.Current.CancellationToken);
        count.ShouldBe(KafkaNamedReceiveExercise.AliasChecks);
        Console.WriteLine($"PASS Kafka named receive raw alias refusal: checks={count}");
    }
}
