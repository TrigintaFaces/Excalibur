// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.CosmosDb;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Excalibur.Data.Tests.CosmosDb;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "FaultInjection")]
public sealed class CosmosDbEventStoreAdmissionShould
{
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task RefuseAnAccountWithoutExactlyOneWritableRegion(int count)
    {
        var (store, container) = CreateStore(count);
        await using (store)
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(() => Initialize(store));
            error.Message.ShouldContain("exactly one");
            A.CallTo(() => container.ReadContainerAsync(A<ContainerRequestOptions>._, A<CancellationToken>._))
                .MustNotHaveHappened();
        }
    }

    [Fact]
    public async Task AcceptOneWritableRegionAndAnExistingValidManifest()
    {
        var (store, _) = CreateStore(1);
        await using (store)
        {
            (await Initialize(store)).Success.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("version")]
    [InlineData("ttl")]
    [InlineData("id")]
    [InlineData("partition")]
    public async Task RefuseManifestIdentityOrRetentionCorruption(string field)
    {
        var (store, _) = CreateStore(1, field);
        await using (store)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => Initialize(store))).Message.ShouldContain("manifest is invalid");
        }
    }

    [Fact]
    public async Task WaitForTheContainerCreatorsManifestWithoutPublishingOne()
    {
        var (store, container) = CreateStore(1, missingReads: 2);
        await using (store)
        {
            (await Initialize(store)).Success.ShouldBeTrue();
            A.CallTo(() => container.ReadItemAsync<EventDocument>(CosmosDbEventStore.ManifestDocumentId,
                A<PartitionKey>._, A<ItemRequestOptions>._, A<CancellationToken>._)).MustHaveHappened(3, Times.Exactly);
            A.CallTo(() => container.CreateItemAsync(A<EventDocument>._, A<PartitionKey?>._,
                A<ItemRequestOptions>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
    }

    [Fact]
    public async Task RefuseAnIncompleteProvisioningAttemptWithoutCreatingAManifest()
    {
        var (store, container) = CreateStore(1, missingReads: int.MaxValue);
        await using (store)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => Initialize(store))).Message.ShouldContain("no event-store protocol manifest");
            A.CallTo(() => container.CreateItemAsync(A<EventDocument>._, A<PartitionKey?>._,
                A<ItemRequestOptions>._, A<CancellationToken>._)).MustNotHaveHappened();
        }
    }

    private static Task<Excalibur.Data.CloudNative.CloudAppendResult> Initialize(CosmosDbEventStore store) =>
        store.AppendAsync("aggregate", "Admission", new Excalibur.Data.CloudNative.PartitionKey("ignored"),
            Array.Empty<Excalibur.EventSourcing.EventData>(), -1, CancellationToken.None);

    private static (CosmosDbEventStore Store, Container Container) CreateStore(int writableRegions, string? corrupt = null, int missingReads = 0)
    {
        // Deserialize the same public SDK account model used by ReadAccountAsync;
        // no reflection or internal SDK flag is used by production admission.
        var json = JsonConvert.SerializeObject(new
        {
            writableLocations = Enumerable.Range(0, writableRegions)
                .Select(index => new { name = "region" + index, databaseAccountEndpoint = "https://localhost:8081/" }),
        });
        var account = JsonConvert.DeserializeObject<AccountProperties>(json)!;
        account.WritableRegions.Count().ShouldBe(writableRegions);
        var client = A.Fake<CosmosClient>();
        var database = A.Fake<Database>();
        var container = A.Fake<Container>();
        A.CallTo(() => client.ReadAccountAsync()).Returns(account);
        A.CallTo(() => client.GetDatabase("events")).Returns(database);
        A.CallTo(() => database.GetContainer("events")).Returns(container);
        var properties = A.Fake<ContainerResponse>();
        A.CallTo(() => properties.Resource).Returns(new ContainerProperties("events", "/streamId"));
        A.CallTo(() => container.ReadContainerAsync(A<ContainerRequestOptions>._, A<CancellationToken>._)).Returns(properties);
        var manifest = new ManifestResponse(new EventDocument
        {
            Id = corrupt == "id" ? "wrong" : CosmosDbEventStore.ManifestDocumentId,
            StreamId = corrupt == "partition" ? "wrong" : "t:__excalibur_store_protocol_v1__",
            DocumentKind = corrupt == "kind" ? "head" : "manifest",
            Version = corrupt == "version" ? 2 : 1,
            TimeToLive = corrupt == "ttl" ? 60 : -1,
        });
        A.CallTo(() => container.ReadItemAsync<EventDocument>(CosmosDbEventStore.ManifestDocumentId,
            A<PartitionKey>._, A<ItemRequestOptions>._, A<CancellationToken>._)).ReturnsLazily(() =>
            {
                if (missingReads-- > 0)
                {
                    throw new CosmosException("Manifest is not visible", System.Net.HttpStatusCode.NotFound, 0, "test", 0);
                }
                return manifest;
            });
        var tenant = A.Fake<ITenantContext>();
        A.CallTo(() => tenant.TenantId).Returns("tenant");
        A.CallTo(() => tenant.HasTenant).Returns(true);
        return (new CosmosDbEventStore(client, Options.Create(new CosmosDbEventStoreOptions { CreateContainerIfNotExists = false }),
            NullLogger<CosmosDbEventStore>.Instance, tenant), container);
    }

    private sealed class ManifestResponse(EventDocument document) : ItemResponse<EventDocument>
    {
        public override EventDocument Resource => document;
    }
}
