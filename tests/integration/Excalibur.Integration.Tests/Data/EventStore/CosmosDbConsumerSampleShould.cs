// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using CosmosDbEventStoreSample;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(CosmosDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "ConsumerSample")]
[Trait("Infrastructure", "CosmosEmulator")]
[Trait("Database", "CosmosDb")]
public sealed class CosmosDbConsumerSampleShould(CosmosDbEventStoreContainerFixture fixture)
{
    [Fact]
    public async Task RunTheActualSampleAndRehydrateThroughANewProvider()
    {
        fixture.DockerAvailable.ShouldBeTrue("The consumer sample must reach the real Cosmos emulator.");
        var container = "sample_" + Guid.NewGuid().ToString("N");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CosmosDb:ConnectionString"] = fixture.ConnectionString,
            ["CosmosDb:DatabaseName"] = fixture.DatabaseName,
            ["CosmosDb:ContainerName"] = container,
        }).Build();
        var clientsCreated = 0;
        try
        {
            await CosmosDbSample.RunAsync(["--real"], configuration, () =>
            {
                clientsCreated++;
                return new CosmosClient(fixture.ConnectionString, new CosmosClientOptions
                {
                    ConnectionMode = ConnectionMode.Gateway,
                    HttpClientFactory = () => new HttpClient(fixture.EmulatorHttpMessageHandler, disposeHandler: false),
                });
            });
            clientsCreated.ShouldBe(2, "the sample must validate persisted state through a fresh provider and client");
        }
        finally
        {
            await fixture.DeleteContainerAsync(container);
        }
    }
}
