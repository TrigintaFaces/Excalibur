// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.CosmosDb;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.CosmosDb;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Validation")]
public sealed class CosmosDbEventStorePartitionShould
{
    [Theory]
    [InlineData("/aggregateId")]
    [InlineData("/StreamId")]
    [InlineData("/streamId/child")]
    [InlineData("/streamId ")]
    public void RejectPathsThatCannotAddressTheStoredStream(string path)
    {
        var options = new CosmosDbEventStoreOptions { PartitionKeyPath = path };
        var validation = new CosmosDbEventStoreOptionsValidator().Validate(null, options);
        validation.Failed.ShouldBeTrue();
        validation.FailureMessage.ShouldContain("/streamId");
    }

    [Theory]
    [InlineData("/aggregateId")]
    [InlineData("/StreamId")]
    [InlineData("/streamId/child")]
    [InlineData("/streamId ")]
    public void RejectInvalidPartitionDuringDirectConstruction(string path)
    {
        var options = new CosmosDbEventStoreOptions { PartitionKeyPath = path };
        Should.Throw<OptionsValidationException>(() => new CosmosDbEventStore(
            A.Fake<CosmosClient>(), Options.Create(options), NullLogger<CosmosDbEventStore>.Instance,
            A.Fake<ITenantContext>()));
    }

    [Fact]
    public void AcceptTheCanonicalPartition()
    {
        var options = new CosmosDbEventStoreOptions();
        new CosmosDbEventStoreOptionsValidator().Validate(null, options).Succeeded.ShouldBeTrue();
        var store = new CosmosDbEventStore(A.Fake<CosmosClient>(), Options.Create(options),
            NullLogger<CosmosDbEventStore>.Instance, A.Fake<ITenantContext>());
        store.ShouldNotBeNull();
    }
}
